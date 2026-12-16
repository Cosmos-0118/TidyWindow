using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// A small NTFS volume made by hand that can also answer like a live one: single records the way the driver gives them (check values already put back), and a change journal that
/// says which records changed. Every raw read is checked to be a whole number of sectors at a sector offset, as a real volume demands.
/// </summary>
internal sealed class FakeNtfsVolume : INtfsVolume
{
    public const long Mb = 1024 * 1024;
    public const int RecordCount = 32;
    public const int Sector = 512;
    private readonly byte[] image = new byte[4096 * (1 + RecordCount / 4 + 1)];
    private readonly List<(long Usn, long Frn)> events = [];
    private long next = 1000;

    public int RawReads, BulkReads, RecordReads;
    public long JournalId = 100, FirstUsn = 1000, FreeClusterCount = 400_000;
    public bool JournalEnabled = true, CanAskForRecords = true;

    public FakeNtfsVolume(long serial = 7) => Volume = new NtfsVolume(Sector, 4096, MftRecord.Size, MftStartLcn: 1, MftValidDataLength: RecordCount * MftRecord.Size, TotalClusters: 1_000_000, FreeClusters: 400_000, Serial: serial);

    public NtfsVolume Volume { get; }

    /// <summary>The volume as most tests want it: $MFT itself, the root, a Users folder with a big file and a file whose size lives in an extension record, and a Docs folder with a note.</summary>
    public static FakeNtfsVolume Standard(long serial = 7)
    {
        var volume = new FakeNtfsVolume(serial);
        volume.Put(0, MftRecord.File("$MFT", 5).NonResident(RecordCount * MftRecord.Size, RecordCount * MftRecord.Size, runs: [0x11, 0x08, 0x01, 0x00]).Build(), journal: false);
        volume.Put(5, MftRecord.Folder(".", 5).Build(), journal: false);
        volume.Put(6, MftRecord.Folder("Users", 5).Build(), journal: false);
        volume.Put(7, MftRecord.File("big.iso", 6).NonResident(100 * Mb, 99 * Mb).Build(), journal: false);
        volume.Put(8, MftRecord.File("a.txt", 6).DataIn(9).Build(), journal: false);
        volume.Put(9, new MftRecord(baseRecord: 8).NonResident(8192, 5000).Build(), journal: false);
        volume.Put(10, MftRecord.Folder("Docs", 5).Build(), journal: false);
        volume.Put(11, MftRecord.File("notes.txt", 10).NonResident(4096, 4000).Build(), journal: false);
        return volume;
    }

    /// <summary>What every file of <see cref="Standard"/> takes: the table, the big file, the file in two records, and the note.</summary>
    public const long StandardBytes = RecordCount * MftRecord.Size + 100 * Mb + 8192 + 4096;

    /// <summary>Writes a record into the table; a change the journal will report, unless <paramref name="journal"/> is false.</summary>
    public void Put(int number, byte[] record, bool journal = true)
    {
        record.CopyTo(image, 4096 + number * MftRecord.Size);
        if (journal) Note(number);
    }

    /// <summary>Frees a record, as deleting its file does.</summary>
    public void Free(int number, bool journal = true) => Put(number, new MftRecord(flags: 0).Name("gone", 5).Build(), journal);

    /// <summary>Makes the journal report a change to a record, without changing the record.</summary>
    public void Note(long number) { events.Add((next, number | (5L << 48))); next += 96; }

    /// <summary>The journal was deleted and made again: it has a new identity and none of the old changes.</summary>
    public void ResetJournal() { JournalId++; FirstUsn = next; events.Clear(); }

    /// <summary>The oldest changes of the journal were thrown away to make room.</summary>
    public void WrapJournal() { FirstUsn = next; events.Clear(); }

    private int Check(long offset, Span<byte> destination)
    {
        Assert.True(offset % Sector == 0 && destination.Length % Sector == 0, $"read of {destination.Length} at {offset} is not whole sectors");
        if (offset >= image.Length) return 0;
        var count = (int)Math.Min(destination.Length, image.Length - offset);
        image.AsSpan((int)offset, count).CopyTo(destination);
        return count;
    }

    public VolumeRead Read => (offset, destination) => { RawReads++; return Check(offset, destination); };
    public VolumeRead? Bulk => (offset, destination) => { BulkReads++; return Check(offset, destination); };

    RecordRead? INtfsVolume.Records => CanAskForRecords ? Driver : null;

    private bool Driver(long number, Span<byte> destination)
    {
        RecordReads++;
        if (number < 0 || number >= RecordCount) return false;
        var record = image.AsSpan(4096 + (int)number * MftRecord.Size, MftRecord.Size).ToArray();
        // A record that is free is answered with another one by the real driver, which the caller does not take for the one it asked about.
        if (!NtfsMftParser.TryApplyFixup(record) || !NtfsMftParser.TryRead(record, out var facts) || !facts.InUse) return false;
        record.CopyTo(destination);
        return true;
    }

    public UsnJournal? QueryJournal() => JournalEnabled ? new UsnJournal(JournalId, FirstUsn, next) : null;

    public bool ReadChanges(UsnJournal journal, long startUsn, int limit, HashSet<long> changed, out long nextUsn)
    {
        nextUsn = startUsn;
        if (journal.Id != JournalId || startUsn < FirstUsn) return false;
        foreach (var (usn, frn) in events) if (usn >= startUsn) changed.Add(frn & NtfsMftParser.RecordNumberMask);
        nextUsn = next;
        return true;
    }

    public long FreeClusters() => FreeClusterCount;

    public void Dispose() { }
}
