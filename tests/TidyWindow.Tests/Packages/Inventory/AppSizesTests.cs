using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class AppSizesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("tidy-sizes-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Folder(string name, int bytes)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.WriteAllBytes(Path.Combine(folder, "app.exe"), new byte[bytes]);
        return folder;
    }

    private static ManagedPackage App(string name, string? folder, string? icon = null) =>
        new(ManagerKind.Winget, name, name, "1.0", InstallLocation: folder, DisplayIcon: icon);

    private Dictionary<int, long> Measure(params ManagedPackage[] apps)
    {
        var found = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        new AppSizes { SharedFolders = [root], SystemFolders = [] }.Measure(apps, _ => true, (i, kb) => found[i] = kb);
        return new(found);
    }

    [Fact]
    public void AddsUpTheFolderOfTheAppWithoutTheAppsInsideIt()
    {
        var launcher = Folder("Launcher", 4096);
        var game = Folder(Path.Combine("Launcher", "games", "Game"), 8192);

        var found = Measure(App("Launcher", launcher), App("Game", game));

        Assert.Equal(4, found[0]);
        Assert.Equal(8, found[1]);
    }

    [Fact]
    public void FallsBackToTheFolderOfTheRegisteredProgram()
    {
        var folder = Folder("Tool", 2048);

        var found = Measure(App("Tool", null, Path.Combine(folder, "app.exe") + ",0"));

        Assert.Equal(2, found[0]);
    }

    [Fact]
    public void LeavesSharedFoldersUnmeasured()
    {
        var shared = Folder("Suite", 2048);
        Folder("Other", 2048);

        Assert.Empty(Measure(App("Everything", root), App("Writer", shared), App("Sheets", shared), App("Gone", Path.Combine(root, "missing"))));
    }
}
