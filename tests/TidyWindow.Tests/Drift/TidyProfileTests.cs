using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class TidyProfileTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-profile-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static ProfileParse Parse(string json) => TidyProfileJson.Parse(json);

    // ---- A file an agent or a person writes by hand ----

    [Fact]
    public void TheSmallestValidFileIsTwoLines()
    {
        var parse = Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1 }""");

        Assert.True(parse.Ok); Assert.Empty(parse.Warnings);
        var profile = parse.Profile!;
        Assert.Equal(1, profile.SchemaVersion);
        Assert.All(Enum.GetValues<ProfileSection>(), section => Assert.False(profile.Has(section)));
    }

    [Fact]
    public void OnlyTheSectionsThatAreThereAreKnown()
    {
        var profile = Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1, "tune": ["classic-context-menu"], "debloat": [] }""").Profile!;

        Assert.True(profile.Has(ProfileSection.Tune)); Assert.True(profile.Has(ProfileSection.Debloat));
        Assert.False(profile.Has(ProfileSection.Quiet)); Assert.False(profile.Has(ProfileSection.Packages));
        Assert.Equal(["classic-context-menu"], profile.Tune); Assert.Empty(profile.Debloat!);
    }

    [Fact]
    public void PropertyNamesAndManagersAreReadWithoutCaringAboutCase()
    {
        var profile = Parse("""
            { "FORMAT": "TidyWindow-Profile", "SchemaVersion": 1, "Tune": ["a"],
              "Packages": [ { "Manager": "WinGet", "ID": "Git.Git", "Name": "Git" }, { "manager": "CHOCOLATEY", "id": "git.install" }, { "manager": "Scoop", "id": "extras/vlc" } ],
              "ScoopBuckets": ["extras"], "Paths": { "USER": ["%USERPROFILE%\\bin"] }, "Terminal": { "Configured": true } }
            """).Profile!;

        Assert.Equal([ManagerKind.Winget, ManagerKind.Chocolatey, ManagerKind.Scoop], profile.Packages!.Select(x => x.Manager));
        Assert.Equal("Git", profile.Packages![0].Name); Assert.Null(profile.Packages[1].Name);
        Assert.Equal(["extras"], profile.ScoopBuckets); Assert.Equal([@"%USERPROFILE%\bin"], profile.UserPaths); Assert.True(profile.TerminalConfigured);
    }

    [Fact]
    public void CommentsAndTrailingCommasAreForgiven()
    {
        var parse = Parse("""
            {
              // made by an assistant
              "format": "tidywindow-profile", "schemaVersion": 1,
              "tune": ["a", "b",],
            }
            """);
        Assert.True(parse.Ok); Assert.Equal(["a", "b"], parse.Profile!.Tune);
    }

    [Fact]
    public void ARepeatedIdIsKeptOnce() =>
        Assert.Equal(["a", "b"], Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1, "tune": ["a", "A", "b", "a"] }""").Profile!.Tune);

    [Fact]
    public void AMissingSchemaVersionIsAssumedToBeOneWithANote()
    {
        var parse = Parse("""{ "format": "tidywindow-profile" }""");
        Assert.True(parse.Ok); Assert.Contains("schemaVersion", Assert.Single(parse.Warnings));
    }

    [Fact]
    public void ATerminalSectionMayBeJustTrue() =>
        Assert.True(Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1, "terminal": true }""").Profile!.TerminalConfigured);

    // ---- Diagnostics ----

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   \n ", "empty")]
    [InlineData("{ \"format\": ", "not valid JSON")]
    [InlineData("[1, 2]", "JSON object")]
    [InlineData("\"hello\"", "JSON object")]
    public void AFileThatIsNotAProfileSaysWhy(string text, string expected)
    {
        var parse = Parse(text);
        Assert.False(parse.Ok); Assert.Null(parse.Profile);
        Assert.Contains(expected, Assert.Single(parse.Errors), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MalformedJsonNamesTheLine()
    {
        var parse = Parse("{\n  \"format\": \"tidywindow-profile\",\n  \"tune\": [\"a\" \"b\"]\n}");
        Assert.Contains("line 3", Assert.Single(parse.Errors));
    }

    [Fact]
    public void AnotherKindOfJsonFileIsRefusedByItsFormat()
    {
        var parse = Parse("""{ "format": "windows-terminal-settings", "schemaVersion": 1 }""");
        Assert.False(parse.Ok);
        Assert.Contains("windows-terminal-settings", Assert.Single(parse.Errors));
    }

    [Fact]
    public void AMissingFormatIsRefused()
    {
        var parse = Parse("""{ "schemaVersion": 1, "tune": ["a"] }""");
        Assert.False(parse.Ok); Assert.Contains("\"format\" is missing", Assert.Single(parse.Errors));
    }

    [Fact]
    public void AProfileFromTheFutureIsRefusedWithTheVersionThatWasSeen()
    {
        var parse = Parse("""{ "format": "tidywindow-profile", "schemaVersion": 2, "tune": ["a"] }""");
        Assert.False(parse.Ok); Assert.Null(parse.Profile);
        var error = Assert.Single(parse.Errors);
        Assert.Contains("schemaVersion 2", error); Assert.Contains("newer", error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("\"one\"")]
    [InlineData("1.5")]
    public void ASchemaVersionThatIsNotAWholeNumberFromOneIsRefused(string version) =>
        Assert.False(Parse($$"""{ "format": "tidywindow-profile", "schemaVersion": {{version}} }""").Ok);

    [Theory]
    [InlineData("\"tune\": \"classic\"", "\"tune\"")]
    [InlineData("\"quiet\": { \"a\": 1 }", "\"quiet\"")]
    [InlineData("\"packages\": \"git\"", "\"packages\"")]
    [InlineData("\"paths\": [\"C:\\\\x\"]", "\"paths\"")]
    [InlineData("\"paths\": { \"user\": \"C:\\\\x\" }", "\"paths.user\"")]
    [InlineData("\"terminal\": \"yes\"", "\"terminal\"")]
    public void ASectionOfTheWrongKindIsAnErrorThatNamesIt(string section, string name)
    {
        var parse = Parse($$"""{ "format": "tidywindow-profile", "schemaVersion": 1, {{section}} }""");
        Assert.False(parse.Ok);
        Assert.Contains(name, Assert.Single(parse.Errors));
    }

    [Fact]
    public void OneBadEntryIsSkippedWithAWarningAndTheRestIsKept()
    {
        var parse = Parse("""
            { "format": "tidywindow-profile", "schemaVersion": 1,
              "tune": ["fine", 42, "", "has space", "..\\..\\Windows"],
              "packages": [ { "manager": "winget", "id": "Git.Git" }, { "manager": "pip", "id": "requests" }, { "manager": "winget" }, { "manager": "winget", "id": "a b; calc" }, "Git.Git" ] }
            """);

        Assert.True(parse.Ok);
        Assert.Equal(["fine"], parse.Profile!.Tune);
        Assert.Equal(["Git.Git"], parse.Profile.Packages!.Select(x => x.Id));
        Assert.Equal(8, parse.Warnings.Count);
        Assert.Contains(parse.Warnings, x => x.Contains("pip") || x.Contains("manager"));
    }

    [Fact]
    public void AnUnknownPropertyIsMentionedAndIgnored()
    {
        var parse = Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1, "tunes": ["a"], "$schema": "https://example.com/x.json" }""");
        Assert.True(parse.Ok);
        Assert.Contains("tunes", Assert.Single(parse.Warnings));
    }

    [Fact]
    public void FoldersThatCannotBeASingleFolderAreSkipped()
    {
        var parse = Parse("""{ "format": "tidywindow-profile", "schemaVersion": 1, "paths": { "user": ["C:\\a;C:\\b", "%USERPROFILE%\\ok", "C:\\tab\tx"] } }""");
        Assert.Equal([@"%USERPROFILE%\ok"], parse.Profile!.UserPaths);
        Assert.Equal(2, parse.Warnings.Count);
    }

    [Fact]
    public void TheRestOfTheFileDoesNotCarryOnceTheFormatIsWrong()
    {
        var parse = Parse("""{ "format": "nope", "schemaVersion": 1, "tune": 5 }""");
        Assert.Single(parse.Errors);
    }

    [Fact]
    public void AnOverlongNameAndDescriptionAreCutNotRejected()
    {
        var profile = Parse($$"""{ "format": "tidywindow-profile", "schemaVersion": 1, "name": "{{new string('n', 300)}}", "description": "{{new string('d', 900)}}" }""").Profile!;
        Assert.Equal(120, profile.Name!.Length); Assert.Equal(500, profile.Description!.Length);
    }

    // ---- Writing, and the round trip ----

    private static TidyProfile Full() => new()
    {
        Name = "My Clean Windows 11", Description = "Everything I set up", ExportedAt = new(2026, 12, 15, 12, 30, 0, TimeSpan.FromHours(5.5)), AppVersion = "5.1.0",
        Source = new("Windows 11 Pro 24H2 (26100.3775)", 26100, 3775),
        Tune = ["classic-context-menu"], Quiet = ["windows-ai-recall"], Debloat = ["copilot"],
        Packages = [new(ManagerKind.Winget, "Git.Git", "Git"), new(ManagerKind.Chocolatey, "7zip"), new(ManagerKind.Scoop, "extras/vlc", "VLC")],
        ScoopBuckets = ["extras"], UserPaths = [@"%USERPROFILE%\.cargo\bin"], TerminalConfigured = true
    };

    [Fact]
    public void TheFileIsIndentedCamelCaseJsonInTheDocumentedShape()
    {
        var text = TidyProfileJson.Write(Full());

        Assert.Contains("\n  \"format\": \"tidywindow-profile\",", text.Replace("\r\n", "\n"));
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        Assert.Equal("tidywindow-profile", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("2026-12-15T12:30:00+05:30", root.GetProperty("exportedAt").GetString());
        Assert.Equal(3775, root.GetProperty("source").GetProperty("revision").GetInt32());
        Assert.Equal("winget", root.GetProperty("packages")[0].GetProperty("manager").GetString());
        Assert.Equal("scoop", root.GetProperty("packages")[2].GetProperty("manager").GetString());
        Assert.False(root.GetProperty("packages")[1].TryGetProperty("name", out _));
        Assert.Equal(@"%USERPROFILE%\.cargo\bin", root.GetProperty("paths").GetProperty("user")[0].GetString());
        Assert.True(root.GetProperty("terminal").GetProperty("configured").GetBoolean());
    }

    [Fact]
    public void ASectionThatWasNotChosenIsLeftOutNotWrittenEmpty()
    {
        var text = TidyProfileJson.Write(new TidyProfile { Tune = ["a"] });
        using var document = JsonDocument.Parse(text);
        var names = document.RootElement.EnumerateObject().Select(x => x.Name).ToList();
        Assert.Equal(["format", "schemaVersion", "tune"], names);
    }

    [Fact]
    public void WhatIsWrittenIsReadBackUnchanged()
    {
        var original = Full();
        var parse = Parse(TidyProfileJson.Write(original));

        Assert.True(parse.Ok); Assert.Empty(parse.Warnings);
        var back = parse.Profile!;
        Assert.Equal(original.Name, back.Name); Assert.Equal(original.Description, back.Description); Assert.Equal(original.ExportedAt, back.ExportedAt); Assert.Equal(original.AppVersion, back.AppVersion);
        Assert.Equal(original.Source, back.Source);
        Assert.Equal(original.Tune, back.Tune); Assert.Equal(original.Quiet, back.Quiet); Assert.Equal(original.Debloat, back.Debloat);
        Assert.Equal(original.Packages, back.Packages);
        Assert.Equal(original.ScoopBuckets, back.ScoopBuckets); Assert.Equal(original.UserPaths, back.UserPaths); Assert.Equal(original.TerminalConfigured, back.TerminalConfigured);
    }

    [Fact]
    public async Task AFileOnDiskIsPlainUtf8WithoutABomAndLeavesNoTemporaryFile()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "mine" + TidyProfile.Extension);
        await TidyProfileFile.WriteAsync(path, Full());

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.True((await TidyProfileFile.ReadAsync(path)).Ok);
    }

    [Fact]
    public async Task AFileWithAByteOrderMarkIsStillRead()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "bom.tidywindow");
        await File.WriteAllTextAsync(path, """{ "format": "tidywindow-profile", "schemaVersion": 1, "tune": ["a"] }""", new System.Text.UTF8Encoding(true));
        Assert.Equal(["a"], (await TidyProfileFile.ReadAsync(path)).Profile!.Tune);
    }

    [Fact]
    public async Task AMissingOrOversizedFileIsAnErrorNotAnException()
    {
        Directory.CreateDirectory(folder);
        var missing = await TidyProfileFile.ReadAsync(Path.Combine(folder, "nothing.tidywindow"));
        Assert.False(missing.Ok); Assert.Contains("does not exist", missing.Errors[0]);

        var big = Path.Combine(folder, "big.tidywindow");
        await File.WriteAllBytesAsync(big, new byte[TidyProfileJson.MaxFileBytes + 1]);
        var tooBig = await TidyProfileFile.ReadAsync(big);
        Assert.False(tooBig.Ok); Assert.Contains("too big", tooBig.Errors[0]);
    }

    // ---- Folders that move between PCs ----

    [Theory]
    [InlineData(@"C:\Users\me\.cargo\bin", @"%USERPROFILE%\.cargo\bin")]
    [InlineData(@"c:\users\ME\.cargo\bin\", @"%USERPROFILE%\.cargo\bin")]
    [InlineData(@"C:\Users\me", "%USERPROFILE%")]
    [InlineData(@"C:\Users\mellon\bin", @"C:\Users\mellon\bin")]
    [InlineData(@"D:\Tools", @"D:\Tools")]
    public void FoldersUnderTheProfileAreWrittenWithAVariable(string folder, string expected) =>
        Assert.Equal(expected, ProfilePaths.Portable(folder, @"C:\Users\me"));

    [Fact]
    public void TheVariablesAreFilledInForTheOtherPc()
    {
        string? Env(string name) => name switch { "USERPROFILE" => @"D:\People\you", "LOCALAPPDATA" => @"D:\People\you\AppData\Local", "APPDATA" => @"D:\People\you\AppData\Roaming", _ => null };

        Assert.Equal(@"D:\People\you\.cargo\bin", ProfilePaths.Expand(@"%USERPROFILE%\.cargo\bin", Env));
        Assert.Equal(@"D:\People\you\.cargo\bin", ProfilePaths.Expand(@"%userprofile%/.cargo/bin/", Env));
        Assert.Equal(@"D:\People\you\AppData\Local\Programs\x", ProfilePaths.Expand(@"%LOCALAPPDATA%\Programs\x", Env));
        Assert.Equal(@"C:\Tools", ProfilePaths.Expand(@"C:\Tools", Env));
    }

    [Theory]
    [InlineData(@"%PATH%\x")]
    [InlineData(@"%SystemRoot%\System32")]
    [InlineData(@"\\server\share\bin")]
    [InlineData("//server/share/bin")]
    [InlineData(@"relative\folder")]
    [InlineData(@"\\?\C:\x")]
    [InlineData("C:")]
    [InlineData("")]
    public void OnlyAWholeLocalFolderIsEverAccepted(string entry) =>
        Assert.Null(ProfilePaths.Expand(entry, name => name == "USERPROFILE" ? @"C:\Users\me" : null));

    [Fact]
    public void AVariableThatThisPcDoesNotHaveIsRefusedNotLeftInPlace() =>
        Assert.Null(ProfilePaths.Expand(@"%LOCALAPPDATA%\x", _ => null));

    // ---- How a package is queued ----

    [Fact]
    public void APackageBecomesTheSameInstallTheInstallPageWouldQueue()
    {
        var git = new ProfilePackage(ManagerKind.Winget, "Git.Git", "Git").ToPackage();
        Assert.Equal((ManagerKind.Winget, "Git.Git", "Git", "winget"), (git.Manager, git.Id, git.Name, git.Source));
        Assert.Equal("msstore", new ProfilePackage(ManagerKind.Winget, "9NBLGGH4NNS1").ToPackage().Source);
        Assert.Equal("chocolatey", new ProfilePackage(ManagerKind.Chocolatey, "7zip").ToPackage().Source);
        Assert.Equal("7zip", new ProfilePackage(ManagerKind.Chocolatey, "7zip").ToPackage().Name);
        Assert.Equal(new ProfilePackage(ManagerKind.Scoop, "extras/vlc").Key, new ProfilePackage(ManagerKind.Scoop, "VLC").Key);
    }
}
