using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ProjectFolderListTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-folders-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CleanupContext context;

    public ProjectFolderListTests()
    {
        var profile = Path.Combine(root, "Users", "me");
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = profile, ["LOCALAPPDATA"] = Path.Combine(profile, "AppData", "Local"), ["APPDATA"] = Path.Combine(profile, "AppData", "Roaming"),
            ["WINDIR"] = Path.Combine(root, "Windows"), ["PROGRAMDATA"] = Path.Combine(root, "ProgramData"), ["SYSTEMDRIVE"] = root
        };
        context = new CleanupContext { Variable = name => variables.GetValueOrDefault(name), IsAdministrator = false };
        Directory.CreateDirectory(profile);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private string Folder(string relative) => Directory.CreateDirectory(Path.Combine(root, "Users", "me", relative)).FullName;
    private string KeptFile => Path.Combine(root, "data", "cleanup-project-folders.json");
    private ProjectFolderList List(string? file = null, Action<string>? failed = null) => new(new ProjectArtifactDiscovery(context), file, failed);

    [Fact]
    public void AValidFolderIsAddedAndKeptOnDisk()
    {
        var list = List(KeptFile);
        var dev = Folder("Developer");
        Assert.Null(list.Add(dev + Path.DirectorySeparatorChar, out var added));
        Assert.True(added);
        Assert.Equal(new[] { dev }, list.Folders.ToArray());
        var again = List(KeptFile);
        again.Load();
        Assert.Equal(new[] { dev }, again.Folders.ToArray());
        // Written to a temporary file and moved into place: nothing is left over.
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(KeptFile)!, "*.tmp"));
    }

    [Theory]
    [InlineData("", "No folder")]
    [InlineData("Windows", "Windows")]
    [InlineData("Users", "never scanned")]
    public void ARejectedFolderSaysWhyAndIsNotAdded(string relative, string reason)
    {
        var list = List(KeptFile);
        var path = relative.Length == 0 ? "" : Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        var message = list.Add(path, out var added);
        Assert.False(added);
        Assert.Contains(reason, message);
        Assert.Empty(list.Folders);
        Assert.False(File.Exists(KeptFile));
    }

    [Fact]
    public void TheProfileDocumentsAndDrivesAreRefused()
    {
        var list = List();
        Directory.CreateDirectory(Path.Combine(root, "Users", "me", "Documents"));
        foreach (var path in new[] { Path.Combine(root, "Users", "me"), Path.Combine(root, "Users", "me", "Documents"), Path.GetPathRoot(root)! })
        {
            Assert.NotNull(list.Add(path, out var added));
            Assert.False(added);
        }
        Assert.Null(list.Add(Folder(Path.Combine("Documents", "MyProjects")), out var allowed));
        Assert.True(allowed);
    }

    [Fact]
    public void ADuplicateAndAFolderInsideAnAddedOneAreRefused()
    {
        var list = List();
        var dev = Folder("Developer");
        Assert.Null(list.Add(dev, out _));
        Assert.Contains("already in the list", list.Add(dev.ToUpperInvariant(), out var duplicate));
        Assert.False(duplicate);
        Assert.Contains("already covered", list.Add(Folder(Path.Combine("Developer", "Work")), out var nested));
        Assert.False(nested);
        Assert.Equal(new[] { dev }, list.Folders.ToArray());
    }

    [Fact]
    public void AFolderThatHoldsAddedOnesReplacesThemAndSaysSo()
    {
        var list = List(KeptFile);
        var work = Folder(Path.Combine("Developer", "Work"));
        var play = Folder(Path.Combine("Developer", "Play"));
        Assert.Null(list.Add(work, out _));
        Assert.Null(list.Add(play, out _));
        var dev = Folder("Developer");
        var message = list.Add(dev, out var added);
        Assert.True(added);
        Assert.Contains("2 folders", message);
        Assert.Equal(new[] { dev }, list.Folders.ToArray());
        var reloaded = List(KeptFile);
        reloaded.Load();
        Assert.Equal(new[] { dev }, reloaded.Folders.ToArray());
    }

    [Fact]
    public void RemovingAFolderOnlyStopsScanningIt()
    {
        var list = List(KeptFile);
        var dev = Folder("Developer");
        File.WriteAllText(Path.Combine(dev, "keep.txt"), "mine");
        list.Add(dev, out _);
        Assert.True(list.Remove(dev.ToUpperInvariant()));
        Assert.False(list.Remove(dev));
        Assert.Empty(list.Folders);
        Assert.True(File.Exists(Path.Combine(dev, "keep.txt")));
        var again = List(KeptFile);
        again.Load();
        Assert.Empty(again.Folders);
    }

    [Fact]
    public void LoadingSkipsFoldersThatAreGoneOrNoLongerAllowedAndSurvivesABrokenFile()
    {
        var gone = Folder("Gone");
        var kept = Folder("Developer");
        Directory.CreateDirectory(Path.GetDirectoryName(KeptFile)!);
        File.WriteAllText(KeptFile, System.Text.Json.JsonSerializer.Serialize(new[] { gone, kept, Path.Combine(root, "Users", "me"), "", "relative\\path", Path.Combine(kept, "inner") }));
        Directory.Delete(gone);
        var list = List(KeptFile);
        list.Load();
        Assert.Equal(new[] { kept }, list.Folders.ToArray());

        File.WriteAllText(KeptFile, "{ not json");
        var broken = List(KeptFile);
        broken.Load();
        Assert.Empty(broken.Folders);
    }

    [Fact]
    public void ASaveThatCannotBeWrittenIsReportedNotThrown()
    {
        var blocker = Path.Combine(root, "blocker");
        File.WriteAllText(blocker, "a file where a folder should be");
        string? reported = null;
        var list = List(Path.Combine(blocker, "folders.json"), failed: reason => reported = reason);
        Assert.Null(list.Add(Folder("Developer"), out var added));
        Assert.True(added);
        Assert.NotNull(reported);
    }
}
