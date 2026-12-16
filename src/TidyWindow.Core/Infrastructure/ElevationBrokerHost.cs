using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>One line of the conversation between the app and the broker. Which fields are used depends on <paramref name="Type"/>: hello, launch, bye (app to broker); ok, started, failed, exited (broker to app).</summary>
internal sealed record BrokerMessage(string? Type, string? Id = null, string? Command = null, string[]? Args = null, string? Error = null, int? Code = null);

/// <summary>
/// The elevated process behind "elevate once at launch" (<c>TidyWindow.CleanHost.exe --broker</c>). The person approves the Windows permission prompt once, for this process; after that
/// the app asks it to start each tool's own administrator helper, and it does so with CreateProcess, so the helper inherits this process's rights and nothing is asked again.
/// The window itself never runs elevated. The broker starts nothing but this same program, with one of the commands below and arguments of the exact shape that command takes; it never
/// takes a program, a path or a command line from the app. It has no idle timeout: it leaves when the app says goodbye, when the pipe closes, when the app ends, or when Windows
/// is shutting down. Helpers it already started are not ended with it: each one watches the app on its own and finishes what it is doing first.
/// </summary>
public static partial class ElevationBrokerHost
{
    public const string Command = "--broker";

    /// <summary>The most helpers the broker keeps running at once. The app has about a dozen tools; this only stops a runaway sender.</summary>
    public const int MaxChildren = 32;

    private const int MaxIdLength = 64, MaxCleanIdsLength = 4096;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"^tidywindow-[a-z-]+-[0-9a-f]{32}\z")]
    private static partial Regex PipeName();
    // The list may start with the helper's @measure or @estimate marker (SystemCleanHost.MeasureMarker/EstimateMarker), which is how the Cleanup page asks for sizes.
    [GeneratedRegex(@"^(@(measure|estimate)(,|\z))?[A-Za-z0-9_.,-]*\z")]
    private static partial Regex CleanIds();

    // Every command that takes only the name of the app's pipe.
    private static readonly HashSet<string> PipeOnly =
    [
        RepairHost.Command, StartupHost.Command, BackgroundHost.Command, FixHost.Command,
        PackageHost.Command, TuneHost.Command, DebloatHost.Command, MachinePathHost.Command, StorageHost.Command
    ];

    public static bool IsPipeName(string? value) => value is { Length: <= 128 } && PipeName().IsMatch(value);

    /// <summary>Why a request to start a helper is refused, or null when it is one the broker starts. Only the commands and argument shapes the app really uses pass.</summary>
    public static string? ValidateLaunch(string? command, IReadOnlyList<string>? arguments)
    {
        if (command is null || arguments is null) return "That request was not understood.";
        if (PipeOnly.Contains(command))
            return arguments.Count == 1 && IsPipeName(arguments[0]) ? null : "That tool takes only the name of its pipe.";
        if (command == FontHost.Command)
            return arguments.Count == 2 && IsPipeName(arguments[0]) && arguments[1] is FontHost.InstallOp or FontHost.RemoveOp ? null : "That tool takes the name of its pipe and install or remove.";
        if (command == SystemCleanHost.Command)
            return arguments.Count == 2 && IsPipeName(arguments[0]) && arguments[1] is { Length: > 0 and <= MaxCleanIdsLength } ids && CleanIds().IsMatch(ids) ? null : "That tool takes the name of its pipe and a list of cleanup areas.";
        return "That is not a tool the administrator session starts.";
    }

    /// <param name="args"><c>--broker</c> and the name of the app's pipe.</param>
    public static Task<int> RunAsync(string[] args) => RunAsync(args, SpawnChild);

    /// <param name="spawn">Starts one helper and says whether it started, why not, and a task that ends with its exit code. Tests supply their own so no program is started.</param>
    public static async Task<int> RunAsync(string[] args, Func<string, IReadOnlyList<string>, (bool Started, string? Error, Task<int>? ExitTask)> spawn)
    {
        if (args.Length != 2 || args[0] != Command || !IsPipeName(args[1])) return 64;
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        // Ends the wait at once when the app is gone or Windows is closing this program, not only when the pipe closes. There is no idle limit.
        using var lifetime = new HelperLifetime(pipe);
        // Replies and the later "exited" lines come from different threads; one line at a time keeps them from mixing.
        var gate = new SemaphoreSlim(1, 1);
        var running = 0;

        async Task Send(BrokerMessage message)
        {
            var line = JsonSerializer.Serialize(message, Json);
            try
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try { await writer.WriteLineAsync(line).ConfigureAwait(false); }
                finally { gate.Release(); }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        async Task Track(string id, Task<int> exit)
        {
            int code;
            try { code = await exit.ConfigureAwait(false); }
            catch (Exception) { code = -1; }
            Interlocked.Decrement(ref running);
            await Send(new("exited", id, Code: code)).ConfigureAwait(false);
        }

        while (true)
        {
            string? line;
            try { line = await reader.ReadLineAsync(lifetime.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { return 0; }
            if (line is null) return 0;
            BrokerMessage? message;
            try { message = JsonSerializer.Deserialize<BrokerMessage>(line, Json); }
            catch (JsonException) { message = null; }

            switch (message?.Type)
            {
                case "hello":
                    await Send(new("ok")).ConfigureAwait(false);
                    break;
                case "bye":
                    // An app that has stopped reading must not keep this process alive: the answer is courtesy, and leaving closes the pipe.
                    try { await Send(new("ok")).WaitAsync(HelperChannel.ByeTimeout).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                    return 0;
                case "launch":
                    var id = message.Id;
                    if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
                    {
                        await Send(new("failed", Error: "That request was not understood.")).ConfigureAwait(false);
                        break;
                    }
                    var refusal = ValidateLaunch(message.Command, message.Args);
                    if (refusal is null && Volatile.Read(ref running) >= MaxChildren) refusal = "Too many administrator tools are running at once.";
                    if (refusal is not null)
                    {
                        await Send(new("failed", id, Error: refusal)).ConfigureAwait(false);
                        break;
                    }
                    (bool Started, string? Error, Task<int>? ExitTask) result;
                    try { result = spawn(message.Command!, message.Args!); }
                    catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException) { result = (false, ex.Message, null); }
                    if (!result.Started || result.ExitTask is null)
                    {
                        await Send(new("failed", id, Error: result.Error ?? "The administrator tool could not be started.")).ConfigureAwait(false);
                        break;
                    }
                    Interlocked.Increment(ref running);
                    // "started" goes out before anything can say "exited": the exit is only watched after this line is written.
                    await Send(new("started", id)).ConfigureAwait(false);
                    _ = Track(id, result.ExitTask);
                    break;
                default:
                    await Send(new("failed", message?.Id, Error: "That request was not understood.")).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <summary>
    /// Starts this same program with the given command. No window, and no "runas": CreateProcess hands the new process this process's administrator token, so Windows asks
    /// for nothing. The program is this one's own file, never something the app names.
    /// </summary>
    private static (bool Started, string? Error, Task<int>? ExitTask) SpawnChild(string command, IReadOnlyList<string> arguments)
    {
        var self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self) || !Path.IsPathRooted(self) || !File.Exists(self)) return (false, "The administrator helper could not find its own program.", null);
        var info = new ProcessStartInfo(self)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(self) ?? Environment.SystemDirectory
        };
        info.ArgumentList.Add(command);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        Process? process;
        try { process = Process.Start(info); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) { return (false, "The administrator tool could not be started: " + ex.Message, null); }
        if (process is null) return (false, "The administrator tool could not be started.", null);
        return (true, null, WaitForExitAsync(process));
    }

    private static async Task<int> WaitForExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return -1; }
        finally { process.Dispose(); }
    }
}
