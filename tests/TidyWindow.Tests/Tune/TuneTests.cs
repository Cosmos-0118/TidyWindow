using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

internal sealed class FakeTunePc : ITuneSystem, ITuneWriter
{
    public string Edition { get; set; } = "Professional";
    public int Build { get; set; } = 26300;
    public int Revision { get; set; } = 9999;
    public Dictionary<string, TuneValue> Values = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Writes = [];
    public bool DenyWrites, IgnoreWrites;
    /// <summary>The write number (1 is the first) that fails, to test undoing a half-finished change.</summary>
    public int FailOnWrite;

    private static string Id(TuneScope scope, string key, string name) => $"{scope}|{key}|{name}";

    public TuneValue? Read(TuneScope scope, string key, string name) => Values.GetValueOrDefault(Id(scope, key, name));

    public FakeTunePc Has(TuneScope scope, string key, string name, string text, TuneKind kind = TuneKind.Dword)
    {
        Values[Id(scope, key, name)] = new(kind, text);
        return this;
    }

    private void Guard(string what)
    {
        if (DenyWrites) throw new UnauthorizedAccessException("denied");
        Writes.Add(what);
        if (FailOnWrite == Writes.Count) throw new IOException("the write failed");
    }

    public void Set(TuneScope scope, string key, string name, TuneKind kind, string text)
    {
        Guard($"set {name} {text}");
        if (!IgnoreWrites) Values[Id(scope, key, name)] = new(kind, text);
    }

    public void Delete(TuneScope scope, string key, string name)
    {
        Guard($"delete {name}");
        if (!IgnoreWrites) Values.Remove(Id(scope, key, name));
    }

    public void DeleteKey(TuneScope scope, string key)
    {
        Guard($"remove {key}");
        foreach (var id in Values.Keys.Where(x => x.StartsWith($"{scope}|{key}\\", StringComparison.OrdinalIgnoreCase)).ToList()) Values.Remove(id);
    }
}

public sealed class TuneCatalogTests
{
    private static TuneItem Item(TuneScope scope = TuneScope.User, params TuneTarget[] targets) => new() { Id = "item", Name = "Item", Group = TuneGroup.Comfort, Scope = scope, Summary = "s", Effect = "e", Targets = targets };
    private static TuneTarget Target(string key = @"Control Panel\Mouse", string name = "MouseSpeed", string value = "0", TuneKind kind = TuneKind.String, string? normal = "1", TuneRule rule = TuneRule.Exactly) =>
        new() { Key = key, Name = name, Kind = kind, Value = value, Normal = normal, Rule = rule };

    [Fact]
    public void TheShippedCatalogIsValidAndReadyToUse()
    {
        var catalog = TuneCatalog.Load();
        Assert.Equal(83, catalog.Count);
        Assert.Empty(TuneGuard.Validate(catalog));
        foreach (var group in Enum.GetValues<TuneGroup>()) Assert.Contains(catalog, x => x.Group == group);
        Assert.All(catalog, x => { Assert.NotEmpty(x.Summary); Assert.NotEmpty(x.Effect); Assert.NotEmpty(x.Sources); });
    }

    [Fact]
    public void EveryShippedValueIsOneTheGuardAllowsInTheItemsOwnScope()
    {
        foreach (var item in TuneCatalog.Load())
            foreach (var target in item.Targets)
            {
                Assert.True(TuneGuard.AllowsValue(item.Scope, target.Key, target.Name), $"{item.Id}: {target.Key}");
                Assert.False(TuneGuard.AllowsValue(item.Scope == TuneScope.User ? TuneScope.Machine : TuneScope.User, target.Key, target.Name), $"{item.Id} is allowed in both registries");
            }
    }

    [Fact]
    public void TheSettingsThatOnlyHaveForumFolkloreBehindThemAreNotOffered()
    {
        var names = TuneCatalog.Load().SelectMany(x => x.Targets).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folklore in new[] { "SystemResponsiveness", "NetworkThrottlingIndex", "Win32PrioritySeparation", "DisablePagingExecutive", "LargeSystemCache", "IRPStackSize", "TcpAckFrequency", "TCPNoDelay", "DisabledComponents", "EnablePrefetcher" })
            Assert.DoesNotContain(folklore, names);
    }

    [Fact]
    public void NothingThatBelongsToTheQuietPageOrToSecurityIsInTheCatalog()
    {
        foreach (var target in TuneCatalog.Load().SelectMany(x => x.Targets))
        {
            Assert.DoesNotContain(@"\Services\", target.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Defender", target.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DataCollection", target.Key, StringComparison.OrdinalIgnoreCase);
            // Quiet owns the machine-wide game recording policy; Tune only touches the per-user Game Bar switches.
            Assert.DoesNotContain(@"Policies\Microsoft\Windows\GameDVR", target.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WindowsAI", target.Key, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SettingsThatNothingProvesDoAnythingAreNotOffered()
    {
        // Left out on purpose; docs/tune-research.md says why for each.
        var names = TuneCatalog.Load().SelectMany(x => x.Targets).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var left in new[]
        {
            "DragTrayEnabled", "ShortcutNameTemplate", "DisplayParameters", "RestartApps", "DisableConsumerAccountStateContent", "SettingsPageVisibility", "HideRecommendedSection", "EnableSnapAssistFlyout",
            "NoUseStoreOpenWith", "PreventDeviceEncryption", "WholeFileSystem", "IsExpedited", "NoAutoRebootWithLoggedOnUsers", "Start_AccountNotifications", "EnableAccountNotifications",
            "DisableSearchBoxSuggestions", "BingSearchEnabled", "Start_TrackProgs"
        })
            Assert.DoesNotContain(left, names);
    }

    [Fact]
    public void TheMoreCautiousSecondRoundItemsAskFirst()
    {
        var catalog = TuneCatalog.Load();
        foreach (var id in new[] { "no-workplace-join", "edge-clean" })
            Assert.Equal(TuneRisk.Careful, catalog.Single(x => x.Id == id).Risk);
        Assert.Equal(TuneScope.Machine, catalog.Single(x => x.Id == "no-onedrive-backup-nag").Scope);
        Assert.Equal(TuneGroup.Speed, catalog.Single(x => x.Id == "startup-delay-off").Group);
    }

    [Fact]
    public void StartupDelayIsLeftToWindowsToCleanUpAndItsKeyIsNeverRemoved()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "startup-delay-off");
        Assert.Equal(["StartupDelayInMSec", "WaitForIdleState"], item.Targets.Select(x => x.Name).ToArray());
        Assert.All(item.Targets, x => { Assert.Equal("0", x.Value); Assert.Equal("", x.RemoveKey); });
    }

    [Fact]
    public void TheF1HelpKeyIsCreatedAndThenRemovedEntirely()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "no-f1-help");
        var target = Assert.Single(item.Targets);
        Assert.True(TuneGuard.AllowsRemoval(TuneScope.User, TuneGuard.F1HelpRoot));
        Assert.Equal(TuneGuard.F1HelpRoot, target.RemoveKey);
        var pc = new FakeTunePc();
        var changer = new LocalTuneChanger(pc, pc, [item]);

        var before = changer.Change(new(item.Id, true)).Before!;
        Assert.Equal("", pc.Read(TuneScope.User, target.Key, "")!.Text);

        Assert.True(changer.Change(new(item.Id, false, before)).Ok);
        Assert.Null(pc.Read(TuneScope.User, target.Key, ""));
        Assert.Contains($"remove {TuneGuard.F1HelpRoot}", pc.Writes);
    }

    [Fact]
    public void TheNewSettingsPagesTogglesUseTheValuesTheSettingsAppWrites()
    {
        var catalog = TuneCatalog.Load();
        Assert.Equal(["IsDynamicSearchBoxEnabled", "IsMSACloudSearchEnabled", "IsAADCloudSearchEnabled"], catalog.Single(x => x.Id == "search-clean").Targets.Select(x => x.Name).ToArray());
        Assert.Contains(catalog.Single(x => x.Id == "suggestions").Targets, x => x.Name == "RotatingLockScreenOverlayEnabled");
        Assert.Equal("3", Assert.Single(catalog.Single(x => x.Id == "alt-tab-windows-only").Targets).Value);
        Assert.Equal(4, catalog.Single(x => x.Id == "no-typing-profile").Targets.Length);
    }

    [Fact]
    public void EveryItemIsWhollyUserOrWhollyMachineAndTheAdministratorHelperNeverSeesAUserValue()
    {
        var catalog = TuneCatalog.Load();
        foreach (var item in catalog)
            foreach (var target in item.Targets)
                Assert.False(TuneGuard.AllowsValue(item.Scope == TuneScope.User ? TuneScope.Machine : TuneScope.User, target.Key, target.Name), $"{item.Id}: {target.Key}\\{target.Name}");
        Assert.All(catalog.Where(x => x.Scope == TuneScope.Machine), x => Assert.All(x.Targets, t => Assert.False(t.Key.StartsWith("Software\\", StringComparison.Ordinal) && !t.Key.StartsWith("SOFTWARE\\", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData("last-active-click", "LastActiveClick", "1", TuneScope.User, TuneEffect.Explorer)]
    [InlineData("explorer-this-pc", "LaunchTo", "1", TuneScope.User, TuneEffect.Now)]
    [InlineData("detailed-file-transfer", "EnthusiastMode", "1", TuneScope.User, TuneEffect.Now)]
    [InlineData("wallpaper-quality", "JPEGImportQuality", "100", TuneScope.User, TuneEffect.SignOut)]
    [InlineData("no-device-companion-apps", "PreventDeviceMetadataFromNetwork", "1", TuneScope.Machine, TuneEffect.Now)]
    [InlineData("fast-startup-off", "HiberbootEnabled", "0", TuneScope.Machine, TuneEffect.Restart)]
    public void TheNewSingleValueItemsWriteWhatTheyPromise(string id, string name, string value, TuneScope scope, TuneEffect takes)
    {
        var item = TuneCatalog.Load().Single(x => x.Id == id);
        var target = Assert.Single(item.Targets);
        Assert.Equal(name, target.Name); Assert.Equal(value, target.Value);
        Assert.Equal(scope, item.Scope); Assert.Equal(takes, item.Takes);
        Assert.Equal(TuneKind.Dword, target.Kind);
    }

    [Fact]
    public void TheGameBarItemTurnsOffThePerUserSwitchesAndLeavesQuietsPolicyAlone()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "no-gamebar-popup");
        Assert.Equal(TuneScope.User, item.Scope);
        Assert.Equal(["UseNexusForGameBarEnabled", "ShowStartupPanel", "AppCaptureEnabled", "GameDVR_Enabled"], item.Targets.Select(x => x.Name).ToArray());
        Assert.All(item.Targets, x => { Assert.Equal("0", x.Value); Assert.Equal("1", x.Normal); });
    }

    [Fact]
    public void FastStartupOffAsksFirstBecauseBootCanBeSlower()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "fast-startup-off");
        Assert.Equal(TuneRisk.Careful, item.Risk);
        Assert.Equal(TuneGroup.Comfort, item.Group);
    }

    [Fact]
    public void TheNewStartItemNeedsWindows11AndLeavesTheUntouchedSettingsToBeDeleted()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "clean-start");
        Assert.Equal(22000, item.MinBuild);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 19045 }, [item]).Entries);
        // ShowRecentList and ShowFrequentList have no known Windows default, so putting back without a record removes them.
        Assert.All(item.Targets.Where(x => x.Name.StartsWith("Show", StringComparison.Ordinal)), x => Assert.Null(x.Normal));
    }

    [Fact]
    public void TheSetupNagsItemCreatesItsMissingKeyAndRemovesTheValueAgain()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "no-setup-nags");
        var pc = new FakeTunePc();
        var changer = new LocalTuneChanger(pc, pc, [item]);

        var before = changer.Change(new(item.Id, true)).Before!;
        Assert.True(Assert.Single(TuneScan.Run(pc, [item]).Entries).Applied);

        Assert.True(changer.Change(new(item.Id, false, before)).Ok);
        Assert.Null(pc.Read(TuneScope.User, @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled"));
    }

    [Fact]
    public void SearchFindsATweakByTheRegistryKeyTheValueOrWhatItDoes()
    {
        var catalog = TuneCatalog.Load();
        var entries = TuneScan.Run(new FakeTunePc(), catalog).Entries;
        IEnumerable<string> Find(params string[] words) => entries.Where(x => TuneSearch.Matches(x, words)).Select(x => x.Id);

        Assert.Contains("suggestions", Find("ContentDeliveryManager"));
        Assert.Contains("classic-menu", Find("CLSID"));
        Assert.Contains("memory-integrity", Find("DeviceGuard"));
        Assert.Contains("memory-integrity", Find("HVCI"));
        Assert.Contains("fast-startup-off", Find("Hiberboot"));
        // The effect text is searched too, and every word has to match somewhere.
        Assert.Contains("sticky-keys-prompt", Find("accessibility", "Flags"));
        Assert.DoesNotContain("sticky-keys-prompt", Find("accessibility", "Hiberboot"));
        // Words are matched one by one, so a made-up word is used here: "nothing-called-this" is three ordinary words that the descriptions really do contain.
        Assert.Empty(Find("nothingcalledthis"));
        // A misspelling still finds it.
        Assert.Contains("fast-startup-off", Find("Hiberbot"));
        Assert.Equal(entries.Count, Find().Count());
    }

    [Theory]
    [InlineData(@"SYSTEM\CurrentControlSet\Services\WinDefend", "Start")]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Run", "Anything")]
    [InlineData(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell")]
    [InlineData(@"Control Panel\Mouse", "SomethingElse")]
    [InlineData(@"SOFTWARE\Policies\Microsoft\Windows Defender", "DisableAntiSpyware")]
    public void ValuesOutsideTheAllowedListAreRefused(string key, string name) =>
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(key, name))]));

    [Fact]
    public void AValueAllowedInOneRegistryIsRefusedInTheOther()
    {
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.Machine, Target())]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(@"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", "1", TuneKind.Dword, "0"))]));
    }

    [Fact]
    public void BadCatalogEntriesAreExplained()
    {
        Assert.Empty(TuneGuard.Validate([Item(TuneScope.User, Target())]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(value: "x", kind: TuneKind.Dword))]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(value: "-1", kind: TuneKind.Dword))]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(value: "5000000000", kind: TuneKind.Dword))]));
        // The "normal" value must not already count as changed, or turning the item off would do nothing.
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(value: "0", normal: "0"))]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(value: "4", normal: null, rule: TuneRule.ClearBits))]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target(kind: TuneKind.Other))]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User)]));
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, Target()), Item(TuneScope.User, Target())]));
        Assert.NotEmpty(TuneGuard.Validate([new TuneItem { Id = "Bad Id", Name = "n", Group = TuneGroup.Speed, Scope = TuneScope.User, Summary = "s", Effect = "e", Targets = [Target()] }]));
    }

    [Fact]
    public void OnlyTheKeyThisPageCreatesMayBeRemoved()
    {
        Assert.True(TuneGuard.AllowsRemoval(TuneScope.User, TuneGuard.ClassicMenuClsid));
        Assert.False(TuneGuard.AllowsRemoval(TuneScope.User, @"Software\Classes\CLSID"));
        Assert.False(TuneGuard.AllowsRemoval(TuneScope.Machine, TuneGuard.ClassicMenuClsid));
        Assert.False(TuneGuard.AllowsRemoval(TuneScope.User, @"Software\Microsoft"));
        var inside = new TuneTarget { Key = @"Control Panel\Mouse", Name = "MouseSpeed", Kind = TuneKind.String, Value = "0", RemoveKey = TuneGuard.ClassicMenuClsid };
        Assert.NotEmpty(TuneGuard.Validate([Item(TuneScope.User, inside)]));
    }

    private static TuneItem Shipped(string id) => TuneCatalog.Load().Single(x => x.Id == id);

    [Fact]
    public void EveryItemFromBeforeTheThirteenthOfDecemberKeepsItsIdSoSavedHistoryStillMatches()
    {
        var catalog = TuneCatalog.Load();
        foreach (var id in new[]
        {
            "folder-discovery", "shutdown-apps", "quick-menus", "edge-background", "suggestions", "advertising-id", "web-search", "activity-history", "consumer-features", "classic-menu", "mouse-acceleration",
            "sticky-keys-prompt", "file-extensions", "taskbar-end-task", "long-paths", "memory-integrity", "last-active-click", "explorer-this-pc", "detailed-file-transfer", "no-gamebar-popup", "wallpaper-quality",
            "no-setup-nags", "clean-start", "no-device-companion-apps", "fast-startup-off", "startup-delay-off", "search-clean", "no-workplace-join", "edge-clean", "no-onedrive-backup-nag", "no-typing-profile",
            "no-language-list", "hide-explorer-gallery", "explorer-compact-view", "alt-tab-windows-only", "no-aero-shake", "no-f1-help", "verbose-status"
        })
            Assert.Contains(catalog, x => x.Id == id);
        Assert.Single(Shipped("no-device-companion-apps").Targets);
    }

    [Fact]
    public void TheCatalogHasTwelveSpeedThirtyOneCleanerAndFortyComfortItems()
    {
        var catalog = TuneCatalog.Load();
        Assert.Equal(12, catalog.Count(x => x.Group == TuneGroup.Speed));
        Assert.Equal(31, catalog.Count(x => x.Group == TuneGroup.Cleaner));
        Assert.Equal(40, catalog.Count(x => x.Group == TuneGroup.Comfort));
    }

    [Fact]
    public void TheClassicMenuSetsAndRemovesBothNewMenuEntries()
    {
        var item = Shipped("classic-menu");
        Assert.Equal([TuneGuard.ClassicMenuClsid + @"\InprocServer32", TuneGuard.ClassicMenuClsid2 + @"\InprocServer32"], item.Targets.Select(x => x.Key).ToArray());
        Assert.Equal([TuneGuard.ClassicMenuClsid, TuneGuard.ClassicMenuClsid2], item.Targets.Select(x => x.RemoveKey).ToArray());
        Assert.True(TuneGuard.AllowsRemoval(TuneScope.User, TuneGuard.ClassicMenuClsid2));
        Assert.False(TuneGuard.AllowsRemoval(TuneScope.Machine, TuneGuard.ClassicMenuClsid2));
        var pc = new FakeTunePc();
        var changer = new LocalTuneChanger(pc, pc, [item]);

        var before = changer.Change(new(item.Id, true)).Before!;
        Assert.All(item.Targets, x => Assert.Equal("", pc.Read(TuneScope.User, x.Key, "")!.Text));

        Assert.True(changer.Change(new(item.Id, false, before)).Ok);
        Assert.All(item.Targets, x => Assert.Null(pc.Read(TuneScope.User, x.Key, "")));
        Assert.Contains($"remove {TuneGuard.ClassicMenuClsid}", pc.Writes);
        Assert.Contains($"remove {TuneGuard.ClassicMenuClsid2}", pc.Writes);
        Assert.Contains("Winhance", item.Sources);
    }

    [Fact]
    public void TheAccessibilityShortcutItemClearsTheShortcutBitInAllFiveFlagsAndSwitchesOffNarratorsWinEnter()
    {
        var item = Shipped("sticky-keys-prompt");
        const string keys = @"Control Panel\Accessibility\";
        string[] flagKeys = [keys + "StickyKeys", keys + "ToggleKeys", keys + "Keyboard Response", keys + "MouseKeys", keys + "HighContrast"];
        Assert.Equal(flagKeys, item.Targets.Take(5).Select(x => x.Key).ToArray());
        Assert.All(item.Targets.Take(5), x => { Assert.Equal("Flags", x.Name); Assert.Equal(TuneRule.ClearBits, x.Rule); Assert.Equal("4", x.Value); });
        var narrator = item.Targets[5];
        Assert.Equal((@"Software\Microsoft\Narrator\NoRoam", "WinEnterLaunchEnabled", "0", "1"), (narrator.Key, narrator.Name, narrator.Value, narrator.Normal));

        var pc = new FakeTunePc();
        string[] normal = ["510", "62", "126", "62", "126"];
        for (var i = 0; i < 5; i++) pc.Has(TuneScope.User, flagKeys[i], "Flags", normal[i], TuneKind.String);
        pc.Has(TuneScope.User, narrator.Key, narrator.Name, "1");
        var changer = new LocalTuneChanger(pc, pc, [item]);

        var outcome = changer.Change(new(item.Id, true));
        Assert.True(outcome.Ok);
        string[] cleared = ["506", "58", "122", "58", "122"];
        for (var i = 0; i < 5; i++) Assert.Equal(cleared[i], pc.Read(TuneScope.User, flagKeys[i], "Flags")!.Text);
        Assert.Equal("0", pc.Read(TuneScope.User, narrator.Key, narrator.Name)!.Text);

        Assert.True(changer.Change(new(item.Id, false, outcome.Before)).Ok);
        for (var i = 0; i < 5; i++) Assert.Equal(normal[i], pc.Read(TuneScope.User, flagKeys[i], "Flags")!.Text);
        Assert.Equal("1", pc.Read(TuneScope.User, narrator.Key, narrator.Name)!.Text);
    }

    [Fact]
    public void EdgeCleanAlsoHidesSponsoredShortcutsAndRewardsPromptsAndLeavesQuietsEdgeValuesAlone()
    {
        var item = Shipped("edge-clean");
        Assert.Contains(item.Targets, x => x.Name == "NewTabPageHideDefaultTopSites" && x.Value == "1");
        Assert.Contains(item.Targets, x => x.Name == "ShowMicrosoftRewards" && x.Value == "0");
        Assert.All(item.Targets, x => Assert.False(BackgroundGuard.IsAllowedPolicy(x.Key, x.Name), x.Name));
        Assert.Equal(TuneRisk.Careful, item.Risk);
    }

    [Theory]
    [InlineData("no-clipboard-cloud-sync")]
    [InlineData("no-app-archiving")]
    [InlineData("no-wu-driver-overwrites")]
    [InlineData("no-auto-restart-signon")]
    [InlineData("no-lock-screen")]
    [InlineData("clear-sign-in-background")]
    public void PolicyItemsThatHomeIgnoresAreLockedThereAndEditableOnPro(string id)
    {
        var catalog = TuneCatalog.Load();
        Assert.True(Shipped(id).NeedsPro);
        var home = TuneScan.Find(new FakeTunePc { Edition = "Core" }, catalog, id)!;
        Assert.NotNull(home.Lock);
        Assert.False(home.CanChange);
        var pro = TuneScan.Find(new FakeTunePc { Edition = "Professional" }, catalog, id)!;
        Assert.Null(pro.Lock);
        Assert.True(pro.CanChange);
    }

    [Theory]
    [InlineData("explorer-prelaunch-off")]
    [InlineData("no-search-store-suggestions")]
    [InlineData("no-share-app-suggestions")]
    public void SettingsThatCameWith26H2AlsoReachTheOlderBranchesInTheirOwnUpdate(string id)
    {
        var item = Shipped(id);
        Assert.Equal(26300, item.MinBuild);
        Assert.Equal([(26100, 9445), (26200, 9445)], item.AlsoOn.Select(x => (x.Build, x.Revision)).ToArray());
        var catalog = TuneCatalog.Load();
        bool On(int build, int revision) => TuneScan.Find(new FakeTunePc { Build = build, Revision = revision }, catalog, id) is not null;

        Assert.True(On(26300, 0));
        Assert.True(On(26300, 9999));
        Assert.True(On(26100, 9445));
        Assert.True(On(26100, 9999));
        Assert.True(On(26200, 9445));
        Assert.False(On(26100, 9444));
        Assert.False(On(26200, 9444));
        Assert.False(On(26250, 9999));
        Assert.False(On(22631, 9999));
    }

    [Fact]
    public void TheBatteryPercentageIsOnlyOfferedFrom26100Dot7019()
    {
        var item = Shipped("taskbar-battery-percent");
        Assert.Equal((26100, 7019), (item.MinBuild, item.MinRevision));
        var catalog = TuneCatalog.Load();
        bool On(int build, int revision) => TuneScan.Find(new FakeTunePc { Build = build, Revision = revision }, catalog, "taskbar-battery-percent") is not null;

        Assert.True(On(26100, 7019));
        Assert.True(On(26100, 9999));
        Assert.True(On(26200, 0));
        Assert.True(On(26300, 0));
        Assert.False(On(26100, 7018));
        Assert.False(On(22631, 9999));
    }

    [Fact]
    public void TheItemsThatCanCostYouSomethingAskFirstAndSayWhatTheyCost()
    {
        var catalog = TuneCatalog.Load();
        foreach (var id in new[] { "power-throttling-off", "fth-off", "no-wpbt-bloatware", "no-driver-coinstallers", "no-wu-driver-overwrites", "utc-hardware-clock" })
            Assert.Equal(TuneRisk.Careful, catalog.Single(x => x.Id == id).Risk);
        Assert.Contains("battery", Shipped("power-throttling-off").Effect);
        Assert.Contains("crash", Shipped("fth-off").Effect);
        Assert.Contains("dual-boot", Shipped("utc-hardware-clock").Effect);
        Assert.Contains("Windows-only", Shipped("utc-hardware-clock").Effect);
    }

    [Fact]
    public void TheSettingsThatWereLookedAtInDecemberAndRejectedAreNotOffered()
    {
        // docs/tune-research.md says why for each.
        var targets = TuneCatalog.Load().SelectMany(x => x.Targets).ToList();
        var names = targets.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var left in new[]
        {
            "DisableSpotlightCollectionOnDesktop", "WalletDonationEnabled", "WebWidgetAllowed", "HasAccepted", "Start_ShowClassicMode", "HideSCAMeetNow",
            "WakeUp", "EnableFirstLogonAnimation", "AutoDownload"
        })
            Assert.DoesNotContain(left, names);
        Assert.DoesNotContain(targets, x => x.Key.Contains("DelegateFolders", StringComparison.OrdinalIgnoreCase) || x.Key.Contains("ContextMenuHandlers", StringComparison.OrdinalIgnoreCase));
        Assert.False(TuneGuard.AllowsValue(TuneScope.Machine, @"SOFTWARE\Policies\Microsoft\Edge", "WalletDonationEnabled"));
        Assert.False(TuneGuard.AllowsValue(TuneScope.Machine, @"SOFTWARE\Policies\Microsoft\Edge", "WebWidgetAllowed"));
    }

    [Fact]
    public void UserScopeItemsNeverTargetReadOnlyPolicyKeysAndRecycleDeleteUsesMachineScope()
    {
        foreach (var item in TuneCatalog.Load().Where(x => x.Scope == TuneScope.User))
            foreach (var target in item.Targets)
                Assert.DoesNotContain("Policies", target.Key.Split('\\'), StringComparer.OrdinalIgnoreCase);

        var recycle = Shipped("confirm-recycle-delete");
        Assert.Equal(TuneScope.Machine, recycle.Scope);
        var t = Assert.Single(recycle.Targets);
        Assert.Equal(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", t.Key);
        Assert.Equal("ConfirmFileDelete", t.Name);
        Assert.Equal("1", t.Value);
        Assert.False(TuneGuard.AllowsValue(TuneScope.User, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "ConfirmFileDelete"));
        Assert.Contains(TuneGuard.Validate([Item(TuneScope.User, Target(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "ConfirmFileDelete", "1", TuneKind.Dword, null))]),
            x => x.Contains("Policies", StringComparison.OrdinalIgnoreCase));
    }

    private const string Minimal = """{"items":[{"id":"x","name":"X","group":"comfort","scope":"user","summary":"s","effect":"e","targets":[{"key":"Control Panel\\Mouse","name":"MouseSpeed","kind":"string","value":"0","normal":"1"}]}]}""";

    [Fact]
    public void AMisspelledRuleInTheCatalogIsRefusedNotIgnored()
    {
        Assert.Single(TuneCatalog.Parse(Minimal));
        // "needsPr" would silently become "no edition rule" and "removeKeys" would silently leave a key behind; the loader must refuse them.
        Assert.Throws<JsonException>(() => TuneCatalog.Parse(Minimal.Replace("\"scope\":\"user\"", "\"scope\":\"user\",\"needsPr\":true")));
        Assert.Throws<JsonException>(() => TuneCatalog.Parse(Minimal.Replace("\"normal\":\"1\"", "\"normal\":\"1\",\"removeKeys\":\"x\"")));
    }

    [Fact]
    public void FileExplorerIsStartedByItsFullPathUnderTheWindowsFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = ExplorerShell.ExplorerPath;
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), path);
        // Whether this test run is elevated is not known; only that the question can be answered.
        _ = ExplorerShell.IsElevated();
    }
}

public sealed class TuneRuleTests
{
    private static TuneTarget Target(TuneRule rule, string value, TuneKind kind = TuneKind.String, string? normal = null) => new() { Key = "k", Name = "n", Kind = kind, Rule = rule, Value = value, Normal = normal };
    private static TuneValue Text(string text) => new(TuneKind.String, text);

    [Fact]
    public void ExactlyComparesNumbersAsNumbersAndTextWithoutCase()
    {
        Assert.True(TuneRules.IsApplied(Target(TuneRule.Exactly, "0"), Text("0")));
        Assert.True(TuneRules.IsApplied(Target(TuneRule.Exactly, "0"), new(TuneKind.Dword, "0")));
        Assert.True(TuneRules.IsApplied(Target(TuneRule.Exactly, "NotSpecified"), Text("notspecified")));
        Assert.False(TuneRules.IsApplied(Target(TuneRule.Exactly, "0"), Text("1")));
        Assert.False(TuneRules.IsApplied(Target(TuneRule.Exactly, "0"), null));
        Assert.True(TuneRules.IsApplied(Target(TuneRule.Exactly, ""), Text("")));
    }

    [Fact]
    public void AtMostAcceptsAnythingAlreadyAsLowAndNeverAnAbsentOrUnreadableValue()
    {
        var rule = Target(TuneRule.AtMost, "5000");
        Assert.True(TuneRules.IsApplied(rule, Text("5000")));
        Assert.True(TuneRules.IsApplied(rule, Text("2000")));
        Assert.False(TuneRules.IsApplied(rule, Text("20000")));
        Assert.False(TuneRules.IsApplied(rule, Text("soon")));
        Assert.False(TuneRules.IsApplied(rule, null));
        Assert.False(TuneRules.IsApplied(rule, new(TuneKind.Other, "")));
    }

    [Fact]
    public void ClearBitsLooksOnlyAtItsOwnBitsAndKeepsTheRest()
    {
        var rule = Target(TuneRule.ClearBits, "4", normal: "510");
        Assert.False(TuneRules.IsApplied(rule, Text("510")));
        Assert.True(TuneRules.IsApplied(rule, Text("506")));
        Assert.True(TuneRules.IsApplied(rule, Text("26")));
        Assert.Equal("506", TuneRules.Wanted(rule, Text("510")));
        Assert.Equal("58", TuneRules.Wanted(rule, Text("62")));
        // Nothing there yet: start from what Windows normally has.
        Assert.Equal("506", TuneRules.Wanted(rule, null));
    }
}

public sealed class TuneScanTests
{
    private static TuneTarget Mouse(string value = "0", string? normal = "1") => new() { Key = @"Control Panel\Mouse", Name = "MouseSpeed", Kind = TuneKind.String, Value = value, Normal = normal };
    private static TuneTarget Threshold() => new() { Key = @"Control Panel\Mouse", Name = "MouseThreshold1", Kind = TuneKind.String, Value = "0", Normal = "6" };
    private static TuneItem Item(string id, params TuneTarget[] targets) => new() { Id = id, Name = id, Group = TuneGroup.Comfort, Scope = TuneScope.User, Summary = "s", Effect = "e", Targets = targets };
    private const string Key = @"Control Panel\Mouse";

    [Fact]
    public void AnItemIsAppliedPartlyAppliedOrNot()
    {
        var item = Item("mouse", Mouse(), Threshold());
        var pc = new FakeTunePc().Has(TuneScope.User, Key, "MouseSpeed", "1", TuneKind.String).Has(TuneScope.User, Key, "MouseThreshold1", "6", TuneKind.String);
        Assert.False(Assert.Single(TuneScan.Run(pc, [item]).Entries).Applied);

        pc.Has(TuneScope.User, Key, "MouseSpeed", "0", TuneKind.String);
        var partly = Assert.Single(TuneScan.Run(pc, [item]).Entries);
        Assert.True(partly.Partly); Assert.False(partly.Applied);

        pc.Has(TuneScope.User, Key, "MouseThreshold1", "0", TuneKind.String);
        var all = Assert.Single(TuneScan.Run(pc, [item]).Entries);
        Assert.True(all.Applied); Assert.False(all.Partly);
    }

    [Fact]
    public void AnItemForANewerWindowsIsLeftOutAndCounted()
    {
        var item = new TuneItem { Id = "new", Name = "n", Group = TuneGroup.Comfort, Scope = TuneScope.User, Summary = "s", Effect = "e", MinBuild = 22621, Targets = [Mouse()] };
        var result = TuneScan.Run(new FakeTunePc { Build = 19045 }, [item]);
        Assert.Empty(result.Entries); Assert.Equal(1, result.NotOnThisPc);
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 22621 }, [item]).Entries);
    }

    [Fact]
    public void AnItemThatCameInALaterUpdateOfTheSameBuildIsLeftOutUntilThen()
    {
        var item = new TuneItem { Id = "late", Name = "n", Group = TuneGroup.Cleaner, Scope = TuneScope.User, Summary = "s", Effect = "e", MinBuild = 26300, MinRevision = 8697, Targets = [Mouse()] };
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26300, Revision = 8696 }, [item]).Entries);
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26300, Revision = 8697 }, [item]).Entries);
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26300, Revision = 9818 }, [item]).Entries);
        // A newer build has it whatever its update number is.
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26400, Revision = 1 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26200, Revision = 9999 }, [item]).Entries);
    }

    [Fact]
    public void TheWebSearchSwitchIsTheOneWindowsSettingsShowsAndNeedsTheBuildThatHasIt()
    {
        var item = TuneCatalog.Load().Single(x => x.Id == "web-search");
        var target = Assert.Single(item.Targets);
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\SearchSettings", target.Key);
        Assert.Equal("IsWebSuggestionsEnabled", target.Name);
        Assert.Equal("0", target.Value);
        Assert.Equal(TuneScope.User, item.Scope);

        var pc = new FakeTunePc { Build = 26300, Revision = 9818 };
        Assert.False(Assert.Single(TuneScan.Run(pc, [item]).Entries).Applied);
        pc.Has(TuneScope.User, target.Key, target.Name, "0");
        Assert.True(Assert.Single(TuneScan.Run(pc, [item]).Entries).Applied);
        // 24H2 and 25H2 got the switch in their own update, 9278, and not before it.
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26100, Revision = 9278 }, [item]).Entries);
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26200, Revision = 9500 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26100, Revision = 9277 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26200, Revision = 9277 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26300, Revision = 8696 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 22631, Revision = 9999 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 19045, Revision = 9999 }, [item]).Entries);
    }

    [Fact]
    public void AnItemCanNameTheOtherBuildsThatGotItEarlier()
    {
        var item = new TuneItem
        {
            Id = "branchy", Name = "n", Group = TuneGroup.Cleaner, Scope = TuneScope.User, Summary = "s", Effect = "e", MinBuild = 26300, MinRevision = 100,
            AlsoOn = [new() { Build = 26100, Revision = 50 }], Targets = [Mouse()]
        };
        Assert.Single(TuneScan.Run(new FakeTunePc { Build = 26100, Revision = 50 }, [item]).Entries);
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26100, Revision = 49 }, [item]).Entries);
        // A branch matches its own build only: 26200 never got 26100's update.
        Assert.Empty(TuneScan.Run(new FakeTunePc { Build = 26200, Revision = 60 }, [item]).Entries);
        Assert.Empty(TuneGuard.Validate([item]));
        Assert.NotEmpty(TuneGuard.Validate([new TuneItem { Id = "bad", Name = "n", Group = TuneGroup.Cleaner, Scope = TuneScope.User, Summary = "s", Effect = "e", AlsoOn = [new() { Build = 0 }], Targets = [Mouse()] }]));
    }

    [Fact]
    public void WindowsHomeIsToldItsSettingIsIgnored()
    {
        var item = new TuneItem { Id = "pro", Name = "n", Group = TuneGroup.Cleaner, Scope = TuneScope.User, NeedsPro = true, Summary = "s", Effect = "e", Targets = [Mouse()] };
        var home = Assert.Single(TuneScan.Run(new FakeTunePc { Edition = "Core" }, [item]).Entries);
        Assert.Contains("Home", home.Lock); Assert.False(home.CanChange);
        Assert.True(Assert.Single(TuneScan.Run(new FakeTunePc { Edition = "Professional" }, [item]).Entries).CanChange);
    }

    [Fact]
    public void ValueOfAnUnexpectedTypeIsLeftAlone()
    {
        var pc = new FakeTunePc().Has(TuneScope.User, Key, "MouseSpeed", "", TuneKind.Other);
        var entry = Assert.Single(TuneScan.Run(pc, [Item("mouse", Mouse())]).Entries);
        Assert.NotNull(entry.Lock); Assert.False(entry.CanChange);
    }

    [Fact]
    public void OneValueOfAnUnexpectedTypeLocksTheWholeItemEvenWhenTheRestIsAlreadyApplied()
    {
        var pc = new FakeTunePc().Has(TuneScope.User, Key, "MouseSpeed", "0", TuneKind.String).Has(TuneScope.User, Key, "MouseThreshold1", "", TuneKind.Other);
        var entry = Assert.Single(TuneScan.Run(pc, [Item("mouse", Mouse(), Threshold())]).Entries);
        Assert.True(entry.Partly); Assert.True(entry.HoldsOtherKind);
        Assert.NotNull(entry.Lock); Assert.False(entry.CanChange);
    }
}

public sealed class TuneChangeTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-tune-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private const string Mouse = @"Control Panel\Mouse";
    private const string Flags = @"Control Panel\Accessibility\StickyKeys";
    private const string Clsid = TuneGuard.ClassicMenuClsid;

    private static TuneItem Item(TuneScope scope = TuneScope.User, params TuneTarget[] targets) => new() { Id = "item", Name = "The item", Group = TuneGroup.Comfort, Scope = scope, Takes = TuneEffect.SignOut, Summary = "s", Effect = "e", Targets = targets };
    private static TuneTarget Speed() => new() { Key = Mouse, Name = "MouseSpeed", Kind = TuneKind.String, Value = "0", Normal = "1" };
    private static TuneTarget Threshold() => new() { Key = Mouse, Name = "MouseThreshold1", Kind = TuneKind.String, Value = "0", Normal = "6" };
    private static TuneTarget Sticky() => new() { Key = Flags, Name = "Flags", Kind = TuneKind.String, Rule = TuneRule.ClearBits, Value = "4", Normal = "510" };
    private static TuneTarget Classic() => new() { Key = Clsid + @"\InprocServer32", Name = "", Kind = TuneKind.String, Value = "", RemoveKey = Clsid };
    private static LocalTuneChanger Changer(FakeTunePc pc, TuneItem item, TuneScope? only = null) => new(pc, pc, [item], only);
    private static FakeTunePc Pc() => new FakeTunePc().Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String).Has(TuneScope.User, Mouse, "MouseThreshold1", "6", TuneKind.String);
    private static string Text(FakeTunePc pc, string key, string name, TuneScope scope = TuneScope.User) => pc.Read(scope, key, name)?.Text ?? "<not set>";

    [Fact]
    public void ApplyingWritesTheValuesAndSavesHowTheyWere()
    {
        var pc = Pc(); var item = Item(TuneScope.User, Speed(), Threshold());
        var outcome = Changer(pc, item).Change(new("item", true));

        Assert.True(outcome.Ok);
        Assert.Equal("0", Text(pc, Mouse, "MouseSpeed")); Assert.Equal("0", Text(pc, Mouse, "MouseThreshold1"));
        Assert.Equal("1", outcome.Before!.Single(x => x.Name == "MouseSpeed").Text);
        Assert.All(outcome.Before!, x => { Assert.True(x.WasSet); Assert.False(x.WasApplied); });
        Assert.Contains("sign in", outcome.Note);
    }

    [Fact]
    public void OnlyWhatIsNotAlreadyAppliedIsWritten()
    {
        var pc = Pc().Has(TuneScope.User, Mouse, "MouseSpeed", "0", TuneKind.String);
        var outcome = Changer(pc, Item(TuneScope.User, Speed(), Threshold())).Change(new("item", true));

        Assert.True(outcome.Ok);
        Assert.Equal(["set MouseThreshold1 0"], pc.Writes);
        Assert.True(outcome.Before!.Single(x => x.Name == "MouseSpeed").WasApplied);
    }

    [Fact]
    public void ApplyingTwiceDoesTheSameAsOnce()
    {
        var pc = Pc(); var changer = Changer(pc, Item(TuneScope.User, Speed()));
        changer.Change(new("item", true));
        pc.Writes.Clear();

        var again = changer.Change(new("item", true));
        Assert.True(again.Ok); Assert.Empty(pc.Writes); Assert.Null(again.Before);
    }

    [Fact]
    public void PuttingBackRestoresExactlyWhatWasSaved()
    {
        var pc = Pc().Has(TuneScope.User, Mouse, "MouseSpeed", "2", TuneKind.String);
        var changer = Changer(pc, Item(TuneScope.User, Speed(), Threshold()));
        var before = changer.Change(new("item", true)).Before!;

        var outcome = changer.Change(new("item", false, before));

        Assert.True(outcome.Ok);
        Assert.Equal("2", Text(pc, Mouse, "MouseSpeed")); Assert.Equal("6", Text(pc, Mouse, "MouseThreshold1"));
    }

    [Fact]
    public void AValueThatWasNotThereIsRemovedAgainNotGuessed()
    {
        var pc = new FakeTunePc();
        var item = Item(TuneScope.User, new TuneTarget { Key = Mouse, Name = "MouseSpeed", Kind = TuneKind.String, Value = "0", Normal = "1" });
        var changer = Changer(pc, item);
        var before = changer.Change(new("item", true)).Before!;
        Assert.False(Assert.Single(before).WasSet);

        Assert.True(changer.Change(new("item", false, before)).Ok);
        Assert.Equal("<not set>", Text(pc, Mouse, "MouseSpeed"));
    }

    [Fact]
    public void WithoutASavedRecordTheNormalValueIsUsedOrTheValueRemoved()
    {
        var pc = Pc().Has(TuneScope.User, Mouse, "MouseSpeed", "0", TuneKind.String).Has(TuneScope.User, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", "1");
        var item = Item(TuneScope.User, Speed(), new TuneTarget { Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", Name = "TaskbarEndTask", Value = "1" });

        Assert.True(Changer(pc, item).Change(new("item", false)).Ok);
        Assert.Equal("1", Text(pc, Mouse, "MouseSpeed"));
        Assert.Equal("<not set>", Text(pc, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask"));
    }

    [Fact]
    public void ASettingThatAlreadyHadTheTweakedValueBeforeIsLeftAsItWasWhenPuttingBack()
    {
        var pc = Pc().Has(TuneScope.User, Mouse, "MouseSpeed", "0", TuneKind.String);
        var changer = Changer(pc, Item(TuneScope.User, Speed(), Threshold()));
        var before = changer.Change(new("item", true)).Before!;

        Assert.True(changer.Change(new("item", false, before)).Ok);
        Assert.Equal("0", Text(pc, Mouse, "MouseSpeed"));
        Assert.Equal("6", Text(pc, Mouse, "MouseThreshold1"));
    }

    [Fact]
    public void ClearingABitKeepsEveryOtherBitAndPuttingBackRestoresTheWholeNumber()
    {
        var pc = new FakeTunePc().Has(TuneScope.User, Flags, "Flags", "62", TuneKind.String);
        var changer = Changer(pc, Item(TuneScope.User, Sticky()));
        var before = changer.Change(new("item", true)).Before!;
        Assert.Equal("58", Text(pc, Flags, "Flags"));

        Assert.True(changer.Change(new("item", false, before)).Ok);
        Assert.Equal("62", Text(pc, Flags, "Flags"));
    }

    [Fact]
    public void TheClassicMenuKeyIsCreatedAndThenRemovedEntirely()
    {
        var pc = new FakeTunePc();
        var changer = Changer(pc, Item(TuneScope.User, Classic()));
        var before = changer.Change(new("item", true)).Before!;
        Assert.Equal("", pc.Read(TuneScope.User, Clsid + @"\InprocServer32", "")!.Text);

        Assert.True(changer.Change(new("item", false, before)).Ok);
        Assert.Null(pc.Read(TuneScope.User, Clsid + @"\InprocServer32", ""));
        Assert.Contains($"remove {Clsid}", pc.Writes);
    }

    [Fact]
    public void AFailureHalfWayThroughPutsEverythingBack()
    {
        var pc = Pc();
        pc.FailOnWrite = 2;
        var outcome = Changer(pc, Item(TuneScope.User, Speed(), Threshold())).Change(new("item", true));

        Assert.False(outcome.Ok); Assert.Equal("the write failed", outcome.Error);
        Assert.Equal("1", Text(pc, Mouse, "MouseSpeed")); Assert.Equal("6", Text(pc, Mouse, "MouseThreshold1"));
    }

    [Fact]
    public void AChangeWindowsDoesNotAcceptIsUndoneAndReported()
    {
        var pc = Pc();
        pc.IgnoreWrites = true;
        var outcome = Changer(pc, Item(TuneScope.User, Speed())).Change(new("item", true));
        Assert.False(outcome.Ok); Assert.Equal("Windows did not accept the change.", outcome.Error);
    }

    [Fact]
    public void WithoutPermissionNothingIsWrittenAndTheDenialIsPassedOn()
    {
        var pc = Pc();
        pc.DenyWrites = true;
        Assert.Throws<UnauthorizedAccessException>(() => Changer(pc, Item(TuneScope.User, Speed())).Change(new("item", true)));
        Assert.Empty(pc.Writes); Assert.Equal("1", Text(pc, Mouse, "MouseSpeed"));
    }

    [Fact]
    public void AValueOfAnUnexpectedTypeIsNeverOverwritten()
    {
        var pc = new FakeTunePc().Has(TuneScope.User, Mouse, "MouseSpeed", "", TuneKind.Other);
        var outcome = Changer(pc, Item(TuneScope.User, Speed())).Change(new("item", true));
        Assert.False(outcome.Ok); Assert.Empty(pc.Writes);
    }

    [Fact]
    public void TheRestOfAPartlyAppliedItemIsNotWrittenWhenOneValueIsOfAnUnexpectedType()
    {
        // MouseSpeed already has the tweaked value; MouseThreshold1 is binary, set by some other tool. Neither direction may touch it.
        var pc = new FakeTunePc().Has(TuneScope.User, Mouse, "MouseSpeed", "0", TuneKind.String).Has(TuneScope.User, Mouse, "MouseThreshold1", "", TuneKind.Other);
        var changer = Changer(pc, Item(TuneScope.User, Speed(), Threshold()));

        var applied = changer.Change(new("item", true));
        Assert.False(applied.Ok); Assert.Contains("kind of value", applied.Error); Assert.Empty(pc.Writes);

        var back = changer.Change(new("item", false, [new(Mouse, "MouseSpeed", true, TuneKind.String, "1", false), new(Mouse, "MouseThreshold1", true, TuneKind.Other, "", false)]));
        Assert.False(back.Ok); Assert.Empty(pc.Writes);
        Assert.Equal(TuneKind.Other, pc.Read(TuneScope.User, Mouse, "MouseThreshold1")!.Kind);
    }

    [Fact]
    public void ASavedNumberThatIsNotANumberIsNotWritten()
    {
        const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        var pc = new FakeTunePc().Has(TuneScope.User, Advanced, "HideFileExt", "1");
        var changer = Changer(pc, Item(TuneScope.User, new TuneTarget { Key = Advanced, Name = "HideFileExt", Value = "0", Normal = "1" }));
        Assert.True(changer.Change(new("item", true)).Ok);
        pc.Writes.Clear();

        var back = changer.Change(new("item", false, [new(Advanced, "HideFileExt", true, TuneKind.Dword, "not a number", false)]));

        Assert.False(back.Ok); Assert.Contains("number", back.Error);
        Assert.Empty(pc.Writes);
        Assert.Equal("0", pc.Read(TuneScope.User, Advanced, "HideFileExt")!.Text);
    }

    [Fact]
    public void TheAdministratorHelperRefusesAnythingButMachineSettings()
    {
        var pc = Pc();
        var outcome = Changer(pc, Item(TuneScope.User, Speed()), only: TuneScope.Machine).Change(new("item", true));
        Assert.False(outcome.Ok); Assert.Empty(pc.Writes);
    }

    [Fact]
    public void AnUnknownItemIsRefused() =>
        Assert.False(Changer(Pc(), Item(TuneScope.User, Speed())).Change(new("not-in-the-catalog", true)).Ok);

    // ---- Manager ----

    private sealed class Counter : ITuneChanger
    {
        public int Calls; public Func<TuneRequest, TuneOutcome> Run = _ => new(true);
        public TuneOutcome Change(TuneRequest request) { Calls++; return Run(request); }
    }

    private static TuneEntry Entry(FakeTunePc pc, TuneItem item) => Assert.Single(TuneScan.Run(pc, [item]).Entries);

    [Fact]
    public async Task AUserSettingNeverAsksForPermissionAndIsRemembered()
    {
        var pc = Pc(); var item = Item(TuneScope.User, Speed());
        var unlocks = 0; var helper = new Counter();
        var manager = new TuneManager(Changer(pc, item), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));

        Assert.True((await manager.SetAsync(Entry(pc, item), true)).Ok);

        Assert.Equal(0, unlocks); Assert.Equal(0, helper.Calls);
        Assert.Equal("The item", Assert.Single(manager.History.All()).Name);
    }

    [Fact]
    public async Task AUserSettingThatIsDeniedIsNeverHandedToTheAdministratorHelper()
    {
        var pc = Pc(); var item = Item(TuneScope.User, Speed());
        pc.DenyWrites = true;
        var unlocks = 0; var helper = new Counter();
        var manager = new TuneManager(Changer(pc, item), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));

        Assert.False((await manager.SetAsync(Entry(pc, item), true)).Ok);

        Assert.Equal(0, unlocks); Assert.Equal(0, helper.Calls); Assert.Empty(manager.History.All());
    }

    private static readonly TuneTarget Long = new() { Key = @"SYSTEM\CurrentControlSet\Control\FileSystem", Name = "LongPathsEnabled", Value = "1", Normal = "0" };

    [Fact]
    public async Task AMachineSettingThatNeedsRightsGetsOnePromptAndTheHelperDoesTheWork()
    {
        var item = Item(TuneScope.Machine, Long);
        var pc = new FakeTunePc().Has(TuneScope.Machine, Long.Key, "LongPathsEnabled", "0");
        pc.DenyWrites = true;
        var unlocks = 0;
        var helper = new Counter { Run = r => { pc.DenyWrites = false; try { return Changer(pc, item).Change(r); } finally { pc.DenyWrites = true; } } };
        var manager = new TuneManager(Changer(pc, item), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));

        Assert.True((await manager.SetAsync(Entry(pc, item), true)).Ok);

        Assert.Equal(1, unlocks); Assert.Equal(1, helper.Calls);
        Assert.Single(manager.History.All());
    }

    [Fact]
    public async Task ADeclinedPromptChangesNothingAndRemembersNothing()
    {
        var item = Item(TuneScope.Machine, Long);
        var pc = new FakeTunePc().Has(TuneScope.Machine, Long.Key, "LongPathsEnabled", "0");
        pc.DenyWrites = true;
        var manager = new TuneManager(Changer(pc, item), new Counter(), () => throw new OperationCanceledException(), new(folder));

        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.SetAsync(Entry(pc, item), true));
        Assert.Empty(pc.Writes); Assert.Empty(manager.History.All());
    }

    [Fact]
    public async Task ALockedEntryNeverReachesAnyChanger()
    {
        var item = new TuneItem { Id = "item", Name = "n", Group = TuneGroup.Cleaner, Scope = TuneScope.User, NeedsPro = true, Summary = "s", Effect = "e", Targets = [Speed()] };
        var pc = new FakeTunePc { Edition = "Core" };
        var user = new Counter(); var machine = new Counter();
        var manager = new TuneManager(user, machine, () => Task.CompletedTask, new(folder));

        Assert.False((await manager.SetAsync(Entry(pc, item), true)).Ok);
        Assert.Equal(0, user.Calls + machine.Calls);
    }

    [Fact]
    public async Task PuttingBackUsesTheRememberedValuesAndForgetsThem()
    {
        var pc = Pc().Has(TuneScope.User, Mouse, "MouseSpeed", "2", TuneKind.String); var item = Item(TuneScope.User, Speed());
        var manager = new TuneManager(Changer(pc, item), new Counter(), () => Task.CompletedTask, new(folder));
        await manager.SetAsync(Entry(pc, item), true);
        Assert.Equal("0", Text(pc, Mouse, "MouseSpeed"));

        Assert.True((await manager.SetAsync(Entry(pc, item), false)).Ok);

        Assert.Equal("2", Text(pc, Mouse, "MouseSpeed"));
        Assert.Empty(manager.History.All());
    }

    [Fact]
    public async Task RestoreAllBringsEverythingBackAndForgetsIt()
    {
        var pc = Pc(); var item = Item(TuneScope.User, Speed(), Threshold());
        var manager = new TuneManager(Changer(pc, item), new Counter(), () => Task.CompletedTask, new(folder));
        await manager.SetAsync(Entry(pc, item), true);

        var results = await manager.RestoreAllAsync(pc, [item]);

        Assert.True(Assert.Single(results).Outcome.Ok);
        Assert.Empty(manager.History.All());
        Assert.Equal("1", Text(pc, Mouse, "MouseSpeed")); Assert.Equal("6", Text(pc, Mouse, "MouseThreshold1"));
    }

    [Fact]
    public async Task ItemsThatAreGoneOrWerePutBackElsewhereAreDroppedFromTheHistory()
    {
        var pc = Pc();
        var history = new TuneHistory(folder);
        history.Add(new("gone", "Gone", DateTimeOffset.Now, [new(Mouse, "Nope", true, TuneKind.String, "1", false)]));
        history.Add(new("item", "Back", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", true, TuneKind.String, "1", false)]));
        var manager = new TuneManager(new Counter(), new Counter(), () => Task.CompletedTask, history);

        Assert.Empty(await manager.RestoreAllAsync(pc, [Item(TuneScope.User, Speed())]));
        Assert.Empty(history.All());
    }

    [Fact]
    public void TheHistorySurvivesRestartsAndABrokenFile()
    {
        new TuneHistory(folder).Add(new("a", "A", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", false, TuneKind.String, "", false)]));
        var back = Assert.Single(new TuneHistory(folder).All());
        Assert.Equal("A", back.Name); Assert.False(Assert.Single(back.Saved).WasSet);
        File.WriteAllText(Path.Combine(folder, "changed.json"), "{ not json");
        Assert.Empty(new TuneHistory(folder).All());
    }

    [Fact]
    public void ApplyingTheRestOfAnItemKeepsTheOriginalOfAPartAlreadyChanged()
    {
        var history = new TuneHistory(folder);
        history.Add(new("item", "I", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", true, TuneKind.String, "1", false)]));
        history.Add(new("item", "I", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", true, TuneKind.String, "0", true), new(Mouse, "MouseThreshold1", true, TuneKind.String, "6", false)]));

        var saved = history.Get("item")!.Saved;
        Assert.Equal("1", saved.Single(x => x.Name == "MouseSpeed").Text);
        Assert.Equal("6", saved.Single(x => x.Name == "MouseThreshold1").Text);
    }
}

public sealed class TuneHostTests
{
    private static TuneSession Session(List<TuneRequest> seen, bool admin = true, Func<TuneRequest, TuneOutcome>? answer = null) =>
        new(pipe => TuneHost.RunAsync([TuneHost.Command, pipe], new Recorder(seen, answer ?? (_ => new(true))), () => admin, TimeSpan.FromSeconds(20)));

    private sealed class Recorder(List<TuneRequest> seen, Func<TuneRequest, TuneOutcome> answer) : ITuneChanger
    {
        public TuneOutcome Change(TuneRequest request) { seen.Add(request); return answer(request); }
    }

    [Fact]
    public async Task TheHelperPassesAChangeToTheChangerAndReturnsWhatWasSaved()
    {
        var seen = new List<TuneRequest>();
        var saved = new TuneSaved(@"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", true, TuneKind.Dword, "0", false);
        using var session = Session(seen, answer: _ => new(true, null, "note", [saved]));
        await session.OpenAsync();

        var outcome = session.Change(new("long-paths", true));

        Assert.True(outcome.Ok); Assert.Equal("note", outcome.Note);
        Assert.Equal(saved, Assert.Single(outcome.Before!));
        Assert.Equal("long-paths", Assert.Single(seen).Id);
    }

    [Fact]
    public async Task SavedValuesTravelToTheHelperWhenPuttingBack()
    {
        var seen = new List<TuneRequest>();
        using var session = Session(seen);
        await session.OpenAsync();

        session.Change(new("x", false, [new("k", "n", false, TuneKind.String, "", false)]));

        Assert.False(Assert.Single(Assert.Single(seen).Saved!).WasSet);
    }

    [Fact]
    public async Task AnErrorFromTheHelperComesBackAsAFailedOutcome()
    {
        using var session = Session([], answer: _ => new(false, "Windows did not accept the change."));
        await session.OpenAsync();
        var outcome = session.Change(new("x", true));
        Assert.False(outcome.Ok); Assert.Equal("Windows did not accept the change.", outcome.Error);
    }

    [Fact]
    public async Task AHelperWithoutAdministratorRightsIsNotAccepted()
    {
        using var session = Session([], admin: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ADeclinedPromptStopsEverything()
    {
        using var session = new TuneSession(_ => throw new OperationCanceledException("declined"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ClosingTheSessionStopsTheHelper()
    {
        var finished = new TaskCompletionSource();
        using var session = new TuneSession(async pipe =>
        {
            await TuneHost.RunAsync([TuneHost.Command, pipe], new Recorder([], _ => new(true)), () => true, TimeSpan.FromSeconds(20));
            finished.SetResult();
        });
        await session.OpenAsync();

        session.Close();

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(session.IsOpen);
    }

    /// <summary>A helper that answers hello and then goes quiet on the first change, as a stuck helper would, until the app lets go of the pipe.</summary>
    private static Func<string, Task> StuckHelper(TaskCompletionSource asked) => async pipe =>
    {
        using var client = await HelperPipe.ConnectAsync(pipe);
        var reader = new PipeLineReader(client);
        var writer = new StreamWriter(client) { AutoFlush = true };
        await reader.ReadLineAsync();
        await writer.WriteLineAsync(JsonSerializer.Serialize(new TuneOutcome(true)));
        await reader.ReadLineAsync();
        asked.TrySetResult();
        try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
    };

    [Fact]
    public async Task AHelperThatStopsAnsweringIsLetGoInsteadOfFreezingThePage()
    {
        using var session = new TuneSession(StuckHelper(new()), replyTimeout: TimeSpan.FromMilliseconds(500));
        await session.OpenAsync();

        var ex = Assert.Throws<IOException>(() => session.Change(new("x", true)));

        Assert.Contains("did not answer", ex.Message);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ClosingWhileAChangeIsInFlightDoesNotWaitForTheHelper()
    {
        var asked = new TaskCompletionSource();
        using var session = new TuneSession(StuckHelper(asked));
        await session.OpenAsync();
        var change = Task.Run(() => session.Change(new("x", true)));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Well within the two minutes the change itself would wait.
        await Task.Run(session.Close).WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<IOException>(() => change);
        Assert.Contains("stopped", ex.Message);
        Assert.False(session.IsOpen);
    }
}

public sealed class TuneLiveTests
{
    // Read-only: scans the real PC with the shipped catalog. Opt in like the other live checks.
    [LiveFact]
    public void TheShippedCatalogCanBeReadOnThisPc()
    {
        if (!OperatingSystem.IsWindows()) return;
        var result = TuneScan.Run(new WindowsTuneSystem(), TuneCatalog.Load());
        Assert.NotEmpty(result.Entries);
        Assert.Equal(TuneCatalog.Load().Count, result.Entries.Count + result.NotOnThisPc);
        foreach (var entry in result.Entries) Console.WriteLine($"{entry.Id,-22} applied={entry.Applied,-5} partly={entry.Partly,-5} lock={entry.Lock}");
    }
}
