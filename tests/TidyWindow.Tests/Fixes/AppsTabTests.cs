using System.Text.RegularExpressions;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Apps tab of Fixes: unified check/verify, light repair by default with heavy steps gated on evidence, plain-English findings, and strict safety rules.</summary>
public sealed class AppsTabTests
{
    private static FixItem Fix(string id) => FixCatalog.Load().Single(x => x.Id == id);
    private static FixStep Step(string fixId, string stepId) => Fix(fixId).Steps.Single(x => x.Id == stepId);
    private static string Script(FixStep step) => step.Args[^1];
    private static List<FixItem> Apps() => FixCatalog.Load().Where(x => x.Group == FixGroup.Apps).ToList();
    private static IEnumerable<(string Item, string Script)> AppsScripts() => Apps().SelectMany(x => x.Steps.Where(s => s.File == "powershell.exe").Select(s => (x.Id, Script(s))));

    [Fact]
    public void TheAppsTabHasAllTwelveFixes()
    {
        Assert.Equal(
            [
                "fix-account-sign-in", "fix-file-associations", "fix-slow-explorer",
                "rebuild-icon-cache", "repair-builtin-apps", "repair-gaming-services",
                "repair-start-menu", "repair-webview2", "repair-windows-security",
                "repair-winget", "reset-onedrive", "reset-store"
            ],
            Apps().Select(x => x.Id).Order().ToArray());
    }

    [Fact]
    public void EveryAppsFixChecksFirstUsesTheCheckScriptToVerifyAndOnlyScansWhenHonest()
    {
        foreach (var item in Apps())
        {
            Assert.Equal(FixPhase.Check, item.Steps[0].Phase);
            Assert.NotEmpty(item.Keywords);
            Assert.NotEmpty(item.Then);
            if (item.Id == "rebuild-icon-cache")
            {
                // Visual icon corruption cannot be scanned reliably without false alarms.
                Assert.DoesNotContain(item.Steps, x => x.Scan);
                var verify = Assert.Single(item.Steps, x => x.Phase == FixPhase.Verify);
                Assert.Equal("rebuild-icon-cache/verify", verify.Script);
            }
            else
            {
                var scan = Assert.Single(item.Steps, x => x.Scan);
                // Every verification uses the exact same script as the check so no problem vanishes unsolved.
                foreach (var verify in item.Steps.Where(x => x.Phase == FixPhase.Verify))
                    Assert.Equal(scan.Script, verify.Script);
            }
            if (item.Steps.Any(x => x.Phase == FixPhase.Repair))
                Assert.Contains(item.Steps, x => x.Phase == FixPhase.Verify);
        }
    }

    [Theory]
    [InlineData("repair-start-menu", new[] { "Restart the Start menu, taskbar and search hosts", "Restart File Explorer" }, new[] { "Register the Start menu, taskbar, search and Settings apps again" })]
    [InlineData("reset-onedrive", new[] { "Close OneDrive", "Start OneDrive again" }, new[] { "Fix OneDrive sync state" })]
    [InlineData("reset-store", new[] { "Clear the Store cache" }, new[] { "Register the Store and Purchase App again" })]
    [InlineData("fix-slow-explorer", new[] { "Restart File Explorer" }, new[] { "Clear Quick Access and Jump Lists" })]
    [InlineData("fix-account-sign-in", new[] { "Stop Web Account Manager", "Start Web Account Manager" }, new[] { "Turn on Web Account Manager if disabled", "Register the Windows sign-in broker apps again" })]
    [InlineData("repair-webview2", new[] { "Restart hung WebView2 host processes" }, new string[0])]
    [InlineData("repair-winget", new[] { "Refresh winget's app lists" }, new[] { "Register App Installer again" })]
    [InlineData("repair-windows-security", new[] { "Register the Windows Security app again" }, new[] { "Reset the Windows Security app data" })]
    [InlineData("repair-gaming-services", new[] { "Start Gaming Services", "Start Xbox Live Auth Manager" }, new[] { "Turn on Xbox Live Auth Manager if disabled", "Register the Xbox and Gaming apps again" })]
    public async Task WithDefaultOptionsAndNothingFoundTheLightRepairRunsAndHeavyStepsDoNot(string id, string[] lightSteps, string[] heavySteps)
    {
        var item = Fix(id);
        var executor = new ScriptedExecutor();
        var result = await new FixRunner(executor).RunAsync(item, FixPlan.DefaultOptions(item), new Collector(), CancellationToken.None);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        foreach (var step in lightSteps) Assert.Contains(step, executor.Ran);
        foreach (var step in heavySteps) Assert.DoesNotContain(step, executor.Ran);
    }

    [Fact]
    public void NoFixOnThisTabRemovesAnAppTouchesCredentialsOrReachesIntoOtherAccounts()
    {
        foreach (var (item, script) in AppsScripts())
        {
            Assert.DoesNotContain("Remove-AppxPackage", script);
            Assert.DoesNotContain("Remove-AppxProvisionedPackage", script);
            Assert.DoesNotContain("-AllUsers", script);
            Assert.DoesNotContain("Set-Service", script);
            Assert.DoesNotContain("cmdkey", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("VaultCmd", script, StringComparison.OrdinalIgnoreCase);
            // Resetting an app deletes its data (Terminal's settings, Notepad's tabs), so only Windows Security may, and only for that one package.
            if (item != "repair-windows-security") Assert.DoesNotContain("Reset-AppxPackage", script);
        }
        Assert.Contains("Microsoft.SecHealthUI", Script(Step("repair-windows-security", "reset-windows-security-data")));
        Assert.DoesNotContain("Get-AppxPackage |", string.Join('\n', AppsScripts().Select(x => x.Script)));
    }

    [Fact]
    public void TheStartMenuFixChecksFirstRestartsByDefaultAndOnlyReregistersWhenNeeded()
    {
        var item = Fix("repair-start-menu");
        Assert.True(item.Options.Single(x => x.Id == "restart").Default);
        Assert.False(item.Options.Single(x => x.Id == "reregister").Default);

        var check = Script(Step("repair-start-menu", "check"));
        foreach (var part in new[] { "ExplorerPatcher", "StartAllBack", "Start11", "StateRepository", "AppXSvc", "TextInputManagementService", "period 7", "verifying" })
            Assert.Contains(part, check);

        var register = Step("repair-start-menu", "register-shell-apps");
        Assert.Equal("check-packages|verify-restart|@reregister", register.If);

        // Exact package order (Microsoft.UI.Xaml.CBS first) and real fallback folders.
        var script = Script(register);
        var order = new[] { "Microsoft.UI.Xaml.CBS", "MicrosoftWindows.Client.Core", "MicrosoftWindows.Client.CBS", "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost", "windows.immersivecontrolpanel" }
            .Select(x => script.IndexOf($"Name = '{x}'", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order().ToArray(), order);
        Assert.Contains("is not registered for this account", script);
        Assert.Contains("Test-Path -LiteralPath $copy", script);

        var folders = Regex.Matches(script, "Folder = \"\\$apps\\\\([^\"]+)\"").Select(x => x.Groups[1].Value).ToList();
        Assert.Contains("ShellExperienceHost_cw5n1h2txyewy", folders);
        Assert.DoesNotContain(folders, x => x.StartsWith("Microsoft.Windows.ShellExperienceHost", StringComparison.Ordinal));
        var systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps");
        if (Directory.Exists(Path.Combine(systemApps, "MicrosoftWindows.Client.CBS_cw5n1h2txyewy")))
            foreach (var folder in folders) Assert.True(Directory.Exists(Path.Combine(systemApps, folder)), folder);
    }

    [Fact]
    public void TheIconFixIsHonestKeepsThumbnailsOptionalAndAlwaysRestartsAndVerifiesExplorer()
    {
        var item = Fix("rebuild-icon-cache");
        var option = Assert.Single(item.Options);
        Assert.Equal("thumbnails", option.Id);
        Assert.True(option.Default);
        Assert.DoesNotContain(item.Steps, x => x.Scan);
        Assert.Contains("does not record wrong or blank icons", Script(Step("rebuild-icon-cache", "check")));

        var with = FixPlan.Build(item, FixPlan.DefaultOptions(item));
        var without = FixPlan.Build(item, []);
        Assert.Contains(with, x => x.Patterns.Contains("thumbcache_*.db"));
        Assert.DoesNotContain(without, x => x.Patterns.Contains("thumbcache_*.db"));
        Assert.Contains(without, x => x.Patterns.Contains("iconcache_*.db"));
        Assert.Contains(without, x => x is { Kind: FixStepKind.StartExplorer, Always: true });
        Assert.Contains(with, x => x is { Kind: FixStepKind.StartExplorer, Always: true });
        Assert.Equal(FixPhase.Verify, without[^1].Phase);
        Assert.Contains("good 'Windows recreated fresh icon cache files.'", Script(without[^1]));
        Assert.DoesNotContain("fixed ", FixScripts.Raw("rebuild-icon-cache/verify"));
    }

    [Fact]
    public void TheStoreFixChecksPolicyServicesNetworkAndCrashesRunsWsresetByDefaultThenReregistersIfStillBad()
    {
        var item = Fix("reset-store");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.True(item.Options.Single(x => x.Id == "reset").Default);
        Assert.False(item.Options.Single(x => x.Id == "reregister").Default);

        var check = Script(Step("reset-store", "check"));
        foreach (var part in new[] { "RemoveWindowsStore", "InstallService", "ClipSVC", "AppXSvc", "WinStore.App.exe", "storeedgefd.dsx.mp.microsoft.com", "WinHttpSettings", "0x80131500", "0x80072EFD", "AppXDeploymentServer/Operational", "period 7" })
            Assert.Contains(part, check);

        var wsreset = Step("reset-store", "clear-the-store-cache");
        var verifyWsreset = Step("reset-store", "verify-wsreset");
        var register = Step("reset-store", "register-store");
        Assert.Equal("wsreset.exe", wsreset.File);
        Assert.Equal("reset-store/check", verifyWsreset.Script);
        Assert.Equal("check-packages|verify-wsreset|@reregister", register.If);

        var services = item.Steps.Where(x => x.Kind == FixStepKind.StartService).ToList();
        Assert.Equal(["InstallService", "ClipSVC", "AppXSvc"], services.Select(x => x.Service));
        Assert.All(services, x => { Assert.Contains(3, x.Warn); Assert.True(x.Optional); });
        Assert.DoesNotContain(item.Steps, x => x.Kind == FixStepKind.EnableService);
        Assert.Contains("Microsoft.WindowsStore_8wekyb3d8bbwe", Script(register));
        Assert.Contains("Microsoft.StorePurchaseApp_8wekyb3d8bbwe", Script(register));
    }

    [Fact]
    public void OneDriveRestartsByDefaultAndOnlyResetsWhenRestartFailsOrRequested()
    {
        var item = Fix("reset-onedrive");
        Assert.True(item.Options.Single(x => x.Id == "restart").Default);
        Assert.False(item.Options.Single(x => x.Id == "full-reset").Default);

        var check = Script(Step("reset-onedrive", "check"));
        foreach (var part in new[] { "DisableFileSyncNGSC", "FilesOnDemandEnabled", "AvailableFreeSpace", "OneDrive.exe", "Accounts", "verifying", "period 7" })
            Assert.Contains(part, check);

        var defaultPlan = FixPlan.Build(item, FixPlan.DefaultOptions(item));
        Assert.Contains(defaultPlan, x => x.Id == "start-onedrive" && x.Always);
        Assert.Equal("verify-restart|@full-reset", defaultPlan.Single(x => x.Id == "reset-onedrive").If);
        Assert.Contains("Start-Sleep -Seconds 20", Script(defaultPlan.Single(x => x.Id == "start-onedrive-after-reset")));

        var fullPlan = FixPlan.Build(item, ["full-reset"]);
        Assert.DoesNotContain(fullPlan, x => x.Id == "start-onedrive");
        Assert.Contains(fullPlan, x => x.Id == "reset-onedrive");
        Assert.Contains(fullPlan, x => x.Id == "start-onedrive-after-reset" && x.Always);
    }

    [Fact]
    public void WindowsSecurityChecksServicesAvAndPolicyRegistersByDefaultAndResetsDataOnlyIfStillBad()
    {
        var item = Fix("repair-windows-security");
        Assert.True(item.Options.Single(x => x.Id == "reregister").Default);
        Assert.False(item.Options.Single(x => x.Id == "reset-data").Default);

        var check = Script(Step("repair-windows-security", "check"));
        foreach (var part in new[] { "Microsoft.SecHealthUI", "SecurityHealthService", "wscsvc", "AntiVirusProduct", "ProductType", "UILockdown", "Microsoft.VCLibs.140.00", "Microsoft.UI.Xaml.2.8", "period 7" })
            Assert.Contains(part, check);

        var register = Step("repair-windows-security", "register-windows-security");
        var reset = Step("repair-windows-security", "reset-windows-security-data");
        Assert.False(register.Optional);
        Assert.Contains("-RegisterByFamilyName -MainPackage Microsoft.SecHealthUI_8wekyb3d8bbwe", Script(register));
        Assert.DoesNotContain("Microsoft.UI.Xaml.CBS", Script(register));
        Assert.DoesNotContain("SystemApps", Script(register));
        Assert.Equal("verify-register|@reset-data", reset.If);
    }

    [Fact]
    public void WingetRefreshesSourcesByDefaultDecodesVerifiedErrorsAndNeverPassesUnsupportedFlag()
    {
        var item = Fix("repair-winget");
        Assert.True(item.Options.Single(x => x.Id == "update-sources").Default);
        Assert.False(item.Options.Single(x => x.Id == "reregister").Default);

        var check = Script(Step("repair-winget", "check"));
        foreach (var part in new[] { "--version", "source list --disable-interactivity", "0x8a15000f", "0x80072ee7", "0x801901a0", "App execution aliases", "winget source reset --force" })
            Assert.Contains(part, check);
        Assert.DoesNotContain("0x8a150005", check);

        var register = Step("repair-winget", "register-app-installer");
        Assert.Equal("check-package|@reregister", register.If);
        Assert.Contains("-RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", Script(register));
        Assert.Contains("throw", Script(register));

        var update = Script(Step("repair-winget", "refresh-sources"));
        Assert.DoesNotContain("--accept-source-agreements", update);
        Assert.Contains("source update --disable-interactivity", update);
        Assert.Contains("InstallLocation", update);
        Assert.Contains("winget source reset --force", update);
    }

    [Fact]
    public void BuiltInAppsUseOneSharedHelperRepairOnlyBadOrTickedAppsAndPointToTicksWhenHealthy()
    {
        var item = Fix("repair-builtin-apps");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.All(item.Options, x => Assert.False(x.Default));
        var check = Script(Step("repair-builtin-apps", "check"));
        foreach (var part in new[] { "Microsoft.VCLibs.140.00", "Microsoft.UI.Xaml.2.8", "Microsoft.WindowsAppRuntime", "Microsoft.WindowsTerminal", "Tick the app that will not open", "period 7" })
            Assert.Contains(part, check);

        var damaged = Step("repair-builtin-apps", "repair-damaged");
        Assert.Equal("check", damaged.If);
        Assert.Contains("-lt 2", Script(damaged));

        // Every per-app script delegates to the shared helper instead of duplicating registration logic.
        foreach (var opt in item.Options)
        {
            var step = item.Steps.Single(x => x.When == opt.Id);
            var raw = FixScripts.Raw(step.Script);
            Assert.Contains("#use builtin-apps-repair", raw);
            Assert.Contains("repairBuiltinApp", raw);
            Assert.True(raw.Split('\n').Length <= 5, $"{step.Script} should be a thin wrapper over the shared helper");
            var full = Script(step);
            Assert.DoesNotContain("RegisterByFamilyName", full);
            Assert.DoesNotContain("-ForceApplicationShutdown", full);
            Assert.Contains("exit 4", full);
            Assert.Contains(4, step.Ok);
        }
    }

    [Fact]
    public void GamingServicesStartsServicesByDefaultAndGatesEnablingAndReregistration()
    {
        var item = Fix("repair-gaming-services");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.True(item.Options.Single(x => x.Id == "force").Default);
        Assert.False(item.Options.Single(x => x.Id == "enable").Default);
        Assert.False(item.Options.Single(x => x.Id == "reregister").Default);

        var check = Script(Step("repair-gaming-services", "check"));
        foreach (var part in new[] { "xvdd", "gameflt", "0x80073d26", "0x80070424", "0x87e00017", "GamingServices", "GamingServicesNet", "XblAuthManager", "XblGameSave", "XboxNetApiSvc", "period 7" })
            Assert.Contains(part, check);

        var services = item.Steps.Where(x => x.Kind == FixStepKind.StartService).ToList();
        Assert.Equal(["GamingServices", "GamingServicesNet", "XblAuthManager", "XblGameSave", "XboxNetApiSvc"], services.Select(x => x.Service));
        Assert.All(services, x => { Assert.Contains(3, x.Warn); Assert.Contains(4, x.Ok); Assert.True(x.Optional); });
        Assert.DoesNotContain(item.Steps, x => x.Kind == FixStepKind.StopService);

        var enables = item.Steps.Where(x => x.Kind == FixStepKind.EnableService).ToList();
        Assert.Equal(["XblAuthManager", "XblGameSave", "XboxNetApiSvc"], enables.Select(x => x.Service));
        Assert.DoesNotContain(FixPlan.Build(item, FixPlan.DefaultOptions(item)), x => x.Kind == FixStepKind.EnableService);

        var reg = Step("repair-gaming-services", "register-gaming-apps");
        Assert.Equal("verify-services|@reregister", reg.If);
        Assert.DoesNotContain("RegisterByFamilyName", Script(reg));
        Assert.Contains("Gaming Services is not installed", Script(reg));
        Assert.Contains(2, reg.Warn);
    }

    [Fact]
    public void SlowExplorerRestartsByDefaultChecksExtensionsAndOnlyClearsRecentBehindAnOptIn()
    {
        var item = Fix("fix-slow-explorer");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.True(item.Options.Single(x => x.Id == "restart").Default);
        var clearOpt = item.Options.Single(x => x.Id == "clear-recent");
        Assert.False(clearOpt.Default);
        Assert.Contains("pinned Quick Access folders", clearOpt.Label, StringComparison.OrdinalIgnoreCase);

        var check = Script(Step("fix-slow-explorer", "check"));
        foreach (var part in new[] { "ShellIconOverlayIdentifiers", "ContextMenuHandlers", "15", "Get-SmbMapping", "AutomaticDestinations", "f01b4d95cf55d32a.automaticDestinations-ms", "period 7", "verifying" })
            Assert.Contains(part, check);

        Assert.DoesNotContain(FixPlan.Build(item, FixPlan.DefaultOptions(item)), x => x.Kind == FixStepKind.DeleteFiles);
        var withClear = FixPlan.Build(item, ["restart", "clear-recent"]);
        Assert.Contains(withClear, x => x is { Kind: FixStepKind.StopExplorer });
        Assert.Contains(withClear, x => x is { Kind: FixStepKind.DeleteFiles, Path: @"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations" } && x.Patterns.SequenceEqual(["*.automaticDestinations-ms"]));
        Assert.Contains(withClear, x => x is { Kind: FixStepKind.StartExplorer, Always: true });

        Assert.True(FixGuard.AllowsDelete(FixScope.User, @"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations", "*.automaticDestinations-ms"));
        Assert.False(FixGuard.AllowsDelete(FixScope.User, @"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations", "*"));
        Assert.False(FixGuard.AllowsDelete(FixScope.Machine, @"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations", "*.automaticDestinations-ms"));
    }

    [Fact]
    public void AccountSignInRestartsServicesByDefaultUsesSince7ForAadLogAndNeverDeletesCredentials()
    {
        var item = Fix("fix-account-sign-in");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.True(item.Options.Single(x => x.Id == "restart").Default);
        Assert.False(item.Options.Single(x => x.Id == "enable").Default);
        Assert.False(item.Options.Single(x => x.Id == "reregister").Default);

        var check = Script(Step("fix-account-sign-in", "check"));
        foreach (var part in new[] { "TokenBroker", "wlidsvc", "Microsoft.AAD.BrokerPlugin", "Microsoft.Windows.CloudExperienceHost", "TLS 1.2", "login.microsoftonline.com", "0x80190001", "0x800704cf", "0x80070426", "1001", "caa50021", "caa2000b", "StartTime = (since 7)" })
            Assert.Contains(part, check);

        Assert.Equal("Manual", FixGuard.DefaultStartupType("TokenBroker"));
        Assert.Equal("Manual", FixGuard.DefaultStartupType("wlidsvc"));
        Assert.True(FixGuard.AllowsStop("TokenBroker"));
        Assert.True(FixGuard.AllowsStop("wlidsvc"));

        var register = Step("fix-account-sign-in", "register-sign-in-apps");
        Assert.Equal("check-packages|verify-services|@reregister", register.If);
        Assert.DoesNotContain("Reset-AppxPackage", Script(register));
    }

    [Fact]
    public void WebView2RestartsByDefaultChecksGuidVersionAndGpuAndGuidesDownloadWhenMissing()
    {
        var item = Fix("repair-webview2");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.True(item.Options.Single(x => x.Id == "restart").Default);

        var check = Script(Step("repair-webview2", "check"));
        foreach (var part in new[] { "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}", "msedgewebview2.exe", "edgeupdate", "edgeupdatem", "Get-PnpDevice -Class Display", "Microsoft.EdgeWebView2Runtime", "period 7" })
            Assert.Contains(part, check);
        Assert.Contains("Microsoft.EdgeWebView2Runtime", Script(Step("repair-webview2", "restart-webview2")));
    }

    [Fact]
    public void FileAssociationsIsReadOnlyCombinesBrokenTypesIntoOneFindingAndDirectsToSettings()
    {
        var item = Fix("fix-file-associations");
        Assert.Equal(FixScope.User, item.Scope);
        var step = Assert.Single(item.Steps);
        Assert.Equal(FixPhase.Check, step.Phase);
        Assert.True(step.Scan);
        var script = Script(step);
        foreach (var part in new[] { "UserChoiceLatest", "UserChoice", "exefile", "lnkfile", "Settings > Apps > Default apps", "friendlyApp", "joinList" })
            Assert.Contains(part, script);
    }

    [Fact]
    public void TheAppsServicesAreOnTheListAndNothingElseIs()
    {
        foreach (var service in new[] { "InstallService", "ClipSVC", "AppXSvc", "GamingServices", "GamingServicesNet", "XblAuthManager", "XblGameSave", "XboxNetApiSvc", "TokenBroker", "wlidsvc" })
            Assert.True(FixGuard.AllowsService(service), service);
        foreach (var manual in new[] { "TokenBroker", "wlidsvc", "XblAuthManager", "XblGameSave", "XboxNetApiSvc" })
            Assert.Equal("Manual", FixGuard.DefaultStartupType(manual));
        Assert.False(FixGuard.AllowsService("TrustedInstaller"));
        Assert.False(FixGuard.AllowsService("wuauserv2"));
    }

    [Fact]
    public void EveryFamilyNameUsedForRegistrationIsAWindowsAppAndMatchesThePackageItIsMeantFor()
    {
        var all = string.Join('\n', AppsScripts().Select(x => x.Script));
        var families = Regex.Matches(all, @"-MainPackage\s+([A-Za-z]+(?:\.[A-Za-z]+)+)_([a-z0-9]{13})\b").ToList();
        Assert.NotEmpty(families);
        foreach (Match family in families) Assert.Equal("8wekyb3d8bbwe", family.Groups[2].Value);
        Assert.Equal(["Microsoft.DesktopAppInstaller", "Microsoft.SecHealthUI"], families.Select(x => x.Groups[1].Value).Distinct().Order().ToArray());
        var store = Script(Step("reset-store", "register-store"));
        Assert.Contains("Microsoft.WindowsStore_8wekyb3d8bbwe", store);
        Assert.Contains("Microsoft.StorePurchaseApp_8wekyb3d8bbwe", store);
    }
}
