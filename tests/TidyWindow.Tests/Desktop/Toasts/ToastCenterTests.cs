using System.Collections.Concurrent;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ToastCenterTests
{
    // Stands in for the UI thread: whatever the center posts waits here until the test runs it.
    private readonly ConcurrentQueue<Action> ui = new();
    private void Pump() { while (ui.TryDequeue(out var action)) action(); }
    private bool Until(Func<bool> condition, int milliseconds = 3000) => SpinWait.SpinUntil(() => { Pump(); return condition(); }, milliseconds);

    [Fact]
    public void TheSameKeyRenewsTheToastInsteadOfAddingAnother()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("k", ToastKind.Info, "Saved", "to disk");
        center.Show("k", ToastKind.Info, "Saved", "to disk");
        var item = Assert.Single(center.Items);
        Assert.Equal(2, item.Count);
        center.Show("k", ToastKind.Warning, "Could not save");
        Assert.Same(item, Assert.Single(center.Items));
        Assert.Equal(1, item.Count);
        Assert.Equal(ToastKind.Warning, item.Kind);
    }

    [Fact]
    public void PastTheLimitTheOldestSelfClosingToastGoesFirst()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("keep", ToastKind.Warning, "Needs you", seconds: 0);
        for (var i = 0; i < 4; i++) center.Show("t" + i, ToastKind.Info, "Toast " + i);
        Assert.Equal(5, center.Items.Count);
        Assert.Equal(4, center.Items.Count(x => !x.Closing));
        Assert.False(center.Items.Single(x => x.Key == "keep").Closing);
        Assert.True(center.Items.Single(x => x.Key == "t0").Closing);
        Assert.True(center.Has(x => x == "keep"));
        Assert.False(center.Has(x => x == "t0"));
    }

    [Fact]
    public void AClosedToastIsRemovedAfterItsExit()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("k", ToastKind.Info, "Done");
        var item = center.Items[0];
        center.Close(item);
        Assert.True(item.Closing);
        Assert.Single(center.Items);
        Assert.True(Until(() => center.Items.Count == 0));
    }

    [Fact]
    public void AToastThatRanOutIsClosedByTheTimer()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("k", ToastKind.Info, "Gone soon", seconds: 0.05);
        var item = center.Items[0];
        Assert.True(Until(() => item.Closing));
        Assert.True(Until(() => center.Items.Count == 0));
    }

    [Fact]
    public void RemoveWhereClosesTheMatchingToasts()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("a1", ToastKind.Info, "One"); center.Show("a2", ToastKind.Info, "Two"); center.Show("b1", ToastKind.Info, "Three");
        center.RemoveWhere(key => key.StartsWith('a'));
        Assert.False(center.Has(key => key.StartsWith('a')));
        Assert.True(center.Has(key => key == "b1"));
    }

    [Fact]
    public void WhileTheWindowIsNotInUseEveryToastWaits()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("a", ToastKind.Info, "One"); center.Show("b", ToastKind.Info, "Two");
        center.Attentive = false; Pump();
        Assert.All(center.Items, x => Assert.True(x.Countdown.IsHeld));
        center.Show("c", ToastKind.Info, "Three");
        Assert.True(center.Items[2].Countdown.IsHeld);
        center.Attentive = true; Pump();
        Assert.All(center.Items, x => Assert.False(x.Countdown.IsHeld));
    }

    [Fact]
    public async Task AFailingActionIsReportedInsteadOfThrown()
    {
        var log = new ActivityLog();
        using var center = new ToastCenter(ui.Enqueue, log);
        center.Show("k", ToastKind.Success, "Cleaned", "", "Undo", () => throw new InvalidOperationException("the undo folder is gone"));
        var item = center.Items[0];
        await item.RunAsync();
        Assert.True(item.Closing);
        var report = Assert.Single(center.Items, x => x.Key == "action-failed");
        Assert.Equal(ToastKind.Warning, report.Kind);
        Assert.Contains("Undo", report.Detail);
        var entry = Assert.Single(log.Snapshot());
        Assert.Equal(ActivityLevel.Error, entry.Level);
        Assert.Contains("the undo folder is gone", entry.Detail);
    }

    [Fact]
    public async Task AMessageCanOfferTwoWaysForwardAndEachButtonRunsItsOwnAction()
    {
        using var center = new ToastCenter(ui.Enqueue, new ActivityLog());
        var ran = new List<string>();
        center.Show("k", ToastKind.Info, "It turned itself back on", "", "Turn off again", () => { ran.Add("first"); return Task.CompletedTask; }, 12, "Turn off & keep off", () => { ran.Add("second"); return Task.CompletedTask; });
        var item = center.Items[0];
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, item.ActionVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, item.SecondVisibility);
        Assert.Equal("Turn off & keep off", item.SecondLabel);

        await item.RunSecondAsync();

        Assert.Equal(["second"], ran);
        Assert.True(item.Closing);
        // Showing the message again without a second button takes the button away.
        center.Show("other", ToastKind.Info, "Plain", "", "Undo", () => Task.CompletedTask);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, center.Items.Single(x => x.Key == "other").SecondVisibility);
    }

    [Fact]
    public async Task ACancelledActionIsNotAFailure()
    {
        var log = new ActivityLog();
        using var center = new ToastCenter(ui.Enqueue, log);
        center.Show("k", ToastKind.Info, "Working", "", "Stop", () => throw new OperationCanceledException());
        await center.Items[0].RunAsync();
        Assert.DoesNotContain(center.Items, x => x.Key == "action-failed");
        Assert.Empty(log.Snapshot());
    }

    [Fact]
    public async Task DisposingEndsTheTimerLoopCleanly()
    {
        for (var round = 0; round < 25; round++)
        {
            var center = new ToastCenter(ui.Enqueue);
            if (round % 2 == 1) await Task.Delay(3);
            center.Dispose();
            await center.Loop.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(center.Loop.IsCompletedSuccessfully);
        }
    }

    [Fact]
    public void NothingShowsAfterDispose()
    {
        var center = new ToastCenter(ui.Enqueue);
        center.Show("k", ToastKind.Info, "Early");
        center.Dispose();
        center.Show("later", ToastKind.Info, "Late");
        Assert.DoesNotContain(center.Items, x => x.Key == "later");
    }

    [Fact]
    public async Task ClosingAndShowingAfterTheLoopEndedNeverThrows()
    {
        for (var round = 0; round < 25; round++)
        {
            var center = new ToastCenter(ui.Enqueue);
            center.Show("k", ToastKind.Info, "Open", seconds: 0);
            var item = center.Items.Single();
            center.Dispose();
            await center.Loop.WaitAsync(TimeSpan.FromSeconds(5));
            // The loop has finished, so anything that still reads the lifetime token must find it usable.
            center.Close(item);
            center.Remove("k");
            center.Show("later", ToastKind.Info, "Late");
            center.Dispose();
        }
    }

    [Fact]
    public void TheDismissCallbackRunsWhenThePersonDismissesAndNotWhenTheProgramRemovesTheToast()
    {
        using var center = new ToastCenter(ui.Enqueue);
        var dismissed = 0;
        center.Show("asked", ToastKind.Warning, "Close it", seconds: 0, onDismiss: () => dismissed++);
        center.Remove("asked");
        Assert.Equal(0, dismissed);
        Assert.True(Until(() => center.Items.Count == 0));

        center.Show("asked", ToastKind.Warning, "Close it", seconds: 0, onDismiss: () => dismissed++);
        var item = center.Items.Single();
        item.Dismiss();
        Assert.Equal(1, dismissed);
        Assert.True(item.Closing);
        // A second press on the toast that is already leaving does not tell anyone again.
        item.Dismiss();
        Assert.Equal(1, dismissed);
    }

    [Fact]
    public async Task AButtonOnTheToastIsNotADismissal()
    {
        using var center = new ToastCenter(ui.Enqueue);
        var dismissed = 0; var ran = 0;
        center.Show("asked", ToastKind.Warning, "Close it", action: "Retry", run: () => { ran++; return Task.CompletedTask; }, seconds: 0, secondAction: "Skip", runSecond: () => { ran += 10; return Task.CompletedTask; }, onDismiss: () => dismissed++);
        await center.Items.Single().RunAsync();
        center.Show("asked2", ToastKind.Warning, "Close it", action: "Retry", run: () => Task.CompletedTask, seconds: 0, secondAction: "Skip", runSecond: () => { ran += 10; return Task.CompletedTask; }, onDismiss: () => dismissed++);
        await center.Items.Single(x => x.Key == "asked2").RunSecondAsync();
        Assert.Equal(11, ran);
        Assert.Equal(0, dismissed);
    }

    [Fact]
    public void ARenewedToastKeepsTheLatestDismissCallback()
    {
        using var center = new ToastCenter(ui.Enqueue);
        var first = 0; var second = 0;
        center.Show("k", ToastKind.Warning, "Close it", seconds: 0, onDismiss: () => first++);
        center.Show("k", ToastKind.Warning, "Close it again", seconds: 0, onDismiss: () => second++);
        center.Items.Single().Dismiss();
        Assert.Equal((0, 1), (first, second));
    }

    [Fact]
    public void ADismissCallbackThatThrowsStillLetsTheToastGo()
    {
        using var center = new ToastCenter(ui.Enqueue);
        center.Show("k", ToastKind.Warning, "Close it", seconds: 0, onDismiss: () => throw new InvalidOperationException("boom"));
        var item = center.Items.Single();
        item.Dismiss();
        Assert.True(item.Closing);
    }
}
