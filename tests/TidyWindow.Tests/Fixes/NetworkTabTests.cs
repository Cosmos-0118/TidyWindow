using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Network tab of Fixes: every fix's check-repair-verify ladder, gating, safety boundaries and guard rules.</summary>
public sealed class NetworkTabTests
{
    private static FixItem Item(FixScope scope, params FixStep[] steps) => new() { Id = "item", Name = "Item", Group = FixGroup.Network, Scope = scope, Summary = "s", Effect = "e", Steps = steps };
    private static List<string> Check(FixScope scope, params FixStep[] steps) => FixGuard.Validate([Item(scope, steps)]);
    private static FixItem Fix(string id) => FixCatalog.Load().Single(x => x.Id == id);
    private static string Script(FixStep step) => step.Args[^1];
    private const string InternetSettings = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [Fact]
    public void TheNetworkTabHasElevenFixes()
    {
        Assert.Equal(
            ["clear-network-shares", "clear-proxy", "diagnose-network", "diagnose-slow-internet", "fix-network-discovery", "refresh-network", "repair-tcp-settings", "repair-vpn", "reset-dns", "reset-network", "restart-wifi-services"],
            FixCatalog.Load().Where(x => x.Group == FixGroup.Network).Select(x => x.Id).Order().ToArray());
    }

    [Fact]
    public async Task RefreshRunsLightStepsFirstAndEscalatesToAdapterRestartOnlyWhenStillNeededOrTicked()
    {
        var item = Fix("refresh-network");
        var steps = item.Steps;
        var lightRenew = steps.Single(x => x.Id == "get-a-new-ip-address");
        var restart = steps.Single(x => x.Id == "restart-the-network-adapters");
        var postRestartRenew = steps.Single(x => x.Id == "renew-after-adapter-restart");
        Assert.True(lightRenew.Always, "a stopped fix must not leave the PC without an address");
        Assert.True(postRestartRenew.Always, "a stopped fix after adapter restart must still renew");
        Assert.Equal("verify-after-refresh|@adapters", restart.If);
        Assert.True(Array.IndexOf(steps, restart) < Array.IndexOf(steps, postRestartRenew));

        // When verify-after-refresh passes, the adapter is NOT restarted.
        var okExec = new ScriptedExecutor();
        await new FixRunner(okExec).RunAsync(item, ["renew"], new Collector(), CancellationToken.None);
        Assert.DoesNotContain(restart.Title, okExec.Ran);
        Assert.Contains(lightRenew.Title, okExec.Ran);

        // When verify-after-refresh fails, the adapter restarts and renews again, then verifies once more.
        var failExec = new ScriptedExecutor { Codes = { [steps.Single(x => x.Id == "verify-after-refresh").Title] = 1 } };
        await new FixRunner(failExec).RunAsync(item, ["renew"], new Collector(), CancellationToken.None);
        Assert.Contains(restart.Title, failExec.Ran);
        Assert.Contains(postRestartRenew.Title, failExec.Ran);
        Assert.Contains(steps.Single(x => x.Id == "verify-final").Title, failExec.Ran);

        // When the adapters option is ticked, the adapter restarts even if verify-after-refresh passed.
        var forcedExec = new ScriptedExecutor();
        await new FixRunner(forcedExec).RunAsync(item, ["renew", "adapters"], new Collector(), CancellationToken.None);
        Assert.Contains(restart.Title, forcedExec.Ran);
    }

    [Fact]
    public void AnAdapterThatIsStuckDisconnectedIsRestartedTooAndFixedIpsAreNeverCleared()
    {
        var script = Script(Fix("refresh-network").Steps.Single(x => x.Id == "restart-the-network-adapters"));
        Assert.Contains("-Physical", script);
        Assert.Contains("'Disconnected'", script);
        Assert.Contains("$_.Status -eq 'Up' -or $_.Status -eq 'Disconnected'", script);
        Assert.Contains("is switched off, so it was not restarted", script);
        Assert.DoesNotContain("Enable-NetAdapter", script);
        Assert.DoesNotContain("Remove-NetIPAddress", script);
        Assert.DoesNotContain("Set-NetIPInterface", script);
        Assert.Contains("catch", script);
        Assert.Contains("did not reconnect", script);
    }

    [Fact]
    public void TheRefreshChecksPhysicalAdaptersOnlyAndUsesTheSameScriptForCheckAndVerify()
    {
        var item = Fix("refresh-network");
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        var verifications = item.Steps.Where(x => x.Phase == FixPhase.Verify).ToArray();
        Assert.Equal(2, verifications.Length);
        Assert.All(verifications, x => Assert.Equal(check.Script, x.Script));
        var script = Script(check);
        Assert.Contains("-Physical", script);
        Assert.Contains("$_.Status -eq 'Up'", script);
        Assert.Contains("169.254.", script);
        Assert.Contains(1, check.Warn);
        Assert.True(check.Optional);
    }

    [Fact]
    public void TheRefreshAlsoClearsTheIpv6AndNetBiosCaches()
    {
        var steps = Fix("refresh-network").Steps;
        Assert.Contains(steps, x => x.File == "netsh.exe" && x.Args.SequenceEqual(["interface", "ipv6", "delete", "neighbors"]));
        Assert.Contains(steps, x => x.File == "nbtstat.exe" && x.Args.SequenceEqual(["-R"]));
    }

    [Fact]
    public void NbtstatMayOnlyPurgeTheNameCache()
    {
        Assert.Empty(Check(FixScope.Machine, new FixStep { Title = "t", File = "nbtstat.exe", Args = ["-R"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "nbtstat.exe", Args = ["-RR"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "nbtstat.exe", Args = ["-c"] }));
    }

    [Fact]
    public async Task TheProxyFixClearsOnlyDeadProxiesByDefaultAndOnlyTouchesTheThreeUserValues()
    {
        var item = Fix("clear-proxy");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        var changes = item.Steps.Where(x => x.Kind is FixStepKind.SetRegistry or FixStepKind.DeleteRegistry).ToList();
        Assert.Equal([("ProxyEnable", FixStepKind.SetRegistry), ("ProxyServer", FixStepKind.DeleteRegistry), ("AutoConfigURL", FixStepKind.DeleteRegistry)], changes.Select(x => (x.Name, x.Kind)).ToArray());
        Assert.All(changes, x => Assert.Equal(InternetSettings, x.Path));
        Assert.Equal(0, changes[0].Data);
        Assert.DoesNotContain(item.Steps, x => x.File is "net.exe" or "netsh.exe");

        // Healthy PC or working proxy (check exits 0): registry steps are skipped unless force is ticked.
        var healthy = new ScriptedExecutor();
        await new FixRunner(healthy).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.DoesNotContain(changes[0].Title, healthy.Ran);

        // The proxy address and the setup script are repaired apart: a dead one never takes a working one with it.
        string Title(string id) => item.Steps.Single(x => x.Id == id).Title;
        async Task<string[]> Changed(string dead)
        {
            var executor = new ScriptedExecutor { Codes = { [item.Steps[0].Title] = 1, [Title(dead)] = 1 } };
            await new FixRunner(executor).RunAsync(item, [], new Collector(), CancellationToken.None);
            return changes.Where(x => executor.Ran.Contains(x.Title)).Select(x => x.Name).ToArray();
        }
        Assert.Equal(["ProxyEnable", "ProxyServer"], await Changed("check-manual-proxy"));
        Assert.Equal(["AutoConfigURL"], await Changed("check-setup-script"));

        // Working proxy with force option: all three registry steps run.
        var forced = new ScriptedExecutor();
        await new FixRunner(forced).RunAsync(item, ["force"], new Collector(), CancellationToken.None);
        Assert.All(changes, c => Assert.Contains(c.Title, forced.Ran));
    }

    [Fact]
    public void TheRegistryRulesAllowOnlyTheProxyValuesForTheCurrentUser()
    {
        Assert.Empty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.SetRegistry, Path = InternetSettings, Name = "ProxyEnable", Data = 0 }));
        Assert.Empty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = InternetSettings, Name = "ProxyServer" }));
        Assert.Empty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = InternetSettings, Name = "AutoConfigURL" }));
        Assert.NotEmpty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.SetRegistry, Path = InternetSettings, Name = "ProxyEnable", Data = 1 }));
        Assert.NotEmpty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = InternetSettings, Name = "ProxyOverride" }));
        Assert.NotEmpty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", Name = "ProxyServer" }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = InternetSettings, Name = "ProxyServer" }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.SetRegistry, Path = InternetSettings, Name = "ProxyEnable", Data = 0 }));
        Assert.Equal($@"Remove {InternetSettings}\ProxyServer", FixPlan.Describe(new FixStep { Title = "t", Kind = FixStepKind.DeleteRegistry, Path = InternetSettings, Name = "ProxyServer" }));
    }

    [Fact]
    public void TheProxyFixChecksPortAndPacReachabilityAndVerifiesThroughSystemProxy()
    {
        var steps = Fix("clear-proxy").Steps;
        var check = steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        var script = Script(check);
        Assert.Contains("ProxyServer", script);
        Assert.Contains("AutoConfigURL", script);
        Assert.Contains("HTTPS_PROXY", script);
        Assert.Contains("testProxyPort", script);
        Assert.Contains("httpProbe", script);
        Assert.Contains("GetSystemWebProxy", script);
        Assert.Equal(check.Script, steps[^1].Script);
        Assert.Equal(FixPhase.Verify, steps[^1].Phase);
    }

    [Fact]
    public async Task TheNetworkStackResetSaysWhatWillBeLostAndThenDoesWhatWasConfirmed()
    {
        var item = Fix("reset-network");
        var option = item.Options.Single(x => x.Id == "proxy");
        Assert.Contains("Windows Update", option.Detail);
        Assert.Contains("stuck proxy", option.Detail);
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.False(check.Scan, "heavy reset should not run in routine scans");
        Assert.Contains("Protocol_Catalog9", Script(check));
        Assert.Contains("NameSpace_Catalog5", Script(check));
        Assert.Contains("4d36e974-e325-11ce-bfc1-08002be10318", Script(check));
        // The person picked a reset and confirmed it, so it is done even when the check finds nothing: what is written down first is what to enter again.
        Assert.Equal(FixRisk.Careful, item.Risk);
        var executor = new ScriptedExecutor();
        await new FixRunner(executor).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Equal(["check-stack", "reset-the-winsock-catalog", "reset-the-tcp-ip-settings", "clear-the-dns-cache", "verify-stack"], item.Steps.Where(x => executor.Ran.Contains(x.Title)).Select(x => x.Id));
        Assert.Equal(FixPhase.Verify, item.Steps[^1].Phase);
    }

    [Fact]
    public void DiscoveryRestartsAllFourServicesInDependencyOrderAndChecksSmb24H2WithoutWeakeningSecurity()
    {
        var item = Fix("fix-network-discovery");
        var steps = item.Steps;
        string[] Names(FixStepKind kind) => steps.Where(x => x.Kind == kind).Select(x => x.Service).ToArray();
        Assert.Equal(["upnphost", "SSDPSRV", "FDResPub", "fdPHost"], Names(FixStepKind.StopService));
        Assert.Equal(["fdPHost", "FDResPub", "SSDPSRV", "upnphost"], Names(FixStepKind.StartService));
        Assert.All(steps.Where(x => x.Kind == FixStepKind.StartService), x => Assert.True(x.Always, x.Title));
        Assert.All(steps.Where(x => x.Kind is FixStepKind.StopService or FixStepKind.StartService), x => Assert.Equal("", x.If));
        foreach (var step in steps.Where(x => x.Kind is FixStepKind.StopService or FixStepKind.StartService && x.Service is "SSDPSRV" or "upnphost")) Assert.Equal("devices", step.When);
        Assert.All(steps.Where(x => x.Kind == FixStepKind.StartService && x.Service is "SSDPSRV" or "upnphost"), x => Assert.Contains(FixSupport.ServiceDisabled, x.Warn));
        Assert.All(steps.Where(x => x.Kind == FixStepKind.StartService && x.Service is "fdPHost" or "FDResPub"), x => Assert.DoesNotContain(FixSupport.ServiceDisabled, x.Warn));

        var check = steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.False(check.Scan, "Public networks and stopped discovery services are normal on PCs that do not share files");
        Assert.Equal(check.Script, steps[^1].Script);
        Assert.Equal(FixPhase.Verify, steps[^1].Phase);
        var script = Script(check);
        Assert.Contains("since", script);
        Assert.Contains("Get-SmbClientConfiguration", script);
        Assert.Contains("31017", script);
        Assert.Contains("31010", script);
        Assert.Contains("RequireSecuritySignature", script);
        Assert.DoesNotContain("Set-SmbClientConfiguration", script);
    }

    [Fact]
    public void DiscoveryChecksTheNetworkTypeFirstAndOnlyChangesItWhenAsked()
    {
        var item = Fix("fix-network-discovery");
        Assert.DoesNotContain("private", FixPlan.DefaultOptions(item));
        Assert.DoesNotContain("enable", FixPlan.DefaultOptions(item));
        Assert.Contains("devices", FixPlan.DefaultOptions(item));
        var withoutOptions = FixPlan.Build(item, FixPlan.DefaultOptions(item));
        Assert.DoesNotContain(withoutOptions, x => x.File == "powershell.exe" && Script(x).Contains("Set-NetConnectionProfile"));
        var check = withoutOptions[0];
        Assert.Contains("Get-NetConnectionProfile", Script(check));
        Assert.Contains("'Public'", Script(check));
        Assert.Contains(1, check.Warn);
        var change = FixPlan.Build(item, ["private"]).Single(x => x.File == "powershell.exe" && Script(x).Contains("Set-NetConnectionProfile"));
        Assert.Contains("-NetworkCategory Private", Script(change));
        Assert.Contains("-eq 'Public'", Script(change));
    }

    [Fact]
    public void TheDiscoveryFixTurnsServicesOnOnlyWhenAskedAndOnlyToManual()
    {
        Assert.DoesNotContain(FixCatalog.Load().SelectMany(x => x.Steps), x => x.File == "powershell.exe" && Script(x).Contains("Set-Service"));
        var turnOn = Fix("fix-network-discovery").Steps.Where(x => x.Kind == FixStepKind.EnableService).ToList();
        Assert.Equal(["fdPHost", "FDResPub", "SSDPSRV", "upnphost"], turnOn.Select(x => x.Service).ToArray());
        Assert.All(turnOn, x => { Assert.Equal("enable", x.When); Assert.Equal("Manual", FixGuard.DefaultStartupType(x.Service)); });
    }

    [Fact]
    public void NoFixChangesTheFirewall()
    {
        foreach (var cmdlet in new[] { "Set-NetFirewallRule", "New-NetFirewallRule", "Remove-NetFirewallRule", "Enable-NetFirewallRule", "Disable-NetFirewallRule", "Set-NetFirewallProfile" })
            Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", $"NetSecurity\\{cmdlet} -Name x"] }));
        Assert.Empty(Check(FixScope.Machine, new FixStep { Title = "t", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "NetSecurity\\Get-NetFirewallRule -Group 'x'"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = ["advfirewall", "reset"] }));
    }

    [Fact]
    public async Task TheWifiFixLaddersServicesThenAdapterAndNeverStopsNetprofm()
    {
        var item = Fix("restart-wifi-services");
        var steps = item.Steps;
        Assert.Equal(["WlanSvc", "NlaSvc"], steps.Where(x => x.Kind == FixStepKind.StopService).Select(x => x.Service).ToArray());
        Assert.Equal(["NlaSvc", "Wcmsvc", "WlanSvc"], steps.Where(x => x.Kind == FixStepKind.StartService).Select(x => x.Service).ToArray());
        Assert.All(steps.Where(x => x.Kind == FixStepKind.StartService), x => Assert.True(x.Always, x.Title));
        Assert.False(FixGuard.AllowsService("netprofm"));
        Assert.DoesNotContain(steps, x => x.Service == "netprofm");

        // Light service restart runs whenever the user runs the fix; heavier Wi-Fi adapter bounce stays gated on verify-after-services|@adapter.
        var healthy = new ScriptedExecutor();
        await new FixRunner(healthy).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Contains(steps.Single(x => x.Id == "stop-wlan-autoconfig").Title, healthy.Ran);
        Assert.DoesNotContain(steps.Single(x => x.Id == "turn-the-wi-fi-adapter-off-and-on").Title, healthy.Ran);
        // Verification reuses check-wifi and scopes logs via since so historical events before the fix started are never counted.
        Assert.Equal(steps[0].Script, steps.Single(x => x.Id == "verify-after-services").Script);
        Assert.Contains("since", Script(steps[0]));

        // Verify after services still fails: escalates to Wi-Fi adapter bounce and final verification.
        var escalated = new ScriptedExecutor { Codes = { [steps[0].Title] = 1, [steps.Single(x => x.Id == "verify-after-services").Title] = 1 } };
        await new FixRunner(escalated).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Contains(steps.Single(x => x.Id == "turn-the-wi-fi-adapter-off-and-on").Title, escalated.Ran);
        Assert.Contains(steps.Single(x => x.Id == "verify-final").Title, escalated.Ran);
    }

    [Fact]
    public void TheSharesFixChecksDisconnectsWithoutForgettingMappedDrivesAndVerifies()
    {
        var item = Fix("clear-network-shares");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.Equal(FixPhase.Check, item.Steps[0].Phase);
        Assert.Equal(FixPhase.Verify, item.Steps[^1].Phase);
        Assert.Equal(item.Steps[0].Script, item.Steps[^1].Script);
        var disconnect = item.Steps.Single(x => x.Id == "disconnect-the-network-folders");
        Assert.Equal("", disconnect.If);
        var script = Script(disconnect);
        Assert.Contains("SmbShare\\Remove-SmbMapping", script);
        Assert.Contains("SmbShare\\Get-SmbMapping", script);
        Assert.DoesNotContain("UpdateProfile", script);
        Assert.DoesNotContain("net use", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cmdkey", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheDownloadSpeedFixChecksNumericTcpPropertiesAndChangesOnlyWrongValues()
    {
        var item = Fix("repair-tcp-settings");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        Assert.Equal(FixRestart.Never, item.Restart);

        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        Assert.Equal(check.Script, item.Steps[^1].Script);
        Assert.Equal(FixPhase.Verify, item.Steps[^1].Phase);
        var checkScript = Script(check);
        Assert.Contains("Get-NetTCPSetting", checkScript);
        Assert.Contains("AutoTuningLevelLocal", checkScript);
        Assert.Contains("ScalingHeuristics", checkScript);
        Assert.Contains("Get-NetOffloadGlobalSetting", checkScript);
        Assert.Contains("NetworkThrottlingIndex", checkScript);
        Assert.Contains("TcpAckFrequency", checkScript);
        Assert.Contains("TCPNoDelay", checkScript);
        Assert.DoesNotContain("netsh", checkScript);

        var sets = item.Steps.Where(x => x.Args.Contains("set")).Select(x => string.Join(' ', x.Args)).ToArray();
        Assert.Equal(["int tcp set global autotuninglevel=normal", "int tcp set heuristics disabled", "int tcp set global rss=enabled"], sets);

        // If only RSS is wrong, ONLY rss=enabled runs; autotuning and heuristics are skipped.
        var rssOnly = new ScriptedExecutor
        {
            Codes =
            {
                [item.Steps.Single(x => x.Id == "check-tcp").Title] = 1,
                [item.Steps.Single(x => x.Id == "check-rss").Title] = 1
            }
        };
        await new FixRunner(rssOnly).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.DoesNotContain(item.Steps.Single(x => x.Id == "turn-receive-window-auto-tuning-back-to-normal").Title, rssOnly.Ran);
        Assert.DoesNotContain(item.Steps.Single(x => x.Id == "turn-off-window-scaling-heuristics").Title, rssOnly.Ran);
        Assert.Contains(item.Steps.Single(x => x.Id == "turn-receive-side-scaling-on").Title, rssOnly.Ran);

        // The slow settings are still refused by the guard.
        foreach (var bad in new[] { "autotuninglevel=disabled", "autotuninglevel=restricted", "rss=disabled", "rsc=disabled", "chimney=enabled" })
            Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = ["int", "tcp", "set", "global", bad] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = ["int", "tcp", "set", "heuristics", "enabled"] }));
    }

    [Fact]
    public async Task TheVpnFixChecksServicesMiniportsNatSettingAndRasClientEventsAndOnlyRepairsWhenNeeded()
    {
        var item = Fix("repair-vpn");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        Assert.Equal(check.Script, item.Steps[^1].Script);
        Assert.Equal(FixPhase.Verify, item.Steps[^1].Phase);
        Assert.Contains("since", Script(check));

        var script = Script(check);
        foreach (var token in new[] { "RasMan", "IKEEXT", "PolicyAgent", "SstpSvc", "WAN Miniport", "RasClient", "20227", "809", "789", "800", "868", "691", "AssumeUDPEncapsulationContextOnSendRule" })
            Assert.Contains(token, script);
        // L2TP behind NAT registry value is reported only, never modified.
        Assert.DoesNotContain(item.Steps, x => x.Kind is FixStepKind.SetRegistry or FixStepKind.DeleteRegistry);

        // Services stop in dependency order (RasMan before SstpSvc) and start in reverse order with Always=true.
        Assert.Equal(["RasMan", "SstpSvc", "PolicyAgent", "IKEEXT"], item.Steps.Where(x => x.Kind == FixStepKind.StopService).Select(x => x.Service).ToArray());
        Assert.Equal(["IKEEXT", "PolicyAgent", "SstpSvc", "RasMan"], item.Steps.Where(x => x.Kind == FixStepKind.StartService).Select(x => x.Service).ToArray());
        Assert.All(item.Steps.Where(x => x.Kind == FixStepKind.StartService), x => Assert.True(x.Always, x.Title));

        // Light VPN service restart runs whenever invoked; heavier WAN Miniport PnP repair stays gated on check-vpn.
        var healthy = new ScriptedExecutor();
        await new FixRunner(healthy).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Contains(item.Steps.Single(x => x.Id == "stop-rasman").Title, healthy.Ran);
        Assert.DoesNotContain(item.Steps.Single(x => x.Id == "repair-wan-miniports").Title, healthy.Ran);

        var broken = new ScriptedExecutor { Codes = { [check.Title] = 1 } };
        await new FixRunner(broken).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Contains(item.Steps.Single(x => x.Id == "repair-wan-miniports").Title, broken.Ran);
    }

    [Fact]
    public void TheSlowInternetDiagnosisIsReadOnlyAndChecksEveryBottleneckWithoutDownloadingFiles()
    {
        var item = Fix("diagnose-slow-internet");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        var step = Assert.Single(item.Steps);
        Assert.Equal(FixPhase.Check, step.Phase);
        Assert.Contains(1, step.Warn);
        var script = Script(step);
        foreach (var token in new[] { "ReceiveLinkSpeed", "GetSignalBars", "1.1.1.1", "Get-NetTCPSetting", "Get-NetOffloadGlobalSetting", "Get-DeliveryOptimizationStatus", "Get-BitsTransfer", "GetSystemWebProxy", "Verdict" })
            Assert.Contains(token, script);
        Assert.DoesNotContain("Start-BitsTransfer", script);
        Assert.DoesNotContain("Invoke-WebRequest", script);
        Assert.Empty(FixGuard.Validate(FixCatalog.Load()));
    }

    [Fact]
    public void TheNewNetworkReportsAreReadOnly()
    {
        foreach (var args in new[] { new[] { "wlan", "show", "interfaces" }, ["int", "tcp", "show", "global"], ["int", "tcp", "show", "heuristics"] })
            Assert.Empty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = args }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = ["wlan", "delete", "profile", "name=*"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "netsh.exe", Args = ["wlan", "show", "profiles", "key=clear"] }));
    }

    [Fact]
    public void EveryNetworkFixThatNeedsAdministratorRightsIsAWholePcFix()
    {
        foreach (var id in new[] { "refresh-network", "reset-network", "reset-dns", "fix-network-discovery", "restart-wifi-services", "repair-tcp-settings", "repair-vpn" })
            Assert.Equal(FixScope.Machine, Fix(id).Scope);
        foreach (var id in new[] { "clear-proxy", "clear-network-shares", "diagnose-network", "diagnose-slow-internet" })
            Assert.Equal(FixScope.User, Fix(id).Scope);
    }
}
