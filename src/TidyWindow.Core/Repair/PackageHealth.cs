using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Whether an installer file (.msi) or an update file (.msp) that Windows Installer saved is usable. The question is only ever "is this certainly broken":
/// a file that cannot be read right now (in use, no permission) is reported as fine, because calling a healthy program broken is worse than missing a broken one.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class PackageHealth
{
    // Every Windows Installer file is an OLE compound file, which starts with these eight bytes.
    private static readonly byte[] CompoundHeader = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    // ERROR_OPEN_FAILED, ERROR_INSTALL_PACKAGE_OPEN_FAILED, ERROR_INSTALL_PACKAGE_INVALID: Windows Installer's own words for "this is not an installer file".
    private static bool NotAPackage(uint error) => error is 110 or 1619 or 1620;

    /// <summary>
    /// An .msi that is empty, cut short, not an installer file, or the installer of another product than <paramref name="productCode"/>.
    /// With <paramref name="expectedPackageCode"/> it is also damaged when it carries a different build's package code than the one Windows Installer registered (a replaced or overwritten saved copy).
    /// </summary>
    public static bool InstallerDamaged(string path, string productCode, string? expectedPackageCode = null)
    {
        if (BadShape(path)) return true;
        var opened = MsiOpenDatabase(path, IntPtr.Zero, out var database);
        if (opened != 0) return NotAPackage(opened);
        try
        {
            var code = Property(database, "ProductCode");
            if (code is null || !string.Equals(code, productCode, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrWhiteSpace(expectedPackageCode)) return false;
            // A package that does not say its own code is not called another build's.
            return PackageCode(database) is { } found && !string.Equals(found, expectedPackageCode.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        finally { MsiCloseHandle(database); }
    }

    /// <summary>The package code ({GUID}) in an open .msi database's summary information, or null when it holds none.</summary>
    private static string? PackageCode(IntPtr database)
    {
        if (MsiGetSummaryInformation(database, null, 0, out var summary) != 0) return null;
        try { return SummaryText(summary, out _) is { } text && LeadingGuid().Match(text.Trim()) is { Success: true } match ? match.Value.ToUpperInvariant() : null; }
        finally { MsiCloseHandle(summary); }
    }

    /// <summary>An .msp that is empty, cut short, not an installer file, or (when a code is given) a different update than the one Windows Installer registered.</summary>
    public static bool PatchDamaged(string path, string? patchCode = null)
    {
        if (BadShape(path)) return true;
        var found = ReadPatchCode(path, out var error);
        if (found is null) return NotAPackage(error);
        return patchCode is not null && !string.Equals(found, patchCode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the installer itself says it must be changed through the Visual Studio Installer: one of its launch conditions gives that as the reason it stops.
    /// Only the package knows; what Visual Studio put in its package cache (IIS Express, Web Deploy, LocalDB) repairs normally.
    /// </summary>
    public static bool RefusesWithoutVisualStudio(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return false;
        try
        {
            if (MsiDatabaseOpenView(database, "SELECT `Description` FROM `LaunchCondition`", out var view) != 0) return false;
            try
            {
                if (MsiViewExecute(view, IntPtr.Zero) != 0) return false;
                while (MsiViewFetch(view, out var record) == 0)
                    try
                    {
                        if (RecordString(record, 1, 2048) is { } text && text.Contains("Visual Studio Installer", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    finally { MsiCloseHandle(record); }
                return false;
            }
            finally { MsiCloseHandle(view); }
        }
        finally { MsiCloseHandle(database); }
    }

    /// <summary>The update code ({GUID}) an .msp file carries in its summary information, or null when it is not a readable update.</summary>
    public static string? ReadPatchCode(string path) => ReadPatchCode(path, out _);

    private static string? ReadPatchCode(string path, out uint error)
    {
        // Passing the file's path instead of an open database reads only the summary stream, which is all an update's code needs.
        error = MsiGetSummaryInformation(IntPtr.Zero, path, 0, out var summary);
        if (error != 0) return null;
        try
        {
            var text = SummaryText(summary, out error);
            if (text is null) return null;
            // A patch that supersedes others lists its own code first and the codes it replaces after it, with no separator Windows Installer promises; only the first is this update's.
            return LeadingGuid().Match(text.Trim()) is { Success: true } match ? match.Value.ToUpperInvariant() : null;
        }
        finally { MsiCloseHandle(summary); }
    }

    /// <summary>The revision number property of a summary stream (the patch code of an .msp, the package code of an .msi). A long value, such as a cumulative update's list of codes, is asked for again with room for it.</summary>
    private static string? SummaryText(IntPtr summary, out uint error)
    {
        var text = new StringBuilder(128); uint length = 128; uint type = 0; int number = 0; long time = 0;
        error = MsiSummaryInfoGetProperty(summary, 9, ref type, ref number, ref time, text, ref length);
        if (error == MoreData)
        {
            text = new StringBuilder((int)length + 1); length++;
            error = MsiSummaryInfoGetProperty(summary, 9, ref type, ref number, ref time, text, ref length);
        }
        return error == 0 ? text.ToString() : null;
    }

    /// <summary>Empty, too small to be a compound file, or not starting like one. An unreadable file is not "bad shape".</summary>
    internal static bool BadShape(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 512) return true;
            var head = new byte[CompoundHeader.Length];
            return stream.Read(head, 0, head.Length) < head.Length || !head.AsSpan().SequenceEqual(CompoundHeader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static string? Property(IntPtr database, string name)
    {
        if (MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property`='{name}'", out var view) != 0) return null;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != 0 || MsiViewFetch(view, out var record) != 0) return null;
            try { return RecordString(record, 1, 256); }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiCloseHandle(view); }
    }

    /// <summary>A string field of a record, asked for again with room for it when it is longer than the first buffer (error 234).</summary>
    private static string? RecordString(IntPtr record, uint field, int size)
    {
        var value = new StringBuilder(size); var length = (uint)size;
        var result = MsiRecordGetString(record, field, value, ref length);
        if (result == MoreData) { value = new StringBuilder((int)length + 1); length++; result = MsiRecordGetString(record, field, value, ref length); }
        return result == 0 ? value.ToString() : null;
    }

    private const uint MoreData = 234;

    /// <summary>A braced GUID at the very start of the text: the first of the codes a summary lists.</summary>
    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex LeadingGuid();

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out IntPtr database);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(IntPtr database, string query, out IntPtr view);

    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(IntPtr view, IntPtr record);

    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(IntPtr record, uint field, StringBuilder value, ref uint length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetSummaryInformation(IntPtr database, string? path, uint updates, out IntPtr summary);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiSummaryInfoGetProperty(IntPtr summary, uint property, ref uint type, ref int number, ref long time, StringBuilder text, ref uint length);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr handle);
}
