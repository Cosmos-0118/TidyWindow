using System.Net;
using System.Text;
using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class StoreUpdateCheckTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // Asks the real WinGet and the real Store catalog about this PC. Opt in with TIDYWINDOW_LIVE_TESTS=1.
    [LiveFact]
    public async Task LiveStoreUpdatesOnThisPcWhenExplicitlyEnabled()
    {
        var runner = new ProcessRunner(); var locator = new ExecutableLocator();
        var packages = new PackageService(runner, locator);
        using var check = new StoreUpdateCheck(runner);
        var service = new InstallationService(packages, runner, locator, store: check);
        var status = (await packages.DetectAsync()).Single(x => x.Definition.Kind == ManagerKind.Winget);
        var inventory = await service.ReadAsync(status);
        Assert.Null(inventory.Error); Assert.Null(inventory.UpdateError);
        foreach (var app in inventory.Packages.Where(x => x.HasUpdateInfo)) output.WriteLine($"{app.Name} [{app.Id}] {app.Version} -> {app.AvailableVersion ?? app.StoreVersion + " (Store)"}");
        Assert.NotEmpty(inventory.Packages);
    }

    private const string Installed = """TIDYWINDOW_JSON:[{"Name":"OpenAI.Codex","PackageFamilyName":"OpenAI.Codex_2p2nqsd0c76g0","Version":"26.1103.3517.0"},{"Name":"Microsoft.WindowsCalculator","PackageFamilyName":"Microsoft.WindowsCalculator_8wekyb3d8bbwe","Version":"11.2607.0.0"}]""";
    private static readonly Version Newest = new(26, 1103, 4239, 0);

    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");
    private static ManagedPackage ChatGpt(string version = "26.1103.3517.0") => new(ManagerKind.Winget, "OpenAI.ChatGPT", "ChatGPT", version, Source: "winget");

    [Theory]
    [InlineData("26.1103.3517.0", "26.1103.4239.0", true)]   // ChatGPT: a later build of the same line
    [InlineData("22609.1401.11.0", "22609.1401.12.0", true)]
    [InlineData("26.1103.4239.0", "26.1103.4239.0", false)]  // up to date
    [InlineData("26.1103.4239.0", "26.1103.3517.0", false)]  // the Store lists an older build: never a downgrade
    [InlineData("1.2.20.0", "1.2.20.70", false)]             // the Store reserves the last number for itself
    [InlineData("11.2607.0.0", "2021.2607.0.0", false)]      // a second numbering scheme the Store lists for the same app
    [InlineData("7.6.9.0", "2026.1025.336.0", false)]
    [InlineData("Unknown", "1.0.1.0", false)]
    public void OnlyALaterBuildOfTheSameLineCountsAsAnUpdate(string installed, string latest, bool expected) =>
        Assert.Equal(expected, StoreUpdateCheck.IsNewer(installed, Version.Parse(latest)));

    [Fact]
    public void ParsesTheStoreAppsWindowsReportsWhetherOneOrManyCameBack()
    {
        Assert.Equal(2, StoreUpdateCheck.ParseInstalled("noise\r\n" + Installed + "\r\n").Count);
        var one = Assert.Single(StoreUpdateCheck.ParseInstalled("""TIDYWINDOW_JSON:{"Name":"A.B","PackageFamilyName":"A.B_x","Version":"1.0.0.0"}"""));
        Assert.Equal("A.B_x", one.FamilyName);
        Assert.Empty(StoreUpdateCheck.ParseInstalled("no json here"));
        Assert.Empty(StoreUpdateCheck.ParseInstalled("TIDYWINDOW_JSON:[]"));
    }

    [Fact]
    public void AWingetCatalogIdIsPairedWithItsStoreAppByVersionAndPublisher()
    {
        var stores = StoreUpdateCheck.ParseInstalled(Installed);
        var match = Assert.Single(StoreUpdateCheck.Match([ChatGpt()], stores));
        Assert.Equal("OpenAI.Codex_2p2nqsd0c76g0", match.Store.FamilyName);
        // Another publisher, another version, or two equally good candidates: nothing is guessed.
        Assert.Empty(StoreUpdateCheck.Match([ChatGpt("1.0")], stores));
        Assert.Empty(StoreUpdateCheck.Match([ChatGpt() with { Id = "Other.ChatGPT" }], stores));
        Assert.Empty(StoreUpdateCheck.Match([ChatGpt()], [.. stores, new("OpenAI.Other", "OpenAI.Other_x", "26.1103.3517.0")]));
    }

    [Fact]
    public void AStoreAppListedByPackageNameIsPairedByItsFamily()
    {
        var stores = StoreUpdateCheck.ParseInstalled(Installed);
        var calculator = new ManagedPackage(ManagerKind.Winget, @"MSIX\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "Calculator", "11.2607.0.0");
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe", Assert.Single(StoreUpdateCheck.Match([calculator], stores)).Store.FamilyName);
    }

    [Fact]
    public void AppsThatAlreadyHaveAnUpdateOrArePinnedOrBelongToAnotherManagerAreLeftAlone()
    {
        var stores = StoreUpdateCheck.ParseInstalled(Installed);
        Assert.Empty(StoreUpdateCheck.Match([ChatGpt() with { AvailableVersion = "9" }, ChatGpt() with { Held = true }, ChatGpt() with { Manager = ManagerKind.Scoop }], stores));
    }

    [Fact]
    public async Task ReportsTheNewerVersionTheStoreListsForAnInstalledApp()
    {
        using var check = new StoreUpdateCheck(Powershell(Installed), Store());
        var newer = await check.NewerAsync([ChatGpt()]);
        Assert.Equal(Newest.ToString(), newer[ChatGpt().Key].Version);
        Assert.Equal("9PLM9XGG6VKS", newer[ChatGpt().Key].ProductId);
    }

    [Fact]
    public async Task NothingIsReportedWhenTheStoreIsUnreachableOrAnswersWithGarbage()
    {
        using var offline = new StoreUpdateCheck(Powershell(Installed), new Network(_ => throw new HttpRequestException("offline")));
        Assert.Empty(await offline.NewerAsync([ChatGpt()]));
        using var garbage = new StoreUpdateCheck(Powershell(Installed), new Network(_ => new(HttpStatusCode.OK) { Content = new StringContent("<html>") }));
        Assert.Empty(await garbage.NewerAsync([ChatGpt()]));
        using var noPowerShell = new StoreUpdateCheck(new Scripted(_ => new(1, "", "boom")), Store());
        Assert.Empty(await noPowerShell.NewerAsync([ChatGpt()]));
    }

    [Fact]
    public async Task NothingIsAskedOfTheStoreForAnAppThatPairsWithNoStoreAppAndNothingIsAskedTwice()
    {
        var calls = 0;
        using var check = new StoreUpdateCheck(Powershell(Installed), Store(() => calls++));
        // Its version differs from the installed Store app's, so it is not that app and the Store is never contacted.
        Assert.Empty(await check.NewerAsync([ChatGpt("26.1103.4239.0")]));
        Assert.Equal(0, calls);
        await check.NewerAsync([ChatGpt()]);
        var first = calls;
        await check.NewerAsync([ChatGpt()]);
        Assert.Equal(first, calls);
    }

    [Fact]
    public async Task InstalledAppsGetTheStoreVersionWhenWingetListsNoUpdate()
    {
        var runner = new Scripted(command =>
            command.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase) ? new(0, Installed, "")
            : command.Arguments.Contains("--include-unknown") ? new(0, "No installed package found matching input criteria.\r\n", "")
            : new(0, "Name    Id             Version        Source\r\n---------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 winget\r\n", ""));
        using var check = new StoreUpdateCheck(runner, Store());
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), store: check);
        var app = Assert.Single((await service.ReadAsync(Ready())).Packages);
        Assert.Null(app.AvailableVersion);
        Assert.Equal(Newest.ToString(), app.StoreVersion);
        Assert.True(app.HasStoreUpdate);
        Assert.True(app.HasUpdateInfo);
        // The Store's product id is kept, so the update can be queued instead of only shown.
        Assert.Equal("9PLM9XGG6VKS", app.StoreProductId);
        Assert.True(app.CanUpdateFromStore);
        Assert.True(app.CanQueueUpdate);
    }

    [Fact]
    public void AStoreUpdateIsAppliedFromTheMsstoreSourceByItsProductId()
    {
        var service = new InstallationService(new PackageService(new Scripted(_ => new(0, "", "")), new Locator()), new Scripted(_ => new(0, "", "")), new Locator());
        var app = ChatGpt() with { StoreVersion = "26.1103.4239.0", StoreProductId = "9PLM9XGG6VKS" };
        var args = service.ActionCommand(Ready(), app, PackageAction.Update).Arguments;
        Assert.Equal(["upgrade", "--id", "9PLM9XGG6VKS", "--exact", "--source", "msstore", "--include-unknown", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], args);
        // A Store app listed only by package name (an MSIX id) can be updated the same way, though WinGet did not install it.
        var msix = new ManagedPackage(ManagerKind.Winget, @"MSIX\Blip_1.2.8.0_x64__abc123", "Blip", "1.2.8.0", StoreVersion: "1.2.9.0", StoreProductId: "9NBLGGH4NNS1");
        Assert.Contains("9NBLGGH4NNS1", service.ActionCommand(Ready(), msix, PackageAction.Update).Arguments);
    }

    [Fact]
    public void AnUpdateWingetListsKeepsItsOwnSourceAndAMsstoreAppListedByWingetUsesMsstore()
    {
        var service = new InstallationService(new PackageService(new Scripted(_ => new(0, "", "")), new Locator()), new Scripted(_ => new(0, "", "")), new Locator());
        var plain = service.ActionCommand(Ready(), ChatGpt() with { AvailableVersion = "27.0" }, PackageAction.Update).Arguments;
        Assert.Equal("winget", plain[plain.ToList().IndexOf("--source") + 1]);
        // --include-unknown is always given: an installed version WinGet cannot read must not make it refuse the update.
        Assert.Contains("--include-unknown", plain);
        var listed = service.ActionCommand(Ready(), new ManagedPackage(ManagerKind.Winget, "9NBLGGH4NNS1", "Blip", "1.2.8.0", "1.2.9.0", Source: "msstore"), PackageAction.Update).Arguments;
        Assert.Equal("msstore", listed[listed.ToList().IndexOf("--source") + 1]);
        Assert.Contains("--include-unknown", listed);
    }

    [Fact]
    public void AStoreUpdateWithoutAProductIdCannotBeQueued()
    {
        var service = new InstallationService(new PackageService(new Scripted(_ => new(0, "", "")), new Locator()), new Scripted(_ => new(0, "", "")), new Locator());
        var msix = new ManagedPackage(ManagerKind.Winget, @"MSIX\Blip_1.2.8.0_x64__abc123", "Blip", "1.2.8.0", StoreVersion: "1.2.9.0");
        Assert.False(msix.CanQueueUpdate);
        Assert.Throws<InvalidOperationException>(() => service.ActionCommand(Ready(), msix, PackageAction.Update));
    }

    [Fact]
    public async Task AFailingStoreCheckNeverTurnsIntoAnUpdateError()
    {
        var runner = new Scripted(command =>
            command.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase) ? throw new IOException("no powershell")
            : command.Arguments.Contains("--include-unknown") ? new(0, "No installed package found matching input criteria.\r\n", "")
            : new(0, "Name    Id             Version        Source\r\n---------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 winget\r\n", ""));
        using var check = new StoreUpdateCheck(runner, Store());
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), store: check);
        var inventory = await service.ReadAsync(Ready());
        Assert.Null(inventory.UpdateError);
        Assert.Null(Assert.Single(inventory.Packages).StoreVersion);
    }

    [Fact]
    public void StoreVersionSurvivesTheSavedList()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "installed.json");
        try
        {
            var snapshot = new InstalledSnapshot(path);
            snapshot.Save([ChatGpt() with { StoreVersion = "26.1103.4239.0", StoreProductId = "9PLM9XGG6VKS" }]);
            var loaded = Assert.Single(snapshot.Load());
            Assert.Equal("26.1103.4239.0", loaded.StoreVersion);
            Assert.Equal("9PLM9XGG6VKS", loaded.StoreProductId);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void ParsesTheHighestPublishedVersionPerPackageFamilyFromTheCatalog()
    {
        using var document = JsonDocument.Parse(Catalog("9PLM9XGG6VKS", "OpenAI.Codex_2p2nqsd0c76g0", "26.1103.4239.0", "26.1103.3517.0"));
        var (product, latest) = Assert.Single(StoreUpdateCheck.ParseCatalog(document.RootElement));
        Assert.Equal("9PLM9XGG6VKS", product);
        Assert.Equal(Newest, latest["OpenAI.Codex_2p2nqsd0c76g0"]);
        Assert.Equal(Newest, latest["OpenAI.Codex_2p2nqsd0c76g0"]);
    }

    [Fact]
    public async Task StoreUpdateFallsBackToForcedMsstoreInstallOnUpdateNotApplicableAndVerifiesByFamily()
    {
        var installed = false;
        var seen = new List<IReadOnlyList<string>>();
        var runner = new Scripted(command =>
        {
            seen.Add(command.Arguments);
            if (command.Arguments.Contains("list"))
            {
                var ver = installed ? "1.54.399.0" : "1.54.398.0";
                return new(0, $"{ "Name",-24}{"Id",-84}Version\r\n{new string('-', 120)}\r\n{"Realtek Audio Control",-24}{$"MSIX\\RealtekSemiconductorCorp.RealtekAudioControl_{ver}_x64__dt26b99r8h8gj",-84}{ver}\r\n", "");
            }
            if (command.Arguments[0] == "upgrade") return new(unchecked((int)0x8A15002B), "No available upgrade found.\r\n", "");
            if (command.Arguments[0] == "install") { installed = true; return new(0, "Successfully installed\r\n", ""); }
            return new(0, "", "");
        });
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator()) { VerifyDelays = [] };
        var app = new ManagedPackage(ManagerKind.Winget, @"MSIX\RealtekSemiconductorCorp.RealtekAudioControl_1.54.398.0_x64__dt26b99r8h8gj",
            "Realtek Audio Control", "1.54.398.0", StoreVersion: "1.54.399.0", StoreProductId: "9P2B8MCSVPLN");

        var result = await service.RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var fallback = Assert.Single(seen, args => args[0] == "install");
        Assert.Equal(["install", "--id", "9P2B8MCSVPLN", "--exact", "--source", "msstore", "--force", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], fallback);
    }

    private const string RealtekFamily = "RealtekSemiconductorCorp.RealtekAudioControl_dt26b99r8h8gj";

    /// <summary>
    /// WinGet before the update lists the app by its MSIX id; once <c>winget install --source msstore</c> has put the Store's own copy on the PC it lists it by the Store product id.
    /// </summary>
    private static Scripted StoreAppMovesToItsProductId(Func<bool> delivered, string version = "1.54.399.0", Func<CommandSpec, CommandResult?>? first = null) => new(command =>
    {
        if (first?.Invoke(command) is { } answer) return answer;
        if (command.Arguments.Contains("list"))
        {
            var head = $"{"Name",-24}{"Id",-84}{"Version",-12}Source\r\n";
            return new(0, delivered()
                ? head + new string('-', 120) + $"\r\n{"Realtek Audio Control",-24}{"9P2B8MCSVPLN",-84}{version,-12}msstore\r\n"
                : head + new string('-', 120) + $"\r\n{"Realtek Audio Control",-24}{@"MSIX\RealtekSemiconductorCorp.RealtekAudioControl_1.54.398.0_x64__dt26b99r8h8gj",-84}{"1.54.398.0",-12}\r\n", "");
        }
        if (command.Arguments[0] == "upgrade") return new(unchecked((int)0x8A15002B), "No available upgrade found.\r\n", "");
        return new(0, "Successfully installed\r\n", "");
    });

    private static ManagedPackage RealtekMsix() => new(ManagerKind.Winget, @"MSIX\RealtekSemiconductorCorp.RealtekAudioControl_1.54.398.0_x64__dt26b99r8h8gj",
        "Realtek Audio Control", "1.54.398.0", StoreVersion: "1.54.399.0", StoreProductId: "9P2B8MCSVPLN");

    [Fact]
    public async Task AStoreAppNowListedByItsProductIdIsTheSameAppAndItsUpdateIsVerified()
    {
        var installed = false;
        var runner = StoreAppMovesToItsProductId(() => installed, first: command => { installed |= command.Arguments[0] == "install"; return null; });
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator()) { VerifyDelays = [] };

        var result = await service.RunAsync(Ready(), RealtekMsix(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal("Realtek Audio Control updated", result.Message);
        // The page gets the app as it is listed now, so its row can show the new version while the queue is still running.
        var updated = Assert.IsType<ManagedPackage>(result.UpdatedPackage);
        Assert.Equal(("9P2B8MCSVPLN", "1.54.399.0"), (updated.Id, updated.Version));
    }

    [Fact]
    public async Task AStoreAppListedByItsProductIdWithWindowsOwnFamilyNameIsVerifiedToo()
    {
        var installed = false;
        var runner = StoreAppMovesToItsProductId(() => installed, first: command => { installed |= command.Arguments[0] == "install"; return null; });
        // Windows' own list knows the app by its package family name; the merge puts it on WinGet's msstore row.
        var store = new AppxPackageInfo("RealtekSemiconductorCorp.RealtekAudioControl", "Realtek Audio Control", "Realtek", RealtekFamily, "RealtekSemiconductorCorp.RealtekAudioControl_1.54.399.0_x64__dt26b99r8h8gj", "1.54.399.0", true, false);
        var local = new LocalInventory(new FakeAppx([store]), () => WingetCatalogIndex.Empty) { ScanPortable = false, ReadRegistry = () => ([], []) };
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), local: local) { VerifyDelays = [] };

        // The product id the Store catalog gave is not the one WinGet lists, so only the family name Windows' list put on the new row ties it to the old one.
        var result = await service.RunAsync(Ready(), RealtekMsix() with { StoreProductId = "9NOTTHESAME1" }, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(RealtekFamily, result.UpdatedPackage?.StoreFamily);
    }

    [Fact]
    public async Task AStoreAppThatKeepsItsVersionAfterTheStoreInstallIsStillReportedAsUnverified()
    {
        var runner = StoreAppMovesToItsProductId(() => true, version: "1.54.398.0");
        var path = Path.Combine(Path.GetTempPath(), "tidywindow-store-same-" + Guid.NewGuid().ToString("N"), "skipped.json");
        try
        {
            var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), new SkippedUpdates(path)) { VerifyDelays = [] };
            var result = await service.RunAsync(Ready(), RealtekMsix() with { Id = "9P2B8MCSVPLN" }, PackageAction.Update);

            Assert.Equal(ActionOutcome.Unverified, result.Outcome);
            Assert.Null(result.UpdatedPackage);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path)!)) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Theory]
    [InlineData(@"MSIX\RealtekSemiconductorCorp.RealtekAudioControl_1.54.398.0_x64__dt26b99r8h8gj", null, RealtekFamily)]
    [InlineData("9P2B8MCSVPLN", RealtekFamily, RealtekFamily)]
    [InlineData(@"MSIX\Short_1.0", null, null)]
    [InlineData("Google.Chrome", null, null)]
    public void AStoreAppsFamilyNameComesFromWindowsOrFromItsMsixId(string id, string? family, string? expected) =>
        Assert.Equal(expected, new ManagedPackage(ManagerKind.Winget, id, "App", "1.0", PackageFamilyName: family).StoreFamily);

    [Fact]
    public async Task StoreUpdateThatDeliversNoNewerVersionSwitchesToOpenInStoreOnNextCheck()
    {
        var path = Path.Combine(Path.GetTempPath(), "tidywindow-skip-store-" + Guid.NewGuid().ToString("N"), "skipped.json");
        try
        {
            var skipped = new SkippedUpdates(path);
            var runner = new Scripted(command =>
            {
                if (command.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase)) return new(0, Installed, "");
                if (command.Arguments.Contains("list")) return new(0, "Name    Id             Version        Source\r\n---------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 winget\r\n", "");
                if (command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id")) return new(unchecked((int)0x8A15002B), "No available upgrade found.\r\n", "");
                if (command.Arguments[0] == "upgrade") return new(0, "No installed package found matching input criteria.\r\n", "");
                if (command.Arguments[0] == "install") return new(0, "Successfully installed\r\n", ""); // version never moved
                return new(0, "", "");
            });
            using var check = new StoreUpdateCheck(runner, Store());
            var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), skipped, store: check) { VerifyDelays = [] };
            var app = ChatGpt() with { StoreVersion = Newest.ToString(), StoreProductId = "9PLM9XGG6VKS" };

            var outcome = await service.RunAsync(Ready(), app, PackageAction.Update);
            Assert.Equal(ActionOutcome.Unverified, outcome.Outcome);

            var refreshed = Assert.Single((await service.ReadAsync(Ready())).Packages);
            Assert.Equal(Newest.ToString(), refreshed.StoreVersion);
            Assert.Null(refreshed.StoreProductId);
            Assert.False(refreshed.CanUpdateFromStore);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path)!)) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    // ---- Windows Update decides whether the Store would deliver what the catalog lists ----

    private const string Category = "75980d77-ad1e-4c90-904e-6a75b59743e4";

    private static string WithFulfillment(string fulfillment, string product, string family, params string[] versions)
    {
        var name = family.Split('_')[0]; var publisher = family.Split('_')[1];
        var packages = string.Join(",", versions.Select(v => $$"""{"PackageFullName":"{{name}}_{{v}}_x64__{{publisher}}","PackageFamilyName":"{{family}}"{{fulfillment}}}"""));
        return "{\"Products\":[{\"ProductId\":\"" + product + "\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[" + packages + "]}}}]}]}";
    }

    private static Network StoreWith(string fulfillment) => new(request =>
    {
        var url = request.RequestUri!.AbsoluteUri;
        if (url.Contains("/products/lookup")) return Json("""{"Products":[{"ProductId":"9PLM9XGG6VKS"}]}""");
        if (url.Contains("/products?bigIds=9PLM9XGG6VKS")) return Json(WithFulfillment(fulfillment, "9PLM9XGG6VKS", "OpenAI.Codex_2p2nqsd0c76g0", "26.1103.4239.0", "26.1103.3517.0"));
        return new(HttpStatusCode.NotFound);
    });

    private static string AsObject => $$""","FulfillmentData":{"WuCategoryId":"{{Category}}","SkuId":"0010"}""";

    [Fact]
    public void TheWindowsUpdateCategoryIsReadFromAnObjectOrFromAStringAndFromTheSkuWhenAPackageHasNone()
    {
        string One(string json) => Assert.Single(Assert.Single(StoreUpdateCheck.ParseCatalogDetails(JsonDocument.Parse(json).RootElement)).WuCategories["OpenAI.Codex_2p2nqsd0c76g0"]);
        const string Family = "OpenAI.Codex_2p2nqsd0c76g0";

        Assert.Equal(Category, One(WithFulfillment(AsObject, "9PLM9XGG6VKS", Family, "1.0.0.0")));
        Assert.Equal(Category, One(WithFulfillment($$""","FulfillmentData":"{\"WuCategoryId\":\"{{Category.ToUpperInvariant()}}\"}" """, "9PLM9XGG6VKS", Family, "1.0.0.0")));
        var skuLevel = WithFulfillment("", "9PLM9XGG6VKS", Family, "1.0.0.0").Replace("\"Properties\":{", "\"Properties\":{\"FulfillmentData\":{\"WuCategoryId\":\"" + Category + "\"},");
        Assert.Equal(Category, One(skuLevel));
        // Not a GUID, not JSON, or not there: no category, and the versions are read as before.
        foreach (var none in new[] { ",\"FulfillmentData\":{\"WuCategoryId\":\"nope\"}", ",\"FulfillmentData\":\"not json\"", ",\"FulfillmentData\":null", "" })
        {
            var parsed = Assert.Single(StoreUpdateCheck.ParseCatalogDetails(JsonDocument.Parse(WithFulfillment(none, "9PLM9XGG6VKS", Family, "1.0.0.0")).RootElement));
            Assert.Empty(parsed.WuCategories);
            Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(parsed.All[Family]));
        }
        Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(Assert.Single(StoreUpdateCheck.ParseCatalogVersions(JsonDocument.Parse(WithFulfillment(AsObject, "9PLM9XGG6VKS", Family, "1.0.0.0")).RootElement)).All[Family]));
    }

    [Theory]
    [InlineData(false, 0)]   // Windows Update has nothing for this PC: the catalog's newer line is not offered (Realtek Audio Control 2.54.400.0)
    [InlineData(true, 1)]
    [InlineData(null, 1)]    // it could not say: the catalog's answer stands
    public async Task WindowsUpdateDecidesWhetherANewerCatalogVersionIsOfferedOnThisPc(bool? applicable, int offered)
    {
        var asked = new List<string>();
        using var check = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject), applicability: (id, _) => { asked.Add(id); return Task.FromResult(applicable); });

        var newer = await check.NewerAsync([ChatGpt()]);

        Assert.Equal(offered, newer.Count);
        Assert.Equal([Category], asked);
    }

    [Fact]
    public async Task WindowsUpdateIsAskedOncePerCategoryWhileTheAnswerIsFreshAndFailuresKeepTheCatalogsAnswer()
    {
        var asked = 0;
        using var check = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject), applicability: (_, _) => { asked++; return Task.FromResult<bool?>(false); });
        Assert.Empty(await check.NewerAsync([ChatGpt()]));
        Assert.Empty(await check.NewerAsync([ChatGpt()]));
        Assert.Equal(1, asked);

        using var expired = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject), applicability: (_, _) => { asked++; return Task.FromResult<bool?>(false); }) { CacheFor = TimeSpan.Zero };
        await expired.NewerAsync([ChatGpt()]);
        await expired.NewerAsync([ChatGpt()]);
        Assert.Equal(3, asked);

        using var throwing = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject), applicability: (_, _) => throw new InvalidOperationException("Windows Update is off"));
        Assert.Single(await throwing.NewerAsync([ChatGpt()]));
    }

    [Fact]
    public async Task AnAppWithoutACategoryOrWithoutACheckerKeepsTheCatalogsAnswerAndAskedNothing()
    {
        var asked = 0;
        using var plain = new StoreUpdateCheck(Powershell(Installed), StoreWith(""), applicability: (_, _) => { asked++; return Task.FromResult<bool?>(false); });
        Assert.Single(await plain.NewerAsync([ChatGpt()]));
        Assert.Equal(0, asked);

        // A test handler turns Windows Update off unless a checker is given: nothing here reaches the real one.
        using var hermetic = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject));
        Assert.Single(await hermetic.NewerAsync([ChatGpt()]));
    }

    [Fact]
    public async Task AWindowsUpdateCheckThatOutlastsTheBudgetKeepsTheCatalogsAnswer()
    {
        using var check = new StoreUpdateCheck(Powershell(Installed), StoreWith(AsObject), applicability: async (_, token) => { await Task.Delay(Timeout.Infinite, token); return false; }) { Budget = TimeSpan.FromMilliseconds(300) };
        Assert.Single(await check.NewerAsync([ChatGpt()]));
    }

    [Fact]
    public async Task AStoreUpdateThatIsNeverDeliveredSaysWhyInTheCommandOutputToo()
    {
        var path = Path.Combine(Path.GetTempPath(), "tidywindow-undelivered-" + Guid.NewGuid().ToString("N"), "skipped.json");
        try
        {
            var runner = new Scripted(command =>
            {
                if (command.Arguments.Contains("list")) return new(0, "Name    Id             Version        Source\r\n---------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 winget\r\n", "");
                if (command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id")) return new(unchecked((int)0x8A15002B), "No available upgrade found.\r\n", "");
                if (command.Arguments[0] == "install") return new(0, "Successfully installed\r\n", ""); // the Store had nothing for this PC: the version never moved
                return new(0, "", "");
            });
            var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), new SkippedUpdates(path)) { VerifyDelays = [] };
            var progress = new RecordedProgress();
            var app = ChatGpt() with { StoreVersion = Newest.ToString(), StoreProductId = "9PLM9XGG6VKS" };

            var outcome = await service.RunAsync(Ready(), app, PackageAction.Update, progress: progress);

            Assert.Equal(ActionOutcome.Unverified, outcome.Outcome);
            Assert.Equal("ChatGPT: no version change detected", outcome.Message);
            var notice = Assert.Single(progress.Lines, x => x.Kind == CommandOutputKind.Notice && x.Text.Contains("Microsoft Store did not deliver"));
            Assert.Contains(Newest.ToString(), notice.Text);
            Assert.Contains(notice.Text, outcome.Detail);
            Assert.DoesNotContain("Follow any installer window", outcome.Detail);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path)!)) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    private static string Catalog(string product, string family, params string[] versions)
    {
        var name = family.Split('_')[0]; var publisher = family.Split('_')[1];
        var packages = string.Join(",", versions.Select(v => $$"""{"PackageFullName":"{{name}}_{{v}}_x64__{{publisher}}","PackageFamilyName":"{{family}}"}"""));
        return "{\"Products\":[{\"ProductId\":\"" + product + "\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[" + packages + "]}}}]}]}";
    }

    private static Network Store(Action? asked = null) => new(request =>
    {
        asked?.Invoke();
        var url = request.RequestUri!.AbsoluteUri;
        if (url.Contains("/products/lookup")) return Json("""{"Products":[{"ProductId":"9PLM9XGG6VKS"}]}""");
        if (url.Contains("/products?bigIds=9PLM9XGG6VKS")) return Json(Catalog("9PLM9XGG6VKS", "OpenAI.Codex_2p2nqsd0c76g0", "26.1103.4239.0", "26.1103.3517.0"));
        return new(HttpStatusCode.NotFound);
    });
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static Scripted Powershell(string output) => new(_ => new(0, output, ""));

    private sealed class FakeAppx(IReadOnlyList<AppxPackageInfo> packages) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => packages; }
    private sealed class Network(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
    private sealed class Scripted(Func<CommandSpec, CommandResult> answer) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(answer(command));
    }
    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "manager.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }
}
