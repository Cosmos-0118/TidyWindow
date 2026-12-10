using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ProcessJobTests
{
    [Fact]
    public void AProgramJustStartedJoinsTheJob()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(30);
        try { Assert.True(ProcessJob.TryAttach(process)); }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public void JoiningTwiceNeverThrowsAndLeavesTheProgramRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(30);
        try
        {
            Assert.True(ProcessJob.TryAttach(process));
            // Whether Windows accepts a program that is already in the job is its business; what matters is that nothing is thrown and nothing ends.
            var ex = Record.Exception(() => ProcessJob.TryAttach(process));
            Assert.Null(ex);
            Assert.False(process.HasExited);
        }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public void AProgramThatHasAlreadyEndedIsLeftAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(0);
        try
        {
            Assert.True(process.WaitForExit(15000));
            Assert.False(ProcessJob.TryAttach(process));
        }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public void AProgramThatWasDisposedAfterEndingIsLeftAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(0);
        Assert.True(process.WaitForExit(15000));
        process.Dispose();
        Assert.False(ProcessJob.TryAttach(process));
    }

    [Fact]
    public void AProgramThatWasNeverStartedIsLeftAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = new System.Diagnostics.Process();
        Assert.False(ProcessJob.TryAttach(process));
    }

    [Theory]
    [InlineData("dism.exe")]
    [InlineData("DISM.EXE")]
    [InlineData(@"C:\Windows\System32\Dism.exe")]
    [InlineData("sfc.exe")]
    [InlineData(@"C:\WINDOWS\system32\SFC.EXE")]
    [InlineData("msiexec.exe")]
    [InlineData(@"C:\Windows\SysWOW64\MsiExec.exe")]
    public void ProgramsThatChangeWindowsInPlaceMustBeAllowedToFinish(string fileName) => Assert.True(ProcessJob.MustFinish(fileName));

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData("winget.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WindowsApps\winget.exe")]
    [InlineData("dism.exe.bak")]
    [InlineData("")]
    public void OtherProgramsEndWithTheApp(string fileName) => Assert.False(ProcessJob.MustFinish(fileName));
}
