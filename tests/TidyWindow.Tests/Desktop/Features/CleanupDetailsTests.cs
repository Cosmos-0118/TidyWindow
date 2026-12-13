using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class CleanupDetailsTests
{
    private static CleanupFinding Found(CleanupRule rule, bool appRunning = false, bool needsAdmin = false, int unreadable = 0) =>
        new(rule, [@"C:\Temp"], 1024, 3, unreadable, appRunning, NeedsAdmin: needsAdmin);

    [Fact]
    public void APlainCacheIsSafeAndSaysWhatItKeeps()
    {
        var rule = new CleanupRule { Id = "temp", Group = "Windows", Name = "Temporary files", Detail = "Files apps leave.", MinAgeDays = 1, Quarantine = true };
        var titles = CleanupDetails.Facts(Found(rule)).Select(x => x.Title).ToList();
        Assert.Equal(["Safe", "Undoable", "Recent files are kept"], titles);
        Assert.Contains("last day", CleanupDetails.Facts(Found(rule))[2].Text);
    }

    [Fact]
    public void AReviewItemThatNeedsAdminAndHasAnAppOpenWarns()
    {
        var rule = new CleanupRule { Id = "x", Group = "Apps", Name = "X", Detail = "d", Level = CleanupLevel.Review, Processes = ["Unity", "UnrealEditor"], Files = "*.log;*.tmp" };
        var facts = CleanupDetails.Facts(Found(rule, appRunning: true, needsAdmin: true, unreadable: 2));
        Assert.Equal(["Review first", "Needs administrator permission", "Only some files", "App open", "Some files could not be read"], facts.Select(x => x.Title));
        Assert.Equal(CleanupTone.Warn, facts[0].Tone);
        Assert.Equal(CleanupTone.Warn, facts[3].Tone);
        Assert.Contains("*.log, *.tmp", facts[2].Text);
    }

    [Fact]
    public void SeveralAppsReadAsAList()
    {
        var rule = new CleanupRule { Id = "x", Group = "Apps", Name = "X", Detail = "d", Processes = ["A", "B", "C"] };
        Assert.Contains("If A, B or C is running", CleanupDetails.Facts(Found(rule)).Single(x => x.Icon == "Lock").Text);
    }

    [Fact]
    public void NoPermissionPromptIsPromisedWhileTheAdministratorSessionIsRunning()
    {
        var rule = new CleanupRule { Id = "x", Group = "Windows", Name = "X", Detail = "d" };
        try
        {
            AdminPrompts.Use(() => false);
            Assert.Contains(CleanupDetails.Facts(Found(rule, needsAdmin: true)), x => x.Text.Contains("asks for permission"));
            AdminPrompts.Use(() => true);
            Assert.DoesNotContain(CleanupDetails.Facts(Found(rule, needsAdmin: true)), x => x.Text.Contains("asks", StringComparison.OrdinalIgnoreCase));
        }
        finally { AdminPrompts.Use(() => false); }
    }

    [Fact]
    public void EveryCatalogItemHasAShortRowTextAndKnownIcons()
    {
        foreach (var rule in CleanupCatalog.Load())
        {
            var finding = Found(rule, appRunning: true, needsAdmin: true, unreadable: 1) with { Unmeasured = true };
            var shortDetail = FixText.ShortSummary(rule.Detail);
            Assert.False(string.IsNullOrWhiteSpace(shortDetail));
            Assert.True(shortDetail.Length <= rule.Detail.Trim().Length);
            Assert.All(CleanupDetails.Facts(finding), x => Assert.True(FixIconPaths.All.ContainsKey(x.Icon), $"{rule.Id}: no icon {x.Icon}"));
        }
    }
}
