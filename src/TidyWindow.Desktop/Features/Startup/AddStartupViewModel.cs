using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>What happened when an item was added. The row is the one now in the list, so the page can show it.</summary>
public sealed record StartupAddResult(bool Ok, string? Error, StartupRow? Row);

public enum AddSource { App, Program, Script, Link, Command }

/// <summary>One installed app in the picker.</summary>
public sealed class AppChoice(StartupApp app, bool already, string note) : ObservableState
{
    private ImageSource? icon;

    public StartupApp App { get; } = app;
    public string Name => App.Name;
    public string Sub => string.Join(" · ", new[] { App.Publisher, App.TypeLabel }.Where(x => x.Length > 0));
    /// <summary>Already starts with Windows, so adding it again would make it start twice.</summary>
    public Visibility AlreadyVisibility => already ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>What to tell the person about this app once it is picked (a Store app that has its own startup switch, or one that is already listed).</summary>
    public string Note => note;
    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    public string Glyph => StartupGlyph.For(App.Kind == StartupAppKind.Store ? StartupKind.StoreApp : StartupKind.RunKey);
    public IconQuery IconQuery => App.Kind == StartupAppKind.Store ? new(App.Name) : new(App.Name, $"\"{App.Target}\"", App.Target);
}

/// <summary>
/// The "Add startup item" window. It collects what the person wants to start and when, and keeps a live preview of exactly what will be written, using the same planner the
/// administrator helper checks the request with. It never touches the PC itself: the page makes the change.
/// </summary>
public sealed class AddStartupViewModel : ObservableState, IDisposable
{
    // The "when" choices, in the order the list shows them.
    private static readonly (StartupAddTrigger Trigger, StartupScope Scope)[] Triggers =
    [
        (StartupAddTrigger.AtLogon, StartupScope.User), (StartupAddTrigger.AtLogon, StartupScope.Machine),
        (StartupAddTrigger.RunOnce, StartupScope.User), (StartupAddTrigger.RunOnce, StartupScope.Machine),
        (StartupAddTrigger.AtUnlock, StartupScope.User), (StartupAddTrigger.AtBoot, StartupScope.Machine)
    ];
    private static readonly int[] Delays = [0, 15, 30, 60, 120, 300];
    private const int CustomDelayIndex = 6;

    private readonly IStartupSystem system;
    private readonly IStartupAppCatalog catalog;
    private readonly IconService icons;
    private readonly Func<IReadOnlyList<StartupEntry>> existing;
    private readonly Func<StartupAddSpec, Task<StartupAddResult>> add;
    private readonly Func<IReadOnlyList<string>, Task<string?>> pickFile;
    private readonly Func<Task<string?>> pickFolder;
    private readonly CancellationTokenSource lifetime = new();

    private readonly string[] targets = new string[5] { "", "", "", "", "" };
    private IReadOnlyList<AppChoice> allApps = [];
    private AddSource source = AddSource.App;
    private AppChoice? selectedApp;
    private string appQuery = "", arguments = "", name = "", workingDirectory = "", appsText = "";
    private string destination = "", command = "", problem = "", note = "", prompt = "Choose what you want to start.", error = "", suggested = "";
    private bool appsLoading, nameEdited, runElevated, runSilently = true, usePowerShell7, adding, ok;
    private int triggerIndex, delayIndex, customDelay = 45, styleIndex, methodIndex, version;
    private bool needsAdministrator, filtering;

    public AddStartupViewModel(IStartupSystem system, IStartupAppCatalog catalog, IconService icons, Func<IReadOnlyList<StartupEntry>> existing,
        Func<StartupAddSpec, Task<StartupAddResult>> add, Func<IReadOnlyList<string>, Task<string?>> pickFile, Func<Task<string?>> pickFolder)
    {
        this.system = system; this.catalog = catalog; this.icons = icons; this.existing = existing; this.add = add; this.pickFile = pickFile; this.pickFolder = pickFolder;
    }

    /// <summary>Shows the first preview and starts reading the installed apps.</summary>
    public async Task BeginAsync()
    {
        Refresh();
        await LoadAppsAsync();
    }

    /// <summary>The row of the item that was added, once it has been.</summary>
    public StartupRow? Added { get; private set; }

    public ObservableCollection<AppChoice> Apps { get; } = [];

    // ---- What to start ----

    public AddSource Source
    {
        get => source;
        set
        {
            if (!Set(ref source, value)) return;
            foreach (var n in new[] { nameof(AppVisibility), nameof(TargetVisibility), nameof(ArgumentsVisibility), nameof(ScriptVisibility), nameof(PowerShellVisibility), nameof(Target), nameof(TargetLabel), nameof(TargetPlaceholder),
                nameof(TargetHint), nameof(BrowseLabel), nameof(SilentEnabled), nameof(StyleEnabled), nameof(StyleNote) }) Changed(n);
            SuggestFromSource();
            Refresh();
        }
    }

    public Visibility AppVisibility => source == AddSource.App ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TargetVisibility => source == AddSource.App ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ArgumentsVisibility => source == AddSource.Link ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ScriptVisibility => source == AddSource.Script ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PowerShellVisibility => source == AddSource.Script && StartupAddBuilder.IsPowerShellScript(Target) ? Visibility.Visible : Visibility.Collapsed;

    public string TargetLabel => source switch
    {
        AddSource.Script => "Script file",
        AddSource.Link => "Website, link or folder",
        AddSource.Command => "Command",
        _ => "Program or file"
    };

    public string TargetPlaceholder => source switch
    {
        AddSource.Script => @"C:\Scripts\backup.ps1, .bat, .cmd, .vbs, .js, .py, .ahk",
        AddSource.Link => @"https://example.com, steam://rungameid/730, C:\Projects or \\server\share",
        AddSource.Command => "wt.exe, wsl.exe, ssh.exe or a full path",
        _ => @"C:\Program Files\App\app.exe or a shortcut (.lnk)"
    };

    public string TargetHint => source switch
    {
        AddSource.Script => "A PowerShell, batch, Windows Script Host, Python or AutoHotkey file. TidyWindow starts it with the right program.",
        AddSource.Link => "A web address, a link another app understands, a folder on this PC or a network share.",
        AddSource.Command => "Anything you could type to start it. Names on the PATH, such as wt.exe, work, and so do %VARIABLES%.",
        _ => "Type or paste a path (%VARIABLES% work), or browse. Picking a shortcut fills in its program, arguments and folder."
    };

    public string BrowseLabel => source == AddSource.Link ? "Browse folder…" : "Browse…";

    /// <summary>The text of the box for the open kind. Each kind keeps what was typed in it, so going back and forth loses nothing.</summary>
    public string Target
    {
        get => targets[(int)source];
        set
        {
            value ??= "";
            if (targets[(int)source] == value) return;
            targets[(int)source] = value;
            Changed();
            Changed(nameof(PowerShellVisibility));
            if (source == AddSource.Program && TryReadShortcut(value)) return;
            SuggestFromSource();
            Refresh();
        }
    }

    // A shortcut picked or pasted stands for what it starts, so its program, arguments and folder are filled in.
    private bool TryReadShortcut(string text)
    {
        var path = text.Trim().Trim('"');
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
        if (catalog.ReadShortcut(path) is not { } shortcut) return false;
        targets[(int)source] = shortcut.Target;
        arguments = shortcut.Arguments;
        workingDirectory = shortcut.WorkingDirectory.Length > 0 && system.DirectoryExists(shortcut.WorkingDirectory) ? shortcut.WorkingDirectory : "";
        if (!nameEdited) { suggested = shortcut.Name; name = shortcut.Name; }
        foreach (var n in new[] { nameof(Target), nameof(Arguments), nameof(WorkingDirectory), nameof(Name), nameof(PowerShellVisibility) }) Changed(n);
        Refresh();
        return true;
    }

    public string Arguments { get => arguments; set { if (Set(ref arguments, value ?? "")) Refresh(); } }

    // ---- Installed apps ----

    public bool AppsLoading { get => appsLoading; private set { if (Set(ref appsLoading, value)) Changed(nameof(AppsLoadingVisibility)); } }
    public Visibility AppsLoadingVisibility => appsLoading ? Visibility.Visible : Visibility.Collapsed;
    public string AppsText { get => appsText; private set { if (Set(ref appsText, value)) Changed(nameof(AppsTextVisibility)); } }
    public Visibility AppsTextVisibility => appsText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string AppQuery { get => appQuery; set { if (Set(ref appQuery, value ?? "")) FilterApps(); } }

    public AppChoice? SelectedApp
    {
        get => selectedApp;
        set
        {
            // Rebuilding the list empties the list control, which reports "nothing picked"; the pick itself stays.
            if (filtering && value is null) return;
            if (!Set(ref selectedApp, value)) return;
            if (value is not null)
            {
                var app = value.App;
                arguments = app.Arguments;
                workingDirectory = app.WorkingDirectory.Length > 0 && system.DirectoryExists(app.WorkingDirectory) ? app.WorkingDirectory : "";
                if (!nameEdited) { suggested = app.Name; name = app.Name; }
                foreach (var n in new[] { nameof(Arguments), nameof(WorkingDirectory), nameof(Name), nameof(ArgumentsVisibility) }) Changed(n);
            }
            Changed(nameof(ArgumentsVisibility)); Changed(nameof(AppNote)); Changed(nameof(AppNoteVisibility));
            Refresh();
        }
    }

    public string AppNote => selectedApp?.Note ?? "";
    public Visibility AppNoteVisibility => AppNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Reads the installed apps, off the interface thread, and starts loading their icons.</summary>
    public async Task LoadAppsAsync()
    {
        if (allApps.Count > 0 || lifetime.IsCancellationRequested) return;
        AppsLoading = true;
        try
        {
            var found = await Task.Run(catalog.Apps, lifetime.Token);
            var entries = existing();
            allApps = [.. found.Select(app => Choice(app, entries))];
            FilterApps();
            _ = LoadAppIconsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            AppsText = "The list of apps could not be read. You can still add a program, script, link or command.";
        }
        finally { AppsLoading = false; }
    }

    // An app is "already in startup" when something that starts with Windows runs that same program, or is the same Store app.
    private static AppChoice Choice(StartupApp app, IReadOnlyList<StartupEntry> entries)
    {
        if (app.Kind == StartupAppKind.Store)
        {
            var family = app.AppId.Split('!')[0];
            var listed = entries.FirstOrDefault(x => x.Command.Contains(app.AppId, StringComparison.OrdinalIgnoreCase));
            var own = entries.FirstOrDefault(x => x.Kind == StartupKind.StoreApp && x.Key.StartsWith(family + "|", StringComparison.OrdinalIgnoreCase));
            var note = own is not null
                ? $"{app.Name} has its own startup switch in Windows, which is currently {(own.Enabled ? "on" : "off")}. You can change it from the Apps list. Adding it here starts it through Explorer instead."
                : app.HasStartupTask ? $"{app.Name} has its own startup setting in Windows. Adding it here starts it through Explorer instead." : "";
            return new(app, listed is not null || own is { Enabled: true }, note);
        }
        var already = entries.Any(x => string.Equals(x.ExePath, app.Target, StringComparison.OrdinalIgnoreCase));
        return new(app, already, already ? $"{app.Name} already starts with Windows. Adding it again would start it twice." : "");
    }

    private void FilterApps()
    {
        var words = appQuery.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Match(AppChoice x) => words.All(w => x.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase) || x.App.Publisher.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        var shown = allApps.Where(Match)
            .OrderByDescending(x => words.Length > 0 && x.Name.StartsWith(words[0], StringComparison.CurrentCultureIgnoreCase))
            .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        filtering = true;
        try
        {
            Apps.Clear();
            foreach (var app in shown) Apps.Add(app);
        }
        finally { filtering = false; }
        if (selectedApp is not null && !shown.Contains(selectedApp)) { selectedApp = null; Refresh(); }
        Changed(nameof(SelectedApp));
        AppsText = allApps.Count == 0 ? "" : shown.Count == 0 ? "No installed app matches that." : "";
    }

    private async Task LoadAppIconsAsync()
    {
        try { await Task.WhenAll(allApps.Select(async x => { if (await icons.LoadAsync(x.IconQuery, lifetime.Token) is { } image) x.SetIcon(image); })); }
        catch (OperationCanceledException) { }
    }

    // ---- Name ----

    public string Name
    {
        get => name;
        set
        {
            value ??= "";
            if (!Set(ref name, value)) return;
            // Typing a name of your own stops it being replaced when the target changes; clearing the box gives that back.
            nameEdited = value.Length > 0 && value != suggested;
            Refresh();
        }
    }

    private void SuggestFromSource()
    {
        if (nameEdited) return;
        var next = source == AddSource.App ? selectedApp?.App.Name ?? "" : StartupAddBuilder.SuggestName(Target);
        if (next == name) { suggested = next; return; }
        suggested = next; name = next;
        Changed(nameof(Name));
    }

    // ---- When to run ----

    public int TriggerIndex
    {
        get => triggerIndex;
        set
        {
            if (value < 0 || !Set(ref triggerIndex, value)) return;
            foreach (var n in new[] { nameof(DelayEnabled), nameof(ElevatedEnabled), nameof(RunElevated), nameof(BootNote), nameof(BootNoteVisibility) }) Changed(n);
            Refresh();
        }
    }

    public bool DelayEnabled => Triggers[triggerIndex].Trigger != StartupAddTrigger.RunOnce;
    public bool ElevatedEnabled => Triggers[triggerIndex].Trigger is not (StartupAddTrigger.AtBoot or StartupAddTrigger.RunOnce);
    public string BootNote => Triggers[triggerIndex].Trigger switch
    {
        StartupAddTrigger.AtBoot => "Runs as the system account before anyone signs in, in the background. It cannot show a window or reach your desktop.",
        StartupAddTrigger.RunOnce => "Runs the next time you sign in, then is gone from startup.",
        _ => ""
    };
    public Visibility BootNoteVisibility => BootNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public int DelayIndex
    {
        get => delayIndex;
        set { if (value >= 0 && Set(ref delayIndex, value)) { Changed(nameof(CustomDelayVisibility)); Refresh(); } }
    }

    public Visibility CustomDelayVisibility => delayIndex == CustomDelayIndex && DelayEnabled ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The seconds typed for a custom wait. Anything that is not a whole number is passed on as it is, so the preview says what is wrong.</summary>
    public void SetCustomDelay(string? text)
    {
        var next = int.TryParse(text?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.CurrentCulture, out var seconds) ? seconds : -1;
        if (next == customDelay) return;
        customDelay = next;
        Refresh();
    }

    public bool RunElevated
    {
        get => runElevated && ElevatedEnabled;
        set { if (Set(ref runElevated, value)) Refresh(); }
    }

    // ---- Scripts ----

    public bool RunSilently { get => runSilently; set { if (Set(ref runSilently, value)) { Changed(nameof(StyleEnabled)); Changed(nameof(StyleNote)); Refresh(); } } }
    public bool UsePowerShell7 { get => usePowerShell7; set { if (Set(ref usePowerShell7, value)) Refresh(); } }
    public bool SilentEnabled => source == AddSource.Script;

    // ---- More options ----

    public int StyleIndex { get => styleIndex; set { if (value >= 0 && Set(ref styleIndex, value)) Refresh(); } }
    public bool StyleEnabled => !(source == AddSource.Script && runSilently);
    public string StyleNote => StyleEnabled ? "" : "Set by “Run silently”. Turn that off to pick a window style.";
    public string WorkingDirectory { get => workingDirectory; set { if (Set(ref workingDirectory, value ?? "")) Refresh(); } }
    public int MethodIndex { get => methodIndex; set { if (value >= 0 && Set(ref methodIndex, value)) Refresh(); } }

    // ---- Preview ----

    public string Destination { get => destination; private set => Set(ref destination, value); }
    public string PreviewCommand { get => command; private set { Set(ref command, value); Changed(nameof(CommandVisibility)); } }
    public Visibility CommandVisibility => command.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Problem { get => problem; private set { Set(ref problem, value); Changed(nameof(ProblemVisibility)); } }
    public Visibility ProblemVisibility => problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Note { get => note; private set { Set(ref note, value); Changed(nameof(NoteVisibility)); } }
    public Visibility NoteVisibility => note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Prompt { get => prompt; private set { Set(ref prompt, value); Changed(nameof(PromptVisibility)); } }
    public Visibility PromptVisibility => prompt.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlanVisibility => destination.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Why the last attempt to add failed (the permission prompt was declined, Windows refused).</summary>
    public string Error { get => error; private set { Set(ref error, value); Changed(nameof(ErrorVisibility)); } }
    public Visibility ErrorVisibility => error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdminVisibility => needsAdministrator ? Visibility.Visible : Visibility.Collapsed;
    public string AddText => adding ? "Adding…" : needsAdministrator ? "Add to startup (asks permission)" : "Add to startup";
    public bool Adding => adding;
    public Visibility AddingVisibility => adding ? Visibility.Visible : Visibility.Collapsed;
    public bool CanAdd => ok && !adding;
    public bool CanEdit => !adding;

    private StartupAddSpec? BuildSpec()
    {
        StartupAddKind kind;
        string target;
        var args = arguments.Trim();
        switch (source)
        {
            case AddSource.App:
                if (selectedApp is not { } choice) return null;
                if (choice.App.Kind == StartupAppKind.Store) { kind = StartupAddKind.StoreApp; target = choice.App.AppId; args = ""; }
                else { kind = StartupAddKind.Program; target = choice.App.Target; }
                break;
            case AddSource.Link:
                target = Target.Trim();
                kind = StartupAddBuilder.LooksLikeLink(target) ? StartupAddKind.Url : StartupAddKind.Folder;
                args = "";
                break;
            default:
                target = Target.Trim();
                kind = source switch { AddSource.Script => StartupAddKind.Script, AddSource.Command => StartupAddKind.Command, _ => StartupAddKind.Program };
                break;
        }
        if (target.Length == 0) return null;
        var (trigger, scope) = Triggers[triggerIndex];
        var delay = !DelayEnabled ? 0 : delayIndex == CustomDelayIndex ? customDelay : Delays[Math.Min(delayIndex, Delays.Length - 1)];
        var style = source == AddSource.Script && runSilently ? StartupWindowStyle.Hidden : (StartupWindowStyle)Math.Clamp(styleIndex, 0, 3);
        return new(kind, name, target, args, workingDirectory.Trim(), trigger, scope, delay, RunElevated, style, (StartupAddMethod)Math.Clamp(methodIndex, 0, 4),
            source == AddSource.Script && usePowerShell7 && StartupAddBuilder.IsPowerShellScript(target));
    }

    private void Refresh() => _ = RefreshAsync();

    // The planner reads the disk to check files, so it runs off the interface thread; the newest edit wins and a short pause lets typing finish first.
    private async Task RefreshAsync()
    {
        var mine = ++version;
        Error = "";
        var spec = BuildSpec();
        try { await Task.Delay(150, lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (mine != version) return;
        StartupAddPlan? plan;
        try { plan = spec is null ? null : await Task.Run(() => StartupAddBuilder.Plan(spec, system), lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (mine != version) return;
        if (plan is null)
        {
            Destination = ""; PreviewCommand = ""; Problem = ""; Note = "";
            Prompt = source == AddSource.App ? "Pick an app from the list." : "Choose what you want to start.";
            ok = false; needsAdministrator = false;
        }
        else if (!plan.Ok)
        {
            Destination = ""; PreviewCommand = ""; Note = ""; Prompt = "";
            Problem = plan.Problem ?? "That cannot be added.";
            ok = false; needsAdministrator = false;
        }
        else
        {
            Destination = plan.Destination; PreviewCommand = plan.Command; Problem = ""; Prompt = "";
            Note = plan.Note;
            ok = true; needsAdministrator = plan.NeedsAdministrator;
        }
        foreach (var n in new[] { nameof(PlanVisibility), nameof(AdminVisibility), nameof(AddText), nameof(CanAdd) }) Changed(n);
    }

    // ---- Browsing ----

    public async Task BrowseAsync()
    {
        string? picked;
        if (source == AddSource.Link) picked = await pickFolder();
        else
        {
            IReadOnlyList<string> types = source switch
            {
                AddSource.Script => [".ps1", ".bat", ".cmd", ".vbs", ".js", ".wsf", ".py", ".pyw", ".ahk", "*"],
                AddSource.Program => [".exe", ".lnk", ".com", ".msc", ".cpl", "*"],
                _ => ["*"]
            };
            picked = await pickFile(types);
        }
        if (!string.IsNullOrWhiteSpace(picked)) Target = picked;
    }

    public async Task BrowseWorkAsync()
    {
        var picked = await pickFolder();
        if (!string.IsNullOrWhiteSpace(picked)) WorkingDirectory = picked;
    }

    // ---- Adding ----

    /// <returns>Whether the item was added; if not, <see cref="Error"/> says why and the window stays open.</returns>
    public async Task<bool> AddAsync()
    {
        if (!CanAdd || BuildSpec() is not { } spec) return false;
        adding = true; Error = "";
        foreach (var n in new[] { nameof(Adding), nameof(AddingVisibility), nameof(AddText), nameof(CanAdd), nameof(CanEdit) }) Changed(n);
        try
        {
            var result = await add(spec);
            if (result.Ok) { Added = result.Row; return true; }
            Error = result.Error ?? "Windows did not accept the change.";
            return false;
        }
        finally
        {
            adding = false;
            foreach (var n in new[] { nameof(Adding), nameof(AddingVisibility), nameof(AddText), nameof(CanAdd), nameof(CanEdit) }) Changed(n);
        }
    }

    public void Dispose() => lifetime.Cancel();
}
