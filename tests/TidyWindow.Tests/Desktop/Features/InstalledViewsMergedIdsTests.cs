using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>A row stays the same row when the program is listed under its registry id, then (after an action) under WinGet's package id, then under its registry id again, even when no catalog id ever tied the two.</summary>
public sealed class InstalledViewsMergedIdsTests
{
    private const string Arp = @"ARP\User\X64\roblox-player";
    private static ManagedPackage Row(string id, string version = "0.749", IReadOnlyList<string>? merged = null) =>
        new(ManagerKind.Winget, id, "Roblox Player", version, Source: "winget", MergedIds: merged);

    [Fact]
    public void ARowKeepsTheIdItWasListedUnderWhenItsUpdateIsAnotherId()
    {
        var updated = InstalledViews.AfterUpdate(Row(Arp), Row("Roblox.Roblox", "0.750", [@"ARP\Machine\X64\older", "Roblox.Roblox"]));

        Assert.Equal("Roblox.Roblox", updated.Id);
        Assert.Equal([@"ARP\Machine\X64\older", Arp], updated.MergedIds);
        Assert.Null(InstalledViews.AfterUpdate(Row("Roblox.Roblox"), Row("Roblox.Roblox", "0.750")).MergedIds);
        Assert.Equal([Arp], InstalledViews.AfterUpdate(Row(Arp), Row("Roblox.Roblox", "0.750")).MergedIds);
    }

    [Fact]
    public void ARowIsMatchedFromRegistryIdToPackageIdAndBackWithNoCatalogId()
    {
        // 1. The page lists the program by its registry id; the action's verified package comes back under WinGet's id.
        ManagedPackage[] page = [Row(Arp)];
        var verified = Row("Roblox.Roblox", "0.750", [Arp]);
        Assert.Equal([0], InstalledViews.MatchPrevious(page, [verified], _ => false));

        // 2. The row now is the package, remembering the registry id.
        page = [InstalledViews.AfterUpdate(page[0], verified)];
        Assert.Equal("Roblox.Roblox", page[0].Id);
        Assert.Null(page[0].CatalogId);

        // 3. The next fast read lists the program by its registry id again, with no merged ids of its own: it is still the same row.
        Assert.Equal([0], InstalledViews.MatchPrevious(page, [Row(Arp, "0.750")], _ => false));
        // And a read that lists the package again matches too.
        Assert.Equal([0], InstalledViews.MatchPrevious(page, [Row("Roblox.Roblox", "0.750")], _ => false));
    }

    [Fact]
    public void AMergedIdIsNeverMatchedToTwoRowsOrToAnUnrelatedOne()
    {
        ManagedPackage[] previous = [Row(Arp), Row(@"ARP\User\X64\other") with { Name = "Other" }];
        var matched = InstalledViews.MatchPrevious(previous, [Row("Roblox.Roblox", "0.750", [Arp]), Row("Roblox.Beta", "0.1", [Arp])], _ => false);
        Assert.Equal([0, -1], matched);
        Assert.Equal([-1], InstalledViews.MatchPrevious(previous, [Row("Unrelated.App", "1.0", [@"ARP\Nothing"])], _ => false));
    }
}
