using System.Collections.Concurrent;
using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ElevationBrokerTests : IDisposable
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-elevation-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> owned = [];

    public void Dispose()
    {
        foreach (var item in owned) item.Dispose();
        try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- the saved choice ----

    private ElevationSettings Settings(string name = "elevation.json") => new(Path.Combine(folder, name));

    [Fact]
    public void ANewInstallationIsNotElevatedAtLaunch()
    {
        Assert.False(Settings().Load().ElevateAtLaunch);
        Assert.False(ElevationPreference.Default.ElevateAtLaunch);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("null")]
    [InlineData("[1,2,3]")]
    [InlineData("")]
    [InlineData("{\"elevateAtLaunch\":\"yes please\"}")]
    public void AnUnreadableFileMeansOffAndNeverThrows(string content)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "elevation.json");
        File.WriteAllText(path, content);
        Assert.False(new ElevationSettings(path).Load().ElevateAtLaunch);
    }

    [Fact]
    public void APathThatCannotBeReadMeansOffAndNeverThrows()
    {
        // A folder where the file should be: reading it fails with an access error, not a missing file.
        var path = Path.Combine(folder, "elevation.json");
        Directory.CreateDirectory(path);
        Assert.False(new ElevationSettings(path).Load().ElevateAtLaunch);
    }

    [Fact]
    public void TheChoiceIsKeptAcrossLoadsAndCanBeTurnedOffAgain()
    {
        var settings = Settings("nested/more/elevation.json");
        settings.Save(new(true));
        Assert.True(settings.Load().ElevateAtLaunch);
        Assert.True(new ElevationSettings(Path.Combine(folder, "nested/more/elevation.json")).Load().ElevateAtLaunch);
        settings.Save(new(false));
        Assert.False(settings.Load().ElevateAtLaunch);
    }

    [Fact]
    public void SavingLeavesNoTemporaryFilesBehind()
    {
        var settings = Settings();
        settings.Save(new(true));
        settings.Save(new(false));
        Assert.Equal(["elevation.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    // ---- what the broker will start ----

    public static IEnumerable<object[]> ValidLaunches()
    {
        foreach (var command in new[]
        {
            RepairHost.Command, StartupHost.Command, BackgroundHost.Command, FixHost.Command,
            PackageHost.Command, TuneHost.Command, DebloatHost.Command, MachinePathHost.Command
        })
            yield return [command, new[] { HelperPipe.NewName("helper") }];
        yield return [FontHost.Command, new[] { HelperPipe.NewName("font"), FontHost.InstallOp }];
        yield return [FontHost.Command, new[] { HelperPipe.NewName("font"), FontHost.RemoveOp }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), "temp-files" }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), "component-store,windows.old,a_b-c,Z9" }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), new string('a', 4096) }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), SystemCleanHost.MeasureMarker }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), SystemCleanHost.MeasureMarker + ",component-store,windows.old" }];
        yield return [SystemCleanHost.Command, new[] { HelperPipe.NewName("clean"), SystemCleanHost.EstimateMarker + ",component-store" }];
    }

    [Theory]
    [MemberData(nameof(ValidLaunches))]
    public void EveryToolTheAppStartsIsAccepted(string command, string[] arguments)
    {
        Assert.Null(ElevationBrokerHost.ValidateLaunch(command, arguments));
    }

    [Fact]
    public void ThereAreExactlyTenToolsAndNothingElse()
    {
        var accepted = new[]
        {
            RepairHost.Command, StartupHost.Command, BackgroundHost.Command, FixHost.Command, PackageHost.Command, TuneHost.Command, DebloatHost.Command, MachinePathHost.Command,
            FontHost.Command, SystemCleanHost.Command
        };
        Assert.Equal(10, accepted.Distinct().Count());
        // The volume-cache helper is started by the system clean helper, never by the app.
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(VolumeCacheHost.Command, [HelperPipe.NewName("clean")]));
        // Nor is the broker itself.
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(ElevationBrokerHost.Command, [HelperPipe.NewName("broker")]));
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("cmd.exe")]
    [InlineData("powershell")]
    [InlineData("--PACKAGE")]
    [InlineData("--package ")]
    public void AnythingThatIsNotOneOfTheToolsIsRefused(string command)
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(command, [HelperPipe.NewName("package")]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(command, ["/c", "calc.exe"]));
    }

    [Fact]
    public void NoCommandAndNoArgumentsAreRefused()
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(null, [HelperPipe.NewName("package")]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(PackageHost.Command, null));
    }

    [Theory]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("calc.exe")]
    [InlineData("tidywindow-package-")]
    [InlineData("tidywindow-package-0123456789abcdef")]
    [InlineData("tidywindow-package-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("tidywindow-package-0123456789abcdef0123456789abcdef0")]
    [InlineData("tidywindow-Package-0123456789abcdef0123456789abcdef")]
    [InlineData("tidywindow-package-0123456789abcdef0123456789abcdef\n")]
    [InlineData("tidywindow--0123456789abcdef0123456789abcdef")]
    [InlineData("\\\\.\\pipe\\tidywindow-package-0123456789abcdef0123456789abcdef")]
    [InlineData("")]
    public void AnArgumentThatIsNotThePipeNameIsRefused(string pipe)
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(PackageHost.Command, [pipe]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(FontHost.Command, [pipe, FontHost.InstallOp]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(SystemCleanHost.Command, [pipe, "temp-files"]));
    }

    [Fact]
    public void TheRightNumberOfArgumentsIsRequired()
    {
        var pipe = HelperPipe.NewName("package");
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(PackageHost.Command, []));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(PackageHost.Command, [pipe, "extra"]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(PackageHost.Command, [pipe, "--elevated-command", "cmd"]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(FontHost.Command, [pipe]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(FontHost.Command, [pipe, FontHost.InstallOp, "extra"]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(SystemCleanHost.Command, [pipe]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(SystemCleanHost.Command, [pipe, "temp-files", "extra"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Install")]
    [InlineData("uninstall")]
    [InlineData("install ")]
    [InlineData("install&calc")]
    public void AFontOperationOtherThanInstallOrRemoveIsRefused(string operation)
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(FontHost.Command, [HelperPipe.NewName("font"), operation]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("temp files")]
    [InlineData("temp\tfiles")]
    [InlineData("temp\nfiles")]
    [InlineData("temp\"files")]
    [InlineData("temp'files")]
    [InlineData("a&b")]
    [InlineData("a|b")]
    [InlineData("a;b")]
    [InlineData("a%b%")]
    [InlineData("..\\..\\x")]
    [InlineData("temp-files\n")]
    [InlineData("temp-files\0")]
    [InlineData("@measure2,temp-files")]
    [InlineData("temp-files,@measure")]
    [InlineData("@other,temp-files")]
    [InlineData("@")]
    public void CleanupAreasWithUnexpectedCharactersAreRefused(string ids)
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(SystemCleanHost.Command, [HelperPipe.NewName("clean"), ids]));
    }

    [Fact]
    public void AnOversizedListOfCleanupAreasIsRefused()
    {
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(SystemCleanHost.Command, [HelperPipe.NewName("clean"), new string('a', 4097)]));
    }

    // ---- the broker and the session over a real pipe ----

    /// <summary>
    /// An app-side session wired to a broker that runs in this process over the real pipe, with fake programs: each started helper is a task the test finishes by hand.
    /// Anything started the usual way (through the permission prompt) is recorded in <see cref="Direct"/>.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private int brokerStarts;
        public ConcurrentQueue<(string Command, string[] Arguments)> Direct { get; } = new();
        public ConcurrentQueue<(string Command, string[] Arguments)> Spawned { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource<int>> Children { get; } = new();
        public ConcurrentQueue<ElevationBrokerState> States { get; } = new();
        public Func<string, string[], Task>? BrokerLauncher { get; set; }
        public string? SpawnFails { get; set; }
        public Task<int>? Host { get; private set; }
        public ElevationBrokerSession Session { get; }
        public int BrokerStarts => Volatile.Read(ref brokerStarts);

        public Rig(TimeSpan? startTimeout = null)
        {
            Session = new ElevationBrokerSession(Fallback, TimeSpan.FromSeconds(10), startTimeout ?? TimeSpan.FromSeconds(10));
            Session.StateChanged += () => States.Enqueue(Session.State);
        }

        private Task Fallback(string command, string[] arguments)
        {
            if (command == ElevationBrokerHost.Command)
            {
                Interlocked.Increment(ref brokerStarts);
                if (BrokerLauncher is { } custom) return custom(command, arguments);
                return Host = ElevationBrokerHost.RunAsync([command, .. arguments], Spawn);
            }
            Direct.Enqueue((command, arguments));
            return Task.CompletedTask;
        }

        public (bool Started, string? Error, Task<int>? ExitTask) Spawn(string command, IReadOnlyList<string> arguments)
        {
            Spawned.Enqueue((command, [.. arguments]));
            if (SpawnFails is { } error) return (false, error, null);
            var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Children[arguments[0]] = exit;
            return (true, null, exit.Task);
        }

        public async Task<TaskCompletionSource<int>> ChildAsync(string pipe)
        {
            await Eventually(() => Children.ContainsKey(pipe));
            return Children[pipe];
        }

        public void Dispose() => Session.Dispose();
    }

    private Rig NewRig(TimeSpan? startTimeout = null)
    {
        var rig = new Rig(startTimeout);
        owned.Add(rig);
        return rig;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var end = DateTime.UtcNow + Step;
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("The condition never became true.");
            await Task.Delay(10);
        }
    }

    private static async Task NotYet(Task task)
    {
        await Task.Delay(250);
        Assert.False(task.IsCompleted, "The task finished before it should have.");
    }

    [Fact]
    public async Task OpeningStartsTheBrokerOnceAndMakesTheSessionActive()
    {
        var rig = NewRig();
        Assert.Equal(ElevationBrokerState.Inactive, rig.Session.State);
        Assert.False(rig.Session.IsOpen);

        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));

        Assert.Equal(ElevationBrokerState.Active, rig.Session.State);
        Assert.True(rig.Session.IsOpen);
        Assert.Equal("", rig.Session.LastError);
        Assert.Equal(1, rig.BrokerStarts);
        Assert.Equal(ElevationBrokerState.Active, rig.States.Last());
        // Already open: nothing more to ask.
        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));
        Assert.Equal(1, rig.BrokerStarts);
    }

    [Fact]
    public async Task OpenCallsThatOverlapShareOnePermissionPrompt()
    {
        var rig = NewRig();
        var prompt = new TaskCompletionSource();
        rig.BrokerLauncher = async (command, arguments) =>
        {
            await prompt.Task;
            await ElevationBrokerHost.RunAsync([command, .. arguments], rig.Spawn);
        };

        var opens = Enumerable.Range(0, 6).Select(_ => rig.Session.OpenAsync()).ToArray();
        Assert.Equal(ElevationBrokerState.Starting, rig.Session.State);
        await NotYet(Task.WhenAll(opens));
        Assert.Equal(1, rig.BrokerStarts);

        prompt.SetResult();
        Assert.All(await Task.WhenAll(opens).WaitAsync(Step), Assert.True);
        Assert.Equal(1, rig.BrokerStarts);
        Assert.Equal(ElevationBrokerState.Active, rig.Session.State);
    }

    [Fact]
    public async Task ALaunchWhileThePromptIsOpenWaitsForItInsteadOfAskingAgain()
    {
        var rig = NewRig();
        var prompt = new TaskCompletionSource();
        rig.BrokerLauncher = async (command, arguments) =>
        {
            await prompt.Task;
            await ElevationBrokerHost.RunAsync([command, .. arguments], rig.Spawn);
        };
        var pipe = HelperPipe.NewName("package");

        var open = rig.Session.OpenAsync();
        var launch = rig.Session.Launch(PackageHost.Command, pipe);
        await NotYet(launch);
        Assert.Empty(rig.Direct);

        prompt.SetResult();
        Assert.True(await open.WaitAsync(Step));
        var child = await rig.ChildAsync(pipe);
        Assert.Empty(rig.Direct);
        Assert.False(launch.IsCompleted);
        child.SetResult(0);
        await launch.WaitAsync(Step);
        Assert.Equal(1, rig.BrokerStarts);
    }

    [Fact]
    public async Task ALaunchGoesThroughTheBrokerAndEndsWhenTheHelperDoes()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);
        var pipe = HelperPipe.NewName("font");

        var launch = rig.Session.Launch(FontHost.Command, pipe, FontHost.InstallOp);
        var child = await rig.ChildAsync(pipe);
        // Started is not finished: the task is the helper's lifetime, as it is when the helper is started the usual way.
        await NotYet(launch);
        Assert.Empty(rig.Direct);
        var (command, arguments) = Assert.Single(rig.Spawned);
        Assert.Equal(FontHost.Command, command);
        Assert.Equal([pipe, FontHost.InstallOp], arguments);

        child.SetResult(0);
        await launch.WaitAsync(Step);
    }

    [Fact]
    public async Task ManyLaunchesAtOnceEachEndWithTheirOwnHelper()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);
        // Big lines on purpose: if two writers ever mixed, one of these would not parse.
        var launches = Enumerable.Range(0, 12).Select(i => i % 3 == 0
            ? (Pipe: HelperPipe.NewName("clean"), Command: SystemCleanHost.Command, Extra: (string?)new string((char)('a' + i), 4000))
            : (Pipe: HelperPipe.NewName("package"), Command: PackageHost.Command, Extra: (string?)null)).ToArray();

        var tasks = launches.Select(x => Task.Run(() => x.Extra is null ? rig.Session.Launch(x.Command, x.Pipe) : rig.Session.Launch(x.Command, x.Pipe, x.Extra))).ToArray();
        var children = new List<TaskCompletionSource<int>>();
        foreach (var x in launches) children.Add(await rig.ChildAsync(x.Pipe));
        Assert.Equal(12, rig.Spawned.Count);
        Assert.Empty(rig.Direct);
        Assert.All(tasks, task => Assert.False(task.IsCompleted));

        // The last one to start is the first to end.
        for (var i = launches.Length - 1; i >= 0; i--)
        {
            children[i].SetResult(i);
            await tasks[i].WaitAsync(Step);
            for (var other = 0; other < i; other++) Assert.False(tasks[other].IsCompleted);
        }
        var big = rig.Spawned.Where(x => x.Command == SystemCleanHost.Command).ToArray();
        Assert.Equal(4, big.Length);
        Assert.All(big, x => Assert.Equal(4000, x.Arguments[1].Length));
    }

    [Fact]
    public async Task AHelperThatCannotBeStartedFailsTheLaunchWithTheReason()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);
        rig.SpawnFails = "Windows would not start it.";

        var failure = await Assert.ThrowsAsync<IOException>(() => rig.Session.Launch(PackageHost.Command, HelperPipe.NewName("package")).WaitAsync(Step));
        Assert.Contains("Windows would not start it.", failure.Message);
        // A failed start is not the broker's fault: it stays, and the next launch works.
        Assert.True(rig.Session.IsOpen);
        rig.SpawnFails = null;
        var pipe = HelperPipe.NewName("package");
        var launch = rig.Session.Launch(PackageHost.Command, pipe);
        (await rig.ChildAsync(pipe)).SetResult(0);
        await launch.WaitAsync(Step);
        Assert.Empty(rig.Direct);
    }

    [Fact]
    public async Task TheBrokerRefusesAProgramItWasNotMeantToStart()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);

        var failure = await Assert.ThrowsAsync<IOException>(() => rig.Session.Launch("C:\\Windows\\System32\\cmd.exe", "/c", "calc.exe").WaitAsync(Step));
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
        await Assert.ThrowsAsync<IOException>(() => rig.Session.Launch(PackageHost.Command, "not-a-pipe").WaitAsync(Step));
        await Assert.ThrowsAsync<IOException>(() => rig.Session.Launch(FontHost.Command, HelperPipe.NewName("font"), "format-c").WaitAsync(Step));
        Assert.Empty(rig.Spawned);
        Assert.Empty(rig.Direct);
        Assert.True(rig.Session.IsOpen);
    }

    [Fact]
    public async Task TheBrokerAnswersAGreetingAndIgnoresNonsenseWithoutLeaving()
    {
        var name = HelperPipe.NewName("broker");
        await using var server = HelperPipe.CreateServer(name);
        var host = ElevationBrokerHost.RunAsync([ElevationBrokerHost.Command, name], (_, _) => (false, "no", null));
        await server.WaitForConnectionAsync().WaitAsync(Step);
        var reader = new PipeLineReader(server);
        var writer = new StreamWriter(server) { AutoFlush = true };

        async Task<JsonElement> Ask(string line)
        {
            var answer = reader.ReadLineAsync();
            await writer.WriteLineAsync(line).WaitAsync(Step);
            return JsonDocument.Parse((await answer.WaitAsync(Step))!).RootElement.Clone();
        }

        Assert.Equal("ok", (await Ask("{\"type\":\"hello\"}")).GetProperty("type").GetString());
        Assert.Equal("failed", (await Ask("not json at all")).GetProperty("type").GetString());
        Assert.Equal("failed", (await Ask("{\"type\":\"detonate\"}")).GetProperty("type").GetString());
        var noId = await Ask("{\"type\":\"launch\",\"command\":\"--package\",\"args\":[]}");
        Assert.Equal("failed", noId.GetProperty("type").GetString());
        var refused = await Ask("{\"type\":\"launch\",\"id\":\"1\",\"command\":\"cmd.exe\",\"args\":[\"/c\"]}");
        Assert.Equal("failed", refused.GetProperty("type").GetString());
        Assert.Equal("1", refused.GetProperty("id").GetString());
        Assert.Equal("ok", (await Ask("{\"type\":\"bye\"}")).GetProperty("type").GetString());
        Assert.Equal(0, await host.WaitAsync(Step));
    }

    [Theory]
    [InlineData("--package")]
    [InlineData("--broker --extra")]
    public async Task TheBrokerNeedsItsCommandAndAPipeNameAndNothingElse(string line)
    {
        var args = line.Split(' ');
        Assert.Equal(64, await ElevationBrokerHost.RunAsync(args, (_, _) => (false, null, null)).WaitAsync(Step));
        Assert.Equal(64, await ElevationBrokerHost.RunAsync([ElevationBrokerHost.Command, "\\\\.\\pipe\\anything"], (_, _) => (false, null, null)).WaitAsync(Step));
        Assert.Equal(64, await ElevationBrokerHost.RunAsync([ElevationBrokerHost.Command], (_, _) => (false, null, null)).WaitAsync(Step));
    }

    /// <summary>A stand-in for the broker that speaks the same lines, so a test can end the conversation at an exact moment.</summary>
    private static async Task FakeBroker(string pipeName, bool answerLaunch, List<string>? received = null, bool waitForBye = false)
    {
        await using var pipe = await HelperPipe.ConnectAsync(pipeName);
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        while (await reader.ReadLineAsync() is { } line)
        {
            received?.Add(line);
            using var document = JsonDocument.Parse(line);
            switch (document.RootElement.GetProperty("type").GetString())
            {
                case "hello":
                    await writer.WriteLineAsync("{\"type\":\"ok\"}");
                    break;
                case "launch":
                    if (answerLaunch) await writer.WriteLineAsync("{\"type\":\"started\",\"id\":\"" + document.RootElement.GetProperty("id").GetString() + "\"}");
                    if (!waitForBye) return;
                    break;
                case "bye":
                    return;
            }
        }
    }

    [Fact]
    public async Task WhenTheBrokerVanishesAfterStartingAHelperTheWaitingLaunchIsReleased()
    {
        var rig = NewRig();
        rig.BrokerLauncher = (_, arguments) => FakeBroker(arguments[0], answerLaunch: true);
        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));

        var launch = rig.Session.Launch(PackageHost.Command, HelperPipe.NewName("package"));

        // The helper's end can no longer be heard, so the launch ends instead of hanging, and the session knows the broker is gone.
        await launch.WaitAsync(Step);
        await Eventually(() => rig.Session.State == ElevationBrokerState.Inactive);
        Assert.False(rig.Session.IsOpen);
        Assert.Contains(ElevationBrokerState.Inactive, rig.States);
        Assert.Empty(rig.Direct);

        // From then on tools ask for themselves.
        var pipe = HelperPipe.NewName("package");
        await rig.Session.Launch(PackageHost.Command, pipe).WaitAsync(Step);
        Assert.Equal(PackageHost.Command, Assert.Single(rig.Direct).Command);
    }

    [Fact]
    public async Task WhenTheBrokerVanishesBeforeAnsweringTheLaunchFallsBackToTheUsualPrompt()
    {
        var rig = NewRig();
        rig.BrokerLauncher = (_, arguments) => FakeBroker(arguments[0], answerLaunch: false);
        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));
        var pipe = HelperPipe.NewName("tune");

        await rig.Session.Launch(TuneHost.Command, pipe).WaitAsync(Step);

        var (command, arguments) = Assert.Single(rig.Direct);
        Assert.Equal(TuneHost.Command, command);
        Assert.Equal([pipe], arguments);
        await Eventually(() => rig.Session.State == ElevationBrokerState.Inactive);
    }

    [Fact]
    public async Task ABrokerThatStopsAnsweringIsLetGoAndTheLaunchSaysSo()
    {
        var rig = NewRig(startTimeout: TimeSpan.FromMilliseconds(300));
        // Answers the greeting, then reads requests and never replies.
        rig.BrokerLauncher = async (_, arguments) =>
        {
            await using var pipe = await HelperPipe.ConnectAsync(arguments[0]);
            var reader = new PipeLineReader(pipe);
            var writer = new StreamWriter(pipe) { AutoFlush = true };
            await reader.ReadLineAsync();
            await writer.WriteLineAsync("{\"type\":\"ok\"}");
            while (await reader.ReadLineAsync() is not null) { }
        };
        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));

        var failure = await Assert.ThrowsAsync<IOException>(() => rig.Session.Launch(PackageHost.Command, HelperPipe.NewName("package")).WaitAsync(Step));

        Assert.Contains("did not answer", failure.Message);
        Assert.Equal(ElevationBrokerState.Inactive, rig.Session.State);
        Assert.Empty(rig.Direct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecliningThePromptIsNotAnError(bool throwsAtOnce)
    {
        var rig = NewRig();
        rig.BrokerLauncher = (_, _) => throwsAtOnce ? throw new OperationCanceledException("Administrator permission was declined.") : Task.FromCanceled(new CancellationToken(true));

        var opened = await rig.Session.OpenAsync().WaitAsync(Step);

        Assert.False(opened);
        Assert.Equal(ElevationBrokerState.Declined, rig.Session.State);
        Assert.Equal("", rig.Session.LastError);
        Assert.False(rig.Session.IsOpen);
        Assert.Equal(ElevationBrokerState.Declined, rig.States.Last());

        // The tools carry on, each asking for itself.
        var pipe = HelperPipe.NewName("startup");
        await rig.Session.Launch(StartupHost.Command, pipe).WaitAsync(Step);
        var (command, arguments) = Assert.Single(rig.Direct);
        Assert.Equal(StartupHost.Command, command);
        Assert.Equal([pipe], arguments);
        Assert.Equal(1, rig.BrokerStarts);
    }

    [Fact]
    public async Task AfterADeclinedPromptAskingAgainWorks()
    {
        var rig = NewRig();
        var attempts = 0;
        rig.BrokerLauncher = (command, arguments) => ++attempts == 1
            ? throw new OperationCanceledException()
            : ElevationBrokerHost.RunAsync([command, .. arguments], rig.Spawn);

        Assert.False(await rig.Session.OpenAsync().WaitAsync(Step));
        Assert.Equal(ElevationBrokerState.Declined, rig.Session.State);
        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));
        Assert.Equal(ElevationBrokerState.Active, rig.Session.State);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task AHelperThatCannotBeStartedIsAFailureWithAReason()
    {
        var rig = NewRig();
        rig.BrokerLauncher = (_, _) => throw new FileNotFoundException("The administrator helper is missing from this installation.");

        Assert.False(await rig.Session.OpenAsync().WaitAsync(Step));

        Assert.Equal(ElevationBrokerState.Failed, rig.Session.State);
        Assert.Contains("missing from this installation", rig.Session.LastError);
        await rig.Session.Launch(PackageHost.Command, HelperPipe.NewName("package")).WaitAsync(Step);
        Assert.Single(rig.Direct);
    }

    [Fact]
    public async Task AHelperThatEndsBeforeConnectingIsAFailure()
    {
        var rig = NewRig();
        rig.BrokerLauncher = (_, _) => Task.CompletedTask;

        Assert.False(await rig.Session.OpenAsync().WaitAsync(Step));

        Assert.Equal(ElevationBrokerState.Failed, rig.Session.State);
        Assert.False(string.IsNullOrWhiteSpace(rig.Session.LastError));
    }

    [Fact]
    public async Task ABrokerThatConnectsButNeverAnswersIsAFailure()
    {
        // A session of its own, with a short greeting timeout; its broker connects and then says nothing.
        var quiet = new ElevationBrokerSession(async (_, arguments) =>
        {
            await using var pipe = await HelperPipe.ConnectAsync(arguments[0]);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }, TimeSpan.FromMilliseconds(300));
        owned.Add(quiet);

        Assert.False(await quiet.OpenAsync().WaitAsync(Step));

        Assert.Equal(ElevationBrokerState.Failed, quiet.State);
        Assert.Contains("did not answer", quiet.LastError);
    }

    [Fact]
    public async Task ClosingSaysGoodbyeAndTheBrokerLeavesWithoutEndingItsHelpers()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);
        var pipe = HelperPipe.NewName("package");
        var launch = rig.Session.Launch(PackageHost.Command, pipe);
        var child = await rig.ChildAsync(pipe);

        rig.Session.Close();

        Assert.Equal(0, await rig.Host!.WaitAsync(Step));
        Assert.Equal(ElevationBrokerState.Inactive, rig.Session.State);
        Assert.False(rig.Session.IsOpen);
        Assert.Equal(ElevationBrokerState.Inactive, rig.States.Last());
        // The helper it started was left alone, and the waiting launch was let go rather than left hanging.
        Assert.False(child.Task.IsCompleted);
        await launch.WaitAsync(Step);
    }

    [Fact]
    public async Task ClosingSendsGoodbyeOverThePipe()
    {
        var rig = NewRig();
        var received = new List<string>();
        var done = new TaskCompletionSource();
        rig.BrokerLauncher = async (_, arguments) =>
        {
            try { await FakeBroker(arguments[0], answerLaunch: true, received, waitForBye: true); }
            finally { done.SetResult(); }
        };
        await rig.Session.OpenAsync().WaitAsync(Step);

        rig.Session.Close();

        await done.Task.WaitAsync(Step);
        lock (received) Assert.Equal(["hello", "bye"], received.Select(x => JsonDocument.Parse(x).RootElement.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task ClosingAndDisposingCanBeDoneAnyNumberOfTimesFromAnyThread()
    {
        var rig = NewRig();
        rig.Session.Close();
        await rig.Session.OpenAsync().WaitAsync(Step);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(rig.Session.Close))).WaitAsync(Step);
        rig.Session.Close();
        rig.Session.Dispose();
        rig.Session.Dispose();

        Assert.Equal(ElevationBrokerState.Inactive, rig.Session.State);
        Assert.Equal(1, rig.States.Count(x => x == ElevationBrokerState.Inactive));
        // A closed session does not come back to life by itself, and asking after disposal is a quiet no.
        Assert.False(await rig.Session.OpenAsync().WaitAsync(Step));
    }

    [Fact]
    public async Task AfterClosingTheSessionCanBeOpenedAgain()
    {
        var rig = NewRig();
        await rig.Session.OpenAsync().WaitAsync(Step);
        rig.Session.Close();
        Assert.Equal(0, await rig.Host!.WaitAsync(Step));

        Assert.True(await rig.Session.OpenAsync().WaitAsync(Step));
        Assert.Equal(2, rig.BrokerStarts);
        Assert.Equal(ElevationBrokerState.Active, rig.Session.State);
    }

    [Fact]
    public async Task ClosingWhileThePromptIsOpenCancelsTheOpen()
    {
        var rig = NewRig();
        var prompt = new TaskCompletionSource();
        rig.BrokerLauncher = async (_, _) => await prompt.Task;
        var open = rig.Session.OpenAsync();
        Assert.Equal(ElevationBrokerState.Starting, rig.Session.State);

        rig.Session.Close();

        Assert.False(await open.WaitAsync(Step));
        Assert.Equal(ElevationBrokerState.Inactive, rig.Session.State);
        prompt.SetResult();
    }
}
