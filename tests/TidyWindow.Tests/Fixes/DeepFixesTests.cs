using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The deeper sound, Bluetooth, device and network fixes: turning a disabled service back on (only ever behind an option that starts off), the Core Audio
/// probe, the DNS and Wi-Fi power rules, and what each upgraded fix must do so that a real fault is found instead of a false all-clear.
/// </summary>
public sealed class DeepFixesTests
{
    private static FixOption Option(string id, bool on = false) => new() { Id = id, Label = id, Default = on };
    private static FixItem Item(FixScope scope, FixOption[] options, params FixStep[] steps) => new() { Id = "item", Name = "Item", Group = FixGroup.Devices, Scope = scope, Summary = "s", Effect = "e", Options = options, Steps = steps };
    private static List<string> Check(FixScope scope, FixOption[] options, params FixStep[] steps) => FixGuard.Validate([Item(scope, options, steps)]);
    private static FixItem Fix(string id) => FixCatalog.Load().Single(x => x.Id == id);
    private static string Script(FixStep step) => step.Args[^1];
    private static FixStep PowerShell(FixItem item, string titleStart) => item.Steps.Single(x => x.File == "powershell.exe" && x.Title.StartsWith(titleStart, StringComparison.Ordinal));
    private static FixStep TurnOn(string service, string when = "enable") => new() { Title = "t", Kind = FixStepKind.EnableService, Service = service, When = when, Ok = [0, 4] };

    // ---------------------------------------------------------------- turning a disabled service back on

    [Fact]
    public void ATurnedOffServiceIsOnlyTurnedOnByAWholePcFixBehindAnOptionThatStartsOff()
    {
        Assert.Empty(Check(FixScope.Machine, [Option("enable")], TurnOn("bthserv")));
        // Not behind an option, behind one that starts on, behind "must be off", or in a fix for the current user: refused. No fix changes a startup type by surprise.
        Assert.NotEmpty(Check(FixScope.Machine, [Option("enable")], TurnOn("bthserv", "")));
        Assert.NotEmpty(Check(FixScope.Machine, [Option("enable", on: true)], TurnOn("bthserv")));
        Assert.NotEmpty(Check(FixScope.Machine, [Option("enable")], TurnOn("bthserv", "!enable")));
        Assert.NotEmpty(Check(FixScope.Machine, [Option("enable")], TurnOn("bthserv", "missing")));
        Assert.NotEmpty(Check(FixScope.User, [Option("enable")], TurnOn("bthserv")));
    }

    [Fact]
    public void OnlyTheServicesOnTheListCanBeTurnedOnAndEachGetsTheStartupTypeWindowsShipsIt()
    {
        var automatic = new[] { "audiosrv", "AudioEndpointBuilder", "MMCSS", "spooler", "WlanSvc", "Dhcp", "Wcmsvc", "cryptsvc", "ShellHWDetection", "UsoSvc", "IKEEXT" };
        var manual = new[] { "bthserv", "BthAvctpSvc", "BTAGService", "fdPHost", "FDResPub", "SSDPSRV", "upnphost", "NlaSvc", "FrameServer", "FrameServerMonitor", "wuauserv", "bits", "stisvc", "GameInputSvc", "hidserv", "RasMan", "PolicyAgent", "SstpSvc" };
        Assert.All(automatic, x => Assert.Equal("Automatic", FixGuard.DefaultStartupType(x)));
        Assert.All(manual, x => Assert.Equal("Manual", FixGuard.DefaultStartupType(x)));
        // Defender, DNS Client, Plug and Play and everything else are never turned on by a fix, and a name that is not a service is refused too.
        foreach (var name in new[] { "WinDefend", "Dnscache", "PlugPlay", "DeviceInstall", "netprofm", "BluetoothUserService", "WiaRpc", "x'; Remove-Item C:\\ #", "" })
        {
            Assert.Null(FixGuard.DefaultStartupType(name));
            Assert.NotEmpty(Check(FixScope.Machine, [Option("enable")], TurnOn(name)));
        }
    }

    [Fact]
    public void DhcpWindowsConnectionManagerAndTheMultimediaSchedulerAreStartedAndNeverStopped()
    {
        foreach (var name in new[] { "Dhcp", "Wcmsvc", "MMCSS" })
        {
            Assert.True(FixGuard.AllowsService(name));
            Assert.False(FixGuard.AllowsStop(name));
            Assert.Empty(Check(FixScope.Machine, [], new FixStep { Title = "t", Kind = FixStepKind.StartService, Service = name }));
            Assert.NotEmpty(Check(FixScope.Machine, [], new FixStep { Title = "t", Kind = FixStepKind.StopService, Service = name }));
            Assert.NotEmpty(Check(FixScope.Machine, [], new FixStep { Title = "t", File = "net.exe", Args = ["stop", name, "/y"] }));
            Assert.Empty(Check(FixScope.Machine, [], new FixStep { Title = "t", File = "net.exe", Args = ["start", name] }));
            // The runner refuses it too, in case a step was built by hand.
            Assert.Throws<InvalidOperationException>(() => FixSupport.ServiceStep(new FixStepContext(Fix("restart-wifi-services"), [], 0, new FixStep { Title = "t", Kind = FixStepKind.StopService, Service = name })));
        }
        Assert.True(FixGuard.AllowsStop("WlanSvc"));
        foreach (var never in new[] { "Dnscache", "netprofm", "PlugPlay", "DeviceInstall", "BluetoothUserService", "WiaRpc", "WinDefend" }) Assert.False(FixGuard.AllowsService(never), never);
        // None of them is stopped anywhere in the catalog.
        Assert.DoesNotContain(FixCatalog.Load().SelectMany(x => x.Steps), x => x.Kind == FixStepKind.StopService && x.Service is "Dhcp" or "Wcmsvc" or "MMCSS");
    }

    [Fact]
    public void TurningAServiceOnChangesOnlyADisabledOneAndOnlyToTheNamedStartupType()
    {
        var context = new FixStepContext(Fix("restart-bluetooth"), ["enable"], 0, TurnOn("bthserv"));
        var run = FixSupport.EnableServiceStep(context).Step;
        Assert.Equal("powershell.exe", run.File);
        Assert.Equal(FixEncoding.Utf8, run.Encoding);
        var script = Script(run);
        Assert.Contains("Set-Service -Name 'bthserv' -StartupType Manual", script);
        Assert.Contains("-ne 'Disabled'", script);
        Assert.Contains("is already turned on", script);
        Assert.Contains($"exit {FixSupport.ServiceMissing}", script);
        Assert.Empty(Check(FixScope.Machine, [], new FixStep { Title = "t", File = "powershell.exe", Args = run.Args }));
        Assert.Contains("-StartupType Automatic", Script(FixSupport.EnableServiceStep(context with { Step = TurnOn("audiosrv") }).Step));
        Assert.Throws<InvalidOperationException>(() => FixSupport.EnableServiceStep(context with { Step = TurnOn("WinDefend") }));
        Assert.Throws<InvalidOperationException>(() => FixSupport.EnableServiceStep(context with { Step = TurnOn("x'; Remove-Item C:\\ #") }));
        Assert.Equal("Turn on the bthserv service if it is disabled (set to Manual)", FixPlan.Describe(TurnOn("bthserv")));
    }

    [Fact]
    public void AStartThatFindsADisabledServiceSaysWhereToTurnItBackOn()
    {
        var script = Script(FixSupport.ServiceStep(new FixStepContext(Fix("restart-bluetooth"), [], 0, new FixStep { Title = "t", Kind = FixStepKind.StartService, Service = "bthserv" })).Step);
        Assert.Contains("option to turn disabled services back on", script);
        Assert.Contains("services.msc", script);
    }

    [Fact]
    public void EveryServiceFixThatCanHitADisabledServiceOffersTheOption()
    {
        foreach (var id in new[] { "restart-audio", "restart-bluetooth", "restart-wifi-services", "refresh-network", "reset-network", "reset-windows-update", "fix-printing", "restart-camera", "restart-scanner", "restart-controllers", "fix-network-discovery", "repair-vpn" })
        {
            var item = Fix(id);
            var enables = item.Steps.Where(x => x.Kind == FixStepKind.EnableService).ToList();
            Assert.NotEmpty(enables);
            Assert.All(enables, x => Assert.Contains(FixGuard.Conditions(x.When), c => item.Options.Any(o => o.Id == c && !o.Default)));
            // Nothing is turned on unless the option is ticked.
            Assert.DoesNotContain(FixPlan.Build(item, FixPlan.DefaultOptions(item)), x => x.Kind == FixStepKind.EnableService);
            // The service is turned on before any step that stops or starts it, so the start that follows can work.
            foreach (var turn in enables)
            {
                var first = Array.FindIndex(item.Steps, x => x.Service == turn.Service && x.Kind is FixStepKind.StartService or FixStepKind.StopService);
                if (first >= 0) Assert.True(Array.IndexOf(item.Steps, turn) < first, $"{id}: {turn.Service}");
            }
        }
    }

    [Fact]
    public void TheFixesTheUnstickPageRunKeepNoOptionsOnByDefaultSoTheyStayFast()
    {
        foreach (var id in new[] { "restart-audio", "restart-bluetooth", "restart-camera", "fix-printing", "rescan-devices" })
            Assert.Empty(FixPlan.DefaultOptions(Fix(id)));
    }

    [Fact]
    public void AStepCanNeedSeveralOptionsAtOnce()
    {
        var item = Item(FixScope.Machine, [Option("a"), Option("b")], new FixStep { Title = "both", File = "ipconfig.exe", Args = ["/flushdns"], When = "a+b" }, new FixStep { Title = "a but not b", File = "ipconfig.exe", Args = ["/flushdns"], When = "a+!b" });
        Assert.Empty(FixGuard.Validate([item]));
        Assert.Empty(FixPlan.Build(item, []));
        Assert.Equal(["a but not b"], FixPlan.Build(item, ["a"]).Select(x => x.Title).ToArray());
        Assert.Equal(["both"], FixPlan.Build(item, ["a", "b"]).Select(x => x.Title).ToArray());
        Assert.NotEmpty(Check(FixScope.Machine, [Option("a")], new FixStep { Title = "t", File = "ipconfig.exe", Args = ["/flushdns"], When = "a+missing" }));
        // Bluetooth services are only turned on when both the enable and the Bluetooth option are ticked.
        var audio = Fix("restart-audio");
        Assert.DoesNotContain(FixPlan.Build(audio, ["enable"]), x => x.Service == "bthserv" && x.Kind == FixStepKind.EnableService);
        Assert.Contains(FixPlan.Build(audio, ["enable", "bluetooth"]), x => x.Service == "bthserv" && x.Kind == FixStepKind.EnableService);
        Assert.DoesNotContain(FixPlan.Build(audio, ["bluetooth"]), x => x.Kind == FixStepKind.EnableService);
    }

    // ---------------------------------------------------------------- the guard's other new rules

    [Fact]
    public void TheDnsClientModuleIsAllowedAndStillHasToBeNamed()
    {
        Assert.Empty(Check(FixScope.Machine, [], new FixStep { Title = "t", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", @"DnsClient\Resolve-DnsName -Name 'x' -Type A -DnsOnly; DnsClient\Set-DnsClientServerAddress -InterfaceIndex 1 -ResetServerAddresses"] }));
        Assert.NotEmpty(Check(FixScope.Machine, [], new FixStep { Title = "t", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "Resolve-DnsName -Name x"] }));
    }

    [Fact]
    public void WifiPowerSavingCanOnlyBeSetToMaximumPerformanceForThePlanInUse()
    {
        const string group = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", setting = "12bbebe6-58d6-4636-95bb-3217ef867c1a";
        FixStep Power(params string[] args) => new() { Title = "t", File = "powercfg.exe", Args = args };
        Assert.Empty(Check(FixScope.Machine, [], Power("/query", "SCHEME_CURRENT", group, setting)));
        Assert.Empty(Check(FixScope.Machine, [], Power("/setacvalueindex", "SCHEME_CURRENT", group, setting, "0")));
        Assert.Empty(Check(FixScope.Machine, [], Power("/setdcvalueindex", "SCHEME_CURRENT", group, setting, "0")));
        // Another value, another plan, another setting, or deleting a plan: refused.
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/setacvalueindex", "SCHEME_CURRENT", group, setting, "3")));
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/setdcvalueindex", "SCHEME_CURRENT", group, setting, "1")));
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/setacvalueindex", "381b4222-f694-41f0-9685-ff5bb260df2e", group, setting, "0")));
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/setacvalueindex", "SCHEME_CURRENT", group, "48e6b7a6-50f5-4782-a5d4-53bb8f07e226", "0")));
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/setacvalueindex", "SCHEME_CURRENT", "2a737441-1930-4402-8d77-b2bebba308a3", setting, "0")));
        Assert.NotEmpty(Check(FixScope.Machine, [], Power("/delete", "SCHEME_CURRENT")));
    }

    [Fact]
    public void AudioStepsAreAllowedWhereTheyAreSafe()
    {
        var inspect = new FixStep { Title = "t", Kind = FixStepKind.InspectAudio };
        Assert.Empty(Check(FixScope.User, [], inspect));
        Assert.Empty(Check(FixScope.Machine, [], inspect));
        var unmute = new FixStep { Title = "t", Kind = FixStepKind.UnmuteAudio, When = "unmute" };
        Assert.Empty(Check(FixScope.User, [Option("unmute")], unmute));
        // The sound devices belong to the signed-in user, and nothing may be unmuted by surprise.
        Assert.NotEmpty(Check(FixScope.Machine, [Option("unmute")], unmute));
        Assert.NotEmpty(Check(FixScope.User, [Option("unmute", on: true)], unmute));
        Assert.NotEmpty(Check(FixScope.User, [Option("unmute")], new FixStep { Title = "t", Kind = FixStepKind.UnmuteAudio }));
        Assert.StartsWith("Read the default sound devices", FixPlan.Describe(inspect));
        Assert.StartsWith("Unmute the default sound device", FixPlan.Describe(unmute));
    }

    // ---------------------------------------------------------------- the Core Audio report

    private static AudioEndpoint Playback(string name, AudioState state = AudioState.Active, bool? muted = false, double? volume = 0.5, bool isDefault = false) => new(name, name, AudioFlow.Playback, state, muted, volume, isDefault);
    private static AudioEndpoint Recording(string name, AudioState state = AudioState.Active, bool isDefault = false) => new(name, name, AudioFlow.Recording, state, state == AudioState.Active ? false : null, state == AudioState.Active ? 0.8 : null, isDefault);

    [Fact]
    public void ARunningSpeakerThatIsNotMutedIsFine()
    {
        var (code, lines) = AudioReport.Describe(new([Playback("Speakers", isDefault: true), Recording("Microphone", isDefault: true)]));
        Assert.Equal(0, code);
        Assert.Contains("Default playback device: Speakers", lines);
        Assert.Contains(lines, x => x.Contains("Volume 50%, not muted"));
        Assert.Contains(lines, x => x.StartsWith("Default recording device: Microphone", StringComparison.Ordinal));
    }

    [Fact]
    public void AMutedOrSilentDefaultDeviceIsWorthALookNotAProblem()
    {
        foreach (var (device, words) in new[] { (Playback("Headphones", muted: true, isDefault: true), "is muted"), (Playback("Headphones", volume: 0, isDefault: true), "is at 0%") })
        {
            var (code, lines) = AudioReport.Describe(new([device]));
            // Someone may have muted it on purpose, so a scan stays quiet about it.
            Assert.Equal(0, code);
            var finding = Assert.Single(lines.Select(FixReport.Parse).OfType<FixFinding>());
            Assert.Equal(FixFindingKind.Maybe, finding.Kind);
            Assert.Contains(words, finding.Text);
            Assert.Equal(["unmute"], finding.Options!);
        }
        // A device that is not the default being muted is nothing to mention.
        var fine = AudioReport.Describe(new([Playback("Speakers", isDefault: true), Playback("Other", muted: true, volume: 0)]));
        Assert.Equal(FixFindingKind.Good, Assert.Single(fine.Lines.Select(FixReport.Parse).OfType<FixFinding>()).Kind);
    }

    [Fact]
    public void SoundSentToAScreenOrAVirtualCableIsPointedOut()
    {
        foreach (var chosen in new[] { Playback("Monitor", isDefault: true) with { Form = AudioReport.ScreenForm }, Playback("CABLE Input (VB-Audio Virtual Cable)", isDefault: true) })
        {
            var (code, lines) = AudioReport.Describe(new([chosen, Playback("Speakers")]));
            Assert.Equal(0, code);
            Assert.Contains(lines.Select(FixReport.Parse).OfType<FixFinding>(), x => x.Kind == FixFindingKind.Maybe && x.Text.Contains("not to Speakers"));
        }
        // A screen with nothing else to play through is simply where the sound goes.
        var only = AudioReport.Describe(new([Playback("Monitor", isDefault: true) with { Form = AudioReport.ScreenForm }]));
        Assert.DoesNotContain(only.Lines, x => x.StartsWith("::maybe", StringComparison.Ordinal));
    }

    [Fact]
    public void NoActivePlaybackDeviceExplainsAnUnpluggedJackAndASwitchedOffDevice()
    {
        var (code, lines) = AudioReport.Describe(new([Playback("Headphones (Realtek)", AudioState.Unplugged, null, null), Playback("Speakers", AudioState.Disabled, null, null)]));
        Assert.Equal(1, code);
        Assert.Contains(lines, x => x.StartsWith("Default playback device: none", StringComparison.Ordinal));
        Assert.Contains(lines, x => x.Contains("Unplugged") && x.Contains("push the plug in"));
        Assert.Contains(lines, x => x.Contains("switched off in Sound settings"));
        Assert.Contains(lines, x => x.Contains("Headphones (Realtek) - Unplugged"));
        Assert.Equal(1, AudioReport.Describe(new([])).Code);
        Assert.Contains(lines.Select(FixReport.Parse).OfType<FixFinding>(), x => x.Kind == FixFindingKind.Problem);
    }

    [Fact]
    public void ADisabledSoundDeviceIsWorthALookExceptStereoMixWhichWindowsShipsSwitchedOff()
    {
        var good = new[] { Playback("Speakers", isDefault: true) };
        var (code, lines) = AudioReport.Describe(new([.. good, Recording("Microphone (USB)", AudioState.Disabled)]));
        Assert.Equal(0, code);
        Assert.Contains(lines, x => x.StartsWith("::maybe::", StringComparison.Ordinal) && x.Contains("Microphone (USB)") && x.Contains("switched off"));
        foreach (var quiet in new[] { Recording("Stereo Mix (Realtek)", AudioState.Disabled), Playback("Old", AudioState.NotPresent, null, null) })
            Assert.DoesNotContain(AudioReport.Describe(new([.. good, quiet])).Lines, x => x.StartsWith("::maybe", StringComparison.Ordinal));
    }

    [Fact]
    public void AProblemReadingTheDevicesIsReportedNotHidden()
    {
        var (code, lines) = AudioReport.Describe(new([], "no audio service"));
        Assert.Equal(2, code);
        Assert.Contains("no audio service", lines[0]);
    }

    [Fact]
    public void TheCoreAudioProbeRunsOnThisPcWithoutChangingAnything()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshot = AudioProbe.Read();
        var progress = new Collector();
        var code = AudioProbe.Inspect(progress);
        // A PC without sound hardware (a build server) is a warning, not a crash; the report always says something.
        Assert.InRange(code, 0, 2);
        Assert.NotEmpty(progress.Text);
        if (snapshot.Problem is null) Assert.All(snapshot.Endpoints, x => Assert.False(string.IsNullOrWhiteSpace(x.Name)));
    }

    // ---------------------------------------------------------------- sound and wired headphones

    [Fact]
    public void TheSoundDiagnosisIsReadOnlyAndNeedsNoAdministratorRights()
    {
        var item = Fix("diagnose-audio");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        Assert.Equal(FixGroup.Devices, item.Group);
        Assert.Empty(FixPlan.DefaultOptions(item));
        var plain = FixPlan.Build(item, []);
        Assert.Equal([FixStepKind.InspectAudio, FixStepKind.Run], plain.Select(x => x.Kind).ToArray());
        // The volume is looked at again before the diagnosis, so what the diagnosis finds is not taken for something a later step settled.
        Assert.Equal([FixStepKind.InspectAudio, FixStepKind.UnmuteAudio, FixStepKind.InspectAudio, FixStepKind.Run], FixPlan.Build(item, ["unmute"]).Select(x => x.Kind).ToArray());
        Assert.All(plain, x => Assert.Contains(1, x.Warn));
        var script = Script(plain[1]);
        foreach (var change in new[] { "Set-", "Enable-", "Disable-", "Start-Service", "Stop-Service", "Restart-", "Remove-", "New-" }) Assert.DoesNotContain(change, script.Replace("Start-Sleep", ""));
        // The three layers it reports on, by name.
        foreach (var part in new[] { "audiosrv", "AudioEndpointBuilder", "MMCSS", "RtkAudUService", "WavesSysSvc", "NahimicService", "CxAudioSvc", "DEVPKEY_Device_DriverProvider", "DEVPKEY_Device_DriverVersion", "DEVPKEY_Device_DriverDate",
                     "High Definition Audio Device", "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5", "AudioProcessingObject", "CapabilityAccessManager\\ConsentStore\\", "'microphone'", "HKLM:", "HKCU:", "HiberbootEnabled", "Audio enhancements > Off" })
            Assert.Contains(part, script);
        Assert.Contains("Run Restart sound services", script);
    }

    [Fact]
    public void RestartingSoundGoesDeeperOnlyWhenAskedAndEndsByCheckingWhatWindowsSees()
    {
        var item = Fix("restart-audio");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.Equal(["bluetooth", "enable", "devices", "enable-endpoints"], item.Options.Select(x => x.Id).ToArray());
        Assert.All(item.Options, x => Assert.False(x.Default));
        // Without options no device is touched unless a check after the restart still finds something wrong.
        var plain = FixPlan.Build(item, []);
        Assert.DoesNotContain(plain, x => x.If.Length == 0 && (x.Args.LastOrDefault()?.Contains("Disable-PnpDevice") == true || x.Args.LastOrDefault()?.Contains("Enable-PnpDevice") == true));
        var mmcss = plain.Single(x => x.Service == "MMCSS");
        Assert.True(mmcss.Optional && mmcss.Always);
        Assert.Contains(FixSupport.ServiceDisabled, mmcss.Warn);
        var addons = Script(plain.Single(x => x.Title.StartsWith("Start installed sound add-on", StringComparison.Ordinal)));
        foreach (var name in new[] { "RtkAudioUniversalService", "RtkAudUService", "WavesSysSvc", "WavesAudioService", "NahimicService", "DolbyDAXAPI", "DTSApo4Service", "CxAudioSvc", "CxUtilSvc" }) Assert.Contains($"'{name}'", addons);
        // Only a service that is installed, set to Automatic and stopped is started; the startup type is never changed and a disabled one is a warning.
        Assert.Contains("$service.StartType -eq 'Automatic'", addons);
        Assert.DoesNotContain("Set-Service", addons);
        Assert.Contains("$service.StartType -eq 'Disabled'", addons);
        // The restart of the sound hardware cycles sound chips and USB audio, never a virtual driver, and switches back on whatever happens.
        var devices = FixPlan.Build(item, ["devices"]).Single(x => x.Title.StartsWith("Restart the sound hardware", StringComparison.Ordinal));
        Assert.True(devices.Uninterruptible);
        Assert.Contains("-Class MEDIA", Script(devices));
        Assert.Contains("-notlike 'ROOT\\*'", Script(devices));
        Assert.Contains("-ne 22", Script(devices));
        Assert.Contains("finally", Script(devices));
        var endpoints = FixPlan.Build(item, ["enable-endpoints"]).Single(x => x.Title.StartsWith("Turn on sound devices", StringComparison.Ordinal));
        Assert.Contains("'MEDIA', 'AudioEndpoint'", Script(endpoints));
        Assert.Contains("-eq 22", Script(endpoints));
        Assert.DoesNotContain("Disable-PnpDevice", Script(endpoints));
        // It ends with the rescan and then the check, which names the fixes to try next.
        var steps = FixPlan.Build(item, []).ToArray();
        var scan = Array.FindIndex(steps, x => x.File == "pnputil.exe");
        var check = steps[^1];
        Assert.True(scan >= 0 && scan < steps.Length - 1);
        Assert.True(check.Optional);
        Assert.Contains(1, check.Warn);
        Assert.Contains("Diagnose sound and wired headphones", Script(check));
        foreach (var part in new[] { "-Class MEDIA", "MMDevices", "DeviceState", "$unplugged", "Switched off in Sound settings", "audiodg.exe" }) Assert.Contains(part, Script(check));
        // A machine fix never reaches into a user's profile; the check reads the machine-wide device list.
        Assert.Empty(FixGuard.Validate(FixCatalog.Load()));
    }

    [Fact]
    public void BluetoothCanTurnItsServicesBackOnAndSwitchOnAnAdapterThatWasSwitchedOff()
    {
        var item = Fix("restart-bluetooth");
        Assert.Equal(["adapter", "enable"], item.Options.Select(x => x.Id).ToArray());
        Assert.All(item.Options, x => Assert.False(x.Default));
        var on = FixPlan.Build(item, ["enable"]);
        Assert.Equal(["bthserv", "BthAvctpSvc", "BTAGService"], on.Where(x => x.Kind == FixStepKind.EnableService).Select(x => x.Service).ToArray());
        Assert.True(Array.FindIndex(on.ToArray(), x => x.Kind == FixStepKind.EnableService) < Array.FindIndex(on.ToArray(), x => x.Kind == FixStepKind.StopService));
        // The check at the end names Airplane Mode, the service and the adapter, so there is a next step instead of a dead end.
        var check = PowerShell(item, "Check Airplane Mode");
        Assert.Equal(item.Steps[0], check);
        Assert.Equal(check.Script, item.Steps[^1].Script);
        Assert.Contains(1, check.Warn);
        foreach (var part in new[] { "SystemRadioState", "Airplane Mode is on", "bthserv", "-Class Bluetooth", "Windows.Devices.Radios.Radio" }) Assert.Contains(part, Script(check));
        Assert.DoesNotContain("Disable-PnpDevice", Script(check));
        var adapter = Script(PowerShell(item, "Turn the Bluetooth adapter"));
        Assert.Contains("-eq 22", adapter);
        Assert.Contains(1, PowerShell(item, "Turn the Bluetooth adapter").Warn);
    }

    [Fact]
    public void ADeviceThatCannotBeFixedByARestartIsAWarningWithDriverAndNextSteps()
    {
        var item = Fix("reset-problem-devices");
        var restart = FixPlan.Build(item, []).Single(x => x.Title.StartsWith("Restart devices", StringComparison.Ordinal));
        // Exit code 1 is a warning, not a "skipped" step: a device like a Wacom tablet with code 10 stays broken and the log must say so.
        Assert.Contains(1, restart.Warn);
        var script = Script(restart);
        foreach (var kind in new[] { "'USBDevice'", "'AudioProcessingObject'", "'USB'", "'MEDIA'", "'HIDClass'" }) Assert.Contains(kind, script);
        foreach (var never in new[] { "'Display'", "'DiskDrive'", "'SCSIAdapter'", "'HDC'", "'System'", "'Processor'", "'Volume'", "'Net'", "'Computer'" }) Assert.DoesNotContain(never, script);
        foreach (var part in new[] { "DEVPKEY_Device_DriverProvider", "DEVPKEY_Device_DriverVersion", "HiberbootEnabled", "Next step:", "Reinstall the driver", "No driver is installed", "Fast Startup is on", "prepared for safe removal" }) Assert.Contains(part, script + Script(item.Steps[^1]));
        // The last step lists what is still wrong with the same information.
        foreach (var part in new[] { "ProblemDescription", "InstanceId", "DEVPKEY_Device_DriverProvider", "Next step:" }) Assert.Contains(part, Script(item.Steps[^1]));
        var find = Script(Fix("find-problem-devices").Steps[0]);
        foreach (var part in new[] { "DEVPKEY_Device_DriverProvider", "DEVPKEY_Device_DriverVersion", "Next step:", "ProblemDescription", "InstanceId" }) Assert.Contains(part, find);
        // Every code the restart handles has a hint, so none is left with a bare number.
        foreach (var code in new[] { "10", "19", "22", "28", "31", "37", "39", "41", "43", "45", "47" }) Assert.Contains($"{code} {{ '", find);
    }

    // ---------------------------------------------------------------- the network fixes

    [Fact]
    public void TheNetworkDiagnosisReadsEveryLayerAndChangesNothing()
    {
        var item = Fix("diagnose-network");
        Assert.Equal(FixScope.User, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        Assert.Empty(item.Options);
        var step = Assert.Single(item.Steps);
        Assert.Equal(FixPhase.Check, step.Phase);
        Assert.Contains(1, step.Warn);
        Assert.False(step.Optional);
        var script = Script(step);
        foreach (var layer in new[] { "1. Network adapters", "2. Core network services", "3. Address, router and DNS", "4. VPN and virtual adapters", "5. Proxy, policies and hosts file", "6. Live tests" }) Assert.Contains(layer, script);
        foreach (var part in new[] { "Get-NetAdapter -Physical", "SystemRadioState", "GetSignalBars", "'Dhcp'; 'Wcmsvc'", "'WlanSvc'", "'Dnscache', 'nsi', 'BFE', 'MpsSvc'", "169.254.", "Get-NetRoute", "'0.0.0.0/0', '0.0.0.0/1', '128.0.0.0/1'",
                     "kill switch", "NlMtu", "GetSystemWebProxy", "drivers\\etc\\hosts", "Select-Object -First 15", "NetworkInformation.Ping", "TcpClient", "ConnectAsync('1.1.1.1', 443)", "ConnectAsync('8.8.8.8', 443)", "2606:4700:4700::1111",
                     "msftconnecttest.com/connecttest.txt", "Microsoft Connect Test", "captive portal", "TLS", "Resolve-DnsName", "Verdict", "Run Fix DNS and websites not loading", "Run Turn off a stuck proxy", "Run Refresh the network connection" })
            Assert.Contains(part, script);
        foreach (var change in new[] { "Set-DnsClient", "Clear-DnsClient", "Enable-NetAdapter", "Disable-NetAdapter", "Restart-NetAdapter", "Start-Service", "Stop-Service", "Set-Service", "Remove-NetRoute", "New-NetRoute", "netsh", "ipconfig" })
            Assert.DoesNotContain(change, script);
        Assert.Empty(FixGuard.Validate(FixCatalog.Load()));
    }

    [Fact]
    public void TheDnsFixResetsToAutomaticOrUsesPublicServersAndThenChecksThatNamesResolve()
    {
        var item = Fix("reset-dns");
        Assert.Equal(FixScope.Machine, item.Scope);
        Assert.Equal(FixRisk.Safe, item.Risk);
        Assert.Equal(["fallback", "public", "automatic"], item.Options.Select(x => x.Id).ToArray());
        Assert.Equal(["fallback"], FixPlan.DefaultOptions(item));

        // First step is the scan check; both verifications reuse the exact same check script.
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        Assert.Equal("reset-dns/check-names", check.Script);
        var verifications = item.Steps.Where(x => x.Phase == FixPhase.Verify).ToArray();
        Assert.Equal(2, verifications.Length);
        Assert.All(verifications, x => { Assert.Equal("reset-dns/check-names", x.Script); Assert.Contains(1, x.Warn); });

        // Default run: leftover NRPT rules and dead manual servers are gated on check-names; a working manual server is left alone.
        var defaultPlan = FixPlan.Build(item, FixPlan.DefaultOptions(item));
        var removeRules = defaultPlan.Single(x => x.Id == "remove-leftover-rules");
        var removeDead = defaultPlan.Single(x => x.Id == "remove-dead-servers");
        Assert.Equal("check-names", removeRules.If);
        Assert.Equal("check-names", removeDead.If);
        Assert.Contains("they answer. They were left alone", Script(removeDead));
        Assert.Contains("Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses", Script(removeDead));
        Assert.DoesNotContain(defaultPlan, x => x.Id is "put-back-to-automatic" or "use-public-servers");

        // Fallback to Cloudflare/Google runs ONLY after check-names-again failed, and is followed by a second verification gated on the same failure.
        var fallback = defaultPlan.Single(x => x.Id == "use-public-servers-if-still-needed");
        var secondVerify = defaultPlan[^1];
        Assert.Equal("check-names-again", fallback.If);
        Assert.Equal("check-names-again", secondVerify.If);
        Assert.Contains("1.1.1.1", Script(fallback));
        Assert.Contains("8.8.8.8", Script(fallback));
        Assert.DoesNotContain(FixPlan.Build(item, []), x => x.Id == "use-public-servers-if-still-needed");

        // Automatic option resets all manual servers without setting public ones; public option sets 1.1.1.1 and 8.8.8.8 directly and omits fallback.
        var autoPlan = FixPlan.Build(item, ["automatic"]);
        Assert.Contains(autoPlan, x => x.Id == "put-back-to-automatic");
        Assert.DoesNotContain(autoPlan, x => x.Id is "remove-dead-servers" or "use-public-servers");
        var publicPlan = FixPlan.Build(item, ["public", "fallback"]);
        var setPublic = publicPlan.Single(x => x.Id == "use-public-servers");
        Assert.Contains("'1.1.1.1', '8.8.8.8'", Script(setPublic));
        Assert.DoesNotContain(publicPlan, x => x.Id is "remove-dead-servers" or "put-back-to-automatic" or "use-public-servers-if-still-needed");

        foreach (var plan in new[] { defaultPlan, autoPlan, publicPlan })
        {
            var flush = Array.FindIndex(plan.ToArray(), x => x.File == "ipconfig.exe" && x.Args.SequenceEqual(["/flushdns"]));
            var verifyIndex = Array.FindIndex(plan.ToArray(), x => x.Id == "check-names-again");
            Assert.True(flush > 0 && flush < verifyIndex);
        }
        Assert.Empty(FixGuard.Validate(FixCatalog.Load()));
    }

    [Fact]
    public void TheRefreshNoLongerSaysTheRouterAnsweredWhenTheInternetOrDnsIsDead()
    {
        var item = Fix("refresh-network");
        Assert.Equal(["renew", "adapters", "enable-adapters", "enable-services"], item.Options.Select(x => x.Id).ToArray());
        Assert.Equal(["renew"], FixPlan.DefaultOptions(item));

        // Check first (scan) and both verifications use the same check script.
        var first = item.Steps[0];
        Assert.Equal(FixPhase.Check, first.Phase);
        Assert.True(first.Scan);
        var verifications = item.Steps.Where(x => x.Phase == FixPhase.Verify).ToArray();
        Assert.Equal(2, verifications.Length);
        Assert.All(verifications, x => { Assert.Equal(first.Script, x.Script); Assert.Contains(1, x.Warn); Assert.True(x.Optional); });

        var script = Script(first);
        foreach (var part in new[] { "-Physical", "$_.Status -eq 'Up'", "169.254.", "SystemRadioState", "Airplane Mode is on", "'Disabled'", "'1.1.1.1' 443", "'8.8.8.8' 443", "Resolve-DnsName", "Fix DNS and websites not loading", "Diagnose internet and network problems" })
            Assert.Contains(part, script);
        Assert.DoesNotContain("'The router answered.'", script);

        // Services and enabling disabled adapters are off by default; adapter restart escalates only when verify-after-refresh fails or @adapters is ticked.
        var on = FixPlan.Build(item, ["renew", "adapters", "enable-adapters", "enable-services"]).ToArray();
        var services = Array.FindIndex(on, x => x.Kind == FixStepKind.EnableService);
        var enableAdapters = Array.FindIndex(on, x => x.Id == "switch-on-network-adapters-that-are-switched-off");
        var verifyLight = Array.FindIndex(on, x => x.Id == "verify-after-refresh");
        var restart = Array.FindIndex(on, x => x.Id == "restart-the-network-adapters");
        var renewAfterRestart = Array.FindIndex(on, x => x.Id == "renew-after-adapter-restart");
        Assert.True(services >= 0 && services < enableAdapters && enableAdapters < verifyLight && verifyLight < restart && restart < renewAfterRestart);
        Assert.Equal("verify-after-refresh|@adapters", on[restart].If);
        Assert.True(on[renewAfterRestart].Always);
        Assert.Equal(["Dhcp", "Wcmsvc", "WlanSvc", "NlaSvc"], on.Where(x => x.Kind == FixStepKind.EnableService).Select(x => x.Service).ToArray());
        Assert.Equal(["Dhcp", "Wcmsvc", "WlanSvc", "NlaSvc"], on.Where(x => x.Kind == FixStepKind.StartService).Select(x => x.Service).ToArray());
        Assert.DoesNotContain(FixPlan.Build(item, FixPlan.DefaultOptions(item)), x => x.Kind is FixStepKind.EnableService or FixStepKind.StartService);

        // Hardware adapters that report an error are restarted in a finally block; virtual adapters are never touched.
        var pnp = on.Single(x => x.Id == "restart-network-adapters-that-report-an-error");
        Assert.True(pnp.Uninterruptible);
        Assert.Contains("-Class Net", Script(pnp));
        Assert.Contains("'^(PCI|USB|SD|ACPI)\\\\'", Script(pnp));
        Assert.True(Script(pnp).IndexOf("finally", StringComparison.Ordinal) > Script(pnp).IndexOf("Disable-PnpDevice", StringComparison.Ordinal));
        Assert.Contains("Enable-NetAdapter", Script(on.Single(x => x.Id == "switch-on-network-adapters-that-are-switched-off")));
    }

    [Fact]
    public void TheWifiFixCanTurnServicesOnCycleTheAdapterAndTurnOffPowerSaving()
    {
        var item = Fix("restart-wifi-services");
        Assert.Equal(["enable", "adapter", "power"], item.Options.Select(x => x.Id).ToArray());
        Assert.Empty(FixPlan.DefaultOptions(item));
        var plain = FixPlan.Build(item, []);
        Assert.DoesNotContain(plain, x => x.File == "powercfg.exe" || x.Kind == FixStepKind.EnableService);
        var check = plain[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        Assert.Contains("NoActiveProbe", Script(check));
        Assert.Contains("WLAN-AutoConfig/Operational", Script(check));
        Assert.Contains("SystemRadioState", Script(check));
        Assert.Contains("Airplane Mode is on", Script(check));

        var wcm = plain.Single(x => x.Service == "Wcmsvc");
        Assert.True(wcm.Optional && wcm.Always);
        Assert.Equal("", wcm.If);
        Assert.Contains(FixSupport.ServiceDisabled, wcm.Warn);
        Assert.Equal(["WlanSvc", "Wcmsvc", "NlaSvc"], FixPlan.Build(item, ["enable"]).Where(x => x.Kind == FixStepKind.EnableService).Select(x => x.Service).ToArray());

        var power = FixPlan.Build(item, ["power"]).Where(x => x.File == "powercfg.exe").Select(x => string.Join(' ', x.Args)).ToArray();
        Assert.Equal(["/query SCHEME_CURRENT 19cbb8fa-5279-450e-9fac-8a3d5fedd0c1 12bbebe6-58d6-4636-95bb-3217ef867c1a", "/setacvalueindex SCHEME_CURRENT 19cbb8fa-5279-450e-9fac-8a3d5fedd0c1 12bbebe6-58d6-4636-95bb-3217ef867c1a 0",
                      "/setdcvalueindex SCHEME_CURRENT 19cbb8fa-5279-450e-9fac-8a3d5fedd0c1 12bbebe6-58d6-4636-95bb-3217ef867c1a 0", "/setactive SCHEME_CURRENT"], power);

        var adapter = plain.Single(x => x.Id == "turn-the-wi-fi-adapter-off-and-on");
        Assert.Equal("verify-after-services|@adapter", adapter.If);
        Assert.True(adapter.Uninterruptible);
        Assert.Contains("-Physical", Script(adapter));
        Assert.Contains("802.11", Script(adapter));
        Assert.Contains("Enable-NetAdapter", Script(adapter));
        Assert.Contains("Restart-NetAdapter", Script(adapter));
    }

    [Fact]
    public void ResettingTheNetworkStackCanAlsoResetCustomDnsAndTurnServicesOnButNeitherByDefault()
    {
        var item = Fix("reset-network");
        Assert.Equal(["proxy", "dns", "enable"], item.Options.Select(x => x.Id).ToArray());
        Assert.Empty(FixPlan.DefaultOptions(item));
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.Contains("Protocol_Catalog9", Script(check));
        Assert.Contains("4d36e974-e325-11ce-bfc1-08002be10318", Script(check));
        Assert.Contains("Fixed IP", Script(check));
        Assert.Equal(["Dhcp", "Wcmsvc", "WlanSvc", "NlaSvc"], FixPlan.Build(item, ["enable"]).Where(x => x.Kind == FixStepKind.EnableService).Select(x => x.Service).ToArray());
        Assert.DoesNotContain(FixPlan.Build(item, []), x => x.Kind == FixStepKind.EnableService || x.Args.LastOrDefault()?.Contains("Set-DnsClientServerAddress") == true);
        var dns = FixPlan.Build(item, ["dns"]).Single(x => x.Args.LastOrDefault()?.Contains("Set-DnsClientServerAddress") == true);
        Assert.Contains("-ResetServerAddresses", Script(dns));
        Assert.Contains("custom DNS", item.Options.Single(x => x.Id == "dns").Label);
        Assert.Contains("custom DNS servers", item.Effect);
        Assert.Equal(FixRisk.Careful, item.Risk);
        Assert.Equal(FixRestart.Always, item.Restart);
    }

    [Fact]
    public void TheProxyFixAlsoReportsPoliciesAndTheWindowsServicesProxy()
    {
        var item = Fix("clear-proxy");
        var check = item.Steps[0];
        Assert.Equal(FixPhase.Check, check.Phase);
        Assert.True(check.Scan);
        var script = Script(check);
        foreach (var part in new[] { "HKLM", "HKCU", "SOFTWARE\\Policies\\Microsoft\\Windows\\CurrentVersion\\Internet Settings", "forces proxy settings", "WinHttpSettings", "WinHTTP", "testProxyPort", "AutoConfigURL", "GetSystemWebProxy" })
            Assert.Contains(part, script);
        var last = item.Steps[^1];
        Assert.Equal(FixPhase.Verify, last.Phase);
        Assert.Equal(check.Script, last.Script);
        Assert.Contains(1, last.Warn);
        // Policies are reported, never changed: the only registry steps are still the three user values.
        var regSteps = item.Steps.Where(x => x.Kind is FixStepKind.SetRegistry or FixStepKind.DeleteRegistry).ToArray();
        Assert.Equal(["ProxyEnable", "ProxyServer", "AutoConfigURL"], regSteps.Select(x => x.Name).ToArray());
        Assert.All(regSteps, x => Assert.Contains("@force", x.If));
        Assert.Equal(FixScope.User, item.Scope);
    }

    // A connected adapter can have no IP interface (a virtual or half-configured NIC, common on CI runners). Get-NetIPConfiguration
    // then errors, and under ErrorActionPreference Stop that would abort a read-only diagnosis with exit 2.
    [Fact]
    public void NoScriptAbortsWhenAnAdapterHasNoIpConfiguration()
    {
        var scripts = FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.File == "powershell.exe" && x.Args.Length > 0).Select(Script)
            .Where(x => x.Contains("Get-NetIPConfiguration", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(scripts);
        foreach (var script in scripts)
        {
            foreach (System.Text.RegularExpressions.Match call in System.Text.RegularExpressions.Regex.Matches(script, @"Get-NetIPConfiguration[^\n]*"))
            {
                Assert.Contains("-ErrorAction SilentlyContinue", call.Value);
                Assert.Contains("try {", script[Math.Max(0, call.Index - 40)..call.Index]);
            }
        }
    }

    // ---------------------------------------------------------------- live, read only

    [Fact]
    public async Task TheReadOnlyDiagnosesRunOnThisPcWithoutAnErrorOrAHang()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (id, minutes) in new[] { ("diagnose-audio", 2), ("find-problem-devices", 2), ("diagnose-network", 3), ("diagnose-slow-internet", 2), ("diagnose-printer", 2), ("diagnose-camera-and-microphone", 2), ("diagnose-display", 2) })
        {
            var item = Fix(id);
            foreach (var step in FixPlan.Build(item, FixPlan.DefaultOptions(item)))
            {
                var progress = new Collector();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
                var code = await new FixStepExecutor().ExecuteAsync(new FixStepContext(item, [], Array.IndexOf(item.Steps, step), step), progress, timeout.Token);
                // 0 means nothing is wrong and 1 that something was found; anything else is a script that broke.
                Assert.True(code is 0 or 1, $"{id}: {step.Title} ended with {code}.\n{progress.Text}");
                Assert.NotEmpty(progress.Text);
            }
        }
    }
}
