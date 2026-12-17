using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>A failed download is a network problem, not an installer problem: WinGet passes Windows' own internet errors on as its exit code, and a moment later the same command often works.</summary>
public sealed class InstallFailureNetworkTests
{
    private static CommandResult Exit(uint code, string output = "", string error = "") => new(unchecked((int)code), output, error);

    [Theory]
    [InlineData(0x80072EE7u, "could not be resolved")]
    [InlineData(0x80072EE2u, "did not answer in time")]
    [InlineData(0x80072EFDu, "could not connect")]
    [InlineData(0x80072EFEu, "connection")]
    [InlineData(0x80072EFFu, "reset")]
    [InlineData(0x80072F78u, "could not understand")]
    [InlineData(0x801901F6u, "HTTP 502")]
    [InlineData(0x801901F7u, "HTTP 503")]
    [InlineData(0x801901F8u, "HTTP 504")]
    public void EveryCommonInternetErrorIsExplainedInPlainLanguageAndIsWorthOneMoreTry(uint code, string words)
    {
        var result = Exit(code);
        Assert.Contains(words, InstallFailure.Explain(result), StringComparison.OrdinalIgnoreCase);
        Assert.True(InstallFailure.IsTransientNetworkError(result));
    }

    [Fact]
    public void LazygitsNameResolutionFailureIsRecognizedFromItsExitCodeAndFromWhatWinGetPrinted()
    {
        // The real failure: exit -2147012889 with WinINet's own sentence.
        var real = new CommandResult(-2147012889, "InternetOpenUrl() failed. 0x80072ee7 : The server name or address could not be resolved", "");
        Assert.True(InstallFailure.IsTransientNetworkError(real));
        Assert.Contains("DNS", InstallFailure.Explain(real));

        // WinGet's own wrapper code with the Windows error only in its words.
        var wrapped = Exit(0x8A150008, "Downloading https://example.test/x.exe\nInternetOpenUrl() failed. 0x80072ee7 : The server name or address could not be resolved");
        Assert.True(InstallFailure.IsTransientNetworkError(wrapped));
        Assert.Contains("DNS", InstallFailure.Explain(wrapped));

        // The installer's own exit code can be the network error too.
        Assert.True(InstallFailure.IsTransientNetworkError(Exit(0x8A150006, "Installer failed with exit code: 0x80072efd")));
    }

    [Theory]
    [InlineData(0, "Successfully installed")]
    [InlineData(0, "InternetOpenUrl() failed. 0x80072ee7 : mentioned, but the run worked")]
    [InlineData(1, "Installer failed with exit code: 1603")]
    [InlineData(-1978335215, "Installer hash does not match")]
    [InlineData(-1978335207, "")]
    public void OtherFailuresAndSuccessesAreNotNetworkProblems(int exit, string output)
    {
        Assert.False(InstallFailure.IsTransientNetworkError(new(exit, output, "")));
    }

    [Fact]
    public void ADownloadFailureOfWinGetsOwnIsExplainedButNotRetriedBlindly()
    {
        // A download can fail for a reason that will not change (a removed file): only Windows' own connection errors are retried.
        var result = Exit(0x8A150008, "Download failed.");
        Assert.Contains("download", InstallFailure.Explain(result), StringComparison.OrdinalIgnoreCase);
        Assert.False(InstallFailure.IsTransientNetworkError(result));
    }
}
