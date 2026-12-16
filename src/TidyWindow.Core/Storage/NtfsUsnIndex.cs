using System.Diagnostics;

namespace TidyWindow.Next.Core;

/// <summary>
/// Everything a scan of one NTFS volume left behind that a later look can start from: the entries of its file table, where its change journal stood when they were read, and the
/// map that was made from them. A few tens of bytes for each of the volume's files, so it is kept for a drive or two and no more.
/// </summary>
internal sealed class NtfsVolumeIndex(char letter, NtfsVolume volume, SpaceTreeBuilder builder, UsnJournal journal, SpaceScanResult result)
{
    public char Letter { get; } = letter;
    public string Root => $@"{Letter}:\";
    public NtfsVolume Volume { get; set; } = volume;
    public SpaceTreeBuilder Builder { get; } = builder;
    public long JournalId { get; } = journal.Id;
    /// <summary>The journal position the entries are up to date with: every change before it is in them.</summary>
    public long NextUsn { get; set; } = journal.NextUsn;
    public SpaceScanResult Result { get; set; } = result;
    public long LastUsed { get; set; }
}

internal enum RefreshOutcome
{
    /// <summary>Nothing on the volume changed; the map is as it was.</summary>
    Current,
    /// <summary>The few files that changed were read again and the map was made anew.</summary>
    Updated,
    /// <summary>The changes cannot be known (the journal was reset or wrapped, too much changed, or something was unreadable): the table has to be read again.</summary>
    FullScanNeeded
}

/// <summary>
/// Brings a kept index up to date from the volume's change journal instead of reading the whole file table again. The journal names the files that changed since a position; each is
/// asked for again from the NTFS driver, and its entry is dropped and rebuilt from what the record says now (or stays dropped, when the file is gone). The map is then boiled down
/// again from the entries, which takes a fraction of a second even for a million files. When anything is in doubt it says so and a full scan takes over: a wrong map is worse than a slow one.
/// </summary>
internal static class NtfsUsnDelta
{
    /// <summary>More changed files than this are cheaper to read from the whole table than one by one.</summary>
    public const int MaxChanged = 25_000;
    public const string Method = "mft-usn";
    private const long MaxRecordNumber = 1L << 28;

    public static RefreshOutcome Refresh(NtfsVolumeIndex index, INtfsVolume live, CancellationToken cancellationToken, out SpaceScanResult result, int limit = MaxChanged)
    {
        var clock = Stopwatch.StartNew();
        result = index.Result;
        if (live.Records is not { } records || live.QueryJournal() is not { } journal || journal.Id != index.JournalId || index.NextUsn < journal.FirstUsn) return RefreshOutcome.FullScanNeeded;
        var changed = new HashSet<long>();
        if (!live.ReadChanges(journal, index.NextUsn, limit, changed, out var next) || changed.Count > limit) return RefreshOutcome.FullScanNeeded;

        var free = live.FreeClusters();
        if (free >= 0) index.Volume = index.Volume with { FreeClusters = free };
        var freeBytes = index.Volume.FreeClusters * index.Volume.BytesPerCluster;
        if (changed.Count == 0)
        {
            index.NextUsn = next;
            index.Result = result = index.Result with { FreeVolumeBytes = freeBytes, Elapsed = clock.Elapsed };
            return RefreshOutcome.Current;
        }

        var record = new byte[index.Volume.BytesPerRecord];
        var extension = new byte[index.Volume.BytesPerRecord];
        foreach (var number in changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Update(index, live, records, number, record, extension, 0)) return RefreshOutcome.FullScanNeeded;
        }
        index.NextUsn = next;
        index.Result = result = index.Builder.Build(NtfsMftParser.RootRecord, index.Root, Method, index.Volume.TotalClusters * index.Volume.BytesPerCluster, freeBytes, clock.Elapsed, 0, cancellationToken);
        return RefreshOutcome.Updated;
    }

    /// <summary>Drops one file's entry and builds it again from the file's records as they are now. False when that cannot be done reliably.</summary>
    private static bool Update(NtfsVolumeIndex index, INtfsVolume live, RecordRead records, long number, byte[] buffer, byte[] other, int depth)
    {
        if (number is < 0 or >= MaxRecordNumber) return false;
        var builder = index.Builder;
        var id = (int)number;
        if (id >= builder.Capacity) builder.Reserve(id + 1);
        builder.Clear(id);
        // The driver answers only for records that exist; one that is free (the file was deleted) leaves the entry dropped.
        if (!records(number, buffer) || !NtfsMftParser.IsFileRecord(buffer) || !NtfsMftParser.TryRead(buffer, out var facts) || !facts.InUse) return true;
        if (facts.BaseRecord != 0)
        {
            // A piece of some other file changed. That file is rebuilt as a whole, from its own record and all its pieces.
            var owner = facts.BaseRecord;
            return depth == 0 && Update(index, live, records, owner, buffer, other, 1);
        }
        NtfsMftScanner.Apply(builder, facts, number);

        var pieces = new List<long>();
        if (!NtfsMftParser.TryCollectListed(buffer, number, pieces, (runs, length) => NtfsMftScanner.LoadList(index.Volume, live.Read, runs, length))) return false;
        foreach (var piece in pieces)
        {
            if (!records(piece, other) || !NtfsMftParser.IsFileRecord(other) || !NtfsMftParser.TryRead(other, out var extra) || !extra.InUse || extra.BaseRecord != number) continue;
            NtfsMftScanner.Apply(builder, extra, piece);
        }
        return true;
    }
}

/// <summary>
/// Sizes NTFS drives for the helper and remembers what it read, for the two drives looked at last. The first look at a drive reads its whole file table; every look after that
/// asks the change journal what happened since and reads only that, which is over in a few milliseconds when nothing happened and a few dozen when a little did.
/// </summary>
public sealed class NtfsScanService
{
    public const int MaxDrives = 2;
    private readonly Func<char, INtfsVolume> open;
    private readonly Dictionary<char, NtfsVolumeIndex> indexes = [];
    private readonly object gate = new();
    private long clock;

    public NtfsScanService() : this(null) { }

    /// <param name="open">Opens a drive by letter. Replaceable in tests, which cannot read a real volume.</param>
    internal NtfsScanService(Func<char, INtfsVolume>? open) => this.open = open ?? (letter => NtfsVolumeHandle.Open(letter));

    /// <summary>How many drives are remembered.</summary>
    public int Remembered { get { lock (gate) return indexes.Count; } }

    /// <summary>Forgets every drive, giving the memory back.</summary>
    public void Clear() { lock (gate) indexes.Clear(); }

    /// <summary>Sizes a drive. Unless <paramref name="forceFull"/>, a drive read before is brought up to date from its journal instead of being read again.</summary>
    /// <exception cref="UnauthorizedAccessException">The volume cannot be opened because the program is not running as administrator.</exception>
    /// <exception cref="IOException">The drive is not NTFS, or its file table could not be read.</exception>
    /// <exception cref="OperationCanceledException">The scan was cancelled.</exception>
    public SpaceScanResult Scan(string driveRoot, bool forceFull, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        var letter = NtfsMftScanner.LetterOf(driveRoot);
        var watch = Stopwatch.StartNew();
        using var volume = open(letter);
        NtfsVolumeIndex? known;
        lock (gate) indexes.TryGetValue(letter, out known);
        if (known is not null)
        {
            // An index half-updated by a stopped refresh is not to be trusted, so it goes before the refresh starts and comes back only when the refresh finishes.
            lock (gate) indexes.Remove(letter);
            if (!forceFull && known.Volume.Serial == volume.Volume.Serial && known.Volume.BytesPerCluster == volume.Volume.BytesPerCluster && known.Volume.BytesPerRecord == volume.Volume.BytesPerRecord)
            {
                progress?.Report(new SpaceScanProgress("Checking what changed", 0, 0, 0));
                RefreshOutcome outcome;
                SpaceScanResult refreshed;
                try { outcome = NtfsUsnDelta.Refresh(known, volume, cancellationToken, out refreshed); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException) { outcome = RefreshOutcome.FullScanNeeded; refreshed = known.Result; }
                if (outcome != RefreshOutcome.FullScanNeeded) { Remember(known); return refreshed; }
            }
        }

        // The journal is noted before the table is read, so a change made while it is being read is read again next time rather than missed.
        var journal = volume.QueryJournal();
        var table = NtfsMftScanner.ReadTable(volume.Volume, volume.Read, volume.Bulk, volume.Records, progress, cancellationToken);
        progress?.Report(new SpaceScanProgress("Adding up folders", table.Scanned, table.Records, table.Bytes));
        var root = $@"{letter}:\";
        var result = table.Builder.Build(NtfsMftParser.RootRecord, root, "mft", volume.Volume.TotalClusters * volume.Volume.BytesPerCluster, volume.Volume.FreeClusters * volume.Volume.BytesPerCluster, watch.Elapsed, 0, cancellationToken);
        if (journal is { } started && volume.Records is not null) Remember(new NtfsVolumeIndex(letter, volume.Volume, table.Builder, started, result));
        return result;
    }

    private void Remember(NtfsVolumeIndex index)
    {
        lock (gate)
        {
            index.LastUsed = ++clock;
            indexes[index.Letter] = index;
            while (indexes.Count > MaxDrives) indexes.Remove(indexes.MinBy(x => x.Value.LastUsed).Key);
        }
    }
}
