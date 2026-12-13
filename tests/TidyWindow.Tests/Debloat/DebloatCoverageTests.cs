using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The expanded catalog: every old id kept, the everyday tools offered with care, the new AI, PC maker, capability and optional feature items.</summary>
public sealed class DebloatCoverageCatalogTests
{
    private static readonly IReadOnlyList<DebloatItem> Catalog = DebloatCatalog.Load();
    private static DebloatItem Item(string id) => Catalog.Single(x => x.Id == id);

    private static readonly string[] OriginalIds =
    [
        "clipchamp", "bing-news-weather", "bing-search", "get-help-tips", "feedback-hub", "solitaire", "maps", "office-hub", "onenote-store", "mail-calendar", "outlook-new", "people-skype", "teams-consumer", "teams", "todo",
        "sticky-notes", "power-automate", "mixed-reality-3d", "cortana-wallet", "media-player-old", "phone-link", "dev-home", "quick-assist-family", "xbox-app", "pc-manager", "widgets-experiences", "m365-companions",
        "whiteboard-journal", "mobile-plans", "remote-desktop-apps", "candy-crush", "streaming-social", "preinstalled-trials", "promoted-media-tools", "copilot-app", "ai-hub", "edge-game-assist", "recall",
        "oem-hp", "oem-dell", "oem-lenovo", "oem-asus", "oem-acer", "oem-msi", "oem-samsung", "oem-network-throttling", "oem-surface", "oem-audio", "onedrive", "edge"
    ];

    [Fact]
    public void EveryIdThatWasEverShippedIsStillThereSoOldHistoriesKeepWorking()
    {
        Assert.Equal(50, OriginalIds.Length);
        Assert.All(OriginalIds, id => Assert.Contains(Catalog, x => x.Id == id));
    }

    [Fact]
    public void TheCatalogHasGrownToAboutAHundredReviewedItemsAndNoneIsMarkedAsFoundOnThePc()
    {
        Assert.InRange(Catalog.Count, 100, 130);
        Assert.DoesNotContain(Catalog, x => x.Dynamic);
        Assert.Empty(DebloatGuard.Validate(Catalog));
    }

    [Theory]
    [InlineData("calculator", "Microsoft.WindowsCalculator", "9WZDNCRFHVN5")]
    [InlineData("notepad", "Microsoft.WindowsNotepad", "9MSMLRH6LZF3")]
    [InlineData("paint", "Microsoft.Paint", "9PCFS5B6T72H")]
    [InlineData("snipping-tool", "Microsoft.ScreenSketch", "9MZ95KL8MR0L")]
    [InlineData("photos", "Microsoft.Windows.Photos", "9WZDNCRFJBH4")]
    [InlineData("camera", "Microsoft.WindowsCamera", "9WZDNCRFJBBG")]
    [InlineData("windows-terminal", "Microsoft.WindowsTerminal", "9N0DX20HK701")]
    public void TheEverydayToolsAreCarefulItemsThatAreNeverSuggestedAndCanBePutBackFromTheStore(string id, string package, string storeId)
    {
        var item = Item(id);

        Assert.Equal(DebloatRisk.Careful, item.Risk);
        Assert.False(item.Recommended);
        Assert.Equal(DebloatGroup.Microsoft, item.Group);
        Assert.Equal(storeId, item.StoreId);
        Assert.True(DebloatReinstaller.IsStoreProduct(storeId));
        Assert.False(DebloatGuard.IsProtected(package));
        Assert.True(DebloatGuard.Covers(item, package, false));
    }

    [Theory]
    [InlineData("clock", "Microsoft.WindowsAlarms", "9WZDNCRFJ3PR", false)]
    [InlineData("sound-recorder", "Microsoft.WindowsSoundRecorder", "9WZDNCRFHWKN", false)]
    [InlineData("network-speed-test", "Microsoft.NetworkSpeedTest", "", true)]
    [InlineData("onedrive-sync-app", "Microsoft.OneDriveSync", "", false)]
    [InlineData("wsl-store", "MicrosoftCorporationII.WindowsSubsystemForLinux", "9P9TQF7MRM4R", false)]
    [InlineData("dev-home", "Microsoft.Windows.DevHome", "9N8MHTPHNGVV", false)]
    public void TheOtherNewMicrosoftItemsAreInTheirTab(string id, string package, string storeId, bool recommended)
    {
        var item = Item(id);
        Assert.Equal(DebloatGroup.Microsoft, item.Group);
        Assert.Equal(storeId, item.StoreId);
        Assert.Equal(recommended, item.Recommended);
        Assert.True(DebloatGuard.Covers(item, package, false));
    }

    [Fact]
    public void TheOldWindowsLeftoversAreOneSafeSuggestedItem()
    {
        var item = Item("legacy-windows-apps");
        Assert.Equal(DebloatRisk.Safe, item.Risk);
        Assert.True(item.Recommended);
        Assert.Equal(8, item.Packages.Length);
    }

    [Fact]
    public void MediaPlayerIsHonestAboutZuneMusicBeingTheWindows11PlayerAndPutsBackBothApps()
    {
        var item = Item("media-player-old");
        Assert.Equal(DebloatRisk.Careful, item.Risk);
        Assert.Equal(["Microsoft.ZuneMusic", "Microsoft.ZuneVideo"], item.Packages);
        Assert.Equal(["9WZDNCRFJ3PT", "9WZDNCRFJ3P2"], item.RestoreIds);
        Assert.Contains("Media Player", item.Summary);
        Assert.Contains("Movies & TV", item.Summary);
    }

    [Fact]
    public void StoreIdsWereAddedWherePuttingBackNeededMoreThanOne()
    {
        Assert.Equal(["9P7BP5VNWKX5", "9PDJDJS743XF"], Item("quick-assist-family").RestoreIds);
        Assert.Equal(["9WZDNCRFHVFW", "9WZDNCRFJ3Q2"], Item("bing-news-weather").RestoreIds);
        Assert.Equal(["9NZBF4GT040C"], Item("bing-search").RestoreIds);
        Assert.Contains("V-Cache", Item("xbox-app").Effect);
        Assert.Contains("Microsoft.XboxInsider", Item("xbox-app").Packages);
    }

    [Fact]
    public void TheNewAiItemsAreInTheAiTab()
    {
        var manager = Item("ai-manager");
        Assert.Equal(DebloatGroup.Ai, manager.Group);
        Assert.Equal(["aimgr"], manager.Packages);
        Assert.True(manager.Recommended);
        Assert.Equal(DebloatRisk.Safe, manager.Risk);

        var workloads = Item("ai-workloads");
        Assert.Equal(["WindowsWorkload.*"], workloads.Packages);
        Assert.Equal(DebloatRisk.Careful, workloads.Risk);
        Assert.False(workloads.Recommended);

        var plus = Item("copilot-plus-ai");
        Assert.Equal(9, plus.Packages.Length);
        Assert.Contains("MicrosoftWindows.61869836.InpApp", plus.Packages);
        Assert.Equal(DebloatRisk.Careful, plus.Risk);
        Assert.False(plus.Recommended);
    }

    [Theory]
    [InlineData("oem-gigabyte", "GIGABYTE.ControlCenter")]
    [InlineData("oem-gigabyte", "GIGA-BYTE.Control")]
    [InlineData("oem-razer", "RazerInc.RazerSynapse")]
    [InlineData("oem-razer", "RazerUSA.Synapse")]
    [InlineData("oem-toshiba", "ToshibaAmericaInformationSystems.Service")]
    [InlineData("oem-toshiba", "Dynabook.Support")]
    [InlineData("oem-fujitsu", "FujitsuClientComputing.Tool")]
    [InlineData("oem-fujitsu", "FUJITSULIMITED.Tool")]
    [InlineData("oem-huawei", "HuaweiTechnologies.PCManager")]
    [InlineData("oem-huawei", "HonorDevice.Share")]
    [InlineData("oem-xiaomi", "XiaomiInc.PCManager")]
    [InlineData("oem-sony", "SonyCorporation.Support")]
    [InlineData("oem-sony", "VAIOCorporation.Care")]
    [InlineData("oem-panasonic", "PanasonicCorporation.Tool")]
    [InlineData("oem-medion", "MEDIONAG.Support")]
    [InlineData("oem-display-peripherals", "PortraitDisplays.DisplayManager")]
    [InlineData("oem-display-peripherals", "TobiiAB.Experience")]
    public void TheNewPcMakersAreCarefulAndNeverSuggested(string id, string package)
    {
        var item = Item(id);
        Assert.Equal(DebloatGroup.Manufacturer, item.Group);
        Assert.Equal(DebloatRisk.Careful, item.Risk);
        Assert.False(item.Recommended);
        Assert.True(DebloatGuard.Covers(item, package, false));
    }

    [Theory]
    [InlineData("oem-hp", "HPInc.Support")]
    [InlineData("oem-hp", "HPDevelopmentCompany.Tool")]
    [InlineData("oem-dell", "DellComputerCorporation.Tool")]
    [InlineData("oem-lenovo", "LenovoCorporation.Vantage")]
    [InlineData("oem-lenovo", "MotorolaMobilityLLC.Tool")]
    [InlineData("oem-asus", "ASUSTeKComputerInc.MyASUS")]
    [InlineData("oem-acer", "AcerInc.CareCenter")]
    [InlineData("oem-msi", "Micro-StarInternational.MSICenter")]
    [InlineData("oem-audio", "DTSInc.DTSSoundUnbound")]
    [InlineData("oem-audio", "THXLtd.THXSpatialAudio")]
    [InlineData("oem-audio", "DiracResearch.Dirac")]
    public void TheMakersWeAlreadyHadCoverMoreOfTheirApps(string id, string package) => Assert.True(DebloatGuard.Covers(Item(id), package, false));

    [Theory]
    [InlineData("MicrosoftCorporationII.WinAppRuntime.Main.1.8")]
    [InlineData("Microsoft.DirectXRuntime")]
    [InlineData("Microsoft.AIFabric.CBS")]
    [InlineData("Microsoft.Windows.AugLoop.CBS")]
    [InlineData("Microsoft.XboxGameCallableUI")]
    [InlineData("Microsoft.Windows.PrintQueueActionCenter")]
    [InlineData("Microsoft.AV1VideoExtension")]
    [InlineData("Microsoft.AVCEncoderVideoExtension")]
    [InlineData("Microsoft.HEIFImageExtension")]
    [InlineData("Microsoft.HEVCVideoExtension")]
    [InlineData("Microsoft.MPEG2VideoExtension")]
    [InlineData("Microsoft.RawImageExtension")]
    [InlineData("Microsoft.VP9VideoExtensions")]
    [InlineData("Microsoft.WebMediaExtensions")]
    [InlineData("Microsoft.WebpImageExtension")]
    [InlineData("Microsoft.ApplicationCompatibilityEnhancements")]
    [InlineData("Microsoft.LanguageExperiencePack.en-US")]
    [InlineData("MicrosoftWindows.Speech.en-US")]
    [InlineData("AdvancedMicroDevicesInc-2.AMDRadeonSoftware")]
    [InlineData("NVIDIACorp.NVIDIAControlPanel")]
    [InlineData("AppUp.IntelGraphicsExperience")]
    [InlineData("IntelCorporation.IntelGraphicsCommandCenter")]
    [InlineData("RealtekSemiconductorCorp.RealtekAudioControl")]
    [InlineData("SynapticsIncorporated.SynapticsUtilities")]
    [InlineData("ELANMicroelectronics.ELANTouchpad")]
    public void RuntimesCodecsAndDriverControlPanelsAreProtectedAndNoItemCoversThem(string name)
    {
        Assert.True(DebloatGuard.IsProtected(name));
        Assert.DoesNotContain(Catalog, item => DebloatGuard.Covers(item, name, false));
        Assert.Empty(DebloatDiscovery.Find(new FakeDebloatPc(), Catalog, [], [new ProvisionedFact(name, name + "_1.0.0.0_neutral_~_abc")]));
    }

    [Theory]
    [InlineData("Microsoft.WindowsCalculator")]
    [InlineData("Microsoft.WindowsNotepad")]
    [InlineData("Microsoft.Paint")]
    [InlineData("Microsoft.ScreenSketch")]
    [InlineData("Microsoft.Windows.Photos")]
    [InlineData("Microsoft.WindowsTerminal")]
    [InlineData("Microsoft.WindowsCamera")]
    public void TheEverydayToolsAreNoLongerHardBlocked(string name) => Assert.False(DebloatGuard.IsProtected(name));

    [Theory]
    [InlineData("cap-steps-recorder", "App.StepsRecorder", DebloatRisk.Safe, true)]
    [InlineData("cap-internet-explorer", "Browser.InternetExplorer", DebloatRisk.Safe, true)]
    [InlineData("cap-math-recognizer", "MathRecognizer", DebloatRisk.Safe, true)]
    [InlineData("cap-media-player-legacy", "Media.WindowsMediaPlayer", DebloatRisk.Careful, false)]
    [InlineData("cap-powershell-ise", "Microsoft.Windows.PowerShell.ISE", DebloatRisk.Safe, false)]
    [InlineData("cap-wordpad", "Microsoft.Windows.WordPad", DebloatRisk.Safe, false)]
    [InlineData("cap-quick-assist-legacy", "App.Support.QuickAssist", DebloatRisk.Safe, true)]
    [InlineData("cap-fax-scan", "Print.Fax.Scan", DebloatRisk.Safe, false)]
    [InlineData("cap-print-management", "Print.Management.Console", DebloatRisk.Careful, false)]
    [InlineData("cap-vbscript", "VBSCRIPT", DebloatRisk.Careful, false)]
    [InlineData("cap-extended-wallpapers", "Microsoft.Wallpapers.Extended", DebloatRisk.Safe, false)]
    [InlineData("cap-hello-face", "Hello.Face", DebloatRisk.Careful, false)]
    [InlineData("cap-openssh-client", "OpenSSH.Client", DebloatRisk.Careful, false)]
    [InlineData("cap-openssh-server", "OpenSSH.Server", DebloatRisk.Careful, false)]
    [InlineData("cap-notepad-legacy", "Microsoft.Windows.Notepad.System", DebloatRisk.Careful, false)]
    [InlineData("cap-paint-legacy", "Microsoft.Windows.MSPaint", DebloatRisk.Careful, false)]
    public void EachWindowsCapabilityIsAComponentWithTheRiskItDeserves(string id, string capability, DebloatRisk risk, bool recommended)
    {
        var item = Item(id);
        Assert.Equal(DebloatKind.Capability, item.Kind);
        Assert.Equal(DebloatGroup.Components, item.Group);
        Assert.Equal(capability, item.Capability);
        Assert.Equal(risk, item.Risk);
        Assert.Equal(recommended, item.Recommended);
        Assert.Empty(item.Packages);
    }

    [Theory]
    [InlineData("feat-work-folders", "WorkFolders-Client", "WorkFolders.exe", DebloatRisk.Safe, true)]
    [InlineData("feat-msrdc", "MSRDC-Infrastructure", "msrdc.dll", DebloatRisk.Safe, false)]
    [InlineData("feat-xps-services", "Printing-XPSServices-Features", "xpsrchvw.exe", DebloatRisk.Safe, false)]
    [InlineData("feat-internet-printing", "Printing-Foundation-InternetPrinting-Client", "inetpp.dll", DebloatRisk.Careful, false)]
    [InlineData("feat-fax-services", "FaxServicesClientPackage", "WFS.exe", DebloatRisk.Safe, false)]
    [InlineData("feat-telnet", "TelnetClient", "telnet.exe", DebloatRisk.Safe, false)]
    [InlineData("feat-tftp", "TFTP", "tftp.exe", DebloatRisk.Safe, false)]
    [InlineData("feat-windows-sandbox", "Containers-DisposableClientVM", "WindowsSandbox.exe", DebloatRisk.Careful, false)]
    [InlineData("feat-hyper-v", "Microsoft-Hyper-V-All", "vmms.exe", DebloatRisk.Careful, false)]
    [InlineData("feat-wsl-legacy", "Microsoft-Windows-Subsystem-Linux", @"lxss\LxssManager.dll", DebloatRisk.Careful, false)]
    public void EachOptionalFeatureIsAComponentFoundByAFileInSystem32(string id, string feature, string file, DebloatRisk risk, bool recommended)
    {
        var item = Item(id);
        Assert.Equal(DebloatKind.OptionalFeature, item.Kind);
        Assert.Equal(DebloatGroup.Components, item.Group);
        Assert.Equal(feature, item.Feature);
        Assert.Equal([file], item.DetectFiles);
        Assert.Equal(risk, item.Risk);
        Assert.Equal(recommended, item.Recommended);
        Assert.All(item.DetectFiles, x => Assert.True(DebloatGuard.IsSafeRelativePath(x)));
    }

    private static DebloatItem Make(DebloatKind kind, string capability = "", string feature = "", string[]? files = null, string[]? packages = null, bool dynamic = false) =>
        new() { Id = "x-item", Name = "X", Group = DebloatGroup.Components, Kind = kind, Summary = "s", Effect = "e", Capability = capability, Feature = feature, DetectFiles = files ?? [], Packages = packages ?? [], Dynamic = dynamic };

    [Fact]
    public void CapabilitiesAndOptionalFeaturesAreCheckedForTheirOwnFieldsOnly()
    {
        Assert.Empty(DebloatGuard.Validate([Make(DebloatKind.Capability, capability: "Hello.Face")]));
        Assert.Empty(DebloatGuard.Validate([Make(DebloatKind.OptionalFeature, feature: "TelnetClient", files: ["telnet.exe"])]));

        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Capability)]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Capability, capability: "a b")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Capability, capability: "Hello.Face", packages: ["Some.Package"])]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Capability, capability: "Hello.Face", feature: "TelnetClient")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.OptionalFeature, feature: "TelnetClient")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.OptionalFeature, feature: "a;b", files: ["telnet.exe"])]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.OptionalFeature, feature: "TelnetClient", files: ["telnet.exe"], packages: ["Some.Package"])]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.OptionalFeature, feature: "TelnetClient", files: ["telnet.exe"], capability: "Hello.Face")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Recall, capability: "Hello.Face")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.OneDrive, feature: "TelnetClient")]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Edge, files: ["telnet.exe"])]));
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Appx, packages: ["Acme.Tool"], capability: "Hello.Face")]));
    }

    [Fact]
    public void ADynamicItemCannotBeInTheCatalog() =>
        Assert.NotEmpty(DebloatGuard.Validate([Make(DebloatKind.Appx, packages: ["Acme.Tool"], dynamic: true)]));

    [Theory]
    [InlineData("WorkFolders.exe", true)]
    [InlineData(@"lxss\LxssManager.dll", true)]
    [InlineData(@"..\evil.dll", false)]
    [InlineData(@"lxss\..\..\evil.dll", false)]
    [InlineData(@"C:\Windows\notepad.exe", false)]
    [InlineData(@"\\server\share\x.dll", false)]
    [InlineData(@"\evil.dll", false)]
    [InlineData("a/b.dll", false)]
    [InlineData("a b.dll", false)]
    [InlineData(@"lxss\", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAPlainPathInsideSystem32CanBeLookedFor(string? path, bool expected) => Assert.Equal(expected, DebloatGuard.IsSafeRelativePath(path));

    [Theory]
    [InlineData("Hello.Face", "Hello.Face", true)]
    [InlineData("Hello.Face", "Hello.Face.20134", true)]
    [InlineData("Hello.Face", "Hello.Face.20134~~~~0.0.1.0", true)]
    [InlineData("App.StepsRecorder", "App.StepsRecorder~~~~0.0.1.0", true)]
    [InlineData("hello.face", "HELLO.FACE.20134", true)]
    [InlineData("Hello.Face", "Hello.Face.Migration.20134", false)]
    [InlineData("OpenSSH.Client", "OpenSSH.Server", false)]
    [InlineData("Language", "Language.Basic", false)]
    [InlineData("Hello.Face", "Hello.Faces", false)]
    [InlineData("", "Hello.Face", false)]
    [InlineData("Hello.Face", "", false)]
    public void ACapabilityIsTheSameWithOrWithoutItsBuildNumber(string capability, string installed, bool expected) => Assert.Equal(expected, DebloatGuard.CapabilityMatches(capability, installed));
}

public sealed class DebloatCapabilityScanAndRemovalTests
{
    private static readonly IReadOnlyList<DebloatItem> Catalog = DebloatCatalog.Load();

    /// <summary>What WindowsPlaybooks does for capabilities and optional features, on the fake PC: the thing goes, and what went is reported.</summary>
    private sealed class Books(FakeDebloatPc pc, bool stillListedUntilRestart = false, bool restart = false, string? error = null) : IDebloatPlaybooks
    {
        public List<string> Calls = [];
        public IReadOnlyList<string>? RestoredWith;
        public DebloatOutcome Remove(DebloatKind kind, string? userSid) => new(false, "not used");
        public DebloatOutcome Restore(DebloatKind kind) => new(false, "not used");

        public DebloatOutcome RemoveCapability(string capability)
        {
            Calls.Add("remove-capability " + capability);
            if (error is not null) return new(false, error);
            var gone = pc.Capabilities.Where(x => DebloatGuard.CapabilityMatches(capability, x)).Select(x => x + "~~~~0.0.1.0").ToList();
            if (!stillListedUntilRestart) pc.Capabilities.RemoveWhere(x => DebloatGuard.CapabilityMatches(capability, x));
            return new(true, null, restart ? "Restart Windows to finish." : null, gone);
        }

        public DebloatOutcome RestoreCapability(string capability, IReadOnlyList<string> savedNames)
        {
            Calls.Add("restore-capability " + capability);
            RestoredWith = savedNames;
            return new(true);
        }

        public DebloatOutcome RemoveOptionalFeature(string feature)
        {
            Calls.Add("remove-feature " + feature);
            if (error is not null) return new(false, error);
            if (!stillListedUntilRestart) pc.Features.Remove(feature);
            return new(true, null, restart ? "Restart Windows to finish." : null);
        }

        public DebloatOutcome RestoreOptionalFeature(string feature) { Calls.Add("restore-feature " + feature); return new(true); }
    }

    private static LocalDebloatChanger Changer(FakeDebloatPc pc, IDebloatPlaybooks books) => new(pc, new AppxRemover(pc, pc, pc), books, Catalog);

    [Fact]
    public void AnInstalledCapabilityIsFoundWithOrWithoutItsBuildNumberAndAnotherWithTheSamePrefixIsNot()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134", "App.StepsRecorder", "Hello.Face.Migration.20134", "Language.Basic" } };

        var ids = DebloatScan.Run(pc, Catalog).Entries.Select(x => x.Id).ToList();

        Assert.Contains("cap-hello-face", ids);
        Assert.Contains("cap-steps-recorder", ids);
        Assert.DoesNotContain("cap-openssh-client", ids);
        Assert.DoesNotContain("cap-internet-explorer", ids);
        Assert.Equal(DebloatKind.Capability, DebloatScan.Find(pc, Catalog, "cap-hello-face")!.Item.Kind);
        Assert.Equal(1, DebloatScan.Find(pc, Catalog, "cap-hello-face")!.AppCount);
    }

    [Fact]
    public void AnOptionalFeatureThatIsOnIsFoundAndOneThatIsOffIsNot()
    {
        var pc = new FakeDebloatPc { Features = { "TelnetClient" } };

        var ids = DebloatScan.Run(pc, Catalog).Entries.Select(x => x.Id).ToList();

        Assert.Contains("feat-telnet", ids);
        Assert.DoesNotContain("feat-tftp", ids);
        Assert.Null(DebloatScan.Find(pc, Catalog, "feat-tftp"));
    }

    [Fact]
    public void ACapabilityIsRemovedAndTheExactNamesAreReportedForPuttingItBack()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134" } };
        var books = new Books(pc);

        var outcome = Changer(pc, books).Change(new("cap-hello-face"));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(["Hello.Face.20134~~~~0.0.1.0"], outcome.Families);
        Assert.Equal(["remove-capability Hello.Face"], books.Calls);
        Assert.Null(DebloatScan.Find(pc, Catalog, "cap-hello-face"));
    }

    [Fact]
    public void ACapabilityThatWindowsFinishesAfterARestartIsStillListedButIsNotAFailure()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134" } };

        var outcome = Changer(pc, new Books(pc, stillListedUntilRestart: true, restart: true)).Change(new("cap-hello-face"));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("Restart Windows to finish.", outcome.Note);
    }

    [Fact]
    public void ACapabilityThatIsStillThereWithNoRestartToFinishItIsReportedAsFailed()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134" } };

        var outcome = Changer(pc, new Books(pc, stillListedUntilRestart: true)).Change(new("cap-hello-face"));

        Assert.False(outcome.Ok);
        Assert.Contains("still on this PC", outcome.Error);
    }

    [Fact]
    public void AFailedCapabilityRemovalSaysWhy()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134" } };

        var outcome = Changer(pc, new Books(pc, error: "Windows would not remove it.")).Change(new("cap-hello-face"));

        Assert.False(outcome.Ok);
        Assert.Equal("Windows would not remove it.", outcome.Error);
    }

    [Fact]
    public void ACapabilityThatIsAlreadyGoneIsAnAnswerNotAnErrorAndNothingRuns()
    {
        var pc = new FakeDebloatPc();
        var books = new Books(pc);

        var outcome = Changer(pc, books).Change(new("cap-hello-face"));

        Assert.True(outcome.Ok);
        Assert.Contains("already gone", outcome.Note);
        Assert.Empty(books.Calls);
    }

    [Fact]
    public void AnOptionalFeatureIsSwitchedOffAndBackOn()
    {
        var pc = new FakeDebloatPc { Features = { "TelnetClient" } };
        var books = new Books(pc);
        var changer = Changer(pc, books);

        Assert.True(changer.Change(new("feat-telnet")).Ok);
        Assert.True(changer.Change(new("feat-telnet", true)).Ok);

        Assert.Equal(["remove-feature TelnetClient", "restore-feature TelnetClient"], books.Calls);
        Assert.Empty(pc.Features);
    }

    [Fact]
    public void APutBackOnlyPassesNamesThatBelongToTheCapability()
    {
        var pc = new FakeDebloatPc();
        var books = new Books(pc);
        var changer = Changer(pc, books);

        Assert.False(changer.Change(new("cap-hello-face", true, ["OpenSSH.Server~~~~0.0.1.0"])).Ok);
        Assert.False(changer.Change(new("cap-hello-face", true, ["Hello.Face.Migration.20134~~~~0.0.1.0"])).Ok);
        Assert.False(changer.Change(new("cap-hello-face", true, ["Hello.Face.20134'; calc; '"])).Ok);
        Assert.Empty(books.Calls);

        Assert.True(changer.Change(new("cap-hello-face", true, ["Hello.Face.20134~~~~0.0.1.0"])).Ok);
        Assert.Equal(["Hello.Face.20134~~~~0.0.1.0"], books.RestoredWith);
    }

    [Fact]
    public async Task ARemovedCapabilityIsRememberedAndPutBackWithoutWinGet()
    {
        var pc = new FakeDebloatPc { Capabilities = { "Hello.Face.20134" } };
        var books = new Books(pc);
        var history = new DebloatHistory(Path.Combine(Path.GetTempPath(), "tidywindow-debloat-" + Guid.NewGuid().ToString("N")));
        var commands = new List<CommandSpec>();
        var manager = new DebloatManager(Changer(pc, books), () => Task.CompletedTask, history, new DebloatReinstaller(new CountingRunner(commands), new WinGetLocator()));

        var removed = await manager.RemoveAsync(DebloatScan.Find(pc, Catalog, "cap-hello-face")!);

        Assert.True(removed.Ok, removed.Error);
        Assert.Equal(["Hello.Face.20134~~~~0.0.1.0"], history.Get("cap-hello-face")!.Families);

        var restored = await manager.RestoreAsync(Catalog.Single(x => x.Id == "cap-hello-face"));

        Assert.True(restored.Ok, restored.Error);
        Assert.False(restored.AllowedOnly);
        Assert.Equal(["Hello.Face.20134~~~~0.0.1.0"], books.RestoredWith);
        Assert.Empty(commands);
        Assert.Empty(history.All());
    }

    [Fact]
    public async Task AnOptionalFeatureIsPutBackWithoutWinGetToo()
    {
        var pc = new FakeDebloatPc { Features = { "TelnetClient" } };
        var history = new DebloatHistory(Path.Combine(Path.GetTempPath(), "tidywindow-debloat-" + Guid.NewGuid().ToString("N")));
        history.Add(new("feat-telnet", "Telnet client", DateTimeOffset.Now, []));
        var commands = new List<CommandSpec>();
        var manager = new DebloatManager(Changer(pc, new Books(pc)), () => Task.CompletedTask, history, new DebloatReinstaller(new CountingRunner(commands), new WinGetLocator()));

        var outcome = await manager.RestoreAsync(Catalog.Single(x => x.Id == "feat-telnet"));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Empty(commands);
        Assert.Empty(history.All());
    }

    private sealed class CountingRunner(List<CommandSpec> commands) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { commands.Add(command); return Task.FromResult(new CommandResult(0, "", "")); }
    }

    private sealed class WinGetLocator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => manager == ManagerKind.Winget ? "winget.exe" : null;
        public string PowerShell => "powershell.exe";
    }

    [Fact]
    public void TheScanOnlyReadsWhatTheCatalogNeeds()
    {
        var spy = new SpySystem();
        var apps = Catalog.Where(x => x.Kind == DebloatKind.Appx).Take(3).ToList();

        DebloatScan.Run(spy, apps);

        Assert.Equal(1, spy.PackageReads);
        Assert.Equal(1, spy.ProvisionedReads);
        Assert.Equal(0, spy.CapabilityReads);
        Assert.Equal(0, spy.PlaybookReads);
    }

    [Fact]
    public void EverythingTheCatalogNeedsIsReadOnce()
    {
        var spy = new SpySystem();

        DebloatScan.Run(spy, Catalog);

        Assert.Equal([1, 1, 1, 1], new[] { spy.PackageReads, spy.ProvisionedReads, spy.CapabilityReads, spy.PlaybookReads });
    }

    [Fact]
    public void AReadThatFailsFailsTheScanWithItsOwnProblemNotAListOfProblems()
    {
        var spy = new SpySystem { Fail = true };

        var ex = Assert.Throws<InvalidOperationException>(() => DebloatScan.Run(spy, Catalog));

        Assert.Equal("no packages", ex.Message);
    }

    private sealed class SpySystem : IDebloatSystem
    {
        private int packages, provisioned, capabilities, playbooks;
        public bool Fail;
        public int PackageReads => packages;
        public int ProvisionedReads => provisioned;
        public int CapabilityReads => capabilities;
        public int PlaybookReads => playbooks;
        public int Build => 26300;
        public IReadOnlyList<AppxFact> Packages()
        {
            Interlocked.Increment(ref packages);
            if (Fail) throw new InvalidOperationException("no packages");
            return [];
        }
        public IReadOnlyList<ProvisionedFact> Provisioned() { Interlocked.Increment(ref provisioned); return []; }
        public IReadOnlySet<string> InstalledCapabilities() { Interlocked.Increment(ref capabilities); return new HashSet<string>(); }
        public PlaybookFacts Playbooks(string? userSid = null) { Interlocked.Increment(ref playbooks); return new(false, [], false, true, false); }
    }
}

/// <summary>Apps the catalog does not know about, found because Windows installs them for every new account.</summary>
public sealed class DebloatDiscoveryTests
{
    private static readonly IReadOnlyList<DebloatItem> Catalog = DebloatCatalog.Load();

    private static ProvisionedFact Staged(string name, string publisher = "abc") => new(name, $"{name}_1.0.0.0_neutral_~_{publisher}");

    private static IReadOnlyList<DebloatEntry> Found(FakeDebloatPc pc) => DebloatScan.Run(pc, Catalog).Entries.Where(x => x.Item.Dynamic).ToList();

    [Fact]
    public void AnAppTheCatalogDoesNotKnowIsOfferedAsACarefulPreInstalledItem()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc")], Names = { ["Acme.CoolTool"] = "Cool Tool" } };

        var scan = DebloatScan.Run(pc, Catalog);

        var entry = Assert.Single(scan.Entries);
        Assert.Equal("discovered:Acme.CoolTool", entry.Id);
        Assert.Equal(DebloatDiscovery.IdFor("Acme.CoolTool"), entry.Id);
        Assert.Equal("Cool Tool", entry.Item.Name);
        Assert.Equal(DebloatGroup.Manufacturer, entry.Item.Group);
        Assert.Equal("Pre-installed", entry.Item.Topic);
        Assert.Equal(DebloatRisk.Careful, entry.Item.Risk);
        Assert.False(entry.Item.Recommended);
        Assert.True(entry.Item.Dynamic);
        Assert.Equal(DebloatKind.Appx, entry.Item.Kind);
        Assert.Equal(["Acme.CoolTool"], entry.Item.Packages);
        Assert.Equal(["Discovered on this PC"], entry.Item.Sources);
        Assert.NotEmpty(entry.Item.Summary);
        Assert.Contains("every account", entry.Item.Effect);
        Assert.Single(entry.Packages);
        Assert.Single(entry.Provisioned);
        Assert.True(entry.CanRemove);
        // The catalog's own count does not include what was found by itself.
        Assert.Equal(Catalog.Count, scan.NotOnThisPc);
    }

    [Theory]
    [InlineData("Microsoft.SomethingNew", DebloatGroup.Microsoft)]
    [InlineData("MicrosoftCorporationII.NewApp", DebloatGroup.Microsoft)]
    [InlineData("MicrosoftWindows.NewThing", DebloatGroup.Microsoft)]
    [InlineData("Acme.Thing", DebloatGroup.Manufacturer)]
    [InlineData("MicrosoftlikeCo.Thing", DebloatGroup.Manufacturer)]
    public void TheTabDependsOnWhoMadeIt(string name, DebloatGroup group) => Assert.Equal(group, Assert.Single(Found(new FakeDebloatPc { Staged = [Staged(name)] })).Item.Group);

    [Fact]
    public void WithoutANameFromWindowsAReadableOneIsMadeFromThePackageName()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool"), Staged("Microsoft.BrandNewThing")] };

        var names = Found(pc).Select(x => x.Item.Name).Order().ToList();

        Assert.Equal(["Acme Cool Tool", "Brand New Thing"], names);
    }

    [Fact]
    public void ANameThatIsOnlyAResourceReferenceIsNotShown()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc") with { DisplayName = "ms-resource:AppName" }] };

        Assert.Equal("Acme Cool Tool", Assert.Single(Found(pc)).Item.Name);
    }

    [Fact]
    public void ANameThePackageListCarriesIsUsedWhenNothingElseKnowsOne()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc") with { DisplayName = "Cool Tool Pro" }] };

        Assert.Equal("Cool Tool Pro", Assert.Single(Found(pc)).Item.Name);
    }

    [Theory]
    [InlineData("Microsoft.WindowsStore")]
    [InlineData("Microsoft.HEVCVideoExtension")]
    [InlineData("NVIDIACorp.NVIDIAControlPanel")]
    [InlineData("MicrosoftWindows.Client.CBS")]
    [InlineData("1527c705-839a-4832-9118-54d4Bd6a0c89")]
    [InlineData("Microsoft.VCLibs.140.00")]
    public void WhatIsProtectedIsNeverOffered(string name) => Assert.Empty(Found(new FakeDebloatPc { Staged = [Staged(name)] }));

    [Theory]
    [InlineData("AD2F1837.HPSystemEventUtility")]
    [InlineData("AD2F1837.HPAudioControl")]
    [InlineData("B9ECED6F.ArmouryCrate")]
    [InlineData("E0469640.LenovoUtility")]
    [InlineData("DellInc.DellPowerManager")]
    [InlineData("DellInc.DellDigitalDelivery")]
    public void AMakersHardwareControlsThatTheCatalogKeepsAreNeverOffered(string name) => Assert.Empty(Found(new FakeDebloatPc { Staged = [Staged(name)] }));

    [Fact]
    public void AnAppAnItemAlreadyCoversIsNotOfferedASecondTime()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Clipchamp.Clipchamp"), Staged("AD2F1837.HPSupportAssistant")] };

        var scan = DebloatScan.Run(pc, Catalog);

        Assert.Equal(["clipchamp", "oem-hp"], scan.Entries.Select(x => x.Id).Order());
        Assert.DoesNotContain(scan.Entries, x => x.Item.Dynamic);
    }

    [Fact]
    public void AFrameworkIsNeverOffered()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.Runtime")], Installed = [FakeDebloatPc.Package("Acme.Runtime", "abc", framework: true)] };

        Assert.Empty(Found(pc));
    }

    [Fact]
    public void AnAppSomebodyInstalledThemselvesIsNotOfferedBecauseWindowsDoesNotStageIt()
    {
        var pc = new FakeDebloatPc { Installed = [FakeDebloatPc.Package("Acme.UserApp", "abc")] };

        Assert.Empty(Found(pc));
    }

    [Fact]
    public void AnAppStagedUnderTwoVersionsIsOneItem()
    {
        var pc = new FakeDebloatPc { Staged = [new("Acme.CoolTool", "Acme.CoolTool_1.0.0.0_neutral_~_abc"), new("acme.cooltool", "Acme.CoolTool_2.0.0.0_neutral_~_abc")] };

        var entry = Assert.Single(Found(pc));

        Assert.Equal(2, entry.Provisioned.Count);
    }

    [Fact]
    public void ANameThatIsNotAPlainPackageNameIsNeverOffered() =>
        Assert.Empty(Found(new FakeDebloatPc { Staged = [new("Acme Tool; calc", "Acme.Tool_1.0.0.0_neutral_~_abc"), new("..\\Run", "x_1_neutral_~_abc")] }));

    [Theory]
    [InlineData("Microsoft.BingNews", "Bing News")]
    [InlineData("MicrosoftCorporationII.WindowsSubsystemForLinux", "Windows Subsystem For Linux")]
    [InlineData("AD2F1837.HPSupportAssistant", "HP Support Assistant")]
    [InlineData("828B5831.HiddenCityMysteryofShadows", "Hidden City Mysteryof Shadows")]
    [InlineData("Acme.CoolTool", "Acme Cool Tool")]
    [InlineData("Solo", "Solo")]
    [InlineData("Microsoft.", "Microsoft")]
    public void ANameIsMadeReadable(string package, string expected) => Assert.Equal(expected, DebloatDiscovery.FriendlyName(package));

    [Theory]
    [InlineData("discovered:Acme.CoolTool", true, "Acme.CoolTool")]
    [InlineData("DISCOVERED:Acme.CoolTool", true, "Acme.CoolTool")]
    [InlineData("discovered:", false, "")]
    [InlineData("discovered:a b", false, "")]
    [InlineData("discovered:..\\Run", false, "")]
    [InlineData("discovered:a;calc", false, "")]
    [InlineData("clipchamp", false, "")]
    [InlineData(null, false, "")]
    public void OnlyAPlainPackageNameIsReadFromAnId(string? id, bool expected, string name)
    {
        Assert.Equal(expected, DebloatDiscovery.TryParsePackageName(id, out var parsed));
        Assert.Equal(name, parsed);
    }

    [Fact]
    public void ARemovedAppCanBeRebuiltFromWhatWasSavedSoItCanBePutBackAfterARestart()
    {
        var saved = new DebloatRemoved("discovered:Acme.CoolTool", "Cool Tool", DateTimeOffset.Now, ["Acme.CoolTool_abc"]);

        var item = DebloatDiscovery.ForSaved(saved)!;

        Assert.True(item.Dynamic);
        Assert.Equal("Cool Tool", item.Name);
        Assert.Equal(["Acme.CoolTool"], item.Packages);
        Assert.Null(DebloatDiscovery.ForSaved(saved with { Id = "clipchamp" }));
        Assert.Null(DebloatDiscovery.ForSaved(saved with { Id = "discovered:Microsoft.WindowsStore" }));
        Assert.Null(DebloatDiscovery.ForSaved(saved with { Id = "discovered:a b" }));
    }

    [Fact]
    public void ADiscoveredAppIsRemovedForEveryAccountAndWindowsIsToldNotToInstallItAgain()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc")] };
        var changer = new LocalDebloatChanger(pc, new AppxRemover(pc, pc, pc), new AppxRemoverTests.NoPlaybooks(), Catalog);

        var outcome = changer.Change(new("discovered:Acme.CoolTool"));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Empty(pc.Installed);
        Assert.Empty(pc.Staged);
        Assert.Contains("Acme.CoolTool_abc", pc.Deprovisioned);
        Assert.Equal(["Acme.CoolTool_abc"], outcome.Families);
    }

    [Fact]
    public void TheHelperJudgesADiscoveredAppAgainAndRefusesAForgedRequest()
    {
        var pc = new FakeDebloatPc
        {
            Installed = [FakeDebloatPc.Package("Acme.UserApp", "abc"), FakeDebloatPc.Package("Acme.Runtime", "abc", framework: true), FakeDebloatPc.Package("Microsoft.WindowsStore"), FakeDebloatPc.Package("Clipchamp.Clipchamp", "yxz26nhyzhsrt")],
            Staged = [Staged("Acme.Runtime"), Staged("Microsoft.WindowsStore"), Staged("AD2F1837.HPSystemEventUtility"), Staged("Clipchamp.Clipchamp", "yxz26nhyzhsrt"), Staged("MicrosoftWindows.Client.CBS")]
        };
        var changer = new LocalDebloatChanger(pc, new AppxRemover(pc, pc, pc), new AppxRemoverTests.NoPlaybooks(), Catalog);

        // Installed by somebody, not staged by Windows.
        Assert.Contains("not set up by Windows", changer.Change(new("discovered:Acme.UserApp")).Error);
        // A framework, a protected package, one a catalog item keeps on purpose, one a catalog item covers, and something that is not a package name.
        Assert.False(changer.Change(new("discovered:Acme.Runtime")).Ok);
        Assert.False(changer.Change(new("discovered:Microsoft.WindowsStore")).Ok);
        Assert.False(changer.Change(new("discovered:MicrosoftWindows.Client.CBS")).Ok);
        Assert.False(changer.Change(new("discovered:AD2F1837.HPSystemEventUtility")).Ok);
        Assert.False(changer.Change(new("discovered:Clipchamp.Clipchamp")).Ok);
        Assert.False(changer.Change(new("discovered:a b; calc")).Ok);
        Assert.False(changer.Change(new("discovered:")).Ok);

        Assert.Empty(pc.Log);
        Assert.Equal(4, pc.Installed.Count);
    }

    [Fact]
    public void ADiscoveredAppThatIsAlreadyGoneIsAnAnswerNotAnError()
    {
        var pc = new FakeDebloatPc();
        var changer = new LocalDebloatChanger(pc, new AppxRemover(pc, pc, pc), new AppxRemoverTests.NoPlaybooks(), Catalog);

        var outcome = changer.Change(new("discovered:Acme.CoolTool"));

        Assert.True(outcome.Ok);
        Assert.Contains("already gone", outcome.Note);
    }

    [Fact]
    public void APutBackAllowsOnlyFamiliesOfThatAppAndNothingProtected()
    {
        var pc = new FakeDebloatPc { Deprovisioned = ["Acme.CoolTool_abc", "Microsoft.WindowsStore_8wekyb3d8bbwe", "Acme.Other_abc"] };
        var changer = new LocalDebloatChanger(pc, new AppxRemover(pc, pc, pc), new AppxRemoverTests.NoPlaybooks(), Catalog);

        Assert.False(changer.Change(new("discovered:Acme.CoolTool", true, ["Microsoft.WindowsStore_8wekyb3d8bbwe"])).Ok);
        Assert.False(changer.Change(new("discovered:Acme.CoolTool", true, ["Acme.Other_abc"])).Ok);
        Assert.False(changer.Change(new("discovered:Microsoft.WindowsStore", true, ["Microsoft.WindowsStore_8wekyb3d8bbwe"])).Ok);
        Assert.Contains("Microsoft.WindowsStore_8wekyb3d8bbwe", pc.Deprovisioned);
        Assert.Contains("Acme.Other_abc", pc.Deprovisioned);

        Assert.True(changer.Change(new("discovered:Acme.CoolTool", true, ["Acme.CoolTool_abc"])).Ok);
        Assert.DoesNotContain("Acme.CoolTool_abc", pc.Deprovisioned);
    }

    [Fact]
    public async Task ADiscoveredAppRemovedInOneSessionCanBePutBackInTheNext()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tidywindow-debloat-" + Guid.NewGuid().ToString("N"));
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc")] };
        var changer = new LocalDebloatChanger(pc, new AppxRemover(pc, pc, pc), new AppxRemoverTests.NoPlaybooks(), Catalog);
        var first = new DebloatManager(changer, () => Task.CompletedTask, new DebloatHistory(folder));
        var entry = DebloatScan.Run(pc, Catalog).Entries.Single();

        Assert.True((await first.RemoveAsync(entry)).Ok);

        // A new session knows nothing of the scan; the item is rebuilt from the history file.
        var second = new DebloatManager(changer, () => Task.CompletedTask, new DebloatHistory(folder));
        var saved = Assert.Single(second.History.All());
        var item = DebloatDiscovery.ForSaved(saved)!;
        var outcome = await second.RestoreAsync(item);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Empty(pc.Deprovisioned);
        Directory.Delete(folder, true);
    }

    [Fact]
    public void ADiscoveredAppGetsItsPictureFromItsPackageLikeAnyOther()
    {
        var pc = new FakeDebloatPc { Staged = [Staged("Acme.CoolTool")], Installed = [FakeDebloatPc.Package("Acme.CoolTool", "abc") with { InstallLocation = @"C:\Program Files\WindowsApps\Acme.CoolTool_1.0.0.0_x64__abc" }] };

        var query = IconHints.ForDebloat(Assert.Single(Found(pc)));

        Assert.NotNull(query);
        Assert.Equal("Acme.CoolTool", query!.Name);
        Assert.Equal(@"C:\Program Files\WindowsApps\Acme.CoolTool_1.0.0.0_x64__abc", query.InstallLocation);
        Assert.Equal("Acme.CoolTool_abc", query.PackageFamilyName);
    }
}

/// <summary>Asking Windows only for an item's own packages, and ending a package's programs before it is removed.</summary>
public sealed class DebloatTargetedWorkTests
{
    private static readonly IReadOnlyList<DebloatItem> Catalog = DebloatCatalog.Load();

    [Fact]
    public void FindingOneItemAsksForItsOwnPackagesNotForEveryPackage()
    {
        var pc = new FakeDebloatPc { Installed = [FakeDebloatPc.Package("Clipchamp.Clipchamp", "yxz26nhyzhsrt"), FakeDebloatPc.Package("Microsoft.BingNews")] };

        var entry = DebloatScan.Find(pc, Catalog, "clipchamp")!;

        Assert.Single(entry.Packages);
        Assert.Equal(0, pc.FullListings);
        Assert.Equal(["Clipchamp.Clipchamp"], pc.Asked);
    }

    [Fact]
    public void ARemovalChecksItsResultWithAnotherTargetedQuestion()
    {
        var pc = new FakeDebloatPc { Installed = [FakeDebloatPc.Package("Clipchamp.Clipchamp", "yxz26nhyzhsrt")] };
        var remover = new AppxRemover(pc, pc, pc);

        Assert.True(remover.Remove(DebloatScan.Find(pc, Catalog, "clipchamp")!).Ok);

        Assert.Equal(0, pc.FullListings);
        Assert.Equal(2, pc.Asked.Count);
    }

    [Fact]
    public void ThePackagesProgramsAreEndedJustBeforeItIsRemoved()
    {
        const string location = @"C:\Program Files\WindowsApps\Clipchamp.Clipchamp_1.0.0.0_x64__yxz26nhyzhsrt";
        var pc = new FakeDebloatPc { Installed = [FakeDebloatPc.Package("Clipchamp.Clipchamp", "yxz26nhyzhsrt") with { InstallLocation = location }] };
        var remover = new AppxRemover(pc, pc, pc, (full, folder) => pc.Log.Add($"stop {full} {folder}"));

        Assert.True(remover.Remove(DebloatScan.Find(pc, Catalog, "clipchamp")!).Ok);

        var stop = pc.Log.IndexOf($"stop Clipchamp.Clipchamp_1.0.0.0_x64__yxz26nhyzhsrt {location}");
        Assert.True(stop >= 0, string.Join(" | ", pc.Log));
        Assert.True(stop < pc.Log.IndexOf("remove Clipchamp.Clipchamp_1.0.0.0_x64__yxz26nhyzhsrt"));
    }

    [Fact]
    public void NothingIsEndedForAPackageTheRemoverRefuses()
    {
        var pc = new FakeDebloatPc();
        var stopped = new List<string>();
        var remover = new AppxRemover(pc, pc, pc, (full, _) => stopped.Add(full));

        Assert.False(remover.Remove(new DebloatEntry(Catalog.Single(x => x.Id == "clipchamp"), [FakeDebloatPc.Package("Microsoft.WindowsStore")], [], null)).Ok);

        Assert.Empty(stopped);
    }

    private static (ProcessEntry, ProcessImageCache.Image) Running(int pid, string? path = null, string? fullName = null) =>
        (new ProcessEntry(pid, 0, 1, 1000 + pid, 0, "app"), new ProcessImageCache.Image(path, null, fullName));

    private const string Full = "Acme.Tool_1.0.0.0_x64__abc";
    private const string Folder = @"C:\Program Files\WindowsApps\Acme.Tool_1.0.0.0_x64__abc";

    [Fact]
    public void AProgramIsEndedWhenWindowsSaysItRunsForThePackageOrItsFileIsInsideThePackagesFolder()
    {
        var running = new[]
        {
            Running(100, fullName: Full),
            Running(101, path: Folder + @"\App.exe"),
            Running(102, path: @"C:\Program Files\WindowsApps\" + Full + @"\bin\Helper.exe"),
            Running(103, path: @"C:\Windows\explorer.exe"),
            Running(104, fullName: "Other.Tool_1.0.0.0_x64__abc"),
            Running(105)
        };

        Assert.Equal([100, 101, 102], DebloatProcesses.PidsOfPackage(running, Full, Folder, self: 1));
    }

    [Fact]
    public void AFolderThatOnlyStartsTheSameWayIsAnotherPackage()
    {
        var running = new[] { Running(100, path: @"C:\Program Files\WindowsApps\Acme.Tool_1.0.0.0_x64__abcdef\App.exe"), Running(101, path: @"C:\Program Files\WindowsApps\Acme.Tool_1.0.0.0_x64__abc_other\App.exe") };

        Assert.Empty(DebloatProcesses.PidsOfPackage(running, Full, Folder, self: 1));
    }

    [Fact]
    public void ThisProgramAndTheSystemAreNeverEnded()
    {
        var running = new[] { Running(0, fullName: Full), Running(4, fullName: Full), Running(77, fullName: Full), Running(78, fullName: Full) };

        Assert.Equal([78], DebloatProcesses.PidsOfPackage(running, Full, "", self: 77));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\WindowsApps\..\..")]
    [InlineData(@"Acme.Tool")]
    public void AFolderThatIsTooBroadOrNotAFullPathNeverEndsAProgramByItsLocation(string location)
    {
        var running = new[] { Running(100, path: @"C:\Windows\explorer.exe"), Running(101, path: @"C:\Program Files\Other\x.exe"), Running(102, path: @"C:\Program Files\WindowsApps\Other_1.0\x.exe") };

        Assert.Empty(DebloatProcesses.PidsOfPackage(running, Full, location, self: 1));
    }

    [Fact]
    public void EndingTheProgramsOfAPackageThatIsNotRunningDoesNothingAndDoesNotThrow()
    {
        if (!OperatingSystem.IsWindows()) return;

        DebloatProcesses.StopForPackage("Nobody.Home_1.0.0.0_x64__abc", @"C:\Program Files\WindowsApps\Nobody.Home_1.0.0.0_x64__abc");
        DebloatProcesses.StopForPackage("not a token; calc", "");
    }
}
