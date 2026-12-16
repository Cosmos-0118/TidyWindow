using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Security.Principal;

namespace TidyWindow.Next.Core;

/// <param name="Op">hello, scan-mft, compact-vhdx, delete-vhdx, cancel or bye.</param>
/// <param name="ForceFull">For scan-mft: read the drive's whole file table even when the helper remembers it and could bring it up to date from the change journal.</param>
public sealed record StorageRequest(string Op, string? Drive = null, string? Path = null, string? Distro = null, bool Trim = true, bool ForceFull = false);

/// <summary>
/// One line from the helper. Progress, step and node lines come before the line that ends a request: hello, result, compacted or error. A scan's tree is sent in pieces so no
/// single line is huge: in <see cref="NodesBin"/> (see <see cref="StorageNodeCodec"/>), or as plain <see cref="Nodes"/> from a helper that does not know the compact form.
/// </summary>
public sealed record StorageMessage(string Kind, bool Ok = false, string? Error = null, string? Step = null, SpaceScanProgress? Progress = null, List<SpaceNode>? Nodes = null, SpaceScanResult? Result = null, VhdxCompactResult? Compacted = null,
    string? NodesBin = null);

/// <summary>
/// The elevated side of the Storage page. TidyWindow itself never runs as administrator, so the two things here that need it run in this separate process: reading a drive's file table
/// to size it in seconds, and compacting or detaching and deleting a virtual disk that Windows holds. It takes a drive letter or a .vhdx path and nothing else (never a command, a script or another program), checks each again on
/// its own side, and does only what its requests name. Sizing only reads. It reads requests all the time, so a "cancel" or a closed pipe stops a scan in progress, and it leaves by itself
/// after sitting idle. It remembers the two drives it read last and brings them up to date from their change journals, so a second look at a drive takes milliseconds.
/// </summary>
public static partial class StorageHost
{
    public const string Command = "--storage";
    /// <summary>Nodes in one line. About 40 bytes each in the compact form, so a line stays under a megabyte.</summary>
    private const int NodeBatch = 10_000;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[A-Za-z]:\\?\z")]
    private static partial Regex DriveName();

    /// <summary>The drive root a request names ("C:" or "C:\" become "C:\"), or null when it names something else.</summary>
    public static string? ValidDrive(string? drive) => drive is not null && DriveName().IsMatch(drive) ? char.ToUpperInvariant(drive[0]) + @":\" : null;

    /// <param name="scan">Sizes a drive. Replaceable in tests, which cannot read a real volume.</param>
    /// <param name="volumes">What reads and remembers the drives when <paramref name="scan"/> is not given. Replaceable in tests.</param>
    /// <param name="deleter">Detaches and deletes a virtual disk Windows holds. Replaceable in tests, which must not run the disk tool.</param>
    public static async Task<int> RunAsync(string[] args, Func<bool>? isAdministrator = null, Func<string, IProgress<SpaceScanProgress>, CancellationToken, SpaceScanResult>? scan = null,
        VhdxCompactor? compactor = null, TimeSpan? idle = null, Func<string, bool>? isNtfs = null, NtfsScanService? volumes = null, VhdxElevatedDeleter? deleter = null)
    {
        if (args.Length < 2 || args[0] != Command) return 64;
        isAdministrator ??= () => OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        if (scan is null) volumes ??= new NtfsScanService();
        isNtfs ??= drive => StorageDrives.Fixed().Any(x => string.Equals(x.Root, drive, StringComparison.OrdinalIgnoreCase) && x.IsNtfs);
        compactor ??= new VhdxCompactor();
        deleter ??= new VhdxElevatedDeleter();
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        using var lifetime = new HelperLifetime(pipe);

        // Everything sent goes through one queue and one writer, so a progress line can never overtake the line that ends the request.
        var outgoing = Channel.CreateUnbounded<StorageMessage>();
        var pump = Task.Run(async () =>
        {
            try { await foreach (var message in outgoing.Reader.ReadAllAsync().ConfigureAwait(false)) await writer.WriteLineAsync(JsonSerializer.Serialize(message, Json)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        });
        void Send(StorageMessage message) => outgoing.Writer.TryWrite(message);

        var requests = Channel.CreateUnbounded<StorageRequest>();
        CancellationTokenSource? current = null;
        var gate = new object();
        // The app asking to stop, saying goodbye or going away all end what is running.
        var listening = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync(lifetime.Token).ConfigureAwait(false) is { } line)
                {
                    StorageRequest? request;
                    try { request = JsonSerializer.Deserialize<StorageRequest>(line, Json); }
                    catch (JsonException) { request = null; }
                    if (request is null) { Send(new StorageMessage("error", Error: "That request was not understood.")); continue; }
                    if (request.Op == "bye") break;
                    if (request.Op == "cancel") { lock (gate) { try { current?.Cancel(); } catch (ObjectDisposedException) { } } continue; }
                    requests.Writer.TryWrite(request);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            lock (gate) { try { current?.Cancel(); } catch (ObjectDisposedException) { } }
            requests.Writer.TryComplete();
        });

        try
        {
            while (true)
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                {
                    wait.CancelAfter(idle ?? TimeSpan.FromMinutes(10));
                    try { if (!await requests.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false)) break; }
                    catch (OperationCanceledException) { break; }
                }
                if (!requests.Reader.TryRead(out var request)) continue;
                using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                lock (gate) current = work;
                try { await HandleAsync(request, work.Token).ConfigureAwait(false); }
                finally { lock (gate) current = null; }
            }
        }
        finally
        {
            outgoing.Writer.TryComplete();
            await pump.ConfigureAwait(false);
            volumes?.Clear();
        }
        return 0;

        async Task HandleAsync(StorageRequest request, CancellationToken token)
        {
            switch (request.Op)
            {
                case "hello": Send(new StorageMessage("hello", Ok: isAdministrator())); break;
                case "scan-mft": await ScanAsync(request, token).ConfigureAwait(false); break;
                case "compact-vhdx": await CompactAsync(request, token).ConfigureAwait(false); break;
                case "delete-vhdx": await DeleteVhdxAsync(request, token).ConfigureAwait(false); break;
                default: Send(new StorageMessage("error", Error: "That request was not understood.")); break;
            }
        }

        async Task ScanAsync(StorageRequest request, CancellationToken token)
        {
            if (ValidDrive(request.Drive) is not { } drive || !isNtfs(drive)) { Send(new StorageMessage("error", Error: "Only a local NTFS drive can be read this way.")); return; }
            try
            {
                var relay = new Relay(value => Send(new StorageMessage("progress", Progress: value)));
                var result = await Task.Run(() => scan is not null ? scan(drive, relay, token) : volumes!.Scan(drive, request.ForceFull, relay, token), token).ConfigureAwait(false);
                for (var at = 0; at < result.Nodes.Count; at += NodeBatch) Send(new StorageMessage("nodes", NodesBin: StorageNodeCodec.Encode(result.Nodes.Skip(at).Take(NodeBatch).ToList())));
                Send(new StorageMessage("result", Result: result with { Nodes = [] }));
            }
            catch (OperationCanceledException) { Send(new StorageMessage("error", Error: "The scan was stopped.")); }
            catch (UnauthorizedAccessException) { Send(new StorageMessage("error", Error: "Reading the drive needs administrator permission.")); }
            catch (IOException ex) { Send(new StorageMessage("error", Error: ex.Message)); }
        }

        async Task CompactAsync(StorageRequest request, CancellationToken token)
        {
            var problem = VhdxPathValidator.Validate(request.Path) ?? VhdxPathValidator.ValidateDistro(request.Distro);
            if (problem is not null) { Send(new StorageMessage("error", Error: problem)); return; }
            // Compacting can run for many minutes without a word of its own; the app is told every few seconds that it is still going.
            var beat = new PeriodicTimer(TimeSpan.FromSeconds(5));
            var ticking = Task.Run(async () => { try { while (await beat.WaitForNextTickAsync(token).ConfigureAwait(false)) Send(new StorageMessage("tick")); } catch (OperationCanceledException) { } });
            try
            {
                var result = await compactor.CompactAsync(new VhdxCompactRequest(request.Path!, request.Distro, request.Trim), step => Send(new StorageMessage("step", Step: step)), token).ConfigureAwait(false);
                Send(new StorageMessage("compacted", Compacted: result));
            }
            catch (OperationCanceledException) { Send(new StorageMessage("error", Error: "Compacting was stopped.")); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { Send(new StorageMessage("error", Error: ex.Message)); }
            finally { beat.Dispose(); await ticking.ConfigureAwait(false); }
        }

        async Task DeleteVhdxAsync(StorageRequest request, CancellationToken token)
        {
            // Only the path is taken: whatever else the app sent is ignored, and the path is checked here whatever the app checked.
            if (VhdxPathValidator.Validate(request.Path) is { } problem) { Send(new StorageMessage("error", Error: problem)); return; }
            var beat = new PeriodicTimer(TimeSpan.FromSeconds(5));
            var ticking = Task.Run(async () => { try { while (await beat.WaitForNextTickAsync(token).ConfigureAwait(false)) Send(new StorageMessage("tick")); } catch (OperationCanceledException) { } });
            try
            {
                await deleter.DeleteAsync(request.Path!, step => Send(new StorageMessage("step", Step: step)), token).ConfigureAwait(false);
                Send(new StorageMessage("deleted", Ok: true));
            }
            catch (OperationCanceledException) { Send(new StorageMessage("error", Error: "Deleting was stopped.")); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { Send(new StorageMessage("error", Error: ex.Message)); }
            finally { beat.Dispose(); await ticking.ConfigureAwait(false); }
        }
    }

    private sealed class Relay(Action<SpaceScanProgress> action) : IProgress<SpaceScanProgress> { public void Report(SpaceScanProgress value) => action(value); }
}
