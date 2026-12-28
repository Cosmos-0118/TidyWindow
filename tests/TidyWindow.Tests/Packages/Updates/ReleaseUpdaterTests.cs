using System.IO.Compression;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Installing an app's own release: what has to be true of the download before it runs, how each kind of setup is told to replace the copy that is there, and that a portable app is always either its old version or its new one.</summary>
[SupportedOSPlatform("windows")]
public sealed class ReleaseUpdaterTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-release-run-" + Guid.NewGuid().ToString("N"));
    private string TempRoot => Path.Combine(folder, "downloads");
    // Not under the temporary folder as far as the updater can tell: that is never where an app is installed.
    private string Where => Path.Combine(folder, "Tool");
    public ReleaseUpdaterTests() => Directory.CreateDirectory(Where);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private const string Nsis = "\u00EF\u00BE\u00AD\u00DENullsoftInst";
    private const string Inno = "Inno Setup Setup Data (6)";
    private static byte[] Exe(string mark, string more = "") => [.. "MZ"u8, .. new byte[5000], .. Encoding.Latin1.GetBytes(mark + more), .. new byte[64]];

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public RunningBlockers Blockers { get; set; } = RunningBlockers.None;
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) { var closed = Blockers.Background; Blockers = RunningBlockers.None; return Task.FromResult(new ClosedPrograms(closed, [])); }
        public string ReadHead(string path, int bytes) => "";
        public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) => Blockers;
    }

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => null;
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    /// <summary>Records what ran, and whether the file was held (nobody could write to it) while it did.</summary>
    private sealed class Recorder : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public bool Held { get; private set; }
        public Action? OnRun { get; set; }
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            var file = command.FileName.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase) ? command.Arguments[1] : command.FileName;
            try { using var _ = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) { Held = true; }
            OnRun?.Invoke();
            return Task.FromResult(new CommandResult(0, "", ""));
        }
    }

    private sealed class Web(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request.RequestUri!)); }

    private static HttpResponseMessage Redirect(string to) { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri(to); return r; }

    private static Web GitHub(string name, byte[] file, string? hash = null, bool withHash = true) => new(uri =>
        uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/o/Tool/releases/tag/v2.0.0")
        : uri.AbsolutePath.Contains("/expanded_assets/") ? new(HttpStatusCode.OK) { Content = new StringContent($"<li><a href=\"/o/Tool/releases/download/v2.0.0/{name}\">x</a>{(withHash ? "sha256:" + (hash ?? Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant()) : "")}</li>") }
        : uri.AbsolutePath.EndsWith(name) ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(file) } : new(HttpStatusCode.NotFound));

    private sealed record Pc(ReleaseUpdater Updater, Recorder Runner, Host Host, ManagedPackage App, UpdateChoices Choices)
    {
        public Task<ReleaseUpdateResult> RunAsync() => Updater.RunAsync(App, false, null, null, default);
    }

    private Pc Setup(string uninstallerMark, Web web, (InstallerSignature, string)? installed = null, (InstallerSignature, string)? download = null, bool approve = false, bool machine = false, string? details = "Tool Setup")
    {
        var main = Path.Combine(Where, "Tool.exe"); var uninstaller = Path.Combine(Where, "remove.exe");
        File.WriteAllBytes(main, Exe("")); File.WriteAllBytes(uninstaller, Exe(uninstallerMark));
        var choices = new UpdateChoices();
        var finder = new ReleaseFinder(choices) { ReadMachine = _ => 0x8664, MsiPerMachine = _ => machine, Verify = path => path.StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase) ? download ?? (InstallerSignature.Valid, "Vendor Inc.") : installed ?? (InstallerSignature.Valid, "Vendor, Inc") };
        var runner = new Recorder(); var host = new Host();
        var app = new ManagedPackage(ManagerKind.Winget, $@"ARP\{(machine ? "Machine" : "User")}\X64\Tool", "Tool", "1.0.0", UpdateUrl: "https://github.com/o/Tool", InstallLocation: Where, UninstallString: $"\"{uninstaller}\"");
        if (approve) choices.Change(app, x => x with { Approved = "github:o/tool" });
        return new(new(finder, runner, host, new Locator()) { TempRoot = TempRoot, Handler = () => web, Details = _ => details, ReadMsi = _ => ("{UP}", null), UpgradeCodeOf = _ => "{up}" }, runner, host, app, choices);
    }

    private string[] Leftovers() => Directory.Exists(TempRoot) ? Directory.GetFileSystemEntries(TempRoot) : [];

    // ---- What is run ----

    [Fact]
    public async Task ASignedSetupOfTheSameCompanyIsCheckedHeldAndRunSilently()
    {
        var pc = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)));
        var result = await pc.RunAsync();
        Assert.Null(result.Refusal);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/CURRENTUSER"], command.Arguments);
        // Windows asks for administrator rights by the setup's own manifest, showing its publisher; TidyWindow never lends it its own prompt.
        Assert.True(command is { ShellExecute: true, Elevate: false } && pc.Runner.Held);
        Assert.Contains(result.Trail, x => x.Contains("signed by Vendor, Inc"));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void EachKindOfSetupIsToldToReplaceTheCopyThatIsThere()
    {
        InstalledCopyDetails Copy(InstalledForm form, bool? user) => new(@"C:\Program Files\My Tool", @"C:\Program Files\My Tool\t.exe", form, "x64", user);
        // NSIS reads the folder to the end of the line, unquoted: quoting it (as an ordinary argument with a space is) would install into the default folder instead.
        var (nsis, tail) = ReleaseUpdater.Arguments(Copy(InstalledForm.Nsis, false), interactive: false);
        Assert.Equal((new[] { "/S" }, @"/D=C:\Program Files\My Tool"), (nsis, tail), new Same());
        Assert.Equal(["--updated", "/S", "/allusers"], ReleaseUpdater.Arguments(Copy(InstalledForm.Electron, false), false).Arguments);
        Assert.Equal(["--updated", "/currentuser"], ReleaseUpdater.Arguments(Copy(InstalledForm.Electron, true), true).Arguments);
        Assert.Contains("/ALLUSERS", ReleaseUpdater.Arguments(Copy(InstalledForm.Inno, false), false).Arguments);
        Assert.Equal(["/quiet", "/norestart"], ReleaseUpdater.Arguments(Copy(InstalledForm.Burn, false), false).Arguments);
    }

    private sealed class Same : IEqualityComparer<(string[], string?)>
    { public bool Equals((string[], string?) a, (string[], string?) b) => a.Item1.SequenceEqual(b.Item1) && a.Item2 == b.Item2; public int GetHashCode((string[], string?) x) => 0; }

    [Theory]
    [InlineData(true, true, "ALLUSERS=1")]
    [InlineData(false, false, "ALLUSERS=2 MSIINSTALLPERUSER=1")]
    public async Task AWindowsInstallerPackageIsToldTheScopeItReplaces(bool machine, bool elevated, string scope)
    {
        byte[] msi = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1];
        var pc = Setup("", GitHub("Tool-x64.msi", msi), machine: machine);
        var result = await (pc with { App = pc.App with { UninstallString = "MsiExec.exe /X{A}", ProductCode = "{A}" } }).RunAsync();
        Assert.Null(result.Refusal);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(elevated, command.Elevate);
        Assert.EndsWith(scope, string.Join(' ', command.Arguments));
    }

    // ---- What is refused ----

    [Fact]
    public async Task AnUnsignedAppNeedsThePersonsWordAndAChecksum()
    {
        (InstallerSignature, string) none = (InstallerSignature.Unsigned, "");
        var asked = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)), none, none);
        Assert.Contains("you have not yet said that you trust github.com/o/Tool", (await asked.RunAsync()).Refusal);
        var approved = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)), none, none, approve: true);
        Assert.Null((await approved.RunAsync()).Refusal);
        Assert.Single(approved.Runner.Commands);
        var unchecked_ = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno), withHash: false), none, none, approve: true);
        Assert.Contains("gives no checksum", (await unchecked_.RunAsync()).Refusal);
        Assert.Empty(unchecked_.Runner.Commands);
    }

    [Fact]
    public async Task ADownloadThatIsNotWhatWasPublishedIsNeverRun()
    {
        var file = Exe(Inno);
        async Task Refuses(string why, Pc pc)
        {
            var result = await pc.RunAsync();
            Assert.Contains(why, result.Refusal);
            Assert.Null(result.Result);
            Assert.Empty(pc.Runner.Commands);
            Assert.Empty(Leftovers());
        }
        await Refuses("does not match the checksum", Setup(Inno, GitHub("Tool-Setup.exe", file, new string('0', 64))));
        await Refuses("signed by Somebody Else", Setup(Inno, GitHub("Tool-Setup.exe", file), download: (InstallerSignature.Valid, "Somebody Else")));
        // The person's approval is for an app that was never signed; it does not let an unsigned file replace a signed one.
        await Refuses("the download is not signed", Setup(Inno, GitHub("Tool-Setup.exe", file), download: (InstallerSignature.Unsigned, ""), approve: true));
        await Refuses("has since been revoked", Setup(Inno, GitHub("Tool-Setup.exe", file), download: (InstallerSignature.Revoked, "")));
        await Refuses("signature Windows does not accept", Setup(Inno, GitHub("Tool-Setup.exe", file), installed: (InstallerSignature.Invalid, "")));
        await Refuses("not the same kind of installer", Setup(Inno, GitHub("Tool-Setup.exe", Exe(Nsis))));
        await Refuses("does not name Tool", Setup(Inno, GitHub("Tool-Setup.exe", file), details: "Another Product Setup"));
        await Refuses("no file that clearly fits", Setup(Inno, GitHub("Tool-2.0.0.tar.gz", file)));
    }

    [Fact]
    public async Task AnotherProductLineOrAnUnknownScopeIsNotInstalledBesideTheFirst()
    {
        byte[] msi = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1];
        var pc = Setup("", GitHub("Tool-x64.msi", msi));
        var app = pc.App with { UninstallString = "MsiExec.exe /X{A}", ProductCode = "{A}" };
        var other = new ReleaseUpdater(pc.Updater.Finder, pc.Runner, pc.Host, new Locator()) { TempRoot = TempRoot, Handler = () => GitHub("Tool-x64.msi", msi), ReadMsi = _ => ("{OTHER}", null), UpgradeCodeOf = _ => "{UP}" };
        Assert.Contains("different product line", (await other.RunAsync(app, false, null, null, default)).Refusal);
        var unknown = new ReleaseFinder(new UpdateChoices()) { ReadMachine = _ => 0x8664, MsiPerMachine = _ => null, Verify = _ => (InstallerSignature.Valid, "Vendor") };
        Assert.Contains("guessing could add a second copy", (await new ReleaseUpdater(unknown, pc.Runner, pc.Host, new Locator()) { TempRoot = TempRoot, Handler = () => GitHub("Tool-x64.msi", msi) }.RunAsync(app, false, null, null, default)).Refusal);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task AnOpenWindowStopsTheUpdateAndAPerUserCopyIsLeftAloneWithAdministratorRights()
    {
        var open = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)));
        open.Host.Blockers = new(["Tool.exe"], [], [], []);
        Assert.Contains("the open window of Tool.exe", (await open.RunAsync()).Refusal);
        open.Host.Blockers = new([], ["ToolTray.exe"], [], []);
        Assert.Null((await open.RunAsync()).Refusal);
        open.Host.IsAdministrator = true;
        Assert.Contains("running as administrator", (await open.RunAsync()).Refusal);
        Assert.Single(open.Runner.Commands);
    }

    [Fact]
    public async Task AnAppThatIsAlreadyCurrentIsLeftAsItIs()
    {
        var pc = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)));
        var result = await (pc with { App = pc.App with { Version = "2.0.0" } }).RunAsync();
        Assert.True(result.Result is { ExitCode: 0, NoUpdateOffered: true });
        Assert.Empty(pc.Runner.Commands);
    }

    // ---- Portable apps ----

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in entries) { using var stream = archive.CreateEntry(name).Open(); stream.Write(bytes); }
        return memory.ToArray();
    }

    /// <summary>Portable apps are refused in a temporary folder, which is where the tests live, so theirs is in the profile.</summary>
    private static string PortableHome() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task APortableAppIsReplacedAndWhatIsNotTheAppsIsKept()
    {
        var home = PortableHome(); var where = Path.Combine(home, "Tool"); Directory.CreateDirectory(where);
        try
        {
            var main = Path.Combine(where, "Tool.exe");
            File.WriteAllBytes(main, Exe("", "old")); File.WriteAllText(Path.Combine(where, "notes.txt"), "mine"); File.WriteAllText(Path.Combine(where, "helper.dll"), "old");
            File.WriteAllText(Path.Combine(where, "settings.ini"), "edited"); File.SetCreationTimeUtc(Path.Combine(where, "settings.ini"), DateTime.UtcNow.AddDays(-2));
            var zip = Zip(("Tool-2.0/Tool.exe", Exe("", "new")), ("Tool-2.0/helper.dll", "new"u8.ToArray()), ("Tool-2.0/lib/extra.dll", "x"u8.ToArray()), ("Tool-2.0/settings.ini", "default"u8.ToArray()));
            var choices = new UpdateChoices(); var app = new ManagedPackage(ManagerKind.Winget, new PortableApp("Tool", "", null, main, where).Id, "Tool", "1.0.0", InstallLocation: where);
            choices.Change(app, x => x with { Repository = "o/Tool", Approved = "github:o/tool" });
            var finder = new ReleaseFinder(choices) { ReadMachine = _ => 0x8664, Verify = _ => (InstallerSignature.Unsigned, "") };
            var runner = new Recorder();
            var result = await new ReleaseUpdater(finder, runner, new Host(), new Locator()) { TempRoot = TempRoot, Handler = () => GitHub("Tool-portable-x64.zip", zip) }.RunAsync(app, false, null, null, default);
            Assert.Null(result.Refusal);
            Assert.Equal(Exe("", "new"), File.ReadAllBytes(main));
            Assert.Equal(("mine", "new", "x", "edited"), (File.ReadAllText(Path.Combine(where, "notes.txt")), File.ReadAllText(Path.Combine(where, "helper.dll")), File.ReadAllText(Path.Combine(where, "lib", "extra.dll")), File.ReadAllText(Path.Combine(where, "settings.ini"))));
            Assert.Contains(result.Trail, x => x.Contains("settings.ini"));
            Assert.Empty(runner.Commands);
            // Nothing is left beside the app: the old files went once the new ones were in place.
            Assert.Equal([where], Directory.GetFileSystemEntries(home));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void AReplacementThatFailsHalfWayPutsEverythingBack()
    {
        string source = Path.Combine(folder, "new"), target = Path.Combine(folder, "old"), backup = Path.Combine(folder, "backup");
        foreach (var x in new[] { source, target, backup }) Directory.CreateDirectory(x);
        foreach (var name in new[] { "a.dll", "b.dll", "z.dll" }) { File.WriteAllText(Path.Combine(source, name), "new"); File.WriteAllText(Path.Combine(target, name), "old"); }
        Directory.CreateDirectory(Path.Combine(source, "added")); File.WriteAllText(Path.Combine(source, "added", "c.dll"), "new");
        using (new FileStream(Path.Combine(target, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = Assert.Throws<PortableReplaceException>(() => PortableReplacer.Replace(source, target, backup));
            Assert.Null(failed.Backup);
        }
        Assert.Equal(["a.dll", "b.dll", "z.dll"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName).Order());
        Assert.All(Directory.GetFiles(target), x => Assert.Equal("old", File.ReadAllText(x)));
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("a/../../evil.exe")]
    [InlineData("C:/Windows/evil.exe")]
    [InlineData("ok.txt:stream")]
    public void AnArchiveCannotWriteOutsideItsFolder(string name)
    {
        var zip = Path.Combine(folder, "x.zip"); File.WriteAllBytes(zip, Zip((name, [1])));
        var inside = Path.Combine(folder, "inside"); Directory.CreateDirectory(inside);
        Assert.NotNull(PortableReplacer.Extract(zip, inside, default));
        Assert.False(File.Exists(Path.Combine(folder, "evil.exe")));
        Assert.Empty(Directory.GetFiles(inside));
    }

    [Fact]
    public void TheProgramOfAnArchiveIsTheShallowestOneOfItsName()
    {
        var root = Path.Combine(folder, "unpacked");
        foreach (var x in new[] { @"App\Tool.exe", @"App\x86\Tool.exe" }) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, x))!); File.WriteAllText(Path.Combine(root, x), ""); }
        Assert.Equal(Path.Combine(root, "App"), PortableReplacer.FindRoot(root, "tool.exe"));
        Directory.CreateDirectory(Path.Combine(root, "Other")); File.WriteAllText(Path.Combine(root, "Other", "Tool.exe"), "");
        Assert.Null(PortableReplacer.FindRoot(root, "Tool.exe"));
    }

    // ---- The whole update, as the queue runs it ----

    private InstallationService Service(Pc pc, Func<IReadOnlyList<InstalledApp>> programs, SkippedUpdates? skipped = null) =>
        new(new PackageService(pc.Runner, new Locator()), pc.Runner, new Locator(), skipped, releases: pc.Updater, choices: pc.Choices,
            local: new LocalInventory(catalog: () => WingetCatalogIndex.Empty) { ReadRegistry = () => (programs(), []), ScanPortable = false }) { VerifyDelays = [], LateVerifyDelays = [] };

    private static InstalledApp Listed(ManagedPackage app, string version, string? id = null) => new(null, null, app.Name, version, InstallLocation: app.InstallLocation, UninstallString: app.UninstallString, UpdateUrl: app.UpdateUrl, ArpId: id ?? app.Id);
    private static readonly ManagerStatus NoWinGet = new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Missing, "", null, "");

    [Fact]
    public async Task TheUpdateNeedsNoWinGetAndIsVerifiedInWindowsOwnListEvenUnderANewId()
    {
        var pc = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)));
        var row = pc.App with { ExternalVersion = "2.0.0", Release = new("github:o/tool", "github.com/o/Tool", "Tool-Setup.exe", false) };
        IReadOnlyList<InstalledApp> list = [Listed(row, "1.0.0")];
        pc.Runner.OnRun = () => list = [Listed(row, "2.0.0", @"ARP\User\X64\Tool-new")];
        var result = await Service(pc, () => list).RunAsync(NoWinGet, row, PackageAction.Update);
        Assert.Equal((ActionOutcome.Completed, "2.0.0", @"ARP\User\X64\Tool-new"), (result.Outcome, result.UpdatedPackage?.Version, result.UpdatedPackage?.Id));
    }

    [Fact]
    public async Task ASecondCopyAndASetupThatChangedNothingAreToldApartAndNotOfferedAgain()
    {
        var pc = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno)));
        var row = pc.App with { ExternalVersion = "2.0.0", Release = new("github:o/tool", "github.com/o/Tool", "Tool-Setup.exe", false) };
        IReadOnlyList<InstalledApp> list = [Listed(row, "1.0.0")];
        var skipped = new SkippedUpdates();
        var nothing = await Service(pc, () => list, skipped).RunAsync(NoWinGet, row, PackageAction.Update);
        Assert.Equal(ActionOutcome.Unverified, nothing.Outcome);
        Assert.Contains("Windows still lists 1.0.0", nothing.Detail);
        Assert.True(skipped.IsSkipped(pc.App, InstallationService.ReleaseSkip("2.0.0")));

        pc.Runner.OnRun = () => list = [Listed(row, "1.0.0"), Listed(row, "2.0.0", @"ARP\User\X64\Tool-new")];
        var second = await Service(pc, () => list).RunAsync(NoWinGet, row, PackageAction.Update);
        Assert.Contains("was installed beside the old one", second.Message);
    }

    [Fact]
    public async Task ARefusalIsAFailureThatSaysWhy()
    {
        var pc = Setup(Inno, GitHub("Tool-Setup.exe", Exe(Inno), new string('0', 64)));
        var row = pc.App with { ExternalVersion = "2.0.0", Release = new("github:o/tool", "github.com/o/Tool", "Tool-Setup.exe", false) };
        var result = await Service(pc, () => [Listed(row, "1.0.0")]).RunAsync(NoWinGet, row, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("Tool was not updated: the download does not match the checksum GitHub gives for it.", result.Detail);
    }
}
