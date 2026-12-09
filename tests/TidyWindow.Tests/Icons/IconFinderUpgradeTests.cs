using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class IconCommandUpgradeTests
{
    private static string Expand(string text) => text.Replace("%ProgramFiles%", @"C:\Program Files", StringComparison.OrdinalIgnoreCase).Replace("%SystemRoot%", @"C:\Windows", StringComparison.OrdinalIgnoreCase);
    private static string[] Paths(string command) => IconCommand.Targets(command, Expand).Select(x => x.Path).ToArray();

    [Theory]
    [InlineData(@"explorer.exe shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")]
    [InlineData(@"""C:\Windows\explorer.exe"" ""shell:AppsFolder\Acme.Tool_abc!Main""", "Acme.Tool_abc!Main")]
    [InlineData(@"C:\Windows\explorer.exe shell:AppsFolder\Acme.Tool_abc!Main", "Acme.Tool_abc!Main")]
    [InlineData(@"shell:AppsFolder\Acme.Tool_abc!Main", "Acme.Tool_abc!Main")]
    [InlineData(@"SHELL:APPSFOLDER\Acme.Tool_abc!Main", "Acme.Tool_abc!Main")]
    public void AnAppOpenedFromTheAppsFolderIsKnownByItsId(string command, string id)
    {
        Assert.Equal(id, IconCommand.ShellAppId(command));
        // explorer.exe only opens it, so it is not a program to look at.
        Assert.Empty(Paths(command));
    }

    [Theory]
    [InlineData(@"C:\Windows\explorer.exe ""C:\Acme\acme.lnk""")]
    [InlineData(@"""C:\Acme\acme.exe"" --tray")]
    [InlineData("")]
    public void OtherCommandsHaveNoAppsFolderId(string command) => Assert.Null(IconCommand.ShellAppId(command));

    [Theory]
    [InlineData(@"\??\C:\Program Files\Acme\svc.exe -k run", @"C:\Program Files\Acme\svc.exe")]
    [InlineData(@"\SystemRoot\System32\acme.exe", @"C:\Windows\System32\acme.exe")]
    [InlineData(@"system32\acme.exe -x", @"C:\Windows\system32\acme.exe")]
    [InlineData(@"""\??\C:\Program Files\Acme\svc.exe""", @"C:\Program Files\Acme\svc.exe")]
    public void KernelStylePathsFromServicesAreMadeOrdinary(string command, string path) => Assert.Equal([path], Paths(command));

    [Theory]
    [InlineData(@"\??\C:\App\a.exe", @"C:\App\a.exe")]
    [InlineData(@"\SystemRoot\System32\x.dll", @"%SystemRoot%\System32\x.dll")]
    [InlineData(@"System32\x.dll", @"%SystemRoot%\System32\x.dll")]
    [InlineData(@"C:\App\a.exe", @"C:\App\a.exe")]
    public void NormalizePathHandlesTheKernelSpellings(string path, string expected) => Assert.Equal(expected, IconCommand.NormalizePath(path));

    [Theory]
    [InlineData(@"@%SystemRoot%\System32\shell32.dll,-16739", @"%SystemRoot%\System32\shell32.dll", -16739)]
    [InlineData(@"@""C:\App\app.dll"",-101", @"C:\App\app.dll", -101)]
    [InlineData(@"@C:\App\app.dll,-5", @"C:\App\app.dll", -5)]
    [InlineData(@"\SystemRoot\System32\imageres.dll,-5", @"%SystemRoot%\System32\imageres.dll", -5)]
    public void AnAtSignBeforeAnIconLocationIsDropped(string text, string path, int index) => Assert.Equal((path, index), IconCommand.Location(text));

    [Fact]
    public void AnIndirectStringIsNotALocationBecauseOnlyWindowsCanResolveIt()
    {
        Assert.Null(IconCommand.Location(@"@{Acme.App_1.0_x64__abc?ms-resource://Acme.App/Files/Assets/logo.png}"));
        Assert.True(IconCommand.IsIndirect(@"  @{Acme.App_1.0_x64__abc?ms-resource:Files/a.png}"));
        Assert.False(IconCommand.IsIndirect(@"@C:\a.dll,-1"));
    }

    [Theory]
    [InlineData("app-1.0.10", 1, 0, 10)]
    [InlineData("app-2.3.4-beta", 2, 3, 4)]
    [InlineData("app-7", 7, 0, 0)]
    public void ASquirrelFolderNameHasAVersion(string name, int major, int minor, int build)
    {
        var version = IconCommand.VersionOf(name)!;
        Assert.Equal((major, minor, Math.Max(version.Build, 0)), (version.Major, version.Minor, Math.Max(build, 0)));
        Assert.Null(IconCommand.VersionOf("app-latest"));
    }

    [Fact]
    public void TheNewestSquirrelFolderIsFoundByVersionNotByText()
    {
        var root = @"C:\L\Discord";
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $@"{root}\app-1.0.9\Discord.exe", $@"{root}\app-1.0.10\Discord.exe", $@"{root}\app-1.0.2\Discord.exe" };
        string[] folders = [$@"{root}\app-1.0.2", $@"{root}\app-1.0.10", $@"{root}\app-1.0.9", $@"{root}\packages"];
        Assert.Equal($@"{root}\app-1.0.10\Discord.exe", IconCommand.SquirrelApp($@"{root}\Update.exe", "--processStart Discord.exe", _ => folders, present.Contains));
    }

    [Theory]
    [InlineData(@"--processStart ""My App.exe""", "My App.exe")]
    [InlineData(@"--processStartAndWait ""My App.exe"" --x", "My App.exe")]
    [InlineData(@"--processStartAndWait=App.exe", "App.exe")]
    [InlineData(@"--processStart App.exe", "App.exe")]
    public void SquirrelLaunchArgumentsMayQuoteTheProgramName(string arguments, string exe)
    {
        var root = @"C:\L\App";
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $@"{root}\app-1.0.0\{exe}" };
        Assert.Equal($@"{root}\app-1.0.0\{exe}", IconCommand.SquirrelApp($@"{root}\Update.exe", arguments, _ => [$@"{root}\app-1.0.0"], present.Contains));
        Assert.True(IconCommand.IsSquirrelLaunch(arguments));
    }

    [Fact]
    public void VelopackAppsLiveInTheCurrentFolderNextToUpdateExe()
    {
        var root = @"C:\L\Velo";
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $@"{root}\current\app.exe" };
        Assert.Equal($@"{root}\current\app.exe", IconCommand.SquirrelApp($@"{root}\Update.exe", "--processStart app.exe", _ => [$@"{root}\packages"], present.Contains));
        Assert.Null(IconCommand.SquirrelApp($@"{root}\Other.exe", "--processStart app.exe", _ => [], present.Contains));
    }
}

public sealed class IconFinderUpgradeTests
{
    private const string Package = @"C:\Program Files\WindowsApps\Acme.Tool_1.0_x64__abc";
    private const string FullName = "Acme.Tool_1.0_x64__abc";
    private const string Family = "Acme.Tool_abc";
    private const string Ns = """xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10" """;

    private static string Manifest(string visual) => $"""<Package {Ns}><Applications><Application Id="App" Executable="app\Tool.exe"><uap:VisualElements {visual} /></Application></Applications></Package>""";
    private static string TwoApps => $"""<Package {Ns}><Applications><Application Id="Helper"><uap:VisualElements AppListEntry="none" Square44x44Logo="Assets\Helper.png" /></Application><Application Id="Main"><uap:VisualElements Square44x44Logo="Assets\Main.png" /></Application></Applications></Package>""";
    private const string Logo = """Square44x44Logo="Assets\Square44x44Logo.png" """;

    private static IReadOnlyList<IconRef> Find(FakeIconPc pc, IconQuery query, bool dark = true) => new IconFinder(pc, () => dark).Find(query);
    private static IconRef[] Real(IReadOnlyList<IconRef> icons) => icons.Where(x => x.Source is not (IconSource.FileType or IconSource.ShellItem)).ToArray();

    // ---- Identity ----

    [Fact]
    public void IconRefsOfDifferentSourcesNeverShareAKey()
    {
        var keys = new[] { IconSource.Program, IconSource.ShellApp, IconSource.ShellItem, IconSource.FileType }.Select(x => new IconRef(@"C:\a.exe", 0, x).Key).ToList();
        Assert.Equal(4, keys.Distinct().Count());
        // Program, Folder, DisplayIcon and the like are the same file read the same way.
        Assert.Equal(new IconRef(@"C:\a.exe", 0, IconSource.Folder).Key, new IconRef(@"C:\A.EXE", 0, IconSource.Program).Key);
    }

    [Fact]
    public void TheQueryKeyCoversEveryFact()
    {
        var plain = new IconQuery("A");
        Assert.NotEqual(plain.Key, (plain with { PackageFamilyName = "F" }).Key);
        Assert.NotEqual(plain.Key, (plain with { PackageFullName = "F" }).Key);
        Assert.NotEqual(plain.Key, (plain with { AppUserModelId = "F" }).Key);
        Assert.NotEqual(plain.Key, (plain with { ShortcutPath = "F" }).Key);
    }

    [Fact]
    public void AShellItemIsSpecificButAlwaysComesAfterTheSpecificPlaces()
    {
        var pc = new FakeIconPc().Has(@"C:\Program Files\Acme\acme.exe", @"C:\Program Files\Acme\acme.ico");
        var icons = Find(pc, new("Acme", @"""C:\Program Files\Acme\acme.exe""", DisplayIcon: @"C:\Program Files\Acme\acme.ico"));
        Assert.Equal([IconSource.DisplayIcon, IconSource.Program, IconSource.ShellItem, IconSource.FileType], icons.Select(x => x.Source));
        Assert.True(IconFinder.IsSpecific([new(@"C:\a.exe", 0, IconSource.ShellItem)]));
        Assert.True(IconFinder.IsSpecific([new("Pkg!App", 0, IconSource.ShellApp)]));
    }

    // ---- Store apps ----

    [Fact]
    public void AnAppUserModelIdAloneGivesTheStartIcon()
    {
        var icons = Find(new FakeIconPc(), new("Tool", AppUserModelId: "Acme.Tool_abc!App"));
        Assert.Equal([new IconRef("Acme.Tool_abc!App", 0, IconSource.ShellApp)], icons);
    }

    [Fact]
    public void TheCommandThatOpensTheAppsFolderIsResolvedByItsIdNotThroughExplorer()
    {
        var pc = new FakeIconPc().Has(@"C:\Windows\explorer.exe");
        Assert.Equal([new IconRef("Acme.Tool_abc!App", 0, IconSource.ShellApp)], Find(pc, new("Tool", @"explorer.exe shell:AppsFolder\Acme.Tool_abc!App")));
        Assert.Equal([new IconRef("Acme.Tool_abc!App", 0, IconSource.ShellApp)], Find(pc, new("Tool", @"""C:\Windows\explorer.exe"" ""shell:AppsFolder\Acme.Tool_abc!App""")));
    }

    [Fact]
    public void APackageFamilyNameFindsTheAppStartListsForIt()
    {
        var pc = new FakeIconPc();
        pc.Apps.Add(new("Other", "Other.App_xyz!App", "Other.App_xyz", ""));
        pc.Apps.Add(new("Acme Tool", "Acme.Tool_abc!Main", Family, ""));
        Assert.Equal([new IconRef("Acme.Tool_abc!Main", 0, IconSource.ShellApp)], Find(pc, new("Tool", PackageFamilyName: Family)));
        Assert.Empty(Find(pc, new("Tool", PackageFamilyName: "Acme.Tool_other")));
    }

    [Fact]
    public void ADeclaredFamilyWithAManifestGetsTheLogoAndTheDerivedAppId()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Main.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = TwoApps;
        var icons = Real(Find(pc, new("Tool", InstallLocation: Package, PackageFamilyName: Family)));
        Assert.Equal([new IconRef($@"{Package}\Assets\Main.png", 0, IconSource.Package), new IconRef("Acme.Tool_abc!Main", 0, IconSource.ShellApp)], icons);
    }

    [Fact]
    public void AFullNameLocatesThePackageFolderAndDerivesTheFamily()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Square44x44Logo.scale-200.png");
        pc.PackagePaths[FullName] = Package;
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        var icons = Real(Find(pc, new("Tool", PackageFullName: FullName)));
        Assert.Equal([new IconRef($@"{Package}\Assets\Square44x44Logo.scale-200.png", 0, IconSource.Package), new IconRef("Acme.Tool_abc!App", 0, IconSource.ShellApp)], icons);
    }

    [Fact]
    public void AFamilyNameLocatesThePackageFolderToo()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Square44x44Logo.scale-200.png");
        pc.PackagePaths[Family] = Package;
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        Assert.Equal(IconSource.Package, Find(pc, new("Tool", PackageFamilyName: Family))[0].Source);
    }

    [Fact]
    public void ThePackageOfAnUnlistedFolderGetsNoStartIconBecauseNothingSaysItIsOne()
    {
        // Only a folder: no id, no family, and Start does not list it.
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Square44x44Logo.scale-200.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        Assert.DoesNotContain(Find(pc, new("Tool", InstallLocation: Package)), x => x.Source == IconSource.ShellApp);
        pc.Apps.Add(new("Tool", "Acme.Tool_abc!App", Family, ""));
        Assert.Contains(Find(pc, new("Tool", InstallLocation: Package)), x => x is { Source: IconSource.ShellApp, Path: "Acme.Tool_abc!App" });
    }

    [Fact]
    public void TheManifestApplicationNamedByTheAppIdSuppliesItsOwnLogo()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Helper.png", $@"{Package}\Assets\Main.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = TwoApps;
        Assert.Equal($@"{Package}\Assets\Helper.png", Find(pc, new("Tool", InstallLocation: Package, AppUserModelId: "Acme.Tool_abc!Helper"))[0].Path);
        // Without an id, the application that has a visible tile is the app.
        Assert.Equal($@"{Package}\Assets\Main.png", Find(pc, new("Tool", InstallLocation: Package))[0].Path);
    }

    [Fact]
    public void TheManifestsOtherLogoAttributesAreTriedInOrder()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\Small.png", $@"{Package}\Assets\Wide.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest("""Square44x44Logo="Assets\Missing.png" Square30x30Logo="Assets\Small.png" Logo="Assets\Wide.png" """);
        Assert.Equal($@"{Package}\Assets\Small.png", Find(pc, new("Tool", InstallLocation: Package))[0].Path);
    }

    [Fact]
    public void LogosInScaleAndThemeFoldersAreFoundAndTheThemeOfTheAppPicksOne()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\scale-200\Square44x44Logo.png", $@"{Package}\Assets\theme-dark\Square44x44Logo.png",
            $@"{Package}\Assets\theme-light\Square44x44Logo.png", $@"{Package}\Assets\contrast-white\Square44x44Logo.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        Assert.Equal($@"{Package}\Assets\theme-dark\Square44x44Logo.png", Find(pc, new("Tool", InstallLocation: Package), dark: true)[0].Path);
        Assert.Equal($@"{Package}\Assets\theme-light\Square44x44Logo.png", Find(pc, new("Tool", InstallLocation: Package), dark: false)[0].Path);
    }

    [Fact]
    public void ANestedQualifierFolderIsSearchedTwoLevelsDeep()
    {
        var pc = new FakeIconPc().Has($@"{Package}\Assets\theme-dark\scale-200\Square44x44Logo.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        Assert.Equal($@"{Package}\Assets\theme-dark\scale-200\Square44x44Logo.png", Find(pc, new("Tool", InstallLocation: Package))[0].Path);
    }

    [Fact]
    public void ALogoMissingFromTheFolderIsResolvedThroughThePackageIndexByFullName()
    {
        // Windows 11 keeps scale packs in separate resource packages, so the file is not under the app's folder.
        var resolved = @"C:\Program Files\WindowsApps\Acme.Tool.Scale_1.0_x64__abc\Assets\Square44x44Logo.scale-200.png";
        var pc = new FakeIconPc().Has(resolved);
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        pc.Indirect[$"@{{{FullName}?ms-resource://Acme.Tool/Files/Assets/Square44x44Logo.png}}"] = resolved;
        Assert.Equal(new IconRef(resolved, 0, IconSource.Package), Find(pc, new("Tool", InstallLocation: Package))[0]);
    }

    [Fact]
    public void ALogoMissingFromTheFolderIsResolvedThroughResourcesPriToo()
    {
        var resolved = @"C:\Elsewhere\Square44x44Logo.png";
        var pc = new FakeIconPc().Has(resolved);
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        pc.Indirect[$@"@{{{Package}\resources.pri?ms-resource:///Files/Assets/Square44x44Logo.png}}"] = resolved;
        Assert.Equal(new IconRef(resolved, 0, IconSource.Package), Find(pc, new("Tool", InstallLocation: Package))[0]);
    }

    [Fact]
    public void TheFullNameForTheIndexIsLookedUpFromTheFamilyWhenOnlyTheFamilyIsKnown()
    {
        var resolved = @"C:\Elsewhere\logo.png";
        var pc = new FakeIconPc().Has(resolved);
        pc.PackagePaths[Family] = @"C:\Program Files\WindowsApps\Acme.Tool_x";   // not a full name, so none can be taken from the folder
        pc.Texts[@"C:\Program Files\WindowsApps\Acme.Tool_x\AppxManifest.xml"] = Manifest(Logo);
        pc.FullNames[Family] = FullName;
        pc.Indirect[$"@{{{FullName}?ms-resource://Acme.Tool/Files/Assets/Square44x44Logo.png}}"] = resolved;
        Assert.Equal(new IconRef(resolved, 0, IconSource.Package), Find(pc, new("Tool", PackageFamilyName: Family))[0]);
    }

    [Fact]
    public void AMsResourceLogoNameIsResolvedByWindows()
    {
        var resolved = @"C:\Elsewhere\named.png";
        var pc = new FakeIconPc().Has(resolved);
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest("""Square44x44Logo="ms-resource:Files/Logo.png" """);
        pc.Indirect[$"@{{{FullName}?ms-resource:Files/Logo.png}}"] = resolved;
        Assert.Equal(new IconRef(resolved, 0, IconSource.Package), Find(pc, new("Tool", InstallLocation: Package))[0]);
    }

    [Fact]
    public void AnExeInsideAPackageAlsoGetsTheStartIconWhenStartListsThePackage()
    {
        var exe = $@"{Package}\app\Tool.exe";
        var pc = new FakeIconPc().Has(exe, $@"{Package}\Assets\Square44x44Logo.scale-200.png");
        pc.Texts[$@"{Package}\AppxManifest.xml"] = Manifest(Logo);
        pc.Apps.Add(new("Tool", "Acme.Tool_abc!App", Family, ""));
        Assert.Equal([IconSource.Package, IconSource.ShellApp, IconSource.Program], Real(Find(pc, new("Tool", exe, exe))).Select(x => x.Source));
    }

    // ---- Aliases, shims and shortcuts ----

    [Fact]
    public void AnAppExecutionAliasIsLookedThroughToItsPackageAndProgram()
    {
        var alias = @"C:\Users\me\AppData\Local\Microsoft\WindowsApps\winget.exe";
        var target = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0_x64__8wekyb3d8bbwe\winget.exe";
        var pc = new FakeIconPc().Has(alias, target);
        pc.Aliases[alias] = new("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget", target);
        var icons = Real(Find(pc, new("WinGet", alias, alias)));
        Assert.Equal(new IconRef("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget", 0, IconSource.ShellApp), icons[0]);
        Assert.Equal(new IconRef(target, 0, IconSource.Program), icons[1]);
        Assert.DoesNotContain(icons, x => x.Path == alias);
    }

    [Fact]
    public void AScoopShimIsFollowedToTheRealProgram()
    {
        var shim = @"C:\Users\me\scoop\shims\git.exe";
        var real = @"C:\Users\me\scoop\apps\git\current\cmd\git.exe";
        var pc = new FakeIconPc().Has(shim, real);
        pc.Texts[@"C:\Users\me\scoop\shims\git.shim"] = "path = C:\\Users\\me\\scoop\\apps\\git\\current\\cmd\\git.exe\r\nargs = --x\r\n";
        var icons = Real(Find(pc, new("Git", shim, shim)));
        Assert.Equal([new IconRef(real, 0, IconSource.Program)], icons);
    }

    [Fact]
    public void ASimilarExeWithoutAShimFileIsJustItself()
    {
        var exe = @"C:\Users\me\scoop\shims\git.exe";
        Assert.Equal([new IconRef(exe, 0, IconSource.Program)], Real(Find(new FakeIconPc().Has(exe), new("Git", exe, exe))));
    }

    [Fact]
    public void AnInternetShortcutGivenAsTheShortcutPathNamesItsOwnIcon()
    {
        var url = @"C:\Users\me\Desktop\Foo.url"; var ico = @"C:\Games\foo.ico";
        var pc = new FakeIconPc().Has(url, ico);
        pc.Texts[url] = "[InternetShortcut]\r\nURL=steam://rungameid/1\r\nIconFile=C:\\Games\\foo.ico\r\nIconIndex=0\r\n";
        Assert.Equal([new IconRef(ico, 0, IconSource.Shortcut)], Find(pc, new("Foo", ShortcutPath: url)));
    }

    [Fact]
    public void AnInternetShortcutInTheStartMenuIsFoundByNameToo()
    {
        var url = @"C:\ProgramData\Start\Games\Foo.url";
        var pc = new FakeIconPc().Has(url, @"C:\Games\foo.ico");
        pc.Shortcuts.Add(url);
        pc.Texts[url] = "[InternetShortcut]\nURL=steam://x\nIconIndex=2\nIconFile=C:\\Games\\foo.ico\n";
        Assert.Equal(new IconRef(@"C:\Games\foo.ico", 2, IconSource.Shortcut), Find(pc, new("Foo"))[0]);
    }

    [Fact]
    public void AShortcutPathComesBeforeEverythingElse()
    {
        var lnk = @"C:\Users\me\Start\Acme.lnk"; var custom = @"C:\Program Files\Acme\logo.ico";
        var pc = new FakeIconPc().Has(lnk, custom, Exe, @"C:\Elsewhere\own.ico");
        pc.Links[lnk] = (Exe, custom + ",0");
        var icons = Find(pc, new("Acme", ExePath: Exe, DisplayIcon: @"C:\Elsewhere\own.ico", ShortcutPath: lnk));
        Assert.Equal([IconSource.Shortcut, IconSource.Program, IconSource.DisplayIcon], Real(icons).Select(x => x.Source).Take(3));
        Assert.Equal(custom, icons[0].Path);
    }

    private const string Exe = @"C:\Program Files\Acme\acme.exe";

    [Fact]
    public void AShortcutsAppIdAndLaunchArgumentsAreFollowed()
    {
        var root = @"C:\Users\me\AppData\Local\Discord";
        var lnk = @"C:\Users\me\Start\Discord.lnk"; var update = $@"{root}\Update.exe";
        var pc = new FakeIconPc().Has(lnk, update, $@"{root}\app-1.0.10\Discord.exe", $@"{root}\app-1.0.9\Discord.exe");
        pc.LinkFacts[lnk] = new(update, "", "--processStart Discord.exe", "com.squirrel.Discord.Discord");
        var icons = Real(Find(pc, new("Discord", ShortcutPath: lnk)));
        Assert.Equal([new IconRef("com.squirrel.Discord.Discord", 0, IconSource.ShellApp), new IconRef($@"{root}\app-1.0.10\Discord.exe", 0, IconSource.Program), new IconRef(update, 0, IconSource.Program)], icons);
    }

    [Fact]
    public void AnAdvertisedShortcutsResolvedTargetIsFollowed()
    {
        // The real system resolves a Windows Installer shortcut to the component's file; the finder just follows the target it is given.
        var lnk = @"C:\Users\me\Start\Word.lnk"; var real = @"C:\Program Files\Office\WINWORD.EXE";
        var pc = new FakeIconPc().Has(lnk, real);
        pc.LinkFacts[lnk] = new(real, @"C:\Windows\Installer\{GUID}\wordicon.exe,0");
        Assert.Equal(real, Find(pc, new("Word", ShortcutPath: lnk))[0].Path);
    }

    // ---- Registered icons ----

    [Fact]
    public void AnIndirectDisplayIconIsResolvedByWindows()
    {
        var png = @"C:\Program Files\WindowsApps\Acme.App_1_x64__abc\Assets\logo.png";
        var indirect = "@{Acme.App_1_x64__abc?ms-resource://Acme.App/Files/Assets/logo.png}";
        var pc = new FakeIconPc().Has(png);
        pc.Indirect[indirect] = png;
        Assert.Equal(new IconRef(png, 0, IconSource.DisplayIcon), Find(pc, new("Acme", DisplayIcon: indirect))[0]);
        Assert.Empty(Find(new FakeIconPc(), new("Acme", DisplayIcon: indirect)));
    }

    [Fact]
    public void ADisplayIconInAtFileFormKeepsItsResourceId()
    {
        var pc = new FakeIconPc().Has(@"C:\Windows\System32\shell32.dll");
        Assert.Equal(new IconRef(@"C:\Windows\System32\shell32.dll", -16739, IconSource.DisplayIcon), Find(pc, new("Thing", DisplayIcon: @"@%SystemRoot%\System32\shell32.dll,-16739"))[0]);
    }

    [Fact]
    public void AServicesKernelStylePathStillFindsItsProgram()
    {
        var pc = new FakeIconPc().Has(Exe, @"C:\Windows\System32\acme.exe");
        Assert.Equal(Exe, Find(pc, new("Svc", @"\??\C:\Program Files\Acme\acme.exe -svc"))[0].Path);
        Assert.Equal(@"C:\Windows\System32\acme.exe", Find(pc, new("Svc", @"\SystemRoot\System32\acme.exe"))[0].Path);
        Assert.Equal(@"C:\Windows\system32\acme.exe", Find(pc, new("Svc", @"system32\acme.exe"))[0].Path.Replace("System32", "system32"));
    }

    // ---- Install folders ----

    [Theory]
    [InlineData(@"C:\Program Files\obs-studio", @"bin\64bit\obs64.exe", "OBS Studio 30.1", @"bin\64bit\obs-ffmpeg-mux.exe")]
    [InlineData(@"C:\Program Files\JetBrains\IntelliJ IDEA 2024.1", @"bin\idea64.exe", "IntelliJ IDEA Community Edition 2024.1", @"bin\fsnotifier.exe")]
    [InlineData(@"C:\Program Files\GIMP 2", @"bin\gimp-2.10.exe", "GIMP 2.10.32", @"bin\gimp-console-2.10.exe")]
    [InlineData(@"C:\Program Files\7-Zip", @"7zFM.exe", "7-Zip 23.01 (x64)", @"7z.exe")]
    [InlineData(@"C:\Tools\Terminal", @"wt.exe", "Windows Terminal", @"OpenConsole.exe")]
    [InlineData(@"C:\Program Files\Acme Studio", @"app\AcmeStudio.exe", "Acme Studio", @"app\other.exe")]
    public void AnInstallFolderGivesTheProgramNamedLikeTheAppEvenWithArchitectureOrVersionInItsFileName(string folder, string wanted, string name, string other)
    {
        var pc = new FakeIconPc().Has($@"{folder}\{wanted}", $@"{folder}\{other}", $@"{folder}\unins000.exe");
        Assert.Equal(new IconRef($@"{folder}\{wanted}", 0, IconSource.Folder), Find(pc, new(name, InstallLocation: folder))[0]);
    }

    [Fact]
    public void TheNewestAppVersionFolderIsLookedAtFirst()
    {
        var folder = @"C:\Users\me\AppData\Local\Acme";
        var pc = new FakeIconPc().Has($@"{folder}\app-1.0.9\acme.exe", $@"{folder}\app-1.0.10\acme.exe");
        Assert.Equal($@"{folder}\app-1.0.10\acme.exe", Find(pc, new("Acme", InstallLocation: folder))[0].Path);
    }

    [Fact]
    public void AnIconFileInTheFolderIsTheFallbackWhenNoProgramFits()
    {
        var folder = @"C:\Apps\Foo";
        var pc = new FakeIconPc().Has($@"{folder}\a.exe", $@"{folder}\b.exe", $@"{folder}\resources\foo.ico", $@"{folder}\resources\other.ico");
        Assert.Equal([new IconRef($@"{folder}\resources\foo.ico", 0, IconSource.Folder)], Find(pc, new("Foo", InstallLocation: folder)));
    }

    [Theory]
    [InlineData("app.ico")]
    [InlineData("icon.ico")]
    public void AGenericallyNamedIconFileOrTheOnlyOneIsUsed(string file)
    {
        var folder = @"C:\Apps\Foo";
        var pc = new FakeIconPc().Has($@"{folder}\{file}", $@"{folder}\zzz.ico");
        Assert.Equal($@"{folder}\{file}", Find(pc, new("Unrelated Name", InstallLocation: folder))[0].Path);
        Assert.Equal($@"{folder}\only.ico", Find(new FakeIconPc().Has($@"{folder}\only.ico"), new("Unrelated Name", InstallLocation: folder))[0].Path);
    }

    [Fact]
    public void TheProgramComesBeforeTheIconFileOfTheSameFolder()
    {
        var folder = @"C:\Apps\Foo";
        var pc = new FakeIconPc().Has($@"{folder}\foo.exe", $@"{folder}\foo.ico");
        Assert.Equal([$@"{folder}\foo.exe", $@"{folder}\foo.ico"], Find(pc, new("Foo", InstallLocation: folder)).Select(x => x.Path));
    }

    [Fact]
    public void AHelperInASubfolderFallsBackToTheAppsOwnProgramAround()
    {
        var pc = new FakeIconPc().Has(@"C:\Program Files\Acme Suite\bin\tool-cli.exe", @"C:\Program Files\Acme Suite\AcmeSuite.exe");
        var icons = Real(Find(pc, new("Acme Suite", ExePath: @"C:\Program Files\Acme Suite\bin\tool-cli.exe")));
        Assert.Equal([new IconRef(@"C:\Program Files\Acme Suite\bin\tool-cli.exe", 0, IconSource.Program), new IconRef(@"C:\Program Files\Acme Suite\AcmeSuite.exe", 0, IconSource.Folder)], icons);
    }

    [Fact]
    public void TheUninstallCommandOfARegisteredProgramLocatesItsFolder()
    {
        var folder = @"C:\Program Files\Foo Studio";
        var pc = new FakeIconPc().Has($@"{folder}\unins000.exe", $@"{folder}\FooStudio.exe");
        pc.Installed.Add(new("Foo Studio", "", "", $@"""{folder}\unins000.exe"" /silent"));
        Assert.Equal(new IconRef($@"{folder}\FooStudio.exe", 0, IconSource.Folder), Find(pc, new("Foo Studio"))[0]);
    }

    [Fact]
    public void TheQueriesOwnUninstallCommandLocatesItsFolder()
    {
        var folder = @"C:\Program Files\Foo Studio";
        var pc = new FakeIconPc().Has($@"{folder}\unins000.exe", $@"{folder}\FooStudio.exe");
        Assert.Equal($@"{folder}\FooStudio.exe", Find(pc, new("Foo Studio", UninstallCommand: $@"""{folder}\unins000.exe"" /silent"))[0].Path);
    }

    // ---- The Apps folder by name ----

    [Fact]
    public void StartsEntryWithTheSameNameGivesTheStartIcon()
    {
        var pc = new FakeIconPc();
        pc.Apps.Add(new("Windows Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", ""));
        Assert.Equal([new IconRef("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", 0, IconSource.ShellApp)], Find(pc, new("Windows Terminal")));
        Assert.Equal(IconSource.ShellApp, Find(pc, new("Terminal"))[0].Source);
    }

    [Fact]
    public void ADesktopAppIsMatchedToItsStartEntryByTheProgramItStarts()
    {
        var exe = @"C:\Program Files\Contoso\writer.exe";
        var pc = new FakeIconPc().Has(exe);
        pc.Apps.Add(new("Contoso Office Writer", @"{ProgramFiles}\Contoso\writer.exe", "", exe));
        Assert.Contains(new IconRef(@"{ProgramFiles}\Contoso\writer.exe", 0, IconSource.ShellApp), Find(pc, new("Writer", exe, exe)));
    }

    [Theory]
    [InlineData("Microsoft Edge", "Microsoft Word")]
    [InlineData("Microsoft Edge", "Microsoft Edge Beta")]
    [InlineData("Adobe Reader", "Adobe Photoshop")]
    public void SharingAMakerOrAWordIsNotEnoughToTakeAnotherAppsStartIcon(string name, string other)
    {
        var pc = new FakeIconPc();
        pc.Apps.Add(new(other, "Other.App_x!App", "Other.App_x", ""));
        Assert.Empty(Find(pc, new(name)));
    }
}

public sealed class IconHintsTests
{
    private static StartupEntry Entry(StartupKind kind, string key = "k", string folder = "") =>
        new("id", kind, StartupScope.User, "Name", "", "", "cmd.exe", @"C:\x.exe", "loc", "src", key, true, StartupRisk.Optional, "", StartupTrust.Unknown, false, false, FolderPath: folder);

    [Fact]
    public void AStartupStoreAppKeepsItsFamilyFromTheKey()
    {
        var query = IconHints.ForStartup(Entry(StartupKind.StoreApp, "Acme.Tool_abc|StartupTask"));
        Assert.Equal("Acme.Tool_abc", query.PackageFamilyName);
        Assert.Equal("", query.ShortcutPath);
    }

    [Fact]
    public void AStartupFolderItemKeepsItsShortcut()
    {
        Assert.Equal(@"C:\Startup\Acme.lnk", IconHints.ForStartup(Entry(StartupKind.StartupFolder, folder: @"C:\Startup\Acme.lnk")).ShortcutPath);
        Assert.Equal("", IconHints.ForStartup(Entry(StartupKind.StartupFolder, folder: "")).ShortcutPath);
        Assert.Equal("", IconHints.ForStartup(Entry(StartupKind.RunKey, folder: @"C:\Startup\Acme.lnk")).ShortcutPath);
        var query = IconHints.ForStartup(Entry(StartupKind.RunKey));
        Assert.Equal(("Name", "cmd.exe", @"C:\x.exe"), (query.Name, query.Command, query.ExePath));
    }

    [Fact]
    public void AStoreAppInThePickerKeepsItsIdAndFamily()
    {
        var query = IconHints.ForApp(new("Calculator", "Microsoft", StartupAppKind.Store, "", "", "", AppId: "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        Assert.Equal(("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "Microsoft.WindowsCalculator_8wekyb3d8bbwe"), (query.AppUserModelId, query.PackageFamilyName));
    }

    [Fact]
    public void ADesktopAppInThePickerKeepsItsStartMenuShortcut()
    {
        var query = IconHints.ForApp(new("Acme", "", StartupAppKind.Desktop, @"C:\Acme\acme.exe", "", "", Shortcut: @"C:\Start\Acme.lnk"));
        Assert.Equal((@"""C:\Acme\acme.exe""", @"C:\Acme\acme.exe", @"C:\Start\Acme.lnk"), (query.Command, query.ExePath, query.ShortcutPath));
    }

    private static DebloatItem Item(params string[] packages) => new() { Id = "x", Name = "Item", Group = DebloatGroup.Microsoft, Summary = "s", Effect = "e", Packages = packages };

    [Fact]
    public void AnAppxItemPassesItsPackageIdentityEvenWithoutAReadableFolder()
    {
        var entry = new DebloatEntry(Item("Acme.Tool"), [new AppxFact("Acme.Tool", "Acme.Tool_1.0_x64__abc", "Acme.Tool_abc", false, false, [])], [], null);
        var query = IconHints.ForDebloat(entry)!;
        Assert.Equal(("Acme.Tool", "Acme.Tool_abc", "Acme.Tool_1.0_x64__abc", ""), (query.Name, query.PackageFamilyName, query.PackageFullName, query.InstallLocation));
    }

    [Fact]
    public void AnAppxItemKeepsTheFolderAndAProvisionedOnesFullName()
    {
        var installed = new DebloatEntry(Item("Acme.*"), [new AppxFact("Acme.Tool", "Acme.Tool_1.0_x64__abc", "Acme.Tool_abc", false, false, [], @"C:\P")], [], null);
        Assert.Equal(@"C:\P", IconHints.ForDebloat(installed)!.InstallLocation);
        var staged = new DebloatEntry(Item("Acme.Tool"), [], [new ProvisionedFact("Acme.Tool", "Acme.Tool_1.0_x64__abc")], null);
        var query = IconHints.ForDebloat(staged)!;
        Assert.Equal(("Acme.Tool", "Acme.Tool_1.0_x64__abc", ""), (query.Name, query.PackageFullName, query.InstallLocation));
        Assert.Null(IconHints.ForDebloat(new DebloatEntry(Item("Other"), [new AppxFact("Acme.Tool", "a_1_x64__b", "a_b", false, false, [])], [], null)));
    }

    [Theory]
    [InlineData(true, false, "a", "b", true)]
    [InlineData(true, true, "a", "b", false)]
    [InlineData(false, false, "a", "b", false)]
    [InlineData(true, false, "a", "a", false)]
    public void ARowThatShowedAGlyphLooksAgainOnlyWhenWhatIsKnownAboutItChanged(bool requested, bool hasIcon, string before, string now, bool reload) =>
        Assert.Equal(reload, InstalledViews.IconNeedsReload(requested, hasIcon, before, now));
}
