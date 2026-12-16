using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class NtfsUsnIndexTests
{
    private const long Mb = FakeNtfsVolume.Mb;
    private static (NtfsScanService Service, FakeNtfsVolume Volume) Rig(FakeNtfsVolume? volume = null)
    {
        volume ??= FakeNtfsVolume.Standard();
        return (new NtfsScanService(_ => volume), volume);
    }

    private static SpaceScanResult Scan(NtfsScanService service, bool full = false, CancellationToken token = default) => service.Scan(@"X:\", full, null, token);

    private static void SameMap(SpaceScanResult expected, SpaceScanResult actual)
    {
        Assert.Equal((expected.ScannedAllocatedBytes, expected.ScannedLogicalBytes, expected.TotalFiles, expected.TotalFolders), (actual.ScannedAllocatedBytes, actual.ScannedLogicalBytes, actual.TotalFiles, actual.TotalFolders));
        Assert.Equal(expected.Nodes.Select(x => (x.Name, x.ParentId, x.AllocatedBytes, x.FileCount, x.FolderCount, x.IsFile)), actual.Nodes.Select(x => (x.Name, x.ParentId, x.AllocatedBytes, x.FileCount, x.FolderCount, x.IsFile)));
        Assert.Equal(expected.LargestFiles.Select(x => (x.Path, x.AllocatedBytes)), actual.LargestFiles.Select(x => (x.Path, x.AllocatedBytes)));
        Assert.Equal(expected.CategoryBytes, actual.CategoryBytes);
    }

    [Fact]
    public void TheFirstLookAtADriveReadsTheTableAndIsRemembered()
    {
        var (service, volume) = Rig();
        var result = Scan(service);
        Assert.Equal("mft", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes, result.ScannedAllocatedBytes);
        Assert.Equal(1, service.Remembered);
        Assert.True(volume.RawReads + volume.BulkReads > 0);
    }

    [Fact]
    public void WhenNothingChangedTheMapComesBackWithoutReadingAnything()
    {
        var (service, volume) = Rig();
        var first = Scan(service);
        volume.RawReads = volume.BulkReads = 0;
        volume.FreeClusterCount = 100_000;

        var again = Scan(service);
        Assert.Equal(0, volume.RawReads + volume.BulkReads);
        Assert.Equal(first.ScannedAllocatedBytes, again.ScannedAllocatedBytes);
        Assert.Equal(first.Nodes, again.Nodes);
        // Only what is cheap to ask is brought up to date: the free space.
        Assert.Equal(100_000L * 4096, again.FreeVolumeBytes);
        Assert.Equal(400_000L * 4096, first.FreeVolumeBytes);
    }

    [Fact]
    public void ANewFileIsAddedFromTheJournalAloneAndEverythingAboveItGrows()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.RawReads = volume.BulkReads = 0;
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * Mb, 50 * Mb).Build());

        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Equal(0, volume.RawReads + volume.BulkReads);
        Assert.Equal(FakeNtfsVolume.StandardBytes + 50 * Mb, result.ScannedAllocatedBytes);
        Assert.Equal(5, result.TotalFiles);
        Assert.Contains(result.LargestFiles, x => x.Path == @"X:\Users\new.bin" && x.AllocatedBytes == 50 * Mb);
        Assert.Equal(150 * Mb + 8192, result.Nodes.Single(x => x.Name == "Users").AllocatedBytes);
    }

    [Fact]
    public void AFileThatGrewAndOneThatShrankAreSizedAgain()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(7, MftRecord.File("big.iso", 6).NonResident(300 * Mb, 299 * Mb).Build());
        Assert.Equal(FakeNtfsVolume.StandardBytes + 200 * Mb, Scan(service).ScannedAllocatedBytes);
        volume.Put(7, MftRecord.File("big.iso", 6).NonResident(10 * Mb, 9 * Mb).Build());
        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes - 90 * Mb, result.ScannedAllocatedBytes);
        Assert.Equal(9 * Mb, result.LargestFiles.Single(x => x.Name == "big.iso").LogicalBytes);
    }

    [Fact]
    public void ADeletedFileLeavesTheMap()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Free(7);
        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes - 100 * Mb, result.ScannedAllocatedBytes);
        Assert.Equal(3, result.TotalFiles);
        Assert.DoesNotContain(result.LargestFiles, x => x.Name == "big.iso");
        // Gone for good: nothing left to see from the next look either.
        Assert.Equal(3, Scan(service).TotalFiles);
    }

    [Fact]
    public void ARenamedAndMovedFileIsInItsNewFolderAndOutOfTheOld()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(11, MftRecord.File("moved.txt", 6).NonResident(4096, 4000).Build());
        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes, result.ScannedAllocatedBytes);
        var docs = result.Nodes.Single(x => x.Name == "Docs");
        Assert.Equal((0, 0), (docs.FileCount, docs.AllocatedBytes));
        Assert.Equal(3, result.Nodes.Single(x => x.Name == "Users").FileCount);
        Assert.Contains(result.LargestFiles, x => x.Path == @"X:\Users\moved.txt");
        Assert.DoesNotContain(result.LargestFiles, x => x.Name == "notes.txt");
    }

    [Fact]
    public void ARenameToALongerNameAndBackAgainKeepsTheNames()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(11, MftRecord.File("a much longer name for the notes.txt", 10).NonResident(4096, 4000).Build());
        Assert.Contains(Scan(service).LargestFiles, x => x.Path == @"X:\Docs\a much longer name for the notes.txt");
        volume.Put(11, MftRecord.File("n.txt", 10).NonResident(4096, 4000).Build());
        Assert.Contains(Scan(service).LargestFiles, x => x.Path == @"X:\Docs\n.txt");
    }

    [Fact]
    public void AChangeInAnExtensionRecordRebuildsItsWholeFile()
    {
        var (service, volume) = Rig();
        Scan(service);
        // a.txt keeps its data in record 9; the journal names record 9, but the file is what changed.
        volume.Put(9, new MftRecord(baseRecord: 8).NonResident(20_000, 19_000).Build());
        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes - 8192 + 20_000, result.ScannedAllocatedBytes);
        Assert.Contains(result.LargestFiles, x => x.Name == "a.txt" && x.AllocatedBytes == 20_000);
        Assert.Equal(4, result.TotalFiles);
    }

    [Fact]
    public void AFileWhosePiecesAreListedInTheBaseRecordIsReadWithThem()
    {
        var (service, volume) = Rig();
        Scan(service);
        // A new file whose name and times are in its own record and whose data is in another, named by an attribute list.
        volume.Put(13, MftRecord.File("split.bin", 6).DataIn(14).Build());
        volume.Put(14, new MftRecord(baseRecord: 13).NonResident(7 * Mb, 7 * Mb).Build());
        var result = Scan(service);
        Assert.Equal("mft-usn", result.Method);
        Assert.Contains(result.LargestFiles, x => x.Path == @"X:\Users\split.bin" && x.AllocatedBytes == 7 * Mb);
    }

    [Fact]
    public void WhateverWasDoneTheMapIsTheSameAsReadingTheWholeTableAgain()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * Mb, 50 * Mb).Build());
        Scan(service);
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(70 * Mb, 70 * Mb).Build());
        volume.Free(11);
        volume.Put(15, MftRecord.Folder("Deep", 10).Build());
        volume.Put(16, MftRecord.File("inside.bin", 15).NonResident(20 * Mb, 20 * Mb).Build());
        Scan(service);
        volume.Put(16, MftRecord.File("inside.bin", 6).NonResident(21 * Mb, 20 * Mb).Build());
        var incremental = Scan(service);
        Assert.Equal("mft-usn", incremental.Method);
        // Asking over and over must not add anything twice.
        SameMap(incremental, Scan(service));
        SameMap(incremental, Scan(service));
        var full = Scan(service, full: true);
        Assert.Equal("mft", full.Method);
        SameMap(full, incremental);
    }

    [Fact]
    public void AJournalThatWasResetOrWrappedMeansTheTableIsReadAgain()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * Mb, 50 * Mb).Build());
        volume.ResetJournal();
        volume.RawReads = volume.BulkReads = 0;
        var reset = Scan(service);
        Assert.Equal("mft", reset.Method);
        Assert.True(volume.RawReads + volume.BulkReads > 0);
        Assert.Equal(FakeNtfsVolume.StandardBytes + 50 * Mb, reset.ScannedAllocatedBytes);

        // The new journal is what is remembered from now on: the next look is quick.
        volume.RawReads = volume.BulkReads = 0;
        Assert.Equal("mft", Scan(service).Method);
        Assert.Equal(0, volume.RawReads + volume.BulkReads);

        volume.Put(13, MftRecord.File("later.bin", 6).NonResident(5 * Mb, 5 * Mb).Build());
        volume.WrapJournal();
        var wrapped = Scan(service);
        Assert.Equal("mft", wrapped.Method);
        Assert.Contains(wrapped.LargestFiles, x => x.Name == "later.bin");
    }

    [Fact]
    public void ManyChangesAreReadFromTheWholeTableInstead()
    {
        var (service, volume) = Rig();
        Scan(service);
        var table = NtfsMftScanner.ReadTable(volume.Volume, volume.Read, volume.Bulk, ((INtfsVolume)volume).Records, null, CancellationToken.None);
        var first = table.Builder.Build(NtfsMftParser.RootRecord, @"X:\", "mft", 0, 0, TimeSpan.Zero, 0, CancellationToken.None);
        var index = new NtfsVolumeIndex('X', volume.Volume, table.Builder, volume.QueryJournal()!.Value, first);
        for (var i = 12; i < 15; i++) volume.Put(i, MftRecord.File($"f{i}.bin", 6).NonResident(Mb, Mb).Build());

        Assert.Equal(RefreshOutcome.FullScanNeeded, NtfsUsnDelta.Refresh(index, volume, CancellationToken.None, out _, limit: 2));
        Assert.Equal(RefreshOutcome.Updated, NtfsUsnDelta.Refresh(index, volume, CancellationToken.None, out var updated, limit: 3));
        Assert.Equal(first.ScannedAllocatedBytes + 3 * Mb, updated.ScannedAllocatedBytes);
    }

    [Fact]
    public void AskingForAFullScanReadsTheTableEvenWhenItCouldHaveSkippedIt()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.RawReads = volume.BulkReads = 0;
        var result = Scan(service, full: true);
        Assert.Equal("mft", result.Method);
        Assert.True(volume.RawReads + volume.BulkReads > 0);
    }

    [Fact]
    public void ADriveWithNoJournalOrNoWayToAskForRecordsIsNotRemembered()
    {
        var (service, volume) = Rig();
        volume.JournalEnabled = false;
        Scan(service);
        Assert.Equal(0, service.Remembered);
        volume.JournalEnabled = true; volume.CanAskForRecords = false;
        Scan(service);
        Assert.Equal(0, service.Remembered);
    }

    [Fact]
    public void OnlyTheTwoDrivesLookedAtLastAreRemembered()
    {
        var drives = new Dictionary<char, FakeNtfsVolume> { ['C'] = FakeNtfsVolume.Standard(), ['D'] = FakeNtfsVolume.Standard(), ['E'] = FakeNtfsVolume.Standard() };
        var service = new NtfsScanService(letter => drives[letter]);
        foreach (var letter in "CDE") service.Scan($@"{letter}:\", false, null, CancellationToken.None);
        Assert.Equal(2, service.Remembered);

        drives['C'].RawReads = drives['C'].BulkReads = drives['E'].RawReads = drives['E'].BulkReads = 0;
        Assert.Equal("mft", service.Scan(@"E:\", false, null, CancellationToken.None).Method);
        Assert.Equal(0, drives['E'].RawReads + drives['E'].BulkReads);
        // C was the one let go, so it is read again.
        service.Scan(@"C:\", false, null, CancellationToken.None);
        Assert.True(drives['C'].RawReads + drives['C'].BulkReads > 0);

        service.Clear();
        Assert.Equal(0, service.Remembered);
    }

    [Fact]
    public void ARefreshThatIsStoppedForgetsWhatItHalfDid()
    {
        var (service, volume) = Rig();
        Scan(service);
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * Mb, 50 * Mb).Build());
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => Scan(service, token: stopped.Token));
        Assert.Equal(0, service.Remembered);
        var result = Scan(service);
        Assert.Equal("mft", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes + 50 * Mb, result.ScannedAllocatedBytes);
    }

    [Fact]
    public void ADifferentVolumeUnderTheSameLetterIsNotMistakenForTheOldOne()
    {
        var current = FakeNtfsVolume.Standard();
        var service = new NtfsScanService(_ => current);
        Scan(service);
        // Another disk in the same slot: its journal may look just like the old one's, but its serial number does not.
        current = FakeNtfsVolume.Standard(serial: 8);
        current.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * Mb, 50 * Mb).Build(), journal: false);
        var result = Scan(service);
        Assert.Equal("mft", result.Method);
        Assert.Equal(FakeNtfsVolume.StandardBytes + 50 * Mb, result.ScannedAllocatedBytes);
    }
}
