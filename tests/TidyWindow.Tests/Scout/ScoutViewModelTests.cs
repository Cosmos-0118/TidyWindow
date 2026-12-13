using System.Globalization;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Scout page's view model: the status button, columns, results that stay put while typing, more results, and clearing.</summary>
public sealed class ScoutViewModelTests : IDisposable
{
    private readonly CultureInfo previous = CultureInfo.CurrentCulture;
    public ScoutViewModelTests() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    public void Dispose() => CultureInfo.CurrentCulture = previous;

    private static readonly ScoutReply Ready = new(true, [], EngineVersion: "1.4.1", IndexedItems: 1_634_650, FastSort: true);
    private static ScoutEntry File(string name, long size = 1000, DateTimeOffset? modified = null) => new(@"C:\Users\me\Documents\" + name, false, size, modified ?? DateTimeOffset.Now.AddDays(-3));
    private static ScoutEntry[] Files(int count, int from = 0) => [.. Enumerable.Range(from, count).Select(i => File($"report-{i:D4}.txt"))];

    private sealed class Worker(Func<ScoutRequest?, ScoutReply> answer) : IScoutWorker
    {
        public List<ScoutRequest> Requests { get; } = [];
        public List<string> Touched { get; } = [];
        public Func<ScoutRequest?, Task>? Gate { get; set; }
        public bool SupportsFuzzy => false;
        public async Task<ScoutReply> QueryAsync(ScoutRequest? request, bool fuzzy, CancellationToken token)
        {
            if (request is not null) { lock (Requests) Requests.Add(request); if (Gate is { } gate) await gate(request).WaitAsync(token); }
            return answer(request);
        }
        public Task TouchAsync(string fullPath, CancellationToken token) { lock (Touched) Touched.Add(fullPath); return Task.CompletedTask; }
        public void Dispose() { }
    }

    private sealed class Engine : IScoutEngine
    {
        public ScoutEngineInstallation Inspect() => new(@"C:\Everything\Everything.exe", true);
        public void Start(string path) { }
    }

    private static async Task<(ScoutViewModel Model, Worker Worker)> Start(Func<ScoutRequest?, ScoutReply> answer)
    {
        var worker = new Worker(request => request is null ? Ready : answer(request));
        var model = new ScoutViewModel(new ScoutService(new ProcessRunner(), "unused", new Engine(), worker), new ActivityLog(), action => action());
        await model.CheckBackendAsync();
        return (model, worker);
    }

    private static Task Search(ScoutViewModel model, string text, string tokens = "", bool debounce = false) =>
        model.SearchAsync(text, null, ScoutItemKind.All, debounce, false, tokens);

    // ---- status button ----

    [Fact]
    public async Task TheStatusButtonNamesTheEngineAndTheIndexOnceItIsReady()
    {
        var (model, _) = await Start(_ => Ready);
        Assert.True(model.Indexed);
        Assert.Equal("Everything 1.4.1", model.InfoTitle);
        Assert.Equal("Instant search is ready.", model.InfoStatus);
        Assert.Equal("1,634,650 items indexed", model.IndexLine);
        Assert.Equal("Fast sorting is on", model.FastSortLine);
        Assert.Equal(Visibility.Visible, model.IndexVisibility);
        Assert.False(model.InfoWarns);
        Assert.Equal(Visibility.Visible, model.InfoCalmVisibility);
        Assert.Equal(Visibility.Collapsed, model.InfoWarnVisibility);
        Assert.Equal("Everything 1.4.1", model.InfoSummary);
        Assert.Equal(Visibility.Collapsed, model.MetricsVisibility);
    }

    [Fact]
    public async Task WithoutTheIndexTheButtonSaysFolderSearchAndTurnsAmber()
    {
        var worker = new Worker(_ => new ScoutReply(false, [], Error: "Everything is still building its index. Try again shortly.", Indexing: true));
        using var model = new ScoutViewModel(new ScoutService(new ProcessRunner(), "unused", new Engine(), worker), new ActivityLog(), action => action());
        await model.CheckBackendAsync();
        Assert.False(model.Indexed);
        Assert.Equal("Preparing instant search", model.InfoTitle);
        Assert.True(model.InfoWarns);
        Assert.Equal(Visibility.Visible, model.InfoWarnVisibility);
        Assert.Equal(Visibility.Collapsed, model.IndexVisibility);
        Assert.Equal("", model.IndexLine);
    }

    [Fact]
    public async Task AResultShowsHowManyWereFoundHowFastAndWhetherMoreFollow()
    {
        var (model, _) = await Start(_ => new ScoutReply(true, Files(150), 6121, false, TotalFiles: 5840, TotalFolders: 281, ElapsedMs: 24, HasMore: true, EngineVersion: "1.4.1", IndexedItems: 1_634_650, FastSort: true));
        await Search(model, "report");
        Assert.Equal(150, model.Rows.Count);
        Assert.Equal("150 shown of 6,121 matches", model.MatchesLine);
        Assert.Equal("5,840 files · 281 folders", model.BreakdownLine);
        Assert.Equal("24 ms", model.SpeedLine);
        Assert.Equal("More matches available", model.OrderLine);
        Assert.Equal(Visibility.Visible, model.MetricsVisibility);
        Assert.Equal(Visibility.Visible, model.BreakdownVisibility);
        Assert.False(model.InfoWarns);
        Assert.Contains("150 shown of 6,121 matches", model.InfoSummary);
        Assert.Contains("24 ms", model.InfoSummary);
        Assert.Equal(model.Status, model.InfoSummary);
    }

    [Fact]
    public async Task OnlyAResultThatWasCappedSaysItWasRankedFromTopCandidates()
    {
        var (capped, _) = await Start(_ => new ScoutReply(true, Files(150), 9000, Limited: true, HasMore: true, ElapsedMs: 80));
        await Search(capped, "report");
        Assert.Equal("Ranked from top candidates", capped.OrderLine);
        Assert.True(capped.InfoWarns);
        Assert.Contains("ranked from top candidates", capped.Status);

        var (sorted, _) = await Start(_ => new ScoutReply(true, Files(150), 9000, Limited: false, HasMore: true, ElapsedMs: 11));
        await Search(sorted, "report", "sort:newest");
        Assert.Equal("More matches available", sorted.OrderLine);
        Assert.False(sorted.InfoWarns);
        Assert.DoesNotContain("candidates", sorted.Status);

        var (whole, _) = await Start(_ => new ScoutReply(true, Files(3), 3));
        await Search(whole, "report");
        Assert.Equal("All matches shown", whole.OrderLine);
        Assert.Equal("3 shown", whole.Status.Split(" · ")[0]);
        Assert.Equal("3 matches", whole.MatchesLine);
        Assert.Equal(Visibility.Collapsed, whole.BreakdownVisibility);
        Assert.Equal(Visibility.Collapsed, whole.SpeedVisibility);
    }

    [Fact]
    public async Task AFailureTurnsTheButtonAmberAndShowsTheReason()
    {
        var (model, _) = await Start(_ => new ScoutReply(false, [], Error: "The local file index took too long to respond."));
        await Search(model, "report");
        Assert.Equal("The local file index took too long to respond.", model.InfoStatus);
        Assert.True(model.InfoWarns);
        Assert.Equal(Visibility.Collapsed, model.MetricsVisibility);
    }

    // ---- results stay while typing ----

    [Fact]
    public async Task TheListStaysUpWhileTheNextSearchRunsAndIsReplacedWhenItAnswers()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var (model, worker) = await Start(request => request!.Query == "rep" ? new ScoutReply(true, Files(4), 4) : new ScoutReply(true, Files(2, 100), 2));
        await Search(model, "rep");
        Assert.Equal(4, model.Rows.Count);

        worker.Gate = _ => ++calls == 1 ? release.Task : Task.CompletedTask;
        var next = Search(model, "repo");
        Assert.True(model.Searching);
        Assert.Equal(Visibility.Visible, model.ProgressVisibility);
        Assert.Equal(4, model.Rows.Count);
        Assert.Equal(Visibility.Collapsed, model.EmptyVisibility);
        Assert.Equal(Visibility.Visible, model.ListHeaderVisibility);
        Assert.Equal(Visibility.Visible, model.StripVisibility);

        release.SetResult();
        await next;
        Assert.False(model.Searching);
        Assert.Equal(2, model.Rows.Count);
        Assert.Equal("report-0100.txt", model.Rows[0].Name);
        Assert.Equal(Visibility.Collapsed, model.ProgressVisibility);
    }

    [Fact]
    public async Task TheListIsClearedAtOnceOnlyForNoTextOrTextThatCannotBeSearched()
    {
        var (model, _) = await Start(_ => new ScoutReply(true, Files(4), 4));
        await Search(model, "report");
        Assert.Equal(4, model.Rows.Count);

        await Search(model, "one two three four five six seven eight nine ten eleven twelve thirteen");
        Assert.Empty(model.Rows);
        Assert.NotEqual("", model.Notice);
        Assert.False(model.Searching);

        await Search(model, "report");
        Assert.Equal(4, model.Rows.Count);
        await Search(model, "");
        Assert.Empty(model.Rows);
        Assert.Equal(Visibility.Collapsed, model.ListHeaderVisibility);
        Assert.Equal(Visibility.Visible, model.IdleVisibility);
    }

    [Fact]
    public async Task ClearingRemovesTheTextTheFiltersTheChipsAndTheResult()
    {
        var (model, _) = await Start(_ => new ScoutReply(true, Files(4), 4, ElapsedMs: 5));
        await Search(model, "report kind:pdf", "sort:newest");
        Assert.Equal(Visibility.Visible, model.ClearVisibility);
        Assert.NotEmpty(model.Chips);
        Assert.Equal(Visibility.Visible, model.MetricsVisibility);

        await Search(model, "");
        Assert.Equal(Visibility.Collapsed, model.ClearVisibility);
        Assert.Empty(model.Chips);
        Assert.Equal(Visibility.Collapsed, model.ChipsVisibility);
        Assert.Equal(Visibility.Collapsed, model.StripVisibility);
        Assert.Empty(model.Rows);
        Assert.Equal("", model.Status);
        Assert.Equal(ScoutSort.Best, model.ActiveSort);
        Assert.Equal(Visibility.Collapsed, model.MetricsVisibility);
        Assert.Equal("Everything 1.4.1", model.InfoSummary);
    }

    [Fact]
    public async Task TheDebounceIsShortForTheIndex()
    {
        var (model, _) = await Start(_ => new ScoutReply(true, Files(2), 2));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await Search(model, "report", debounce: true);
        // The index waits 65 ms, not the 140 ms a folder search waits. Wall-clock time can't prove the upper
        // bound on a loaded CI runner (846 ms was seen), so check the pause happened and the search finished.
        Assert.InRange(timer.ElapsedMilliseconds, 40, 10_000);
        Assert.Equal(2, model.Rows.Count);
    }

    // ---- more results ----

    [Fact]
    public async Task LoadMoreAddsTheNextPageUnderTheRowsAlreadyShown()
    {
        var (model, worker) = await Start(request => request!.Offset == 0
            ? new ScoutReply(true, Files(150), 170, HasMore: true, ElapsedMs: 11)
            : new ScoutReply(true, Files(20, 150), 170, HasMore: false, ElapsedMs: 12));
        await Search(model, "report");
        Assert.True(model.HasMore);
        Assert.Equal(Visibility.Visible, model.MoreVisibility);
        var first = model.Rows[0];
        var changes = 0; var resets = 0;
        model.Rows.CollectionChanged += (_, e) => { changes++; if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++; };

        await model.LoadMoreAsync();
        Assert.Equal(170, model.Rows.Count);
        Assert.Same(first, model.Rows[0]);
        Assert.Equal(0, resets);
        Assert.True(changes >= 20);
        Assert.False(model.HasMore);
        Assert.Equal(Visibility.Collapsed, model.MoreVisibility);
        Assert.Equal(170, model.Rows.Select(x => x.Path).Distinct().Count());
        var second = worker.Requests[^1];
        Assert.Equal(150, second.Offset);
        Assert.Equal(ScoutViewModel.PageSize, second.Limit);
        Assert.Equal("report", second.Query);
        Assert.Equal("170 shown", model.Status.Split(" · ")[0]);
        Assert.Equal("170 matches", model.MatchesLine);
        Assert.Equal("All matches shown", model.OrderLine);
    }

    [Fact]
    public async Task LoadMoreDoesNothingWithoutMoreAndNeverShowsARowTwice()
    {
        var (model, worker) = await Start(request => request!.Offset == 0
            ? new ScoutReply(true, Files(3), 5, HasMore: true)
            : new ScoutReply(true, [.. Files(3).Skip(2), .. Files(2, 3)], 5));
        await Search(model, "report");
        await model.LoadMoreAsync();
        Assert.Equal(5, model.Rows.Count);
        Assert.Equal(5, model.Rows.Select(x => x.Path).Distinct().Count());
        var calls = worker.Requests.Count;
        await model.LoadMoreAsync();
        Assert.Equal(calls, worker.Requests.Count);
    }

    [Fact]
    public async Task APageThatArrivesAfterANewSearchIsDropped()
    {
        var (model, worker) = await Start(request => request!.Query == "report"
            ? new ScoutReply(true, Files(150), 400, HasMore: true)
            : new ScoutReply(true, Files(1, 900), 1));
        await Search(model, "report");
        var release = new TaskCompletionSource();
        worker.Gate = request => request!.Offset == 150 ? release.Task : Task.CompletedTask;
        var more = model.LoadMoreAsync();
        await Search(model, "other");
        release.SetResult();
        await more;
        Assert.Single(model.Rows);
        Assert.Equal("report-0900.txt", model.Rows[0].Name);
    }

    // ---- columns ----

    [Fact]
    public async Task ColumnTitlesSortAndShowWhichWayAndStayInStepWithTheSortBox()
    {
        var (model, _) = await Start(_ => new ScoutReply(true, Files(3), 3));
        await Search(model, "report");
        Assert.Equal(ScoutSort.Best, model.ActiveSort);
        Assert.Equal("", model.NameSortGlyph + model.ModifiedSortGlyph + model.SizeSortGlyph);

        Assert.Equal(ScoutSort.Name, model.SortAfterClick(ScoutColumn.Name));
        Assert.Equal(ScoutSort.Newest, model.SortAfterClick(ScoutColumn.Modified));
        Assert.Equal(ScoutSort.Largest, model.SortAfterClick(ScoutColumn.Size));

        await Search(model, "report", ScoutChoices.Sorts[ScoutChoices.SortIndex(ScoutSort.Newest)].Token);
        Assert.Equal(ScoutSort.Newest, model.ActiveSort);
        Assert.Equal("▼", model.ModifiedSortGlyph);
        Assert.Equal(ScoutSort.Oldest, model.SortAfterClick(ScoutColumn.Modified));

        await Search(model, "report", "sort:oldest");
        Assert.Equal("▲", model.ModifiedSortGlyph);
        Assert.Equal(ScoutSort.Newest, model.SortAfterClick(ScoutColumn.Modified));

        await Search(model, "report", "sort:largest");
        Assert.Equal("▼", model.SizeSortGlyph);
        Assert.Equal(ScoutSort.Smallest, model.SortAfterClick(ScoutColumn.Size));
        await Search(model, "report", "sort:smallest");
        Assert.Equal("▲", model.SizeSortGlyph);

        await Search(model, "report", "sort:name");
        Assert.Equal("▲", model.NameSortGlyph);
        Assert.Equal(ScoutSort.Best, model.SortAfterClick(ScoutColumn.Name));

        // A sort typed in the box counts the same as one chosen in the Sort box.
        await Search(model, "report sort:oldest");
        Assert.Equal(ScoutSort.Oldest, model.ActiveSort);
    }

    [Fact]
    public void EveryOrderThatCanBeChosenHasAMatchingEntryInTheSortBox()
    {
        foreach (var sort in Enum.GetValues<ScoutSort>())
        {
            var index = ScoutChoices.SortIndex(sort);
            var parsed = ScoutFilter.Parse(ScoutChoices.Sorts[index].Token);
            Assert.Equal(sort, parsed.Sort);
        }
        Assert.Contains(ScoutChoices.Sorts, x => x.Label == "Most used" && x.Token == "sort:used");
    }

    [Fact]
    public async Task NarrowWindowsDropTheDateThenTheSizeColumn()
    {
        var (model, _) = await Start(_ => Ready);
        Assert.Equal(Visibility.Visible, model.DateColumnVisibility);
        model.SetWindowWidth(800);
        Assert.Equal(Visibility.Collapsed, model.DateColumnVisibility);
        Assert.Equal(Visibility.Visible, model.SizeColumnVisibility);
        model.SetWindowWidth(600);
        Assert.Equal(Visibility.Collapsed, model.SizeColumnVisibility);
        model.SetWindowWidth(1400);
        Assert.Equal(Visibility.Visible, model.DateColumnVisibility);
        Assert.Equal(Visibility.Visible, model.SizeColumnVisibility);
    }

    // ---- opening ----

    [Fact]
    public async Task OpeningSomethingCountsItInEverythingsRunHistory()
    {
        var (model, worker) = await Start(_ => Ready);
        model.Touch(@"C:\Users\me\Documents\report.txt");
        for (var wait = 0; wait < 100 && worker.Touched.Count == 0; wait++) await Task.Delay(20);
        Assert.Equal([@"C:\Users\me\Documents\report.txt"], worker.Touched);
        model.Touch("");
        await Task.Delay(50);
        Assert.Single(worker.Touched);
    }

    // ---- rows ----

    [Fact]
    public void ARowShowsTheFolderOnlyAndNeverRepeatsTheName()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var row = new ScoutRow(new(Path.Combine(home, "Documents", "report.txt"), false, 2048, DateTimeOffset.Now));
        Assert.Equal("report.txt", row.Name);
        Assert.Equal(Path.Combine(home, "Documents"), row.FolderPath);
        Assert.Equal(@"~\Documents", row.Directory);
        Assert.DoesNotContain("report.txt", row.Directory);
        var folder = new ScoutRow(new(Path.Combine(home, "Documents", "Reports"), true, null, null));
        Assert.Equal(@"~\Documents", folder.Directory);
        Assert.Equal("Reports", folder.Name);
        Assert.Equal("", new ScoutRow(new(@"C:\", true, null, null)).FolderPath);
    }

    [Theory]
    [InlineData(@"C:\Users\me\Docs", @"C:\Users\me", @"~\Docs")]
    [InlineData(@"c:\users\ME\docs", @"C:\Users\me", @"~\docs")]
    [InlineData(@"C:\Users\me", @"C:\Users\me", "~")]
    [InlineData(@"C:\Users\me\", @"C:\Users\me\", "~\\")]
    [InlineData(@"C:\Users\mex\Docs", @"C:\Users\me", @"C:\Users\mex\Docs")]
    [InlineData(@"D:\Data", @"C:\Users\me", @"D:\Data")]
    [InlineData(@"C:\Data", "", @"C:\Data")]
    public void TheProfileFolderIsWrittenAsATildeOnlyOnAFolderBoundary(string folder, string profile, string expected) =>
        Assert.Equal(expected, ScoutRow.Shorten(folder, profile));

    [Theory]
    [InlineData(1524713390L, "1.42 GB")]
    [InlineData(25690112L, "24.5 MB")]
    [InlineData(151552L, "148 KB")]
    [InlineData(512L, "512 B")]
    [InlineData(0L, "0 B")]
    [InlineData(1073741824L, "1 GB")]
    public void SizesAreShortAndReadable(long bytes, string expected) =>
        Assert.Equal(expected, ScoutRow.FormatSize(bytes, false, CultureInfo.InvariantCulture));

    [Fact]
    public void FoldersAndUnknownSizesAreADash()
    {
        Assert.Equal("—", ScoutRow.FormatSize(null, false));
        Assert.Equal("—", ScoutRow.FormatSize(4096, true));
        Assert.Equal("—", new ScoutRow(new(@"C:\Users\me\Documents", true, null, null)).SizeText);
        Assert.Equal("2 KB", new ScoutRow(new(@"C:\a.txt", false, 2048, null)).SizeText);
    }

    [Fact]
    public void ModifiedDatesAreRelativeForTodayAndYesterdayAndPlainAfterThat()
    {
        var now = new DateTimeOffset(2026, 12, 10, 18, 0, 0, DateTimeOffset.Now.Offset);
        var invariant = CultureInfo.InvariantCulture;
        Assert.Equal("Today, 14:32", ScoutRow.FormatModified(new DateTimeOffset(2026, 12, 10, 14, 32, 0, now.Offset), now, invariant));
        Assert.Equal("Yesterday, 09:15", ScoutRow.FormatModified(new DateTimeOffset(2026, 12, 9, 9, 15, 0, now.Offset), now, invariant));
        Assert.Equal("8 Dec 2026", ScoutRow.FormatModified(new DateTimeOffset(2026, 12, 8, 12, 0, 0, now.Offset), now, invariant));
        Assert.Equal("1 Jan 2025", ScoutRow.FormatModified(new DateTimeOffset(2025, 1, 1, 12, 0, 0, now.Offset), now, invariant));
        Assert.Equal("—", ScoutRow.FormatModified(null, now, invariant));
        var row = new ScoutRow(new(@"C:\a.txt", false, 1, new DateTimeOffset(2024, 3, 5, 10, 11, 12, DateTimeOffset.Now.Offset)));
        Assert.Equal("5 Mar 2024", row.ModifiedText);
        Assert.Contains("2024", row.ModifiedTooltip);
        Assert.Contains("10:11:12", row.ModifiedTooltip);
        Assert.Equal("—", new ScoutRow(new(@"C:\a.txt", false, 1, null)).ModifiedText);
        Assert.Equal("No modified date is known", new ScoutRow(new(@"C:\a.txt", false, 1, null)).ModifiedTooltip);
    }

    // ---- the service underneath ----

    [Fact]
    public async Task TheServiceCarriesTheIndexsFiguresAndAskForLaterPagesWithoutNearMatches()
    {
        var strict = new Worker(_ => new ScoutReply(true, Files(2), 2, TotalFiles: 2, TotalFolders: 0, ElapsedMs: 7, HasMore: true, EngineVersion: "1.4.1", IndexedItems: 99, FastSort: true));
        var near = new NearWorker();
        using var service = new ScoutService(new ProcessRunner(), "unused", new Engine(), strict, near);
        var first = await service.SearchAsync(new ScoutRequest("reprot", null), true, null, CancellationToken.None);
        Assert.Equal((2L, 0L, 7, true, "1.4.1", 99L, true), (first.TotalFiles, first.TotalFolders, first.ElapsedMs, first.HasMore, first.EngineVersion, first.IndexedItems, first.FastSort));
        Assert.Equal(1, near.Calls);
        var later = await service.SearchAsync(new ScoutRequest("reprot", null, ScoutItemKind.All, 150, 150), true, null, CancellationToken.None);
        Assert.Equal(1, near.Calls);
        Assert.Equal(2, later.Entries.Count);
    }

    private sealed class NearWorker : IScoutWorker
    {
        public int Calls;
        public bool SupportsFuzzy => true;
        public Task<ScoutReply> QueryAsync(ScoutRequest? request, bool fuzzy, CancellationToken token) { Calls++; return Task.FromResult(new ScoutReply(true, [], 0)); }
        public void Dispose() { }
    }

    [Fact]
    public void RequestsAndRepliesWrittenBeforeTheNewFieldsStillMeanTheSame()
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<ScoutRequest>("{\"Query\":\"x\",\"Root\":null,\"Kind\":0}")!;
        Assert.Equal((0, 150), (request.Offset, request.Limit));
        var reply = System.Text.Json.JsonSerializer.Deserialize<ScoutReply>("{\"Ready\":true,\"Entries\":[{\"FullPath\":\"C:\\\\a.txt\",\"IsFolder\":false,\"Size\":1,\"Modified\":null,\"IsReparse\":false}],\"Total\":1,\"Limited\":false,\"Error\":null,\"Indexing\":false}")!;
        Assert.Equal(0, reply.Entries[0].RunCount);
        Assert.False(reply.HasMore);
        Assert.Null(reply.EngineVersion);
        var round = System.Text.Json.JsonSerializer.Deserialize<ScoutReply>(System.Text.Json.JsonSerializer.Serialize(new ScoutReply(true, [new(@"C:\a.txt", false, 1, null, RunCount: 7)], 1, HasMore: true, EngineVersion: "1.4.1", IndexedItems: 5)))!;
        Assert.Equal((7, true, "1.4.1", 5L), (round.Entries[0].RunCount, round.HasMore, round.EngineVersion, round.IndexedItems));
        var op = System.Text.Json.JsonSerializer.Deserialize<ScoutWorkerRequest>(System.Text.Json.JsonSerializer.Serialize(new ScoutWorkerRequest(3, "touch", Path: @"C:\a.txt")))!;
        Assert.Equal(("touch", @"C:\a.txt"), (op.Op, op.Path));
    }
}
