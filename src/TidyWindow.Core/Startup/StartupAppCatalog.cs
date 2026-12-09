using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace TidyWindow.Next.Core;

public enum StartupAppKind { Desktop, Store }

/// <summary>An app the person can pick instead of typing a path. A desktop app is what a Start menu shortcut starts; a Store app is started by its app id.</summary>
/// <param name="AppId">For a Store app, its app user model id (Package.Family!App). Empty for a desktop app.</param>
/// <param name="Shortcut">The Start menu shortcut a desktop app was read from, for its icon.</param>
/// <param name="HasStartupTask">A Store app that declares its own startup task, which Settings can switch on by itself.</param>
public sealed record StartupApp(string Name, string Publisher, StartupAppKind Kind, string Target, string Arguments, string WorkingDirectory, string AppId = "", string Shortcut = "", bool HasStartupTask = false)
{
    /// <summary>What the list shows under the name.</summary>
    public string TypeLabel => Kind == StartupAppKind.Store ? "Store app" : "Desktop app";
    /// <summary>Compared with what is already in startup to tell the person an app is there already.</summary>
    public string Key => Kind == StartupAppKind.Store ? AppId : Target;
}

/// <summary>The apps installed on this PC, for the "add to startup" picker.</summary>
public interface IStartupAppCatalog
{
    IReadOnlyList<StartupApp> Apps();
    /// <summary>What a shortcut file starts, so a picked .lnk can fill the program, arguments and folder in for the person. Null when it cannot be read.</summary>
    StartupApp? ReadShortcut(string path);
}

/// <summary>Which Start menu shortcuts are not an app to start (uninstallers, help, notes, web links).</summary>
public static class StartupAppFilter
{
    private static readonly System.Text.RegularExpressions.Regex NoiseWords = new(
        @"\b(uninstall(er)?|readme|read me|release notes|what'?s new|help|documentation|user guide|manual|licen[cs]e|eula|web ?site|visit|feedback|changelog|tutorial)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly string[] LaunchableTypes = [".exe", ".com", ".bat", ".cmd", ".msc", ".cpl", ".ps1", ".vbs", ".js", ".wsf", ".py", ".pyw", ".ahk", ".jar", ".scr"];

    /// <summary>True when the shortcut is not worth listing: it does not start a program, or it starts an uninstaller, a help file or a web page.</summary>
    public static bool IsNoise(string name, string target, string arguments)
    {
        if (target.Length == 0) return true;
        if (!LaunchableTypes.Contains(Path.GetExtension(target), StringComparer.OrdinalIgnoreCase)) return true;
        var file = Path.GetFileNameWithoutExtension(target);
        if (file.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || file.Equals("msiexec", StringComparison.OrdinalIgnoreCase) && arguments.Contains("/x", StringComparison.OrdinalIgnoreCase)) return true;
        if (arguments.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) return true;
        return NoiseWords.IsMatch(name);
    }

    /// <summary>True for a Store app's id, which names its package family and then the app inside it.</summary>
    public static bool IsStoreAppId(string appId) => appId.Contains('!') && appId.Contains('_') && !appId.Contains('\\');

    /// <summary>The package family a Store app's id names (the part before the <c>!</c>), or "" for an id that is not one.</summary>
    public static string FamilyOf(string appId) => IsStoreAppId(appId) ? appId[..appId.IndexOf('!')] : "";
}

/// <summary>Reads the Start menu and the Store apps on this PC.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupAppCatalog(IStartupSystem system) : IStartupAppCatalog
{
    private static readonly Guid AppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    private static readonly Guid ItemId = new("7e9fb0d3-919f-4307-ab2e-9b1860310c93");
    private static readonly Guid EnumItemsHandler = new("94f60519-2850-4924-aa5a-d15e84868039");
    private static readonly Guid EnumItemsId = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static readonly PropertyKey AppUserModelId = new(new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
    private const uint NormalDisplay = 0, ParentRelativeParsing = 0x80028001;

    public IReadOnlyList<StartupApp> Apps()
    {
        var found = new List<StartupApp>();
        found.AddRange(StartMenuApps());
        found.AddRange(StoreApps());
        var publishers = new PublisherFinder(system);
        var named = new List<StartupApp>(found.Count);
        foreach (var app in found)
        {
            var publisher = app.Publisher;
            if (publisher.Length == 0)
            {
                try
                {
                    var facts = new FileFacts(true, app.Kind == StartupAppKind.Desktop ? system.Company(app.Target) : "", "", "", StartupTrust.Unknown);
                    publisher = publishers.Find(app.Name, app.Kind == StartupAppKind.Desktop ? app.Target : "", facts).Name;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { publisher = ""; }
            }
            named.Add(app with { Publisher = publisher });
        }
        return [.. named.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public StartupApp? ReadShortcut(string path)
    {
        try
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            var (target, arguments, folder) = WindowsStartupSystem.ShortcutDetails(path);
            if (target.Length == 0) return null;
            return new(Path.GetFileNameWithoutExtension(path), "", StartupAppKind.Desktop, target, arguments, folder, Shortcut: path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // ---- Desktop apps: the Start menu's own shortcuts ----

    private IEnumerable<StartupApp> StartMenuApps()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<StartupApp>();
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) })
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                // The shortcut itself says nothing until the shell reads it, and a PC has hundreds, so the cheap checks on the name come first.
                if (StartupAppFilter.IsNoise(name, "x.exe", "")) continue;
                var (target, arguments, work) = WindowsStartupSystem.ShortcutDetails(file);
                if (StartupAppFilter.IsNoise(name, target, arguments)) continue;
                if (!seen.Add($"{target}|{arguments}")) continue;
                apps.Add(new(name, "", StartupAppKind.Desktop, target, arguments, work, Shortcut: file));
            }
        }
        return apps;
    }

    // ---- Store apps: the Apps folder, the one list Windows keeps of every app that can be started ----

    private IEnumerable<StartupApp> StoreApps()
    {
        var found = new List<StartupApp>();
        // The shell wants its namespace read from a thread of its own kind. An app list that cannot be read leaves the desktop apps, which are still useful.
        var thread = new Thread(() =>
        {
            try { ReadAppsFolder(found); }
            catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20))) return [];

        var tasks = system.StoreTasks();
        var result = new List<StartupApp>();
        foreach (var app in found)
        {
            var family = app.AppId[..app.AppId.IndexOf('!')];
            var task = tasks.FirstOrDefault(x => string.Equals(x.Family, family, StringComparison.OrdinalIgnoreCase));
            result.Add(app with { Publisher = task?.Publisher ?? "", HasStartupTask = task is not null });
        }
        return result;
    }

    private static void ReadAppsFolder(List<StartupApp> into)
    {
        var folderId = AppsFolder;
        var itemId = ItemId;
        if (SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref itemId, out var folder) != 0 || folder is null) return;
        var handler = EnumItemsHandler;
        var enumerator = EnumItemsId;
        folder.BindToHandler(IntPtr.Zero, ref handler, ref enumerator, out var unknown);
        if (unknown == IntPtr.Zero) return;
        var items = (IEnumShellItems)Marshal.GetObjectForIUnknown(unknown);
        Marshal.Release(unknown);
        try
        {
            while (items.Next(1, out var plain, out var fetched) == 0 && fetched == 1)
            {
                try
                {
                    var item = (IShellItem2)plain;
                    var id = ReadAppId(item);
                    if (!StartupAppFilter.IsStoreAppId(id)) continue;
                    item.GetDisplayName(NormalDisplay, out var name);
                    if (!string.IsNullOrWhiteSpace(name)) into.Add(new(name.Trim(), "", StartupAppKind.Store, "", "", "", AppId: id));
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException) { }
                finally { Marshal.FinalReleaseComObject(plain); }
            }
        }
        finally { Marshal.FinalReleaseComObject(items); Marshal.FinalReleaseComObject(folder); }
    }

    private static string ReadAppId(IShellItem2 item)
    {
        var key = AppUserModelId;
        if (item.GetString(ref key, out var raw) == 0 && raw != IntPtr.Zero)
        {
            try { if (Marshal.PtrToStringUni(raw)?.Trim() is { Length: > 0 } id) return id; }
            finally { Marshal.FreeCoTaskMem(raw); }
        }
        // Where the property is not there, the item's own parsing name is the id.
        item.GetDisplayName(ParentRelativeParsing, out var parsing);
        return parsing?.Trim() ?? "";
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
        public PropertyKey(Guid format, uint id) { Format = format; Id = id; }
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
        void GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    // A COM interface in .NET does not carry its base interface's methods, so IShellItem's five are repeated here, and every member before GetString is here to keep the vtable in order.
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
        void GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
        void GetPropertyStore(int flags, ref Guid interfaceId, out IntPtr store);
        void GetPropertyStoreWithCreateObject(int flags, IntPtr creator, ref Guid interfaceId, out IntPtr store);
        void GetPropertyStoreForKeys(IntPtr keys, uint count, int flags, ref Guid interfaceId, out IntPtr store);
        void GetPropertyDescriptionList(ref PropertyKey key, ref Guid interfaceId, out IntPtr list);
        void Update(IntPtr context);
        void GetProperty(ref PropertyKey key, IntPtr value);
        void GetCLSID(ref PropertyKey key, out Guid id);
        void GetFileTime(ref PropertyKey key, out long time);
        void GetInt32(ref PropertyKey key, out int value);
        [PreserveSig] int GetString(ref PropertyKey key, out IntPtr value);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        // The enumerator hands back plain IShellItem pointers; declaring them as anything wider would call past the end of that interface.
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IShellItem item, out uint fetched);
        void Skip(uint count);
        void Reset();
        void Clone([MarshalAs(UnmanagedType.Interface)] out IEnumShellItems copy);
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderItem(ref Guid folder, uint flags, IntPtr token, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);
}
