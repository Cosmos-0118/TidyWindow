using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// The app side of the Storage page's administrator helper: starts it once through the Windows permission prompt, then sends it one request at a time over a private pipe. A scan or a
/// compaction or deletion answers over time (progress, then the result), so a request may run for as long as the helper keeps reporting; one that goes quiet is stopped. Stopping a scan closes
/// the helper, which ends the scan with it; the next one asks again, quietly when the administrator session is on.
/// </summary>
/// <param name="launch">Starts the helper with the name of the pipe; the task ends when it exits. Throws <see cref="OperationCanceledException"/> if permission is declined.</param>
/// <param name="quiet">How long the helper may say nothing in the middle of a request. It reports progress every moment or two, so a helper this silent has hung.</param>
public sealed class StorageSession(Func<string, Task> launch, TimeSpan? quiet = null, TimeSpan? helloTimeout = null) : IDisposable
{
    public static readonly TimeSpan DefaultQuiet = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly HelperWording Words = new(
        NotRunning: "The storage helper is not running.",
        Stopped: "The storage helper stopped.",
        TimedOut: "The storage helper stopped answering, so it was closed.")
    {
        NotRunningKey = LocalizableText.Get("helper.storage.not_running"),
        StoppedKey = LocalizableText.Get("helper.storage.stopped"),
        TimedOutKey = LocalizableText.Get("helper.storage.timed_out")
    };
    private readonly TimeSpan silence = quiet ?? DefaultQuiet;
    private readonly HelperChannel channel = new(JsonSerializer.Serialize(new StorageRequest("bye"), Json), helloTimeout);

    public bool IsOpen => channel.IsOpen;

    public static StorageSession Elevated(string helperPath) => new(name => HelperPipe.LaunchElevated(helperPath, StorageHost.Command, name));

    /// <summary>Asks for permission and connects. Throws <see cref="OperationCanceledException"/> if the person says no, and <see cref="UnauthorizedAccessException"/> if the helper did not get it.</summary>
    public Task OpenAsync(CancellationToken cancellationToken = default) =>
        channel.OpenAsync("storage", launch, JsonSerializer.Serialize(new StorageRequest("hello"), Json), line =>
        {
            if (JsonSerializer.Deserialize<StorageMessage>(line, Json) is not { Kind: "hello", Ok: true }) throw new UnauthorizedAccessException("The helper did not get administrator permission.");
        }, cancellationToken);

    /// <summary>Sizes an NTFS drive by reading its file table. Stopping it (cancelling) closes the helper.</summary>
    /// <exception cref="IOException">The helper could not do it; the message says why.</exception>
    /// <param name="forceFull">Read the whole file table again, even if the helper could bring what it remembers up to date.</param>
    public Task<SpaceScanResult> ScanDriveAsync(string drive, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken, bool forceFull = false) => Task.Run(() =>
    {
        var nodes = new List<SpaceNode>();
        var reply = Talk(new StorageRequest("scan-mft", Drive: drive, ForceFull: forceFull), message =>
        {
            switch (message.Kind)
            {
                case "progress" when message.Progress is { } value: progress?.Report(value); return null;
                case "nodes":
                    // A batch that cannot be read is the same as a line that cannot be read: the helper is not to be trusted any more.
                    try { if (message.NodesBin is { Length: > 0 } packed) nodes.AddRange(StorageNodeCodec.Decode(packed)); else nodes.AddRange(message.Nodes ?? []); }
                    catch (FormatException ex) { throw new JsonException(ex.Message, ex); }
                    return null;
                case "result" or "error": return message;
                default: return null;
            }
        }, cancellationToken);
        if (reply.Kind == "error" || reply.Result is null) throw new IOException(reply.Error ?? "The scan could not finish.");
        return reply.Result with { Nodes = nodes };
    }, CancellationToken.None);

    /// <summary>Compacts a virtual disk. It cannot be stopped part-way: a half-finished compaction is not something to interrupt.</summary>
    /// <exception cref="IOException">The helper could not do it; the message says why.</exception>
    public Task<VhdxCompactResult> CompactAsync(VhdxCompactRequest request, IProgress<string>? steps) => Task.Run(() =>
    {
        var reply = Talk(new StorageRequest("compact-vhdx", Path: request.Path, Distro: request.Distro, Trim: request.Trim), message =>
        {
            switch (message.Kind)
            {
                case "step" when message.Step is { } step: steps?.Report(step); return null;
                case "compacted" or "error": return message;
                default: return null;
            }
        }, CancellationToken.None);
        return reply.Compacted ?? throw new IOException(reply.Error ?? "The disk could not be compacted.");
    });

    /// <summary>Detaches a virtual disk Windows holds and deletes its file. It cannot be stopped part-way, like compacting.</summary>
    /// <exception cref="IOException">The helper could not do it; the message says why.</exception>
    public Task DeleteVhdxAsync(string path, IProgress<string>? steps) => Task.Run(() =>
    {
        var reply = Talk(new StorageRequest("delete-vhdx", Path: path), message =>
        {
            switch (message.Kind)
            {
                case "step" when message.Step is { } step: steps?.Report(step); return null;
                case "deleted" or "error": return message;
                default: return null;
            }
        }, CancellationToken.None);
        if (reply.Kind != "deleted" || !reply.Ok) throw new IOException(reply.Error ?? "The disk could not be deleted.");
    });

    private StorageMessage Talk(StorageRequest request, Func<StorageMessage, StorageMessage?> handle, CancellationToken cancellationToken)
    {
        // Cancelling closes the helper, which ends what it is doing; the request then fails as "stopped", which is reported as a cancel.
        using var stop = cancellationToken.Register(channel.Close);
        try
        {
            return channel.Stream(JsonSerializer.Serialize(request, Json), line => handle(JsonSerializer.Deserialize<StorageMessage>(line, Json) ?? throw new JsonException()), silence, Words);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException && cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
    }

    /// <summary>Ends the session without waiting for the helper. A request in flight fails.</summary>
    public void Close() => channel.Close();

    /// <summary>Closes the session unless a request is in flight, which is left alone. True when it was closed.</summary>
    public bool CloseIfIdle() => channel.CloseIfIdle();

    public void Dispose() => Close();
}
