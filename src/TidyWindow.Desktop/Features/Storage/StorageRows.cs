using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum StorageTab { SpaceMap, VirtualDisks, Duplicates, Undo }
public enum SpaceList { Folders, Files }
/// <summary>What the right-click menu of a tile can ask for.</summary>
public enum TreemapCommand { Open, CopyPath, FindDuplicates }

public sealed class DriveRow(DriveSummary drive) : ObservableState
{
    private bool selected;
    public DriveSummary Drive { get; } = drive;
    public string Root => Drive.Root;
    public string Title => Drive.Label.Length > 0 ? $"{Drive.Root.TrimEnd('\\')}  {Drive.Label}" : Drive.Root.TrimEnd('\\');
    public string UsageText => Drive.IsReady ? L.Format("storage.of_used", ("size", StorageText.Size(Drive.UsedBytes)), ("size2", StorageText.Size(Drive.TotalBytes))) : L.Get("storage.not_ready");
    public string FreeText => Drive.IsReady ? L.Format("storage.free", ("size", StorageText.Size(Drive.FreeBytes))) : "";
    public double Percent => Drive.UsedPercent;
    public bool IsWarn => Drive.UsedPercent >= 90;
    /// <summary>NTFS drives are sized from their file table in seconds, with permission; the rest are read folder by folder.</summary>
    public string Hint => Drive.IsNtfs ? L.Get("storage.ntfs_fast_scan") : Drive.FileSystem.Length > 0 ? Drive.FileSystem : "";
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) Changed(nameof(SelectedVisibility)); } }
    public Visibility SelectedVisibility => selected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => L.Format("storage.scan_this_drive", ("title", Title), ("usageText", UsageText));
}

/// <summary>A folder the person added to the root page, shown beside the drives: a click reads it, and the small cross takes it off the page again (the folder itself is never touched).</summary>
public sealed class SpaceFolderRow(string path) : ObservableState
{
    private bool selected;
    private string? summary;
    public string Path { get; } = path;
    public string Title { get { var name = System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')); return name.Length > 0 ? name : Path; } }
    /// <summary>Where the folder lives, shortened in the middle; the card's tooltip has the whole path.</summary>
    public string Subtitle => PathText.Compact(Path, 34);
    /// <summary>What was found the last time it was read, or a plain label until it has been.</summary>
    public string SummaryText => summary ?? L.Get("storage.custom_folder");
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) Changed(nameof(SelectedVisibility)); } }
    public Visibility SelectedVisibility => selected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => L.Format("storage.scan_this_folder", ("title", Title), ("summaryText", SummaryText));
    public string RemoveName => L.Format("storage.remove", ("title", Title));

    /// <summary>Remembers what a finished read of the folder found, so the card says it.</summary>
    public void SetScan(long bytes, long files)
    {
        summary = $"{StorageText.Size(bytes)} · {L.Plural("storage.file_count", files, ("count", files.ToString("N0", L.Culture)))}";
        Changed(nameof(SummaryText)); Changed(nameof(AutomationName));
    }
}

public sealed record CrumbItem(string Name, int NodeId, bool IsLast)
{
    public Visibility SeparatorVisibility => IsLast ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>One line of the ranked list under the map: a folder or a big file, its size, and a bar for its part of the folder being looked at.</summary>
public sealed class SpaceRow(SpaceNode node, FileCategory category, long folderBytes, long largest)
{
    public SpaceNode Node { get; } = node;
    public int NodeId => Node.Id;
    public bool IsFolder => !Node.IsFile;
    public string Name => Node.Name;
    public string Icon => IsFolder ? "Folder" : StorageIconPaths.ForCategory(category);
    public string SizeText => StorageText.Size(Node.AllocatedBytes);
    public string ShareText
    {
        get
        {
            if (folderBytes <= 0) return "";
            var share = Node.AllocatedBytes * 100d / folderBytes;
            return share < 0.1 ? "<0.1%" : $"{share:0.#}%";
        }
    }
    /// <summary>The bar is drawn against the biggest line, so the shape of the list reads at a glance even when one folder is most of the space.</summary>
    public double BarPercent => largest <= 0 ? 0 : Node.AllocatedBytes * 100d / largest;
    public string Detail => IsFolder ? L.Plural("storage.file_count", Node.FileCount, ("count", Node.FileCount.ToString("N0", L.Culture))) : Node.Modified is { } when ? L.Format("storage.changed", ("when", when.ToString("d MMM yyyy", L.Culture))) : "";
    public string AutomationName => $"{Name}, {SizeText}";
    public Visibility OpenVisibility => IsFolder ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>A line standing for everything in a folder that is too small to list.</summary>
public sealed class SmallItemsRow(long bytes, long folderBytes)
{
    public string SizeText => StorageText.Size(bytes);
    public string ShareText => folderBytes <= 0 ? "" : $"{bytes * 100d / folderBytes:0.#}%";
}

/// <summary>
/// What the map shows for one folder, all in one piece so the control lays it out once: the tiles, what is left over, which folder it is and which way the page moved to get there
/// (+1 into a folder, -1 back up, 0 for a new map).
/// </summary>
public sealed record TreemapSnapshot(int FolderId, IReadOnlyList<TreemapItem> Items, long RemainderBytes, int Direction);

/// <summary>One kind of file in the colour key. Its swatch is the colour the map's tiles of that kind really have, so it follows the theme when the theme changes.</summary>
public sealed class CategoryRow : ObservableState
{
    private readonly long bytes, total;
    private ThemeColor color, border;

    internal CategoryRow(FileCategory category, long bytes, long total, AppTheme? theme = null)
    {
        Category = category; this.bytes = bytes; this.total = total;
        (color, border) = TreemapPalette.SwatchOf(category, theme ?? ThemeCatalog.DefaultDark);
    }

    /// <summary>The colour of the key's swatch: the exact resting tile fill this kind wears under the theme in use.</summary>
    internal ThemeColor SwatchColor => color;

    /// <summary>The key's swatch fill as a brush, made when the page asks for it.</summary>
    public Brush Swatch => BrushCache.Of(color);

    /// <summary>The key's swatch hairline border, matching the tile's own edge.</summary>
    public Brush SwatchBorder => BrushCache.Of(border);

    internal void UpdateTheme(AppTheme theme)
    {
        (color, border) = TreemapPalette.SwatchOf(Category, theme);
        Changed(nameof(Swatch));
        Changed(nameof(SwatchBorder));
    }

    public FileCategory Category { get; }
    public string Label => StorageCategories.Label(Category);
    public string SizeText => StorageText.Size(bytes);
    public double Percent => total <= 0 ? 0 : bytes * 100d / total;
    public string ShareText => total <= 0 ? "" : Percent < 0.1 ? "<0.1%" : $"{Percent:0.#}%";
}

public sealed class LargeFileRow(LargestFileItem item)
{
    public LargestFileItem Item { get; } = item;
    public string Name => Item.Name;
    public string Folder => Item.Folder;
    public string Icon => StorageIconPaths.ForCategory(Item.Category);
    public string SizeText => StorageText.Size(Item.AllocatedBytes);
    public string DateText => Item.Modified.ToLocalTime().ToString("d MMM yyyy");
    public string AutomationName => L.Format("storage.in", ("name", Name), ("sizeText", SizeText), ("folder", Folder));
}

/// <summary>One line of a disk's details: a label, a value, and whether the value is a path or a name (set in monospace). Same shape as the Startup page's facts, for <c>FactList</c>.</summary>
public sealed record DiskFact(string Label, string Value, bool Mono)
{
    public Visibility PlainVisibility => Mono ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InlineVisibility => Mono ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Nothing about a disk is a multi-line value, so the recessed code well is never used.</summary>
    public Visibility BlockVisibility => Visibility.Collapsed;
}

/// <summary>
/// One virtual disk as a list row. The line says what it is (an icon and two short lines), whether it needs a look (a quiet cue), how much it takes and whether that could shrink, and
/// has the three things to do with it. Everything else (the path, the sizes, what is inside) opens underneath as facts.
/// </summary>
/// <param name="canMutate">Whether a disk may be compacted or deleted right now: not while another disk is being worked on or looked for.</param>
public sealed class DiskRow(VhdxDisk disk, Func<bool>? canMutate = null) : ObservableState
{
    private bool expanded;
    private IReadOnlyList<DiskFact>? facts;

    public VhdxDisk Disk { get; } = disk;
    public string Name => Disk.Name;
    public string Path => Disk.Path;
    public bool IsRunning => Disk.IsRunning;
    /// <summary>The icon of the kind of disk: Docker's, Ubuntu's own mark for Ubuntu, the Linux terminal for the other distributions, and a drive for a disk added by hand.</summary>
    public string Icon => Disk.Kind switch
    {
        VhdxKind.Docker => "Docker",
        VhdxKind.Wsl when Disk.Name.StartsWith("Ubuntu", StringComparison.OrdinalIgnoreCase) => "Ubuntu",
        VhdxKind.Wsl => "Wsl",
        _ => "HardDrive"
    };
    public string KindText => Disk.Kind switch { VhdxKind.Docker => "Docker Desktop", VhdxKind.Wsl => "WSL 2", _ => L.Get("storage.virtual_disk") };
    /// <summary>The second line: what it is, and the size it may grow to. No path, which is in the details.</summary>
    public string Subtitle => Disk.VirtualBytes > 0 ? L.Format("storage.max", ("kindText", KindText), ("size", StorageText.Size(Disk.VirtualBytes))) : KindText;
    public string OnDiskText => StorageText.Size(Disk.HostOnDiskBytes);
    public string Note => Disk.Note ?? "";
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RunningVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;

    public bool HasReclaimable => Disk.EstimatedReclaimableBytes > 0;
    /// <summary>What compacting could give back, in a few characters.</summary>
    public string ReclaimBadgeText => L.Format("storage.freeable", ("size", StorageText.Size(Disk.EstimatedReclaimableBytes)));
    public Visibility ReclaimBadgeVisibility => HasReclaimable ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The bar only shows when there is something to free: the part of the file the guest uses, against the track of what could be given back.</summary>
    public Visibility BarVisibility => HasReclaimable && Disk.HostOnDiskBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
    public double UsedPercent => Disk.GuestUsedBytes is { } used && Disk.HostOnDiskBytes > 0 ? Math.Clamp(used * 100d / Disk.HostOnDiskBytes, 0, 100) : 0;
    /// <summary>What stands where the bar would be when there is nothing to free, in one quiet word.</summary>
    public string QuietText => Disk.HasGuestInfo ? L.Get("storage.compact") : Disk.IsSparse ? L.Get("storage.sparse") : L.Get("storage.on_disk_2");
    public Visibility QuietVisibility => HasReclaimable ? Visibility.Collapsed : Visibility.Visible;

    private bool CanMutate => canMutate?.Invoke() ?? true;
    public bool CanCompact => Disk.HostOnDiskBytes > 0 && !Disk.HasParent && CanMutate;
    public bool CanDelete => CanMutate;
    public string CompactTip => Disk.HasParent ? L.Get("storage.cannot_compact_a_differencing_disk") : HasReclaimable ? L.Format("storage.compact_disk_can_be_freed", ("size", StorageText.Size(Disk.EstimatedReclaimableBytes))) : L.Get("storage.compact_disk");
    public string AutomationName => L.Format("storage.on_disk_3", ("name", Name), ("onDiskText", OnDiskText));
    public string DetailsName => L.Format("storage.details_of", ("name", Name));

    /// <summary>Short target filename for the delete confirmation card, with the full path in its tooltip.</summary>
    public string FileName => System.IO.Path.GetFileName(Disk.Path) is { Length: > 0 } file ? file : Disk.Path;

    /// <summary>One-line summary for the delete confirmation dialog.</summary>
    public string DeleteSummaryText => Disk.Kind switch
    {
        VhdxKind.Wsl => L.Format("storage.unregisters_from_wsl_and_permanently", ("value", Disk.Distro ?? Name)),
        VhdxKind.Docker => L.Get("storage.deletes_this_docker_desktop_disk_along"),
        _ => L.Get("storage.detaches_and_permanently_deletes_this") + (Disk.HasParent ? L.Get("storage.its_parent_disk_is_untouched") : "")
    };

    /// <summary>Short running-state notice shown only when the instance is currently active.</summary>
    public string? DeleteRunningNotice => !IsRunning ? null
        : Disk.Kind == VhdxKind.Docker ? L.Get("storage.docker_desktop_is_running_quit_it_from")
        : L.Format("storage.running_now_will_be_stopped_first", ("name", Name));

    public bool Expanded { get => expanded; set => Set(ref expanded, value); }
    public IReadOnlyList<DiskFact> Facts => facts ??= BuildFacts();

    /// <summary>What the opened row says under the bar. The short version is the state and anything to know; the full one is every fact.</summary>
    public IReadOnlyList<DrawerLine> Lines
    {
        get
        {
            var list = new List<DrawerLine>();
            if (Disk.Kind == VhdxKind.Custom) list.Add(new("HardDrive", DrawerTone.Muted, L.Get("storage.custom_virtual_disk"), ""));
            else list.Add(new(IsRunning ? "Play" : "Power", IsRunning ? DrawerTone.Good : DrawerTone.Muted, IsRunning ? L.Get("storage.running") : L.Get("storage.stopped"), ""));
            if (Note.Length > 0) list.Add(new("Warning", DrawerTone.Warn, Note, ""));
            list.AddRange(Facts.Select(x => new DrawerLine("Info", DrawerTone.Muted, "", L.Format("drawer.label", ("label", x.Label), ("text", x.Value)))));
            return list;
        }
    }

    /// <summary>The disk file, by name; its folder shows when it is pointed at.</summary>
    public IReadOnlyList<DrawerPart> Parts => [DrawerPart.SplitPath(Disk.Path) is var (name, where) ? new("HardDrive", name, "", where, Copy: Disk.Path) : new("HardDrive", Disk.Path)];

    /// <summary>The bar needs both sizes, and only makes sense while what is used fits in what the file takes. A big file system counts space it merely set aside, which can be more.</summary>
    public Visibility SpaceVisibility => Disk.GuestUsedBytes is { } used && Disk.HostOnDiskBytes > 0 && used <= Disk.HostOnDiskBytes ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>What can be freed is the figure compacting is judged by, so the bar's end is that much and the rest counts as used.</summary>
    public double KeptPercent => Disk.HostOnDiskBytes > 0 ? Math.Clamp(100 - Disk.EstimatedReclaimableBytes * 100d / Disk.HostOnDiskBytes, 0, 100) : 0;
    public string UsedText => StorageText.Size(Disk.GuestUsedBytes ?? 0);
    public string FreeableText => StorageText.Size(Disk.EstimatedReclaimableBytes);
    public string LimitText => Disk.VirtualBytes > 0 ? L.Format("storage.can_grow_to", ("size", StorageText.Size(Disk.VirtualBytes))) : "";

    /// <summary>Tells the line to look again at whether it may be compacted or deleted, after the page started or finished something.</summary>
    public void RefreshState()
    {
        Changed(nameof(CanCompact));
        Changed(nameof(CanDelete));
    }

    private IReadOnlyList<DiskFact> BuildFacts()
    {
        var list = new List<DiskFact>
        {
            new(L.Get("storage.type"), Disk.Kind switch { VhdxKind.Docker => "Docker Desktop", VhdxKind.Wsl => L.Get("storage.wsl_2_distribution"), _ => L.Get("storage.custom_virtual_disk") }, false)
        };
        if (Disk.Distro is { Length: > 0 } distro) list.Add(new DiskFact(L.Get("storage.distribution"), distro, true));
        // A disk added by hand has no way to say whether something is running on it, so only the two kinds that do show a status.
        if (Disk.Kind != VhdxKind.Custom) list.Add(new DiskFact(L.Get("common.status"), IsRunning ? L.Get("storage.running") : L.Get("storage.stopped"), false));
        list.Add(new DiskFact(L.Get("storage.location"), Disk.Path, true));
        var sparse = Disk.IsSparse && Disk.HostApparentBytes > 0 && Disk.HostApparentBytes != Disk.HostOnDiskBytes ? L.Format("storage.sparse_logical", ("size", StorageText.Size(Disk.HostApparentBytes))) : "";
        list.Add(new DiskFact(L.Get("storage.size_on_drive"), OnDiskText + sparse, false));
        if (Disk.VirtualBytes > 0) list.Add(new DiskFact(L.Get("storage.virtual_limit"), StorageText.Size(Disk.VirtualBytes), false));
        if (Disk.GuestUsedBytes is { } used)
        {
            // A big file system counts the tables it sets aside for later as used, so on a mostly empty disk this can be more than the file holds; the words say so rather than leave the two numbers disagreeing.
            list.Add(new DiskFact(L.Get("storage.inside_disk"), used > Disk.HostOnDiskBytes ? L.Format("storage.reserved_by_ext4_sparse_on_drive_already", ("size", StorageText.Size(used)))
                : Disk.EstimatedReclaimableBytes > 0 ? L.Format("storage.used_about_can_be_freed", ("size", StorageText.Size(used)), ("size2", StorageText.Size(Disk.EstimatedReclaimableBytes))) : L.Format("storage.used_already_compact", ("size", StorageText.Size(used))), false));
            // The note is also shown on its own, since it is not what "Inside disk" says.
            if (Note.Length > 0) list.Add(new DiskFact(L.Get("storage.note"), Note, false));
        }
        // With nothing read from inside, the note is the reason why, and it stands in that place.
        else if (Note.Length > 0) list.Add(new DiskFact(L.Get("storage.inside_disk"), Note, false));
        return list;
    }
}

/// <summary>
/// One folder the duplicate search can look in. The six personal folders are drawn as icons in the scope track and are only ever switched off; a folder added by hand is a
/// small named pill with a way to take it off the list.
/// </summary>
public sealed class FolderChip(string path, string label, bool custom, Action? changed = null) : ObservableState
{
    private static readonly IReadOnlyDictionary<string, string> KnownIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Downloads"] = "Download", ["Documents"] = "FileText", ["Pictures"] = "Image", ["Videos"] = "Video", ["Music"] = "Music", ["Desktop"] = "Monitor"
    };

    private bool selected;
    public string Path { get; } = path;
    public string Label { get; } = label;
    public bool IsCustom { get; } = custom;
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) changed?.Invoke(); } }
    /// <summary>The personal folder's own icon (a tray for Downloads, a screen for Desktop...); a plain folder for one added by hand or one with a name that is not known.</summary>
    public string Icon => !IsCustom && KnownIcons.TryGetValue(Label, out var icon) ? icon : "Folder";
    /// <summary>The full path, shown on hover. The list itself only shows the folder's name.</summary>
    public string ToolTip => Path;
    public string RemoveName => L.Format("storage.remove_2", ("label", Label));
    /// <summary>Room at the right of a folder added by hand for its remove button, which sits over the row.</summary>
    public Thickness TrailingInset => IsCustom ? new Thickness(0, 0, 36, 0) : new Thickness(0);
    public Visibility DefaultVisibility => IsCustom ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CustomVisibility => IsCustom ? Visibility.Visible : Visibility.Collapsed;
}

/// <param name="groupName">What the group is called, so a copy that has another name says so.</param>
public sealed class DuplicateFileRow(DuplicateFile file, Action changed, string groupName = "") : ObservableState
{
    private bool selected;
    public DuplicateFile File { get; } = file;
    public string Path => File.Path;
    public string Folder => System.IO.Path.GetDirectoryName(File.Path) ?? "";
    public string Name => System.IO.Path.GetFileName(File.Path);
    /// <summary>The copies are told apart by where they are, so the folder comes first, shortened in the middle.</summary>
    public string Place => PathText.Compact(Folder, 64);
    /// <summary>The copy's own name, only when it is not the group's ("photo (1).jpg").</summary>
    public string OtherName => groupName.Length > 0 && !string.Equals(Name, groupName, StringComparison.OrdinalIgnoreCase) ? "   " + Name : "";
    public string DateText => File.Modified.ToLocalTime().ToString("d MMM yyyy");
    /// <summary>Ticked copies are the ones that will be moved to the undo folder. An unticked copy is a kept one.</summary>
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) { Changed(nameof(KeepVisibility)); changed(); } } }
    public Visibility KeepVisibility => selected ? Visibility.Collapsed : Visibility.Visible;
    public string AutomationName => selected ? L.Format("storage.copy_will_be_moved", ("name", Name), ("folder", Folder)) : L.Format("storage.copy_kept", ("name", Name), ("folder", Folder));
}

public sealed class DuplicateGroupRow : ObservableState
{
    private bool expanded;

    public DuplicateGroupRow(DuplicateGroup group, Action changed)
    {
        Group = group;
        Files = group.Files.Select(x => new DuplicateFileRow(x, () => { Changed(nameof(WholeGroupVisibility)); changed(); }, group.Name)).ToList();
    }

    public DuplicateGroup Group { get; }
    public IReadOnlyList<DuplicateFileRow> Files { get; }
    public string Name => Group.Name;
    /// <summary>The icon of the kind of file the copies are (a picture, a video, an archive...), the same one the Space Map's lists use.</summary>
    public string Icon => StorageIconPaths.ForCategory(StorageCategories.Classify(System.IO.Path.GetExtension(Name)));
    public string WastedText => L.Format("storage.wasted", ("size", StorageText.Size(Group.WastedBytes)));
    public string DetailText => L.Plural("storage.copies_of", Group.Files.Count, ("size", StorageText.Size(Group.Length)));
    public bool Expanded { get => expanded; set => Set(ref expanded, value); }
    /// <summary>Every copy is ticked, which would leave none. The page asks before it lets that happen.</summary>
    public bool AllSelected => Files.All(x => x.IsSelected);
    public Visibility WholeGroupVisibility => AllSelected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Name}, {WastedText}";
}

/// <summary>One label / value row in a popup. <paramref name="Warn"/> paints the value in the warning colour, for a number that needs a look.</summary>
public sealed record StatItem(string Label, string Value, bool Warn = false);

/// <summary>The label above one day of the Undo tab, with how much is under it.</summary>
public sealed record HeldDateHeader(string Label, int Count, string Size)
{
    public string Right => (L.Plural("storage.items", Count, ("count", Count.ToString("N0", L.Culture)))) + (Size.Length > 0 ? " · " + Size : "");
}

/// <summary>One file inside a held batch, shown when that batch's row is opened.</summary>
public sealed class HeldFileLine(string path, long bytes)
{
    public string Path { get; } = path;
    public long Bytes { get; } = bytes;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string Size => StorageText.Size(Bytes);
}

/// <summary>One move into the undo folder: the files it took, when, and how long they stay. A row of the Undo tab.</summary>
public sealed class HeldBatchRow : ObservableState
{
    private bool open;

    public HeldBatchRow(HeldBatch batch, bool open = false)
    {
        Batch = batch;
        this.open = open;
        Files = batch.Items.Select(x => new HeldFileLine(x.Original, x.Length)).ToList();
    }

    public HeldBatch Batch { get; }
    public string Id => Batch.Id;
    public DateTimeOffset Created => Batch.Created;
    public long Bytes => Batch.Bytes;
    public IReadOnlyList<HeldFileLine> Files { get; }

    /// <summary>The file's own name, or the first name and how many came with it.</summary>
    public string Title => Files.Count switch
    {
        0 => L.Get("storage.held_files"),
        1 => Files[0].Name,
        _ => L.Format("storage.and_more", ("name", Files[0].Name), ("count", (Files.Count - 1).ToString("N0", L.Culture)))
    };

    public string Kind => Batch.Source == DuplicateQuarantiner.LargeFileSource ? L.Get("storage.large_file") : L.Get("storage.duplicates");
    public string Icon => StorageIconPaths.ForCategory(StorageCategories.Classify(System.IO.Path.GetExtension(Files.Count > 0 ? Files[0].Name : "")));
    public string Time => Created.ToLocalTime().ToString("h:mm tt");
    public string When => Created.ToLocalTime().ToString("d MMM yyyy, h:mm tt");

    /// <summary>The folder a single file was taken from, or what a move of several files has in common, shortened to fit one quiet line.</summary>
    public string CompactLocation
    {
        get
        {
            if (Files.Count == 0) return "";
            if (Files.Count == 1) return PathText.Compact(Files[0].Folder);
            var folders = Folders;
            return folders.Count == 1 ? L.Plural("storage.files_in", Files.Count, ("count", Files.Count.ToString("N0", L.Culture)), ("compact", PathText.Compact(folders[0]))) : L.Plural("storage.files_from_folders", Files.Count, ("count", Files.Count.ToString("N0", L.Culture)), ("count2", folders.Count.ToString("N0", L.Culture)));
        }
    }

    /// <summary>The whole folder for the tip on the shortened line.</summary>
    public string FullLocationTip => Files.Count == 0 ? "" : Files.Count == 1 ? Files[0].Folder : Folders.Count == 1 ? Folders[0] : CompactLocation;

    private IReadOnlyList<string> Folders => Files.Select(x => x.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public string Size => StorageText.Size(Bytes);

    public string ExpiresText
    {
        get
        {
            var days = (int)Math.Ceiling((Created + CleanupQuarantine.Retention - DateTimeOffset.Now).TotalDays);
            return days <= 0 ? L.Get("storage.deleted_soon") : days == 1 ? L.Get("storage.deleted_tomorrow") : L.Plural("storage.deleted_in_days", days);
        }
    }

    /// <summary>How long the files are still kept, and when they were moved.</summary>
    public IReadOnlyList<DrawerLine> Lines
    {
        get
        {
            var until = Created + CleanupQuarantine.Retention;
            return
            [
                DrawerLine.Countdown(L.Format("repair.until", ("date", until.ToLocalTime().ToString("d MMM yyyy", L.Culture))), Created, until, DateTimeOffset.Now),
                new("ArrowRight", DrawerTone.Muted, L.Format("storage.time_moved", ("when", When)))
            ];
        }
    }

    /// <summary>The files, by name and size; the folder each came from shows when it is pointed at.</summary>
    public IReadOnlyList<DrawerPart> Parts => Files.Select(x => new DrawerPart(StorageIconPaths.ForCategory(StorageCategories.Classify(System.IO.Path.GetExtension(x.Name))), x.Name, "", x.Folder, x.Size, Copy: x.Path)).ToList();
    public string UndoName => L.Format("storage.undo_put_it_back_where_it_was", ("title", Title));
    public string RemoveName => L.Format("storage.delete_for_good", ("title", Title));
    public string ToggleName => open ? L.Format("storage.hide_the_files_in", ("title", Title)) : L.Format("storage.show_the_files_in", ("title", Title));
    public bool IsOpen { get => open; set { if (Set(ref open, value)) Changed(nameof(ToggleName)); } }
}
