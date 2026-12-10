using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Finding where a program is installed from what Windows registers: the folders that are never an app's own, the icon and uninstall command, WiX bundles and Windows Installer packages.</summary>
public sealed class InstallFolderTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-installfolder-" + Guid.NewGuid().ToString("N"));

    public InstallFolderTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private string Touch(params string[] parts)
    {
        var path = Path.Combine([folder, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private static bool Excluded(string path) => WindowsInstalledApps.IsExcludedInstallFolder(path, @"C:\Windows", @"C:\ProgramData", @"C:\Users\u\AppData\Local", @"C:\Users\u\AppData\Local\Temp",
        @"C:\Users\u", @"C:\Program Files", @"C:\Program Files (x86)", @"C:\Users\u\AppData\Roaming");

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\DriverStore")]
    [InlineData(@"C:\ProgramData\Package Cache")]
    [InlineData(@"C:\ProgramData\Package Cache\{3a4f}")]
    [InlineData(@"C:\Users\u\AppData\Local\Package Cache\{3a4f}")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp\setup\files")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:/Program Files/")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users\u")]
    [InlineData(@"C:\Users\u\AppData\Local")]
    [InlineData(@"C:\Users\u\AppData\Local\Programs")]
    [InlineData(@"C:\Users\u\AppData\Roaming")]
    [InlineData("")]
    public void AFolderThatIsNeverWhereAnAppLivesIsExcluded(string path) => Assert.True(Excluded(path));

    [Theory]
    [InlineData(@"C:\Program Files\Git")]
    [InlineData(@"C:\Program Files (x86)\Steam\bin")]
    [InlineData(@"C:\ProgramData\Chocolatey")]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\Tool")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Tool")]
    [InlineData(@"D:\Games\Tool")]
    [InlineData(@"C:\Windowsish\Tool")]
    [InlineData(@"C:\Users\u\Tools")]
    public void AnAppsOwnFolderIsNotExcluded(string path) => Assert.False(Excluded(path));

    [Fact]
    public void TheRegisteredFolderComesFirstAndAContainerFolderFallsThroughToTheIcon()
    {
        var exe = Touch("Tool", "tool.exe");
        var none = Path.Combine(folder, "not-here");
        Assert.Equal(@"C:\Registered\App", WindowsInstalledApps.LocationOf(@"C:\Registered\App", exe, tempFolder: none));
        Assert.Equal(@"C:\Riot Games\Riot Client", WindowsInstalledApps.LocationOf("C:/Riot Games/Riot Client/", null, tempFolder: none));
        // "C:\Program Files" itself names no app: the icon's folder is the better answer.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.Equal(Path.GetDirectoryName(exe), WindowsInstalledApps.LocationOf(programFiles, exe, tempFolder: none));
    }

    [Fact]
    public void AnIconOrLibraryNamesTheFolderToo()
    {
        var none = Path.Combine(folder, "not-here");
        var icon = Touch("Branding", "app.ico");
        var library = Touch("Libs", "resources.dll");
        Assert.Equal(Path.Combine(folder, "Branding"), WindowsInstalledApps.LocationOf(null, icon + ",0", windowsFolder: @"C:\Windows", tempFolder: none));
        Assert.Equal(Path.Combine(folder, "Libs"), WindowsInstalledApps.LocationOf(null, $"\"{library}\",-101", windowsFolder: @"C:\Windows", tempFolder: none));
        // An icon that does not exist, or that is in a temporary folder (an installer's own), says nothing.
        Assert.Null(WindowsInstalledApps.LocationOf(null, Path.Combine(folder, "missing.ico"), windowsFolder: @"C:\Windows", tempFolder: none));
        Assert.Null(WindowsInstalledApps.LocationOf(null, icon, windowsFolder: @"C:\Windows", tempFolder: folder));
    }

    [Fact]
    public void TheProgramAnUninstallCommandRunsNamesTheFolder()
    {
        var none = Path.Combine(folder, "not-here");
        var uninstall = Touch("My App", "unins000.exe");
        var quiet = Touch("Quiet", "uninstall.exe");
        string? Of(string? quietUninstall, string? uninstallString) => WindowsInstalledApps.LocationOf(null, null, @"C:\Windows", quietUninstall, uninstallString, none);

        Assert.Equal(Path.Combine(folder, "My App"), Of(null, $"\"{uninstall}\" /SILENT"));
        // Unquoted, with a space in the path, up to the .exe.
        Assert.Equal(Path.Combine(folder, "My App"), Of(null, $"{uninstall} /SILENT"));
        // The quiet command is asked before the plain one.
        Assert.Equal(Path.Combine(folder, "Quiet"), Of($"\"{quiet}\" /S", $"\"{uninstall}\""));
        // A program that only runs others, or one that is not there, names nothing.
        Assert.Null(Of(null, "MsiExec.exe /X{3F2504E0-4F89-11D3-9A0C-0305E82C3301}"));
        Assert.Null(Of(null, @"C:\Windows\System32\msiexec.exe /x {3F2504E0-4F89-11D3-9A0C-0305E82C3301}"));
        Assert.Null(Of(null, @"""C:\Windows\System32\rundll32.exe"" setupapi.dll,InstallHinfSection"));
        Assert.Null(Of(null, Path.Combine(folder, "missing", "unins000.exe")));
        Assert.Null(Of(null, "cmd /c something"));
    }

    [Fact]
    public void AWixBundleTakesTheFolderAndWebsiteOfTheHiddenPackagesItInstalled()
    {
        var bundle = new InstalledApp(null, null, "Tailscale", "1.0", UpdateUrl: null, ProductCode: "{BBBB0000-0000-0000-0000-000000000001}");
        var named = new InstalledApp(null, null, "Complete", "1.0", InstallLocation: @"C:\Program Files\Complete", UpdateUrl: "https://complete.example");
        var plain = new InstalledApp(null, null, "Plain", "1.0");
        List<InstalledApp> apps = [bundle, named, plain];
        var child = "{CCCC0000-0000-0000-0000-000000000001}";
        Dictionary<string, (string?, string?)> hidden = new(StringComparer.OrdinalIgnoreCase) { [child] = (@"C:\Program Files\Tailscale", "https://tailscale.com") };
        var asked = new List<string>();

        var children = WindowsInstalledApps.InheritFromBundleChildren(apps, [(0, "{bundle}"), (1, "{done}")], hidden, keys =>
        {
            asked.AddRange(keys);
            return new Dictionary<string, List<string>> { ["{bundle}"] = [child] };
        });

        Assert.Equal(@"C:\Program Files\Tailscale", apps[0].InstallLocation);
        Assert.Equal("https://tailscale.com", apps[0].UpdateUrl);
        Assert.Equal([child], children[0]);
        // An entry that already has both is not asked about, and the dependency records are read once for all of them.
        Assert.Equal(["{bundle}"], asked);
        Assert.Equal(@"C:\Program Files\Complete", apps[1].InstallLocation);
        Assert.Null(apps[2].InstallLocation);

        // When nothing is missing the records are not read at all.
        var read = false;
        WindowsInstalledApps.InheritFromBundleChildren([named], [(0, "{x}")], hidden, _ => { read = true; return new Dictionary<string, List<string>>(); });
        Assert.False(read);
    }

    [Fact]
    public void APackageWithNoFolderIsAskedOfTheWindowsInstallerAndOneWithAFolderIsNot()
    {
        var msi = new InstalledApp(null, null, "Everything", "1.0", WindowsInstaller: true, ProductCode: "{A}");
        var registered = new InstalledApp(null, null, "Git", "1.0", InstallLocation: @"C:\Program Files\Git", WindowsInstaller: true, ProductCode: "{B}");
        var notMsi = new InstalledApp(null, null, "Portable", "1.0", ProductCode: "{C}");
        var bundle = new InstalledApp(null, null, "Bundle", "1.0");
        List<InstalledApp> apps = [msi, registered, notMsi, bundle];
        var asked = new List<string>();

        WindowsInstalledApps.ResolveMsiLocations(apps, new Dictionary<int, List<string>> { [3] = ["{P1}", "{P2}"] }, (code, name) =>
        {
            asked.Add(code + ":" + name);
            return code switch { "{A}" => @"C:\Program Files\Everything", "{P2}" => @"C:\Program Files\Bundle", _ => null };
        });

        Assert.Equal(@"C:\Program Files\Everything", apps[0].InstallLocation);
        Assert.Equal(@"C:\Program Files\Git", apps[1].InstallLocation);
        Assert.Null(apps[2].InstallLocation);
        Assert.Equal(@"C:\Program Files\Bundle", apps[3].InstallLocation);
        Assert.Equal(["{A}:Everything", "{P1}:Bundle", "{P2}:Bundle"], asked);
    }

    private static string? Best(string name, params string[] paths) => MsiInstallLocator.PickBestInstallFolder(paths, name, _ => true);

    [Fact]
    public void ArchitectureAndLanguageSubfoldersAreOneProgramFolder()
    {
        Assert.Equal(@"C:\Program Files\Microsoft GameInput", Best("Microsoft GameInput", @"C:\Program Files\Microsoft GameInput\x64\GameInputSvc.dll", @"C:\Program Files\Microsoft GameInput\x86\GameInput.dll"));
        Assert.Equal(@"C:\Program Files\IIS Express", Best("IIS 10.0 Express", @"C:\Program Files\IIS Express\en-us\iisexpress.resources.dll", @"C:\Program Files\IIS Express\iisexpress.exe"));
        Assert.Equal(@"C:\Program Files\Tool", Best("Tool", @"C:\Program Files\Tool\zh-Hans\strings.dll", @"C:\Program Files\Tool\Resources\icons.dll"));
    }

    [Fact]
    public void TheFolderWithTheProgramInItWinsOverSharedAndFilesOnlyFolders()
    {
        // Shared folders are an answer only when nothing is the app's own.
        Assert.Equal(@"C:\Program Files\Everything",
            Best("Everything", @"C:\Program Files\Common Files\Microsoft Shared\Foo\foo.dll", @"C:\Program Files\Everything\Everything.exe"));
        Assert.Equal(@"C:\Program Files\Common Files\Shared", Best("Shared", @"C:\Program Files\Common Files\Shared\a.dll"));
        // A folder with a real program beats one with more files, and a helper does not count as the program.
        Assert.Equal(@"C:\Tools\Bin", Best("Tool", @"C:\Tools\Docs\a.txt", @"C:\Tools\Docs\b.txt", @"C:\Tools\Docs\c.txt", @"C:\Tools\Bin\tool.exe"));
        Assert.Equal(@"C:\Tools\App", Best("Tool", @"C:\Tools\Setup\unins000.exe", @"C:\Tools\App\tool.exe"));
    }

    [Fact]
    public void FoldersThatAreNeverAnAppsAndKeyPathsThatAreNotFilesAreIgnored()
    {
        Assert.Null(Best("App", @"C:\Windows\System32\x.dll", @"C:\ProgramData\Package Cache\{3a4f}\setup.exe", @"C:\Program Files\loose.exe", @"01:\Software\Vendor\App", @"00:\Software\X", "relative\\file.exe", ""));
        // A key path that is a folder ends in a backslash.
        Assert.Equal(@"C:\Program Files\Python Launcher", Best("Python Launcher", @"C:\Program Files\Python Launcher\", @"01:\Software\Python"));
        Assert.Null(MsiInstallLocator.PickBestInstallFolder([@"C:\Program Files\Gone\gone.exe"], "Gone", _ => false));
        Assert.Null(Best("None"));
    }

    [Fact]
    public void ASpotInTheWindowsInstallerNeverThrows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(MsiInstallLocator.Find("{00000000-0000-0000-0000-000000000000}", "Nothing"));
        Assert.Null(MsiInstallLocator.Find("not a product code", "Nothing"));
    }

    [Fact]
    public void ARegistryEntryOnlyNamesAWebsiteThatIsOne()
    {
        // HelpLink is the last of the three the entry can have.
        Assert.Equal("https://example.com/help", WebAddress.Http(" https://example.com/help "));
        Assert.Null(WebAddress.Http("file:///C:/Windows/System32/calc.exe"));
        Assert.Null(WebAddress.Http("mailto:help@example.com"));
        Assert.Null(WebAddress.Http("www.example.com"));
        Assert.Null(WebAddress.Http(null));
    }
}
