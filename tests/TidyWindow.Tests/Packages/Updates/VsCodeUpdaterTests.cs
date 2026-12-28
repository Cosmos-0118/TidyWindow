using System.Net;
using System.Security.Cryptography;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Visual Studio Code has no updater program, so its official update service names the setup program, which is run only when its SHA-256, its Authenticode signature (the same Microsoft
/// that signed the installed Code.exe) and its own details all check out, while it is held open. A copy TidyWindow cannot tell for certain is left to WinGet.
/// </summary>
public sealed class VsCodeUpdaterTests : IDisposable
{
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string PF = @"C:\Program Files";
    private const string UserRoot = Local + @"\Programs\Microsoft VS Code";
    private const string SystemRoot = PF + @"\Microsoft VS Code";
    private const string DownloadUrl = "https://vscode.download.prss.microsoft.com/dbazure/download/stable/abc/VSCodeUserSetup-x64-1.150.0.exe";
    private const string Microsoft = "Microsoft Corporation";
    private static readonly byte[] Setup = "pretend this is the setup program"u8.ToArray();

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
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
            lock (Requests) Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request.RequestUri!));
        }
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-vscode-" + Guid.NewGuid().ToString("N"));
    private string TempRoot => Path.Combine(folder, "VendorUpdates");
    public VsCodeUpdaterTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Meta(string version = "1.150.0", string url = DownloadUrl, string? hash = null) =>
        $$"""{"url":"{{url}}","name":"{{version}}","version":"3f0e1d2c4b5a69788796a5b4c3d2e1f001122334","productVersion":"{{version}}","sha256hash":"{{hash ?? Sha(Setup)}}","supportsFastUpdate":true}""";

    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.Absolute);
        return response;
    }

    private static Server Default(string version = "1.150.0", string? hash = null) =>
        new(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta(version, hash: hash)) : Bytes(Setup));

    /// <summary>A PC with the given files, a product.json for each of <paramref name="texts"/>, and sub folders; the installed Code.exe is signed by <paramref name="installed"/>, the download by <paramref name="download"/>.</summary>
    private (VsCodeUpdater Updater, Recorder Runner, Server Http) Pc(IEnumerable<string> files, Dictionary<string, string>? texts = null, Dictionary<string, string[]>? folders = null, ushort? machine = 0x8664, bool admin = false,
        (InstallerSignature, string)? installed = null, (InstallerSignature, string)? download = null, string? details = "Visual Studio Code Microsoft Corporation VSCodeSetup.exe", Server? server = null, Func<string, bool>? link = null, int exit = 0)
    {
        var set = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runner = new Recorder { ExitCode = exit };
        var http = server ?? Default();
        var updater = new VsCodeUpdater(runner, new Host { IsAdministrator = admin })
        {
            LocalAppData = Local, ProgramFiles = PF, ProgramFilesX86 = @"C:\Program Files (x86)", TempRoot = TempRoot,
            FileExists = set.Contains,
            SubFolders = parent => folders is not null && folders.TryGetValue(parent, out var found) ? found : [],
            ReadText = path => texts is not null && texts.TryGetValue(path, out var text) ? text : null,
            ReadMachine = _ => machine, IsLink = link ?? (_ => false),
            // The setup is the one file under the run's own temporary folder; every other program is the installed one.
            Verify = path => path.StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase) ? download ?? (InstallerSignature.Valid, Microsoft) : installed ?? (InstallerSignature.Valid, Microsoft),
            Details = _ => details, Handler = () => http
        };
        return (updater, runner, http);
    }

    private static ManagedPackage Code(string? location = null, string id = "Microsoft.VisualStudioCode", string version = "1.149.0", string name = "Microsoft Visual Studio Code") =>
        new(ManagerKind.Winget, id, name, version, InstallLocation: location);

    private static string Product(string target, string quality = "stable") => $$"""{"nameShort":"Code","target":"{{target}}","quality":"{{quality}}"}""";

    private string[] Leftovers() => Directory.Exists(TempRoot) ? Directory.GetFileSystemEntries(TempRoot) : [];

    private async Task<CommandResult> RunAsync(VsCodeUpdater updater, ManagedPackage app, bool insiders = false, bool interactive = false)
    {
        var (plan, note) = updater.Plan(app, insiders, interactive);
        Assert.Null(note);
        Assert.NotNull(plan);
        return (await plan.InProcess!(null, default))!;
    }

    // ---- what is run, and how ----

    [Fact]
    public async Task AUserInstallWithTheSideBySideLayoutIsDownloadedVerifiedHeldAndRunWithoutLaunchingCode()
    {
        const string Commit = UserRoot + @"\3f0e1d2c4b";
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [Commit + @"\resources\app\product.json"] = Product("user") }, new() { [UserRoot] = [UserRoot + @"\bin", UserRoot + @"\locales", Commit] });
        var (plan, note) = pc.Updater.Plan(Code(UserRoot), insiders: false, interactive: false);

        Assert.Null(note);
        Assert.NotNull(plan);
        // No program of its own to run, and the update is complete when it returns.
        Assert.Equal("", plan.FileName);
        Assert.False(plan.Elevate);
        Assert.True(plan.InProcessWaits);
        Assert.Equal("its official update service", plan.InProcessMethod);

        var result = await plan.InProcess!(null, default);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal(["https://update.code.visualstudio.com/api/update/win32-x64-user/stable/latest", DownloadUrl], pc.Http.Requests);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/MERGETASKS=!runcode"], command.Arguments);
        Assert.True(command.ShellExecute);
        Assert.False(command.Elevate);
        Assert.StartsWith(TempRoot, command.FileName);
        Assert.True(pc.Runner.HeldWhileRunning);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task AnInteractiveUpdateShowsTheSetupAndStillDoesNotLaunchCode()
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") });

        await RunAsync(pc.Updater, Code(UserRoot), interactive: true);

        Assert.Equal(["/SILENT", "/NORESTART", "/MERGETASKS=!runcode"], Assert.Single(pc.Runner.Commands).Arguments);
    }

    [Theory]
    [InlineData(false, SystemRoot, "Code.exe", "system", "stable", "win32-x64/stable")]
    [InlineData(true, PF + @"\Microsoft VS Code Insiders", "Code - Insiders.exe", "system", "insider", "win32-x64/insider")]
    [InlineData(true, UserRoot + " Insiders", "Code - Insiders.exe", "user", "insider", "win32-x64-user/insider")]
    public async Task EveryKindOfInstallAsksTheUpdateServiceForItsOwnBuild(bool insiders, string root, string exe, string target, string quality, string expected)
    {
        var pc = Pc([root + @"\" + exe], new() { [root + @"\resources\app\product.json"] = Product(target, quality) });
        var app = Code(root, insiders ? "Microsoft.VisualStudioCode.Insiders" : "Microsoft.VisualStudioCode");

        var result = await RunAsync(pc.Updater, app, insiders);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"https://update.code.visualstudio.com/api/update/{expected}/latest", pc.Http.Requests[0]);
        Assert.Single(pc.Runner.Commands);
    }

    [Theory]
    [InlineData(UserRoot, "win32-x64-user")]
    [InlineData(SystemRoot, "win32-x64")]
    public async Task WithoutAProductFileTheFolderSaysWhetherItIsPerUserOrPerPc(string root, string platform)
    {
        var pc = Pc([root + @"\Code.exe"]);

        await RunAsync(pc.Updater, Code(root));

        Assert.Equal($"https://update.code.visualstudio.com/api/update/{platform}/stable/latest", pc.Http.Requests[0]);
    }

    [Fact]
    public async Task WithoutAnInstallLocationTheStandardFolderIsUsed()
    {
        var pc = Pc([SystemRoot + @"\Code.exe"], new() { [SystemRoot + @"\resources\app\product.json"] = Product("system") });
        await RunAsync(pc.Updater, Code());
        Assert.Contains("win32-x64/stable", pc.Http.Requests[0]);
    }

    [Theory]
    [InlineData((ushort)0xAA64, true, "win32-arm64-user")]
    [InlineData((ushort)0xAA64, false, "win32-arm64")]
    [InlineData((ushort)0x8664, true, "win32-x64-user")]
    public async Task TheProgramsOwnProcessorTypeDecidesWhichBuildIsAsked(ushort machine, bool user, string platform)
    {
        var root = user ? UserRoot : SystemRoot;
        var pc = Pc([root + @"\Code.exe"], new() { [root + @"\resources\app\product.json"] = Product(user ? "user" : "system") }, machine: machine);

        await RunAsync(pc.Updater, Code(root));

        Assert.Equal($"https://update.code.visualstudio.com/api/update/{platform}/stable/latest", pc.Http.Requests[0]);
    }

    [Theory]
    [InlineData((ushort)0x014C, "32-bit")]
    [InlineData(null, "could not be read")]
    public void A32BitOrUnreadableProgramIsLeftToWinget(ushort? machine, string reason)
    {
        var pc = Pc([UserRoot + @"\Code.exe"], machine: machine);
        var (plan, note) = pc.Updater.Plan(Code(UserRoot), false, false);
        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task AnUpToDateCodeIsReportedWithoutDownloadingAnything()
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") });

        var result = await RunAsync(pc.Updater, Code(UserRoot, version: "1.150.0"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("already up to date (1.150.0)", result.Output);
        Assert.Single(pc.Http.Requests);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
        // A newer installed version (an Insiders build ahead of the service's) is not "updated" backwards either.
        var ahead = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") });
        Assert.Equal(0, (await RunAsync(ahead.Updater, Code(UserRoot, version: "1.151.0"))).ExitCode);
        Assert.Empty(ahead.Runner.Commands);
    }

    [Fact]
    public async Task ASetupProgramThatFailsIsReportedAsItsOwnExitCode()
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, exit: 5);
        Assert.Equal(5, (await RunAsync(pc.Updater, Code(UserRoot))).ExitCode);
        Assert.Empty(Leftovers());
    }

    // ---- refused before anything is downloaded ----

    [Fact]
    public void APerUserCopyIsNeverUpdatedWhileTidyWindowRunsAsAdministratorButAPcWideCopyIs()
    {
        var user = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, admin: true);
        var (plan, note) = user.Updater.Plan(Code(UserRoot), false, false);
        Assert.Null(plan);
        Assert.Contains("administrator", note);
        Assert.Empty(user.Http.Requests);

        var system = Pc([SystemRoot + @"\Code.exe"], new() { [SystemRoot + @"\resources\app\product.json"] = Product("system") }, admin: true);
        Assert.NotNull(system.Updater.Plan(Code(SystemRoot), false, false).Plan);
    }

    [Fact]
    public void WhenBothAUserAndAPcWideCopyAreThereTheEntrysOwnNameSaysWhichOneOrNothingIsGuessed()
    {
        var pc = Pc([UserRoot + @"\Code.exe", SystemRoot + @"\Code.exe"], new()
        {
            [UserRoot + @"\resources\app\product.json"] = Product("user"), [SystemRoot + @"\resources\app\product.json"] = Product("system")
        });

        var (plan, note) = pc.Updater.Plan(Code(), false, false);
        Assert.Null(plan);
        Assert.Contains("nothing says which one", note);

        Assert.NotNull(pc.Updater.Plan(Code(id: @"ARP\User\X64\{771FD6B0-FA20-440A-A002-3B3BAC16DC50}_is1"), false, false).Plan);
        Assert.NotNull(pc.Updater.Plan(Code(name: "Microsoft Visual Studio Code (User)"), false, false).Plan);
        Assert.NotNull(pc.Updater.Plan(Code(id: @"ARP\Machine\X64\{EA457B21-F73E-494C-ACAB-524FDE069978}_is1"), false, false).Plan);
        // The registry's own folder settles it without any name.
        Assert.NotNull(pc.Updater.Plan(Code(SystemRoot), false, false).Plan);
    }

    [Fact]
    public void ACopyThatIsNotThereIsLeftToWinget()
    {
        var (plan, note) = Pc([]).Updater.Plan(Code(), false, false);
        Assert.Null(plan);
        Assert.Contains("was not found", note);
        Assert.Null(Pc([]).Updater.Plan(Code(@"D:\Nowhere"), false, false).Plan);
        Assert.Null(Pc([UserRoot + @"\Code.exe"]).Updater.Plan(Code("relative"), false, false).Plan);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Microsoft Corporation", "not signed")]
    [InlineData(InstallerSignature.Invalid, "Microsoft Corporation", "does not accept")]
    [InlineData(InstallerSignature.Revoked, "Microsoft Corporation", "revoked")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd", "not by Microsoft Corporation")]
    public void AnInstalledCodeThatMicrosoftDidNotSignIsNotTrustedAsTheAnchor(InstallerSignature signature, string signer, string reason)
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, installed: (signature, signer));

        var (plan, note) = pc.Updater.Plan(Code(UserRoot), false, false);

        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Empty(pc.Http.Requests);
    }

    [Fact]
    public void AnInstalledCodeThatIsALinkOrABuildOfAnotherQualityIsRefused()
    {
        var link = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, link: _ => true);
        Assert.Contains("link", link.Updater.Plan(Code(UserRoot), false, false).Note);

        // WinGet says Insiders; the folder's own record says it is the stable build.
        var wrong = Pc([UserRoot + @"\Code - Insiders.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user", "stable") });
        Assert.Contains("stable build", wrong.Updater.Plan(Code(UserRoot, "Microsoft.VisualStudioCode.Insiders"), true, false).Note);
    }

    // ---- refused after the download, before anything runs ----

    private async Task<CommandResult> RefusedAsync(Server? server = null, (InstallerSignature, string)? download = null, string? details = "Visual Studio Code Microsoft Corporation VSCodeSetup.exe", Func<string, bool>? link = null)
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, server: server, download: download, details: details, link: link);
        var result = await RunAsync(pc.Updater, Code(UserRoot));
        Assert.Equal(-1, result.ExitCode);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
        return result;
    }

    [Fact]
    public async Task ADownloadThatDoesNotMatchTheServicesSha256IsNeverRun()
    {
        var result = await RefusedAsync(Default(hash: new string('a', 64)));
        Assert.Contains("checksum", result.Error);
        // The match is exact, whatever the case it was written in.
        var upper = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") }, server: Default(hash: Sha(Setup).ToUpperInvariant()));
        Assert.Equal(0, (await RunAsync(upper.Updater, Code(UserRoot))).ExitCode);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Microsoft Corporation", "not signed")]
    [InlineData(InstallerSignature.Invalid, "Microsoft Corporation", "does not accept")]
    [InlineData(InstallerSignature.Revoked, "Microsoft Corporation", "revoked")]
    [InlineData(InstallerSignature.Unchecked, "Microsoft Corporation", "revocation")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd", "not by Microsoft Corporation")]
    [InlineData(InstallerSignature.Valid, "", "signer could not be read")]
    public async Task ADownloadThatMicrosoftDidNotSignWithAValidCertificateIsNeverRun(InstallerSignature signature, string signer, string reason)
    {
        var result = await RefusedAsync(download: (signature, signer));
        Assert.Contains(reason, result.Error);
    }

    [Fact]
    public async Task ASetupProgramWhoseDetailsDoNotNameVisualStudioCodeIsNeverRun()
    {
        Assert.Contains("do not name Visual Studio Code", (await RefusedAsync(details: "Some Other Product Microsoft Corporation")).Error);
        Assert.Contains("could not be read", (await RefusedAsync(details: null)).Error);
    }

    [Fact]
    public async Task ADownloadThatIsALinkIsNeverRun() =>
        Assert.Contains("link", (await RefusedAsync(link: path => path.EndsWith("VSCodeSetup.exe", StringComparison.OrdinalIgnoreCase))).Error);

    [Theory]
    [InlineData("http://download.example.invalid/VSCodeSetup.exe")]
    public async Task ADownloadRedirectedOffHttpsIsStopped(string target)
    {
        var result = await RefusedAsync(new Server(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta()) : uri.Scheme == "https" ? Redirect(target) : Bytes(Setup)));
        Assert.Contains("not HTTPS", result.Error);
    }

    [Fact]
    public async Task AnUpdateServiceAddressThatIsNotHttpsOrAMalformedAnswerIsRefusedBeforeDownloading()
    {
        Assert.Contains("not HTTPS", (await RefusedAsync(new Server(_ => Ok(Meta(url: "http://example.invalid/VSCodeSetup.exe"))))).Error);
        Assert.Contains("checksum", (await RefusedAsync(new Server(_ => Ok(Meta(hash: "not-a-hash"))))).Error);
        Assert.Contains("no usable version", (await RefusedAsync(new Server(_ => Ok("""{"url":"https://example.invalid/a.exe","sha256hash":"x"}""")))).Error);
        Assert.Contains("answered 503", (await RefusedAsync(new Server(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))).Error);
    }

    [Fact]
    public async Task ARedirectLoopStopsAfterEightHops()
    {
        var hops = 0;
        var result = await RefusedAsync(new Server(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta()) : Redirect($"https://example.invalid/{++hops}")));
        Assert.Contains("too many times", result.Error);
        Assert.Equal(9, hops);
    }

    [Fact]
    public async Task AnEmptyOrFailedDownloadIsRefusedAndTheTempFolderIsStillCleanedUp()
    {
        Assert.Contains("empty file", (await RefusedAsync(new Server(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta()) : Bytes([])))).Error);
        Assert.Contains("answered 500", (await RefusedAsync(new Server(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta()) : new HttpResponseMessage(HttpStatusCode.InternalServerError)))).Error);
        Assert.Contains("went wrong", (await RefusedAsync(new Server(uri => uri.Host == "update.code.visualstudio.com" ? Ok(Meta()) : throw new HttpRequestException("No network.")))).Error);
    }

    // ---- Cursor: an update service without a checksum ----

    private const string CursorRoot = Local + @"\Programs\cursor";
    private const string CursorFeed = "https://api2.cursor.sh/updates/api/update/win32-x64-user/cursor/0.0.0/0000000000000000000000000000000000000000/stable";
    private const string CursorDownload = "https://downloads.cursor.com/production/abc/win32/x64/user-setup/CursorUserSetup-x64-3.33.38.exe";
    private const string Anysphere = "Anysphere, Inc.";
    private const string CursorDetails = "Cursor Anysphere CursorSetup.exe";

    private static string CursorMeta(string? hash = null, string url = CursorDownload)
    {
        var checksum = hash is null ? "" : $",\"sha256hash\":\"{hash}\"";
        return "{\"version\":\"3.33.38\",\"url\":\"" + url + "\",\"productVersion\":\"3.33.38\"" + checksum + "}";
    }

    private static Server CursorServer(string? hash = null, string url = CursorDownload) => new(uri => uri.Host == "api2.cursor.sh" ? Ok(CursorMeta(hash, url)) : Bytes(Setup));

    private static ManagedPackage CursorApp(string? location = CursorRoot, string version = "3.30.0") => new(ManagerKind.Winget, "Anysphere.Cursor", "Cursor", version, InstallLocation: location);

    private (VsCodeUpdater Updater, Recorder Runner, Server Http) CursorPc(Server? server = null, string root = CursorRoot, (InstallerSignature, string)? installed = null, (InstallerSignature, string)? download = null,
        string? details = CursorDetails, bool admin = false) =>
        PcFor(root + @"\Cursor.exe", server ?? CursorServer(), installed ?? (InstallerSignature.Valid, Anysphere), download ?? (InstallerSignature.Valid, Anysphere), details, admin);

    private (VsCodeUpdater Updater, Recorder Runner, Server Http) PcFor(string exe, Server server, (InstallerSignature, string) installed, (InstallerSignature, string) download, string? details, bool admin = false) =>
        Pc([exe], server: server, installed: installed, download: download, details: details, admin: admin);

    private static async Task<CommandResult> RunProductAsync(VsCodeUpdater updater, ManagedPackage app, bool interactive = false)
    {
        var (plan, note) = updater.Plan(app, interactive);
        Assert.Null(note);
        Assert.NotNull(plan);
        return (await plan.InProcess!(null, default))!;
    }

    [Fact]
    public async Task CursorIsDownloadedWithoutAChecksumVerifiedBySignatureAndDetailsHeldAndRunWithoutLaunchingIt()
    {
        var pc = CursorPc();
        var (plan, note) = pc.Updater.Plan(CursorApp(), interactive: false);

        Assert.Null(note);
        Assert.Equal(("", "Cursor’s official update service", "its official update service"), (plan!.FileName, plan.Engine, plan.InProcessMethod));
        Assert.True(plan.InProcessWaits);
        Assert.False(plan.Background);

        var result = await plan.InProcess!(null, default);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal([CursorFeed, CursorDownload], pc.Http.Requests);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/MERGETASKS=!runcode"], command.Arguments);
        Assert.True(command.ShellExecute);
        Assert.False(command.Elevate);
        Assert.StartsWith(TempRoot, command.FileName);
        Assert.True(pc.Runner.HeldWhileRunning);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task AnInteractiveCursorUpdateShowsTheSetupAndThePerPcCopyAsksForThePerPcBuild()
    {
        var pc = CursorPc();
        await RunProductAsync(pc.Updater, CursorApp(), interactive: true);
        Assert.Equal(["/SILENT", "/NORESTART", "/MERGETASKS=!runcode"], Assert.Single(pc.Runner.Commands).Arguments);

        const string System = PF + @"\cursor";
        var wide = CursorPc(root: System);
        await RunProductAsync(wide.Updater, CursorApp(System));
        Assert.Equal("https://api2.cursor.sh/updates/api/update/win32-x64/cursor/0.0.0/0000000000000000000000000000000000000000/stable", wide.Http.Requests[0]);
    }

    [Fact]
    public async Task CursorInItsStandardFolderIsFoundWithoutAnInstallLocation()
    {
        var pc = CursorPc();
        var result = await RunProductAsync(pc.Updater, CursorApp(location: null));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(CursorFeed, pc.Http.Requests[0]);
    }

    [Theory]
    [InlineData("3.30.0", true)]
    [InlineData("3.33.38", false)]
    [InlineData("3.40.0", false)]
    public async Task ACurrentCursorIsNotDownloaded(string installed, bool downloads)
    {
        var pc = CursorPc();
        var result = await RunProductAsync(pc.Updater, CursorApp(version: installed));
        Assert.Equal(downloads, pc.Runner.Commands.Count == 1);
        if (!downloads) Assert.Contains("already up to date", result.Output);
    }

    [Theory]
    // The service still has the installed build, or one between it and WinGet's: either way only WinGet has what was offered.
    [InlineData("3.33.38")]
    [InlineData("3.30.0")]
    public async Task ACursorServiceThatIsBehindWinGetLeavesTheUpdateToWinGet(string installed)
    {
        var pc = CursorPc();
        var result = await RunProductAsync(pc.Updater, CursorApp(version: installed) with { AvailableVersion = "3.33.50" });
        Assert.True(result.LeaveToWinget);
        Assert.False(result.NoUpdateOffered);
        Assert.Equal("Cursor’s official update service has 3.33.38, but WinGet already lists 3.33.50, so TidyWindow used WinGet.", result.Output);
        Assert.Single(pc.Http.Requests);
        Assert.Empty(pc.Runner.Commands);
    }

    [Theory]
    [InlineData("3.30.0", "3.33.38", 1)]
    [InlineData("3.30.0", "3.31.0", 1)]
    [InlineData("3.33.38", null, 0)]
    public async Task ACursorServiceThatIsNotBehindWinGetIsStillTheOneThatAnswers(string installed, string? listed, int setups)
    {
        var pc = CursorPc();
        var result = await RunProductAsync(pc.Updater, CursorApp(version: installed) with { AvailableVersion = listed });
        Assert.False(result.LeaveToWinget);
        Assert.Equal(setups == 0, result.NoUpdateOffered);
        Assert.Equal(setups, pc.Runner.Commands.Count);
    }

    [Fact]
    public async Task ACursorChecksumTheServiceDoesGiveIsAlwaysCheckedAndAMalformedOneIsRefused()
    {
        var good = CursorPc(CursorServer(Sha(Setup)));
        Assert.Equal(0, (await RunProductAsync(good.Updater, CursorApp())).ExitCode);

        var wrong = CursorPc(CursorServer(new string('a', 64)));
        var mismatch = await RunProductAsync(wrong.Updater, CursorApp());
        Assert.Equal(-1, mismatch.ExitCode);
        Assert.Contains("checksum", mismatch.Error);
        Assert.Empty(wrong.Runner.Commands);

        var malformed = CursorPc(CursorServer("not-a-hash"));
        Assert.Contains("checksum", (await RunProductAsync(malformed.Updater, CursorApp())).Error);
        Assert.Empty(malformed.Runner.Commands);
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Anysphere, Inc.", "not signed")]
    [InlineData(InstallerSignature.Invalid, "Anysphere, Inc.", "does not accept")]
    [InlineData(InstallerSignature.Revoked, "Anysphere, Inc.", "revoked")]
    [InlineData(InstallerSignature.Unchecked, "Anysphere, Inc.", "revocation")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd", "not by Anysphere")]
    [InlineData(InstallerSignature.Valid, "", "signer could not be read")]
    public async Task ACursorDownloadThatAnysphereDidNotSignWithAValidCertificateIsNeverRunEvenWithoutAChecksum(InstallerSignature signature, string signer, string reason)
    {
        var pc = CursorPc(download: (signature, signer));
        var result = await RunProductAsync(pc.Updater, CursorApp());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(reason, result.Error);
        Assert.Empty(pc.Runner.Commands);
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData("Some Other Product Anysphere", "do not name Cursor")]
    [InlineData(null, "could not be read")]
    public async Task ACursorSetupWhoseDetailsDoNotNameCursorIsNeverRun(string? details, string reason)
    {
        var pc = CursorPc(details: details);
        var result = await RunProductAsync(pc.Updater, CursorApp());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(reason, result.Error);
        Assert.Empty(pc.Runner.Commands);
    }

    [Fact]
    public async Task ACursorDownloadRedirectedOffHttpsOrOverAPlainAddressIsStopped()
    {
        var redirected = CursorPc(new Server(uri => uri.Host == "api2.cursor.sh" ? Ok(CursorMeta()) : uri.Scheme == "https" ? Redirect("http://download.example.invalid/CursorSetup.exe") : Bytes(Setup)));
        Assert.Contains("not HTTPS", (await RunProductAsync(redirected.Updater, CursorApp())).Error);
        Assert.Empty(redirected.Runner.Commands);

        var plain = CursorPc(CursorServer(url: "http://downloads.cursor.com/CursorUserSetup.exe"));
        Assert.Contains("not HTTPS", (await RunProductAsync(plain.Updater, CursorApp())).Error);
        Assert.Empty(plain.Http.Requests.Skip(1));
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Anysphere, Inc.", "not signed")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd", "not by Anysphere")]
    public void AnInstalledCursorThatAnysphereDidNotSignIsLeftToWingetBeforeAnythingIsDownloaded(InstallerSignature signature, string signer, string reason)
    {
        var pc = CursorPc(installed: (signature, signer));
        var (plan, note) = pc.Updater.Plan(CursorApp(), interactive: false);
        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
        Assert.Empty(pc.Http.Requests);
    }

    [Fact]
    public void APerUserCursorIsNeverUpdatedWhileTidyWindowRunsAsAdministratorAndAnUnknownIdIsNotThisUpdaters()
    {
        Assert.Contains("administrator", CursorPc(admin: true).Updater.Plan(CursorApp(), false).Note);
        var pc = CursorPc();
        var (unknown, silent) = pc.Updater.Plan(new(ManagerKind.Winget, "Anysphere.Other", "Other", "1.0"), false);
        Assert.Null(unknown);
        Assert.Null(silent);
        // A Cursor that is not in the folder it says (or at all) is left alone too.
        Assert.Contains("was not found", Pc([]).Updater.Plan(CursorApp(), false).Note);
    }

    // ---- Windsurf: its own version number and a rebranded installer ----

    private const string WindsurfRoot = Local + @"\Programs\Windsurf";
    private const string WindsurfFeed = "https://windsurf-stable.codeium.com/api/update/win32-x64-user/stable/latest";
    private const string WindsurfDownload = "https://windsurf-stable.codeiumdata.com/win32-x64-user/stable/abc/DevinUserSetup-x64-3.16.16.exe";
    private const string Cognition = "Cognition, Inc.";
    // Since the rebrand the installer's own details say Devin, not Windsurf.
    private const string DevinDetails = "Devin Cognition DevinSetup.exe";

    private static string WindsurfMeta(string? hash = "", string? windsurfVersion = "3.16.16", string productVersion = "1.141.2", string url = WindsurfDownload)
    {
        var own = windsurfVersion is null ? "" : $",\"windsurfVersion\":\"{windsurfVersion}\"";
        var checksum = hash is null ? "" : $",\"sha256hash\":\"{(hash.Length == 0 ? Sha(Setup) : hash)}\"";
        return "{\"url\":\"" + url + "\",\"productVersion\":\"" + productVersion + "\"" + own + checksum + "}";
    }

    private static Server WindsurfServer(string? hash = "", string? windsurfVersion = "3.16.16", string productVersion = "1.141.2") =>
        new(uri => uri.Host == "windsurf-stable.codeium.com" ? Ok(WindsurfMeta(hash, windsurfVersion, productVersion)) : Bytes(Setup));

    private static ManagedPackage WindsurfApp(string version = "3.15.0", string? location = WindsurfRoot) => new(ManagerKind.Winget, "Codeium.Windsurf", "Windsurf", version, InstallLocation: location);

    private (VsCodeUpdater Updater, Recorder Runner, Server Http) WindsurfPc(Server? server = null, (InstallerSignature, string)? installed = null, (InstallerSignature, string)? download = null, string? details = DevinDetails) =>
        PcFor(WindsurfRoot + @"\Windsurf.exe", server ?? WindsurfServer(), installed ?? (InstallerSignature.Valid, Cognition), download ?? (InstallerSignature.Valid, Cognition), details);

    [Fact]
    public async Task WindsurfsOwnVersionDecidesWhetherItIsCurrentNotTheVsCodeItIsBuiltOn()
    {
        // productVersion (1.141.2) is older than the installed 3.15.0: only windsurfVersion (3.16.16) says there is anything to install.
        var pc = WindsurfPc();
        var (plan, note) = pc.Updater.Plan(WindsurfApp(), interactive: false);
        Assert.Null(note);
        Assert.Equal("Windsurf’s official update service", plan!.Engine);

        var result = await plan.InProcess!(null, default);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal([WindsurfFeed, WindsurfDownload], pc.Http.Requests);
        var command = Assert.Single(pc.Runner.Commands);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/MERGETASKS=!runcode"], command.Arguments);
        Assert.True(pc.Runner.HeldWhileRunning);
        Assert.Empty(Leftovers());

        // Already at windsurfVersion: current, nothing downloaded.
        var current = WindsurfPc();
        var up = await RunProductAsync(current.Updater, WindsurfApp("3.16.16"));
        Assert.Contains("already up to date (3.16.16)", up.Output);
        Assert.Empty(current.Runner.Commands);
        Assert.Single(current.Http.Requests);
    }

    [Fact]
    public async Task WithoutAWindsurfVersionTheProductVersionIsUsed()
    {
        var pc = WindsurfPc(WindsurfServer(windsurfVersion: null, productVersion: "3.16.16"));
        Assert.Equal(0, (await RunProductAsync(pc.Updater, WindsurfApp())).ExitCode);
        Assert.Single(pc.Runner.Commands);
    }

    [Fact]
    public async Task AWindsurfSetupMustMatchTheChecksumTheServiceGaveAndThereMustBeOne()
    {
        var wrong = WindsurfPc(WindsurfServer(new string('a', 64)));
        var mismatch = await RunProductAsync(wrong.Updater, WindsurfApp());
        Assert.Equal(-1, mismatch.ExitCode);
        Assert.Contains("checksum", mismatch.Error);
        Assert.Empty(wrong.Runner.Commands);

        // Windsurf's service always gives one: an answer without it (or with a malformed one) is refused.
        foreach (var hash in new string?[] { null, "not-a-hash" })
        {
            var pc = WindsurfPc(WindsurfServer(hash));
            var result = await RunProductAsync(pc.Updater, WindsurfApp());
            Assert.Contains("no usable SHA-256", result.Error);
            Assert.Single(pc.Http.Requests);
            Assert.Empty(pc.Runner.Commands);
        }
    }

    [Theory]
    [InlineData("Exafunction, Inc.")]
    [InlineData("Codeium, Inc.")]
    [InlineData("Cognition AI, Inc.")]
    public async Task AnyOfWindsurfsThreeSignersIsAcceptedWhenInstalledAndDownloadAgree(string signer)
    {
        var pc = WindsurfPc(installed: (InstallerSignature.Valid, signer), download: (InstallerSignature.Valid, signer), details: "Windsurf Setup");
        Assert.Equal(0, (await RunProductAsync(pc.Updater, WindsurfApp())).ExitCode);
    }

    [Fact]
    public async Task AWindsurfSetupSignedByADifferentCompanyThanTheInstalledCopyOrByAStrangerIsNeverRun()
    {
        // Both are names Windsurf has been signed under, but not the same company as the installed program.
        var changed = WindsurfPc(installed: (InstallerSignature.Valid, "Exafunction, Inc."), download: (InstallerSignature.Valid, Cognition));
        var result = await RunProductAsync(changed.Updater, WindsurfApp());
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("but the installed Windsurf is signed by", result.Error);
        Assert.Empty(changed.Runner.Commands);

        var stranger = WindsurfPc(download: (InstallerSignature.Valid, "Somebody Else Ltd"));
        Assert.Contains("not by Exafunction or Codeium or Cognition", (await RunProductAsync(stranger.Updater, WindsurfApp())).Error);
        Assert.Empty(stranger.Runner.Commands);

        var unsigned = WindsurfPc(download: (InstallerSignature.Unsigned, ""));
        Assert.Contains("not signed", (await RunProductAsync(unsigned.Updater, WindsurfApp())).Error);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void AnInstalledWindsurfThatItsCompanyDidNotSignIsLeftToWinget()
    {
        var pc = WindsurfPc(installed: (InstallerSignature.Valid, "Somebody Else Ltd"));
        var (plan, note) = pc.Updater.Plan(WindsurfApp(), false);
        Assert.Null(plan);
        Assert.Contains("not by Exafunction or Codeium or Cognition", note);
        Assert.Empty(pc.Http.Requests);
    }

    // ---- wired into the app's own updaters ----

    [Theory]
    [InlineData("Anysphere.Cursor", "Cursor’s official update service")]
    [InlineData("Codeium.Windsurf", "Windsurf’s official update service")]
    public async Task NativeUpdateHandsCursorAndWindsurfToTheirUpdaters(string id, string engine)
    {
        var root = id == "Anysphere.Cursor" ? CursorRoot : WindsurfRoot;
        var pc = id == "Anysphere.Cursor" ? CursorPc() : WindsurfPc();
        var native = new NativeUpdate(pc.Runner, new Host()) { VsCode = pc.Updater };
        var app = new ManagedPackage(ManagerKind.Winget, id, id, "1.0.0", InstallLocation: root);

        Assert.True(NativeUpdate.Handles(id));
        var (plan, note) = await native.PlanAsync(app, interactive: false, default);

        Assert.Null(note);
        Assert.Equal(("", engine), (plan!.FileName, plan.Engine));
        Assert.Null((await native.PlanAsync(app with { Manager = ManagerKind.Scoop }, false, default)).Plan);
    }

    [Fact]
    public async Task NativeUpdateHandsVsCodeToItsUpdaterAndOnlyForAWingetInstalledApp()
    {
        var pc = Pc([UserRoot + @"\Code.exe"], new() { [UserRoot + @"\resources\app\product.json"] = Product("user") });
        var native = new NativeUpdate(pc.Runner, new Host()) { VsCode = pc.Updater };

        var (plan, note) = await native.PlanAsync(Code(UserRoot), interactive: false, default);

        Assert.Null(note);
        Assert.Equal("", plan!.FileName);
        Assert.Equal(("Visual Studio Code’s official update service", false), (plan.Engine, plan.Background));
        var (insiders, _) = await native.PlanAsync(Code(UserRoot, "Microsoft.VisualStudioCode.Insiders"), false, default);
        Assert.Null(insiders);
        // A catalog-matched registry entry is the same app, and no other manager's package is touched.
        var arp = Code(UserRoot, @"ARP\User\X64\{771FD6B0-FA20-440A-A002-3B3BAC16DC50}_is1") with { CatalogId = "Microsoft.VisualStudioCode" };
        Assert.NotNull((await native.PlanAsync(arp, false, default)).Plan);
        Assert.Null((await native.PlanAsync(Code(UserRoot) with { Manager = ManagerKind.Scoop }, false, default)).Plan);
    }
}
