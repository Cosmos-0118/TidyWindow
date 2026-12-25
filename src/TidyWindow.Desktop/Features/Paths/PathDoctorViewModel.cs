using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed class PathRow(PathEntry entry, int count, bool editable) : ObservableState
{
    public PathEntry Entry { get; } = entry;
    public string Number => (Entry.Index + 1).ToString();
    public string Folder => Entry.Folder;
    /// <summary>How the entry is written in the registry, when that differs from the folder it points to (for example %SystemRoot%\system32).</summary>
    public string? Stored => Entry.Raw != Entry.Folder ? L.Format("paths.stored_as", ("raw", Entry.Raw)) : null;
    public string Detail => Entry.Missing ? L.Get("paths.this_folder_no_longer_exists") : Entry.Duplicate ? L.Format("paths.already_in_so_this_copy_does_nothing", ("duplicateOf", Entry.DuplicateOf)) : "";
    public Visibility DetailVisibility => Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Badge => Entry.Missing ? L.Get("paths.missing") : Entry.Duplicate ? L.Get("paths.listed_twice") : Entry.StoreApps ? L.Get("paths.store_app_shortcuts") : "";
    public Visibility WarnVisibility => Entry.NeedsFixing ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InfoBadgeVisibility => Badge.Length > 0 && !Entry.NeedsFixing ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EditVisibility => editable ? Visibility.Visible : Visibility.Collapsed;
    public bool CanUp => Entry.Index > 0;
    public bool CanDown => Entry.Index < count - 1;
    public string AutomationName => L.Format("paths.position", ("raw", Entry.Raw), ("index", Entry.Index + 1));
}

public sealed class CandidateRow(CommandCandidate candidate, bool wins, bool canMakeFirst, PathEntry? entry, string? knownVersion = null) : ObservableState
{
    private string version = knownVersion ?? L.Get("paths.checking");
    private bool stub;
    public CommandCandidate Candidate { get; } = candidate;
    public PathEntry? Entry { get; } = entry;
    public string File => Candidate.File;
    public bool Wins => wins;
    public bool Stub => stub;
        public double Emphasis => wins ? 1 : 0.7;
    public Visibility RunsVisibility => wins && !stub ? Visibility.Visible : Visibility.Collapsed;
    public bool NotInPath => Candidate.NotInPath;
    public Visibility HiddenVisibility => !wins && !stub && !NotInPath ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotInPathVisibility => NotInPath ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StoreLinkVisibility => stub ? Visibility.Visible : Visibility.Collapsed;
    public string Version { get => version; private set => Set(ref version, value); }
    // A Store placeholder is never worth moving to the front.
    public Visibility MakeFirstVisibility => canMakeFirst && !wins && !stub ? Visibility.Visible : Visibility.Collapsed;

    public void Report(ProbeResult result)
    {
        stub = result.StoreStub;
        foreach (var name in new[] { nameof(Stub), nameof(MakeFirstVisibility), nameof(RunsVisibility), nameof(HiddenVisibility), nameof(StoreLinkVisibility) }) Changed(name);
        Version = result.StoreStub ? L.Get("paths.opens_the_microsoft_store") : result.Skipped ? L.Get("paths.version_not_checked_not_a_command_line") : result.Version.Length > 0 ? result.Version : L.Get("paths.version_unknown");
    }
}

public sealed class CommandRow : ObservableState
{
    private readonly Action<string, bool> remember;
    private bool open;

    public CommandRow(CommandLookup lookup, IReadOnlyList<CandidateRow> candidates, bool open, Action<string, bool> remember)
    {
        Lookup = lookup;
        Candidates = candidates;
        this.open = open && candidates.Count > 1;
        this.remember = remember;
        // The winner's version and Store-link state arrive after the row is shown.
        if (Winner is { } winner)
            winner.PropertyChanged += (_, _) =>
            {
                foreach (var name in new[] { nameof(VersionText), nameof(RunsVisibility), nameof(StoreLinkVisibility) }) Changed(name);
            };
    }

    public CommandLookup Lookup { get; }
    public string Name => Lookup.Command;
    public IReadOnlyList<CandidateRow> Candidates { get; }
    public CandidateRow? Winner => Candidates.Count > 0 ? Candidates[0] : null;
    public string Headline => Winner is null ? L.Get("paths.not_found_in_path") : (L.Plural("paths.copies_2", Candidates.Count)) + (Candidates.Count(x => x.NotInPath) is var off and > 0 ? L.Format("paths.not_in_path_2", ("off", off)) : "");
    public bool Expandable => Candidates.Count > 1;
    public bool IsOpen => open;
    public string PathText => Winner?.File ?? L.Get("paths.not_found_in_path");
    public string VersionText => Winner?.Version ?? "";
    public Visibility RunsVisibility => Winner is { Stub: false } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StoreLinkVisibility => Winner is { Stub: true } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExpandableVisibility => Expandable ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SingleVisibility => Expandable ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ChoicesVisibility => open ? Visibility.Visible : Visibility.Collapsed;
    public string Chevron => open ? "" : "";

    public void Toggle()
    {
        if (!Expandable) return;
        open = !open;
        remember(Name, open);
        Changed(nameof(IsOpen)); Changed(nameof(ChoicesVisibility)); Changed(nameof(Chevron));
    }
}

public sealed class ToolRow(ToolSetup setup) : ObservableState
{
    public ToolSetup Setup { get; } = setup;
    public string Name => Setup.Name;
    public string Command => Setup.Command;
    public string Folder => Setup.Folder;
    public string Detail => Setup.Detail;
    public string StatusText => Setup.State switch { ToolState.NotInPath => L.Get("paths.not_in_path"), ToolState.Working => L.Get("paths.working"), _ => L.Get("paths.not_installed") };
    public Visibility FolderVisibility => Setup.Folder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => Setup.State == ToolState.NotInPath ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GoodVisibility => Setup.State == ToolState.Working ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AddVisibility => WarnVisibility;
    public Visibility NotInstalledVisibility => Setup.State == ToolState.NotInstalled ? Visibility.Visible : Visibility.Collapsed;
    public double Emphasis => Setup.State == ToolState.NotInstalled ? 0.55 : 1;
}

public sealed class PathDoctorViewModel(PathDoctor doctor, PathDoctor machineDoctor, MachinePathSession session, CommandResolver resolver, PathSetup setup, ActivityLog log, Action<Action> post, ToastCenter toasts, Func<PathSnapshot, Task<string?>> chooseFolder, Action openAliasSettings) : ObservableState, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<string> custom = [];
    private readonly HashSet<string> opened = new(StringComparer.OrdinalIgnoreCase);
    private PathSnapshot? snapshot;
    private long generation;
    private bool busy, loaded, unlocked, scanning;
    private readonly HashSet<string> told = [];
    private string undoText = "", machineUndoText = "", missingCommands = "", lookupText = "";
    private int machineFixable;
    private string? javaFix;
    private string javaNote = "";

    public ObservableCollection<CommandRow> Commands { get; } = [];
    public ObservableCollection<PathRow> UserFolders { get; } = [];
    public ObservableCollection<PathRow> MachineFolders { get; } = [];
    public ObservableCollection<ToolRow> Tools { get; } = [];

    public int ReadyCount => Tools.Count(x => x.Setup.State == ToolState.NotInPath);
    public Visibility AddAllVisibility => ReadyCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string AddAllLabel => L.Format("paths.add_all_to_path", ("readyCount", ReadyCount));
    public string ToolsTabTitle => ReadyCount > 0 ? L.Format("paths.add_tools", ("readyCount", ReadyCount)) : L.Get("paths.add_tools_2");
    public string ToolsTabCount => ReadyCount.ToString("N0", L.Culture);
    public Visibility ToolsTabCountVisibility => ReadyCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ToolsIntro => !loaded ? "" : ReadyCount > 0
        ? (L.Plural("paths.installed_tools_are_missing_from_your", ReadyCount))
        : L.Get("paths.every_tool_path_doctor_knows_about_that");

    public bool Loaded => loaded;
    public bool Busy => busy;
    public bool CanChange => !busy;
    /// <summary>True on the first visit and on every "Check again", so the loading animation always covers a scan.</summary>
    // Only the first read covers the page; a re-read after an edit leaves the list on screen.
    public bool ScanOverlay => scanning && !loaded;
    public string UndoText { get => undoText; private set { Set(ref undoText, value); Changed(nameof(UndoVisibility)); } }
    public Visibility UndoVisibility => undoText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MissingCommands { get => missingCommands; private set { Set(ref missingCommands, value); Changed(nameof(MissingVisibility)); } }
    public Visibility MissingVisibility => missingCommands.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The Java warning stays on the page after its toast is dismissed, since nothing in the folder lists shows it.</summary>
    public string JavaNote { get => javaNote; private set { Set(ref javaNote, value); Changed(nameof(JavaNoteVisibility)); Changed(nameof(JavaFixVisibility)); } }
    public Visibility JavaNoteVisibility => javaNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility JavaFixVisibility => javaNote.Length > 0 && javaFix is not null ? Visibility.Visible : Visibility.Collapsed;
    public string LookupText { get => lookupText; set => Set(ref lookupText, value); }
    public bool MachineUnlocked => unlocked;
    public Visibility MachineLockedVisibility => unlocked ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MachineUnlockedVisibility => unlocked ? Visibility.Visible : Visibility.Collapsed;
    public string MachineCountText => L.Plural("paths.folders", MachineFolders.Count);
    public string MachineFixLabel => L.Plural("paths.remove_broken_entries", machineFixable);
    public Visibility MachineFixVisibility => unlocked && machineFixable > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MachineUndoText { get => machineUndoText; private set { Set(ref machineUndoText, value); Changed(nameof(MachineUndoVisibility)); } }
    public Visibility MachineUndoVisibility => unlocked && machineUndoText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanChange), nameof(ScanOverlay), nameof(Loaded), nameof(ToolsIntro), nameof(MachineUnlocked), nameof(MachineLockedVisibility), nameof(MachineUnlockedVisibility), nameof(MachineFixVisibility), nameof(MachineUndoVisibility) }) Changed(name);
    }

    // Expected failures are explained by their message; anything else keeps its stack for the log.
    private static string Detail(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : ex.ToString();

    public async Task RefreshAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        var current = ++generation;
        NeedsRefresh = false;
        busy = true; scanning = true; Notify();
        try
        {
            // Everything that touches the disk or the registry happens here, so the window only has to build rows afterwards.
            var names = CommandResolver.Common.Concat(custom).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var (state, lookups, notes, fix, tools, backup, machineBackup, versions) = await Task.Run(() =>
            {
                var s = doctor.Load();
                var found = names.Select(n => resolver.Find(n, s, setup.InstalledFolders(n))).ToList();
                // Copies outside PATH are never started to ask their version (the folders they sit in are ones any account may create); the file says it.
                var unlistedVersions = found.SelectMany(x => x.NotInPath).ToDictionary(x => x.File, x => ProgramFile.ProductVersion(x.File), StringComparer.OrdinalIgnoreCase);
                var javaLookup = found.First(x => x.Command == "java");
                var java = PathAdvice.JavaHome(doctor.Variable("JAVA_HOME"), javaLookup, Directory.Exists);
                var fix = java.Count > 0 ? PathAdvice.JavaHomeFix(javaLookup, File.Exists) : null;
                return (s, found, java, fix, setup.Find(s, n => resolver.Find(n, s)), doctor.LastBackup, machineDoctor.LastBackup, unlistedVersions);
            }, lifetime.Token);
            if (current != generation) return;
            snapshot = state;
            javaFix = fix;
            JavaNote = notes.Count == 0 ? "" : notes[0];
            SyncLock();
            machineFixable = state.Machine.Count(x => x.NeedsFixing);
            Fill(UserFolders, state.User, true); Fill(MachineFolders, state.Machine, unlocked);
            foreach (var name in new[] { nameof(MachineCountText), nameof(MachineFixLabel), nameof(MachineFixVisibility) }) Changed(name);

            Tools.Clear();
            foreach (var tool in tools) Tools.Add(new ToolRow(tool));
            foreach (var name in new[] { nameof(ReadyCount), nameof(AddAllVisibility), nameof(AddAllLabel), nameof(ToolsTabTitle), nameof(ToolsTabCount), nameof(ToolsTabCountVisibility), nameof(ToolsIntro) }) Changed(name);

            Commands.Clear();
            var missing = new List<string>();
            var all = new List<CandidateRow>();
            foreach (var lookup in lookups)
            {
                if (lookup.Winner is null)
                {
                    // Names the person typed themselves always get an answer; the built-in list stays quiet about tools that are not installed.
                    if (custom.Contains(lookup.Command, StringComparer.OrdinalIgnoreCase)) Commands.Add(new CommandRow(lookup, [], false, Remember));
                    else missing.Add(lookup.Command);
                    continue;
                }
                var winnerMovable = lookup.Winner.Scope == PathScope.User;
                var rows = lookup.Candidates.Take(6).Select((c, i) => new CandidateRow(c, i == 0, winnerMovable && c.Scope == PathScope.User, c.Scope == PathScope.User && c.Index < state.User.Count ? state.User[c.Index] : null)).ToList();
                all.AddRange(rows);
                // Installed but not in PATH, so Windows cannot see them. They can still be made the one that runs, which adds their folder.
                rows.AddRange(lookup.NotInPath.Take(4).Select(c => new CandidateRow(c, false, winnerMovable, null,
                    versions.GetValueOrDefault(c.File) is { Length: > 0 } v ? L.Get("paths.version") + v + L.Get("paths.not_started_because_it_is_not_in_path") : L.Get("paths.version_unknown_not_started_because_it_is"))));
                Commands.Add(new CommandRow(lookup, rows, opened.Contains(lookup.Command), Remember));
            }
            MissingCommands = missing.Count == 0 ? "" : L.Get("paths.not_installed_or_not_in_path") + string.Join(", ", missing) + L.Get("paths.the_add_tools_tab_can_fix_this_when_they");

            Advise(state, notes);
            UndoText = backup is null ? "" : L.Get("paths.undo") + backup.Why;
            MachineUndoText = machineBackup is null ? "" : L.Get("paths.undo") + machineBackup.Why;
            loaded = true; busy = false; scanning = false; Notify();

            await ProbeAsync(all, state, notes, current);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Toast("read-failed", ToastKind.Warning, L.Get("paths.path_doctor_could_not_read_your_path"), ex.Message, L.Get("common.try_again"), () => RefreshAsync());
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Path Doctor could not read PATH", ex.Message);
        }
        finally { if (current == generation) { busy = false; scanning = false; Notify(); } }
    }

    private void Remember(string name, bool open) { if (open) opened.Add(name); else opened.Remove(name); }

    private static void Fill(ObservableCollection<PathRow> target, IReadOnlyList<PathEntry> entries, bool editable)
    {
        target.Clear();
        foreach (var entry in entries) target.Add(new PathRow(entry, entries.Count, editable));
    }

    /// <summary>The helper leaves on its own after sitting idle; when it has, editing is locked again.</summary>
    private void SyncLock() { if (unlocked && !session.IsOpen) unlocked = false; }

    private PathDoctor For(PathRow row) => row.Entry.Scope == PathScope.Machine ? machineDoctor : doctor;
    private Func<Task>? UndoFor(PathRow row) => row.Entry.Scope == PathScope.Machine ? MachineUndoAsync : null;

    private async Task ProbeAsync(List<CandidateRow> rows, PathSnapshot state, IReadOnlyList<string> notes, long current)
    {
        using var gate = new SemaphoreSlim(6);
        // Started on the thread pool: launching a program is slow, and the first few launches would otherwise run on the UI thread.
        await Task.Run(() => Task.WhenAll(rows.Select(async row =>
        {
            await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                var command = Path.GetFileNameWithoutExtension(row.File);
                var result = await CommandProbe.RunAsync(command, row.File, lifetime.Token, alias: row.Candidate.Alias).ConfigureAwait(false);
                post(() => { if (current == generation) row.Report(result); });
            }
            catch (OperationCanceledException) { }
            finally { gate.Release(); }
        })), lifetime.Token).ConfigureAwait(true);
        if (current == generation && !lifetime.IsCancellationRequested) Advise(state, notes);
    }

    /// <summary>Tells the person about what is worth fixing, once each, and takes back a warning that no longer applies.</summary>
    private void Advise(PathSnapshot state, IReadOnlyList<string> notes)
    {
        var advice = new List<(string Key, string Title, string Detail, string Action, Func<Task>? Run)>();

        var broken = state.User.Where(x => x.NeedsFixing).ToList();
        if (broken.Count > 0)
        {
            var missing = broken.Count(x => x.Missing);
            var repeated = broken.Count - missing;
            var parts = new List<string>();
            if (missing > 0) parts.Add(L.Plural("paths.no_longer_exist", missing));
            if (repeated > 0) parts.Add(L.Plural("paths.are_listed_twice", repeated));
            advice.Add(("fix:" + string.Join('|', broken.Select(x => x.Raw)),
                L.Plural("paths.path_folders_need_fixing", broken.Count),
                string.Join(", ", parts) + L.Get("paths.removing_them_is_safe"),
                broken.Count == 1 ? L.Get("paths.fix_it") : L.Format("paths.fix_all", ("count", broken.Count)), FixAllAsync));
        }

        var stubs = Commands.Where(x => x.Winner is { Stub: true }).Select(x => x.Name).ToList();
        if (stubs.Count > 0)
            advice.Add(("store:" + string.Join('|', stubs),
                L.Format("paths.typing_opens_the_store", ("names", string.Join(L.Get("paths.or"), stubs))),
                L.Get("paths.a_store_shortcut_comes_before_the_real"),
                L.Get("paths.open_settings"), () => { openAliasSettings(); return Task.CompletedTask; }));

        foreach (var note in notes)
            advice.Add(("java:" + note, L.Get("paths.java_is_set_up_two_different_ways"), note, javaFix is null ? "" : L.Get("paths.use_the_java_that_runs"), javaFix is null ? null : FixJavaHomeAsync));

        toasts.RemoveWhere(key => IsAdvice(key) && advice.All(a => a.Key != key));
        foreach (var item in advice)
            if (told.Add(item.Key)) Toast(item.Key, ToastKind.Warning, item.Title, item.Detail, item.Action, item.Run);
    }

    private static bool IsAdvice(string key) => key.StartsWith("fix:") || key.StartsWith("store:") || key.StartsWith("java:");

    private void Toast(string key, ToastKind kind, string title, string detail = "", string action = "", Func<Task>? run = null) =>
        // Things the person still has to deal with stay until dismissed; confirmations and one-off errors fade.
        toasts.Show(key, kind, title, detail, action, run, IsAdvice(key) || key == "read-failed" ? 0 : -1);

    public async Task CheckAgainAsync()
    {
        told.Clear();
        toasts.RemoveWhere(IsAdvice);
        await RefreshAsync();
    }

    public async Task FixAllAsync() => await ApplyAsync(() => doctor.FixProblems());

    /// <summary>Points JAVA_HOME at the Java a terminal already runs, so build tools and terminals agree.</summary>
    public async Task FixJavaHomeAsync()
    {
        if (javaFix is not { } home) return;
        var before = doctor.UserVariable("JAVA_HOME");
        await ApplyAsync(() => doctor.SetVariable("JAVA_HOME", home), undo: () => ApplyAsync(() => doctor.RestoreVariable("JAVA_HOME", before), offerUndo: false));
    }
    public async Task RemoveAsync(PathRow row) => await ApplyAsync(() => For(row).Remove(row.Entry), undo: UndoFor(row));
    public async Task MoveAsync(PathRow row, int delta) => await ApplyAsync(() => For(row).Move(row.Entry, row.Entry.Index + delta), undo: UndoFor(row));
    /// <summary>Makes this copy the one a terminal runs. Its folder is added first when it is not in PATH yet, and its companion folder (a Python's Scripts) goes with it so python and pip stay on the same version.</summary>
    public async Task MakeFirstAsync(CandidateRow row)
    {
        if (Path.GetDirectoryName(row.File) is not { Length: > 0 } folder) return;
        await ApplyAsync(() => doctor.UseFirst(folder, PathSetup.Companions(folder, Directory.Exists)));
    }
    public async Task AddToolAsync(ToolRow row) => await ApplyAsync(() => doctor.AddMany(WithCompanions([row.Folder])));
    public async Task AddAllToolsAsync()
    {
        var folders = Tools.Where(x => x.Setup.State == ToolState.NotInPath).Select(x => x.Folder).ToList();
        await ApplyAsync(() => doctor.AddMany(WithCompanions(folders)));
    }

    private static List<string> WithCompanions(IEnumerable<string> folders) => folders.SelectMany(x => new[] { x }.Concat(PathSetup.Companions(x, Directory.Exists))).ToList();

    /// <summary>
    /// True when something that can change which programs exist (a package install, update or removal) finished since the page last read PATH.
    /// The page is read again the next time it is opened, or at once when it is the page on screen.
    /// </summary>
    public bool NeedsRefresh { get; private set; }

    /// <param name="visible">Path Doctor is the page the person is looking at, so it is read now rather than on the next visit.</param>
    public Task PackagesChangedAsync(bool visible)
    {
        if (!loaded) return Task.CompletedTask;
        if (!visible || busy) { NeedsRefresh = true; return Task.CompletedTask; }
        NeedsRefresh = false;
        return RefreshAsync();
    }
    public async Task UndoAsync() => await ApplyAsync(() => doctor.Undo(), offerUndo: false);
    public void OpenSettings() => openAliasSettings();

    /// <summary>Asks Windows for administrator permission once, then shows the edit buttons on the Windows-wide folders.</summary>
    public async Task UnlockMachineAsync()
    {
        if (busy || unlocked || lifetime.IsCancellationRequested) return;
        busy = true; Notify();
        try
        {
            await session.OpenAsync(lifetime.Token);
            unlocked = true;
            log.Write(ActivityLevel.Info, ActivityArea.App, "Path Doctor unlocked Windows-wide PATH editing", "Administrator permission was granted.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { Toast("unlock", ToastKind.Info, L.Get("paths.administrator_permission_was_declined"), L.Get("paths.the_windows_wide_folders_stay_read_only")); }
        catch (Exception ex)
        {
            // The helper may be missing, blocked by a policy or gone before it connected; whatever it was, the page stays usable and says so.
            Toast("unlock", ToastKind.Warning, L.Get("paths.could_not_unlock_editing"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Path Doctor could not get administrator permission", Detail(ex));
        }
        finally
        {
            busy = false;
            if (snapshot is not null) Fill(MachineFolders, snapshot.Machine, unlocked);
            Notify();
        }
    }

    public void LockMachine()
    {
        session.Close();
        unlocked = false;
        if (snapshot is not null) Fill(MachineFolders, snapshot.Machine, false);
        Notify();
    }

    public async Task MachineFixAsync() => await ApplyAsync(() => machineDoctor.FixProblems(), undo: MachineUndoAsync);
    public async Task MachineUndoAsync() => await ApplyAsync(() => machineDoctor.Undo(), offerUndo: false);

    public async Task AddMachineFolderAsync()
    {
        var folder = await chooseFolder(snapshot ?? await Task.Run(doctor.Load));
        if (!string.IsNullOrWhiteSpace(folder)) await ApplyAsync(() => machineDoctor.Add(folder), undo: MachineUndoAsync);
    }

    public async Task AddFolderAsync()
    {
        var folder = await chooseFolder(snapshot ?? await Task.Run(doctor.Load));
        if (!string.IsNullOrWhiteSpace(folder)) await ApplyAsync(() => doctor.Add(folder));
    }

    /// <param name="typed">What the box holds right now, when the caller has it: a binding may not have pushed the latest keystrokes yet.</param>
    public async Task LookUpAsync(string? typed = null)
    {
        var name = (typed ?? LookupText).Trim();
        if (name.Length == 0 || name.Any(c => Path.GetInvalidFileNameChars().Contains(c))) return;
        if (!custom.Contains(name, StringComparer.OrdinalIgnoreCase)) custom.Add(name);
        LookupText = "";
        await RefreshAsync();
    }

    private async Task ApplyAsync(Func<PathChange> change, bool offerUndo = true, Func<Task>? undo = null)
    {
        if (busy || lifetime.IsCancellationRequested) return;
        busy = true; Notify();
        PathChange result;
        try { result = await Task.Run(change); }
        catch (Exception ex)
        {
            // Whatever stopped the write (the registry, the helper, a policy), the page is told and stays usable.
            result = new(false, L.Get("paths.windows_would_not_let_this_change_be") + ex.Message);
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Path Doctor change failed", Detail(ex));
        }
        finally { busy = false; }
        if (!result.Changed) Toast("result", ToastKind.Warning, ToastCenter.Flat(result.Message));
        else if (offerUndo) Toast("result", ToastKind.Success, result.Message, L.Get("paths.open_a_new_terminal_to_see_it_windows"), L.Get("common.undo"), undo ?? UndoAsync);
        else Toast("result", ToastKind.Success, result.Message);
        if (result.Changed) log.Write(ActivityLevel.Success, ActivityArea.App, "Path Doctor changed your PATH", result.Message);
        Notify();
        if (lifetime.IsCancellationRequested) return;
        await RefreshAsync();
    }

    public void Dispose() { lifetime.Cancel(); session.Close(); }
}
