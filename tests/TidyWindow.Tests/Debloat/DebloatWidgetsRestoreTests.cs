using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class DebloatWidgetsRestoreTests
{
    private static readonly IReadOnlyList<DebloatItem> Catalog = DebloatCatalog.Load();
    private static DebloatItem Widgets => Catalog.Single(x => x.Id == "widgets-experiences");

    private sealed class ScriptedRunner(params int[] exits) : ICommandRunner
    {
        public List<CommandSpec> Commands = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            var exit = exits.Length == 0 ? 0 : exits[Math.Min(Commands.Count, exits.Length - 1)];
            Commands.Add(command);
            return Task.FromResult(new CommandResult(exit, "", ""));
        }
    }

    private sealed class FixedLocator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => manager == ManagerKind.Winget ? "winget.exe" : null;
        public string PowerShell => "powershell.exe";
    }

    private sealed class AllowingChanger : IDebloatChanger
    {
        public DebloatOutcome Change(DebloatRequest request) => new(true);
    }

    private static string IdOf(CommandSpec command) => command.Arguments[command.Arguments.ToList().IndexOf("--id") + 1];

    private static DebloatItem Item(string[]? storeIds = null, string storeId = "") =>
        new() { Id = "x-item", Name = "X", Group = DebloatGroup.Microsoft, Summary = "s", Effect = "e", Packages = ["Acme.Tool"], StoreId = storeId, StoreIds = storeIds ?? [] };

    [Fact]
    public void WidgetsAreRestoredFromAllThreeStorePackagesInOrder()
    {
        Assert.Equal(["9N3RK8ZV2ZR8", "9PC1H9VN18CM", "9MSSGKG348SP"], Widgets.RestoreIds);
        Assert.Contains("MicrosoftStartFeedProvider", Widgets.RestartProcesses);
        Assert.Contains("Start Experiences App", Widgets.Effect);
    }

    [Fact]
    public void RestoreIdsCombineTheSingleIdAndTheListWithoutRepeats()
    {
        Assert.Equal(["9P1J8S7CCWWT", "9N3RK8ZV2ZR8"], Item(["9P1J8S7CCWWT", "9N3RK8ZV2ZR8", "9n3rk8zv2zr8"], "9P1J8S7CCWWT").RestoreIds);
        Assert.Empty(Item().RestoreIds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an id")]
    [InlineData("a;b")]
    public void TheCatalogRejectsAnInvalidOrEmptyIdInTheList(string bad)
    {
        Assert.Empty(DebloatGuard.Validate([Item(["9N3RK8ZV2ZR8", "Microsoft.OneDrive"])]));
        Assert.NotEmpty(DebloatGuard.Validate([Item(["9N3RK8ZV2ZR8", bad])]));
    }

    [Fact]
    public async Task EveryPackageIsInstalledInOrder()
    {
        var runner = new ScriptedRunner();

        var outcome = await new DebloatReinstaller(runner, new FixedLocator()).InstallAsync(Widgets);

        Assert.True(outcome.Ok);
        Assert.False(outcome.AllowedOnly);
        Assert.Equal(["9N3RK8ZV2ZR8", "9PC1H9VN18CM", "9MSSGKG348SP"], runner.Commands.Select(IdOf));
        Assert.All(runner.Commands, c => Assert.Contains("msstore", c.Arguments));
    }

    [Fact]
    public async Task AFailureStopsTheRestAndKeepsTheRecordForARetry()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tidywindow-debloat-" + Guid.NewGuid().ToString("N"));
        var history = new DebloatHistory(folder);
        history.Add(new("widgets-experiences", "Widgets and Start feed", DateTimeOffset.Now, ["MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy"]));
        var runner = new ScriptedRunner(0, 1);
        var stopped = new List<string>();
        var manager = new DebloatManager(new AllowingChanger(), () => Task.CompletedTask, history, new DebloatReinstaller(runner, new FixedLocator(), stopped.AddRange));

        var outcome = await manager.RestoreAsync(Widgets);

        Assert.False(outcome.Ok);
        Assert.Equal(["9N3RK8ZV2ZR8", "9PC1H9VN18CM"], runner.Commands.Select(IdOf));
        Assert.NotNull(history.Get("widgets-experiences"));
        Assert.Empty(stopped);
        Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData(-1978335189)] // 0x8A15002B: installed and up to date
    [InlineData(-1978335135)] // 0x8A150061: already installed
    [InlineData(-1978334963)] // 0x8A15010D
    [InlineData(-1978334962)] // 0x8A15010E
    public async Task APackageThatIsAlreadyThereIsNotAFailure(int exit)
    {
        var runner = new ScriptedRunner(exit);
        var stopped = new List<string>();

        var outcome = await new DebloatReinstaller(runner, new FixedLocator(), stopped.AddRange).InstallAsync(Widgets);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(3, runner.Commands.Count);
        Assert.NotEmpty(stopped);
    }

    [Theory]
    [InlineData(3010)]
    [InlineData(1641)]
    [InlineData(-1978334967)] // 0x8A150109
    public async Task ARestartRequestIsSuccessWithANote(int exit)
    {
        var runner = new ScriptedRunner(0, exit, 0);

        var outcome = await new DebloatReinstaller(runner, new FixedLocator()).InstallAsync(Widgets);

        Assert.True(outcome.Ok);
        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains("restart", outcome.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WidgetsProgramsAreStoppedOnlyAfterEverythingInstalled()
    {
        var stopped = new List<string>();
        await new DebloatReinstaller(new ScriptedRunner(), new FixedLocator(), stopped.AddRange).InstallAsync(Widgets);
        Assert.Equal(["WidgetBoard", "Widgets", "WidgetService", "MicrosoftStartFeedProvider"], stopped);

        stopped.Clear();
        await new DebloatReinstaller(new ScriptedRunner(0, 0, 1), new FixedLocator(), stopped.AddRange).InstallAsync(Widgets);
        Assert.Empty(stopped);

        // An item that names no programs stops none.
        await new DebloatReinstaller(new ScriptedRunner(), new FixedLocator(), stopped.AddRange).InstallAsync(Catalog.Single(x => x.Id == "clipchamp"));
        Assert.Empty(stopped);
    }

    [Fact]
    public async Task AnInvalidIdInTheListIsOnlyAllowedBackNeverInstalled()
    {
        var runner = new ScriptedRunner();

        var outcome = await new DebloatReinstaller(runner, new FixedLocator()).InstallAsync(Item(["9N3RK8ZV2ZR8", "a b"]));

        Assert.True(outcome.AllowedOnly);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public void PuttingBackClearsEveryMarkTheItemCoversEvenWhenTheRecordIsIncomplete()
    {
        var pc = new FakeDebloatPc { Deprovisioned = [
            "MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy", "Microsoft.StartExperiencesApp_8wekyb3d8bbwe", "Microsoft.WidgetsPlatformRuntime_8wekyb3d8bbwe", "Microsoft.WindowsStore_8wekyb3d8bbwe"] };
        var remover = new AppxRemover(pc, pc, pc);

        var withNone = remover.Allow(Widgets, []);
        Assert.True(withNone.Ok);
        Assert.Equal(["Microsoft.WindowsStore_8wekyb3d8bbwe"], pc.Deprovisioned);
        Assert.Equal(3, withNone.Families!.Count);

        pc.Deprovisioned = ["Microsoft.StartExperiencesApp_8wekyb3d8bbwe"];
        pc.Log.Clear();
        var incomplete = remover.Allow(Widgets, ["Microsoft.StartExperiencesApp_8wekyb3d8bbwe"]);
        Assert.True(incomplete.Ok);
        Assert.Single(pc.Log); // deleted once, not once per source
        Assert.Empty(pc.Deprovisioned);
    }

    [Fact]
    public void AForeignFamilyInTheRequestStillRefusesEverything()
    {
        var pc = new FakeDebloatPc { Deprovisioned = ["Microsoft.StartExperiencesApp_8wekyb3d8bbwe", "Microsoft.WindowsStore_8wekyb3d8bbwe"] };

        var outcome = new AppxRemover(pc, pc, pc).Allow(Widgets, ["Microsoft.WindowsStore_8wekyb3d8bbwe"]);

        Assert.False(outcome.Ok);
        Assert.Equal(2, pc.Deprovisioned.Count);
        Assert.Empty(pc.Log);
    }
}
