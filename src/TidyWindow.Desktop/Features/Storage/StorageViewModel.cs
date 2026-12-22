using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Storage page: where the space went (a map of a drive or folder), what the virtual disks of WSL and Docker hold, and files that are copies of each other. Scans only read,
/// so they never block anything; compacting or deleting a disk and clearing duplicates change files, and are what <see cref="Busy"/> reports so closing the app can warn first. Everything
/// that is cleared goes to the 14-day undo folder and is listed by day on the Undo tab, and nothing is ever deleted without being asked twice.
/// </summary>
public sealed partial class StorageViewModel : ObservableState, IDisposable
{
    private readonly IStorageEngine engine;
    private readonly CleanupQuarantine undo;
    private readonly DuplicateQuarantiner quarantiner;
    private readonly ActivityLog log;
    private readonly Action<Action> post;
    private readonly ToastCenter toasts;
    private readonly Func<Task<string?>> pickFolder;
    private readonly Func<IReadOnlyList<string>, Task<string?>> pickFile;
    private readonly Func<string, string, string, Task<bool>> confirm;
    private readonly Func<DiskRow, Task<bool>>? confirmDelete;
    private readonly Action<ProcessStartInfo> start;
    private readonly CancellationTokenSource lifetime = new();
    private StorageTab tab;
    private bool opened;

    // What each tab says about itself in the status popup, by tab: how it ended, in colour, and in words.
    private readonly CleanupTone[] tones = [CleanupTone.Info, CleanupTone.Info, CleanupTone.Info, CleanupTone.Info];
    private readonly string[] titles = [L.Get("storage.space_map_2"), L.Get("storage.virtual_disks_2"), L.Get("storage.duplicates"), L.Get("common.undo")];
    private readonly string?[] statusDetails = new string?[4];
    private readonly string[] statuses = [L.Get("storage.pick_a_drive_or_a_folder_to_see_where_the"), L.Get("storage.looking_for_wsl_and_docker_disks"), L.Get("storage.pick_folders_then_find_duplicates"), L.Get("storage.files_moved_from_storage_lens_wait_here")];

    /// <param name="pickFolder">Asks the person for a folder; null when they cancel.</param>
    /// <param name="pickFile">Asks for a file of the given types; null when they cancel.</param>
    /// <param name="confirm">Asks a yes/no question: title, text, the name of the yes button.</param>
    /// <param name="startProcess">Starts a program (File Explorer). Replaceable in tests.</param>
    /// <param name="confirmDelete">Asks, in a dialog of its own, whether a disk may be deleted for good. When it is not given the plain <paramref name="confirm"/> question is used.</param>
    /// <param name="foldersFilePath">Where the folders added to the root page are kept between runs; when it is not given they last until the window closes.</param>
    public StorageViewModel(IStorageEngine engine, CleanupQuarantine undo, ActivityLog log, Action<Action> post, ToastCenter toasts, Func<Task<string?>> pickFolder,
        Func<IReadOnlyList<string>, Task<string?>> pickFile, Func<string, string, string, Task<bool>> confirm, Action<ProcessStartInfo>? startProcess = null, Func<DiskRow, Task<bool>>? confirmDelete = null, string? foldersFilePath = null)
    {
        this.foldersFilePath = foldersFilePath;
        this.engine = engine; this.undo = undo; this.log = log; this.post = post; this.toasts = toasts; this.pickFolder = pickFolder; this.pickFile = pickFile; this.confirm = confirm; this.confirmDelete = confirmDelete;
        start = startProcess ?? (info => Process.Start(info));
        quarantiner = new DuplicateQuarantiner(undo);
        foreach (var folder in DuplicateScanner.DefaultFolders()) Chips.Add(new FolderChip(folder, System.IO.Path.GetFileName(folder), custom: false, ChipChanged) { IsSelected = true });
        MinSizeNames = DuplicateOptions.MinimumSizes.Select(StorageText.Size).ToList();
        minSizeIndex = 1;
    }

    public StorageTab Tab
    {
        get => tab;
        set
        {
            if (!Set(ref tab, value)) return;
            foreach (var name in new[] { nameof(SpaceVisibility), nameof(DisksVisibility), nameof(DuplicatesVisibility), nameof(UndoVisibility), nameof(SpaceTabActive), nameof(DisksTabActive), nameof(DuplicatesTabActive), nameof(UndoTabActive) }) Changed(name);
            NotifyStatus();
            // The disks are looked for the first time they are wanted, not when the page opens. The undo list is read again so a day that has rolled over is grouped correctly.
            if (tab == StorageTab.VirtualDisks && !disksLoaded && !discovering) _ = RefreshDisksAsync();
            if (tab == StorageTab.Undo) RefreshHeld();
        }
    }
    public Visibility SpaceVisibility => tab == StorageTab.SpaceMap ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DisksVisibility => tab == StorageTab.VirtualDisks ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DuplicatesVisibility => tab == StorageTab.Duplicates ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UndoVisibility => tab == StorageTab.Undo ? Visibility.Visible : Visibility.Collapsed;
    public bool SpaceTabActive => tab == StorageTab.SpaceMap;
    public bool DisksTabActive => tab == StorageTab.VirtualDisks;
    public bool DuplicatesTabActive => tab == StorageTab.Duplicates;
    public bool UndoTabActive => tab == StorageTab.Undo;

    /// <summary>True while something that changes files is running: compacting or deleting a disk, or moving duplicates to the undo folder. Closing the app now would cut it short.</summary>
    public bool Busy => compacting || deleting || holding;
    /// <summary>True while anything is being read. Reading is harmless to stop and never holds up closing.</summary>
    public bool Reading => scanning || discovering || finding;

    // ---- Status: one quiet icon, and what it says when opened ----

    public CleanupTone StatusTone => tones[(int)tab];
    public string StatusTitle => titles[(int)tab];
    public string Status => statuses[(int)tab];
    /// <summary>What the status popup says under its title. When the stat strip already shows the numbers, this is the part of <see cref="Status"/> that is not repeated there.</summary>
    public string StatusDetail => string.IsNullOrWhiteSpace(statusDetails[(int)tab]) ? Status : statusDetails[(int)tab]!;
    public Visibility StatusInfoVisibility => StatusTone is CleanupTone.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusGoodVisibility => StatusTone is CleanupTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusWarnVisibility => StatusTone is CleanupTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public ObservableCollection<StatItem> Stats { get; } = [];
    public Visibility StatsVisibility => Stats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SetStatus(StorageTab which, CleanupTone tone, string title, string text, string? detail = null)
    {
        tones[(int)which] = tone; titles[(int)which] = title; statuses[(int)which] = text; statusDetails[(int)which] = detail;
        if (which == tab) NotifyStatus();
    }

    private void NotifyStatus()
    {
        foreach (var name in new[] { nameof(StatusTone), nameof(StatusTitle), nameof(Status), nameof(StatusDetail), nameof(StatusInfoVisibility), nameof(StatusGoodVisibility), nameof(StatusWarnVisibility) }) Changed(name);
        var stats = tab switch { StorageTab.SpaceMap => SpaceStats(), StorageTab.VirtualDisks => DiskStats(), StorageTab.Duplicates => DuplicateStats(), _ => UndoStats() };
        Stats.Clear();
        foreach (var stat in stats) Stats.Add(stat);
        Changed(nameof(StatsVisibility));
    }

    private void NotifyBusy()
    {
        foreach (var name in new[] { nameof(Busy), nameof(Reading), nameof(SpaceActionLabel), nameof(CanSpaceAction), nameof(CanPickFolder), nameof(ScanOverlay), nameof(RefreshDisksLabel), nameof(CanRefreshDisks), nameof(CanAddDisk),
            nameof(CompactingVisibility), nameof(DiskActivityVisibility), nameof(DiskOverlay), nameof(DuplicateActionLabel), nameof(CanDuplicateAction), nameof(CanChangeDuplicateOptions), nameof(DuplicateOverlay), nameof(QuarantineLabel), nameof(CanQuarantine),
            nameof(CanEmptyHeld), nameof(CanChangeHeld) }) Changed(name);
        NotifyStatus();
    }

    // ---- The page opening ----

    /// <summary>The page was opened: the drives are read again (cheap), and the disks the first time their tab is open.</summary>
    public void Open()
    {
        RefreshDrives();
        LoadAddedFolders();
        RefreshHeld();
        if (!opened) { opened = true; NotifyStatus(); }
        if (tab == StorageTab.VirtualDisks && !disksLoaded && !discovering) _ = RefreshDisksAsync();
    }

    // ---- Helpers shared by the tabs ----

    private sealed class Reporter<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }

    /// <summary>Opens a folder in File Explorer, or File Explorer with a file selected.</summary>
    public void Reveal(string path, bool isFile)
    {
        if (isFile ? !File.Exists(path) : !Directory.Exists(path)) { toasts.Show("storage-open", ToastKind.Info, isFile ? L.Get("storage.this_file_is_not_there_any_more") : L.Get("storage.this_folder_is_not_there_any_more"), path); return; }
        try { start(new ProcessStartInfo("explorer.exe", isFile ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { toasts.Show("storage-open", ToastKind.Warning, L.Get("storage.could_not_open_explorer"), ToastCenter.Flat(LocalizableText.Describe(ex))); }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        scanWork?.Cancel(); scanWork?.Dispose(); scanWork = null;
        findWork?.Cancel(); findWork?.Dispose(); findWork = null;
        discoverWork?.Cancel(); discoverWork?.Dispose(); discoverWork = null;
    }
}
