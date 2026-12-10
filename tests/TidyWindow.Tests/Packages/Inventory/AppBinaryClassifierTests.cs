using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Which executable is "the app" and which is its installer, bootstrapper or updater: the version an app reports, the folder it lives in, and what the portable scan lists.</summary>
public sealed class AppBinaryClassifierTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-binary-" + Guid.NewGuid().ToString("N"));

    public AppBinaryClassifierTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static string Notepad => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");

    private string Touch(params string[] parts)
    {
        var path = Path.Combine([folder, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    [Theory]
    [InlineData("RobloxPlayerInstaller.exe")]
    [InlineData("RobloxStudioInstaller.exe")]
    [InlineData("VBCABLE_Setup_x64.exe")]
    [InlineData("Update.exe")]
    [InlineData("Squirrel.exe")]
    [InlineData("unins000.exe")]
    [InlineData("Uninstall.exe")]
    [InlineData("MicrosoftEdgeUpdater.exe")]
    [InlineData("MyAppBootstrapper.exe")]
    [InlineData("GoogleCrashHandler.exe")]
    [InlineData("BraveCrashReporter.exe")]
    [InlineData("setup.exe")]
    [InlineData("vc_redist.x64.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\Roblox\Versions\version-1\RobloxStudioInstaller.exe")]
    public void InstallersBootstrappersUpdatersAndCrashHandlersAreNotApps(string file) => Assert.True(AppBinaryClassifier.IsAuxiliaryExecutable(file));

    [Theory]
    [InlineData("RobloxPlayerBeta.exe")]
    [InlineData("RobloxStudioBeta.exe")]
    [InlineData("Discord.exe")]
    [InlineData("Parley.exe")]
    [InlineData("chrome.exe")]
    [InlineData("notepad.exe")]
    [InlineData("Code.exe")]
    public void TheAppsOwnProgramIsNotAuxiliary(string file) => Assert.False(AppBinaryClassifier.IsAuxiliaryExecutable(file));

    [Fact]
    public void AFileThatCallsItselfAnInstallerInItsOwnDetailsIsNotAnAppWhateverItIsNamed()
    {
        // notepad.exe's own details say "Notepad": an ordinary app. The details overload is only an extra reason to exclude a file.
        Assert.False(AppBinaryClassifier.IsAuxiliaryExecutable(Notepad, System.Diagnostics.FileVersionInfo.GetVersionInfo(Notepad)));
    }

    [Theory]
    [InlineData("0, 749, 0, 7491426", "0.749.0.7491426")]
    [InlineData("1.6.0.0", "1.6.0.0")]
    [InlineData("2.1.3+build.9", "2.1.3")]
    [InlineData("0.0.0.0", null)]
    [InlineData("", null)]
    [InlineData("none", null)]
    public void CommaSeparatedFileVersionsAreWrittenWithDots(string text, string? expected) => Assert.Equal(expected, AppBinaryClassifier.CleanVersion(text));

    [Theory]
    [InlineData("1.0.0.0", "5.3.2.1", "5.3.2.1")]       // a placeholder product version beside a specific file version
    [InlineData("0.749.0.7491426", "0.749.0.7491426", "0.749.0.7491426")]
    [InlineData("2.0", "2.0.0.0", "2.0")]                // the same version: the product version wins
    [InlineData(null, "1.2.3.4", "1.2.3.4")]
    [InlineData("1.2.3", null, "1.2.3")]
    public void TheMoreSpecificOfProductAndFileVersionWins(string? product, string? file, string expected) => Assert.Equal(expected, AppBinaryClassifier.Prefer(product, file));

    [Fact]
    public void RobloxsClientIsFoundBesideItsInstaller()
    {
        var installer = Touch("Roblox", "version-1", "RobloxPlayerInstaller.exe");
        var client = Touch("Roblox", "version-1", "RobloxPlayerBeta.exe");
        Assert.Equal(client, AppBinaryClassifier.FindApplication(Path.GetDirectoryName(installer)!, "Roblox Player"));
    }

    [Fact]
    public void ASquirrelAppIsFoundInItsNewestAppFolderNotInItsUpdater()
    {
        Touch("Discord", "Update.exe"); Touch("Discord", "app-1.0.9270", "Discord.exe");
        var newest = Touch("Discord", "app-1.0.9271", "Discord.exe"); Touch("Discord", "app-1.0.9271", "squirrel.exe");
        Assert.Equal(newest, AppBinaryClassifier.FindApplication(Path.Combine(folder, "Discord"), "Discord"));
    }

    [Fact]
    public void AFolderWithOnlyHelpersHasNoProgram()
    {
        Touch("Vendor", "VBCABLE_Setup_x64.exe"); Touch("Vendor", "unins000.exe");
        Assert.Null(AppBinaryClassifier.FindApplication(Path.Combine(folder, "Vendor"), "VB-Cable"));
    }

    // ---- the version of an installed program ----

    private static Func<string, string?> Versions(params (string File, string Version)[] known) => file => known.FirstOrDefault(x => Path.GetFileName(file) == x.File).Version;

    [Fact]
    public void RobloxReportsItsClientsVersionNotItsInstallers()
    {
        var installer = Touch("Roblox", "version-1", "RobloxPlayerInstaller.exe"); Touch("Roblox", "version-1", "RobloxPlayerBeta.exe");
        var versions = Versions(("RobloxPlayerInstaller.exe", "1.6.0.0"), ("RobloxPlayerBeta.exe", "0.749.0.7491426"));

        // The registry's DisplayIcon is the bootstrapper.
        Assert.Equal("0.749.0.7491426", WindowsInstalledApps.VersionFromFiles($"\"{installer}\",0", Path.GetDirectoryName(installer), "Roblox Player", versions));
        // And with no InstallLocation at all, the icon's own folder is searched.
        Assert.Equal("0.749.0.7491426", WindowsInstalledApps.VersionFromFiles(installer, null, "Roblox Player", versions));
    }

    [Fact]
    public void ASquirrelAppReportsItsAppFoldersVersionNotUpdateExes()
    {
        var update = Touch("Discord", "Update.exe"); Touch("Discord", "app-1.0.9271", "Discord.exe");
        var versions = Versions(("Update.exe", "2.0.0.0"), ("Discord.exe", "1.0.9271"));
        Assert.Equal("1.0.9271", WindowsInstalledApps.VersionFromFiles(update, Path.Combine(folder, "Discord"), "Discord", versions));
    }

    [Fact]
    public void AnAppsOwnIconProgramIsRead()
    {
        var app = Touch("Tool", "tool.exe");
        Assert.Equal("3.4.5.6", WindowsInstalledApps.VersionFromFiles(app, null, "Tool", Versions(("tool.exe", "3.4.5.6"))));
    }

    [Fact]
    public void ASetupProgramsVersionIsNeverTheAppsButAnUpdatersIsBetterThanNone()
    {
        var setup = Touch("Vendor", "VBCABLE_Setup_x64.exe");
        Assert.Null(WindowsInstalledApps.VersionFromFiles(setup, Path.Combine(folder, "Vendor"), "VB-Cable", Versions(("VBCABLE_Setup_x64.exe", "9.9.9.9"))));
        var update = Touch("Squirrel", "Update.exe");
        Assert.Equal("2.0.0.0", WindowsInstalledApps.VersionFromFiles(update, Path.Combine(folder, "Squirrel"), "App", Versions(("Update.exe", "2.0.0.0"))));
    }

    [Fact]
    public void SeveralProgramsInAFolderArePickedByNameThenBySize()
    {
        Touch("Suite", "alpha.exe"); Touch("Suite", "beta.exe"); File.WriteAllText(Path.Combine(folder, "Suite", "big.exe"), new string('x', 5000));
        var versions = Versions(("alpha.exe", "1.1"), ("beta.exe", "2.2"), ("big.exe", "3.3"));
        Assert.Equal("1.1", WindowsInstalledApps.VersionFromFiles(null, Path.Combine(folder, "Suite"), "Alpha", versions));
        Assert.Equal("3.3", WindowsInstalledApps.VersionFromFiles(null, Path.Combine(folder, "Suite"), "Unrelated Name", versions));
    }

    [Fact]
    public void ForwardSlashesInAnInstallLocationBecomeWindowsOnesAndABlankOneComesFromTheIcon()
    {
        Assert.Equal(@"C:\Riot Games\Riot Client", WindowsInstalledApps.LocationOf("C:/Riot Games/Riot Client", null));
        var exe = Touch("LucidFrame", "LucidFrame.exe");
        Assert.Equal(Path.Combine(folder, "LucidFrame"), WindowsInstalledApps.LocationOf(null, exe + ",0", windowsFolder: @"C:\Windows", tempFolder: Path.Combine(folder, "not-here")));
        // An icon inside Windows' own folders is a shared resource, not where the app lives; no icon, nothing.
        var shell = Touch("Windows", "System32", "shell32.exe");
        Assert.Null(WindowsInstalledApps.LocationOf(null, shell, windowsFolder: Path.Combine(folder, "Windows")));
        Assert.Null(WindowsInstalledApps.LocationOf(null, null));
        Assert.Equal(@"C:\Registered", WindowsInstalledApps.LocationOf(@"C:\Registered", exe));
    }

    // ---- portable apps ----

    [Fact]
    public void AStartMenuStubForAnInstallerIsNotAPortableApp()
    {
        var start = Path.Combine(folder, "start"); Directory.CreateDirectory(start);
        var stub = Path.Combine(folder, "Local", "Roblox", "Versions", "RobloxStudioInstaller.exe");
        var tool = Path.Combine(folder, "tools", "mytool.exe");
        foreach (var path in new[] { stub, tool }) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.Copy(Notepad, path); }
        File.WriteAllText(Path.Combine(start, "Roblox Studio.lnk"), "x"); File.WriteAllText(Path.Combine(start, "My Tool.lnk"), "x");
        var targets = new Dictionary<string, string> { ["Roblox Studio.lnk"] = stub, ["My Tool.lnk"] = tool };
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [start], UserProfile = folder, ShortcutTarget = path => targets[Path.GetFileName(path)] };

        Assert.Equal("My Tool", Assert.Single(scanner.Scan([], _ => false)).Name);
    }

    [Fact]
    public void ProgramsFolderEntriesThatAreOnlyInstallersBootstrappersOrUpdatersAreSkipped()
    {
        var programs = Path.Combine(folder, "local", "Programs");
        foreach (var (dir, exe) in new[] { ("OnlyUpdate", "Update.exe"), ("OnlySquirrel", "Squirrel.exe"), ("OnlySetup", "Foo_Setup.exe"), ("OnlyBootstrapper", "AppBootstrapper.exe"), ("OnlyInstaller", "RobloxStudioInstaller.exe"), ("Real", "real.exe") })
        {
            Directory.CreateDirectory(Path.Combine(programs, dir)); File.Copy(Notepad, Path.Combine(programs, dir, exe));
        }
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "local"), StartMenuFolders = [] };

        Assert.Equal("Real", Assert.Single(scanner.Scan([], _ => false)).Name);
    }
}
