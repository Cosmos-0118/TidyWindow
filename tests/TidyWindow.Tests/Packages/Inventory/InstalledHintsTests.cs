using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class InstalledHintsTests
{
    private static ManagedPackage App(ManagerKind manager, string id, string name = "App", bool global = false) => new(manager, id, name, "1.0", Global: global);

    [Fact]
    public void WindowsInstallerProductIdBecomesTheProductCode()
    {
        var query = InstalledHints.IconFor(App(ManagerKind.Winget, @"ARP\Machine\X64\{AC76BA86-7AD7-1033-7B44-AC0F074E4100}", "Adobe Acrobat"));
        Assert.Equal("{AC76BA86-7AD7-1033-7B44-AC0F074E4100}", query.ProductCode);
        Assert.Equal("Adobe Acrobat", query.Name);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X64\Git_is1")]
    [InlineData("Microsoft.VisualStudioCode")]
    public void OtherIdsAreNotProductCodes(string id) => Assert.Equal("", InstalledHints.IconFor(App(ManagerKind.Winget, id)).ProductCode);

    [Fact]
    public void ScoopAppsPointAtTheirCurrentFolder()
    {
        Assert.Equal(@"%UserProfile%\scoop\apps\git\current", InstalledHints.IconFor(App(ManagerKind.Scoop, "git")).InstallLocation);
        Assert.Equal(@"%ProgramData%\scoop\apps\git\current", InstalledHints.IconFor(App(ManagerKind.Scoop, "git", global: true)).InstallLocation);
        Assert.Equal("", InstalledHints.IconFor(App(ManagerKind.Scoop, @"..\evil")).InstallLocation);
        Assert.Equal(@"%ChocolateyInstall%\lib\git", InstalledHints.IconFor(App(ManagerKind.Chocolatey, "git")).InstallLocation);
    }

    [Fact]
    public void EverythingTheRowKnowsReachesTheIconQuery()
    {
        var package = App(ManagerKind.Winget, @"ARP\Machine\X64\Acme_is1", "Acme") with
        {
            DisplayIcon = @"C:\Acme\acme.exe,1", InstallLocation = @"C:\Acme", UninstallString = @"""C:\Acme\unins000.exe""", ProductCode = "{11111111-2222-3333-4444-555555555555}", PackageFamilyName = "Acme.Tool_abc"
        };
        var query = InstalledHints.IconFor(package);
        Assert.Equal((@"C:\Acme\acme.exe,1", @"C:\Acme", @"""C:\Acme\unins000.exe""", "{11111111-2222-3333-4444-555555555555}", "Acme.Tool_abc", ""),
            (query.DisplayIcon, query.InstallLocation, query.UninstallCommand, query.ProductCode, query.PackageFamilyName, query.PackageFullName));
    }

    [Fact]
    public void AStoreAppsFullNameComesFromItsId()
    {
        var query = InstalledHints.IconFor(App(ManagerKind.Winget, @"MSIX\Microsoft.WindowsTerminal_1.20.0.0_x64__8wekyb3d8bbwe", "Terminal"));
        Assert.Equal("Microsoft.WindowsTerminal_1.20.0.0_x64__8wekyb3d8bbwe", query.PackageFullName);
        Assert.Equal("", InstalledHints.IconFor(App(ManagerKind.Winget, "Git.Git")).PackageFullName);
    }

    [Fact]
    public void TheRowsOwnFolderAndProductCodeBeatWhatTheIdImplies()
    {
        var package = App(ManagerKind.Scoop, "git") with { InstallLocation = @"D:\Tools\git" };
        Assert.Equal(@"D:\Tools\git", InstalledHints.IconFor(package).InstallLocation);
        var arp = App(ManagerKind.Winget, @"ARP\Machine\X64\{AC76BA86-7AD7-1033-7B44-AC0F074E4100}") with { ProductCode = "{99999999-0000-0000-0000-000000000000}" };
        Assert.Equal("{99999999-0000-0000-0000-000000000000}", InstalledHints.IconFor(arp).ProductCode);
    }

    [Fact]
    public void StoreAppsGetAPathInsideTheirPackage()
    {
        var path = InstalledHints.PackagePath(App(ManagerKind.Winget, @"MSIX\Microsoft.WindowsTerminal_1.20.0.0_x64__8wekyb3d8bbwe"));
        Assert.Equal(@"%ProgramFiles%\WindowsApps\Microsoft.WindowsTerminal_1.20.0.0_x64__8wekyb3d8bbwe\app.exe", path);
        Assert.Equal("", InstalledHints.PackagePath(App(ManagerKind.Winget, "Git.Git")));
    }
}
