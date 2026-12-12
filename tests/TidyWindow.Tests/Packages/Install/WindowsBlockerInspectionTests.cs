using System.Diagnostics;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Windows side of finding what blocks an update, against this PC's real processes and services (nothing is closed, stopped or changed).</summary>
[SupportedOSPlatform("windows")]
[Collection("Processes")]
public sealed class WindowsBlockerInspectionTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-blockers-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    [Fact]
    public void AProgramRunningFromTheFolderIsFoundAsABackgroundProgramAndTheFolderNextToItIsNot()
    {
        var root = Path.Combine(folder, "App");
        var exe = Path.Combine(root, "bin", "Helper.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        Directory.CreateDirectory(Path.Combine(folder, "App-other"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        using var process = Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var host = new WindowsUninstallHost();
            var found = RunningBlockers.None;
            for (var i = 0; i < 50 && !found.Any; i++) { found = host.InspectBlockers([root], []); if (!found.Any) Thread.Sleep(100); }

            Assert.Equal(["Helper.exe"], found.Background);
            Assert.Empty(found.Windowed); Assert.Empty(found.Elevated); Assert.Empty(found.Services);
            Assert.False(found.HasUserFacingOrPrivileged);
            Assert.False(host.InspectBlockers([Path.Combine(folder, "App-other")], []).Any);
            Assert.False(host.InspectBlockers([Path.Combine(folder, "Missing")], []).Any);
            Assert.False(process.HasExited);
        }
        finally { try { process.Kill(true); process.WaitForExit(3000); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
    }

    [Fact]
    public void AFolderThatHoldsWindowsOrOtherProgramsIsNeverInspected()
    {
        var host = new WindowsUninstallHost();
        Assert.False(host.InspectBlockers([Environment.SystemDirectory], []).Any);
        Assert.False(host.InspectBlockers([@"C:\"], []).Any);
        Assert.False(host.InspectBlockers([], []).Any);
        // A name that is not a package full name matches nothing.
        Assert.False(host.InspectBlockers([], ["..", @"C:\Windows"]).Any);
    }

    [Fact]
    public void AServiceProgramIsReadWithoutAdministratorRightsAndItsFolderIsRecognised()
    {
        var running = new WindowsServiceBackend().Running();
        var events = running.FirstOrDefault(x => x.Name.Equals("EventLog", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(events);
        Assert.NotEqual(0u, events.ProcessId);
        Assert.True(ServiceImagePath.IsInside(events.ImagePath, Environment.SystemDirectory), events.ImagePath);
        Assert.True(events.AutoStart);
        Assert.NotNull(new WindowsServiceBackend().Find("EventLog"));
        Assert.Null(new WindowsServiceBackend().Find(@"..\EventLog"));
        Assert.Null(new WindowsServiceBackend().Find("NoSuchServiceOnThisPc"));
    }

    [Fact]
    public void AProgramOfAnotherAccountOrAServiceIsReadByTheLimitedQueryAndIsNotOneToEnd()
    {
        var self = Process.GetCurrentProcess();
        var (path, package) = ProcessProbe.Where(self.Id);
        Assert.Equal(self.MainModule!.FileName, path, ignoreCase: true);
        Assert.Null(package);
        Assert.True(ProcessProbe.CanEnd(self.Id));

        // A service host runs in session 0: its file is read through the limited query where Windows allows that (it does not for every one of them), and it is never counted as something TidyWindow may end.
        var hosts = Process.GetProcessesByName("svchost").Where(x => x.SessionId == 0).ToList();
        Assert.NotEmpty(hosts);
        var readable = hosts.Select(x => ProcessProbe.Where(x.Id).Path).Where(x => x is not null).ToList();
        Assert.NotEmpty(readable);
        Assert.All(readable, x => Assert.EndsWith("svchost.exe", x, StringComparison.OrdinalIgnoreCase));
        Assert.All(hosts, x => Assert.False(ProcessProbe.CanEnd(x.Id)));
        Assert.False(ProcessProbe.CanEnd(0));
    }

    [Fact]
    public void WindowsOwnProcessListNamesAProgramWithoutOpeningIt()
    {
        var self = Process.GetCurrentProcess();
        Assert.Equal(self.MainModule!.FileName, ProcessProbe.FileOf(self.Id), ignoreCase: true);
        Assert.Null(ProcessProbe.FileOf(int.MaxValue));
        // A device path of a disk this PC does not have names no file; a path that is already a drive path is left as it is.
        Assert.Null(ProcessProbe.ToDosPath(@"\Device\HarddiskVolume999\x.exe"));
        Assert.Null(ProcessProbe.ToDosPath(@"\Device\Nothing"));
        Assert.Equal(@"C:\x.exe", ProcessProbe.ToDosPath(@"C:\x.exe"));
        Assert.Null(ProcessProbe.ToDosPath(null));
    }
}
