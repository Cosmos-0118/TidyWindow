using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum PackageHostAction { Install, Upgrade, Uninstall }

/// <summary>
/// One package manager operation that needs administrator rights, as fields. The helper never receives a command line: it checks every field, finds the
/// manager's program itself in a place only administrators can change, and builds the argument list from these fields.
/// </summary>
/// <param name="Source">WinGet's <c>winget</c> or <c>msstore</c> source. Required to install or upgrade with WinGet, optional to uninstall, and never set for Chocolatey.</param>
/// <param name="Version">WinGet uninstall only: the one installed version to remove.</param>
/// <param name="AllVersions">WinGet uninstall only: every installed copy goes.</param>
/// <param name="ProductCode">WinGet uninstall only: the key of one installed copy's list entry, used instead of the package id.</param>
/// <param name="IncludeUnknown">WinGet upgrade only: an installed version WinGet cannot read must not make it refuse.</param>
/// <param name="Force">WinGet install only: the Store's copy over an existing one.</param>
/// <param name="Companions">Chocolatey uninstall only: <c>Id.install</c>, <c>Id.portable</c> or <c>Id.commandline</c>, named in the same command so Chocolatey does not stop to ask whether to remove them too.</param>
public sealed record PackageRequest(ManagerKind Manager, PackageHostAction Action, string Id, string? Source = null, string? Version = null, bool AllVersions = false,
    string? ProductCode = null, bool Interactive = false, bool IncludeUnknown = false, bool Force = false, IReadOnlyList<string>? Companions = null);

/// <summary>An elevated install, repair or update of a package manager itself. The helper loads the recovery scripts from its own copy of TidyWindow.Core.</summary>
/// <param name="Job">The recovery job folder, which the app made under the account's own recovery folder.</param>
public sealed record RecoveryRequest(ManagerKind Manager, bool Update, ManagerProblem Problem, string Job);

/// <summary>The helper refused or could not carry out a request. The reason is plain words for the person.</summary>
public sealed class PackageHostException(string message) : InvalidOperationException(message);

public sealed record PackagePlan(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout);

/// <summary>
/// Turns a request into the one command the helper runs, or refuses it. Nothing from the app's side names a program or a script: the manager's program is
/// found here, in a place only administrators can change, and the arguments and scripts come from this code.
/// </summary>
public partial class PackagePlanner
{
    /// <summary>The longest an install, update or uninstall may run. See <see cref="PackageService.OperationTimeout"/>.</summary>
    public static readonly TimeSpan MaxOperation = TimeSpan.FromHours(2);
    public static readonly TimeSpan RecoveryTimeout = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^[\w{][\w{}.() \-]{0,127}$")]
    private static partial Regex Code();
    [GeneratedRegex(@"^\d{8}-\d{6}-[0-9a-f]{32}$")]
    private static partial Regex JobName();

    private readonly Func<ManagerLocation> chocolatey;
    private readonly Func<string, string?> protectedProblem;
    private readonly Func<string?> accountProblem;
    private readonly Func<string?> winget;
    private readonly Func<string, (string FileName, string? Problem)> resolve;
    private readonly string windowsPowerShell;
    private readonly string recoveryRoot;

    /// <param name="chocolatey">Where the PC-wide Chocolatey is. The default reads the Machine setting, which only administrators can change.</param>
    /// <param name="protectedProblem">Why a program must not run with administrator rights, or null (<see cref="ElevatedProgram.ProtectedPathProblem"/>).</param>
    /// <param name="accountProblem">Why this account's own Chocolatey setting rules Chocolatey out (<see cref="ManagerLocations.ChocolateyAccountProblem"/>).</param>
    /// <param name="winget">WinGet inside the App Installer package, or null (<see cref="ElevatedProgram.Winget"/>).</param>
    /// <param name="resolve">The program to run with administrator rights and the reason it must not be (<see cref="ElevatedProgram.Resolve(string)"/>).</param>
    /// <param name="recoveryRoot">The folder recovery jobs are made in for this account.</param>
    public PackagePlanner(Func<ManagerLocation>? chocolatey = null, Func<string, string?>? protectedProblem = null, Func<string?>? accountProblem = null, Func<string?>? winget = null,
        Func<string, (string FileName, string? Problem)>? resolve = null, string? windowsPowerShell = null, string? recoveryRoot = null)
    {
        this.chocolatey = chocolatey ?? (() => new ManagerLocations().Get(ManagerKind.Chocolatey));
        this.protectedProblem = protectedProblem ?? ElevatedProgram.ProtectedPathProblem;
        this.accountProblem = accountProblem ?? (() => new ManagerLocations().ChocolateyAccountProblem());
        this.winget = winget ?? ElevatedProgram.Winget;
        this.resolve = resolve ?? ElevatedProgram.Resolve;
        this.windowsPowerShell = windowsPowerShell ?? ElevatedProgram.WindowsPowerShell;
        this.recoveryRoot = recoveryRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Recovery");
    }

    public virtual PackagePlan Package(PackageRequest? request, int timeoutMs = 0)
    {
        if (request is null) throw new PackageHostException("That request was not understood.");
        var arguments = Arguments(request);
        var timeout = timeoutMs <= 0 ? MaxOperation : TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, (int)MaxOperation.TotalMilliseconds));
        return new(Executable(request.Manager), arguments, timeout);
    }

    /// <summary>The argument list for a request, or an exception saying what is wrong with it. This is the whole of what the helper will pass to a package manager.</summary>
    /// <exception cref="PackageHostException">A field is missing, unsafe, or not allowed for this manager and action.</exception>
    public static IReadOnlyList<string> Arguments(PackageRequest request)
    {
        if (!Enum.IsDefined(request.Manager) || request.Manager == ManagerKind.Scoop) throw new PackageHostException("Only Chocolatey and WinGet operations run with administrator rights here.");
        if (!Enum.IsDefined(request.Action)) throw new PackageHostException("That operation is not one the helper runs.");
        var choco = request.Manager == ManagerKind.Chocolatey;
        var winget = !choco;
        var action = request.Action;
        var uninstall = action == PackageHostAction.Uninstall;
        if (request.Id is null || request.Id.Equals("all", StringComparison.OrdinalIgnoreCase) || !(action == PackageHostAction.Install ? PackageOutputParser.IsSafeId(request.Id) : PackageOutputParser.IsSafeInstalledId(request.Id)))
            throw new PackageHostException("The package identifier is incomplete or invalid.");
        var source = request.Source?.Trim().ToLowerInvariant();
        if (request.Source is not null && source is not ("winget" or "msstore")) throw new PackageHostException("That package source is not one the helper uses.");
        if (choco && (source is not null || request.Version is not null || request.AllVersions || request.ProductCode is not null || request.Interactive || request.IncludeUnknown || request.Force))
            throw new PackageHostException("Those options are not used with Chocolatey.");
        if (winget && source is null && action != PackageHostAction.Uninstall) throw new PackageHostException("WinGet needs the source to use.");
        if ((request.Version is not null || request.AllVersions || request.ProductCode is not null) && !(winget && uninstall)) throw new PackageHostException("Those options only apply to a WinGet uninstall.");
        if (request.IncludeUnknown && !(winget && action == PackageHostAction.Upgrade)) throw new PackageHostException("That option only applies to a WinGet upgrade.");
        if (request.Force && !(winget && action == PackageHostAction.Install)) throw new PackageHostException("That option only applies to a WinGet install.");
        if (request.Version is not null && (request.AllVersions || request.ProductCode is not null || ManagedPackage.UsableVersion(request.Version) is null)) throw new PackageHostException("The version is not one WinGet can match.");
        if (request.ProductCode is not null && (request.AllVersions || source is not null || !Code().IsMatch(request.ProductCode))) throw new PackageHostException("The product code is invalid.");

        var companions = Companions(request, choco, uninstall);
        if (choco) return [action switch { PackageHostAction.Install => "install", PackageHostAction.Upgrade => "upgrade", _ => "uninstall" }, request.Id, .. companions, "--yes", "--no-progress",
            .. (action == PackageHostAction.Install ? new[] { "--source=https://community.chocolatey.org/api/v2/" } : [])];

        var agreements = new[] { "--accept-package-agreements", "--accept-source-agreements" };
        var quiet = request.Interactive && uninstall ? "--interactive" : "--disable-interactivity";
        IReadOnlyList<string> arguments = action switch
        {
            PackageHostAction.Install => ["install", "--id", request.Id, "--exact", "--source", source!, .. (request.Force ? new[] { "--force" } : []), .. agreements, "--disable-interactivity"],
            PackageHostAction.Upgrade => ["upgrade", "--id", request.Id, "--exact", "--source", source!, .. (request.IncludeUnknown ? new[] { "--include-unknown" } : []), .. agreements, "--disable-interactivity"],
            _ when request.ProductCode is { } code => ["uninstall", "--product-code", code, "--accept-source-agreements", quiet],
            _ => ["uninstall", "--id", request.Id, "--exact", .. (source is null ? [] : new[] { "--source", source }), .. (request.Version is { } version ? new[] { "--version", version } : []),
                .. (request.AllVersions ? new[] { "--all-versions" } : []), "--accept-source-agreements", quiet]
        };
        // The same as the unelevated run: WinGet is let show its installer's own window, which the helper's hidden console does not stop.
        return request.Interactive && !uninstall ? [.. arguments, "--interactive"] : arguments;
    }

    /// <summary>
    /// The companions of a Chocolatey uninstall. Chocolatey asks whether to remove <c>Id.install</c> too and ignores <c>--yes</c> for that question; naming them up front is the same as answering yes.
    /// Only those three ids derived from the request's own package are accepted, so this can never remove an unrelated package.
    /// </summary>
    private static string[] Companions(PackageRequest request, bool choco, bool uninstall)
    {
        if (request.Companions is not { Count: > 0 } list) return [];
        if (!(choco && uninstall)) throw new PackageHostException("Companion packages only apply to a Chocolatey uninstall.");
        if (list.Count > InstallationOutput.ChocolateyCompanionSuffixes.Count) throw new PackageHostException("Too many companion packages.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var companion in list)
        {
            if (companion is null || companion.Equals("all", StringComparison.OrdinalIgnoreCase) || !PackageOutputParser.IsSafeInstalledId(companion)
                || !InstallationOutput.IsChocolateyCompanionOf(request.Id, companion) || !seen.Add(companion))
                throw new PackageHostException("A companion package is invalid or not one of this package's own.");
        }
        return [.. list];
    }

    /// <summary>
    /// The request, when the helper would build exactly <paramref name="arguments"/> from it, and null otherwise. The app builds its command line its own way, so this keeps the two from
    /// drifting apart: a command whose request the helper would read differently is left to run in a separate administrator window rather than as something else.
    /// </summary>
    public static PackageRequest? Matching(PackageRequest request, IReadOnlyList<string> arguments)
    {
        try { return Arguments(request).SequenceEqual(arguments) ? request : null; }
        catch (PackageHostException) { return null; }
    }

    public virtual PackagePlan Recover(RecoveryRequest? request)
    {
        if (request is null) throw new PackageHostException("That request was not understood.");
        if (!Enum.IsDefined(request.Manager) || !Enum.IsDefined(request.Problem)) throw new PackageHostException("That request was not understood.");
        var allowed = request.Manager == ManagerKind.Chocolatey || request.Manager == ManagerKind.Winget && !request.Update && request.Problem == ManagerProblem.Source;
        if (!allowed) throw new PackageHostException("That recovery does not run with administrator rights.");
        var job = Job(request.Job);
        var choco = request.Manager == ManagerKind.Chocolatey;
        var location = choco ? chocolatey() : new ManagerLocations().Get(ManagerKind.Winget);
        string executable;
        if (choco)
        {
            if (accountProblem() is { } account) throw new PackageHostException(account);
            CheckRoot(location.Root);
            var program = Path.Combine(location.Root, "bin", "choco.exe");
            // Installing or repairing may be what creates choco.exe, so it only has to be trustworthy when it is there; the script checks the PC-wide folder itself.
            executable = File.Exists(program) ? (protectedProblem(program) is null ? program : "") : "";
        }
        else executable = winget() ?? "";
        var script = ManagerRecoveryService.RecoveryScript(request.Manager, request.Update, request.Update ? "Update" : request.Problem.ToString(), location.Root, location.Configuration, job, executable, windowsPowerShell, elevate: true);
        return new(windowsPowerShell, ManagerRecoveryService.PowerShellArguments(script), RecoveryTimeout);
    }

    private static void CheckRoot(string root)
    {
        try { ManagerLocations.ValidateRoot(root); }
        catch (InvalidOperationException ex) { throw new PackageHostException(ex.Message); }
    }

    /// <summary>The program for a manager, found here and never taken from the app.</summary>
    private string Executable(ManagerKind kind)
    {
        if (kind == ManagerKind.Chocolatey)
        {
            if (accountProblem() is { } account) throw new PackageHostException(account);
            var root = chocolatey().Root;
            CheckRoot(root);
            var program = Path.Combine(root, "bin", "choco.exe");
            if (protectedProblem(program) is { } problem) throw new PackageHostException(problem);
            return program;
        }
        var found = winget() ?? throw new PackageHostException("WinGet's App Installer package was not found for this account, so TidyWindow will not run WinGet with administrator rights.");
        var (file, reason) = resolve(found);
        if (reason is not null) throw new PackageHostException(reason);
        return file;
    }

    /// <summary>The job folder: one the app made directly under this account's recovery folder, named the way jobs are, and a real folder rather than a link.</summary>
    private string Job(string? job)
    {
        if (string.IsNullOrWhiteSpace(job) || job.IndexOfAny(Path.GetInvalidPathChars()) >= 0) throw new PackageHostException("The recovery folder is invalid.");
        string root, full;
        try
        {
            root = Path.GetFullPath(recoveryRoot).TrimEnd('\\', '/');
            full = Path.GetFullPath(Path.IsPathRooted(job) ? job : Path.Combine(root, job)).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { throw new PackageHostException("The recovery folder is invalid."); }
        if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase) || !JobName().IsMatch(Path.GetFileName(full)))
            throw new PackageHostException("The recovery folder is not one TidyWindow made for this account.");
        var info = new DirectoryInfo(full);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null) throw new PackageHostException("The recovery folder is missing or is a link.");
        return full;
    }
}

/// <summary>
/// What the app sends. "hello" greets, "package" and "recover" carry a structured request, "stop-package-services" and "start-package-services" carry package full names (see
/// <see cref="PackageServiceOps"/>), "cancel" stops what is running, "bye" ends the helper.
/// </summary>
public sealed record PackageMessage(string Op, PackageRequest? Package = null, RecoveryRequest? Recovery = null, int TimeoutMs = 0, ServiceRequest? Services = null);

/// <summary>
/// The elevated side of package operations. It runs one Chocolatey or WinGet operation, or one recovery of those managers, from fields it checks and turns into a
/// command itself, hidden and with its output sent back line by line. It cannot be asked to run anything else, and it leaves by itself when idle. Because it
/// runs with administrator rights it can end what it started, and a stop from the app does.
/// </summary>
public static class PackageHost
{
    public const string Command = "--package";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    /// <param name="planner">What a request becomes. Replaceable in tests.</param>
    /// <param name="runner">Starts the command. The default starts it hidden with its output captured; replaceable in tests.</param>
    /// <param name="services">What stops and starts the Windows services of a package. The default works on this PC's services; replaceable in tests.</param>
    public static async Task<int> RunAsync(string[] args, PackagePlanner? planner = null, ICommandRunner? runner = null, Func<bool>? isAdministrator = null, TimeSpan? idle = null, PackageServiceOps? services = null)
    {
        if (args.Length < 2 || args[0] != Command) return 64;
        if (!OperatingSystem.IsWindows() && runner is null) return 66;
        planner ??= new();
        runner ??= new ProcessRunner();
        if (services is null && OperatingSystem.IsWindows()) services = new PackageServiceOps(new WindowsServiceBackend());
        isAdministrator ??= () => OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        var gate = new object();
        // The app ending (even by a crash, which leaves the pipe open if something else holds it) and Windows closing this program stop whatever is running.
        using var lifetime = new HelperLifetime(pipe);

        void Send(FixEvent value)
        {
            try { lock (gate) writer.WriteLine(JsonSerializer.Serialize(value, Json)); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        var admin = false;
        Task<string?>? pending = null;
        while (true)
        {
            // A read that loses to the idle timer is abandoned; when the pipe closes under it, that failure is expected.
            var read = (pending ?? reader.ReadLineAsync(lifetime.Token)).ObserveFaults();
            pending = null;
            var first = await Task.WhenAny(read, Task.Delay(idle ?? TimeSpan.FromMinutes(5))).ConfigureAwait(false);
            if (first != read) return 0;
            string? line;
            try { line = await read.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return 0; }
            if (line is null) return 0;
            PackageMessage? message;
            try { message = JsonSerializer.Deserialize<PackageMessage>(line, Json); }
            catch (JsonException) { message = null; }
            if (message is null) { Send(new("fail", Error: "That request was not understood.")); continue; }

            switch (message.Op)
            {
                case "bye": return 0;
                // A cancel that arrived while an operation ran was already acted on; there is nothing to answer.
                case "cancel": break;
                case "hello": admin = isAdministrator(); Send(new(admin ? "ok" : "fail", Error: admin ? "" : "The helper did not get administrator permission.")); break;
                case "package" or "recover" when admin:
                    PackagePlan plan;
                    try { plan = message.Op == "package" ? planner.Package(message.Package, message.TimeoutMs) : planner.Recover(message.Recovery); }
                    catch (PackageHostException ex) { Send(new("fail", Error: ex.Message)); break; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Send(new("fail", Error: ex.Message)); break; }
                    // While it runs, anything arriving on the pipe (a cancel, or the app closing) stops it, and the whole tree it started goes with it.
                    using (var cancel = new CancellationTokenSource())
                    {
                        pending = reader.ReadLineAsync(lifetime.Token);
                        _ = pending.ContinueWith(_ => { try { cancel.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
                        try
                        {
                            var command = new CommandSpec(plan.FileName, plan.Arguments, plan.Timeout)
                            {
                                Progress = new Reporter(output => Send(new("out", output.Text, output.Kind))),
                                CloseStandardInput = true,
                                WorkingDirectory = Environment.SystemDirectory
                            };
                            var result = await runner.RunAsync(command, cancel.Token).ConfigureAwait(false);
                            Send(new("done", result.Output, Code: result.ExitCode, Error: result.Error));
                        }
                        catch (TimeoutException) { Send(new("timeout")); }
                        catch (OperationCanceledException) { Send(new("cancelled")); }
                        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException) { Send(new("fail", Error: ex.Message)); }
                        // Whatever else goes wrong must be reported, not end the helper: a helper that just vanishes tells the person nothing.
                        catch (Exception ex) { Send(new("fail", Error: "The operation could not be run: " + ex.Message)); }
                    }
                    break;
                case "stop-package-services" or "start-package-services" when admin && services is not null:
                    try
                    {
                        var request = message.Services;
                        var reply = await Task.Run(() => message.Op == "stop-package-services" ? services.Stop(request) : services.Start(request)).ConfigureAwait(false);
                        Send(new("done", JsonSerializer.Serialize(reply, Json)));
                    }
                    catch (PackageHostException ex) { Send(new("fail", Error: ex.Message)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception) { Send(new("fail", Error: "The services could not be changed: " + ex.Message)); }
                    break;
                default: Send(new("fail", Error: "That request was not understood.")); break;
            }
        }
    }

    private sealed class Reporter(Action<CommandOutput> report) : IProgress<CommandOutput>
    {
        public void Report(CommandOutput value) => report(value);
    }
}

/// <summary>
/// The app side: starts the helper through the Windows permission prompt once, keeps it for the operations that follow, sends each as fields, and passes its output on as it
/// arrives. A queue of several Chocolatey operations therefore asks for permission once, not once for each.
/// </summary>
/// <param name="replyTimeout">How long the helper gets to answer a greeting. A connected helper answers at once; silence means it died, or something else holds the pipe.</param>
public sealed class PackageSession(Func<string, Task> launch, TimeSpan? replyTimeout = null) : IDisposable
{
    private readonly TimeSpan replyTimeout = replyTimeout ?? TimeSpan.FromSeconds(15);
    /// <summary>The longest a helper that has connected may take to read one line, which it does at once; a helper that does not has stopped reading.</summary>
    private static readonly TimeSpan WriteLimit = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim one = new(1, 1);
    private readonly object gate = new();
    private NamedPipeServerStream? pipe;
    private PipeLineReader? reader;
    private StreamWriter? writer;

    public bool IsOpen => pipe is { IsConnected: true };

    public static PackageSession Elevated(string helperPath) => new(name => HelperPipe.LaunchElevated(helperPath, PackageHost.Command, name));

    /// <summary>
    /// Asks for permission and connects, or makes sure the helper from last time is still there. The helper leaves by itself after five idle minutes, and a pipe only shows that once
    /// something is written to it, so a greeting goes first. Throws <see cref="OperationCanceledException"/> if the person says no.
    /// </summary>
    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        await one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PipeLineReader? input; StreamWriter? output;
            lock (gate) { input = reader; output = writer; }
            if (IsOpen && input is not null && output is not null && await GreetAsync(input, output, cancellationToken).ConfigureAwait(false) is { Type: "ok" }) return;
            Close();
            var name = HelperPipe.NewName("package");
            var server = HelperPipe.CreateServer(name);
            try
            {
                var launched = Task.Run(() => launch(name), CancellationToken.None);
                if (!await HelperPipe.ConnectedFirstAsync(server, launched, cancellationToken).ConfigureAwait(false))
                {
                    await launched.ConfigureAwait(false);
                    throw new IOException("The administrator helper stopped before it could connect.");
                }
                var fresh = new PipeLineReader(server);
                var toHelper = new StreamWriter(server) { AutoFlush = true };
                var reply = await GreetAsync(fresh, toHelper, cancellationToken).ConfigureAwait(false) ?? throw new IOException("The administrator helper connected but did not answer.");
                if (reply.Type != "ok") throw new UnauthorizedAccessException("The helper did not get administrator permission.");
                lock (gate) { pipe = server; reader = fresh; writer = toHelper; }
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }
        finally { one.Release(); }
    }

    /// <summary>Sends the greeting and reads the answer. Null when the helper is gone: the pipe broke or closed, or nothing readable came back in time.</summary>
    private async Task<FixEvent?> GreetAsync(PipeLineReader input, StreamWriter output, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(replyTimeout);
        try
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new PackageMessage("hello"), PackageHost.Json).AsMemory(), limit.Token).ConfigureAwait(false);
            var line = await input.ReadLineAsync(limit.Token).ConfigureAwait(false);
            return line is null ? null : JsonSerializer.Deserialize<FixEvent>(line, PackageHost.Json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException) { return null; }
    }

    /// <summary>Runs a command that carries a <see cref="CommandSpec.Package"/> or <see cref="CommandSpec.Recovery"/> request, and reports its output as it arrives.</summary>
    /// <exception cref="TimeoutException">The operation ran longer than its limit and was ended.</exception>
    /// <exception cref="OperationCanceledException">The operation was stopped before it finished, and was ended.</exception>
    /// <exception cref="PackageHostException">The helper refused the request or could not run it.</exception>
    /// <exception cref="IOException">The helper stopped.</exception>
    public async Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
    {
        var message = command.Package is { } package ? new PackageMessage("package", Package: package, TimeoutMs: Milliseconds(command.Timeout))
            : command.Recovery is { } recovery ? new PackageMessage("recover", Recovery: recovery, TimeoutMs: Milliseconds(command.Timeout))
            : throw new ArgumentException("The command carries no package request.", nameof(command));
        await one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PipeLineReader input; StreamWriter output;
            lock (gate)
            {
                if (!IsOpen || reader is null || writer is null) throw new InvalidOperationException("The administrator helper is not running.");
                input = reader; output = writer;
            }
            try
            {
                lock (gate) HelperChannel.WriteLine(output, JsonSerializer.Serialize(message, PackageHost.Json), WriteLimit);
                using var register = cancellationToken.Register(() => { try { lock (gate) HelperChannel.WriteLine(output, JsonSerializer.Serialize(new PackageMessage("cancel"), PackageHost.Json), WriteLimit); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } });
                while (true)
                {
                    var line = await input.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) ?? throw new IOException("The administrator helper stopped. Try again.");
                    var value = JsonSerializer.Deserialize<FixEvent>(line, PackageHost.Json) ?? throw new IOException("The administrator helper sent something unreadable.");
                    switch (value.Type)
                    {
                        case "out": try { command.Progress?.Report(new(value.Text, value.Kind)); } catch { /* A display failure must not stop the operation. */ } break;
                        case "done": return new(value.Code, value.Text, value.Error);
                        case "timeout": throw new TimeoutException("The package manager did not respond in time. Check your connection and try again.");
                        case "cancelled": throw new OperationCanceledException("The operation was stopped before it finished.", cancellationToken);
                        default: throw new PackageHostException(value.Error.Length > 0 ? value.Error : "The administrator helper could not run that operation.");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
            {
                Close();
                throw new IOException("The administrator helper stopped. Try again.");
            }
        }
        finally { one.Release(); }
    }

    /// <summary>
    /// Asks the helper to stop or start the services of packages (see <see cref="PackageServiceOps"/>). The answer is short and bounded by the helper, so it is always read to its end:
    /// leaving it unread would put it in front of the next operation's output.
    /// </summary>
    /// <exception cref="PackageHostException">The helper refused the request.</exception>
    /// <exception cref="IOException">The helper stopped.</exception>
    internal async Task<PackageServiceReply> ServicesAsync(PackageMessage message, CancellationToken cancellationToken = default)
    {
        if (message.Op is not ("stop-package-services" or "start-package-services")) throw new ArgumentException("That is not a services request.", nameof(message));
        await one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PipeLineReader input; StreamWriter output;
            lock (gate)
            {
                if (!IsOpen || reader is null || writer is null) throw new InvalidOperationException("The administrator helper is not running.");
                input = reader; output = writer;
            }
            try
            {
                lock (gate) HelperChannel.WriteLine(output, JsonSerializer.Serialize(message, PackageHost.Json), WriteLimit);
                var line = await input.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) ?? throw new IOException("The administrator helper stopped. Try again.");
                var value = JsonSerializer.Deserialize<FixEvent>(line, PackageHost.Json) ?? throw new IOException("The administrator helper sent something unreadable.");
                if (value.Type != "done") throw new PackageHostException(value.Error.Length > 0 ? value.Error : "The administrator helper could not change those services.");
                return JsonSerializer.Deserialize<PackageServiceReply>(value.Text, PackageHost.Json) ?? PackageServiceReply.Empty;
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
            {
                Close();
                throw new IOException("The administrator helper stopped. Try again.");
            }
        }
        finally { one.Release(); }
    }

    private static int Milliseconds(TimeSpan time) => (int)Math.Clamp(time.TotalMilliseconds, 1000, int.MaxValue);

    public void Close() { lock (gate) CloseCore(); }

    /// <summary>Says goodbye, but never waits long for it: a helper that has stopped reading must not hold up whoever is closing (often the interface thread).</summary>
    private void CloseCore()
    {
        HelperChannel.SayBye(writer, JsonSerializer.Serialize(new PackageMessage("bye"), PackageHost.Json));
        try { pipe?.Dispose(); } catch (IOException) { }
        pipe = null; reader = null; writer = null;
    }

    /// <summary>
    /// Closes the helper when no operation is using it, so it is not left open needlessly (before an update starts, say). False when an operation is running, which is left alone.
    /// </summary>
    public bool CloseIfIdle()
    {
        if (!one.Wait(0)) return false;
        try { Close(); return true; }
        finally { one.Release(); }
    }

    // "one" is deliberately never disposed: an operation that is still finishing when the window closes must be able to release it, and it holds no handle of its own
    // (nothing asks for its wait handle), so there is nothing to give back.
    public void Dispose() => Close();
}

/// <summary>
/// Sends an elevated package operation or manager recovery to the administrator helper, and everything else to the runner it wraps. An elevated command that carries no
/// fields (an app's own installer, Scoop for all users) is not something the helper runs, so it keeps its separate administrator window. If the helper cannot be started the
/// command falls back to that window too; declining the Windows permission prompt reports a failure, as it does there.
/// </summary>
/// <param name="isBrokerActive">True while the person's administrator session is open, when no Windows prompt is coming and the notice says so.</param>
public sealed class ElevatedPackageRunner(ICommandRunner inner, PackageSession session, Func<bool>? isBrokerActive = null) : ICommandRunner
{
    public async Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
    {
        if (!command.Elevate || command.Package is null && command.Recovery is null) return await inner.RunAsync(command, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!session.IsOpen) Report(command, new(isBrokerActive?.Invoke() == true ? "Starting the administrator helper. Output will appear here." : "Approve the Windows administrator prompt. Output will appear here.", CommandOutputKind.Notice));
        try { await session.OpenAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Report(command, new("Administrator permission was declined. Nothing was started.", CommandOutputKind.Notice));
            return new(-1, "", "Administrator permission was declined. Nothing was started.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(command, new("The administrator helper could not be used (" + ex.Message.TrimEnd('.') + "), so a separate administrator window is used instead.", CommandOutputKind.Notice));
            return await inner.RunAsync(command, cancellationToken).ConfigureAwait(false);
        }
        return await session.RunAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static void Report(CommandSpec command, CommandOutput output)
    { try { command.Progress?.Report(output); } catch { /* A display failure must not stop the operation. */ } }
}
