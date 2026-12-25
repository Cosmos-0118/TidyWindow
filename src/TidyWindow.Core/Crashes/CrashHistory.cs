using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TidyWindow.Next.Core;

/// <summary>
/// What earlier scans found, kept on disk so the page opens at once and a scan only has to read what is new. Windows rotates its own logs and forgets old
/// crashes; this keeps them for <see cref="Retention"/>. It holds only crash records, never anything else from the event log.
/// A failing device can write a record every few seconds for hours, so those kinds are saved as one record an hour with a count, never one by one.
/// Writing never throws: a disk problem is reported through <see cref="StorageError"/>.
/// </summary>
public sealed class CrashHistory
{
    public const int Capacity = 6000, MaxDismissed = 100;
    /// <summary>The most hourly counts kept, so even an endless flood leaves most of the room for crashes.</summary>
    public const int MaxTallies = 2000;
    private const string TallyPrefix = "tally/";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(120);
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly object gate = new();
    private readonly Dictionary<string, CrashEvent> events = [];
    private readonly List<string> dismissed = [];
    private readonly Func<DateTimeOffset> clock;
    private readonly string? file, state;
    private DateTimeOffset? scannedUpTo, seenUpTo;
    private int scannedSources, revision;

    /// <param name="folder">Where the history is kept; null keeps it in memory only.</param>
    public CrashHistory(string? folder = null, Func<DateTimeOffset>? clock = null)
    {
        this.clock = clock ?? (() => DateTimeOffset.Now);
        Folder = folder;
        if (folder is null) return;
        file = Path.Combine(folder, "crashes.jsonl"); state = Path.Combine(folder, "state.json");
        Load();
    }

    public string? Folder { get; }
    public string? StorageError { get; private set; }
    public int Count { get { lock (gate) return events.Count; } }
    /// <summary>Goes up whenever the saved records change.</summary>
    public int Revision { get { lock (gate) return revision; } }
    /// <summary>Everything before this moment has been read. Null until a scan has finished once.</summary>
    public DateTimeOffset? ScannedUpTo { get { lock (gate) return scannedUpTo; } }
    /// <summary>The <see cref="CrashSources.Version"/> the last finished scan read with; 0 for a history from before versions were kept.</summary>
    public int ScannedSources { get { lock (gate) return scannedSources; } }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<CrashEvent> All() { lock (gate) return events.Values.OrderByDescending(x => x.Time).ToArray(); }

    /// <returns>How many records were new. A record already held (the same event seen by an overlapping scan) is not counted.</returns>
    public int Add(IEnumerable<CrashEvent> found)
    {
        lock (gate)
        {
            var batch = found.ToList();
            var installed = batch.Where(x => x.Kind == CrashKind.UpdateInstalled).GroupBy(x => CrashKnowledge.UpdateKey(x.App)).ToDictionary(x => x.Key, x => x.Max(e => e.Time));
            bool Cleared(CrashEvent e) => e.Kind == CrashKind.UpdateFailure && installed.TryGetValue(CrashKnowledge.UpdateKey(e.App), out var success) && success >= e.Time;

            var added = 0;
            foreach (var e in batch.Where(x => x.Kind != CrashKind.UpdateInstalled && !Floods(x.Kind) && !Cleared(x))) if (events.TryAdd(e.Id, e)) added++;
            foreach (var hour in batch.Where(x => Floods(x.Kind)).GroupBy(TallyId)) added += AddTally(hour.Key, hour);
            var cleared = events.Values.Where(Cleared).Select(x => x.Id).ToList();
            foreach (var id in cleared) events.Remove(id);
            var pruned = Prune();
            if (added > 0 || cleared.Count > 0 || pruned) { revision++; WriteEvents(); }
            return added;
        }
    }

    private static bool Floods(CrashKind kind) => kind is CrashKind.NetworkProblem or CrashKind.StorageError or CrashKind.HardwareError or CrashKind.DriverReset;
    private static string TallyId(CrashEvent e) => $"{TallyPrefix}{e.Kind}/{e.Source}/{e.EventId}/{e.Code}/{e.App}/{e.Time.UtcDateTime:yyyyMMddHH}";

    // Windows lists records in the order they were written, so whatever lies between the first and last already counted has been counted. That is what keeps
    // overlapping scans, and reading everything again, from counting a record twice without remembering each one.
    private int AddTally(string id, IEnumerable<CrashEvent> records)
    {
        var held = events.GetValueOrDefault(id);
        var fresh = records.DistinctBy(x => x.Id).Where(x => held is null || x.Time < held.Began || x.Time > held.Time).ToList();
        // Saved one by one by an earlier version; the count now stands for them.
        var replaced = fresh.Count(x => events.Remove(x.Id));
        if (fresh.Count == 0) return 0;
        var newest = fresh.MaxBy(x => x.Time)!;
        var oldest = fresh.Min(x => x.Time);
        if (held is not null && held.Time > newest.Time) newest = held;
        if (held is not null && held.Began < oldest) oldest = held.Began;
        events[id] = newest with { Id = id, Count = fresh.Count + (held?.Count ?? 0), First = oldest < newest.Time ? oldest : null };
        return fresh.Count - replaced;
    }

    /// <summary>Everything up to this moment has been looked at by the person. Null until the first time the page is opened or checked.</summary>
    public DateTimeOffset? SeenUpTo { get { lock (gate) return seenUpTo; } }

    /// <summary>Whether the person has closed this observation. The key is its wording, so a changed situation (a new count, another app) shows again.</summary>
    public bool IsDismissed(string key) { lock (gate) return dismissed.Contains(key); }

    public void Dismiss(string key)
    {
        lock (gate)
        {
            if (dismissed.Contains(key)) return;
            dismissed.Add(key);
            if (dismissed.Count > MaxDismissed) dismissed.RemoveAt(0);
            WriteState();
        }
    }

    public void MarkScanned(DateTimeOffset moment, int sources = CrashSources.Version)
    {
        lock (gate) { scannedUpTo = moment; scannedSources = sources; WriteState(); }
    }

    public void MarkSeen(DateTimeOffset moment)
    {
        lock (gate) { seenUpTo = moment; WriteState(); }
    }

    /// <summary>Forgets what was saved. Windows' own event log is untouched.</summary>
    public void Clear()
    {
        lock (gate)
        {
            events.Clear(); dismissed.Clear(); revision++; scannedUpTo = null; scannedSources = 0;
            foreach (var path in new[] { file, state })
            {
                if (path is null) continue;
                try { File.Delete(path); StorageError = null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError = ex.Message; }
            }
        }
    }

    private bool Prune()
    {
        var before = events.Count;
        var cutoff = clock() - Retention;
        foreach (var old in events.Values.Where(x => x.Time < cutoff).Select(x => x.Id).ToList()) events.Remove(old);
        var tallies = events.Values.Where(x => x.Id.StartsWith(TallyPrefix, StringComparison.Ordinal)).ToList();
        if (tallies.Count > MaxTallies)
            foreach (var old in tallies.OrderBy(x => x.Time).Take(tallies.Count - MaxTallies)) events.Remove(old.Id);
        if (events.Count > Capacity)
            foreach (var old in events.Values.OrderBy(x => x.Time).Take(events.Count - Capacity).Select(x => x.Id).ToList()) events.Remove(old);
        return events.Count != before;
    }

    // The whole file is rewritten through a temporary one, so an interrupted write leaves the previous history, not half of it.
    private void WriteEvents()
    {
        if (file is null) return;
        try
        {
            Directory.CreateDirectory(Folder!);
            var temp = file + ".tmp";
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
                foreach (var e in events.Values.OrderBy(x => x.Time)) writer.WriteLine(JsonSerializer.Serialize(e, Json));
            File.Move(temp, file, true);
            StorageError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError = ex.Message; }
    }

    private void WriteState()
    {
        if (state is null) return;
        try
        {
            Directory.CreateDirectory(Folder!);
            File.WriteAllText(state, JsonSerializer.Serialize(new State(scannedUpTo, seenUpTo, dismissed.ToArray(), scannedSources), Json), new UTF8Encoding(false));
            StorageError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError = ex.Message; }
    }

    private void Load()
    {
        try
        {
            foreach (var line in File.ReadLines(file!))
            {
                try
                {
                    if (JsonSerializer.Deserialize<CrashEvent>(line, Json) is { Id.Length: > 0 } e) events[e.Id] = e;
                }
                catch (JsonException) { /* a torn or hand-edited line is skipped, not fatal */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { if (ex is not FileNotFoundException and not DirectoryNotFoundException) StorageError = ex.Message; }
        try
        {
            var saved = JsonSerializer.Deserialize<State>(File.ReadAllText(state!), Json);
            scannedUpTo = saved?.ScannedUpTo; seenUpTo = saved?.SeenUpTo; scannedSources = saved?.Sources ?? 0;
            if (saved?.Dismissed is { } closed) dismissed.AddRange(closed.Where(x => !string.IsNullOrEmpty(x)).Distinct().TakeLast(MaxDismissed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { if (ex is not FileNotFoundException and not DirectoryNotFoundException and not JsonException) StorageError = ex.Message; }
        Prune();
    }

    private sealed record State(DateTimeOffset? ScannedUpTo, DateTimeOffset? SeenUpTo = null, string[]? Dismissed = null, int Sources = 0);
}
