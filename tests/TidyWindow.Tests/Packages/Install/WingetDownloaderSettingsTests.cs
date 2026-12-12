using System.Text.Json.Nodes;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class WingetDownloaderSettingsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-winget-settings-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(folder, "LocalState", "settings.json");

    public WingetDownloaderSettingsTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private string Write(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, text);
        return SettingsPath;
    }

    private JsonNode Read() => JsonNode.Parse(File.ReadAllText(SettingsPath), documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!;

    [Fact]
    public void AMissingFileIsCreatedWithWinInetAndTheSchema()
    {
        Assert.Equal(WingetDownloaderMode.Default, WingetDownloaderSettings.ReadMode(SettingsPath));
        Assert.True(WingetDownloaderSettings.EnsureFastDownloader(SettingsPath));
        Assert.Equal("""{"$schema":"https://aka.ms/winget-settings.schema.json","network":{"downloader":"wininet"}}""", File.ReadAllText(SettingsPath));
        Assert.Equal(WingetDownloaderMode.WinInet, WingetDownloaderSettings.ReadMode(SettingsPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, "*.tmp"));
    }

    [Fact]
    public void EveryOtherSettingIsKeptAndTheCommentsAtTheTopOfTheFileSurvive()
    {
        var path = Write("""
            // For documentation on these settings, see: https://aka.ms/winget-settings
            {
                "$schema": "https://aka.ms/winget-settings.schema.json",
                // a comment in the middle
                "visual": { "progressBar": "rainbow" },
                "installBehavior": { "preferences": { "scope": "user" }, },
                "network": { "doh": "https://example.com/dns-query" },
            }
            """);
        Assert.True(WingetDownloaderSettings.EnsureFastDownloader(path));
        var text = File.ReadAllText(path);
        Assert.StartsWith("// For documentation on these settings, see: https://aka.ms/winget-settings\n", text);
        var root = Read();
        Assert.Equal("wininet", (string?)root["network"]!["downloader"]);
        Assert.Equal("https://example.com/dns-query", (string?)root["network"]!["doh"]);
        Assert.Equal("rainbow", (string?)root["visual"]!["progressBar"]);
        Assert.Equal("user", (string?)root["installBehavior"]!["preferences"]!["scope"]);
        Assert.Equal("https://aka.ms/winget-settings.schema.json", (string?)root["$schema"]);
    }

    [Theory]
    [InlineData("""{ "network": { "downloader": "default" } }""")]
    [InlineData("""{ "network": { "downloader": "" } }""")]
    [InlineData("""{ "network": { "downloader": null } }""")]
    [InlineData("""{ "network": {} }""")]
    [InlineData("""{ "visual": { "progressBar": "accent" } }""")]
    [InlineData("""{}""")]
    public void AnUnsetDownloaderIsSwitchedToWinInet(string json)
    {
        var path = Write(json);
        Assert.True(WingetDownloaderSettings.EnsureFastDownloader(path));
        Assert.Equal(WingetDownloaderMode.WinInet, WingetDownloaderSettings.ReadMode(path));
    }

    [Fact]
    public void ADownloaderAlreadyOnWinInetLeavesTheFileUntouched()
    {
        var path = Write("""{ "network": { "downloader": "wininet" } } // mine""");
        var written = File.GetLastWriteTimeUtc(path);
        var before = File.ReadAllText(path);
        Assert.True(WingetDownloaderSettings.EnsureFastDownloader(path));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void ADownloaderThePersonChoseIsNeverOverridden()
    {
        var path = Write("""{ "network": { "downloader": "do" } }""");
        var before = File.ReadAllText(path);
        Assert.False(WingetDownloaderSettings.EnsureFastDownloader(path));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(WingetDownloaderMode.DeliveryOptimization, WingetDownloaderSettings.ReadMode(path));
    }

    [Fact]
    public void SetDownloaderSwitchesBothWaysAndKeepsTheRest()
    {
        var path = Write("""{ "visual": { "progressBar": "retro" }, "network": { "downloader": "do", "doh": "x" } }""");
        Assert.True(WingetDownloaderSettings.SetDownloader(true, path));
        Assert.Equal(WingetDownloaderMode.WinInet, WingetDownloaderSettings.ReadMode(path));
        Assert.True(WingetDownloaderSettings.SetDownloader(false, path));
        Assert.Equal(WingetDownloaderMode.DeliveryOptimization, WingetDownloaderSettings.ReadMode(path));
        var root = Read();
        Assert.Equal("retro", (string?)root["visual"]!["progressBar"]);
        Assert.Equal("x", (string?)root["network"]!["doh"]);
        // With nothing to keep, a file is made for a choice of Delivery Optimization too.
        var fresh = Path.Combine(folder, "fresh", "settings.json");
        Assert.True(WingetDownloaderSettings.SetDownloader(false, fresh));
        Assert.Equal(WingetDownloaderMode.DeliveryOptimization, WingetDownloaderSettings.ReadMode(fresh));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1, 2, 3]")]
    [InlineData("""{ "network": "fast" }""")]
    public void AFileThatCannotBeUnderstoodIsLeftAloneAndNothingThrows(string text)
    {
        var path = Write(text);
        Assert.False(WingetDownloaderSettings.EnsureFastDownloader(path));
        Assert.False(WingetDownloaderSettings.SetDownloader(true, path));
        Assert.Equal(WingetDownloaderMode.Default, WingetDownloaderSettings.ReadMode(path));
        Assert.Equal(text, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void AFileThatCannotBeWrittenIsAFalseNotAnException()
    {
        var path = Write("""{ "network": { "downloader": "default" } }""");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            // A read-only target cannot be replaced; whatever the platform does, the caller is only told it did not work.
            var result = WingetDownloaderSettings.EnsureFastDownloader(path);
            if (!result) Assert.Equal(WingetDownloaderMode.Default, WingetDownloaderSettings.ReadMode(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }

        var blocked = Path.Combine(folder, "blocker");
        File.WriteAllText(blocked, "a file where a folder has to be");
        Assert.False(WingetDownloaderSettings.EnsureFastDownloader(Path.Combine(blocked, "settings.json")));
    }

    [Fact]
    public void ThePackagedAppInstallersFolderIsPreferredWhenItExists()
    {
        var unpackaged = Path.Combine(folder, "Microsoft", "WinGet", "Settings", "settings.json");
        Assert.Equal(unpackaged, WingetDownloaderSettings.DefaultPath(folder));
        var packaged = Path.Combine(folder, "Packages", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "LocalState");
        Directory.CreateDirectory(packaged);
        Assert.Equal(Path.Combine(packaged, "settings.json"), WingetDownloaderSettings.DefaultPath(folder));
    }
}
