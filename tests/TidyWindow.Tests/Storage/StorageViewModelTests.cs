using System.Diagnostics;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class StorageViewModelTests : IDisposable
{
    private const int Kb = 1024;
    private readonly string root = Path.Combine(Path.GetTempPath(), "tidywindow-storage-" + Guid.NewGuid().ToString("N"));
    private readonly Rig rig;

    public StorageViewModelTests()
    {
        Directory.CreateDirectory(root);
        rig = new Rig(Path.Combine(Path.GetTempPath(), "tidywindow-storage-undo-" + Guid.NewGuid().ToString("N")));
        // The files these tests write are small, so the search looks at files from 64 KB.
        rig.Model.MinSizeIndex = 0;
    }

    public void Dispose()
    {
        rig.Model.Dispose(); rig.Toasts.Dispose();
        try { Directory.Delete(root, true); } catch (IOException) { }
        try { Directory.Delete(rig.Undo.Folder, true); } catch (IOException) { }
    }

    private sealed class FakeEngine : IStorageEngine
    {
        public List<DriveSummary> DriveList = [new(@"C:\", "Windows", "NTFS", 1000, 400, true), new(@"D:\", "", "exFAT", 500, 250, true)];
        public Func<string, Task<SpaceScanOutcome>> OnScan = _ => throw new InvalidOperationException("no scan expected");
        public Func<VhdxCompactRequest, Task<VhdxCompactResult>> OnCompact = _ => throw new InvalidOperationException("no compact expected");
        public List<VhdxDisk> DiskList = [];
        public readonly List<string> Scans = [], CustomAtLookups = [];
        public readonly List<VhdxCompactRequest> Compacts = [];
        public readonly List<DuplicateOptions> Searches = [];
        public int DiskLookups;
        public string? UndoFolder;

        public IReadOnlyList<DriveSummary> Drives() => DriveList;
        public Task<SpaceScanOutcome> ScanAsync(string path, IProgress<SpaceScanProgress> progress, CancellationToken token) { Scans.Add(path); progress.Report(new SpaceScanProgress("Reading", 5, 10, 1)); return OnScan(path); }
        public Task<IReadOnlyList<VhdxDisk>> DisksAsync(IEnumerable<string> custom, CancellationToken token) { DiskLookups++; CustomAtLookups.AddRange(custom); return Task.FromResult<IReadOnlyList<VhdxDisk>>(DiskList.ToList()); }
        public Task<VhdxCompactResult> CompactAsync(VhdxCompactRequest request, IProgress<string> steps) { Compacts.Add(request); steps.Report("Compacting"); return OnCompact(request); }
        public Task<DuplicateScanResult> FindDuplicatesAsync(DuplicateOptions options, IProgress<DuplicateProgress> progress, CancellationToken token) { Searches.Add(options); return new DuplicateScanner(UndoFolder is null ? [] : [UndoFolder]).ScanAsync(options, progress, token); }
    }

    private sealed class Rig : IDisposable
    {
        public readonly FakeEngine Engine = new();
        public readonly CleanupQuarantine Undo;
        public readonly ToastCenter Toasts;
        public readonly StorageViewModel Model;
        public readonly List<(string Title, string Body, string Yes)> Asked = [];
        public readonly List<ProcessStartInfo> Started = [];
        public bool Answer = true;
        public string? Folder, File;

        public Rig(string undoFolder)
        {
            Undo = new CleanupQuarantine(undoFolder);
            Engine.UndoFolder = undoFolder;
            Toasts = new ToastCenter(action => action(), new ActivityLog());
            Model = new StorageViewModel(Engine, Undo, new ActivityLog(), action => action(), Toasts, () => Task.FromResult(Folder), _ => Task.FromResult(File), (title, body, yes) => { Asked.Add((title, body, yes)); return Task.FromResult(Answer); }, Started.Add);
        }

        public IEnumerable<string> ToastTitles => Toasts.Items.Select(x => x.Title);
        public void Dispose() { try { Directory.Delete(Undo.Folder, true); } catch (IOException) { } }
    }

    private string Write(string relative, int size, byte seed = 1, int ageDays = 0)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)(seed + i % 251);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTime(path, DateTime.Now.AddDays(-ageDays));
        return Path.GetFullPath(path);
    }

    private Task<SpaceScanOutcome> Walk(string path, string? note = null) => DirectorySpaceScanner.ScanAsync(path, null, CancellationToken.None).ContinueWith(x => new SpaceScanOutcome(x.Result, note));

    // ---- Space Map ----

    [Fact]
    public void ThePageStartsQuietWithTheDrivesListedAndNothingScanned()
    {
        rig.Model.Open();
        Assert.Equal(["C:  Windows", "D:"], rig.Model.Drives.Select(x => x.Title).ToArray());
        Assert.Equal("600 B of 1000 B used", rig.Model.Drives[0].UsageText);
        Assert.False(rig.Model.HasMap);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.SpaceEmptyVisibility);
        Assert.Equal(CleanupTone.Info, rig.Model.StatusTone);
        Assert.False(rig.Model.Busy);
        Assert.Empty(rig.Engine.Scans);
        Assert.Equal(0, rig.Engine.DiskLookups);
    }

    [Fact]
    public async Task AScanFillsTheMapTheCrumbsAndTheLists()
    {
        Write("big/inner/a.bin", 300 * Kb); Write("big/b.bin", 200 * Kb); Write("small/s.bin", 10 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        rig.Model.Open();
        await rig.Model.ScanAsync(root);

        Assert.True(rig.Model.HasMap);
        Assert.Equal(new[] { root }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
        Assert.Equal(new[] { "big", "small" }, rig.Model.Rows.Select(x => x.Name).ToArray());
        Assert.Equal(new[] { "big", "small" }, rig.Model.TreemapItems.Select(x => x.Name).ToArray());
        Assert.All(rig.Model.TreemapItems, x => Assert.True(x.IsFolder));
        Assert.Equal(CleanupTone.Good, rig.Model.StatusTone);
        Assert.Contains("3 files", rig.Model.Status);
        Assert.Equal(new[] { "Found", "Files", "Took" }, rig.Model.Stats.Select(x => x.Label).ToArray());
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.SpaceEmptyVisibility);
        Assert.Equal(root, rig.Model.Target);
    }

    [Fact]
    public async Task ClosingTheMapAndOpeningTheSameDriveAgainShowsItFromMemoryWithoutReadingAnything()
    {
        Write("big/inner/a.bin", 300 * Kb); Write("big/b.bin", 200 * Kb); Write("small/s.bin", 10 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var rows = rig.Model.Rows.Select(x => x.Name).ToArray();
        var found = rig.Model.Stats.Select(x => x.Value).ToArray();

        rig.Model.CloseMap();
        Assert.False(rig.Model.HasMap);
        Assert.Empty(rig.Model.Rows);
        await rig.Model.OpenTargetAsync(root);

        Assert.Single(rig.Engine.Scans);
        Assert.True(rig.Model.HasMap);
        Assert.False(rig.Model.ScanOverlay);
        Assert.Equal(root, rig.Model.Target);
        Assert.Equal(rows, rig.Model.Rows.Select(x => x.Name).ToArray());
        Assert.Equal(new[] { root }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
        Assert.Equal(found, rig.Model.Stats.Select(x => x.Value).ToArray());
        Assert.Equal(CleanupTone.Good, rig.Model.StatusTone);
        Assert.Contains("Scan again", rig.Model.Status);
    }

    [Fact]
    public async Task AFolderInsideADriveReadEarlierIsShownFromMemoryWhenTheAddressBarGoesThere()
    {
        Write("big/inner/a.bin", 300 * Kb); Write("big/b.bin", 200 * Kb); Write("small/s.bin", 10 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        rig.Model.CloseMap();

        await rig.Model.GoToPathAsync(Path.Combine(root, "big", "inner"));
        Assert.Single(rig.Engine.Scans);
        Assert.Equal(new[] { root, "big", "inner" }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
        Assert.Equal(root, rig.Model.Target);

        // Opening a folder that is inside the remembered scan works the same way; the drive's own entry is the one remembered.
        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(Path.Combine(root, "big"));
        Assert.Single(rig.Engine.Scans);
        Assert.Equal(new[] { root, "big" }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
    }

    [Fact]
    public async Task APlaceThatWasNeverReadIsReadAndThenRemembered()
    {
        var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
        Write("other/o.bin", 100 * Kb); Write("a/a.bin", 100 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.OpenTargetAsync(other);
        Assert.Equal(new[] { other }, rig.Engine.Scans);
        // A folder that was read does not stand in for the one around it.
        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal(new[] { other, root }, rig.Engine.Scans);
        // Reading the bigger one replaced what was remembered of the smaller one inside it, so there is one answer for that folder.
        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(other);
        await rig.Model.OpenTargetAsync(other);
        Assert.Equal(2, rig.Engine.Scans.Count);
    }

    [Fact]
    public async Task ScanAgainAlwaysAsksTheEngineAndTheNewAnswerReplacesTheOldOne()
    {
        Write("big/a.bin", 300 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        Write("big/b.bin", 300 * Kb);
        await rig.Model.ScanAgainAsync();
        Assert.Equal(2, rig.Engine.Scans.Count);
        Assert.Contains("2 files", rig.Model.Status);

        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal(2, rig.Engine.Scans.Count);
        Assert.Contains("2 files", rig.Model.Status);
    }

    [Fact]
    public async Task MovingABigFileToTheUndoFolderForgetsTheScansThatHeldItAndUndoForgetsThemAll()
    {
        var file = Write("a/huge.bin", 300 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var row = Assert.Single(rig.Model.Largest);
        await rig.Model.QuarantineLargeFileAsync(row);
        Assert.False(File.Exists(file));

        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal(2, rig.Engine.Scans.Count);
        Assert.DoesNotContain(rig.Model.Largest, x => x.Name == "huge.bin");

        rig.Model.CloseMap();
        await rig.Model.UndoHeldAsync();
        Assert.True(File.Exists(file));
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal(3, rig.Engine.Scans.Count);
        Assert.Contains(rig.Model.Largest, x => x.Name == "huge.bin");
    }

    [Fact]
    public async Task AScanOfAnotherPlaceDoesNotForgetWhatWasMovedElsewhere()
    {
        var elsewhere = Path.Combine(root, "elsewhere"); Directory.CreateDirectory(elsewhere);
        Write("elsewhere/e.bin", 100 * Kb);
        var big = Write("kept/huge.bin", 300 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(elsewhere);
        rig.Model.CloseMap();
        await rig.Model.ScanAsync(Path.Combine(root, "kept"));
        var row = Assert.Single(rig.Model.Largest);
        await rig.Model.QuarantineLargeFileAsync(row);
        Assert.False(File.Exists(big));

        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(elsewhere);
        Assert.Equal(2, rig.Engine.Scans.Count);
    }

    [Theory]
    [InlineData(0.2, "1 ms")]
    [InlineData(42, "42 ms")]
    [InlineData(480, "480 ms")]
    [InlineData(999.7, "999 ms")]
    [InlineData(1000, "1.0 s")]
    [InlineData(1500, "1.5 s")]
    [InlineData(9949, "9.9 s")]
    [InlineData(10_000, "10 s")]
    [InlineData(41_400, "41 s")]
    public async Task HowLongAScanTookIsWrittenInMillisecondsWhenItWasQuick(double milliseconds, string text)
    {
        Write("a/a.bin", 100 * Kb);
        rig.Engine.OnScan = async path =>
        {
            var outcome = await Walk(path);
            return outcome with { Result = outcome.Result with { Elapsed = TimeSpan.FromMilliseconds(milliseconds) } };
        };
        await rig.Model.ScanAsync(root);
        var took = rig.Model.Stats.Single(x => x.Label == "Took").Value;
        Assert.Equal(text.Replace('.', System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator[0]), took);
        Assert.Contains($"read in {took}.", rig.Model.Status);
    }

    [Fact]
    public async Task GoingIntoAFolderShowsItsContentsAndTheWayBackUp()
    {
        Write("big/inner/a.bin", 300 * Kb); Write("big/b.bin", 200 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var big = rig.Model.Rows.Single(x => x.Name == "big");
        Assert.True(big.IsFolder);

        rig.Model.OpenNode(big.NodeId);
        Assert.Equal(new[] { root, "big" }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
        // Small files are not listed one by one; they are the folder's "smaller files", counted in its size.
        Assert.Equal(new[] { "inner" }, rig.Model.Rows.Select(x => x.Name).ToArray());
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.SmallItemsVisibility);
        Assert.True(rig.Model.CanGoUp);
        Assert.Equal(Path.Combine(root, "big"), rig.Model.PathOfNode(big.NodeId));

        rig.Model.GoUp();
        Assert.False(rig.Model.CanGoUp);
        Assert.Equal(new[] { root }, rig.Model.Crumbs.Select(x => x.Name).ToArray());
        // Something that is not a folder of the map is not a place to go into.
        rig.Model.Navigate(999_999);
        Assert.Single(rig.Model.Crumbs);
    }

    [Fact]
    public async Task TheMapIsHandedOverInOnePieceWithTheWayTheStepWent()
    {
        Write("big/inner/a.bin", 600 * Kb); Write("big/b.bin", 600 * Kb); Write("other/c.bin", 600 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);

        // A new map is not a step from anywhere.
        var first = rig.Model.TreemapSnapshot!;
        Assert.Equal(0, first.Direction);
        Assert.Equal(rig.Model.TreemapItems, first.Items);
        Assert.Equal(rig.Model.TreemapRemainder, first.RemainderBytes);

        var big = rig.Model.Rows.Single(x => x.Name == "big");
        rig.Model.OpenNode(big.NodeId);
        Assert.Equal((1, big.NodeId), (rig.Model.TreemapSnapshot!.Direction, rig.Model.TreemapSnapshot.FolderId));
        Assert.Equal(new[] { "inner" }, rig.Model.TreemapSnapshot.Items.Select(x => x.Name).ToArray());

        var inner = rig.Model.Rows.Single(x => x.Name == "inner");
        rig.Model.OpenNode(inner.NodeId);
        Assert.Equal(1, rig.Model.TreemapSnapshot!.Direction);

        // Back up is -1, whether by the Up button or by a crumb several levels away.
        rig.Model.GoUp();
        Assert.Equal((-1, big.NodeId), (rig.Model.TreemapSnapshot!.Direction, rig.Model.TreemapSnapshot.FolderId));
        rig.Model.OpenNode(inner.NodeId);
        rig.Model.Navigate(rig.Model.Crumbs[0].NodeId);
        Assert.Equal(-1, rig.Model.TreemapSnapshot!.Direction);

        // A step sideways (a folder that is neither above nor below) and the same folder again are not a glide.
        var other = rig.Model.Rows.Single(x => x.Name == "other");
        rig.Model.OpenNode(big.NodeId);
        rig.Model.Navigate(other.NodeId);
        Assert.Equal(0, rig.Model.TreemapSnapshot!.Direction);
        rig.Model.Navigate(other.NodeId);
        Assert.Equal(0, rig.Model.TreemapSnapshot!.Direction);

        // Coming back to a map from memory is a new map again.
        rig.Model.CloseMap();
        Assert.Null(rig.Model.TreemapSnapshot);
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal(0, rig.Model.TreemapSnapshot!.Direction);
        Assert.Single(rig.Engine.Scans);
    }

    [Fact]
    public async Task AFolderOfHundredsOfFoldersIsDrawnFromTheBiggestAndTheRestJoinsWhatIsLeftOver()
    {
        const int folders = 70;
        for (var i = 0; i < folders; i++) Write($"d{i:00}/sub/f.bin", (520 + i) * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);

        Assert.Equal(folders, rig.Model.Rows.Count);
        Assert.Equal(StorageViewModel.MaxMapTiles, rig.Model.TreemapItems.Count);
        Assert.Same(rig.Model.TreemapItems, rig.Model.TreemapSnapshot!.Items);
        // The map still adds up to the folder: what was cut is in the leftover, not lost.
        var everything = rig.Model.Rows.Sum(x => x.Node.AllocatedBytes);
        Assert.Equal(everything, rig.Model.TreemapItems.Sum(x => x.Bytes) + rig.Model.TreemapRemainder);
        var beyond = rig.Model.Rows.Skip(StorageViewModel.MaxMapTiles).Sum(x => x.Node.AllocatedBytes);
        Assert.Equal(beyond, rig.Model.TreemapRemainder);
        Assert.Equal(rig.Model.Rows.Take(StorageViewModel.MaxMapTiles).Select(x => x.NodeId), rig.Model.TreemapItems.Select(x => x.NodeId));
        // Only the biggest folders carry a look at their contents, and it is what is in them.
        var previewed = rig.Model.TreemapItems.Where(x => x.Preview is not null).ToList();
        Assert.Equal(16, previewed.Count);
        Assert.Equal(rig.Model.TreemapItems.Take(16).Select(x => x.NodeId), previewed.Select(x => x.NodeId));
        Assert.Equal(new[] { "sub" }, previewed[0].Preview!.Select(x => x.Name).ToArray());
    }

    [Fact]
    public async Task GoingIntoAFolderLeavesTheStatusAndTheScanNumbersAlone()
    {
        Write("big/inner/a.bin", 600 * Kb); Write("big/b.bin", 600 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var stats = rig.Model.Stats.ToList();
        var raised = new List<string?>(); var statChanges = 0;
        rig.Model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        rig.Model.Stats.CollectionChanged += (_, _) => statChanges++;

        rig.Model.OpenNode(rig.Model.Rows.Single(x => x.Name == "big").NodeId);
        rig.Model.GoUp();

        Assert.Equal(0, statChanges);
        Assert.Equal(stats, rig.Model.Stats.ToList());
        Assert.DoesNotContain(raised, x => x is nameof(StorageViewModel.Status) or nameof(StorageViewModel.StatusTitle) or nameof(StorageViewModel.StatsVisibility) or nameof(StorageViewModel.HasMap) or nameof(StorageViewModel.ScanOverlay));
        Assert.Contains(nameof(StorageViewModel.TreemapSnapshot), raised);
        Assert.Contains(nameof(StorageViewModel.CurrentPath), raised);
    }

    [Fact]
    public void TheMapIsTintedByKindOfFileUntilToldOtherwiseAndSwitchingTellsThePage()
    {
        Assert.Equal(TreemapColorMode.Category, rig.Model.TreemapColorMode);
        Assert.True(rig.Model.ColorByType); Assert.False(rig.Model.ColorByFolder);
        var raised = new List<string?>();
        rig.Model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        rig.Model.TreemapColorMode = TreemapColorMode.Folder;
        Assert.True(rig.Model.ColorByFolder); Assert.False(rig.Model.ColorByType);
        Assert.Contains(nameof(StorageViewModel.TreemapColorMode), raised);
        rig.Model.TreemapColorMode = TreemapColorMode.Folder;
        Assert.Single(raised, nameof(StorageViewModel.TreemapColorMode));
    }

    [Fact]
    public async Task TheColourKeyFollowsTheThemeWithoutReadingAnything()
    {
        Write("a/x.mkv", 600 * Kb); Write("a/y.zip", 300 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var video = rig.Model.Categories.Single(x => x.Category == FileCategory.Video);
        var dark = ThemeCatalog.All.First(x => !x.IsLight); var light = ThemeCatalog.All.First(x => x.IsLight);
        var changed = 0;
        video.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CategoryRow.Swatch)) changed++; };

        rig.Model.UseTheme(light);
        Assert.Equal(TreemapPalette.SwatchOf(FileCategory.Video, light).Fill, video.SwatchColor);
        rig.Model.UseTheme(dark);
        Assert.Equal(TreemapPalette.SwatchOf(FileCategory.Video, dark).Fill, video.SwatchColor);
        Assert.Equal(2, changed);
        Assert.Single(rig.Engine.Scans);
    }

    [Fact]
    public async Task ATileClickGoesIntoAFolderAndShowsAFileInExplorer()
    {
        // Only files of 10 MB or more are tiles of their own.
        var file = Write("one/f.bin", 11 * 1024 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var folder = rig.Model.TreemapItems.Single();
        rig.Model.InvokeTile(new TreemapTile(folder.NodeId, folder.Name, "", 1, folder.Category, true, false, 0, 0, 1, 1));
        Assert.Equal(2, rig.Model.Crumbs.Count);

        var inner = rig.Model.TreemapItems.Single();
        rig.Model.InvokeTile(new TreemapTile(inner.NodeId, inner.Name, "", 1, inner.Category, false, false, 0, 0, 1, 1));
        var start = Assert.Single(rig.Started);
        Assert.Equal("explorer.exe", start.FileName);
        Assert.Equal($"/select,\"{file}\"", start.Arguments);

        rig.Model.InvokeTile(new TreemapTile(-1, "Other items", "", 1, FileCategory.Other, false, true, 0, 0, 1, 1));
        Assert.Single(rig.Started);
    }

    [Fact]
    public async Task TheBiggestFilesShowOnlyWhatIsInsideTheFolderBeingLookedAt()
    {
        Write("a/x.bin", 300 * Kb); Write("b/y.bin", 200 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        Assert.Equal(2, rig.Model.Largest.Count);
        rig.Model.OpenNode(rig.Model.Rows.Single(x => x.Name == "b").NodeId);
        Assert.Equal(new[] { "y.bin" }, rig.Model.Largest.Select(x => x.Name).ToArray());
        rig.Model.List = SpaceList.Files;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.FilesVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.FoldersVisibility);
    }

    [Fact]
    public async Task ScanningOnlyReadsSoItNeverHoldsUpClosing()
    {
        var release = new TaskCompletionSource<SpaceScanOutcome>();
        rig.Engine.OnScan = _ => release.Task;
        var scan = rig.Model.ScanAsync(root);
        Assert.True(rig.Model.Reading);
        Assert.True(rig.Model.ScanOverlay);
        Assert.False(rig.Model.Busy);
        Assert.Equal("Stop", rig.Model.SpaceActionLabel);
        Assert.Equal("5 items", rig.Model.ScanCounter);

        // A second scan does not start while one runs.
        await rig.Model.ScanAsync(@"D:\");
        Assert.Single(rig.Engine.Scans);

        release.SetResult(await Walk(root));
        await scan;
        Assert.False(rig.Model.Reading);
    }

    [Fact]
    public async Task AFallbackNoteMakesTheStatusAskForALook()
    {
        Write("a/x.bin", 10);
        rig.Engine.OnScan = path => Walk(path, "Permission was declined, so folders were read one by one.");
        await rig.Model.ScanAsync(root);
        Assert.Equal(CleanupTone.Warn, rig.Model.StatusTone);
        Assert.Contains("declined", rig.Model.Status);
    }

    [Fact]
    public async Task AScanThatFailsOrIsStoppedKeepsTheOldMapAndSaysSo()
    {
        Write("a/x.bin", 10);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var rows = rig.Model.Rows.ToList();

        rig.Engine.OnScan = _ => throw new OperationCanceledException();
        await rig.Model.ScanAsync(root);
        Assert.Equal(CleanupTone.Warn, rig.Model.StatusTone);
        Assert.Contains("stopped", rig.Model.Status);
        Assert.Equal(rows, rig.Model.Rows.ToList());

        rig.Engine.OnScan = _ => throw new IOException("The drive went away.");
        await rig.Model.ScanAsync(root);
        Assert.Contains("went away", rig.Model.Status);
        Assert.Contains(rig.ToastTitles, x => x.Contains("could not finish"));
        Assert.False(rig.Model.Reading);
    }

    [Fact]
    public async Task ChoosingAFolderScansItAndCancellingTheChooserDoesNothing()
    {
        Write("a/x.bin", 10);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.PickFolderAsync();
        Assert.Empty(rig.Engine.Scans);
        rig.Folder = root;
        await rig.Model.PickFolderAsync();
        Assert.Equal(new[] { root }, rig.Engine.Scans.ToArray());
        await rig.Model.ScanAgainAsync();
        Assert.Equal(2, rig.Engine.Scans.Count);
    }

    [Fact]
    public void ARevealOfSomethingThatIsGoneSaysSoInsteadOfOpeningExplorer()
    {
        rig.Model.Reveal(Path.Combine(root, "gone.bin"), isFile: true);
        rig.Model.Reveal(Path.Combine(root, "gone"), isFile: false);
        Assert.Empty(rig.Started);
        Assert.Contains(rig.ToastTitles, x => x.Contains("not there"));
    }

    // ---- Virtual disks ----

    private string DiskFile(string name)
    {
        var path = Path.Combine(root, "wsl", name, "ext4.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private VhdxDisk Disk(string name = "Ubuntu", bool running = false, long onDisk = 10_000_000_000, long used = 4_000_000_000, VhdxKind kind = VhdxKind.Wsl) =>
        new(DiskFile(name), name, kind, kind == VhdxKind.Wsl ? name : null, running, onDisk, onDisk, true, 256L << 30, 1 << 20, false, 100, 1000, used, 100_000_000_000, 5_500_000_000, null);

    [Fact]
    public async Task TheDisksAreLookedForOnceWhenTheirTabIsFirstOpened()
    {
        rig.Engine.DiskList = [Disk(), Disk("docker-desktop-data", kind: VhdxKind.Docker)];
        rig.Model.Open();
        Assert.Equal(0, rig.Engine.DiskLookups);
        rig.Model.Tab = StorageTab.VirtualDisks;
        await Until(() => rig.Model.Disks.Count == 2);
        rig.Model.Tab = StorageTab.SpaceMap; rig.Model.Tab = StorageTab.VirtualDisks;
        Assert.Equal(1, rig.Engine.DiskLookups);

        var disk = rig.Model.Disks[0];
        Assert.Equal("Ubuntu", disk.Name);
        Assert.Equal("Terminal", disk.Icon);
        Assert.Equal("Box", rig.Model.Disks[1].Icon);
        Assert.Equal("9.31 GB", disk.OnDiskText);
        Assert.Equal(40, disk.UsedPercent, 3);
        Assert.Contains("can be freed", disk.ReclaimText);
        Assert.Equal(CleanupTone.Good, rig.Model.StatusTone);
        Assert.Equal("2 disks", rig.Model.DisksCountText);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    [Fact]
    public async Task CompactingAsksFirstAndSaysMoreWhenSomethingIsRunning()
    {
        rig.Engine.DiskList = [Disk(running: true)];
        await rig.Model.RefreshDisksAsync();
        rig.Answer = false;
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        var asked = Assert.Single(rig.Asked);
        Assert.Contains("Ubuntu", asked.Title);
        Assert.Contains("running", asked.Body);
        Assert.Equal("Compact", asked.Yes);
        Assert.Empty(rig.Engine.Compacts);
        Assert.False(rig.Model.Busy);

        rig.Engine.DiskList = [Disk()];
        await rig.Model.RefreshDisksAsync();
        rig.Asked.Clear();
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.DoesNotContain("running", rig.Asked[0].Body);
    }

    [Fact]
    public async Task ACompactionIsWhatBusyMeansAndTellsWhatItFreed()
    {
        rig.Engine.DiskList = [Disk()];
        rig.Model.Tab = StorageTab.VirtualDisks;
        var busyDuring = false;
        rig.Engine.OnCompact = request =>
        {
            busyDuring = rig.Model.Busy;
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.CompactingVisibility);
            return Task.FromResult(new VhdxCompactResult(10_000_000_000, 7_000_000_000, 3_000_000_000, true, TimeSpan.FromMinutes(2), "Free space was handed back first."));
        };
        await rig.Model.CompactAsync(rig.Model.Disks[0]);

        Assert.True(busyDuring);
        Assert.False(rig.Model.Busy);
        var request = Assert.Single(rig.Engine.Compacts);
        Assert.Equal((Path.Combine(root, "wsl", "Ubuntu", "ext4.vhdx"), "Ubuntu", true), (request.Path, request.Distro, request.Trim));
        Assert.Contains(rig.ToastTitles, x => x.Contains("2.79 GB freed"));
        Assert.Equal(CleanupTone.Good, rig.Model.StatusTone);
        // The disks are looked at again afterwards, so the new size shows.
        Assert.Equal(2, rig.Engine.DiskLookups);
    }

    [Fact]
    public async Task TheTrimOptionIsPassedOn()
    {
        rig.Engine.DiskList = [Disk()];
        await rig.Model.RefreshDisksAsync();
        rig.Engine.OnCompact = _ => Task.FromResult(new VhdxCompactResult(1, 1, 0, false, TimeSpan.Zero, ""));
        rig.Model.TrimFirst = false;
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.False(rig.Engine.Compacts[0].Trim);
        Assert.Contains(rig.ToastTitles, x => x.Contains("already compact"));
    }

    [Fact]
    public async Task ADeclinedPromptOrAFailureLeavesTheDiskAloneAndSaysSo()
    {
        rig.Engine.DiskList = [Disk()];
        rig.Model.Tab = StorageTab.VirtualDisks;
        rig.Engine.OnCompact = _ => throw new OperationCanceledException();
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.Equal(CleanupTone.Warn, rig.Model.StatusTone);
        Assert.Contains("declined", rig.Model.Status);
        Assert.False(rig.Model.Busy);

        rig.Engine.OnCompact = _ => throw new IOException("The disk is still in use.");
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.Contains("still in use", rig.Model.Status);
        Assert.Contains(rig.ToastTitles, x => x.Contains("could not be compacted"));
        Assert.False(rig.Model.Busy);
    }

    [Fact]
    public async Task ADiskTheHelperWouldRefuseIsNotEvenSent()
    {
        rig.Engine.DiskList = [new VhdxDisk(@"C:\x\a;b.vhdx", "bad", VhdxKind.Custom, null, false, 100, 100, false, 0, 0, false, 0, 0, null, null, 0, null)];
        await rig.Model.RefreshDisksAsync();
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.Empty(rig.Engine.Compacts);
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task AddingADiskByHandListsItAndRefusesWhatIsNotADisk()
    {
        await rig.Model.AddDiskAsync();
        Assert.Equal(0, rig.Engine.DiskLookups);

        rig.File = Path.Combine(root, "notes.txt"); File.WriteAllText(rig.File, "x");
        await rig.Model.AddDiskAsync();
        Assert.Equal(0, rig.Engine.DiskLookups);
        Assert.Contains(rig.ToastTitles, x => x.Contains("cannot be added"));

        rig.File = Path.Combine(root, "mine.vhdx"); File.WriteAllText(rig.File, "x");
        await rig.Model.AddDiskAsync();
        await rig.Model.AddDiskAsync();
        Assert.Equal(new[] { rig.File, rig.File }, rig.Engine.CustomAtLookups.ToArray());
        Assert.Equal(2, rig.Engine.DiskLookups);
    }

    // ---- Duplicates ----

    [Fact]
    public async Task ASearchGroupsCopiesAndTicksEveryCopyButTheOldestByDefault()
    {
        var oldest = Write("a/photo.bin", 100 * Kb, ageDays: 30); Write("b/photo.bin", 100 * Kb, ageDays: 10); var newest = Write("c/photo.bin", 100 * Kb, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);

        Assert.Equal(StorageTab.Duplicates, rig.Model.Tab);
        var group = Assert.Single(rig.Model.Groups);
        Assert.Equal(3, group.Files.Count);
        Assert.Equal([oldest], group.Files.Where(x => !x.IsSelected).Select(x => x.Path).ToArray());
        Assert.Equal(new[] { root }, rig.Engine.Searches[0].Folders.ToArray());
        Assert.Equal("Quarantine 2 · 200 KB", rig.Model.QuarantineLabel);
        Assert.True(rig.Model.CanQuarantine);
        Assert.StartsWith("1 group,", rig.Model.Status);

        rig.Model.KeepIndex = (int)DuplicateKeep.Newest;
        Assert.Equal([newest], group.Files.Where(x => !x.IsSelected).Select(x => x.Path).ToArray());
        rig.Model.KeepIndex = (int)DuplicateKeep.ShortestPath;
        Assert.Equal(2, group.Files.Count(x => x.IsSelected));
    }

    [Fact]
    public void TheDefaultSmallestFileIsOneMegabyte()
    {
        using var fresh = new Rig(Path.Combine(Path.GetTempPath(), "tidywindow-storage-undo-" + Guid.NewGuid().ToString("N")));
        using var toasts = fresh.Toasts;
        Assert.Equal(1, fresh.Model.MinSizeIndex);
        Assert.Equal(new[] { "64 KB", "1 MB", "10 MB", "100 MB" }, fresh.Model.MinSizeNames.ToArray());
        Assert.Equal(new[] { "Keep oldest", "Keep newest", "Keep shortest path" }, fresh.Model.KeepNames.ToArray());
        fresh.Model.Dispose();
    }

    [Fact]
    public async Task QuarantiningMovesTheTickedCopiesAndUndoPutsThemBack()
    {
        var keep = Write("a/f.bin", 100 * Kb, ageDays: 30); var extra = Write("b/f.bin", 100 * Kb, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);
        await rig.Model.QuarantineAsync();

        Assert.Empty(rig.Asked);
        Assert.True(File.Exists(keep)); Assert.False(File.Exists(extra));
        Assert.Empty(rig.Model.Groups);
        Assert.False(rig.Model.Busy);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.HeldVisibility);
        Assert.Equal("1 file · 100 KB held for 14 days", rig.Model.HeldText);
        Assert.Contains(rig.ToastTitles, x => x.Contains("1 file moved to the undo folder"));
        Assert.Equal("duplicates", Assert.Single(rig.Undo.List()).Source);

        await rig.Model.UndoHeldAsync();
        Assert.True(File.Exists(extra));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.HeldVisibility);
        // The group is back as it was, ready to be looked at again.
        Assert.Single(rig.Model.Groups);
    }

    [Fact]
    public async Task EveryCopyTickedNeedsAnExplicitYes()
    {
        var a = Write("a/f.bin", 100 * Kb, ageDays: 30); var b = Write("b/f.bin", 100 * Kb, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);
        var group = rig.Model.Groups[0];
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, group.WholeGroupVisibility);
        foreach (var file in group.Files) file.IsSelected = true;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, group.WholeGroupVisibility);

        rig.Answer = false;
        await rig.Model.QuarantineAsync();
        var asked = Assert.Single(rig.Asked);
        Assert.Contains("f.bin", asked.Body);
        Assert.True(File.Exists(a)); Assert.True(File.Exists(b));
        Assert.Empty(rig.Undo.List());

        rig.Answer = true;
        await rig.Model.QuarantineAsync();
        Assert.False(File.Exists(a)); Assert.False(File.Exists(b));
        Assert.Equal(2, rig.Undo.List().Sum(x => x.Files));
    }

    [Fact]
    public async Task EmptyingTheUndoFolderAsksAndThenFreesTheSpace()
    {
        Write("a/f.bin", 100 * Kb, ageDays: 30); Write("b/f.bin", 100 * Kb, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);
        await rig.Model.QuarantineAsync();

        rig.Answer = false;
        await rig.Model.EmptyHeldAsync();
        Assert.Single(rig.Undo.List());
        rig.Answer = true;
        await rig.Model.EmptyHeldAsync();
        Assert.Empty(rig.Undo.List());
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.HeldVisibility);
        Assert.False(rig.Model.CanUndoHeld);
        Assert.Contains(rig.ToastTitles, x => x.Contains("freed"));
    }

    [Fact]
    public async Task APageWithNothingChosenOrFoundSaysWhatToDo()
    {
        foreach (var chip in rig.Model.Chips) chip.IsSelected = false;
        Assert.False(rig.Model.CanDuplicateAction);
        await rig.Model.FindDuplicatesAsync();
        Assert.Empty(rig.Engine.Searches);
        Assert.Contains(rig.ToastTitles, x => x.Contains("Choose a folder"));

        Write("a/only.bin", 100 * Kb);
        await rig.Model.FindDuplicatesInAsync(root);
        Assert.Empty(rig.Model.Groups);
        Assert.Equal("No duplicates found", rig.Model.DuplicatesEmptyTitle);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.DuplicatesEmptyVisibility);
    }

    [Fact]
    public async Task AddingAFolderMakesAChipThatIsSearched()
    {
        Write("a/f.bin", 100 * Kb); Write("b/f.bin", 100 * Kb);
        foreach (var chip in rig.Model.Chips) chip.IsSelected = false;
        rig.Folder = root;
        await rig.Model.AddFolderAsync();
        var added = rig.Model.Chips.Single(x => x.IsCustom);
        Assert.True(added.IsSelected);
        Assert.True(rig.Model.CanDuplicateAction);
        rig.Model.MinSizeIndex = 0;
        await rig.Model.FindDuplicatesAsync();
        Assert.Equal(new[] { root }, rig.Engine.Searches[0].Folders.ToArray());
        Assert.Equal(64 * Kb, rig.Engine.Searches[0].MinBytes);
        Assert.Single(rig.Model.Groups);
    }

    [Fact]
    public async Task ABigFileFromTheLargestListIsMovedAfterAskingAndLeavesTheList()
    {
        var file = Write("a/huge.bin", 300 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var row = Assert.Single(rig.Model.Largest);

        rig.Answer = false;
        await rig.Model.QuarantineLargeFileAsync(row);
        Assert.True(File.Exists(file));
        Assert.Single(rig.Asked);

        rig.Answer = true;
        await rig.Model.QuarantineLargeFileAsync(row);
        Assert.False(File.Exists(file));
        Assert.Empty(rig.Model.Largest);
        Assert.Equal("storage", Assert.Single(rig.Undo.List()).Source);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.HeldVisibility);
        Assert.False(rig.Model.Busy);
    }

    [Fact]
    public async Task FindingDuplicatesFromATileSearchesThatFolderOnly()
    {
        Write("proj/a/f.bin", 100 * Kb); Write("proj/b/f.bin", 100 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var tile = rig.Model.TreemapItems.Single();
        rig.Model.RunTileCommand(new TreemapTile(tile.NodeId, tile.Name, "", 1, tile.Category, true, false, 0, 0, 1, 1), TreemapCommand.FindDuplicates);
        await Until(() => rig.Engine.Searches.Count == 1 && !rig.Model.Reading);
        Assert.Equal(StorageTab.Duplicates, rig.Model.Tab);
        Assert.Equal(new[] { Path.Combine(root, "proj") }, rig.Engine.Searches[0].Folders.ToArray());
    }

    [Fact]
    public void TheKeyHasItsOwnColourForEveryKindOfFile()
    {
        var theme = ThemeCatalog.DefaultDark;
        var swatches = Enum.GetValues<FileCategory>().Select(x => new CategoryRow(x, 1, 10, theme).SwatchColor).ToList();
        Assert.Equal(swatches.Count, swatches.Distinct().Count());
        Assert.Equal(TreemapPalette.SwatchOf(FileCategory.Video, theme).Fill, new CategoryRow(FileCategory.Video, 1, 10, theme).SwatchColor);
    }
}
