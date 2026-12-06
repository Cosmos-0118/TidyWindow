using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using System.Text.Json;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;

namespace TidyWindow.Next.UiSmoke;

public sealed partial class SmokeApp : Application
{
    private Window? window;
    private readonly string report = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() ?? Path.Combine(AppContext.BaseDirectory, "smoke-result.txt");
    public SmokeApp()
    {
        UnhandledException += (_, e) => Finish("FAIL: " + e.Exception, 1);
        InitializeComponent();
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new Window { Title = "TidyWindow output regression check" };
        var root = new StackPanel { Padding = new Thickness(20) };
        window.Content = root;
        root.Loaded += async (_, _) =>
        {
            try
            {
                for (var i = 0; i < 12; i++)
                {
                    root.RequestedTheme = i % 2 == 0 ? ElementTheme.Light : ElementTheme.Dark;
                    var output = new CommandOutputView { FontSize = 12, Document = CommandOutputFormatter.Format([new("Downloading 50%\nInstalled successfully\nWARNING: Sample warning\nERROR: Sample error\n")]) };
                    var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    output.Loaded += (_, _) => loaded.TrySetResult();
                    output.Unloaded += (_, _) => unloaded.TrySetResult();
                    root.Children.Add(output);
                    await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    OutputPalette.Refresh();
                    output.Document = CommandOutputFormatter.Format([new("Uninstaller finished\n"), new("Real output error\n", CommandOutputKind.Error)]);
                    root.Children.Remove(output);
                    await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    OutputPalette.Refresh();
                }
                await CheckScoutSetupBinding(root);
                if (Environment.GetEnvironmentVariable("TIDY_OUTPUT_SNAPSHOT") is { Length: > 0 } snapshot) await SnapshotOutput(root, snapshot);
                var live = Environment.GetCommandLineArgs().Skip(2).FirstOrDefault() is { } host ? await CheckLiveScout(host) : "";
                Finish("PASS: output control loaded/unloaded 12 times; both themes, live document replacement and shared color notifications passed. Scout setup button passed missing/indexing/ready/unavailable binding transitions. " + live + " No package commands executed.", 0);
            }
            catch (Exception ex) { Finish("FAIL: " + ex, 1); }
        };
        window.Activate();
    }
    private static async Task CheckScoutSetupBinding(StackPanel root)
    {
        var fakeHost = Path.GetTempFileName();
        try
        {
            var engine = new FixtureEngine(); var runner = new FixtureRunner();
            using var model = new ScoutViewModel(new ScoutService(runner, fakeHost, engine), new ActivityLog(), action => action());
            var button = new Button { DataContext = model };
            button.SetBinding(Button.ContentProperty, new Binding { Path = new PropertyPath("SetupLabel"), Mode = BindingMode.OneWay });
            button.SetBinding(UIElement.VisibilityProperty, new Binding { Path = new PropertyPath("SetupVisibility"), Mode = BindingMode.OneWay });
            button.SetBinding(Control.IsEnabledProperty, new Binding { Path = new PropertyPath("CanSetup"), Mode = BindingMode.OneWay });
            root.Children.Add(button);
            await model.CheckBackendAsync();
            Require(button.Content as string == "Enable instant search" && button.Visibility == Visibility.Visible, "missing engine setup binding");
            model.SetInstallationPending(true);
            Require(button.Content as string == "Installing…" && !button.IsEnabled, "queued setup must not offer another installation");
            model.SetInstallationPending(false);
            engine.State = new("Everything.exe", true); runner.Reply = new(false, [], Indexing: true, Error: "Indexing");
            await model.CheckBackendAsync();
            Require(button.Content as string == "Indexing…" && !button.IsEnabled && !model.NeedsInstallation, "installed/indexing binding");
            runner.Reply = new(true, []); await model.CheckBackendAsync();
            Require(model.Indexed && button.Visibility == Visibility.Collapsed, "ready setup button hidden");
            runner.Reply = new(false, [], Error: "Index unavailable"); await model.CheckBackendAsync();
            Require(button.Content as string == "Retry instant search" && button.Visibility == Visibility.Visible && button.IsEnabled && !model.NeedsInstallation, "installed/unavailable retry binding");
            await model.SearchAsync("fixture", null, ScoutItemKind.All, false);
            Require(!model.Error.Contains("Enable instant search", StringComparison.Ordinal), "installed This PC state must not ask for installation");
            root.Children.Remove(button);
        }
        finally { File.Delete(fakeHost); }
    }
    // Renders a fix record and live fix output to a PNG, so the output layout can be looked at without running a fix.
    private static async Task SnapshotOutput(StackPanel root, string path)
    {
        const string record = "Stopped at “Stop Windows Update”.\n"
            + "OK       Clear the Delivery Optimization cache\n         ran: powershell.exe -Command $ErrorActionPreference = 'Stop'; DeliveryOptimization\\Delete-DeliveryOptimizationCache -Force; 'Delivery Optimization cache cleared.'\n         exit code 0, took under 1 s\n         “Deleting...”\n         “Successfully deleted Delivery Optimization cache”\n"
            + "WARNING  Stop Background Intelligent Transfer (exit code 2)\n         ran: Stop the bits service and the services that depend on it\n         exit code 2, took under 1 s\n         “WARNING: the service is already stopped.”\n"
            + "FAILED   Stop Windows Update (exit code 5)\n         ran: Stop the wuauserv service and the services that depend on it\n         exit code 5, took 2 s\n         “Error: access denied.”\n"
            + "NOT RUN  Rename the download folder (an earlier step failed)\n         would have run: Rename %SystemRoot%\\SoftwareDistribution\\Download to Download.bak\n"
            + "Took 3 s.";
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Width = 1480 };
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var column = new StackPanel { Spacing = 16, Width = 720, RequestedTheme = theme, Padding = new Thickness(16), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(theme == ElementTheme.Dark ? Microsoft.UI.ColorHelper.FromArgb(255, 30, 30, 36) : Microsoft.UI.Colors.White) };
            column.Children.Add(new CommandOutputView { FontFamily = new("Cascadia Mono, Consolas"), FontSize = 12, Document = CommandOutputFormatter.Format([new(record)]) });
            column.Children.Add(new CommandOutputView { FontFamily = new("Cascadia Mono, Consolas"), FontSize = 12, Document = CommandOutputFormatter.Format([
                new("Step 1 of 2: Stop Windows Update\n", CommandOutputKind.Progress), new("Running: net stop wuauserv\n", CommandOutputKind.Command),
                new("The Windows Update service was stopped successfully.\n"), new("Done in 1.2 s.\n", CommandOutputKind.Success),
                new("Step 2 of 2: Start it again\n", CommandOutputKind.Progress), new("Running: net start wuauserv\n", CommandOutputKind.Command),
                new("Failed with exit code 5. Only the steps that put things back will still run.\n", CommandOutputKind.Error),
                new("Reset Windows Update finished, but one step gave a warning.\n", CommandOutputKind.Warning),
                new("Downloading 50%\nInstalled successfully\nplain package manager output line\nWARNING: Sample warning\nERROR: Sample error\n")]) });
            host.Children.Add(column);
        }
        root.Children.Add(host);
        await Task.Delay(800);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(host);
        var pixels = await bitmap.GetPixelsAsync();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
        using var file = File.Create(path);
        await System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream.GetInputStreamAt(0)).CopyToAsync(file);
        root.Children.Remove(host);
    }
    private static async Task<string> CheckLiveScout(string host)
    {
        using var service = new ScoutService(new ProcessRunner(), host);
        var state = await service.CheckBackendAsync();
        for (var attempt = 0; !state.Ready && state.Indexing && attempt < 30; attempt++)
        { await Task.Delay(1000); state = await service.CheckBackendAsync(); }
        Require(state.Installed && state.Ready, "live Everything startup: " + state.Error);
        var result = await service.SearchAsync(new("TidyWindow.slnx", null, ScoutItemKind.Files), true, null, CancellationToken.None);
        Require(result.Error is null && result.Entries.Any(x => x.Name.Equals("TidyWindow.slnx", StringComparison.OrdinalIgnoreCase)), "live This PC filename lookup: " + result.Error);
        return $"Live installed Everything startup and This PC search passed ({result.Entries.Count} matching names).";
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class FixtureEngine : IScoutEngine
    {
        public ScoutEngineInstallation State { get; set; } = new(null, false);
        public ScoutEngineInstallation Inspect() => State;
        public void Start(string path) => throw new InvalidOperationException("Fixture must never start a real engine.");
    }
    private sealed class FixtureRunner : ICommandRunner
    {
        public ScoutReply Reply { get; set; } = new(false, []);
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(Reply), ""));
    }
    private void Finish(string result, int code)
    {
        File.WriteAllText(report, result);
        Environment.ExitCode = code;
        window?.Close();
        Exit();
    }
}
