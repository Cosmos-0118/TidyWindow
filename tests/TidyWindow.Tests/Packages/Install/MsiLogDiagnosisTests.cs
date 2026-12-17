using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>An MSI that fails with 1603 ("a fatal error") says why in its own log, which WinGet names. The log is read only when it is a plain file in a folder WinGet or Windows writes logs to.</summary>
public sealed class MsiLogDiagnosisTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-msilog-" + Guid.NewGuid().ToString("N")[..8]);
    public MsiLogDiagnosisTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private const string Missing = """
        MSI (s) (F4:0C) [10:12:01:123]: Product: Microsoft GameInput -- Error 1714. The older version of Microsoft GameInput cannot be removed. Contact your technical support group. System Error 1612.
        MSI (s) (F4:0C) [10:12:01:124]: Note: 1: 1714 2: {5F0B8A2A-0000-4F5B-9C0E-1A2B3C4D5E6F} 3: 1612
        MSI (s) (F4:0C) [10:12:02:001]: Windows Installer installed the product. Product Name: Microsoft GameInput. Installation success or error status: 1603.
        """;

    [Theory]
    [InlineData("1714")]
    [InlineData("1612")]
    [InlineData("1706")]
    public void AMissingOrDamagedSavedCopyOfTheInstalledVersionIsSaidAsWhatItIsAndNotWorthRetrying(string code)
    {
        var found = MsiLogDiagnosis.Parse($"MSI (s) (F4:0C) [10:12:01:123]: Product: Tool -- Error {code}. Something about the source.\nInstallation success or error status: 1603.", "tool.log")!;
        Assert.True(found.PriorInstallMissing);
        Assert.Equal(code, found.ErrorCode);
        Assert.False(found.NeedsAdministrator);
        Assert.Contains("saved copy", found.Summary);
        Assert.Contains("Repair or uninstall", found.Summary);
        Assert.Equal("tool.log", found.File);
    }

    [Fact]
    public void TheGameInputLogIsReadForItsRealCause()
    {
        var found = MsiLogDiagnosis.Parse(Missing)!;
        Assert.True(found.PriorInstallMissing);
        Assert.Equal("1714", found.ErrorCode);
    }

    [Theory]
    [InlineData("1925")]
    [InlineData("1922")]
    [InlineData("1923")]
    [InlineData("1303")]
    public void APrivilegeErrorMeansAdministratorPermissionCanWork(string code)
    {
        var found = MsiLogDiagnosis.Parse($"MSI (s): Product: Tool -- Error {code}. You do not have sufficient privileges to complete this installation for all users of the machine.")!;
        Assert.True(found.NeedsAdministrator);
        Assert.False(found.PriorInstallMissing);
        Assert.Equal(code, found.ErrorCode);
        Assert.Contains("administrator permission", found.Summary);
    }

    [Fact]
    public void AServiceThatCouldNotBeStoppedIsInUseAndNamed()
    {
        var found = MsiLogDiagnosis.Parse("MSI (s): Product: Microsoft GameInput -- Error 1921. Service 'Microsoft GameInput Service' (GameInputSvc) could not be stopped. Verify that you have sufficient privileges to stop system services.")!;
        Assert.True(found.InUse);
        Assert.False(found.NeedsAdministrator);
        Assert.Equal("GameInputSvc", found.InUseBy);
        Assert.Equal("1921", found.ErrorCode);
        Assert.Contains("GameInputSvc", found.Summary);
    }

    [Fact]
    public void AFileHeldInUseNamesTheProgramThatHoldsIt()
    {
        var found = MsiLogDiagnosis.Parse("""
            MSI (s): Info 1603. The file C:\Program Files\Tool\tool.dll is being held in use by the following process: Name: Tool.exe, Id: 4812, Window Title: '(not determined yet)'. Close that application and retry.
            MSI (s): Action ended 10:00:02: InstallValidate. Return value 3.
            """)!;
        Assert.True(found.InUse);
        Assert.Equal("Tool.exe", found.InUseBy);
    }

    [Fact]
    public void TheFilesInUseDialogCountsOnlyNextToAFailure()
    {
        Assert.True(MsiLogDiagnosis.Parse("The following applications are using files that need to be updated by this setup. Close these applications and then click Retry\nAction ended 10:00:02: FilesInUse. Return value 3.")!.InUse);
        Assert.True(MsiLogDiagnosis.Parse("Product: X -- Error 1603. x\nAction start 10:00:02: FileInUse.")!.InUse);
        // A log of a run that went on mentions the action and holds no error.
        Assert.Null(MsiLogDiagnosis.Parse("Action start 10:00:02: FilesInUse.\nAction ended 10:00:02: FilesInUse. Return value 1."));
    }

    [Fact]
    public void ALaunchConditionThatRefusedSurfacesTheInstallersOwnWords()
    {
        var found = MsiLogDiagnosis.Parse("""
            Action start 10:00:00: LaunchConditions.
            MSI (s) (F4:0C) [10:00:00:001]: Doing action: LaunchConditions
            MSI (c) (A0:B4) [10:00:00:002]: Product: Tool -- This product must be updated with the Tool Installer, not with Windows Installer.
            Action ended 10:00:00: LaunchConditions. Return value 3.
            """)!;
        Assert.Contains("This product must be updated with the Tool Installer", found.Summary);
        Assert.False(found.NeedsAdministrator);
        Assert.False(found.PriorInstallMissing);
    }

    [Fact]
    public void AnUnknownErrorIsReportedAsTheInstallersOwnWordsAndALogWithNoErrorIsNothing()
    {
        var found = MsiLogDiagnosis.Parse("MSI (s): Product: Tool -- Error 1920. Service 'Tool' (ToolSvc) failed to start.")!;
        Assert.Contains("Error 1920", found.Summary);
        Assert.False(found.InUse);
        Assert.False(found.NeedsAdministrator);
        Assert.Null(MsiLogDiagnosis.Parse("MSI (s): Installation completed successfully.\nInstallation success or error status: 0."));
    }

    // ---- reading the file ----

    private static string Installed(string path) => "Starting package install...\nInstaller failed with exit code: 1603\nInstaller log is available at: " + path;

    private string Write(string name, Encoding encoding, string text, bool bom = true)
    {
        var path = Path.Combine(folder, name);
        var bytes = encoding.GetBytes(text);
        File.WriteAllBytes(path, bom ? [.. encoding.GetPreamble(), .. bytes] : bytes);
        return path;
    }

    [Theory]
    [InlineData("utf16-bom")]
    [InlineData("utf16-nobom")]
    [InlineData("utf8-bom")]
    [InlineData("utf8")]
    public void TheLogIsReadWhetherItIsUtf16OrUtf8(string kind)
    {
        var path = kind switch
        {
            "utf16-bom" => Write("a.log", Encoding.Unicode, Missing),
            "utf16-nobom" => Write("a.log", Encoding.Unicode, Missing, bom: false),
            "utf8-bom" => Write("a.log", new UTF8Encoding(true), Missing),
            _ => Write("a.log", new UTF8Encoding(false), Missing, bom: false)
        };
        var found = MsiLogDiagnosis.Files([folder]).Read(Installed(path))!;
        Assert.True(found.PriorInstallMissing);
        Assert.Equal("a.log", found.File);
    }

    [Fact]
    public void TheLogPathIsExpandedFromWingetsOwnEnvironmentVariablesAndMustBeInAnAllowedFolder()
    {
        var variable = "TW_MSI_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(variable, folder);
        try
        {
            Write("env.log", Encoding.Unicode, Missing);
            Assert.NotNull(MsiLogDiagnosis.Files([folder]).Read(Installed($"%{variable}%\\env.log")));
            // The same file is refused when its folder is not one WinGet or Windows writes logs to.
            Assert.Null(MsiLogDiagnosis.Files([Path.Combine(folder, "other")]).Read(Installed($"%{variable}%\\env.log")));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\config\SAM")]
    [InlineData(@"..\..\Windows\win.ini")]
    [InlineData(@"relative.log")]
    [InlineData("")]
    public void APathOutsideTheAllowedFoldersOrNotAFullPathIsNeverOpened(string path)
    {
        Assert.Null(MsiLogDiagnosis.Files([folder]).Read(Installed(path)));
    }

    [Fact]
    public void OnlyALogFileIsReadAndNothingElseInTheFolder()
    {
        var path = Write("secret.txt", Encoding.Unicode, Missing);
        Assert.Null(MsiLogDiagnosis.Files([folder]).Read(Installed(path)));
        // A path that climbs out of the folder is resolved before it is compared.
        Write("a.log", Encoding.Unicode, Missing);
        Assert.Null(MsiLogDiagnosis.Files([Path.Combine(folder, "sub")]).Read(Installed(Path.Combine(folder, "sub", "..", "a.log"))));
    }

    [Fact]
    public void AnEmptyOrHugeLogIsNotRead()
    {
        var empty = Path.Combine(folder, "empty.log");
        File.WriteAllBytes(empty, []);
        Assert.Null(MsiLogDiagnosis.Files([folder]).Read(Installed(empty)));

        var huge = Path.Combine(folder, "huge.log");
        using (var stream = new FileStream(huge, FileMode.Create)) stream.SetLength(MsiLogDiagnosis.MaxLogBytes + 1);
        Assert.Null(MsiLogDiagnosis.Files([folder]).Read(Installed(huge)));
    }

    [Fact]
    public void ALinkIsNeverFollowed()
    {
        var real = Write("real.log", Encoding.Unicode, Missing);
        var link = Path.Combine(folder, "link.log");
        try { File.CreateSymbolicLink(link, real); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; /* No right to make links on this PC: nothing to test. */ }
        Assert.Null(MsiLogDiagnosis.Files([folder]).Read(Installed(link)));
        Assert.NotNull(MsiLogDiagnosis.Files([folder]).Read(Installed(real)));
    }

    [Fact]
    public void OutputThatNamesNoLogOrAMissingFileSaysNothing()
    {
        var reader = MsiLogDiagnosis.Files([folder]);
        Assert.Null(reader.Read("Installer failed with exit code: 1603"));
        Assert.Null(reader.Read(Installed(Path.Combine(folder, "nowhere.log"))));
        Assert.Null(MsiLogDiagnosis.LogPath("Installer failed with exit code: 1603"));
        // The last mention is the one that counts, and quotes around the path are dropped.
        Assert.Equal(@"C:\b.log", MsiLogDiagnosis.LogPath("Installer log is available at: C:\\a.log\nInstaller log is available at: \"C:\\b.log\"\n"));
    }
}
