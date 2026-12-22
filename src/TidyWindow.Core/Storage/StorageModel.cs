using System.Collections.Frozen;

namespace TidyWindow.Next.Core;

/// <summary>A drive as the Space Map shows it. A drive that is not ready (an empty card reader) is listed but never scanned.</summary>
public sealed record DriveSummary(string Root, string Label, string FileSystem, long TotalBytes, long FreeBytes, bool IsReady)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public bool IsNtfs => string.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
    /// <summary>The share of the drive that is in use, 0 to 100.</summary>
    public double UsedPercent => TotalBytes <= 0 ? 0 : Math.Clamp(UsedBytes * 100d / TotalBytes, 0, 100);
}

public static class StorageDrives
{
    /// <summary>The fixed drives, in letter order. A drive that cannot be read is skipped rather than stopping the page.</summary>
    public static IReadOnlyList<DriveSummary> Fixed()
    {
        var drives = new List<DriveSummary>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed) continue;
                try { drives.Add(new DriveSummary(drive.RootDirectory.FullName, drive.IsReady ? drive.VolumeLabel : "", drive.IsReady ? drive.DriveFormat : "", drive.IsReady ? drive.TotalSize : 0, drive.IsReady ? drive.AvailableFreeSpace : 0, drive.IsReady)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return drives;
    }
}

/// <summary>What a file mostly is, by its extension. Drives the colour of a treemap tile and the category bars; it never decides what may be deleted.</summary>
public enum FileCategory { Video, Archive, DiskImage, App, Audio, Image, Code, Document, System, Other }

public static class StorageCategories
{
    private static readonly FrozenDictionary<string, FileCategory> ByExtension = Build();

    /// <summary>The category of an extension, with or without its dot, in any case. An unknown or empty extension is <see cref="FileCategory.Other"/>.</summary>
    public static FileCategory Classify(ReadOnlySpan<char> extension)
    {
        extension = extension.TrimStart('.');
        if (extension.IsEmpty || extension.Length > 12) return FileCategory.Other;
        var lookup = ByExtension.GetAlternateLookup<ReadOnlySpan<char>>();
        return lookup.TryGetValue(extension, out var category) ? category : FileCategory.Other;
    }

    public static FileCategory Classify(string extension) => Classify(extension.AsSpan());

    public static string Label(FileCategory category) => category switch
    {
        FileCategory.Video => L.Get("storage.category.video"), FileCategory.Archive => L.Get("storage.category.archives"), FileCategory.DiskImage => L.Get("storage.category.disk_images"), FileCategory.App => L.Get("storage.category.apps"),
        FileCategory.Audio => L.Get("storage.category.audio"), FileCategory.Image => L.Get("storage.category.images"), FileCategory.Code => L.Get("storage.category.code"), FileCategory.Document => L.Get("storage.category.documents"),
        FileCategory.System => L.Get("storage.category.system"), _ => L.Get("storage.category.other")
    };

    private static FrozenDictionary<string, FileCategory> Build()
    {
        var map = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(FileCategory category, string list) { foreach (var extension in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) map[extension] = category; }
        // Build output and caches (rlib, pdb, pch, node, pack...) count as what they belong to, so a project folder reads as code and not as an unknown grey.
        Add(FileCategory.Video, "mp4 mkv avi mov wmv flv webm m4v mpg mpeg m2ts vob 3gp f4v ogv");
        Add(FileCategory.Archive, "zip rar 7z tar gz bz2 xz zst cab tgz lz br lz4 lzma lzo whl nupkg vsix crx xpi pak asar pack");
        Add(FileCategory.DiskImage, "iso vhd vhdx vmdk vdi img wim esd qcow2 dmg");
        Add(FileCategory.App, "exe msi msix appx msixbundle appxbundle apk jar msp");
        Add(FileCategory.Audio, "mp3 wav flac aac ogg m4a wma opus aiff alac mid midi ape mka");
        Add(FileCategory.Image, "jpg jpeg png gif bmp webp tif tiff heic avif raw cr2 nef arw dng psd svg ico jfif jxl exr hdr tga dds ktx ktx2 ai eps fig");
        Add(FileCategory.Code, "cs js ts tsx jsx py java c cpp h hpp rs go json xml html css ps1 sh bat cmd sln csproj yaml yml sql php rb swift kt lua dart vue map pdb obj lib "
            + "rlib rmeta d wasm node toml ini cfg conf lock mjs cjs mts cts hxx cxx cc hh m mm s asm zig nim scala clj ex exs erl hs ml fs fsx vb groovy kts gradle cmake ninja "
            + "exp ilk ipdb iobj pch idb tlog props targets resx xaml axaml razor cshtml blazor proto graphql gql prisma tf hcl");
        Add(FileCategory.Document, "pdf doc docx xls xlsx ppt pptx txt rtf odt ods csv md epub mobi log tex bib rst adoc xps docm xlsm xlsb");
        Add(FileCategory.System, "sys dll mui cat mum manifest etl dmp evtx pf drv ocx cpl nls msc inf pnf");
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Sizes written the way the rest of the app writes them.</summary>
public static class StorageText
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.##} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };
}

/// <summary>
/// One folder or file of the scanned tree, flat so a drive of millions of files can be summarised in a few thousand of these. A folder's sizes always include everything
/// below it, kept or not, so what the map shows adds up to what the drive holds. The root has <see cref="ParentId"/> -1 and the scanned path as its name.
/// </summary>
/// <param name="DominantCategory">For a folder: what mostly fills it, counted over every file below it (the small ones the scan does not list as nodes included). <see cref="FileCategory.Other"/> for a file, and for a folder with nothing recognisable in it.</param>
public sealed record SpaceNode(int Id, int ParentId, string Name, long AllocatedBytes, long LogicalBytes, int FileCount, int FolderCount, bool IsFile, DateTimeOffset? Modified = null, FileCategory DominantCategory = FileCategory.Other);

public sealed record LargestFileItem(string Path, string Name, string Folder, string Extension, FileCategory Category, long AllocatedBytes, long LogicalBytes, DateTimeOffset Modified);

/// <param name="Method">How it was read: "mft" (the volume's file table) or "walk" (folder by folder).</param>
/// <param name="AccessDeniedCount">Folders that could not be opened. Their size is missing from the totals.</param>
public sealed record SpaceScanResult(
    string TargetPath, string Method, long TotalVolumeBytes, long FreeVolumeBytes, long ScannedAllocatedBytes, long ScannedLogicalBytes, int TotalFiles, int TotalFolders,
    TimeSpan Elapsed, IReadOnlyList<SpaceNode> Nodes, IReadOnlyList<LargestFileItem> LargestFiles, IReadOnlyDictionary<FileCategory, long> CategoryBytes, int AccessDeniedCount);

public sealed record SpaceScanProgress(string Phase, long RecordsScanned, long TotalRecords, long BytesScanned)
{
    /// <summary>How far along it is, 0 to 100; 0 when the total is not known.</summary>
    public double Percent => TotalRecords <= 0 ? 0 : Math.Clamp(RecordsScanned * 100d / TotalRecords, 0, 100);
}
