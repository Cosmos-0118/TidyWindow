using System.Net;
using System.Security.Cryptography;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Signal, Notion, Bitwarden, Obsidian and Telegram Desktop are updated by the setup program their vendor's feed names: downloaded over HTTPS, held open, and run silently only when its checksum (where the feed
/// gives one), its Authenticode signature (the same company that signed the installed copy), its own details and the state of the app's programs all check out. A copy TidyWindow cannot tell for certain is left to WinGet.
/// </summary>
public sealed class VendorFeedUpdaterTests : IDisposable
{
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string Roaming = @"C:\Users\x\AppData\Roaming";
    private const string PF = @"C:\Program Files";
    private const string SignalFeed = "https://updates.signal.org/desktop/latest.yml";
    private const string NotionFeed = "https://desktop-release.notion-static.com/latest.yml";
    private static readonly byte[] Setup = "pretend this is the setup program"u8.ToArray();

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public RunningBlockers Blockers { get; set; } = RunningBlockers.None;
        /// <summary>What a close leaves open; when empty the programs are gone afterwards.</summary>
        public string[] StaysOpen { get; set; } = [];
        public List<string> Closed { get; } = [];
        public List<string> Inspected { get; } = [];
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token)
        {
            Closed.Add(folder);
            if (StaysOpen.Length == 0) Blockers = RunningBlockers.None;
            return Task.FromResult(new ClosedPrograms(StaysOpen.Length == 0 ? [.. Blockers.Background] : [], StaysOpen));
        }
        public string ReadHead(string path, int bytes) => "";
        public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) { Inspected.AddRange(folders); return Blockers; }
    }

    /// <summary>Records what runs, and whether the setup program was held open (nobody could write to it) while it did.</summary>
    private sealed class Recorder : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public bool HeldWhileRunning { get; private set; }
        public int ExitCode { get; init; }
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            try { using var _ = new FileStream(command.FileName, FileMode.Open, FileAccess.Write, FileShare.None); }
            catch (IOException) { HeldWhileRunning = true; }
            return Task.FromResult(new CommandResult(ExitCode, "", ""));
        }
    }

    private sealed class Server(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(answer(request.RequestUri!));
        }
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-vendorfeed-" + Guid.NewGuid().ToString("N"));
    private string TempRoot => Path.Combine(folder, "VendorUpdates");
    public VendorFeedUpdaterTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static string Sha(byte[] bytes) => Convert.ToBase64String(SHA512.HashData(bytes));

    private static string Yml(string version, string path, string? sha = null) =>
        $"version: {version}\nfiles:\n  - url: {path}\n    sha512: {sha ?? Sha(Setup)}\n    size: {Setup.Length}\npath: {path}\nsha512: {sha ?? Sha(Setup)}\nreleaseDate: '2026-12-01T00:00:00.000Z'\n";

    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.Absolute);
        return response;
    }

    private static string SignerOf(string id) => id switch
    {
        "OpenWhisperSystems.Signal" => "Signal Messenger, LLC", "Notion.Notion" => "Notion Labs, Inc.", "Bitwarden.Bitwarden" => "Bitwarden Inc.",
        "Obsidian.Obsidian" => "Dynalist Inc.", _ => "Telegram FZ-LLC"
    };

    private (VendorFeedUpdater Updater, Recorder Runner, Server Http, Host Host) Pc(IEnumerable<string> files, Server server, string id = "OpenWhisperSystems.Signal", bool admin = false, ushort? machine = 0x8664,
        (InstallerSignature, string)? installed = null, (InstallerSignature, string)? download = null, Func<string, string?>? details = null, Func<string, bool>? link = null, int exit = 0, Host? host = null)
    {
        var set = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runner = new Recorder { ExitCode = exit };
        var pcHost = host ?? new Host();
        pcHost.IsAdministrator = admin;
        var updater = new VendorFeedUpdater(runner, pcHost)
        {
            LocalAppData = Local, AppData = Roaming, ProgramFiles = PF, ProgramFilesX86 = @"C:\Program Files (x86)", TempRoot = TempRoot,
            FileExists = set.Contains, ReadMachine = _ => machine, IsLink = link ?? (_ => false),
            // The setup is the one file under the run's own temporary folder; every other program is the installed one.
            Verify = path => path.StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase) ? download ?? (InstallerSignature.Valid, SignerOf(id)) : installed ?? (InstallerSignature.Valid, SignerOf(id)),
            Details = details ?? (_ => "Signal Notion Bitwarden Obsidian Telegram Desktop Setup"), Handler = () => server
        };
        return (updater, runner, server, pcHost);
    }

    private static Server SignalServer(string version = "7.60.0", string? sha = null, string path = "signal-desktop-win-x64-7.60.0.exe") =>
        new(uri => uri.AbsoluteUri == SignalFeed ? Ok(Yml(version, path, sha)) : Bytes(Setup));

    private static ManagedPackage App(string id = "OpenWhisperSystems.Signal", string? location = null, string version = "7.50.0", string? label = null) =>
        label is null ? new(ManagerKind.Winget, id, id, version, InstallLocation: location) : new(ManagerKind.Winget, label, id, version, CatalogId: id, InstallLocation: location);

    private string[] Leftovers() => Directory.Exists(TempRoot) ? Directory.GetFileSystemEntries(TempRoot) : [];

    private static readonly string SignalExe = Local + @"\Programs\signal-desktop\Signal.exe";

    private async Task<CommandResult> RunAsync(VendorFeedUpdater updater, ManagedPackage app, bool interactive = false)
    {
        var (plan, note) = updater.Plan(app, interactive);
        Assert.Null(note);
        Assert.NotNull(plan);
        return (await plan.InProcess!(null, default))!;
    }

    // ---- what is run, and how ----

    [Fact]
    public async Task SignalIsDownloadedChecksumCheckedHeldAndRunSilentlyForThisAccount()
    {
        var pc = Pc([SignalExe], SignalServer());
        var (plan, note) = pc.Updater.Plan(App(), interactive: false);

        Assert.Null(note);
        Assert.NotNull(plan);
        // No program of its own to run, and the update is complete when it returns.
        Assert.Equal("", plan.FileName);
        Assert.False(plan.Elevate);
        Assert.True(plan.InProcessWaits);
        Assert.Equal("its official setup program", plan.InProcessMethod);

        var result = await plan.InProcess!(null, default);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal([SignalFeed, "https://updates.signal.org/desktop/signal-desktop-win-x64-7.60.0.exe"], pc.Http.Requests);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/S", "/currentuser"], command.Arguments);
        Assert.True(command.ShellExecute);
        Assert.False(command.Elevate);
        Assert.StartsWith(TempRoot, command.FileName);
        Assert.True(pc.Runner.HeldWhileRunning);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task NotionsSetupWithSpacesInItsNameIsAskedForEscapedAndRun()
    {
        var server = new Server(uri => uri.AbsoluteUri == NotionFeed ? Ok(Yml("4.10.0", "Notion Setup 4.10.0.exe")) : Bytes(Setup));
        var exe = Local + @"\Programs\Notion\Notion.exe";
        var pc = Pc([exe], server, "Notion.Notion");

        var result = await RunAsync(pc.Updater, App("Notion.Notion", version: "4.9.0"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["https://desktop-release.notion-static.com/Notion%20Setup%204.10.0.exe"], pc.Http.Requests.Skip(1));
        Assert.Equal(["/S", "/currentuser"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task AnInteractiveNsisUpdateShowsTheInstallerAndStillPassesTheKindOfInstallation()
    {
        var pc = Pc([SignalExe], SignalServer());
        await RunAsync(pc.Updater, App(), interactive: true);
        Assert.Equal(["/currentuser"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task APcWideCopyIsUpdatedForAllUsersAndEvenByAnAdministrator()
    {
        var pc = Pc([PF + @"\Signal\Signal.exe"], SignalServer(), admin: true);
        var result = await RunAsync(pc.Updater, App(location: PF + @"\Signal"));
        Assert.Equal(0, result.ExitCode);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/S", "/allusers"], command.Arguments);
        // The shell starts it, so Windows shows its own permission prompt with the verified publisher; TidyWindow never asks for administrator rights itself.
        Assert.False(command.Elevate);
        Assert.True(command.ShellExecute);
    }

    [Fact]
    public void APerUserCopyIsNeverUpdatedWhileTidyWindowRunsAsAdministrator()
    {
        var pc = Pc([SignalExe], SignalServer(), admin: true);
        var (plan, note) = pc.Updater.Plan(App(), false);
        Assert.Null(plan);
        Assert.Contains("administrator", note);
        Assert.Contains("WinGet", note);
        Assert.Empty(pc.Http.Requests);
    }

    [Theory]
    [InlineData(@"D:\Apps\Signal", "/D=D:\\Apps\\Signal")]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\signal-desktop", null)]
    public async Task OnlyAFolderThatIsNotTheDefaultIsGivenToNsisAndLast(string location, string? expectedLast)
    {
        var pc = Pc([location + @"\Signal.exe"], SignalServer());
        // The folder alone cannot say who the copy is for; the entry's own key does.
        await RunAsync(pc.Updater, App(location: location, label: @"ARP\User\X64\Signal"));
        var arguments = Assert.Single(pc.Runner.Commands).Arguments;
        Assert.Equal(["/S", "/currentuser", .. expectedLast is null ? Array.Empty<string>() : [expectedLast]], arguments);
    }

    [Fact]
    public void AFolderWithSpacesCannotBeGivenToNsisSafelyAndIsLeftToWinget()
    {
        var location = @"D:\My Apps\Signal";
        var pc = Pc([location + @"\Signal.exe"], SignalServer());
        var (plan, note) = pc.Updater.Plan(App(location: location, label: @"ARP\User\X64\Signal"), false);
        Assert.Null(plan);
        Assert.Contains("spaces", note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public void ACopyInACustomFolderWithNoKeyToSayWhoItIsForIsLeftToWinget()
    {
        var location = @"D:\Apps\Signal";
        var pc = Pc([location + @"\Signal.exe"], SignalServer());
        var (plan, note) = pc.Updater.Plan(App(location: location), false);
        Assert.Null(plan);
        Assert.Contains("per-user or a PC-wide", note);
    }

    // ---- GitHub releases: Obsidian and Telegram ----

    [Fact]
    public async Task ObsidianIsFoundFromTheLatestReleaseRedirectAndNeedsNoChecksumToRun()
    {
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/obsidianmd/obsidian-releases/releases/tag/v1.9.14") : Bytes(Setup));
        var exe = Local + @"\Programs\Obsidian\Obsidian.exe";
        var pc = Pc([exe], server, "Obsidian.Obsidian");

        var result = await RunAsync(pc.Updater, App("Obsidian.Obsidian", version: "1.9.10"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["https://github.com/obsidianmd/obsidian-releases/releases/latest", "https://github.com/obsidianmd/obsidian-releases/releases/download/v1.9.14/Obsidian-1.9.14.exe"], pc.Http.Requests);
        Assert.Equal(["/S", "/currentuser"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Theory]
    [InlineData((ushort)0x8664, "tsetup-x64.6.1.2.exe")]
    [InlineData((ushort)0xAA64, "tsetup-arm64.6.1.2.exe")]
    [InlineData((ushort)0x014C, "tsetup.6.1.2.exe")]
    public async Task TelegramsSetupIsTheOneForTheInstalledProgramsProcessorAndIsRunWithInnoSwitches(ushort machine, string asset)
    {
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/telegramdesktop/tdesktop/releases/tag/v6.1.2") : Bytes(Setup));
        var pc = Pc([Roaming + @"\Telegram Desktop\Telegram.exe"], server, "Telegram.TelegramDesktop", machine: machine);

        var result = await RunAsync(pc.Updater, App("Telegram.TelegramDesktop", version: "6.0.9"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"https://github.com/telegramdesktop/tdesktop/releases/download/v6.1.2/{asset}", pc.Http.Requests[1]);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/CURRENTUSER"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task TelegramInteractiveAndInACustomFolderUsesTheWindowedInnoSwitchesAndTheFolder()
    {
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/telegramdesktop/tdesktop/releases/tag/v6.1.2") : Bytes(Setup));
        var location = @"D:\My Chat\Telegram";
        var pc = Pc([location + @"\Telegram.exe"], server, "Telegram.TelegramDesktop");

        await RunAsync(pc.Updater, App("Telegram.TelegramDesktop", location, "6.0.9", @"ARP\User\X64\Telegram Desktop"), interactive: true);

        Assert.Equal(["/SILENT", "/NORESTART", "/CURRENTUSER", @"/DIR=D:\My Chat\Telegram"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task APcWideTelegramGetsAllUsers()
    {
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/telegramdesktop/tdesktop/releases/tag/v6.1.2") : Bytes(Setup));
        var pc = Pc([PF + @"\Telegram Desktop\Telegram.exe"], server, "Telegram.TelegramDesktop");
        await RunAsync(pc.Updater, App("Telegram.TelegramDesktop", version: "6.0.9"));
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/ALLUSERS"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task AReleaseTagThatIsNotAVersionIsNotDownloaded()
    {
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/obsidianmd/obsidian-releases/releases/tag/nightly") : Bytes(Setup));
        var pc = Pc([Local + @"\Programs\Obsidian\Obsidian.exe"], server, "Obsidian.Obsidian");
        var result = await RunAsync(pc.Updater, App("Obsidian.Obsidian"));
        Assert.Equal(-1, result.ExitCode);
        Assert.Single(pc.Http.Requests);
        Assert.Empty(pc.Runner.Commands);
    }

    // ---- Bitwarden ----

    private const string BitwardenDownload = "https://vault.bitwarden.com/download/?app=desktop&platform=windows";
    private const string BitwardenSetup = "https://github.com/bitwarden/clients/releases/download/desktop-v2026.11.1/Bitwarden-Installer-2026.11.1.exe";
    private static readonly string BitwardenExe = Local + @"\Programs\Bitwarden\Bitwarden.exe";

    private static Server BitwardenServer(string? yml = null, HttpStatusCode ymlStatus = HttpStatusCode.OK) => new(uri => uri.AbsoluteUri switch
    {
        BitwardenDownload => Redirect(BitwardenSetup),
        "https://github.com/bitwarden/clients/releases/download/desktop-v2026.11.1/latest.yml" => ymlStatus == HttpStatusCode.OK ? Ok(yml ?? Yml("2026.11.1", "Bitwarden-Installer-2026.11.1.exe")) : Status(ymlStatus),
        _ => Bytes(Setup)
    });

    [Fact]
    public async Task BitwardenIsFoundFromItsOwnDownloadAddressNotFromGitHubsLatestReleaseAndItsChecksumIsChecked()
    {
        var pc = Pc([BitwardenExe], BitwardenServer(), "Bitwarden.Bitwarden");

        var result = await RunAsync(pc.Updater, App("Bitwarden.Bitwarden", version: "2026.10.0"));

        Assert.Equal(0, result.ExitCode);
        // Never "/releases/latest": that repository's latest release can be the browser extension, the CLI or the web vault.
        Assert.DoesNotContain(pc.Http.Requests, x => x.EndsWith("/releases/latest"));
        Assert.Equal([BitwardenDownload, "https://github.com/bitwarden/clients/releases/download/desktop-v2026.11.1/latest.yml", BitwardenSetup], pc.Http.Requests);
        Assert.Equal(["/S", "/currentuser"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Fact]
    public async Task BitwardensChecksumFromItsReleaseFolderIsEnforcedWhenItIsThere()
    {
        var pc = Pc([BitwardenExe], BitwardenServer(Yml("2026.11.1", "Bitwarden-Installer-2026.11.1.exe", Sha("another file"u8.ToArray()))), "Bitwarden.Bitwarden");
        var result = await RunAsync(pc.Updater, App("Bitwarden.Bitwarden", version: "2026.10.0"));
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("checksum", result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task BitwardenWithoutAChecksumFileIsStillCheckedBySignatureAndSigner()
    {
        var pc = Pc([BitwardenExe], BitwardenServer(ymlStatus: HttpStatusCode.NotFound), "Bitwarden.Bitwarden");
        Assert.Equal(0, (await RunAsync(pc.Updater, App("Bitwarden.Bitwarden", version: "2026.10.0"))).ExitCode);

        var unsigned = Pc([BitwardenExe], BitwardenServer(ymlStatus: HttpStatusCode.NotFound), "Bitwarden.Bitwarden", download: (InstallerSignature.Unsigned, ""));
        Assert.Equal(-1, (await RunAsync(unsigned.Updater, App("Bitwarden.Bitwarden", version: "2026.10.0"))).ExitCode);
        Assert.Empty(unsigned.Runner.Commands);
    }

    [Theory]
    [InlineData("https://evil.example/Bitwarden-Installer-2026.11.1.exe")]
    [InlineData("http://github.com/bitwarden/clients/releases/download/desktop-v2026.11.1/Bitwarden-Installer-2026.11.1.exe")]
    [InlineData("https://github.com/bitwarden/clients/releases/download/desktop-v2026.11.1/Bitwarden-Portable-2026.11.1.exe")]
    public async Task BitwardensDownloadAddressThatLeadsAnywhereElseIsNotFollowedToADownload(string location)
    {
        var server = new Server(uri => uri.AbsoluteUri == BitwardenDownload ? Redirect(location) : uri.Host == "evil.example" || uri.Host == "github.com" && uri.AbsolutePath.Contains("Portable") ? Redirect("https://github.com/") : Bytes(Setup));
        var pc = Pc([BitwardenExe], server, "Bitwarden.Bitwarden");
        var result = await RunAsync(pc.Updater, App("Bitwarden.Bitwarden", version: "2026.10.0"));
        Assert.Equal(-1, result.ExitCode);
        Assert.Empty(pc.Runner.Commands);
        Assert.DoesNotContain(pc.Http.Requests, x => x.Contains("Installer") && x.StartsWith("https://evil"));
    }

    // ---- nothing runs unless every check holds ----

    [Fact]
    public async Task AnUpToDateAppIsReportedAsNothingOfferedWithoutDownloadingAnything()
    {
        var pc = Pc([SignalExe], SignalServer("7.50.0"));
        var result = await RunAsync(pc.Updater, App(version: "7.50.0"));
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.NoUpdateOffered);
        Assert.Contains("already up to date", result.Output);
        Assert.Single(pc.Http.Requests);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task ASetupThatFailsIsReportedAsItsOwnExitCodeAndNothingIsLeftBehind()
    {
        var pc = Pc([SignalExe], SignalServer(), exit: 2);
        Assert.Equal(2, (await RunAsync(pc.Updater, App())).ExitCode);
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("unsigned")]
    [InlineData("revoked")]
    [InlineData("other company")]
    [InlineData("details unreadable")]
    [InlineData("details name another app")]
    [InlineData("unreadable signer")]
    public async Task ASetupThatFailsAnyCheckIsNeverRunAndTheReasonIsSaid(string what)
    {
        var sha = what == "checksum" ? Sha("something else"u8.ToArray()) : null;
        (InstallerSignature, string)? download = what switch
        {
            "unsigned" => (InstallerSignature.Unsigned, ""), "revoked" => (InstallerSignature.Revoked, "Signal Messenger, LLC"), "other company" => (InstallerSignature.Valid, "Mallory Software"),
            "unreadable signer" => (InstallerSignature.Valid, " "), _ => null
        };
        Func<string, string?>? details = what switch { "details unreadable" => _ => null, "details name another app" => _ => "Chrome Installer", _ => null };
        var pc = Pc([SignalExe], SignalServer(sha: sha), download: download, details: details);

        var result = await RunAsync(pc.Updater, App());

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("was not updated", result.Error);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task ASetupSignedByAnAllowedCompanyThatIsNotTheOneWhoSignedTheInstalledCopyIsRefused()
    {
        // Obsidian has been signed by two companies over the years: the installed copy's own signer is the one the download must have.
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/obsidianmd/obsidian-releases/releases/tag/v1.9.14") : Bytes(Setup));
        var pc = Pc([Local + @"\Programs\Obsidian\Obsidian.exe"], server, "Obsidian.Obsidian", installed: (InstallerSignature.Valid, "Dynalist Inc."), download: (InstallerSignature.Valid, "Obsidian"));
        var result = await RunAsync(pc.Updater, App("Obsidian.Obsidian", version: "1.9.10"));
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("but the installed Obsidian is signed by Dynalist Inc.", result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task ADownloadThatBecomesALinkIsNeverRun()
    {
        var pc = Pc([SignalExe], SignalServer(), link: path => path.StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase));
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("link", result.Error);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData("http://updates.signal.org/desktop/signal-desktop-win-x64-7.60.0.exe")]
    public async Task ADownloadRedirectedOffHttpsIsStopped(string target)
    {
        var server = new Server(uri => uri.AbsoluteUri == SignalFeed ? Ok(Yml("7.60.0", "signal-desktop-win-x64-7.60.0.exe")) : Redirect(target));
        var pc = Pc([SignalExe], server);
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("not HTTPS", result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task AFeedRedirectedOffHttpsIsStoppedBeforeAnythingIsDownloaded()
    {
        var pc = Pc([SignalExe], new Server(_ => Redirect("http://updates.signal.org/desktop/latest.yml")));
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("not HTTPS", result.Error);
        Assert.Single(pc.Http.Requests);
    }

    [Fact]
    public async Task AFeedThatAnswersWithAnErrorSaysSoAndNothingRuns()
    {
        var pc = Pc([SignalExe], new Server(_ => Status(HttpStatusCode.ServiceUnavailable)));
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("503", result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    // ---- the installed copy ----

    [Theory]
    [InlineData("unsigned")]
    [InlineData("other company")]
    [InlineData("link")]
    [InlineData("unreadable type")]
    public void AnInstalledCopyThatIsNotTheAppsOwnIsLeftToWinget(string what)
    {
        var pc = Pc([SignalExe], SignalServer(), installed: what switch { "unsigned" => (InstallerSignature.Unsigned, ""), "other company" => (InstallerSignature.Valid, "Mallory Software"), _ => null },
            link: what == "link" ? _ => true : null, machine: what == "unreadable type" ? null : 0x8664);
        var (plan, note) = pc.Updater.Plan(App(), false);
        Assert.Null(plan);
        Assert.Contains("WinGet", note);
        Assert.Empty(pc.Http.Requests);
    }

    [Fact]
    public void AnAppThatIsNotInstalledWhereItIsKnownToBeIsLeftToWinget()
    {
        var (plan, note) = Pc([], SignalServer()).Updater.Plan(App(), false);
        Assert.Null(plan);
        Assert.Contains("was not found", note);
    }

    [Fact]
    public void ACopyForThisAccountAndACopyForThePcAtOnceAreOnlyToldApartByTheEntrysOwnKey()
    {
        var pc = Pc([SignalExe, PF + @"\Signal\Signal.exe"], SignalServer());
        var (plan, note) = pc.Updater.Plan(App(), false);
        Assert.Null(plan);
        Assert.Contains("nothing says which one", note);
        Assert.NotNull(pc.Updater.Plan(App(label: @"ARP\Machine\X64\Signal"), false).Plan);
    }

    [Fact]
    public void AnotherPackageIdIsNotThisClassesBusiness()
    {
        var pc = Pc([SignalExe], SignalServer());
        Assert.Equal((null, null), pc.Updater.Plan(App("Spotify.Spotify"), false));
        Assert.False(VendorFeedUpdater.Handles("Spotify.Spotify"));
        Assert.False(VendorFeedUpdater.Handles("Zoom.Zoom"));
        Assert.True(VendorFeedUpdater.Handles("bitwarden.bitwarden"));
    }

    // ---- the app's own programs ----

    [Fact]
    public async Task ABackgroundProgramOfTheAppIsClosedBeforeASilentSetupAndTheUpdateGoesOn()
    {
        var host = new Host { Blockers = new([], ["Signal.exe"], [], []) };
        var pc = Pc([SignalExe], SignalServer(), host: host);
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(0, result.ExitCode);
        Assert.Equal([@"C:\Users\x\AppData\Local\Programs\signal-desktop"], host.Closed);
        Assert.Single(pc.Runner.Commands);
    }

    [Fact]
    public async Task AnOpenWindowIsNeverClosedAndTheUpdateStopsWithWhatToDo()
    {
        var host = new Host { Blockers = new(["Signal.exe"], [], [], []) };
        var pc = Pc([SignalExe], SignalServer(), host: host);
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("quit Signal completely", result.Error);
        Assert.Contains("open window", result.Error);
        Assert.Empty(host.Closed);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task AnAdministratorProgramOrAServiceOfTheAppIsNotEndedEither()
    {
        var host = new Host { Blockers = new([], [], ["Signal.exe"], [new BlockingService("SignalSvc", "Signal", true)]) };
        var pc = Pc([SignalExe], SignalServer(), host: host);
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("SignalSvc", result.Error);
        Assert.Empty(host.Closed);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task AProgramThatStaysOpenAfterTheCloseStopsTheUpdate()
    {
        var host = new Host { Blockers = new([], ["Signal.exe"], [], []), StaysOpen = ["Signal.exe"] };
        var pc = Pc([SignalExe], SignalServer(), host: host);
        var result = await RunAsync(pc.Updater, App());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("quit Signal", result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task AnInteractiveSetupLooksAtNothingForItShowsItsOwnWindowAndAsksTheQuestion()
    {
        var host = new Host { Blockers = new(["Signal.exe"], [], [], []) };
        var pc = Pc([SignalExe], SignalServer(), host: host);
        var result = await RunAsync(pc.Updater, App(), interactive: true);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(host.Inspected);
        Assert.Single(pc.Runner.Commands);
    }

    // ---- the parts ----

    [Fact]
    public void AnElectronBuilderFileGivesItsVersionSetupAndChecksumAndNothingElse()
    {
        var feed = new Uri(SignalFeed);
        var release = VendorFeedUpdater.ParseLatestYml(Yml("7.60.0", "signal-desktop-win-x64-7.60.0.exe").Replace("\n", "\r\n"), feed)!;
        Assert.Equal("7.60.0", release.Version);
        Assert.Equal("https://updates.signal.org/desktop/signal-desktop-win-x64-7.60.0.exe", release.Url.AbsoluteUri);
        Assert.Equal(SHA512.HashData(Setup), release.Sha512);
        // Quoted values and a trailing comment are read like the app's own parser does.
        var quoted = VendorFeedUpdater.ParseLatestYml($"version: '7.60.0'\npath: \"a b.exe\"\nsha512: {Sha(Setup)} # checksum\n", feed)!;
        Assert.Equal("https://updates.signal.org/desktop/a%20b.exe", quoted.Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("version: 1.0.0\npath: ../evil.exe\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: sub\\evil.exe\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: /root/evil.exe\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: https://evil.example/a.exe\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: a.msi\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: a.exe?x=1\nsha512: SHA\n")]
    [InlineData("version: 1.0.0\npath: a.exe\nsha512: dG9vIHNob3J0\n")]
    [InlineData("version: 1.0.0\npath: a.exe\n")]
    [InlineData("path: a.exe\nsha512: SHA\n")]
    [InlineData("version: nightly\npath: a.exe\nsha512: SHA\n")]
    public void AnElectronBuilderFileThatIsNotWhollyUsableIsRefused(string yml)
    {
        Assert.Null(VendorFeedUpdater.ParseLatestYml(yml.Replace("SHA", Sha(Setup)), new Uri(SignalFeed)));
    }

    [Theory]
    [InlineData(true, true, null, false, "/S /currentuser")]
    [InlineData(true, false, null, false, "/S /allusers")]
    [InlineData(true, true, null, true, "/currentuser")]
    [InlineData(true, true, @"D:\Apps\Signal", false, @"/S /currentuser /D=D:\Apps\Signal")]
    [InlineData(false, false, null, false, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /ALLUSERS")]
    [InlineData(false, true, @"D:\Chat", false, @"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /CURRENTUSER /DIR=D:\Chat")]
    [InlineData(false, true, null, true, "/SILENT /NORESTART /CURRENTUSER")]
    public void TheSwitchesAreTheInstallersOwnAndNsisFolderComesLast(bool nsis, bool perUser, string? directory, bool interactive, string expected) =>
        Assert.Equal(expected, string.Join(' ', VendorFeedUpdater.SetupArguments(nsis, perUser, directory, interactive)));
}
