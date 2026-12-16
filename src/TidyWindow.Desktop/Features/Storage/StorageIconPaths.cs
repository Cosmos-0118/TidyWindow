using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Storage page's line icons as path data on a 24-unit grid with 2-unit round strokes (the Lucide look). Plain strings, so tests can check them without a window.
/// Icons the Fixes page already draws (Code, AppGrid, Terminal, Copy, FileText and so on) are not repeated: <see cref="Find"/> falls back to them.
/// </summary>
public static class StorageIconPaths
{
    public static IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Folder"] = "M20,20 A2,2 0 0 0 22,18 V8 A2,2 0 0 0 20,6 H12.1 A2,2 0 0 1 10.41,5.1 L9.6,3.9 A2,2 0 0 0 7.93,3 H4 A2,2 0 0 0 2,5 V18 A2,2 0 0 0 4,20 Z",
        ["FolderPlus"] = "M12,10 V16 M9,13 H15 M20,20 A2,2 0 0 0 22,18 V8 A2,2 0 0 0 20,6 H12.1 A2,2 0 0 1 10.41,5.1 L9.6,3.9 A2,2 0 0 0 7.93,3 H4 A2,2 0 0 0 2,5 V18 A2,2 0 0 0 4,20 Z",
        ["Palette"] = "M13.5,6.5 A0.5,0.5 0 1 1 12.5,6.5 A0.5,0.5 0 1 1 13.5,6.5 Z M17.5,10.5 A0.5,0.5 0 1 1 16.5,10.5 A0.5,0.5 0 1 1 17.5,10.5 Z M8.5,7.5 A0.5,0.5 0 1 1 7.5,7.5 A0.5,0.5 0 1 1 8.5,7.5 Z M6.5,12.5 A0.5,0.5 0 1 1 5.5,12.5 A0.5,0.5 0 1 1 6.5,12.5 Z M12,2 C6.5,2 2,6.5 2,12 C2,17.5 6.5,22 12,22 C12.9,22 13.7,21.3 13.7,20.4 C13.7,20 13.5,19.6 13.3,19.3 C13,19 12.9,18.6 12.9,18.2 C12.9,17.3 13.6,16.5 14.6,16.5 H16.5 C19.5,16.5 22,14 22,11 C22,6 17.5,2 12,2 Z",
        ["HardDrive"] = "M22,12 H2 M5.45,5.11 L2,12 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V12 L18.55,5.11 A2,2 0 0 0 16.76,4 H7.24 A2,2 0 0 0 5.45,5.11 Z M6,16 H6.01 M10,16 H10.01",
        ["Box"] = "M11,21.73 A2,2 0 0 0 13,21.73 L20,17.73 A2,2 0 0 0 21,16 V8 A2,2 0 0 0 20,6.27 L13,2.27 A2,2 0 0 0 11,2.27 L4,6.27 A2,2 0 0 0 3,8 V16 A2,2 0 0 0 4,17.73 Z M12,22 V12 M3.29,7 L12,12 L20.71,7",
        ["Video"] = "M16,13 L21.2,16.2 A0.5,0.5 0 0 0 22,15.8 V8.2 A0.5,0.5 0 0 0 21.2,7.8 L16,11 M4,6 H12 A2,2 0 0 1 14,8 V16 A2,2 0 0 1 12,18 H4 A2,2 0 0 1 2,16 V8 A2,2 0 0 1 4,6 Z",
        ["Archive"] = "M3,3 H21 A1,1 0 0 1 22,4 V7 A1,1 0 0 1 21,8 H3 A1,1 0 0 1 2,7 V4 A1,1 0 0 1 3,3 Z M4,8 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V8 M10,12 H14",
        ["Music"] = "M9,18 V5 L21,3 V16 M9,18 A3,3 0 1 1 3,18 A3,3 0 1 1 9,18 Z M21,16 A3,3 0 1 1 15,16 A3,3 0 1 1 21,16 Z",
        ["Image"] = "M5,3 H19 A2,2 0 0 1 21,5 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V5 A2,2 0 0 1 5,3 Z M10,8.5 A1.5,1.5 0 1 1 7,8.5 A1.5,1.5 0 1 1 10,8.5 Z M21,15 L18,12 L7,21",
        ["File"] = "M15,2 H6 A2,2 0 0 0 4,4 V20 A2,2 0 0 0 6,22 H18 A2,2 0 0 0 20,20 V7 Z M14,2 V6 A2,2 0 0 0 16,8 H20",
        ["Trash"] = "M3,6 H21 M19,6 V20 A2,2 0 0 1 17,22 H7 A2,2 0 0 1 5,20 V6 M8,6 V4 A2,2 0 0 1 10,2 H14 A2,2 0 0 1 16,4 V6 M10,11 V17 M14,11 V17",
        ["Compress"] = "M4,14 H10 V20 M20,10 H14 V4 M14,10 L21,3 M3,21 L10,14",
        // A terminal window: its frame, the title-bar line, and a prompt with its cursor, on whole-unit coordinates so the 2-unit strokes sit on the pixel grid. For a WSL distribution.
        ["Wsl"] = "M4,3 H20 A2,2 0 0 1 22,5 V19 A2,2 0 0 1 20,21 H4 A2,2 0 0 1 2,19 V5 A2,2 0 0 1 4,3 Z M2,8 H22 M7,12 L10,15 L7,18 M12,18 H17",
        // The circle of friends: a ring of three arcs, each gap holding one of three round heads placed 120 degrees apart (left, upper right, lower right). For an Ubuntu distribution.
        ["Ubuntu"] = "M5.38,7.5 A8,8 0 0 1 11.41,4.02 M19.2,8.52 A8,8 0 0 1 19.2,15.48 M11.41,19.98 A8,8 0 0 1 5.38,16.5 M6,12 A2,2 0 1 1 2,12 A2,2 0 1 1 6,12 Z M18,5.07 A2,2 0 1 1 14,5.07 A2,2 0 1 1 18,5.07 Z M18,18.93 A2,2 0 1 1 14,18.93 A2,2 0 1 1 18,18.93 Z",
        // A container ship: a hull carrying two rows of stacked containers, the way Docker carries them.
        ["Docker"] = "M2,13 H22 L19.5,19 A2,2 0 0 1 17.7,20 H6.3 A2,2 0 0 1 4.5,19 Z M5,13 V9 H17 V13 M9,9 V13 M13,9 V13 M9,9 V5 H17 V9 M13,5 V9",
        // A tray with an arrow coming down into it. For the Downloads folder.
        ["Download"] = "M21,15 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V15 M7,10 L12,15 L17,10 M12,15 V3",
        // A funnel with a rounded spout. For the smallest size of file a search compares.
        ["Funnel"] = "M10,20 A1,1 0 0 0 10.553,20.895 L12.553,21.895 A1,1 0 0 0 14,21 V14 A2,2 0 0 1 14.517,12.659 L21.74,4.67 A1,1 0 0 0 21,3 H3 A1,1 0 0 0 2.258,4.67 L9.483,12.659 A2,2 0 0 1 10,14 Z",
        // A push pin. For which copy of a duplicate stays where it is.
        ["Pin"] = "M12,17 V22 M9,10.76 A2,2 0 0 1 7.89,12.55 L6.11,13.45 A2,2 0 0 0 5,15.24 V16 A1,1 0 0 0 6,17 H18 A1,1 0 0 0 19,16 V15.24 A2,2 0 0 0 17.89,13.45 L16.11,12.55 A2,2 0 0 1 15,10.76 V7 A1,1 0 0 1 16,6 A2,2 0 0 0 16,2 H8 A2,2 0 0 0 8,6 A1,1 0 0 1 9,7 Z",
    };

    /// <summary>The path data for an icon name: this page's own icons first, then the Fixes page's.</summary>
    public static bool TryGet(string kind, out string data) => All.TryGetValue(kind, out data!) || FixIconPaths.All.TryGetValue(kind, out data!);

    /// <summary>The icon that says what kind a file is.</summary>
    public static string ForCategory(FileCategory category) => category switch
    {
        FileCategory.Video => "Video", FileCategory.Archive => "Archive", FileCategory.DiskImage => "HardDrive", FileCategory.App => "AppGrid", FileCategory.Audio => "Music",
        FileCategory.Image => "Image", FileCategory.Code => "Code", FileCategory.Document => "FileText", FileCategory.System => "Shield", _ => "File"
    };
}
