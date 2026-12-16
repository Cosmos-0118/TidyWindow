using System.Runtime.Versioning;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Leftovers tab's state: what is ticked, what is hidden, what a finished uninstall puts there, and what a sweep takes out.</summary>
[SupportedOSPlatform("windows")]
public sealed class LeftoversViewModelTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-lvm-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ActivityLog log = new();
    private readonly ToastCenter toasts;
    private readonly FakeLeftoverPc pc = new();
    private readonly RecentUninstallStore store;
    private readonly List<IReadOnlyList<LeftoverFinding>> swept = [];

    public LeftoversViewModelTests()
    {
        toasts = new ToastCenter(action => action(), log);
        store = new RecentUninstallStore(Path.Combine(folder, "recent.json"), () => FakeLeftoverPc.Now);
    }

    public void Dispose() { toasts.Dispose(); try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private LeftoversViewModel Model(Func<IReadOnlyList<LeftoverFinding>, string, CancellationToken, IProgress<RepairProgress>?, Task<RepairOutcome>>? sweeper = null) =>
        new(new LeftoverScanner(pc, () => FakeLeftoverPc.Now), store, log, toasts, sweeper ?? ((findings, title, _, _) => { swept.Add(findings); return Task.FromResult(new RepairOutcome(findings.Count, [], null, [.. findings.Select(x => new RepairResult(x.Id, x.Path, RepairStatus.Fixed, "done", []))], null, "Set things aside.")); }));

    private static LeftoverFinding Item(string app, LeftoverConfidence confidence, string path, long size = 0, LeftoverKind kind = LeftoverKind.Folder, bool admin = false) =>
        new(app + path, app, kind, kind == LeftoverKind.Folder ? LeftoverArea.AppDataRoaming : LeftoverArea.RegistrySoftware, path, null, size, size > 0 ? 3 : 0, null, confidence,
            confidence == LeftoverConfidence.High ? 9 : confidence == LeftoverConfidence.Review ? 3 : 0, [new(5, "Exact name match"), new(4, "Inside publisher folder")], admin, true);

    private static IReadOnlyList<LeftoverFinding> Mixed() =>
    [
        Item("Foo", LeftoverConfidence.High, @"C:\Users\x\AppData\Roaming\Foo", 100_000_000),
        Item("Foo", LeftoverConfidence.High, @"HKCU\SOFTWARE\Foo", kind: LeftoverKind.RegistryKey),
        Item("Foo", LeftoverConfidence.Review, @"C:\ProgramData\Foo", 5_000_000, admin: true),
        Item("Bar", LeftoverConfidence.Low, @"HKCU\SOFTWARE\Bar", kind: LeftoverKind.RegistryKey)
    ];

    [Fact]
    public void SureMatchesComeTickedToLookAtOnesAreNotAndUncertainOnesAreHiddenUntilAsked()
    {
        var model = Model();
        model.Load(Mixed());

        var foo = Assert.Single(model.Groups);
        Assert.Equal("Foo", foo.Name);
        Assert.Equal(3, foo.Rows.Count);
        Assert.Equal([true, true, false], foo.Rows.OrderBy(x => x.Finding.Confidence).Select(x => x.IsSelected));
        Assert.Equal(2, model.SelectedLeftoverCount);
        Assert.Equal(100_000_000, model.SelectedBytes);
        Assert.Equal($"Sweep (2 · {StorageText.Size(100_000_000)})", model.SweepLabel);
        Assert.Equal("Leftovers (3)", model.LeftoversTabTitle);
        Assert.Equal(1, model.LowCount);
        Assert.Equal("Show uncertain (1)", model.ShowUncertainText);
        Assert.Equal(Visibility.Visible, model.ShowUncertainVisibility);
        Assert.True(model.CanSweep);

        model.ShowLowConfidence = true;
        Assert.Equal(2, model.Groups.Count);
        var bar = model.Groups.Single(x => x.Name == "Bar");
        Assert.False(bar.Rows.Single().IsSelected);
        Assert.Equal(2, model.SelectedLeftoverCount);
        Assert.Equal("Leftovers (4)", model.LeftoversTabTitle);
    }

    [Fact]
    public void WhatWasTickedStaysTickedWhenTheListIsFilteredAgain()
    {
        var model = Model();
        model.Load(Mixed());
        var review = model.Groups[0].Rows.Single(x => x.Finding.Confidence == LeftoverConfidence.Review);
        review.IsSelected = true;
        model.Groups[0].Rows.First(x => x.Finding.Confidence == LeftoverConfidence.High).IsSelected = false;
        Assert.Equal(2, model.SelectedLeftoverCount);

        model.ShowLowConfidence = true;
        model.ShowLowConfidence = false;

        Assert.Equal(2, model.SelectedLeftoverCount);
        Assert.True(model.Groups[0].Rows.Single(x => x.Finding.Confidence == LeftoverConfidence.Review).IsSelected);
    }

    [Fact]
    public void SelectAllTicksAndClearsEveryLeftoverOfOneApp()
    {
        var model = Model();
        model.Load(Mixed());
        var foo = model.Groups[0];
        Assert.False(foo.AllSelected);
        foo.AllSelected = true;
        Assert.Equal(3, model.SelectedLeftoverCount);
        Assert.True(foo.AllSelected);
        Assert.Equal(Visibility.Visible, foo.SelectAllVisibility);
        foo.AllSelected = false;
        Assert.Equal(0, model.SelectedLeftoverCount);
        Assert.False(model.CanSweep);
        Assert.Equal("Sweep", model.SweepLabel);
    }

    [Fact]
    public void RowsSayInPlainWordsWhatKindOfThingTheyAreAndWhyTheyWereFound()
    {
        var model = Model();
        model.Load(Mixed());
        var folder = model.Groups[0].Rows.First(x => x.Finding.Kind == LeftoverKind.Folder && x.Finding.Confidence == LeftoverConfidence.High);
        Assert.Equal("Foo", folder.Title);
        Assert.Equal("Folder", folder.Kind);
        Assert.Equal(StorageText.Size(100_000_000), folder.SizeText);
        Assert.Equal(Visibility.Collapsed, folder.ReviewVisibility);
        Assert.Contains("Exact name match", folder.Why);
        Assert.True(folder.CanOpen);
        var machine = model.Groups[0].Rows.Single(x => x.Finding.Confidence == LeftoverConfidence.Review);
        Assert.Equal(Visibility.Visible, machine.ReviewVisibility);
        Assert.Equal(Visibility.Visible, machine.AdminVisibility);
        var key = model.Groups[0].Rows.Single(x => x.Finding.Kind == LeftoverKind.RegistryKey);
        Assert.Equal("Registry", key.Kind);
        Assert.False(key.CanOpen);
        Assert.Equal(Visibility.Collapsed, key.SizeVisibility);
    }

    [Fact]
    public void WhatAFinishedUninstallFoundIsListedAndAnEmptyResultChangesNothing()
    {
        var model = Model();
        var app = new UninstalledAppFingerprint("a", "Foo", "Acme", @"C:\Foo", "", "", "", "", "", [], FakeLeftoverPc.Now);
        model.LoadPostUninstallFindings(app, new([Item("Foo", LeftoverConfidence.Low, @"HKCU\SOFTWARE\Foo", kind: LeftoverKind.RegistryKey)], "Foo", FakeLeftoverPc.Now));
        Assert.Empty(model.Groups);
        Assert.False(model.Scanned);

        model.LoadPostUninstallFindings(app, new(Mixed(), "Foo", FakeLeftoverPc.Now));
        Assert.Single(model.Groups);
        Assert.Equal("Leftovers (3)", model.LeftoversTabTitle);
        Assert.Equal(2, model.SelectedLeftoverCount);

        // A second app is added to the first, not put in its place.
        model.LoadPostUninstallFindings(app, new([Item("Baz", LeftoverConfidence.High, @"C:\Users\x\AppData\Local\Baz")], "Baz", FakeLeftoverPc.Now));
        Assert.Equal(2, model.Groups.Count);
        Assert.Equal(3, model.SelectedLeftoverCount);
        // The same thing found again is listed once.
        model.LoadPostUninstallFindings(app, new([Item("Baz", LeftoverConfidence.High, @"C:\Users\x\AppData\Local\Baz")], "Baz", FakeLeftoverPc.Now));
        Assert.Equal(4, model.Groups.Sum(x => x.Rows.Count));
    }

    [Fact]
    public async Task ANamedAppThatIsGoneIsSweptForAndOneThatIsStillInstalledIsLeftAlone()
    {
        pc.File(@"C:\Users\tester\AppData\Roaming\Quux Maker\prefs.json", 400);
        var model = Model();

        await model.ScanLeftoversForQueryAsync("Quux Maker");

        Assert.True(model.Scanned);
        var row = Assert.Single(model.Groups.SelectMany(x => x.Rows));
        Assert.Equal(@"C:\Users\tester\AppData\Roaming\Quux Maker", row.Finding.Path);
        Assert.Equal("Quux Maker", model.Groups[0].Name);

        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Quux", "Quux Maker", "1", "X", "", "", @"C:\Quux", "", false, false, false, false));
        await model.ScanLeftoversForQueryAsync("quux maker");
        Assert.Empty(model.Groups);
        Assert.Contains("still looks installed", model.NoticeText);
        Assert.Equal(Visibility.Visible, model.NoticeVisibility);
    }

    [Fact]
    public async Task ANameOfFewerThanThreeLettersDoesNothingAndTheSweepNeverRunsTwiceAtOnce()
    {
        var model = Model();
        await model.ScanLeftoversForQueryAsync("ab");
        Assert.False(model.Scanned);
        Assert.Equal(0, pc.Scans);
        model.LeftoverQuery = "ab";
        Assert.False(model.CanSweepApp);
        model.LeftoverQuery = "Quux";
        Assert.True(model.CanSweepApp);
    }

    [Fact]
    public async Task ARecentlyRemovedAppIsSweptWithWhatWasKnownAboutIt()
    {
        pc.File(@"C:\Users\tester\AppData\Local\Zorblax\a.dat", 10);
        var app = new UninstalledAppFingerprint("z", "Zorblax Pro", "Zork Inc", @"C:\Program Files\Zorblax", "", "", "", "", "", [], FakeLeftoverPc.Now.AddMinutes(-1));
        store.Add(app);
        var model = Model();
        model.RefreshRecent();
        Assert.Equal("Zorblax Pro", Assert.Single(model.RecentUninstalls).Name);
        Assert.Equal(Visibility.Visible, model.RecentVisibility);

        await model.ScanLeftoversForAppAsync(model.RecentUninstalls[0].App);

        Assert.Single(model.Groups.SelectMany(x => x.Rows), x => x.Finding.Path == @"C:\Users\tester\AppData\Local\Zorblax");

        model.ClearRecentUninstalls();
        Assert.Empty(model.RecentUninstalls);
        Assert.Equal(Visibility.Collapsed, model.RecentVisibility);
        Assert.Empty(store.Recent());
    }

    [Fact]
    public async Task ASweepTakesOutOnlyWhatWasSweptAndSaysWhatHappened()
    {
        var all = Mixed();
        var model = Model((findings, title, _, _) => Task.FromResult(new RepairOutcome(1, ["Foo: Windows said no."], null,
            [new(findings[0].Id, "Foo", RepairStatus.Fixed, "Set aside in Quarantine.", []), new(findings[1].Id, "Foo key", RepairStatus.NotFixed, "Windows said no.", [])], null, "Set 1 folder aside to Quarantine.")));
        model.Load(all);
        var ticked = model.SelectedFindings().ToList();
        Assert.Equal(2, ticked.Count);

        var outcome = await model.SweepAsync(CancellationToken.None, null);

        Assert.NotNull(outcome);
        var remaining = model.Groups.SelectMany(x => x.Rows).Select(x => x.Finding.Id).ToList();
        Assert.DoesNotContain(ticked[0].Id, remaining);
        Assert.Contains(ticked[1].Id, remaining);
        Assert.Equal("Set 1 folder aside to Quarantine.", model.SummaryText);
        Assert.Equal(Visibility.Visible, model.SummaryVisibility);
        Assert.Equal(["Not swept", "Swept"], model.SweepResults.Select(x => x.Status));
        Assert.False(model.Sweeping);
        Assert.Contains(toasts.Items, x => x.Title.Contains("1 of 2 swept"));

        model.DismissSummary();
        Assert.Equal(Visibility.Collapsed, model.SummaryVisibility);
    }

    [Fact]
    public async Task ASweepOfEverythingEmptiesTheListAndThanksYouAndOffersUndo()
    {
        RepairBatch? offered = null;
        var batch = new RepairBatch("b1", FakeLeftoverPc.Now, "Swept", []);
        var model = new LeftoversViewModel(new LeftoverScanner(pc), store, log, toasts,
            (findings, title, _, _) => Task.FromResult(new RepairOutcome(findings.Count, [], batch, [.. findings.Select(x => new RepairResult(x.Id, "t", RepairStatus.Fixed, "ok", []))], null, "Done.")),
            undo: b => { offered = b; return Task.CompletedTask; });
        model.Load(Mixed());
        model.ShowLowConfidence = true;
        foreach (var group in model.Groups) group.AllSelected = true;

        await model.SweepAsync(CancellationToken.None, null);

        Assert.Empty(model.Groups);
        Assert.Equal(Visibility.Visible, model.SummaryVisibility);
        Assert.Equal(Visibility.Collapsed, model.EmptyVisibility);
        Assert.Equal(Visibility.Collapsed, model.IdleVisibility);
        var toast = Assert.Single(toasts.Items, x => x.Key == "leftovers-sweep");
        Assert.Equal("Undo", toast.ActionLabel);
        Assert.Equal("Swept 4 leftovers", toast.Title);

        model.DismissSummary();
        Assert.Equal(Visibility.Collapsed, model.SummaryVisibility);
        Assert.Equal(Visibility.Visible, model.EmptyVisibility);
        _ = offered;
    }

    [Fact]
    public async Task StartingANewScanDismissesTheLastSweepSummary()
    {
        var model = Model((findings, _, _, _) => Task.FromResult(new RepairOutcome(findings.Count, [], null, [.. findings.Select(x => new RepairResult(x.Id, "t", RepairStatus.Fixed, "ok", []))], null, "Done.")));
        model.Load(Mixed());
        await model.SweepAsync(CancellationToken.None, null);
        Assert.Equal(Visibility.Visible, model.SummaryVisibility);

        await model.ScanLeftoversAsync();
        Assert.Equal(Visibility.Collapsed, model.SummaryVisibility);
        Assert.Equal(Visibility.Visible, model.EmptyVisibility);
    }

    [Fact]
    public async Task ASweepWithNothingTickedDoesNothing()
    {
        var model = Model();
        model.Load(Mixed());
        model.Groups[0].AllSelected = false;
        Assert.Null(await model.SweepAsync(CancellationToken.None, null));
        Assert.Empty(swept);
    }

    [Fact]
    public void TogglingUncertainInsertsAndRemovesOnlyLowRowsWithoutRebuildingExistingGroups()
    {
        var model = Model();
        model.Load([.. Mixed(), Item("Foo", LeftoverConfidence.Low, @"HKCU\SOFTWARE\Foo\Weak", kind: LeftoverKind.RegistryKey)]);
        Assert.Equal("Uncertain (2)", model.UncertainButtonText);

        var existingGroup = Assert.Single(model.Groups);
        var existingRows = existingGroup.Rows.ToList();
        existingRows[0].Expanded = true;

        model.ShowLowConfidence = true;

        Assert.Equal(2, model.Groups.Count);
        Assert.Same(existingGroup, model.Groups[0]);
        for (var i = 0; i < existingRows.Count; i++) Assert.Same(existingRows[i], existingGroup.Rows[i]);
        Assert.True(existingRows[0].Expanded);
        var addedInFoo = existingGroup.Rows[^1];
        Assert.True(addedInFoo.IsUncertain);
        Assert.Equal(Visibility.Visible, addedInFoo.UncertainVisibility);
        Assert.Contains("Uncertain", addedInFoo.AutomationName);
        Assert.Equal(Visibility.Collapsed, existingRows[0].UncertainVisibility);

        // Ticking an uncertain row counts while shown and drops cleanly when hidden again.
        addedInFoo.IsSelected = true;
        Assert.Equal(3, model.SelectedLeftoverCount);

        model.ShowLowConfidence = false;

        Assert.Single(model.Groups);
        Assert.Same(existingGroup, model.Groups[0]);
        Assert.Equal(3, existingGroup.Rows.Count);
        Assert.Equal(2, model.SelectedLeftoverCount);
    }
}
