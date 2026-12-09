using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using static TidyWindow.Next.Core.ShellInterop;

namespace TidyWindow.Next.Core;

/// <summary>
/// One background thread of the kind the shell wants (single-threaded apartment) for everything that talks to the shell's COM objects: the Apps folder, shortcuts and the shell's own
/// pictures. Work is queued and done one item at a time, so an OS thread is never made per icon and the shell is never called from a thread-pool thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class StaWorker
{
    private static readonly TimeSpan StallPause = TimeSpan.FromSeconds(30);
    public static StaWorker Shared { get; } = new();

    private readonly BlockingCollection<Action> queue = [];
    private readonly object gate = new();
    private Thread? thread;
    private long stalledUntil;

    /// <summary>Runs the work on the STA thread and waits for it. False when it failed, did not finish in time, or the thread is stuck on an earlier call (the answer is then not waited for again for a while).</summary>
    public bool TryRun<T>(Func<T> work, out T result, TimeSpan? timeout = null)
    {
        result = default!;
        if (Environment.TickCount64 < Interlocked.Read(ref stalledUntil)) return false;
        Start();
        T value = default!; var failed = false;
        // Not disposed: work that finishes after the wait gave up still sets it, and a disposed event would throw on the shell thread.
        var done = new ManualResetEventSlim();
        var abandoned = 0;
        queue.Add(() =>
        {
            try { value = work(); }
            catch (Exception) { failed = true; }
            finally { if (Volatile.Read(ref abandoned) == 0) done.Set(); }
        });
        if (!done.Wait(timeout ?? TimeSpan.FromSeconds(15)))
        {
            Volatile.Write(ref abandoned, 1);
            Interlocked.Exchange(ref stalledUntil, Environment.TickCount64 + (long)StallPause.TotalMilliseconds);
            return false;
        }
        if (failed) return false;
        result = value;
        return true;
    }

    private void Start()
    {
        if (thread is not null) return;
        lock (gate)
        {
            if (thread is not null) return;
            var created = new Thread(() => { foreach (var work in queue.GetConsumingEnumerable()) work(); }) { IsBackground = true, Name = "TidyWindow shell icons" };
            created.SetApartmentState(ApartmentState.STA);
            created.Start();
            thread = created;
        }
    }
}

/// <summary>The real PC, as far as icons go: App Paths, shortcuts, folders, the Apps folder, Store packages and the installed-programs list.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsIconSystem : IIconSystem
{
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Wow64Uninstall = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const uint IoReparseTagAppExecLink = 0x8000001B, FsctlGetReparsePoint = 0x000900A8;

    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);

    public bool FileExists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public string? FindOnPath(string fileName)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Append(Environment.SystemDirectory).Append(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        foreach (var folder in folders)
        {
            try
            {
                var candidate = Path.Combine(Expand(folder).Trim().Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
        return null;
    }

    public string? AppPath(string fileName)
    {
        if (fileName.Length == 0 || fileName.IndexOfAny(['\\', '/']) >= 0) return null;
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey($@"{AppPaths}\{fileName}");
                if (key?.GetValue(null) is string { Length: > 0 } path) return Expand(path).Trim().Trim('"');
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { }
        }
        return null;
    }

    // ---- Shortcuts ----

    public ShortcutFact Shortcut(string path)
    {
        var none = new ShortcutFact("", "");
        try
        {
            if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) return InternetShortcut(path);
            return StaWorker.Shared.TryRun(() => ReadLink(path), out var fact) ? fact : none;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or DllNotFoundException or EntryPointNotFoundException) { return none; }
    }

    // A web shortcut is a small INI file, read without COM.
    private static ShortcutFact InternetShortcut(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 64 * 1024) return new("", "");
        string icon = "", index = "0", url = "";
        foreach (var line in File.ReadLines(path))
        {
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var key = line[..equals].Trim(); var value = line[(equals + 1)..].Trim();
            if (key.Equals("IconFile", StringComparison.OrdinalIgnoreCase)) icon = value;
            else if (key.Equals("IconIndex", StringComparison.OrdinalIgnoreCase)) index = value;
            else if (key.Equals("URL", StringComparison.OrdinalIgnoreCase)) url = value;
        }
        // A link to a local file or folder points at it; anything else (steam://, https://) has no program to look at.
        var target = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : "";
        return new(target, icon.Length == 0 ? "" : $"{icon},{(int.TryParse(index, out var number) ? number : 0)}");
    }

    private static ShortcutFact ReadLink(string path)
    {
        var link = (IShellLinkW)new ShellLink();
        var text = Marshal.AllocHGlobal(2 * 1024 * 2);
        try
        {
            ((IPersistFile)link).Load(path, 0);
            string Fetch(Func<IntPtr, int> read) { Marshal.WriteInt16(text, 0); return read(text) >= 0 ? Marshal.PtrToStringUni(text) ?? "" : ""; }
            var target = Fetch(buffer => link.GetPath(buffer, 2048, IntPtr.Zero, SlgpRawPath));
            if (target.Length == 0) target = Fetch(buffer => link.GetPath(buffer, 2048, IntPtr.Zero, 0));
            var arguments = Fetch(buffer => link.GetArguments(buffer, 2048));
            var iconIndex = 0;
            var icon = Fetch(buffer => link.GetIconLocation(buffer, 2048, out iconIndex));
            var id = ReadLinkAppId(link);
            // A shortcut an installer advertised (Windows Installer finds the program when it is first used) points into the Installer folder or nowhere; the component says where the program is.
            if (target.Length == 0 || target.Contains(@"\Windows\Installer\", StringComparison.OrdinalIgnoreCase)) target = AdvertisedTarget(path) is { Length: > 0 } advertised ? advertised : target;
            return new(target, icon.Length == 0 ? "" : $"{icon},{iconIndex}", arguments, id);
        }
        finally
        {
            Marshal.FreeHGlobal(text);
            Marshal.FinalReleaseComObject(link);
        }
    }

    private static string ReadLinkAppId(IShellLinkW link)
    {
        try
        {
            var store = (IPropertyStore)link;
            var key = AppUserModelId;
            if (store.GetValue(ref key, out var value) != 0) return "";
            try { return value.Type == VtLpwstr && value.Value != IntPtr.Zero ? Marshal.PtrToStringUni(value.Value)?.Trim() ?? "" : ""; }
            finally { PropVariantClear(ref value); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return ""; }
    }

    private static string AdvertisedTarget(string shortcut)
    {
        try
        {
            var product = new StringBuilder(39); var feature = new StringBuilder(39); var component = new StringBuilder(39);
            if (MsiGetShortcutTargetW(shortcut, product, feature, component) != 0) return "";
            var length = 1024u;
            var path = new StringBuilder((int)length);
            // 3 and 4 are "installed locally" and "run from source": the component's path is the real file.
            return MsiGetComponentPathW(product.ToString(), component.ToString(), path, ref length) is 3 or 4 ? path.ToString() : "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return ""; }
    }

    // ---- Folders and files ----

    public IReadOnlyList<string> Subfolders(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    public IReadOnlyList<string> Files(string folder, string pattern)
    {
        try { return Directory.Exists(folder) ? Directory.GetFiles(folder, pattern) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    public string? ReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length < 512 * 1024 ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public IReadOnlyList<UninstallIconFact> Programs()
    {
        var found = new List<UninstallIconFact>();
        foreach (var (hive, path) in new[] { (RegistryHive.LocalMachine, Uninstall), (RegistryHive.LocalMachine, Wow64Uninstall), (RegistryHive.CurrentUser, Uninstall), (RegistryHive.CurrentUser, Wow64Uninstall) })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var list = root.OpenSubKey(path);
                if (list is null) continue;
                foreach (var name in list.GetSubKeyNames())
                {
                    try
                    {
                        using var key = list.OpenSubKey(name);
                        if (key is null) continue;
                        var title = Text(key, "DisplayName");
                        var uninstaller = Text(key, "UninstallString") is { Length: > 0 } plain ? plain : Text(key, "QuietUninstallString");
                        if (title.Length > 0) found.Add(new(title, Text(key, "DisplayIcon"), Text(key, "InstallLocation"), uninstaller));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return found;
    }

    public IReadOnlyList<string> StartMenu()
    {
        var found = new List<string>();
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
        {
            try
            {
                if (root.Length > 0 && Directory.Exists(root))
                    found.AddRange(Directory.EnumerateFiles(root, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 })
                        .Where(x => x.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".url", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return found;
    }

    public string ProductIcon(string productCode)
    {
        string packed;
        try { packed = InstallRepair.Pack(productCode); }
        catch (ArgumentException) { return ""; }
        foreach (var (hive, path) in new[] { (RegistryHive.LocalMachine, $@"SOFTWARE\Classes\Installer\Products\{packed}"), (RegistryHive.CurrentUser, $@"SOFTWARE\Microsoft\Installer\Products\{packed}") })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(path);
                if (key is not null && Text(key, "ProductIcon") is { Length: > 0 } icon) return icon;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return "";
    }

    private static string Text(RegistryKey key, string name) => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";

    // ---- The Apps folder ----

    public IReadOnlyList<ShellAppFact> ShellApps()
    {
        try { return StaWorker.Shared.TryRun(ReadShellApps, out var apps, TimeSpan.FromSeconds(20)) ? apps : []; }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    private static List<ShellAppFact> ReadShellApps()
    {
        var found = new List<ShellAppFact>();
        var folderId = AppsFolder; var itemId = IidShellItem2;
        if (SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref itemId, out var folder) != 0 || folder is null) return found;
        var handler = EnumItemsHandler; var enumerator = EnumItemsId;
        IEnumShellItems? items = null;
        try
        {
            folder.BindToHandler(IntPtr.Zero, ref handler, ref enumerator, out var unknown);
            if (unknown == IntPtr.Zero) return found;
            items = (IEnumShellItems)Marshal.GetObjectForIUnknown(unknown);
            Marshal.Release(unknown);
            while (items.Next(1, out var plain, out var fetched) == 0 && fetched == 1)
            {
                try
                {
                    var item = (IShellItem2)plain;
                    item.GetDisplayName(NormalDisplay, out var name);
                    var id = Property(item, AppUserModelId);
                    if (id.Length == 0) { item.GetDisplayName(ParentRelativeParsing, out var parsing); id = parsing?.Trim() ?? ""; }
                    if (id.Length == 0 || string.IsNullOrWhiteSpace(name)) continue;
                    var family = Property(item, PackageFamilyName);
                    if (family.Length == 0) family = StartupAppFilter.FamilyOf(id);
                    found.Add(new(name.Trim(), id, family, Property(item, LinkTargetParsingPath)));
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException) { }
                finally { Marshal.FinalReleaseComObject(plain); }
            }
        }
        finally
        {
            if (items is not null) Marshal.FinalReleaseComObject(items);
            Marshal.FinalReleaseComObject(folder);
        }
        return found;
    }

    private static string Property(IShellItem2 item, PropertyKey key)
    {
        if (item.GetString(ref key, out var raw) != 0 || raw == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(raw)?.Trim() ?? ""; }
        finally { Marshal.FreeCoTaskMem(raw); }
    }

    // ---- Store packages ----

    public string? PackagePath(string familyOrFullName)
    {
        if (familyOrFullName.Length == 0) return null;
        try
        {
            // A full name has five parts (Name_Version_Architecture_ResourceId_PublisherId); a family name has two.
            var full = familyOrFullName.Split('_').Length >= 5 ? familyOrFullName : PackageFullName(familyOrFullName);
            if (full is null) return null;
            uint length = 0;
            if (GetPackagePathByFullName(full, ref length, null) != 122 || length == 0) return null;
            var path = new StringBuilder((int)length);
            return GetPackagePathByFullName(full, ref length, path) == 0 ? path.ToString() : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or ArgumentException) { return null; }
    }

    public string? PackageFullName(string familyName)
    {
        if (familyName.Length == 0) return null;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            uint count = 0, bufferLength = 0;
            if (GetPackagesByPackageFamily(familyName, ref count, null, ref bufferLength, IntPtr.Zero) != 122 || count == 0 || bufferLength == 0) return null;
            // The names are pointers into this one buffer: only the buffer is freed, never a name.
            var names = new IntPtr[count];
            buffer = Marshal.AllocHGlobal((int)bufferLength * 2);
            if (GetPackagesByPackageFamily(familyName, ref count, names, ref bufferLength, buffer) != 0) return null;
            var found = new List<string>();
            for (var i = 0; i < count; i++)
                if (Marshal.PtrToStringUni(names[i]) is { Length: > 0 } name) found.Add(name);
            // The newest version is the one that is current.
            return found.OrderByDescending(x => x.Split('_') is { Length: > 1 } parts && Version.TryParse(parts[1], out var version) ? version : new Version(0, 0)).FirstOrDefault();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or ArgumentException or OverflowException) { return null; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
    }

    public string? ResolveIndirectString(string indirect)
    {
        if (indirect.Length == 0) return null;
        try
        {
            var buffer = new char[1024];
            if (SHLoadIndirectString(indirect, buffer, buffer.Length, IntPtr.Zero) != 0) return null;
            var end = Array.IndexOf(buffer, '\0');
            return end == 0 ? null : new string(buffer, 0, end < 0 ? buffer.Length : end);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or ArgumentException) { return null; }
    }

    public AppExecLinkFact? AppExecLink(string path)
    {
        try
        {
            // Only a reparse point can be one, so an ordinary file costs no handle.
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return null;
            using var file = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero);
            if (file.IsInvalid) return null;
            var data = new byte[16384];
            if (!DeviceIoControl(file, FsctlGetReparsePoint, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero) || returned < 16) return null;
            if (BitConverter.ToUInt32(data, 0) != IoReparseTagAppExecLink) return null;
            // After the 8-byte reparse header comes a version, then the package id, the app user model id and the program, each ended by a null.
            var end = (int)Math.Min(returned, 8u + BitConverter.ToUInt16(data, 4));
            var strings = new List<string>();
            for (int at = 12, start = 12; at + 1 < end && strings.Count < 3; at += 2)
            {
                if (data[at] != 0 || data[at + 1] != 0) continue;
                strings.Add(Encoding.Unicode.GetString(data, start, at - start));
                start = at + 2;
            }
            return strings.Count >= 3 ? new(strings[0], strings[1], strings[2]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}

/// <summary>A picture as bottom-up-free 32-bit pixels: blue, green, red, then alpha already multiplied in, which is what a XAML bitmap expects.</summary>
public sealed record IconBitmap(int Width, int Height, byte[] Bgra);

public interface IIconReader
{
    /// <summary>The icon as pixels about <paramref name="size"/> wide, or null when the file has none.</summary>
    IconBitmap? Read(IconRef icon, int size);
}

/// <summary>Pulls icons out of programs, libraries and icon files, asks the shell for the picture of an app or a file, or for the icon of a kind of file.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsIconReader : IIconReader
{
    private const uint ImageIcon = 1, LoadFromFile = 0x0010;

    public IconBitmap? Read(IconRef icon, int size)
    {
        if (icon.Source is IconSource.ShellApp or IconSource.ShellItem)
        {
            var name = icon.Source == IconSource.ShellApp ? @"shell:AppsFolder\" + icon.Path : icon.Path;
            return StaWorker.Shared.TryRun(() => ShellImage(name, size), out var picture) ? picture : null;
        }
        var handle = icon.Source == IconSource.FileType ? ShellIcon(icon.Path) : FileIcon(icon.Path, icon.Index, size);
        if (handle == IntPtr.Zero) return null;
        try { return Pixels(handle); }
        finally { DestroyIcon(handle); }
    }

    // The shell's own picture of an app (as Start shows it) or a file. Runs on the shell thread.
    private static IconBitmap? ShellImage(string parsingName, int size)
    {
        var id = IidShellItem;
        if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref id, out var item) != 0 || item is null) return null;
        try
        {
            var factory = (IShellItemImageFactory)item;
            var wanted = new NativeSize { Width = size, Height = size };
            // Some tiles only draw without "icon only".
            var result = factory.GetImage(wanted, SiigbfResizeToFit | SiigbfIconOnly, out var bitmap);
            if (result != 0 || bitmap == IntPtr.Zero) result = factory.GetImage(wanted, SiigbfResizeToFit, out bitmap);
            if (result != 0 || bitmap == IntPtr.Zero) return null;
            try { return BitmapPixels(bitmap); }
            finally { DeleteObject(bitmap); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return null; }
        finally { Marshal.FinalReleaseComObject(item); }
    }

    private static IntPtr FileIcon(string path, int index, int size)
    {
        try
        {
            // An icon file keeps its picture whatever it is called (an extensionless ARPPRODUCTICON, an .ico named .exe).
            if (IsIconFile(path))
            {
                var fromFile = Extract(path, index, size);
                return fromFile != IntPtr.Zero ? fromFile : LoadImage(IntPtr.Zero, path, ImageIcon, size, size, LoadFromFile);
            }
            var handle = Extract(path, index, size);
            // A registry value can name an icon that a newer version of the program no longer has.
            if (handle == IntPtr.Zero && index != 0) handle = Extract(path, 0, size);
            if (handle == IntPtr.Zero) handle = ExtractLarge(path, index);
            if (handle == IntPtr.Zero && index != 0) handle = ExtractLarge(path, 0);
            return handle;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return IntPtr.Zero; }
    }

    private static bool IsIconFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[4];
            return stream.Read(head) == 4 && head[0] == 0 && head[1] == 0 && head[2] == 1 && head[3] == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static IntPtr Extract(string path, int index, int size)
    {
        var handles = new IntPtr[1];
        var count = PrivateExtractIcons(path, index, size, size, handles, null, 1, 0);
        return count is 0 or uint.MaxValue ? IntPtr.Zero : handles[0];
    }

    private static IntPtr ExtractLarge(string path, int index)
    {
        var large = new IntPtr[1];
        var count = ExtractIconEx(path, index, large, null, 1);
        return count is 0 or uint.MaxValue ? IntPtr.Zero : large[0];
    }

    // The shell's 48 px image list gives the icon Explorer shows for this kind of file; a file that is not there is judged by its extension alone.
    private static IntPtr ShellIcon(string path)
    {
        try
        {
            var exists = File.Exists(path);
            var info = new ShellFileInfo();
            var flags = SHGFI_SYSICONINDEX | (exists ? 0u : SHGFI_USEFILEATTRIBUTES);
            if (SHGetFileInfo(path, 0x80, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == IntPtr.Zero) return IntPtr.Zero;
            var id = typeof(IImageList).GUID;
            if (SHGetImageList(SHIL_EXTRALARGE, ref id, out var list) == 0 && list is not null)
            {
                try { if (list.GetIcon(info.IconIndex, 1, out var big) == 0 && big != IntPtr.Zero) return big; }
                finally { Marshal.ReleaseComObject(list); }
            }
            var plain = new ShellFileInfo();
            return SHGetFileInfo(path, 0x80, ref plain, (uint)Marshal.SizeOf<ShellFileInfo>(), SHGFI_ICON | (exists ? 0u : SHGFI_USEFILEATTRIBUTES)) == IntPtr.Zero ? IntPtr.Zero : plain.Icon;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or COMException or ArgumentException) { return IntPtr.Zero; }
    }

    private static IconBitmap? Pixels(IntPtr icon)
    {
        if (!GetIconInfo(icon, out var info)) return null;
        try
        {
            var screen = GetDC(IntPtr.Zero);
            try
            {
                // A black-and-white icon has no colour picture, only a mask twice as tall as the icon: the transparency on top and the shape below.
                if (info.Color == IntPtr.Zero) return info.Mask == IntPtr.Zero ? null : Monochrome(screen, info.Mask);
                if (GetObject(info.Color, Marshal.SizeOf<Bitmap>(), out var bitmap) == 0) return null;
                int width = bitmap.Width, height = bitmap.Height;
                if (width <= 0 || height <= 0 || width > 512 || height > 512) return null;
                var colors = Read(screen, info.Color, width, height);
                if (colors is null) return null;
                // Icons from before Windows XP carry no alpha; their transparency is the separate mask.
                var opaque = true;
                for (var i = 3; i < colors.Length; i += 4) if (colors[i] != 0) { opaque = false; break; }
                if (opaque && info.Mask != IntPtr.Zero && Read(screen, info.Mask, width, height) is { } mask)
                    for (var i = 0; i < colors.Length; i += 4) colors[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
                for (var i = 0; i < colors.Length; i += 4)
                {
                    var alpha = colors[i + 3];
                    if (alpha == 255) continue;
                    colors[i] = (byte)(colors[i] * alpha / 255); colors[i + 1] = (byte)(colors[i + 1] * alpha / 255); colors[i + 2] = (byte)(colors[i + 2] * alpha / 255);
                }
                return Visible(colors) ? new(width, height, colors) : null;
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }
        finally
        {
            if (info.Color != IntPtr.Zero) DeleteObject(info.Color);
            if (info.Mask != IntPtr.Zero) DeleteObject(info.Mask);
        }
    }

    private static IconBitmap? Monochrome(IntPtr screen, IntPtr mask)
    {
        if (GetObject(mask, Marshal.SizeOf<Bitmap>(), out var bitmap) == 0) return null;
        int width = bitmap.Width, height = bitmap.Height / 2;
        if (width <= 0 || height <= 0 || width > 512 || height > 512) return null;
        var both = Read(screen, mask, width, height * 2);
        if (both is null) return null;
        var half = width * height * 4;
        var colors = new byte[half];
        for (var i = 0; i < half; i += 4)
        {
            // AND mask over XOR mask: 1 over 0 leaves the background (transparent), 0 over 0 is black, 0 over 1 is white. 1 over 1 would invert the background, which a picture cannot, so it is left transparent.
            var and = both[i] != 0; var xor = both[half + i] != 0;
            if (and) continue;
            var value = xor ? (byte)255 : (byte)0;
            colors[i] = colors[i + 1] = colors[i + 2] = value;
            colors[i + 3] = 255;
        }
        return Visible(colors) ? new(width, height, colors) : null;
    }

    // A picture of nothing but clear pixels is not an icon worth showing: the next place to look may have the real one.
    private static bool Visible(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4) if (bgra[i] != 0) return true;
        return false;
    }

    // The shell's bitmap is 32 bits per pixel but may carry its alpha straight or premultiplied, or none at all; a XAML bitmap wants it premultiplied.
    private static IconBitmap? BitmapPixels(IntPtr bitmap)
    {
        if (GetObject(bitmap, Marshal.SizeOf<Bitmap>(), out var info) == 0) return null;
        int width = info.Width, height = info.Height;
        if (width < 1 || height < 1 || width > 512 || height > 512) return null;
        var screen = GetDC(IntPtr.Zero);
        byte[]? colors;
        try { colors = Read(screen, bitmap, width, height); }
        finally { ReleaseDC(IntPtr.Zero, screen); }
        if (colors is null) return null;
        var anyAlpha = false; var anyColor = false; var straight = false;
        for (var i = 0; i < colors.Length; i += 4)
        {
            byte b = colors[i], g = colors[i + 1], r = colors[i + 2], a = colors[i + 3];
            if (a != 0) anyAlpha = true;
            if ((b | g | r) != 0) anyColor = true;
            if (b > a || g > a || r > a) straight = true;
        }
        if (!anyAlpha)
        {
            // No alpha at all: the picture is opaque, unless it is entirely black nothing.
            if (!anyColor) return null;
            for (var i = 3; i < colors.Length; i += 4) colors[i] = 255;
        }
        else if (straight)
        {
            for (var i = 0; i < colors.Length; i += 4)
            {
                var alpha = colors[i + 3];
                colors[i] = (byte)((colors[i] * alpha + 127) / 255); colors[i + 1] = (byte)((colors[i + 1] * alpha + 127) / 255); colors[i + 2] = (byte)((colors[i + 2] * alpha + 127) / 255);
            }
        }
        return Visible(colors) ? new(width, height, colors) : null;
    }

    private static byte[]? Read(IntPtr screen, IntPtr bitmap, int width, int height)
    {
        var header = new BitmapInfo { Size = Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var data = new byte[width * height * 4];
        return GetDIBits(screen, bitmap, 0, (uint)height, data, ref header, 0) == height ? data : null;
    }

    private const uint SHGFI_ICON = 0x100, SHGFI_SYSICONINDEX = 0x4000, SHGFI_USEFILEATTRIBUTES = 0x10;
    private const int SHIL_EXTRALARGE = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon; public int IconIndex; public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { [MarshalAs(UnmanagedType.Bool)] public bool IsIcon; public int HotspotX; public int HotspotY; public IntPtr Mask; public IntPtr Color; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap { public int Type; public int Width; public int Height; public int WidthBytes; public ushort Planes; public ushort BitsPixel; public IntPtr Bits; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size; public int Width; public int Height; public ushort Planes; public ushort BitCount; public uint Compression; public uint ImageSize;
        public int XPixelsPerMeter; public int YPixelsPerMeter; public uint ColorsUsed; public uint ColorsImportant;
    }

    // Only GetIcon is called; the methods before it are listed so it lands in the right place of the interface.
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr image, IntPtr mask, out int index);
        [PreserveSig] int ReplaceIcon(int index, IntPtr icon, out int result);
        [PreserveSig] int SetOverlayImage(int image, int overlay);
        [PreserveSig] int Replace(int index, IntPtr image, IntPtr mask);
        [PreserveSig] int AddMasked(IntPtr image, int mask, out int index);
        [PreserveSig] int Draw(IntPtr parameters);
        [PreserveSig] int Remove(int index);
        [PreserveSig] int GetIcon(int index, int flags, out IntPtr icon);
    }

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int width, int height, [Out] IntPtr[] icons, uint[]? ids, uint count, uint flags);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, [Out] IntPtr[]? large, [Out] IntPtr[]? small, uint count);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int size, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IImageList? list);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr handle, int size, out Bitmap bitmap);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
