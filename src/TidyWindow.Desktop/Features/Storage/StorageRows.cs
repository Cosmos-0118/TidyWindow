using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum StorageTab { SpaceMap, VirtualDisks, Duplicates }
public enum SpaceList { Folders, Files }
/// <summary>What the right-click menu of a tile can ask for.</summary>
public enum TreemapCommand { Open, CopyPath, FindDuplicates }

public sealed class DriveRow(DriveSummary drive) : ObservableState
{
    private bool selected;
    public DriveSummary Drive { get; } = drive;
    public string Root => Drive.Root;
    public string Title => Drive.Label.Length > 0 ? $"{Drive.Root.TrimEnd('\\')}  {Drive.Label}" : Drive.Root.TrimEnd('\\');
    public string UsageText => Drive.IsReady ? $"{StorageText.Size(Drive.UsedBytes)} of {StorageText.Size(Drive.TotalBytes)} used" : "Not ready";
    public string FreeText => Drive.IsReady ? $"{StorageText.Size(Drive.FreeBytes)} free" : "";
    public double Percent => Drive.UsedPercent;
    public bool IsWarn => Drive.UsedPercent >= 90;
    /// <summary>NTFS drives are sized from their file table in seconds, with permission; the rest are read folder by folder.</summary>
    public string Hint => Drive.IsNtfs ? "NTFS · fast scan" : Drive.FileSystem.Length > 0 ? Drive.FileSystem : "";
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) Changed(nameof(SelectedVisibility)); } }
    public Visibility SelectedVisibility => selected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Title}, {UsageText}. Scan this drive";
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
    public string Detail => IsFolder ? $"{Node.FileCount:N0} {(Node.FileCount == 1 ? "file" : "files")}" : Node.Modified is { } when ? $"Changed {when:d MMM yyyy}" : "";
    public string AutomationName => $"{Name}, {SizeText}";
    public Visibility OpenVisibility => IsFolder ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>A line standing for everything in a folder that is too small to list.</summary>
public sealed class SmallItemsRow(long bytes, long folderBytes)
{
    public string SizeText => StorageText.Size(bytes);
    public string ShareText => folderBytes <= 0 ? "" : $"{bytes * 100d / folderBytes:0.#}%";
}

/// <summary>The colour family a kind of file is drawn in, on the map's tiles and in its key. The palette is the theme's few status colours, so several kinds share one.</summary>
public static class StorageTone
{
    public static CleanupTone Of(FileCategory category) => category switch
    {
        FileCategory.Video => CleanupTone.Violet, FileCategory.Archive or FileCategory.DiskImage => CleanupTone.Warn, FileCategory.App or FileCategory.Code => CleanupTone.Primary,
        FileCategory.Audio or FileCategory.Image => CleanupTone.Good, FileCategory.Document => CleanupTone.Info, _ => CleanupTone.Muted
    };
}

public sealed class CategoryRow(FileCategory category, long bytes, long total)
{
    private Visibility Dot(CleanupTone tone) => StorageTone.Of(Category) == tone ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PrimaryDot => Dot(CleanupTone.Primary);
    public Visibility GoodDot => Dot(CleanupTone.Good);
    public Visibility WarnDot => Dot(CleanupTone.Warn);
    public Visibility InfoDot => Dot(CleanupTone.Info);
    public Visibility VioletDot => Dot(CleanupTone.Violet);
    public Visibility MutedDot => Dot(CleanupTone.Muted);
    public FileCategory Category { get; } = category;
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
    public string AutomationName => $"{Name}, {SizeText}, in {Folder}";
}

public sealed class DiskRow(VhdxDisk disk) : ObservableState
{
    public VhdxDisk Disk { get; } = disk;
    public string Name => Disk.Name;
    public string Path => Disk.Path;
    public bool IsRunning => Disk.IsRunning;
    public string Icon => Disk.Kind switch { VhdxKind.Docker => "Box", VhdxKind.Wsl => "Terminal", _ => "HardDrive" };
    public string KindText => Disk.Kind switch { VhdxKind.Docker => "Docker Desktop", VhdxKind.Wsl => "WSL 2", _ => "Virtual disk" };
    public string OnDiskText => StorageText.Size(Disk.HostOnDiskBytes);
    public string VirtualText => Disk.VirtualBytes > 0 ? $"Up to {StorageText.Size(Disk.VirtualBytes)}" : "";
    /// <summary>A big file system counts the tables it sets aside for later as used, so on a mostly empty disk this can be more than the file holds; the words say so rather than leave the two numbers disagreeing.</summary>
    public string UsedText => Disk.GuestUsedBytes is not { } used ? "Inside: unknown"
        : used > Disk.HostOnDiskBytes ? $"{StorageText.Size(used)} counted as used inside, with space set aside" : $"{StorageText.Size(used)} used inside";
    public string ReclaimText => Disk.HasGuestInfo ? (Disk.EstimatedReclaimableBytes > 0 ? $"About {StorageText.Size(Disk.EstimatedReclaimableBytes)} can be freed" : "Nothing much to free") : "";
    public string Note => Disk.Note ?? "";
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RunningVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VirtualVisibility => VirtualText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => Disk.HasGuestInfo && Disk.HostOnDiskBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The bar is the file on the drive: the part the guest really uses, then what could be given back.</summary>
    public double UsedPercent => Disk.GuestUsedBytes is { } used && Disk.HostOnDiskBytes > 0 ? Math.Clamp(used * 100d / Disk.HostOnDiskBytes, 0, 100) : 0;
    public bool CanCompact => Disk.HostOnDiskBytes > 0 && !Disk.HasParent;
    public string AutomationName => $"{Name}, {OnDiskText} on disk";
}

public sealed class FolderChip(string path, string label, bool custom, Action? changed = null) : ObservableState
{
    private bool selected;
    public string Path { get; } = path;
    public string Label { get; } = label;
    public bool IsCustom { get; } = custom;
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) changed?.Invoke(); } }
}

public sealed class DuplicateFileRow(DuplicateFile file, Action changed) : ObservableState
{
    private bool selected;
    public DuplicateFile File { get; } = file;
    public string Path => File.Path;
    public string Folder => System.IO.Path.GetDirectoryName(File.Path) ?? "";
    public string Name => System.IO.Path.GetFileName(File.Path);
    public string DateText => File.Modified.ToLocalTime().ToString("d MMM yyyy");
    /// <summary>Ticked copies are the ones that will be moved to the undo folder. An unticked copy is a kept one.</summary>
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) { Changed(nameof(KeepVisibility)); changed(); } } }
    public Visibility KeepVisibility => selected ? Visibility.Collapsed : Visibility.Visible;
    public string AutomationName => $"{Name} in {Folder}, {(selected ? "will be moved to the undo folder" : "kept")}";
}

public sealed class DuplicateGroupRow : ObservableState
{
    private bool expanded;

    public DuplicateGroupRow(DuplicateGroup group, Action changed)
    {
        Group = group;
        Files = group.Files.Select(x => new DuplicateFileRow(x, () => { Changed(nameof(WholeGroupVisibility)); changed(); })).ToList();
    }

    public DuplicateGroup Group { get; }
    public IReadOnlyList<DuplicateFileRow> Files { get; }
    public string Name => Group.Name;
    public string WastedText => $"{StorageText.Size(Group.WastedBytes)} wasted";
    public string DetailText => $"{Group.Files.Count} copies of {StorageText.Size(Group.Length)}";
    public bool Expanded { get => expanded; set => Set(ref expanded, value); }
    /// <summary>Every copy is ticked, which would leave none. The page asks before it lets that happen.</summary>
    public bool AllSelected => Files.All(x => x.IsSelected);
    public Visibility WholeGroupVisibility => AllSelected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Name}, {WastedText}";
}

public sealed record StatItem(string Label, string Value);
