using System.Diagnostics;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// The helper ends when the app that started it ends, however that happens: it watches the process that made its pipe.
public sealed class HelperPipeWatchTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);

    private static Action Counting(out Func<int> count, out TaskCompletionSource fired)
    {
        var calls = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fired = first;
        count = () => Volatile.Read(ref calls);
        return () => { Interlocked.Increment(ref calls); first.TrySetResult(); };
    }

    [Fact]
    public async Task WatchingAProgramReportsItsEndOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(1);
        try
        {
            var callback = Counting(out var count, out var fired);
            using var watch = HelperPipe.WatchProcessExit(process.Id, callback);
            await fired.Task.WaitAsync(Step);
            // A callback that ran twice would have run again by now.
            await Task.Delay(300);
            Assert.Equal(1, count());
        }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public async Task StoppingTheWatchBeforeTheProgramEndsReportsNothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(60);
        try
        {
            var callback = Counting(out var count, out _);
            var watch = HelperPipe.WatchProcessExit(process.Id, callback);
            watch.Dispose();
            // Disposing twice is harmless.
            watch.Dispose();
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            await Task.Delay(500);
            Assert.Equal(0, count());
        }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public async Task AProgramThatHasAlreadyEndedIsReportedAtOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(0);
        try
        {
            Assert.True(process.WaitForExit((int)Step.TotalMilliseconds));
            var callback = Counting(out var count, out var fired);
            using var watch = HelperPipe.WatchProcessExit(process.Id, callback);
            await fired.Task.WaitAsync(Step);
            Assert.Equal(1, count());
        }
        finally { TestProcesses.Stop(process); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task NoProgramIsWatchedForAnInvalidId(int processId)
    {
        var callback = Counting(out var count, out _);
        using var watch = HelperPipe.WatchProcessExit(processId, callback);
        await Task.Delay(200);
        Assert.Equal(0, count());
    }

    [Fact]
    public async Task ACallbackThatThrowsDoesNotTakeTheWatcherDown()
    {
        if (!OperatingSystem.IsWindows()) return;
        var process = TestProcesses.Start(1);
        try
        {
            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watch = HelperPipe.WatchProcessExit(process.Id, () => { ran.TrySetResult(); throw new InvalidOperationException("boom"); });
            await ran.Task.WaitAsync(Step);
            // Still here: an exception escaping the thread pool callback would have ended the test run.
            await Task.Delay(200);
        }
        finally { TestProcesses.Stop(process); }
    }

    [Fact]
    public async Task APipeMadeByThisProgramIsWatchedAndDisposingStopsItQuietly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = HelperPipe.NewName("watch");
        await using var server = HelperPipe.CreateServer(name);
        var accepting = server.WaitForConnectionAsync();
        await using var client = await HelperPipe.ConnectAsync(name).WaitAsync(Step);
        await accepting.WaitAsync(Step);

        var callback = Counting(out var count, out _);
        var watch = HelperPipe.WatchParentExit(client, callback);
        // The pipe's server is this program, so a real watch on this program was made (nothing is watched when the server cannot be found).
        Assert.NotEqual("NoWatch", watch.GetType().Name);
        await Task.Delay(300);
        Assert.Equal(0, count());

        watch.Dispose();
        watch.Dispose();
        await Task.Delay(200);
        Assert.Equal(0, count());
    }

    [Fact]
    public async Task APipeThatIsNotConnectedHasNothingToWatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = HelperPipe.NewName("watch");
        await using var server = HelperPipe.CreateServer(name);
        var accepting = server.WaitForConnectionAsync();
        var client = await HelperPipe.ConnectAsync(name).WaitAsync(Step);
        await accepting.WaitAsync(Step);
        await client.DisposeAsync();

        var callback = Counting(out var count, out _);
        using var watch = HelperPipe.WatchParentExit(client, callback);
        await Task.Delay(200);
        Assert.Equal(0, count());
    }

    [Fact]
    public async Task TheHelperIsToldWhenTheProgramThatMadeItsPipeEnds()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = HelperPipe.NewName("watch");
        // A second program plays the app: it makes the pipe and waits for the helper to connect, so the pipe's server is not this test.
        // Like the real app (HelperPipe.CreateServer) it names its own account as the pipe's owner; an elevated process otherwise owns new
        // objects as the Administrators group (as on the CI runner), which the helper rightly refuses.
        var script = "$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User; " +
                     "$sec = New-Object System.IO.Pipes.PipeSecurity; " +
                     "$sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule($me, 'FullControl', 'Allow'))); " +
                     "$sec.SetOwner($me); " +
                     $"$s = New-Object System.IO.Pipes.NamedPipeServerStream('{name}', 'InOut', 1, 'Byte', 'Asynchronous', 0, 0, $sec); " +
                     "$s.WaitForConnection(); Start-Sleep -Seconds 120";
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(script);
        using var app = Process.Start(info)!;
        try
        {
            await using var client = await HelperPipe.ConnectAsync(name, timeout: 30000).WaitAsync(TimeSpan.FromSeconds(40));
            var callback = Counting(out var count, out var fired);
            using var watch = HelperPipe.WatchParentExit(client, callback);
            await Task.Delay(300);
            Assert.Equal(0, count());

            app.Kill(entireProcessTree: true);
            await fired.Task.WaitAsync(Step);
            Assert.Equal(1, count());
        }
        finally { TestProcesses.Stop(app); }
    }

    [Fact]
    public async Task DisposingTheLifetimeNeverCancelsItsToken()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = HelperPipe.NewName("watch");
        await using var server = HelperPipe.CreateServer(name);
        var accepting = server.WaitForConnectionAsync();
        await using var client = await HelperPipe.ConnectAsync(name).WaitAsync(Step);
        await accepting.WaitAsync(Step);

        CancellationToken token;
        using (var lifetime = new HelperLifetime(client))
        {
            token = lifetime.Token;
            await Task.Delay(200);
            Assert.False(token.IsCancellationRequested);
        }
        // Disposing the lifetime never cancels what is still using the token.
        Assert.False(token.IsCancellationRequested);
    }
}
