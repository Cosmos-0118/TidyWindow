using System.Collections.Concurrent;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class LogsViewModelTests
{
    // Stands in for the UI thread: whatever the view model posts waits here until the test runs it.
    private readonly ConcurrentQueue<Action> ui = new();
    private void Pump() { while (ui.TryDequeue(out var action)) action(); }
    private bool Until(Func<bool> condition, int milliseconds = 3000) => SpinWait.SpinUntil(() => { Pump(); return condition(); }, milliseconds);

    // Unique messages, or the log would fold them into one entry; every third is a warning and every other one carries a detail.
    private static ActivityLog Seeded(int count)
    {
        var log = new ActivityLog();
        for (var i = 0; i < count; i++) log.Write(i % 3 == 0 ? ActivityLevel.Warning : ActivityLevel.Info, ActivityArea.App, "entry " + i, i % 2 == 0 ? "needle in the detail" : null);
        return log;
    }

    [Fact]
    public void TypedTextWaitsUntilTypingPauses()
    {
        using var model = new LogsViewModel(Seeded(50), ui.Enqueue, TimeSpan.FromMilliseconds(30));
        var changes = new List<NotifyCollectionChangedAction>();
        model.Rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        model.SetFilter(new ActivityFilter(Text: "needle"));
        Assert.Empty(changes);
        Assert.Equal(50, model.Rows.Count);
        Assert.True(Until(() => changes.Count > 0));
        Assert.Equal([NotifyCollectionChangedAction.Reset], changes);
        Assert.Equal(25, model.Rows.Count);
    }

    [Fact]
    public void OnlyTheLastTextTypedIsApplied()
    {
        using var model = new LogsViewModel(Seeded(50), ui.Enqueue, TimeSpan.FromMilliseconds(30));
        var resets = 0;
        model.Rows.CollectionChanged += (_, _) => resets++;
        model.SetFilter(new ActivityFilter(Text: "entry 1"));
        model.SetFilter(new ActivityFilter(Text: "entry 12"));
        Assert.True(Until(() => resets > 0));
        Assert.Equal("entry 12", Assert.Single(model.Rows).Message);
        // Nothing else arrives for the text that was overtaken.
        Assert.False(Until(() => resets > 1, 150));
        Assert.Equal(1, resets);
    }

    [Fact]
    public void LevelAndAreaChangesApplyAtOnceWithOneReset()
    {
        using var model = new LogsViewModel(Seeded(500), ui.Enqueue);
        var changes = new List<NotifyCollectionChangedAction>();
        model.Rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        model.SetFilter(new ActivityFilter(ActivityLevel.Warning));
        Assert.Equal([NotifyCollectionChangedAction.Reset], changes);
        Assert.Equal(167, model.Rows.Count);
        Assert.True(ui.IsEmpty);
        model.SetFilter(new ActivityFilter(ActivityLevel.Warning, ActivityArea.Install));
        Assert.Equal(2, changes.Count);
        Assert.Empty(model.Rows);
        Assert.Equal("No matching entries", model.EmptyTitle);
    }

    [Fact]
    public void RowsKeepTheirInstanceAndOpenStateAcrossAFilterChange()
    {
        using var model = new LogsViewModel(Seeded(20), ui.Enqueue, TimeSpan.Zero);
        var row = model.Rows.First(x => x.HasDetail);
        row.Toggle();
        Assert.Equal(Visibility.Visible, row.DetailVisibility);
        model.SetFilter(new ActivityFilter(Text: "needle"));
        Assert.Same(row, model.Rows.Single(x => x.Entry.Id == row.Entry.Id));
        Assert.Equal(Visibility.Visible, row.DetailVisibility);
        model.SetFilter(new ActivityFilter());
        Assert.Same(row, model.Rows.Single(x => x.Entry.Id == row.Entry.Id));
        Assert.Equal(20, model.Rows.Count);
    }

    [Fact]
    public void AnEntryWrittenLaterJoinsTheTopOnlyIfItMatches()
    {
        var log = Seeded(10);
        using var model = new LogsViewModel(log, ui.Enqueue, TimeSpan.Zero);
        model.SetFilter(new ActivityFilter(Text: "needle"));
        log.Write(ActivityLevel.Info, ActivityArea.Install, "fresh", "a needle here");
        log.Write(ActivityLevel.Info, ActivityArea.Install, "unrelated");
        Pump();
        Assert.Equal("fresh", model.Rows[0].Message);
        Assert.DoesNotContain(model.Rows, x => x.Message == "unrelated");
        Assert.Equal(6, model.Rows.Count);
    }

    [Fact]
    public void EachRowHasAVisibleCopyIconThatTurnsIntoATickWhenCopied()
    {
        using var model = new LogsViewModel(Seeded(1), ui.Enqueue);
        var row = model.Rows[0];
        // A blank glyph renders as an empty, invisible button.
        Assert.Equal("", row.CopyGlyph);
        row.SetCopied(true);
        Assert.Equal("", row.CopyGlyph);
        row.SetCopied(false);
        Assert.Equal("", row.CopyGlyph);
        Assert.NotEqual(row.Chevron, ToggledChevron(row));
    }

    private static string ToggledChevron(LogRow row) { row.Toggle(); return row.Chevron; }

    [Fact]
    public void ClearingTheLogEmptiesTheList()
    {
        var log = Seeded(10);
        using var model = new LogsViewModel(log, ui.Enqueue);
        log.Clear();
        Pump();
        Assert.Empty(model.Rows);
        Assert.Equal(Visibility.Visible, model.EmptyVisibility);
        Assert.Equal("Nothing to report", model.EmptyTitle);
    }

    private static LogRow RowFor(string? detail)
    {
        var log = new ActivityLog();
        log.Write(ActivityLevel.Error, ActivityArea.Install, "it failed", detail);
        return new LogsViewModel(log, _ => { }).Rows[0];
    }

    [Fact]
    public void ADetailIsSplitIntoSourceExitCodeAndOutput()
    {
        var row = RowFor("WinGet · Some.Package\nExit code: 1603  \n\nfirst line\r\nsecond line\nWinGet · Some.Package\n");
        Assert.Equal("WinGet · Some.Package", row.Source);
        Assert.Equal("Exit 1603", row.ExitCode);
        Assert.Equal("first line\nsecond line", row.Output);
        Assert.Equal(Visibility.Visible, row.SourceVisibility);
        Assert.Equal(Visibility.Visible, row.ExitCodeVisibility);
        Assert.Equal(Visibility.Visible, row.OutputVisibility);
        // Worked out once: the same text comes back.
        Assert.Same(row.Output, row.Output);
    }

    [Fact]
    public void ADetailWithOnlyOutputHasNoSourceOrExitCode()
    {
        var row = RowFor("just some text\nand more");
        Assert.Equal("", row.Source);
        Assert.Equal("", row.ExitCode);
        Assert.Equal("just some text\nand more", row.Output);
        Assert.Equal(Visibility.Collapsed, row.SourceVisibility);
        Assert.Equal(Visibility.Collapsed, row.ExitCodeVisibility);
        var none = RowFor(null);
        Assert.False(none.HasDetail);
        Assert.Equal("", none.Output);
        Assert.Equal(Visibility.Collapsed, none.OutputVisibility);
    }

    [Fact]
    public void UpdatingARowForgetsWhatWasWorkedOutFromTheOldDetail()
    {
        var row = RowFor("Scoop · old.app\nExit code: 5\nold output");
        Assert.Equal("Exit 5", row.ExitCode);
        var seen = new List<string?>();
        row.PropertyChanged += (_, e) => seen.Add(e.PropertyName);
        row.Update(row.Entry with { Detail = "Choco · new.app\nExit code: 7\nnew output", Count = 3 });
        Assert.Equal("Choco · new.app", row.Source);
        Assert.Equal("Exit 7", row.ExitCode);
        Assert.Equal("new output", row.Output);
        Assert.Equal("×3", row.CountText);
        Assert.Contains(nameof(LogRow.IsExpanded), seen);
        Assert.Contains(nameof(LogRow.Entry), seen);
    }

    [Fact]
    public void ARowTellsWhenItIsOpenAndOnlyBuildsItsOutputThen()
    {
        var row = RowFor("WinGet · x\nsome output");
        var seen = new List<string?>();
        row.PropertyChanged += (_, e) => seen.Add(e.PropertyName);
        Assert.False(row.IsExpanded);
        Assert.Empty(row.OutputDocument);
        row.Toggle();
        Assert.True(row.IsExpanded);
        Assert.Contains(nameof(LogRow.IsExpanded), seen);
        Assert.NotEmpty(row.OutputDocument);
        row.Toggle();
        Assert.False(row.IsExpanded);
        // An entry with nothing but its source line has no output to lay out.
        var bare = RowFor("WinGet · x\nExit code: 1");
        bare.Toggle();
        Assert.Empty(bare.OutputDocument);
    }

    [Fact]
    public void TheMetaTextIsKeptUntilTheEntryChanges()
    {
        var row = RowFor("x");
        Assert.Same(row.Meta, row.Meta);
        Assert.StartsWith("Install · Today", row.Meta);
        Assert.Same(row.Exact, row.Exact);
    }

    [Fact]
    public void AHiddenPageOnlyCatchesUpWhenItIsShownAgain()
    {
        var log = Seeded(5);
        using var model = new LogsViewModel(log, ui.Enqueue, TimeSpan.Zero);
        var changes = new List<NotifyCollectionChangedAction>();
        var announced = new List<string?>();
        model.Rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        model.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        var first = model.Rows[0];
        model.SetPageActive(false);
        log.Write(ActivityLevel.Info, ActivityArea.App, "while hidden 1");
        log.Write(ActivityLevel.Info, ActivityArea.App, "while hidden 2");
        model.SetTheme(ThemeCatalog.DefaultLight);
        Pump();
        Assert.Equal(5, model.Rows.Count);
        Assert.Empty(changes);
        Assert.Empty(announced);
        Assert.True(ui.IsEmpty);
        model.SetPageActive(true);
        Assert.Equal([NotifyCollectionChangedAction.Reset], changes);
        Assert.Equal(7, model.Rows.Count);
        Assert.Equal("while hidden 2", model.Rows[0].Message);
        // The rows that were already there are still the same instances.
        Assert.Contains(first, model.Rows);
        // Shown again, live entries arrive as before.
        log.Write(ActivityLevel.Info, ActivityArea.App, "after");
        Pump();
        Assert.Equal("after", model.Rows[0].Message);
    }

    [Fact]
    public void AThemeChangeWhileHiddenIsAppliedToTheRowsWhenShown()
    {
        using var model = new LogsViewModel(Seeded(3), ui.Enqueue);
        var row = model.Rows[0];
        var recoloured = 0;
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LogRow.CardBrush)) recoloured++; };
        model.SetPageActive(false);
        model.SetTheme(ThemeCatalog.DefaultLight);
        Assert.Equal(0, recoloured);
        model.SetPageActive(true);
        Assert.Equal(1, recoloured);
        // The same theme again changes nothing.
        model.SetTheme(ThemeCatalog.DefaultLight);
        Assert.Equal(1, recoloured);
    }

    [Fact]
    public void ABurstOfWritesIsAppliedInOnePass()
    {
        var log = Seeded(2);
        using var model = new LogsViewModel(log, ui.Enqueue, TimeSpan.Zero);
        var announced = new List<string?>();
        model.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        for (var i = 0; i < 20; i++) log.Write(ActivityLevel.Info, ActivityArea.App, "burst " + i);
        Assert.Single(ui);
        Assert.Equal(2, model.Rows.Count);
        Pump();
        Assert.Equal(22, model.Rows.Count);
        Assert.Equal("burst 19", model.Rows[0].Message);
        Assert.Equal("burst 0", model.Rows[19].Message);
        // Nothing about the empty state or the warning changed, so nothing about them is announced.
        Assert.Empty(announced);
        // The next write schedules the next pass.
        log.Write(ActivityLevel.Info, ActivityArea.App, "later");
        Assert.Single(ui);
        Pump();
        Assert.Equal("later", model.Rows[0].Message);
    }

    [Fact]
    public void ClearingDropsWhatWasQueuedAndAnnouncesTheEmptyState()
    {
        var log = Seeded(3);
        using var model = new LogsViewModel(log, ui.Enqueue, TimeSpan.Zero);
        var announced = new List<string?>();
        model.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        log.Write(ActivityLevel.Info, ActivityArea.App, "queued then cleared");
        log.Clear();
        Pump();
        Assert.Empty(model.Rows);
        Assert.Contains(nameof(LogsViewModel.EmptyVisibility), announced);
        Assert.Contains(nameof(LogsViewModel.EmptyTitle), announced);
        Assert.Equal(1, announced.Count(x => x == nameof(LogsViewModel.EmptyVisibility)));
    }

    [Fact]
    public void ShowingForASearchNarrowsTheListAtOnceAndAnnouncesTheFilter()
    {
        var log = Seeded(10);
        using var model = new LogsViewModel(log, ui.Enqueue);
        var announced = new List<string?>();
        model.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        model.SetFilter(new ActivityFilter(ActivityLevel.Error, ActivityArea.Install));
        model.ShowForSearch("  entry 4 ");
        Assert.Equal("entry 4", Assert.Single(model.Rows).Message);
        Assert.Equal(new ActivityFilter(ActivityLevel.Info, null, "  entry 4 "), model.Filter);
        Assert.Contains(nameof(LogsViewModel.Filter), announced);
        // Asked while the page is hidden, it takes effect when the page is shown.
        model.SetPageActive(false);
        model.ShowForSearch("entry 7");
        Assert.Equal("entry 4", Assert.Single(model.Rows).Message);
        model.SetPageActive(true);
        Assert.Equal("entry 7", Assert.Single(model.Rows).Message);
    }

    [Fact]
    public void TheFilterTrimsItsTextOnceForALoopOfEntries()
    {
        var filter = new ActivityFilter(Text: "  needle ");
        var hit = new ActivityEntry("a", DateTimeOffset.Now, ActivityLevel.Info, ActivityArea.App, "m", "has a NEEDLE");
        var miss = hit with { Id = "b", Detail = "nothing" };
        Assert.True(filter.Matches(hit));
        Assert.False(filter.Matches(miss));
        Assert.True(filter.Matches(hit, "needle"));
        Assert.False(filter.Matches(miss, "needle"));
    }
}
