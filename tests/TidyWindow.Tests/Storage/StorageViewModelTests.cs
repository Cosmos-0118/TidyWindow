using System.Diagnostics;
using System.Text.Json.Nodes;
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
        public Func<VhdxDeleteRequest, Task<VhdxDeleteResult>> OnDelete = _ => throw new InvalidOperationException("no delete expected");
        public readonly List<VhdxDeleteRequest> Deletes = [];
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
        public Task<VhdxDeleteResult> DeleteDiskAsync(VhdxDeleteRequest request, IProgress<string> steps) { Deletes.Add(request); steps.Report("Removing"); return OnDelete(request); }
        public Task<DuplicateScanResult> FindDuplicatesAsync(DuplicateOptions options, IProgress<DuplicateProgress> progress, CancellationToken token) { Searches.Add(options); return new DuplicateScanner(UndoFolder is null ? [] : [UndoFolder]).ScanAsync(options, progress, token); }
    }

    private sealed class Rig : IDisposable
    {
        public readonly FakeEngine Engine = new();
        public readonly CleanupQuarantine Undo;
        public readonly ToastCenter Toasts;
        public readonly StorageViewModel Model;
        public readonly List<(string Title, string Body, string Yes)> Asked = [];
        public readonly List<string> DeleteAsked = [];
        public readonly List<ProcessStartInfo> Started = [];
        public bool Answer = true;
        public string? Folder, File;

        /// <param name="deleteDialog">Whether deleting a disk is asked in a dialog of its own, as the real window does, or with the plain yes/no question.</param>
        public Rig(string undoFolder, bool deleteDialog = true, string? foldersFile = null)
        {
            Undo = new CleanupQuarantine(undoFolder);
            Engine.UndoFolder = undoFolder;
            Toasts = new ToastCenter(action => action(), new ActivityLog());
            Model = new StorageViewModel(Engine, Undo, new ActivityLog(), action => action(), Toasts, () => Task.FromResult(Folder), _ => Task.FromResult(File), (title, body, yes) => { Asked.Add((title, body, yes)); return Task.FromResult(Answer); }, Started.Add,
                deleteDialog ? row => { DeleteAsked.Add(row.Name); return Task.FromResult(Answer); } : null, foldersFile);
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
    public void TheStatusDetailFallsBackToTheStatusWhileNoStatsRepeatItsNumbers()
    {
        rig.Model.Open();
        Assert.Empty(rig.Model.Stats);
        Assert.Equal(rig.Model.Status, rig.Model.StatusDetail);
    }

    [Fact]
    public async Task AFinishedScanDetailNamesThePlaceInsteadOfRepeatingTheNumbersTheStatsShow()
    {
        Write("big/inner/a.bin", 300 * Kb); Write("big/b.bin", 200 * Kb); Write("small/s.bin", 10 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);

        Assert.Equal(root, rig.Model.StatusDetail);
        Assert.Contains("3 files", rig.Model.Status);
        Assert.DoesNotContain("files", rig.Model.StatusDetail);
        Assert.NotEmpty(rig.Model.Stats);

        rig.Model.CloseMap();
        await rig.Model.OpenTargetAsync(root);
        Assert.Equal($"{root} · As last read. Scan again to check for changes.", rig.Model.StatusDetail);
        Assert.Contains("Scan again", rig.Model.Status);
    }

    [Fact]
    public async Task GoingIntoAFolderDoesNotTellThePageTheStatusDetailChanged()
    {
        Write("big/inner/a.bin", 600 * Kb); Write("big/b.bin", 600 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        await rig.Model.ScanAsync(root);
        var detail = rig.Model.StatusDetail;
        var raised = new List<string?>();
        rig.Model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        rig.Model.OpenNode(rig.Model.Rows.Single(x => x.Name == "big").NodeId);
        rig.Model.GoUp();

        Assert.DoesNotContain(nameof(StorageViewModel.StatusDetail), raised);
        Assert.Equal(detail, rig.Model.StatusDetail);
    }

    [Fact]
    public async Task AScanTellsThePageTheStatusDetailChangedAlongsideTheStatus()
    {
        Write("a/a.bin", 100 * Kb);
        rig.Engine.OnScan = path => Walk(path);
        var raised = new List<string?>();
        rig.Model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await rig.Model.ScanAsync(root);

        Assert.Contains(nameof(StorageViewModel.Status), raised);
        Assert.Contains(nameof(StorageViewModel.StatusDetail), raised);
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

    // ---- Folders added to the root page ----

    private string Folder(string name) { Write(name + "/x.bin", 10); return Path.GetFullPath(Path.Combine(root, name)); }

    [Fact]
    public async Task AnAddedFolderShowsBesideTheDrivesAndCancellingTheChooserDoesNothing()
    {
        rig.Model.Open();
        await rig.Model.AddSpaceFolderAsync();
        Assert.Empty(rig.Model.AddedFolders);

        var folder = Folder("photos");
        rig.Folder = folder;
        await rig.Model.AddSpaceFolderAsync();
        var row = Assert.Single(rig.Model.AddedFolders);
        Assert.Equal(folder, row.Path);
        Assert.Equal("photos", row.Title);
        Assert.Equal("Custom folder", row.SummaryText);
        Assert.Equal("Remove photos", row.RemoveName);
        Assert.False(row.IsSelected);
        // Adding only puts the card on the page: nothing is read, and the page stays on the drives.
        Assert.Empty(rig.Engine.Scans);
        Assert.False(rig.Model.HasMap);
        Assert.Equal(2, rig.Model.Drives.Count);
    }

    [Fact]
    public async Task AddingTheSameFolderOrADriveAgainChangesNothing()
    {
        rig.Model.Open();
        var folder = Folder("docs");
        rig.Folder = folder;
        await rig.Model.AddSpaceFolderAsync();
        rig.Folder = folder.ToUpperInvariant() + Path.DirectorySeparatorChar;
        await rig.Model.AddSpaceFolderAsync();
        rig.Folder = @"C:\";
        await rig.Model.AddSpaceFolderAsync();
        rig.Folder = @"d:";
        await rig.Model.AddSpaceFolderAsync();
        Assert.Single(rig.Model.AddedFolders);
        Assert.Contains(rig.ToastTitles, x => x.Contains("already"));
    }

    [Fact]
    public async Task OpeningAnAddedFolderReadsItAndItsCardSaysWhatWasFound()
    {
        rig.Model.Open();
        var folder = Folder("work");
        Write("work/more/y.bin", 20);
        rig.Folder = folder;
        await rig.Model.AddSpaceFolderAsync();
        var row = rig.Model.AddedFolders[0];
        rig.Engine.OnScan = path => Walk(path);

        await rig.Model.OpenTargetAsync(row.Path);
        Assert.Equal(new[] { folder }, rig.Engine.Scans.ToArray());
        Assert.True(rig.Model.HasMap);
        Assert.True(row.IsSelected);
        Assert.Matches(@"\d.* · 2 files", row.SummaryText);
        Assert.Contains("Scan this folder", row.AutomationName);

        // Back on the drives the card is no longer the open one, but it keeps what it found; opening it again is instant.
        rig.Model.CloseMap();
        Assert.False(row.IsSelected);
        Assert.Contains("2 files", row.SummaryText);
        await rig.Model.OpenTargetAsync(row.Path);
        Assert.Single(rig.Engine.Scans);
        Assert.True(row.IsSelected);
    }

    [Fact]
    public async Task RemovingAnAddedFolderTakesOnlyItsCardOffThePage()
    {
        var folder = Folder("junk");
        rig.Folder = folder;
        await rig.Model.AddSpaceFolderAsync();
        rig.Folder = Folder("keep");
        await rig.Model.AddSpaceFolderAsync();
        Assert.Equal(2, rig.Model.AddedFolders.Count);

        rig.Model.RemoveSpaceFolder(rig.Model.AddedFolders[0]);
        Assert.Equal(["keep"], rig.Model.AddedFolders.Select(x => x.Title).ToArray());
        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(folder, "x.bin")));
    }

    [Fact]
    public async Task AddedFoldersAreKeptBetweenRunsAndOnesThatAreGoneAreSkipped()
    {
        var file = Path.Combine(root, "state", "storage-folders.json");
        var undoFolder = Path.Combine(Path.GetTempPath(), "tidywindow-storage-undo-" + Guid.NewGuid().ToString("N"));
        var first = new Rig(undoFolder, foldersFile: file);
        var stays = Folder("stays"); var goes = Folder("goes");
        try
        {
            first.Model.Open();
            first.Folder = stays; await first.Model.AddSpaceFolderAsync();
            first.Folder = goes; await first.Model.AddSpaceFolderAsync();
            Assert.True(File.Exists(file));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
            first.Model.RemoveSpaceFolder(first.Model.AddedFolders[1]);
            first.Folder = goes; await first.Model.AddSpaceFolderAsync();
        }
        finally { first.Model.Dispose(); first.Toasts.Dispose(); first.Dispose(); }

        Directory.Delete(goes, true);
        var second = new Rig(undoFolder, foldersFile: file);
        try
        {
            Assert.Empty(second.Model.AddedFolders);
            second.Model.Open();
            Assert.Equal([stays], second.Model.AddedFolders.Select(x => x.Path).ToArray());
            second.Model.Open();
            Assert.Single(second.Model.AddedFolders);
        }
        finally { second.Model.Dispose(); second.Toasts.Dispose(); second.Dispose(); }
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
        Assert.Equal("Ubuntu", disk.Icon);
        Assert.Equal("Docker", rig.Model.Disks[1].Icon);
        Assert.Equal("9.31 GB", disk.OnDiskText);
        Assert.Equal(40, disk.UsedPercent, 3);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, disk.ReclaimBadgeVisibility);
        Assert.EndsWith("freeable", disk.ReclaimBadgeText);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.DisksListVisibility);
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

    // ---- A disk as a list row ----

    private static VhdxDisk Plain(string name, VhdxKind kind = VhdxKind.Wsl, string? distro = null, long onDisk = 10_000_000_000, long? used = 4_000_000_000, long reclaim = 5_500_000_000, long virtualBytes = 256L << 30,
        long apparent = -1, bool sparse = true, bool hasParent = false, string? note = null, bool running = false) =>
        new(@"C:\x\" + name + ".vhdx", name, kind, distro, running, apparent < 0 ? onDisk : apparent, onDisk, sparse, virtualBytes, 1 << 20, hasParent, 100, 1000, used, used is null ? null : 100_000_000_000, reclaim, note);

    [Theory]
    [InlineData("Ubuntu", VhdxKind.Wsl, "Ubuntu")]
    [InlineData("Ubuntu-22.04", VhdxKind.Wsl, "Ubuntu")]
    [InlineData("ubuntu", VhdxKind.Wsl, "Ubuntu")]
    [InlineData("Debian", VhdxKind.Wsl, "Wsl")]
    [InlineData("archlinux", VhdxKind.Wsl, "Wsl")]
    [InlineData("Docker Desktop", VhdxKind.Docker, "Docker")]
    [InlineData("Ubuntu backup", VhdxKind.Custom, "HardDrive")]
    public void EveryKindOfDiskHasItsOwnIconAndEachOneIsDrawable(string name, VhdxKind kind, string icon)
    {
        var row = new DiskRow(Plain(name, kind));
        Assert.Equal(icon, row.Icon);
        Assert.True(StorageIconPaths.TryGet(row.Icon, out var data));
        Assert.StartsWith("M", data);
    }

    [Fact]
    public void TheNewIconsAreOnTheGridWithOnlyAbsoluteCommands()
    {
        foreach (var name in new[] { "Wsl", "Ubuntu", "Docker" })
        {
            var data = StorageIconPaths.All[name];
            Assert.Matches("^[MLHVACQZ0-9., -]+$", data);
            // Every segment starts with a move and every number is on the 24-unit grid, so it is valid geometry whatever draws it.
            Assert.StartsWith("M", data);
            foreach (System.Text.RegularExpressions.Match number in System.Text.RegularExpressions.Regex.Matches(data, @"-?\d+(\.\d+)?"))
                Assert.InRange(double.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture), 0, 24);
            // Each arc has seven numbers (radii, rotation, two flags and the end point); a stray one would give a path that does not parse.
            foreach (System.Text.RegularExpressions.Match arc in System.Text.RegularExpressions.Regex.Matches(data, @"A([^MLHVACQZ]*)"))
                Assert.Equal(7, arc.Groups[1].Value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Length);
        }
    }

    [Fact]
    public void ARowSaysWhatItIsInTwoShortLinesWithNoPathOrSlop()
    {
        var wsl = new DiskRow(Plain("Ubuntu", distro: "Ubuntu"));
        Assert.Equal("WSL 2 · " + StorageText.Size(256L << 30) + " max", wsl.Subtitle);
        Assert.Equal("Docker Desktop · " + StorageText.Size(256L << 30) + " max", new DiskRow(Plain("d", VhdxKind.Docker)).Subtitle);
        Assert.Equal("Virtual disk · " + StorageText.Size(256L << 30) + " max", new DiskRow(Plain("c", VhdxKind.Custom)).Subtitle);
        // An unreadable disk has no limit to show, and then nothing about one is shown.
        Assert.Equal("Virtual disk", new DiskRow(Plain("c", VhdxKind.Custom, virtualBytes: 0)).Subtitle);
        Assert.DoesNotContain(@"C:\x", wsl.Subtitle);
    }

    [Fact]
    public void OnlyADiskWithSomethingToFreeShowsTheAmberFigureAndTheBar()
    {
        var freeable = new DiskRow(Plain("Ubuntu", distro: "Ubuntu"));
        Assert.True(freeable.HasReclaimable);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, freeable.ReclaimBadgeVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, freeable.BarVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, freeable.QuietVisibility);
        Assert.Equal("~" + StorageText.Size(5_500_000_000) + " freeable", freeable.ReclaimBadgeText);
        Assert.Contains("can be freed", freeable.CompactTip);

        var compact = new DiskRow(Plain("Ubuntu", reclaim: 0));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, compact.ReclaimBadgeVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, compact.BarVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, compact.QuietVisibility);
        Assert.Equal("Compact", compact.QuietText);
        Assert.Equal("Compact disk", compact.CompactTip);
        Assert.Equal("Sparse", new DiskRow(Plain("Ubuntu", used: null, reclaim: 0)).QuietText);
        Assert.Equal("On disk", new DiskRow(Plain("Ubuntu", used: null, reclaim: 0, sparse: false)).QuietText);
        Assert.Equal("Cannot compact a differencing disk", new DiskRow(Plain("Child", VhdxKind.Custom, hasParent: true, used: null, reclaim: 0)).CompactTip);
    }

    [Fact]
    public void TheFactsAreInOrderAndSayWhatIsInsideInPlainWords()
    {
        var row = new DiskRow(Plain("Ubuntu", distro: "Ubuntu"));
        Assert.Equal(["Type", "Distribution", "Status", "Location", "Size on drive", "Virtual limit", "Inside disk"], row.Facts.Select(x => x.Label).ToArray());
        Assert.Equal("WSL 2 distribution", row.Facts[0].Value);
        Assert.Equal("Ubuntu", row.Facts[1].Value);
        Assert.True(row.Facts[1].Mono);
        Assert.Equal("Stopped", row.Facts[2].Value);
        Assert.Equal((@"C:\x\Ubuntu.vhdx", true), (row.Facts[3].Value, row.Facts[3].Mono));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, row.Facts[3].InlineVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, row.Facts[3].PlainVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, row.Facts[3].BlockVisibility);
        Assert.Equal("9.31 GB", row.Facts[4].Value);
        Assert.Equal(StorageText.Size(256L << 30), row.Facts[5].Value);
        Assert.Equal($"{StorageText.Size(4_000_000_000)} used · about {StorageText.Size(5_500_000_000)} can be freed", row.Facts[6].Value);

        Assert.Equal("Running", new DiskRow(Plain("Ubuntu", distro: "Ubuntu", running: true)).Facts.Single(x => x.Label == "Status").Value);
        Assert.Equal($"{StorageText.Size(4_000_000_000)} used · already compact", new DiskRow(Plain("Ubuntu", reclaim: 0)).Facts.Single(x => x.Label == "Inside disk").Value);
        Assert.Contains("reserved by ext4 (sparse on drive — already compact)", new DiskRow(Plain("Ubuntu", used: 20_000_000_000, reclaim: 0)).Facts.Single(x => x.Label == "Inside disk").Value);
        Assert.Equal("9.31 GB (sparse · " + StorageText.Size(12_000_000_000) + " logical)", new DiskRow(Plain("Ubuntu", apparent: 12_000_000_000)).Facts.Single(x => x.Label == "Size on drive").Value);
    }

    [Fact]
    public void AnOpenedDiskShowsItsStateAndBarAndKeepsEveryFactInTheFullVersion()
    {
        var row = new DiskRow(Plain("Ubuntu", distro: "Ubuntu"));
        Assert.Equal(["Stopped"], row.Lines.Select(x => x.Shown(false)).Where(x => x.Length > 0));
        Assert.Equal(row.Facts.Select(x => $"**{x.Label}:** {x.Value}"), row.Lines.Select(x => x.Shown(true)).Where(x => x.Length > 0));
        Assert.Equal(("Ubuntu.vhdx", @"C:\x\", @"C:\x\Ubuntu.vhdx"), (row.Parts[0].Name, row.Parts[0].Where, row.Parts[0].Copy));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, row.SpaceVisibility);
        Assert.InRange(row.KeptPercent, 40, 46);

        // Nothing read from inside, or more counted as used than the file takes: a bar would lie.
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, new DiskRow(Plain("Ubuntu", used: null, reclaim: 0)).SpaceVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, new DiskRow(Plain("Ubuntu", used: 20_000_000_000, reclaim: 0)).SpaceVisibility);
        Assert.Contains("Another program has this file open.", new DiskRow(Plain("Ubuntu", used: null, reclaim: 0, note: "Another program has this file open.")).Lines.Select(x => x.Text));
    }

    [Fact]
    public void ADiskThatCouldNotBeReadSaysWhyWhereTheInsideWouldBeAndAnythingElseIsANote()
    {
        var unreadable = new DiskRow(Plain("Ubuntu", used: null, reclaim: 0, note: "Another program has this file open.", virtualBytes: 0));
        Assert.Equal("Another program has this file open.", unreadable.Facts.Single(x => x.Label == "Inside disk").Value);
        Assert.DoesNotContain(unreadable.Facts, x => x.Label is "Note" or "Virtual limit" or "Distribution");
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, unreadable.NoteVisibility);

        var withNote = new DiskRow(Plain("Child", VhdxKind.Custom, hasParent: true, note: "A differencing disk: it keeps only changes from its parent."));
        Assert.Equal("A differencing disk: it keeps only changes from its parent.", withNote.Facts.Single(x => x.Label == "Note").Value);
        // A disk added by hand cannot say whether something runs on it, so it shows no status.
        Assert.DoesNotContain(withNote.Facts, x => x.Label == "Status");
        Assert.Equal("Custom virtual disk", withNote.Facts[0].Value);
        Assert.Equal("Docker Desktop", new DiskRow(Plain("d", VhdxKind.Docker)).Facts[0].Value);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, new DiskRow(Plain("Ubuntu")).NoteVisibility);
    }

    [Fact]
    public void ARowOpensAndTellsTheListSoAndFollowsWhetherADiskMayBeChanged()
    {
        var mutable = true;
        var row = new DiskRow(Plain("Ubuntu"), () => mutable);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(row.Expanded);
        row.Expanded = true;
        Assert.Contains("Expanded", changed);
        Assert.True(row.CanCompact); Assert.True(row.CanDelete);
        mutable = false;
        row.RefreshState();
        Assert.False(row.CanCompact); Assert.False(row.CanDelete);
        Assert.Contains("CanDelete", changed);
        // A disk with a parent can never be compacted, whatever else is going on.
        Assert.False(new DiskRow(Plain("Child", hasParent: true)).CanCompact);
    }

    // ---- Deleting a disk ----

    private static VhdxDeleteResult Deleted(long freed = 10_000_000_000) => new(freed, true, false, true, true, TimeSpan.FromSeconds(3), "Unregistered from WSL, cleaned up a leftover registration and cleaned up its folder.");

    [Fact]
    public async Task DeletingAsksInTheDialogFirstAndDeclinedDeletesNothing()
    {
        rig.Engine.DiskList = [Disk()];
        await rig.Model.RefreshDisksAsync();
        rig.Answer = false;
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);

        Assert.Equal(["Ubuntu"], rig.DeleteAsked.ToArray());
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Engine.Deletes);
        Assert.False(rig.Model.Busy);
        Assert.Equal(1, rig.Engine.DiskLookups);
    }

    [Fact]
    public async Task WithoutADialogOfItsOwnDeletingAsksTheSamePlainQuestionAsTheOtherChanges()
    {
        using var plain = new Rig(Path.Combine(Path.GetTempPath(), "tidywindow-storage-undo-" + Guid.NewGuid().ToString("N")), deleteDialog: false);
        using var toasts = plain.Toasts;
        plain.Engine.DiskList = [Disk()];
        await plain.Model.RefreshDisksAsync();
        plain.Answer = false;
        await plain.Model.DeleteDiskAsync(plain.Model.Disks[0]);
        var asked = Assert.Single(plain.Asked);
        Assert.Equal(("Delete Ubuntu?", "Delete permanently"), (asked.Title, asked.Yes));
        Assert.Contains("cannot be undone", asked.Body);
        Assert.Empty(plain.Engine.Deletes);
        plain.Model.Dispose();
    }

    [Fact]
    public async Task ADeletionIsWhatBusyMeansTheBannerSaysSoAndTheDiskIsGoneAfterwards()
    {
        rig.Engine.DiskList = [Disk(running: true)];
        rig.Model.Tab = StorageTab.VirtualDisks;
        await Until(() => rig.Model.Disks.Count == 1);
        var row = rig.Model.Disks[0];
        (bool Busy, Microsoft.UI.Xaml.Visibility Banner, string Verb, string Name, bool CanCompact, bool CanDelete, bool CanRefresh)? during = null;
        rig.Engine.OnDelete = request =>
        {
            during = (rig.Model.Busy, rig.Model.DiskActivityVisibility, rig.Model.DiskActivityVerb, rig.Model.DiskActivityName, row.CanCompact, row.CanDelete, rig.Model.CanRefreshDisks);
            rig.Engine.DiskList = [];
            return Task.FromResult(Deleted());
        };

        await rig.Model.DeleteDiskAsync(row);

        Assert.Equal((true, Microsoft.UI.Xaml.Visibility.Visible, "Deleting ", "Ubuntu", false, false, false), during);
        var request = Assert.Single(rig.Engine.Deletes);
        Assert.Equal((Path.Combine(root, "wsl", "Ubuntu", "ext4.vhdx"), VhdxKind.Wsl, "Ubuntu"), (request.Path, request.Kind, request.Distro));
        Assert.False(rig.Model.Busy);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.DiskActivityVisibility);
        Assert.Contains(rig.ToastTitles, x => x == "Deleted Ubuntu");
        Assert.Contains(rig.Toasts.Items, x => x.Detail.Contains("9.31 GB freed") && x.Detail.Contains("Unregistered from WSL"));
        Assert.Equal(CleanupTone.Good, rig.Model.StatusTone);
        Assert.Equal("Disk deleted", rig.Model.StatusTitle);
        // The list is read again, so the disk is not shown any more and the page says it is empty.
        Assert.Equal(2, rig.Engine.DiskLookups);
        Assert.Empty(rig.Model.Disks);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, rig.Model.DisksListVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.DisksEmptyVisibility);
    }

    [Fact]
    public async Task ADiskAddedByHandIsForgottenWhenItIsDeleted()
    {
        var custom = Path.Combine(root, "mine.vhdx"); File.WriteAllText(custom, "x");
        rig.File = custom;
        rig.Engine.DiskList = [new VhdxDisk(custom, "mine", VhdxKind.Custom, null, false, 100, 100, false, 0, 0, false, 0, 0, null, null, 0, null)];
        await rig.Model.AddDiskAsync();
        Assert.Equal([custom], rig.Engine.CustomAtLookups.ToArray());

        rig.Engine.OnDelete = _ => { rig.Engine.DiskList = []; return Task.FromResult(new VhdxDeleteResult(100, false, false, false, false, TimeSpan.Zero, "Removed the virtual disk.")); };
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);

        var request = Assert.Single(rig.Engine.Deletes);
        Assert.Equal((custom, VhdxKind.Custom, (string?)null), (request.Path, request.Kind, request.Distro));
        // The lookup after the delete had no custom disks to look for: the path was not asked about again.
        Assert.Equal([custom], rig.Engine.CustomAtLookups.ToArray());
        Assert.Equal(2, rig.Engine.DiskLookups);
    }

    [Fact]
    public async Task ADockerDiskIsDeletedByItsDistributionButCompactedWithoutOne()
    {
        var disk = new VhdxDisk(DiskFile("docker-desktop-data"), "Docker Desktop (data)", VhdxKind.Docker, "docker-desktop-data", false, 100, 100, true, 1 << 30, 1 << 20, false, 1, 1, 50, 100, 10, null);
        rig.Engine.DiskList = [disk];
        await rig.Model.RefreshDisksAsync();
        rig.Engine.OnCompact = _ => Task.FromResult(new VhdxCompactResult(1, 1, 0, false, TimeSpan.Zero, ""));
        await rig.Model.CompactAsync(rig.Model.Disks[0]);
        Assert.Null(rig.Engine.Compacts[0].Distro);

        rig.Engine.OnDelete = _ => Task.FromResult(Deleted());
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);
        Assert.Equal(("docker-desktop-data", VhdxKind.Docker), (rig.Engine.Deletes[0].Distro, rig.Engine.Deletes[0].Kind));
    }

    [Fact]
    public async Task DecliningPermissionOrAFailureWhileDeletingSaysSoAndLeavesThePageUsable()
    {
        rig.Engine.DiskList = [Disk()];
        rig.Model.Tab = StorageTab.VirtualDisks;
        await Until(() => rig.Model.Disks.Count == 1);

        rig.Engine.OnDelete = _ => throw new OperationCanceledException();
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);
        Assert.Equal(CleanupTone.Warn, rig.Model.StatusTone);
        Assert.Contains("declined", rig.Model.Status);
        Assert.Contains(rig.ToastTitles, x => x.Contains("not fully deleted"));
        Assert.False(rig.Model.Busy);

        rig.Engine.OnDelete = _ => throw new InvalidOperationException("Docker Desktop is running and may hold this disk. Quit Docker Desktop from the system tray, then try again.");
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);
        Assert.Contains("Docker Desktop is running", rig.Model.Status);
        Assert.Contains(rig.ToastTitles, x => x.Contains("could not be deleted"));
        Assert.False(rig.Model.Busy);
        Assert.True(rig.Model.Disks[0].CanDelete);

        rig.Engine.OnDelete = _ => throw new IOException("The disk is held by Windows.");
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);
        Assert.Contains("held by Windows", rig.Model.Status);
        Assert.Equal(3, rig.Engine.Deletes.Count);
        // Every attempt read the list again, so the page shows what is really there.
        Assert.Equal(4, rig.Engine.DiskLookups);
    }

    [Fact]
    public async Task ADiskTheHelperWouldRefuseIsNeverAskedAboutOrDeleted()
    {
        rig.Engine.DiskList = [new VhdxDisk(@"C:\x\a;b.vhdx", "bad", VhdxKind.Custom, null, false, 100, 100, false, 0, 0, false, 0, 0, null, null, 0, null),
            new VhdxDisk(DiskFile("odd"), "odd", VhdxKind.Wsl, "a;b", false, 100, 100, false, 0, 0, false, 0, 0, null, null, 0, null)];
        await rig.Model.RefreshDisksAsync();
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[0]);
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[1]);
        Assert.Empty(rig.Engine.Deletes);
        Assert.Empty(rig.DeleteAsked);
        Assert.Contains(rig.ToastTitles, x => x.Contains("cannot be deleted"));
    }

    [Fact]
    public async Task NothingElseCanBeChangedWhileADiskIsBeingCompactedOrDeleted()
    {
        rig.Engine.DiskList = [Disk(), Disk("Debian")];
        await rig.Model.RefreshDisksAsync();
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource<VhdxCompactResult>();
        rig.Engine.OnCompact = _ => { started.SetResult(); return finish.Task; };
        var compacting = rig.Model.CompactAsync(rig.Model.Disks[0]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, rig.Model.DiskActivityVisibility);
        Assert.Equal("Compacting ", rig.Model.DiskActivityVerb);
        Assert.False(rig.Model.CanMutateDisks);
        Assert.False(rig.Model.Disks[1].CanDelete);
        await rig.Model.DeleteDiskAsync(rig.Model.Disks[1]);
        Assert.Empty(rig.Engine.Deletes);
        Assert.Empty(rig.DeleteAsked);

        finish.SetResult(new VhdxCompactResult(1, 1, 0, false, TimeSpan.Zero, ""));
        await compacting;
        Assert.True(rig.Model.CanMutateDisks);
        Assert.True(rig.Model.Disks[1].CanDelete);
    }

    [Fact]
    public async Task TheStatusIconStillCarriesTheCountsThatTheRemovedSummaryBarShowed()
    {
        rig.Engine.DiskList = [Disk(), Disk("Debian")];
        rig.Model.Tab = StorageTab.VirtualDisks;
        await Until(() => rig.Model.Disks.Count == 2);
        Assert.Equal(["Disks", "On this drive", "Could free"], rig.Model.Stats.Select(x => x.Label).ToArray());
        Assert.Equal("2", rig.Model.Stats[0].Value);
        Assert.StartsWith("About ", rig.Model.Stats[2].Value);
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
        Assert.Equal("Undo (1)", rig.Model.UndoTabTitle);
        Assert.Equal("1 file · 100 KB held for 14 days", rig.Model.UndoSummary);
        Assert.Equal("Today", Assert.IsType<HeldDateHeader>(rig.Model.UndoList[0]).Label);
        var held = Assert.IsType<HeldBatchRow>(rig.Model.UndoList[1]);
        Assert.Equal("f.bin", held.Title);
        Assert.Equal("Duplicates", held.Kind);
        Assert.Equal(extra, Assert.Single(held.Files).Path);
        Assert.Equal("1 item · 100 KB", ((HeldDateHeader)rig.Model.UndoList[0]).Right);
        Assert.Contains(rig.ToastTitles, x => x.Contains("1 file moved to the undo folder"));
        Assert.Equal("duplicates", Assert.Single(rig.Undo.List()).Source);

        await rig.Model.UndoHeldAsync();
        Assert.True(File.Exists(extra));
        Assert.Empty(rig.Model.UndoList);
        Assert.Equal("Undo", rig.Model.UndoTabTitle);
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
        Assert.Empty(rig.Model.UndoList);
        Assert.False(rig.Model.CanEmptyHeld);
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
        var held = Assert.IsType<HeldBatchRow>(rig.Model.UndoList[1]);
        Assert.Equal("huge.bin", held.Title);
        Assert.Equal("Large file", held.Kind);
        Assert.Equal(file, Assert.Single(held.Files).Path);
        Assert.False(rig.Model.Busy);
    }

    [Fact]
    public async Task HeldBatchesAreGroupedByTheDayTheyWereMovedAndEachCanBeUndoneOrDeleted()
    {
        Write("keep/old.bin", 100 * Kb, ageDays: 30);
        var older = Write("extra/old.bin", 100 * Kb, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);
        await rig.Model.QuarantineAsync();
        AgeBatch(Assert.Single(rig.Undo.List()).Id, DateTimeOffset.Now.AddDays(-1));

        Write("keep/new.bin", 200 * Kb, seed: 2, ageDays: 30);
        var newer = Write("extra/new.bin", 200 * Kb, seed: 2, ageDays: 1);
        await rig.Model.FindDuplicatesInAsync(root);
        await rig.Model.QuarantineAsync();

        Assert.Equal("Undo (2)", rig.Model.UndoTabTitle);
        Assert.Equal("2 files · 300 KB held for 14 days", rig.Model.UndoSummary);
        Assert.Equal(["Today", "Yesterday"], rig.Model.UndoList.OfType<HeldDateHeader>().Select(x => x.Label).ToArray());
        var rows = rig.Model.UndoList.OfType<HeldBatchRow>().ToList();
        Assert.Equal("new.bin", rows[0].Title);
        Assert.Equal(newer, rows[0].Files[0].Path);
        Assert.Equal("200 KB", rows[0].Size);
        Assert.StartsWith("Deleted in ", rows[0].ExpiresText);
        Assert.Equal("old.bin", rows[1].Title);
        Assert.Equal(older, rows[1].Files[0].Path);

        await rig.Model.UndoBatchAsync(rows[1].Batch);
        Assert.True(File.Exists(older));
        Assert.False(File.Exists(newer));
        Assert.Equal(["new.bin"], rig.Model.UndoList.OfType<HeldBatchRow>().Select(x => x.Title).ToArray());

        var left = rig.Model.UndoList.OfType<HeldBatchRow>().Single();
        rig.Answer = false;
        await rig.Model.DeleteHeldAsync(left.Batch);
        Assert.False(File.Exists(newer));
        Assert.Single(rig.Undo.List());
        rig.Answer = true;
        await rig.Model.DeleteHeldAsync(left.Batch);
        Assert.Empty(rig.Model.UndoList);
        Assert.False(rig.Model.CanEmptyHeld);
    }

    private void AgeBatch(string id, DateTimeOffset created)
    {
        var path = Path.Combine(rig.Undo.Folder, id, "manifest.json");
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["Created"] = created.ToString("o");
        File.WriteAllText(path, node.ToJsonString());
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

    [Fact]
    public void DuplicateScopeIconsAndOptionLabelsStayConsistentAndValid()
    {
        foreach (var kind in new[] { "Download", "FileText", "Image", "Video", "Music", "Monitor", "Folder", "FolderPlus", "Funnel", "Pin", "ChevronDown", "Check", "Close", "FolderOpen" })
            Assert.True(StorageIconPaths.TryGet(kind, out var data) && data.Length > 0, $"Missing icon path for {kind}");

        var downloads = new FolderChip(@"C:\Users\me\Downloads", "Downloads", custom: false);
        Assert.Equal("Download", downloads.Icon);
        Assert.Equal(@"C:\Users\me\Downloads", downloads.ToolTip);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, downloads.DefaultVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, downloads.CustomVisibility);

        var desktop = new FolderChip(@"C:\Users\me\Desktop", "Desktop", custom: false);
        Assert.Equal("Monitor", desktop.Icon);

        var custom = new FolderChip(@"D:\Archive", "Archive", custom: true);
        Assert.Equal("Folder", custom.Icon);
        Assert.Equal("Remove Archive", custom.RemoveName);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, custom.DefaultVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, custom.CustomVisibility);
        Assert.Equal("≥ 64 KB", rig.Model.MinSizeLabel);
        Assert.Equal("Oldest", rig.Model.KeepLabel);
        rig.Model.MinSizeIndex = 1;
        Assert.Equal("≥ 1 MB", rig.Model.MinSizeLabel);
        rig.Model.MinSizeIndex = 2;
        rig.Model.KeepIndex = (int)DuplicateKeep.ShortestPath;
        Assert.Equal("≥ 10 MB", rig.Model.MinSizeLabel);
        Assert.Equal("Shortest path", rig.Model.KeepLabel);
    }

    [Fact]
    public async Task RemovingACustomFolderDropsItAndLeavesPersonalFoldersAlone()
    {
        var customPath = Path.Combine(root, "extra");
        Directory.CreateDirectory(customPath);
        rig.Folder = customPath;
        await rig.Model.AddFolderAsync();

        var custom = Assert.Single(rig.Model.Chips, x => x.IsCustom && string.Equals(x.Path, customPath, StringComparison.OrdinalIgnoreCase));
        Assert.True(custom.IsSelected);

        foreach (var chip in rig.Model.Chips.Where(x => !x.IsCustom)) chip.IsSelected = false;
        Assert.True(rig.Model.CanDuplicateAction);

        rig.Model.RemoveFolder(custom);
        Assert.DoesNotContain(custom, rig.Model.Chips);
        Assert.False(rig.Model.CanDuplicateAction);

        // Personal folders cannot be removed via RemoveFolder.
        var personal = rig.Model.Chips.FirstOrDefault(x => !x.IsCustom);
        if (personal is not null)
        {
            rig.Model.RemoveFolder(personal);
            Assert.Contains(personal, rig.Model.Chips);
        }
    }

    [Fact]
    public async Task TheFoldersButtonNamesWhatIsSearchedAndFollowsEveryChange()
    {
        var model = rig.Model;
        var changed = new List<string?>();
        ((System.ComponentModel.INotifyPropertyChanged)model).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var alpha = Path.Combine(root, "alpha"); var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(alpha); Directory.CreateDirectory(beta);
        foreach (var chip in model.Chips) chip.IsSelected = false;
        Assert.Equal(0, model.SelectedFolderCount);
        Assert.Equal("No folders", model.FoldersLabel);
        Assert.Equal($"0 of {model.Chips.Count} included", model.FoldersSummary);
        Assert.Equal("No folders selected — choose at least one folder to search", model.FoldersTip);
        Assert.Equal("Folders to look in: No folders", model.FoldersAutomationName);
        Assert.Equal("Select all", model.ToggleAllFoldersLabel);

        rig.Folder = alpha;
        await model.AddFolderAsync();
        Assert.Equal(1, model.SelectedFolderCount);
        Assert.Equal("alpha", model.FoldersLabel);
        Assert.Equal($"1 of {model.Chips.Count} included", model.FoldersSummary);
        Assert.Equal("Looking in alpha", model.FoldersTip);
        Assert.Equal("Folders to look in: alpha", model.FoldersAutomationName);
        Assert.Contains(nameof(StorageViewModel.FoldersLabel), changed);
        Assert.Contains(nameof(StorageViewModel.FoldersSummary), changed);
        Assert.Contains(nameof(StorageViewModel.FoldersTip), changed);
        Assert.Contains(nameof(StorageViewModel.ToggleAllFoldersLabel), changed);

        rig.Folder = beta;
        await model.AddFolderAsync();
        Assert.Equal(2, model.SelectedFolderCount);
        Assert.Equal("2 folders", model.FoldersLabel);
        Assert.Equal("Looking in alpha, beta", model.FoldersTip);

        var beforeRemove = model.Chips.Count;
        model.RemoveFolder(model.Chips.Single(x => x.IsCustom && x.Label == "beta"));
        Assert.Equal(beforeRemove - 1, model.Chips.Count);
        Assert.Equal("alpha", model.FoldersLabel);
        Assert.Equal($"1 of {model.Chips.Count} included", model.FoldersSummary);
    }

    [Fact]
    public async Task ToggleAllFoldersSwitchesEverythingOnThenOffAndAnnouncesOnce()
    {
        var model = rig.Model;
        var custom = Path.Combine(root, "extra");
        Directory.CreateDirectory(custom);
        rig.Folder = custom;
        await model.AddFolderAsync();
        model.Chips.First().IsSelected = false;

        var count = 0;
        ((System.ComponentModel.INotifyPropertyChanged)model).PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StorageViewModel.FoldersLabel)) count++; };
        Assert.Equal("Select all", model.ToggleAllFoldersLabel);
        model.ToggleAllFolders();
        Assert.All(model.Chips, x => Assert.True(x.IsSelected));
        Assert.Equal("Clear all", model.ToggleAllFoldersLabel);
        Assert.Equal($"{model.Chips.Count} of {model.Chips.Count} included", model.FoldersSummary);
        Assert.Equal(1, count);

        model.ToggleAllFolders();
        Assert.All(model.Chips, x => Assert.False(x.IsSelected));
        Assert.Equal("No folders", model.FoldersLabel);
        Assert.Equal("Select all", model.ToggleAllFoldersLabel);
        Assert.False(model.CanDuplicateAction);
        Assert.Equal(2, count);
    }

    [Fact]
    public void DuplicateGroupRowUsesTheCategoryIconOfItsFileKind()
    {
        static DuplicateGroupRow Row(string name) => new(new DuplicateGroup("h", 1024, [new DuplicateFile($@"C:\a\{name}", 1024, DateTimeOffset.UtcNow), new DuplicateFile($@"C:\b\{name}", 1024, DateTimeOffset.UtcNow)]), () => { });

        Assert.Equal("Video", Row("clip.mp4").Icon);
        Assert.Equal("Image", Row("photo.png").Icon);
        Assert.Equal("Archive", Row("bundle.zip").Icon);
        Assert.Equal("FileText", Row("notes.pdf").Icon);
        Assert.Equal("Music", Row("track.mp3").Icon);
    }
}
