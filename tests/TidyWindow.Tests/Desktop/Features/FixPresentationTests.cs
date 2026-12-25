using System.Globalization;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class FixPresentationTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    [Fact]
    public void ShortLastNamesTheOutcomeAndTheDay()
    {
        var now = new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);
        Assert.Equal("Finished · 4 Nov", FixText.ShortLast(nameof(ActionOutcome.Completed), new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero), now, English));
        Assert.Equal("Warnings · today", FixText.ShortLast(nameof(ActionOutcome.Unverified), now.AddHours(-2), now, English));
        Assert.Equal("Didn’t finish · 4 Nov 2025", FixText.ShortLast(nameof(ActionOutcome.Failed), new(2025, 11, 4, 9, 30, 0, TimeSpan.Zero), now, English));
        Assert.Equal("Restart needed · 1 Dec", FixText.ShortLast(nameof(ActionOutcome.RestartRequired), new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), now, English));
    }

    [Fact]
    public void LastTipCarriesTheFullTimeAndMessage()
    {
        var tip = FixText.LastTip(nameof(ActionOutcome.Completed), new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero), "All good.", English);
        Assert.Contains("4 November 2026", tip);
        Assert.EndsWith("All good.", tip);
    }

    [Fact]
    public void StepsAreNumberedAndCarryTheExactCommand()
    {
        foreach (var item in FixCatalog.Load())
        {
            var steps = FixText.BuildSteps(item, FixPlan.DefaultOptions(item));
            var plan = FixPlan.Build(item, FixPlan.DefaultOptions(item));
            Assert.Equal(Enumerable.Range(1, plan.Count), steps.Select(x => x.Number));
            Assert.Equal(plan.Select(FixPlan.Describe), steps.Select(x => x.Command));
            Assert.Equal(plan.Select(x => x.Title), steps.Select(x => x.Title));
        }
    }

    [Fact]
    public void TogglingOptionsChangesTheSteps()
    {
        // At least one fix with options switches steps on or off with them; the page rebuilds its steps and commands from the ticks.
        var changed = FixCatalog.Load().Where(x => x.Options.Length > 0).Any(item =>
            FixText.BuildSteps(item, []).Count != FixText.BuildSteps(item, item.Options.Select(o => o.Id)).Count);
        Assert.True(changed);
    }

    [Fact]
    public void CopyAllListsEveryStepWithItsCommand()
    {
        var item = FixCatalog.Load().First(x => FixPlan.Build(x, FixPlan.DefaultOptions(x)).Count >= 2);
        var steps = FixText.BuildSteps(item, FixPlan.DefaultOptions(item));
        var text = FixText.CopyAll(item.Name, steps);
        Assert.StartsWith($"{item.Name} ({steps.Count} steps)", text);
        foreach (var step in steps)
        {
            Assert.Contains($"{step.Number}. {step.Title}", text);
            Assert.Contains("   " + step.Command, text);
        }
        Assert.True(text.IndexOf("1. ", StringComparison.Ordinal) < text.IndexOf("2. ", StringComparison.Ordinal));
    }

    [Fact]
    public void RiskFilterSplitsTheCatalog()
    {
        var catalog = FixCatalog.Load();
        var safe = catalog.Count(x => FixText.Matches(x, FixFilter.Safe));
        var careful = catalog.Count(x => FixText.Matches(x, FixFilter.Careful));
        Assert.True(careful > 0);
        Assert.Equal(catalog.Count, safe + careful);
        Assert.Equal(catalog.Count, catalog.Count(x => FixText.Matches(x, FixFilter.All)));
    }

    [Fact]
    public void FirstSentenceAndShortSummaryKeepCopyConciseWithoutBreakingIps()
    {
        Assert.Equal("Checks 1.1.1.1 and 8.8.8.8.", FixText.FirstSentence("Checks 1.1.1.1 and 8.8.8.8. Then prints a summary."));
        Assert.Equal("Deletes Windows.edb cleanly.", FixText.FirstSentence("Deletes Windows.edb cleanly. Search rebuilds afterwards."));
        var withColon = FixCatalog.Load().First(x => x.Summary.Contains(": ", StringComparison.Ordinal));
        var compact = FixText.ShortSummary(withColon.Summary);
        Assert.True(compact.Length < withColon.Summary.Length);
        Assert.All(FixCatalog.Load(), item =>
        {
            var s = FixText.ShortSummary(item.Summary);
            Assert.NotEmpty(s);
            Assert.True(s.Length <= item.Summary.Length);
        });
    }

    [Fact]
    public void ATextComesApartIntoItsSentences()
    {
        Assert.Equal(["Uses 1.1.1.1 and .bak files.", "Leave this off."], FixText.Sentences("Uses 1.1.1.1 and .bak files. Leave this off."));
        Assert.Equal(["One"], FixText.Sentences(" One "));
        Assert.Empty(FixText.Sentences(""));
    }

    [Fact]
    public void TheFixPopupKeepsOneCalmWidthAndAlwaysFits()
    {
        Assert.Equal(540, FixText.PopupSizeFor(1280, 800).Width);
        Assert.Equal(540, FixText.PopupSizeFor(3840, 2160).Width);
        foreach (var (width, height) in new[] { (480.0, 420.0), (640, 480), (1920, 1080) })
        {
            var size = FixText.PopupSizeFor(width, height);
            Assert.True(size.Width <= width && size.Height <= height && size.Body < size.Height);
        }
    }

    [Fact]
    public void DialogSizeAdaptsToWindowDimensions()
    {
        var small = FixText.DialogSizeFor(800, 600);
        var standard = FixText.DialogSizeFor(1280, 800);
        var wide = FixText.DialogSizeFor(2560, 1440);

        Assert.True(small.MaxWidth < standard.MaxWidth && standard.MaxWidth < wide.MaxWidth);
        Assert.True(small.MaxHeight < standard.MaxHeight && standard.MaxHeight < wide.MaxHeight);
        Assert.True(small.MaxWidth <= 800 - 64);
        Assert.True(wide.MaxWidth <= 920);
        Assert.True(wide.MaxHeight <= 820);
        Assert.True(wide.BodyHeight > standard.BodyHeight);
        Assert.True(small.ContentWidth < small.MaxWidth);
    }
}
