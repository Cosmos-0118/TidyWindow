using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>The real PC: the registry, the Startup folders, Task Scheduler, the service list and the Store apps' startup tasks.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsStartupSystem : IStartupSystem
{
    internal const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    internal const string StoreRoot = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private const string RepositoryRoot = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";

    // Every Run-style key Windows reads at sign-in. Which user or machine copy is read, and where its on/off record lives, is decided by the source name.
    private static readonly (RegistryHive Hive, StartupScope Scope, string Source)[] RunLocations =
    [
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.Run),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.Run),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.Run32),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.Run32),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.RunOnce),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.RunOnce),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.RunOnce32),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.RunOnce32),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.PolicyRun),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.PolicyRun),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.PolicyRun32),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.PolicyRun32),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.TerminalServerRun),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.TerminalServerRunOnce),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.RunOnceEx),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.RunOnceEx),
        (RegistryHive.CurrentUser, StartupScope.User, StartupLocations.RunOnceEx32),
        (RegistryHive.LocalMachine, StartupScope.Machine, StartupLocations.RunOnceEx32)
    ];

    public StartupPlaces Places { get; } = CreatePlaces();

    private static StartupPlaces CreatePlaces()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return new(windows, profile, [Path.GetTempPath(), Path.Combine(windows, "Temp"), Path.Combine(profile, "Downloads"), Path.Combine(Path.GetDirectoryName(profile) ?? profile, "Public"), Path.Combine(data, "Temp")]);
    }

    public IReadOnlyList<RunValue> RunValues()
    {
        var values = new List<RunValue>();
        foreach (var (hive, scope, source) in RunLocations)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(StartupLocations.PathFor(source)!);
                if (key is null) continue;
                var wow64 = StartupLocations.IsWow64(source);
                if (StartupLocations.IsRunOnceEx(source))
                {
                    // RunOnceEx keeps its programs in numbered subkeys; each value is named "subkey\value" so it can be found again.
                    foreach (var subKey in key.GetSubKeyNames())
                    {
                        using var group = key.OpenSubKey(subKey);
                        if (group is null) continue;
                        foreach (var name in group.GetValueNames())
                            if (StartupLocations.SplitRunOnceEx($"{subKey}\\{name}") is not null && group.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command)
                                values.Add(new(scope, wow64, $"{subKey}\\{name}", command, source, group.GetValueKind(name) == RegistryValueKind.ExpandString));
                    }
                    continue;
                }
                foreach (var name in key.GetValueNames())
                    if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command && name.Length > 0)
                        values.Add(new(scope, wow64, name, command, source, key.GetValueKind(name) == RegistryValueKind.ExpandString));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return values;
    }

    public byte[]? Approved(StartupScope scope, string subKey, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(scope == StartupScope.User ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey($@"{ApprovedPath}\{subKey}");
            return key?.GetValue(name) as byte[];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    // One key open for all of a scan's lookups. It is read fresh for every scan and never kept, so a change made a moment ago is always seen.
    public IReadOnlyDictionary<string, byte[]>? ApprovedAll(StartupScope scope, string subKey)
    {
        try
        {
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            using var root = RegistryKey.OpenBaseKey(scope == StartupScope.User ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey($@"{ApprovedPath}\{subKey}");
            if (key is null) return map;
            foreach (var name in key.GetValueNames())
                if (key.GetValue(name) is byte[] data) map[name] = data;
            return map;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    private static string StartupFolder(StartupScope scope) =>
        Environment.GetFolderPath(scope == StartupScope.User ? Environment.SpecialFolder.Startup : Environment.SpecialFolder.CommonStartup);

    private static FolderItem ItemOf(StartupScope scope, string file)
    {
        var extension = Path.GetExtension(file);
        var (target, arguments) = extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? Shortcut(file)
            : extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ? InternetShortcut(file)
            : (file, "");
        return new(scope, Path.GetFileName(file), file, target, arguments);
    }

    public IReadOnlyList<FolderItem> FolderItems()
    {
        var items = new List<FolderItem>();
        foreach (var scope in new[] { StartupScope.User, StartupScope.Machine })
        {
            var folder = StartupFolder(scope);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                    if (!Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) items.Add(ItemOf(scope, file));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        return items;
    }

    // Looks the file up by name instead of reading the folder, but still returns it under the name the folder itself spells it with.
    public FolderItem? FolderItemFor(StartupScope scope, string fileName)
    {
        var folder = StartupFolder(scope);
        if (string.IsNullOrEmpty(folder) || fileName.Length == 0 || Path.GetFileName(fileName) != fileName || fileName.IndexOfAny(['*', '?']) >= 0
            || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (!Directory.Exists(folder)) return null;
            var file = Directory.EnumerateFiles(folder, fileName).FirstOrDefault(x => Path.GetFileName(x).Equals(fileName, StringComparison.OrdinalIgnoreCase));
            return file is null ? null : ItemOf(scope, file);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException) { return null; }
    }

    // ---- Shortcuts, read straight through the shell's own link object: a script host would cost far more than the read itself ----

    internal static (string Target, string Arguments) Shortcut(string file)
    {
        var (target, arguments, _) = ShortcutDetails(file);
        return (target, arguments);
    }

    /// <summary>What a shortcut starts, with what and from which folder. Empty text for anything it cannot read.</summary>
    internal static (string Target, string Arguments, string WorkingDirectory) ShortcutDetails(string file)
    {
        string target = "", arguments = "", folder = "";
        ShellLink? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(file, 0);
            var shell = (IShellLinkW)link;
            var path = new StringBuilder(1024);
            shell.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            var args = new StringBuilder(2048);
            shell.GetArguments(args, args.Capacity);
            var work = new StringBuilder(1024);
            shell.GetWorkingDirectory(work, work.Capacity);
            target = path.ToString();
            arguments = args.ToString();
            folder = work.ToString();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or UnauthorizedAccessException) { }
        finally { if (link is not null) Marshal.FinalReleaseComObject(link); }
        // A shortcut an installer advertises names no file, or only the installer's cache, until Windows Installer is asked where the component really is.
        if ((target.Length == 0 || target.Contains(@"\Windows\Installer\", StringComparison.OrdinalIgnoreCase)) && AdvertisedTarget(file) is { Length: > 0 } real) target = real;
        return (target, arguments, folder);
    }

    private static string AdvertisedTarget(string file)
    {
        try
        {
            StringBuilder product = new(39), feature = new(39), component = new(39);
            if (MsiGetShortcutTargetW(file, product, feature, component) != 0 || component.Length == 0) return "";
            var path = new StringBuilder(1024);
            var size = path.Capacity;
            // 3 and 4 are "installed here" and "installed from the source"; anything else names nothing to run.
            var state = MsiGetComponentPathW(product.ToString(), component.ToString(), path, ref size);
            var found = path.ToString();
            // A component can also point at a registry key; only a file path with a drive letter counts.
            return state is 3 or 4 && found.Length > 3 && found[1] == ':' && found[2] == '\\' ? found : "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return ""; }
    }

    /// <summary>Writes a shell shortcut. Used only for a shortcut TidyWindow itself builds into the Startup folder.</summary>
    internal static void SaveShortcut(string file, StartupShortcut shortcut)
    {
        ShellLink? link = null;
        try
        {
            link = new ShellLink();
            var shell = (IShellLinkW)link;
            shell.SetPath(shortcut.Target);
            if (shortcut.Arguments.Length > 0) shell.SetArguments(shortcut.Arguments);
            if (shortcut.WorkingDirectory.Length > 0) shell.SetWorkingDirectory(shortcut.WorkingDirectory);
            if (shortcut.Description.Length > 0) shell.SetDescription(shortcut.Description);
            shell.SetShowCmd(shortcut.ShowCmd is 3 or 7 ? shortcut.ShowCmd : 1);
            ((IPersistFile)link).Save(file, true);
        }
        finally { if (link is not null) Marshal.FinalReleaseComObject(link); }
    }

    private static (string Target, string Arguments) InternetShortcut(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 64 * 1024) return ("", "");
            return InternetShortcutTarget(File.ReadLines(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ("", ""); }
    }

    /// <summary>
    /// What an Internet shortcut (.url) opens. A link to a file is that file; any other link (a game store's address, a web page) names no program, so it comes back as the arguments only
    /// and the shortcut file itself stands for it.
    /// </summary>
    internal static (string Target, string Arguments) InternetShortcutTarget(IEnumerable<string> lines)
    {
        var inside = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inside = line.Equals("[InternetShortcut]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inside || !line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) continue;
            var url = line[4..].Trim();
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile) return (uri.LocalPath, "");
            return ("", url);
        }
        return ("", "");
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetShortcutTargetW(string shortcut, StringBuilder product, StringBuilder feature, StringBuilder component);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref int size);

    // ---- Scheduled tasks ----
    // Task Scheduler is read through its own interfaces, not a script object: a task's whole definition arrives as one piece of text, where a script
    // object would cost a call for every detail of it. Only tasks that could start at sign-in, at boot or on a schedule are read any further.

    // Reading a task's definition is slow and a PC has hundreds, so the folders are read side by side, each reader with its own connection.
    // Results are put back in folder order, so the list is the same one a single reader would give.
    public (IReadOnlyList<ScheduledStartup> Tasks, int WindowsOwned) Tasks()
    {
        try
        {
            var folders = new List<string>();
            var service = ConnectService();
            try
            {
                var root = service.GetFolder("\\");
                try { ListFolders(root, folders); }
                finally { Release(root); }
            }
            finally { Release(service); }
            var results = new (List<ScheduledStartup> Found, int Owned)[folders.Count];
            Parallel.For(0, folders.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
                () => ConnectService(),
                (index, _, reader) =>
                {
                    var found = new List<ScheduledStartup>();
                    var owned = 0;
                    ITaskFolder? folder = null;
                    try
                    {
                        folder = reader.GetFolder(folders[index]);
                        ReadFolder(folder, found, ref owned);
                    }
                    catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException or InvalidCastException) { }
                    finally { Release(folder); }
                    results[index] = (found, owned);
                    return reader;
                },
                reader => Release(reader));
            return ([.. results.SelectMany(x => x.Found)], results.Sum(x => x.Owned));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or AggregateException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return TasksOneByOne(); }
    }

    private static ITaskService ConnectService()
    {
        var type = Type.GetTypeFromCLSID(new Guid("0F87369F-A4E5-4CFC-BD3E-73E6154572DD")) ?? throw new InvalidOperationException("Task Scheduler is not available.");
        var service = (ITaskService)Activator.CreateInstance(type)!;
        try { service.Connect(null, null, null, null); }
        catch { Release(service); throw; }
        return service;
    }

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
    }

    private static void ListFolders(ITaskFolder folder, List<string> into)
    {
        into.Add(folder.get_Path());
        var children = folder.GetFolders(0);
        try
        {
            var count = children.get_Count();
            for (var i = 1; i <= count; i++)
            {
                var child = children.get_Item(i);
                try { ListFolders(child, into); }
                finally { Release(child); }
            }
        }
        finally { Release(children); }
    }

    private static void ReadFolder(ITaskFolder folder, List<ScheduledStartup> found, ref int owned)
    {
        var tasks = folder.GetTasks(1);
        try
        {
            var count = tasks.get_Count();
            for (var i = 1; i <= count; i++)
            {
                IRegisteredTask? task = null;
                var inWindows = false;
                try
                {
                    task = tasks.get_Item(i);
                    var path = task.get_Path();
                    inWindows = InWindowsTaskFolder(path);
                    // Windows' own folder is read like any other: whether a task there is really Windows' is decided by the program it runs, which the scan looks at.
                    // Tasks that never start at sign-in or boot are counted here, since the scan never sees them.
                    if (ReadTaskXml(path, task.get_Xml()) is { } item) found.Add(item);
                    else if (inWindows) owned++;
                }
                // A task deleted while the list is being read is simply not there any more.
                catch (Exception ex) when (ex is COMException or IOException or InvalidCastException) { if (inWindows) owned++; }
                finally { Release(task); }
            }
        }
        finally { Release(tasks); }
    }

    private static bool InWindowsTaskFolder(string path) => path.StartsWith(WindowsTaskFolder + @"\", StringComparison.OrdinalIgnoreCase);

    // The way it was read before: through a script object. Used when the interfaces above cannot be reached.
    private static (IReadOnlyList<ScheduledStartup> Tasks, int WindowsOwned) TasksOneByOne()
    {
        var found = new List<ScheduledStartup>();
        var owned = 0;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (found, 0);
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            Walk(service.GetFolder("\\"), found, ref owned);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        return (found, owned);
    }

    private static void Walk(dynamic folder, List<ScheduledStartup> found, ref int owned)
    {
        foreach (var task in folder.GetTasks(1))
        {
            var inWindows = false;
            try
            {
                string path = task.Path;
                inWindows = InWindowsTaskFolder(path);
                if (ReadTaskXml(path, (string)task.Xml) is { } item) found.Add(item);
                else if (inWindows) owned++;
            }
            catch (Exception ex) when (ex is COMException or IOException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { if (inWindows) owned++; }
        }
        foreach (var child in folder.GetFolders(0)) Walk(child, found, ref owned);
    }

    // The words that could make a task start at sign-in, at boot or on a schedule. Almost all of Windows' own tasks have none of them, and checking is far quicker than reading the XML.
    private static readonly string[] SignInWords = ["LogonTrigger", "BootTrigger", "SessionStateChangeTrigger", "EventTrigger"];
    private static readonly string[] ScheduleWords = ["CalendarTrigger", "TimeTrigger", "IdleTrigger"];

    /// <summary>The one place a task's definition is turned into a record, for the whole list and for a single task, so the two can never disagree. Null when it never starts at sign-in, at boot, on unlock or (outside Windows' own folder) on a schedule.</summary>
    internal static ScheduledStartup? ReadTaskXml(string path, string xml)
    {
        var inWindows = InWindowsTaskFolder(path);
        if (xml.Length == 0 || xml.Length > StartupGuard.LargestTaskDefinition) return null;
        var possible = false;
        foreach (var word in SignInWords) if (xml.Contains(word, StringComparison.Ordinal)) { possible = true; break; }
        if (!possible && !inWindows) foreach (var word in ScheduleWords) if (xml.Contains(word, StringComparison.Ordinal)) { possible = true; break; }
        return possible ? ParseTask(path, xml, inWindows) : null;
    }

    private static ScheduledStartup? ParseTask(string path, string xml, bool inWindows)
    {
        var settings = new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = StartupGuard.LargestTaskDefinition,
            IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true
        };
        string description = "", author = "", program = "", arguments = "", userId = "", groupId = "";
        var enabled = true;
        var execs = 0;
        bool logon = false, boot = false, unlock = false, recurring = false, elevated = false;
        // The trigger being read: its kind, whether it is switched on, and the details that decide what it means.
        string trigger = "", stateChange = "", subscription = "";
        var triggerOn = true;
        // The shortest wait among the sign-in, boot and unlock triggers that are on, in seconds (-1 until one is seen).
        var delay = -1;
        var triggerDelay = 0;

        void EndTrigger()
        {
            if (trigger.Length == 0) return;
            // A trigger that is switched off never fires, whatever it is for.
            if (triggerOn)
            {
                if (trigger is "LogonTrigger" or "BootTrigger" or "SessionStateChangeTrigger" && (trigger != "SessionStateChangeTrigger" || stateChange is "SessionUnlock" or "ConsoleConnect" or "RemoteConnect"))
                    delay = delay < 0 ? triggerDelay : Math.Min(delay, triggerDelay);
                switch (trigger)
                {
                    case "LogonTrigger": logon = true; break;
                    case "BootTrigger": boot = true; break;
                    // Connecting to the console or a remote session is how some apps ask to start at sign-in; unlocking is how others ask to start when the person comes back.
                    case "SessionStateChangeTrigger":
                        logon |= stateChange is "ConsoleConnect" or "RemoteConnect";
                        unlock |= stateChange == "SessionUnlock";
                        break;
                    // Event 7001 from Winlogon is "a user signed in".
                    case "EventTrigger": logon |= subscription.Contains("Winlogon", StringComparison.OrdinalIgnoreCase) && subscription.Contains("7001", StringComparison.Ordinal); break;
                    // Windows' own maintenance runs on schedules all day; only other companies' tasks (updaters, monitors) are of interest. A schedule that is switched on counts, repeating or not.
                    case "CalendarTrigger" or "TimeTrigger" or "IdleTrigger": recurring |= !inWindows; break;
                }
            }
            trigger = stateChange = subscription = ""; triggerOn = true; triggerDelay = 0;
        }

        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml), settings);
            var names = new string[64];
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == System.Xml.XmlNodeType.EndElement)
                {
                    if (reader.Depth == 1 && reader.LocalName == "Triggers") EndTrigger();
                    reader.Read();
                    continue;
                }
                if (reader.NodeType != System.Xml.XmlNodeType.Element) { reader.Read(); continue; }
                var depth = reader.Depth;
                if (depth >= names.Length) return null;
                var name = reader.LocalName;
                names[depth] = name;
                var section = depth >= 1 ? names[1] : "";
                string? text = null;
                switch (depth)
                {
                    case 2 when section == "Triggers":
                        EndTrigger();
                        trigger = name;
                        break;
                    case 3 when section == "Triggers" && name is "Enabled" or "StateChange" or "Subscription" or "Delay":
                        text = ReadText(reader);
                        if (name == "Enabled") triggerOn = !text.Equals("false", StringComparison.OrdinalIgnoreCase);
                        else if (name == "StateChange") stateChange = text.Trim();
                        else if (name == "Delay") triggerDelay = Seconds(text);
                        else subscription = text;
                        break;
                    case 2 when section == "RegistrationInfo" && name is "Author" or "Description":
                        text = ReadText(reader);
                        if (name == "Author") author = text.Trim(); else description = text.Trim();
                        break;
                    case 2 when section == "Settings" && name == "Enabled":
                        enabled = !ReadText(reader).Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
                        text = "";
                        break;
                    case 3 when section == "Principals" && names[2] == "Principal" && name is "UserId" or "GroupId" or "RunLevel":
                        text = ReadText(reader).Trim();
                        if (name == "UserId") userId = text;
                        else if (name == "GroupId") groupId = text;
                        else elevated = text.Equals("HighestAvailable", StringComparison.OrdinalIgnoreCase);
                        break;
                    case 2 when section == "Actions" && name == "Exec":
                        execs++;
                        break;
                    case 3 when section == "Actions" && names[2] == "Exec" && execs == 1 && name is "Command" or "Arguments":
                        text = ReadText(reader);
                        if (name == "Command") program = text.Trim(); else arguments = text.Trim();
                        break;
                }
                // Reading an element's text already moved on to what follows it.
                if (text is null) reader.Read();
            }
            EndTrigger();
        }
        catch (System.Xml.XmlException) { return null; }
        // A scheduled task that names no program (such as Windows' SoftLanding COM handlers) is not a program running on a schedule.
        if (program.Length == 0) recurring = false;
        if (!logon && !boot && !unlock && !recurring) return null;
        var split = path.LastIndexOf('\\');
        var runAs = userId.Length > 0 ? userId : groupId;
        return new(path, path[(split + 1)..], description, author, enabled, program, arguments, logon, boot, runAs, unlock, recurring, Math.Max(delay, 0), elevated);
    }

    /// <summary>A Task Scheduler duration such as PT30S, PT2M or PT1H30M, in whole seconds (0 when it is not one).</summary>
    internal static int Seconds(string duration)
    {
        var match = DurationText().Match(duration.Trim());
        if (!match.Success) return 0;
        long total = 0;
        long Part(string group) => match.Groups[group].Success ? long.Parse(match.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        try { total = checked(Part("d") * 86400 + Part("h") * 3600 + Part("m") * 60 + Part("s")); }
        catch (OverflowException) { return 0; }
        return (int)Math.Min(total, int.MaxValue);
    }

    [GeneratedRegex(@"^P(?:(?<d>\d{1,6})D)?(?:T(?:(?<h>\d{1,6})H)?(?:(?<m>\d{1,6})M)?(?:(?<s>\d{1,6})S)?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationText();

    private static string ReadText(System.Xml.XmlReader reader) => reader.IsEmptyElement ? ReadEmpty(reader) : reader.ReadElementContentAsString();

    private static string ReadEmpty(System.Xml.XmlReader reader) { reader.Read(); return ""; }

    public ScheduledStartup? TaskAt(string path)
    {
        if (path.Length < 2 || path[0] != '\\' || path.Length > 240) return null;
        ITaskService? service = null;
        ITaskFolder? folder = null;
        IRegisteredTask? task = null;
        try
        {
            service = ConnectService();
            var split = path.LastIndexOf('\\');
            folder = service.GetFolder(split == 0 ? "\\" : path[..split]);
            task = folder.GetTask(path[(split + 1)..]);
            return ReadTaskXml(task.get_Path(), task.get_Xml());
        }
        // Task Scheduler's "no such task" arrives as a FileNotFoundException, which is an IOException, not as a COMException.
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException or ArgumentException or InvalidCastException) { return null; }
        finally { Release(task); Release(folder); Release(service); }
    }

    [ComImport, Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskService
    {
        [return: MarshalAs(UnmanagedType.Interface)] ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
        [return: MarshalAs(UnmanagedType.Interface)] object GetRunningTasks(int flags);
        [return: MarshalAs(UnmanagedType.Interface)] object NewTask(uint flags);
        void Connect([In, MarshalAs(UnmanagedType.Struct)] object? server, [In, MarshalAs(UnmanagedType.Struct)] object? user, [In, MarshalAs(UnmanagedType.Struct)] object? domain, [In, MarshalAs(UnmanagedType.Struct)] object? password);
    }

    [ComImport, Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskFolder
    {
        [return: MarshalAs(UnmanagedType.BStr)] string get_Name();
        [return: MarshalAs(UnmanagedType.BStr)] string get_Path();
        [return: MarshalAs(UnmanagedType.Interface)] ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
        [return: MarshalAs(UnmanagedType.Interface)] ITaskFolderCollection GetFolders(int flags);
        [return: MarshalAs(UnmanagedType.Interface)] ITaskFolder CreateFolder([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] object? security);
        void DeleteFolder([MarshalAs(UnmanagedType.BStr)] string name, int flags);
        [return: MarshalAs(UnmanagedType.Interface)] IRegisteredTask GetTask([MarshalAs(UnmanagedType.BStr)] string path);
        [return: MarshalAs(UnmanagedType.Interface)] IRegisteredTaskCollection GetTasks(int flags);
    }

    [ComImport, Guid("79184A66-8664-423F-97F1-637356A5D812"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskFolderCollection
    {
        int get_Count();
        [return: MarshalAs(UnmanagedType.Interface)] ITaskFolder get_Item([In, MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport, Guid("86627EB4-42A7-41E4-A4D9-AC33A72F2D52"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IRegisteredTaskCollection
    {
        int get_Count();
        [return: MarshalAs(UnmanagedType.Interface)] IRegisteredTask get_Item([In, MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport, Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IRegisteredTask
    {
        [return: MarshalAs(UnmanagedType.BStr)] string get_Name();
        [return: MarshalAs(UnmanagedType.BStr)] string get_Path();
        int get_State();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_Enabled();
        void put_Enabled([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
        [return: MarshalAs(UnmanagedType.Interface)] object Run([In, MarshalAs(UnmanagedType.Struct)] object? parameters);
        [return: MarshalAs(UnmanagedType.Interface)] object RunEx([In, MarshalAs(UnmanagedType.Struct)] object? parameters, int flags, int sessionId, [MarshalAs(UnmanagedType.BStr)] string? user);
        [return: MarshalAs(UnmanagedType.Interface)] object GetInstances(int flags);
        double get_LastRunTime();
        int get_LastTaskResult();
        int get_NumberOfMissedRuns();
        double get_NextRunTime();
        [return: MarshalAs(UnmanagedType.Interface)] object get_Definition();
        [return: MarshalAs(UnmanagedType.BStr)] string get_Xml();
    }

    // Windows' own tasks live here. Most are left out of the list, but a task here whose program is not Windows' (a driver helper, or unwanted software hiding among them) is kept.
    // The rest of \Microsoft (Office, Visual Studio...) holds ordinary programs' tasks.
    internal const string WindowsTaskFolder = StartupLocations.WindowsTaskFolder;

    public IReadOnlyList<ServiceFacts> Services()
    {
        var services = new List<ServiceFacts>();
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var list = root.OpenSubKey(ServicesPath);
            if (list is null) return services;
            foreach (var name in list.GetSubKeyNames())
            {
                try
                {
                    using var key = list.OpenSubKey(name);
                    // Drivers have no 0x30 bits; per-user services (0xC0) are made fresh for each person at sign-in, so neither is a startup item and neither is read any further.
                    if (key is null || key.GetValue("Type") is not int type || (type & 0x30) == 0 || (type & 0xC0) != 0) continue;
                    var start = key.GetValue("Start") as int? ?? 3;
                    var depends = key.GetValue("DependOnService") as string[] ?? [];
                    var image = Text(key, "ImagePath");
                    // Windows starts a service with a trigger when its event happens, even when the start type is Manual.
                    using var trigger = key.OpenSubKey("TriggerInfo");
                    var triggered = trigger is not null;
                    var library = "";
                    if (image.Contains("svchost", StringComparison.OrdinalIgnoreCase))
                    {
                        using var parameters = key.OpenSubKey("Parameters");
                        library = parameters is null ? "" : Text(parameters, "ServiceDll");
                    }
                    services.Add(new(name, Text(key, "DisplayName"), Text(key, "Description"), image, type, start, key.GetValue("DelayedAutostart") as int? == 1, Text(key, "ObjectName"), depends, triggered, library));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return services;
    }

    private static string Text(RegistryKey key, string name) => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";

    public IReadOnlyList<StoreStartup> StoreTasks() => ReadStoreTasks(null, null);

    public StoreStartup? StoreTaskFor(string family, string taskId) => ReadStoreTasks(family, taskId).FirstOrDefault();

    // One reader for both the whole list and a single task, so the two can never disagree. It has two sources: the startup tasks Windows has recorded for this person
    // (an app they have switched on or off at least once), and the ones installed packages declare in their manifests that nobody has touched yet, which are listed
    // as the manifest leaves them.
    private static List<StoreStartup> ReadStoreTasks(string? onlyFamily, string? onlyTask)
    {
        var tasks = new List<StoreStartup>();
        try
        {
            var (registered, listKnown) = RegisteredPackages(onlyFamily);
            // Where a family has several versions installed, the newest is the one that runs.
            var latest = registered.Where(x => FamilyOf(x.Key).Length > 0).GroupBy(x => FamilyOf(x.Key), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.OrderByDescending(p => p.Key, StringComparer.OrdinalIgnoreCase).First(), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var root = Registry.CurrentUser.OpenSubKey(StoreRoot);
            if (root is not null)
                foreach (var family in root.GetSubKeyNames())
                {
                    if (onlyFamily is not null && !family.Equals(onlyFamily, StringComparison.OrdinalIgnoreCase)) continue;
                    using var package = root.OpenSubKey(family);
                    if (package is null) continue;
                    // Uninstalling a Store app leaves its startup task behind. When Windows knows the packages of this user and none belongs to the family, the app is gone.
                    (string Key, string Root, string DisplayName)? current = latest.TryGetValue(family, out var found) ? found : null;
                    if (listKnown && current is null) continue;
                    using var schema = package.OpenSubKey("Schemas");
                    var full = current?.Key ?? schema?.GetValue("PackageFullName") as string ?? "";
                    Manifest? manifest = null;
                    foreach (var id in package.GetSubKeyNames())
                    {
                        if (onlyTask is not null && !id.Equals(onlyTask, StringComparison.OrdinalIgnoreCase)) continue;
                        using var task = package.OpenSubKey(id);
                        if (task?.GetValue("State") is not int state) continue;
                        manifest ??= ReadManifest(full, current?.Root);
                        seen.Add($"{family}|{id}");
                        tasks.Add(new(family, id, state, full, StoreDisplayName(full, current?.DisplayName ?? "", manifest, id), manifest.Publisher, manifest.ExecutableFor(id)));
                    }
                }

            // Packages that declare a startup task nobody has switched yet. A quick look for the word in the manifest rules most packages out before any of it is parsed.
            if (listKnown)
            {
                var declared = new System.Collections.Concurrent.ConcurrentBag<StoreStartup>();
                Parallel.ForEach(latest, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) }, entry =>
                {
                    var (family, package) = (entry.Key, entry.Value);
                    if (!HasStartupTask(package.Key, package.Root)) return;
                    var manifest = ReadManifest(package.Key, package.Root);
                    foreach (var (id, enabledByDefault) in manifest.Declared)
                    {
                        if (onlyTask is not null && !id.Equals(onlyTask, StringComparison.OrdinalIgnoreCase)) continue;
                        if (seen.Contains($"{family}|{id}")) continue;
                        declared.Add(new(family, id, enabledByDefault ? 2 : 0, package.Key, StoreDisplayName(package.Key, package.DisplayName, manifest, id), manifest.Publisher, manifest.ExecutableFor(id)));
                    }
                });
                tasks.AddRange(declared.OrderBy(x => x.Family, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.TaskId, StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return tasks;
    }

    // Windows keeps the already-translated app name next to the package; the manifest may only hold a reference to a resource.
    // A package with several startup tasks names each one itself when it can, so its tasks are not all listed under one name.
    private static string StoreDisplayName(string full, string registeredName, Manifest manifest, string taskId)
    {
        var own = manifest.TaskNames.GetValueOrDefault(taskId, "");
        if (manifest.Declared.Count > 1 && own.Length > 0) return own;
        return ResolveName(full, registeredName) is { Length: > 0 } cached ? cached : manifest.DisplayName.Length > 0 ? manifest.DisplayName : own;
    }

    // The packages registered for this user: full name, folder and the name Windows shows. Known is false when Windows' list cannot be read, or is empty.
    // With a family only that family's packages are opened, since the rest are not wanted.
    private static (List<(string Key, string Root, string DisplayName)> Packages, bool Known) RegisteredPackages(string? onlyFamily)
    {
        var list = new List<(string, string, string)>();
        var known = false;
        try
        {
            using var repository = Registry.CurrentUser.OpenSubKey(RepositoryRoot);
            if (repository is null) return (list, false);
            var names = repository.GetSubKeyNames();
            known = names.Length > 0;
            foreach (var name in names)
            {
                if (onlyFamily is not null && !InFamily(name, onlyFamily)) continue;
                using var key = repository.OpenSubKey(name);
                list.Add((name, key?.GetValue("PackageRootFolder") as string ?? "", key?.GetValue("DisplayName") as string ?? ""));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return (list, known);
    }

    /// <summary>Whether this person has the package that owns a family installed, which is what lets a startup task be switched for the first time.</summary>
    internal static bool IsRegisteredFamily(string family) => RegisteredPackages(family).Packages.Count > 0;

    // A package full name is "Name_Version_Architecture_ResourceId_PublisherId"; its family is "Name_PublisherId".
    private static bool InFamily(string fullName, string family)
    {
        var split = family.LastIndexOf('_');
        return split > 0 && fullName.StartsWith(family[..split] + "_", StringComparison.OrdinalIgnoreCase) && fullName.EndsWith(family[split..], StringComparison.OrdinalIgnoreCase);
    }

    private static string FamilyOf(string fullName)
    {
        var parts = fullName.Split('_');
        return parts.Length >= 3 && parts[0].Length > 0 && parts[^1].Length > 0 ? $"{parts[0]}_{parts[^1]}" : "";
    }

    private sealed record Manifest(string DisplayName, string Publisher, string Folder, IReadOnlyDictionary<string, string> Executables, string Main = "", IReadOnlyDictionary<string, string>? Names = null,
        IReadOnlyDictionary<string, bool>? Declares = null)
    {
        public IReadOnlyDictionary<string, string> TaskNames => Names ?? new Dictionary<string, string>();
        /// <summary>Every startup task the package declares, and whether it starts switched on.</summary>
        public IReadOnlyDictionary<string, bool> Declared => Declares ?? new Dictionary<string, bool>();
        // A startup task that names no program belongs to the package's main app.
        public string ExecutableFor(string taskId) => Folder.Length > 0 && (Executables.TryGetValue(taskId, out var exe) ? exe : Main) is { Length: > 0 } found ? Path.Combine(Folder, found) : "";
    }

    // What was read from a manifest stays valid for as long as the file keeps its time stamp, so only the first scan after an install or an update reads it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Package, long Stamp), Manifest> Manifests = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Package, long Stamp), bool> StartupMarkers = new();

    private static string? ManifestFile(string packageFullName, string? packageRoot)
    {
        if (packageFullName.Length == 0 || packageFullName.IndexOfAny(['\\', '/']) >= 0) return null;
        var folder = !string.IsNullOrWhiteSpace(packageRoot) ? packageRoot : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", packageFullName);
        return Path.Combine(folder, "AppxManifest.xml");
    }

    private static bool HasStartupTask(string packageFullName, string? packageRoot)
    {
        if (ManifestFile(packageFullName, packageRoot) is not { } file) return false;
        try
        {
            if (!File.Exists(file)) return false;
            return StartupMarkers.GetOrAdd((packageFullName, File.GetLastWriteTimeUtc(file).Ticks), _ => File.ReadAllText(file).Contains("StartupTask", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static Manifest ReadManifest(string packageFullName, string? packageRoot = null)
    {
        var none = new Manifest("", "", "", new Dictionary<string, string>());
        if (ManifestFile(packageFullName, packageRoot) is not { } file) return none;
        try
        {
            if (!File.Exists(file)) return none;
            var key = (packageFullName, File.GetLastWriteTimeUtc(file).Ticks);
            if (Manifests.TryGetValue(key, out var cached)) return cached;
            XDocument? document;
            // Read strictly: a manifest holds no document type definition, and the administrator helper reads these too.
            using (var stream = File.OpenRead(file)) document = StartupGuard.ReadXml(new StreamReader(stream), 8 << 20);
            if (document is null) return none;
            var folder = Path.GetDirectoryName(file) ?? "";
            var properties = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "Properties");
            string Read(string name) => properties?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value ?? "";
            string Resolve(string text) => ResolveName(packageFullName, text);
            var display = Resolve(Read("DisplayName"));
            // The name shown on the app's tile is often the one that resolves when the package's own name is only a resource reference.
            if (display.Length == 0 && document.Descendants().FirstOrDefault(x => x.Name.LocalName == "VisualElements")?.Attribute("DisplayName")?.Value is { Length: > 0 } tile) display = Resolve(tile);
            var publisher = Resolve(Read("PublisherDisplayName"));
            var executables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var declared = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var task in document.Descendants().Where(x => x.Name.LocalName == "StartupTask"))
            {
                if (task.Attribute("TaskId")?.Value is not { } id) continue;
                declared[id] = string.Equals(task.Attribute("Enabled")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                // The program is named on the task itself, or on the extension that holds it (uap5:Extension Executable="app\Tool.exe").
                if ((task.Attribute("Executable") ?? task.Parent?.Attribute("Executable"))?.Value is { } exe) executables[id] = exe;
                if (task.Attribute("DisplayName")?.Value is { Length: > 0 } taskName && Resolve(taskName) is { Length: > 0 } shown) names[id] = shown;
            }
            var main = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "Application")?.Attribute("Executable")?.Value ?? "";
            return Manifests[key] = new(display, publisher, folder, executables, main, names, declared);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { return none; }
    }

    // "ms-resource:AppName" points into the package's own resources and "@{package?...}" is Windows' form of the same; both are looked up, and a name that cannot be read is left blank.
    private static string ResolveName(string packageFullName, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return "";
        var candidates = new List<string>();
        if (text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) && packageFullName.Length > 0)
        {
            candidates.Add($"@{{{packageFullName}?{text}}}");
            // A package whose resources are not in the default map (Windows Terminal's are not) only answers to the long form of a short name.
            var name = text["ms-resource:".Length..];
            if (name.Length > 0 && name.IndexOf('/') < 0) candidates.Add($"@{{{packageFullName}?ms-resource:///resources/{name}}}");
        }
        else candidates.Add(text);
        foreach (var candidate in candidates)
        {
            var found = LoadIndirect(candidate);
            if (found.Length > 0 && found[0] != '@' && !found.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return found;
        }
        return "";
    }

    public IReadOnlyList<string> Subfolders(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    /// <summary>Reads the text a resource reference such as <c>@%SystemRoot%\system32\x.dll,-101</c> or <c>@{package?ms-resource:Name}</c> points to; returns the text unchanged when it cannot.</summary>
    public string Localize(string text) => LoadIndirect(text);

    private static string LoadIndirect(string text)
    {
        if (text.Length == 0 || text[0] != '@') return text;
        var buffer = new StringBuilder(512);
        try { return SHLoadIndirectString(text, buffer, (uint)buffer.Capacity, IntPtr.Zero) == 0 && buffer.Length > 0 ? buffer.ToString() : text; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return text; }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, uint size, IntPtr reserved);

    public IReadOnlyList<WindowsSetting> WindowsSettings()
    {
        var settings = new List<WindowsSetting>();
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var logon = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            if (logon is not null)
            {
                settings.Add(new("Winlogon.Shell", "Windows desktop (Shell)", Text(logon, "Shell"), "explorer.exe", @"HKLM\...\Winlogon"));
                settings.Add(new("Winlogon.Userinit", "Sign-in program (Userinit)", Text(logon, "Userinit"), Path.Combine(Environment.SystemDirectory, "userinit.exe") + ",", @"HKLM\...\Winlogon"));
                if (Text(logon, "Taskman") is { Length: > 0 } taskman) settings.Add(new("Winlogon.Taskman", "Replacement Task Manager (Taskman)", taskman, "", @"HKLM\...\Winlogon"));
            }
            using var windows = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows");
            if (windows is not null && Text(windows, "AppInit_DLLs") is { Length: > 0 } appInit)
                settings.Add(new("Windows.AppInit", "Libraries loaded into every program (AppInit_DLLs)", appInit, "", @"HKLM\...\Windows"));
            using var windows32 = root.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows");
            if (windows32 is not null && Text(windows32, "AppInit_DLLs") is { Length: > 0 } appInit32)
                settings.Add(new("Windows.AppInit32", "Libraries loaded into every 32-bit program (AppInit_DLLs)", appInit32, "", @"HKLM\...\WOW6432Node\...\Windows"));
            using var policies = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            if (policies is not null && Text(policies, "Shell") is { Length: > 0 } policyShell)
                settings.Add(new("Policies.System.Shell", "Desktop program set by policy (Shell)", policyShell, "", @"HKLM\...\Policies\System"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }

        // The same settings exist per user and need no administrator rights to change, so they are a favourite hiding place. Normally they are empty, and only shown when they are not.
        try
        {
            using var logon = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            if (logon is not null)
            {
                if (Text(logon, "Shell") is { Length: > 0 } shell) settings.Add(new("User.Winlogon.Shell", "Your own desktop program (Shell)", shell, "", @"HKCU\...\Winlogon", StartupScope.User));
                if (Text(logon, "Userinit") is { Length: > 0 } userinit) settings.Add(new("User.Winlogon.Userinit", "Your own sign-in program (Userinit)", userinit, "", @"HKCU\...\Winlogon", StartupScope.User));
            }
            using var windows = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows");
            if (windows is not null)
            {
                if (Text(windows, "Load") is { Length: > 0 } load) settings.Add(new("User.Windows.Load", "Program started for you at sign-in (Load)", load, "", @"HKCU\...\Windows", StartupScope.User));
                if (Text(windows, "Run") is { Length: > 0 } run) settings.Add(new("User.Windows.Run", "Program started for you at sign-in (Run)", run, "", @"HKCU\...\Windows", StartupScope.User));
            }
            // Runs in front of every command prompt that opens, so it is another place for something to start without being asked.
            using var processor = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Command Processor");
            if (processor is not null && Text(processor, "AutoRun") is { Length: > 0 } autoRun)
                settings.Add(new("User.CommandProcessor.AutoRun", "Command run with every command prompt (AutoRun)", autoRun, "", @"HKCU\...\Command Processor", StartupScope.User));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return settings;
    }

    // Checking a signature is by far the slowest thing a scan does and the answer only changes when the file does, so it is kept for as long as
    // the file keeps the same size and time stamp (and for a few minutes at most), which makes every scan after the first nearly free.
    private sealed record Described(long Length, long Ticks, long Stamp, FileFacts Facts);
    private static readonly long CacheLife = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Described> described = new(StringComparer.OrdinalIgnoreCase);

    private bool Fresh(string path, FileInfo file, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Described? hit) =>
        described.TryGetValue(path, out hit) && hit.Length == file.Length && hit.Ticks == file.LastWriteTimeUtc.Ticks && Environment.TickCount64 - hit.Stamp < CacheLife;

    public FileFacts Describe(string path)
    {
        try
        {
            var file = new FileInfo(path);
            // A shortcut can open a folder, and a folder that is there is not a missing file.
            if (!file.Exists) return Directory.Exists(path) ? new(true, "", "", "", StartupTrust.Unknown) : new(false, "", "", "", StartupTrust.Unknown);
            if (Fresh(path, file, out var hit)) return hit.Facts;
            var info = FileVersionInfo.GetVersionInfo(path);
            var (trust, signer) = Verify(path);
            var facts = new FileFacts(true, Clean(info.CompanyName), Clean(info.FileDescription), Clean(info.ProductName), trust, signer);
            described[path] = new(file.Length, file.LastWriteTimeUtc.Ticks, Environment.TickCount64, facts);
            return facts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return new(FileExists(path), "", "", "", StartupTrust.Unknown); }
    }

    // Signature checks wait on the disk and the certificate store, so they overlap well. The results land in the same cache Describe reads.
    public void Warm(IReadOnlyCollection<string> paths)
    {
        if (paths.Count < 2) return;
        try
        {
            Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) }, path => Describe(path));
        }
        catch (AggregateException) { }
    }

    // What Windows does with a file's own details, without the slow signature check.
    public string Company(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return "";
            return Fresh(path, file, out var hit) ? hit.Facts.Company : Clean(FileVersionInfo.GetVersionInfo(path).CompanyName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
    }

    private static string Clean(string? text) => text?.Trim() ?? "";

    // Reading the Installed apps list means opening hundreds of registry keys, and it only names companies, so a scan or two close together share one read.
    private static readonly long InstalledLife = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
    private readonly object installedGate = new();
    private IReadOnlyList<UninstallEntry>? installed;
    private long installedAt;

    public IReadOnlyList<UninstallEntry> InstalledPrograms()
    {
        lock (installedGate)
        {
            if (installed is null || Environment.TickCount64 - installedAt > InstalledLife)
            {
                installed = new WindowsInstallSystem().Entries();
                installedAt = Environment.TickCount64;
            }
            return installed;
        }
    }

    private readonly Dictionary<string, string> packagePublishers = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\\WindowsApps\\([^\\]+)\\", RegexOptions.IgnoreCase)]
    private static partial Regex PackageFolder();

    public string PackagePublisher(string exePath)
    {
        if (PackageFolder().Match(exePath) is not { Success: true } match) return "";
        var package = match.Groups[1].Value;
        lock (packagePublishers)
        {
            if (!packagePublishers.TryGetValue(package, out var publisher)) packagePublishers[package] = publisher = ReadManifest(package).Publisher;
            return publisher;
        }
    }

    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);
    public bool DirectoryExists(string path) { try { return Directory.Exists(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; } }

    public string CurrentUserId
    {
        get
        {
            try { return System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? ""; }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { return ""; }
        }
    }
    public bool FileExists(string path) { try { return File.Exists(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; } }

    // The PATH is split once and again only if it changes.
    private (string Path, string[] Folders)? pathFolders;

    public string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var known = pathFolders;
        if (known is not { } cached || cached.Path != path) pathFolders = known = (path, [.. path.Split(';', StringSplitOptions.RemoveEmptyEntries), Environment.SystemDirectory]);
        foreach (var folder in known!.Value.Folders)
        {
            try
            {
                var candidate = Path.Combine(folder.Trim().Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public ISet<string> RunningImages()
    {
        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
            using (process)
                if (ImageOf(process) is { } image) images.Add(image);
        return images;
    }

    // Asks only for the processes with the program's name, then confirms the exact file, instead of reading every process on the PC.
    public bool IsRunning(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(name)) return false;
        Process[] candidates;
        try { candidates = Process.GetProcessesByName(name); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; }
        var running = false;
        foreach (var process in candidates)
            using (process)
                running |= string.Equals(ImageOf(process), exePath, StringComparison.OrdinalIgnoreCase);
        return running;
    }

    private static string? ImageOf(Process process)
    {
        try
        {
            var handle = OpenProcess(0x1000, false, process.Id);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var buffer = new StringBuilder(1024);
                var size = buffer.Capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return null; }
    }

    // ---- Authenticode: is the file signed, does the signature check out, and who signed it? ----

    private const uint RevokeNone = 0, RevokeWholeChain = 1;
    private const uint CacheOnlyUrlRetrieval = 0x1000, RevocationCheckNone = 0x10, RevocationCheckChainExcludeRoot = 0x80;
    private const int Unavailable = 1;

    private const int Revoked = unchecked((int)0x800B010C), CryptRevoked = unchecked((int)0x80092010);
    private const int RevocationFailure = unchecked((int)0x800B010E), NoRevocationCheck = unchecked((int)0x80092012), RevocationOffline = unchecked((int)0x80092013);
    private const int NoSignature = unchecked((int)0x800B0100), ProviderUnknown = unchecked((int)0x800B0001), SubjectFormUnknown = unchecked((int)0x800B0003);

    /// <summary>
    /// Whether a file's signature checks out, and who signed it. One look is enough for most files: it asks for revocation too, using only the lists Windows already holds, since a scan
    /// must never wait on the network. Only when those lists are not at hand is the file looked at again without them. A file with no signature of its own may still be signed
    /// through a Windows catalog, which is how Windows' own files and drivers are signed.
    /// </summary>
    internal static (StartupTrust Trust, string Signer) Verify(string path)
    {
        var (result, signer) = Check(path, revocation: true);
        if (result is RevocationFailure or NoRevocationCheck or RevocationOffline) (result, signer) = Check(path, revocation: false);
        return result switch
        {
            0 => (StartupTrust.Verified, signer),
            Unavailable => (StartupTrust.Unknown, ""),
            Revoked or CryptRevoked => (StartupTrust.Invalid, ""),
            NoSignature or ProviderUnknown or SubjectFormUnknown => CatalogTrust(path),
            _ => (StartupTrust.Invalid, "")
        };
    }

    // A file's hash looked up in the catalogs Windows has installed. SHA-256 is what current catalogs use; the older default is tried for the rest.
    private static (StartupTrust Trust, string Signer) CatalogTrust(string path)
    {
        foreach (var algorithm in new string?[] { "SHA256", null })
        {
            var (found, result, signer) = CatalogCheck(path, algorithm);
            if (!found) continue;
            return result == 0 ? (StartupTrust.Verified, signer) : (StartupTrust.Invalid, "");
        }
        return (StartupTrust.Unsigned, "");
    }

    private static (bool Found, int Result, string Signer) CatalogCheck(string path, string? algorithm)
    {
        IntPtr admin = IntPtr.Zero, info = IntPtr.Zero, tag = IntPtr.Zero, catalogFile = IntPtr.Zero, member = IntPtr.Zero, hashCopy = IntPtr.Zero, catalog = IntPtr.Zero, data = IntPtr.Zero;
        var opened = false;
        try
        {
            if (!CryptCATAdminAcquireContext2(out admin, IntPtr.Zero, algorithm, IntPtr.Zero, 0)) return (false, 0, "");
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var file = handle.DangerousGetHandle();
            uint size = 0;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, null, 0) || size is 0 or > 128) return (false, 0, "");
            var hash = new byte[size];
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, hash, 0)) return (false, 0, "");
            var previous = IntPtr.Zero;
            info = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, ref previous);
            if (info == IntPtr.Zero) return (false, 0, "");
            var about = new CatalogInfo { Size = (uint)Marshal.SizeOf<CatalogInfo>() };
            if (!CryptCATCatalogInfoFromContext(info, ref about, 0)) return (false, 0, "");

            tag = Marshal.StringToHGlobalUni(Convert.ToHexString(hash));
            catalogFile = Marshal.StringToHGlobalUni(about.File);
            member = Marshal.StringToHGlobalUni(path);
            hashCopy = Marshal.AllocHGlobal(hash.Length);
            Marshal.Copy(hash, 0, hashCopy, hash.Length);
            var request = new WinTrustCatalogInfo { Size = (uint)Marshal.SizeOf<WinTrustCatalogInfo>(), CatalogFile = catalogFile, MemberTag = tag, MemberFile = member, MemberHandle = file, Hash = hashCopy, HashSize = size, Admin = admin };
            catalog = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustCatalogInfo>());
            Marshal.StructureToPtr(request, catalog, false);
            var trust = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2, UnionChoice = ChoiceCatalog, File = catalog, StateAction = StateVerify,
                RevocationChecks = RevokeNone, ProviderFlags = CacheOnlyUrlRetrieval | RevocationCheckNone
            };
            data = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
            Marshal.StructureToPtr(trust, data, false);
            var result = WinVerifyTrust(new IntPtr(-1), WintrustActionGenericVerifyV2, data);
            opened = true;
            return (true, result, result == 0 ? SignerOf(data) : "");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or IOException or UnauthorizedAccessException or ArgumentException) { return (false, 0, ""); }
        finally
        {
            if (opened) CloseState(data);
            foreach (var pointer in new[] { data, catalog, hashCopy, member, catalogFile, tag }) if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer);
            try
            {
                if (info != IntPtr.Zero) CryptCATAdminReleaseCatalogContext(admin, info, 0);
                if (admin != IntPtr.Zero) CryptCATAdminReleaseContext(admin, 0);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { }
        }
    }

    private const uint ChoiceCatalog = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogInfo { public uint Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string File; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustCatalogInfo
    {
        public uint Size; public uint Version; public IntPtr CatalogFile; public IntPtr MemberTag; public IntPtr MemberFile; public IntPtr MemberHandle;
        public IntPtr Hash; public uint HashSize; public IntPtr CatalogContext; public IntPtr Admin;
    }

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string? algorithm, IntPtr policy, uint flags);

    [DllImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, IntPtr file, ref uint size, byte[]? hash, uint flags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, uint size, uint flags, ref IntPtr previous);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(IntPtr info, ref CatalogInfo about, uint flags);

    [DllImport("wintrust.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr info, uint flags);

    [DllImport("wintrust.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);

    private static (int Result, string Signer) Check(string path, bool revocation)
    {
        var file = IntPtr.Zero; var data = IntPtr.Zero; var name = IntPtr.Zero;
        var opened = false;
        try
        {
            name = Marshal.StringToHGlobalUni(path);
            var info = new WinTrustFileInfo { Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = name };
            file = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(info, file, false);
            // Keeping the verification state open lets the same check hand back the certificate that signed the file.
            var trust = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2, UnionChoice = 1, File = file, StateAction = StateVerify,
                RevocationChecks = revocation ? RevokeWholeChain : RevokeNone,
                ProviderFlags = CacheOnlyUrlRetrieval | (revocation ? RevocationCheckChainExcludeRoot : RevocationCheckNone)
            };
            data = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
            Marshal.StructureToPtr(trust, data, false);
            var result = WinVerifyTrust(new IntPtr(-1), WintrustActionGenericVerifyV2, data);
            opened = true;
            return (result, result == 0 ? SignerOf(data) : "");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return (Unavailable, ""); }
        finally
        {
            if (opened) CloseState(data);
            if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
            if (file != IntPtr.Zero) Marshal.FreeHGlobal(file);
            if (name != IntPtr.Zero) Marshal.FreeHGlobal(name);
        }
    }

    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint StateVerify = 1, StateClose = 2;

    /// <summary>The company on the certificate that signed the file, read from the open verification state. Empty if it cannot be read.</summary>
    private static string SignerOf(IntPtr data)
    {
        try
        {
            var state = Marshal.PtrToStructure<WinTrustData>(data).StateData;
            if (state == IntPtr.Zero) return "";
            var provider = WTHelperProvDataFromStateData(state);
            if (provider == IntPtr.Zero) return "";
            var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == IntPtr.Zero) return "";
            var link = WTHelperGetProvCertFromChain(signer, 0);
            if (link == IntPtr.Zero) return "";
            // CRYPT_PROVIDER_CERT is a size field followed by the certificate context pointer.
            var context = Marshal.ReadIntPtr(link, IntPtr.Size);
            if (context == IntPtr.Zero) return "";
            using var certificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(context);
            return PublisherNames.FromSubject(certificate.Subject);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException or AccessViolationException or SEHException or EntryPointNotFoundException) { return ""; }
    }

    private static void CloseState(IntPtr data)
    {
        try
        {
            var trust = Marshal.PtrToStructure<WinTrustData>(data);
            trust.StateAction = StateClose;
            Marshal.StructureToPtr(trust, data, false);
            WinVerifyTrust(new IntPtr(-1), WintrustActionGenericVerifyV2, data);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { }
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificate);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo { public uint Size; public IntPtr FilePath; public IntPtr FileHandle; public IntPtr KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size; public IntPtr PolicyCallbackData; public IntPtr SipClientData; public uint UiChoice; public uint RevocationChecks; public uint UnionChoice;
        public IntPtr File; public uint StateAction; public IntPtr StateData; public IntPtr UrlReference; public uint ProviderFlags; public uint UiContext; public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, [MarshalAs(UnmanagedType.LPStruct)] Guid action, IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>The only writes the startup manager makes: Explorer's on/off record, a task's Enabled flag, a service's start type, and a Store app's startup state.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsStartupWriter(Func<DateTimeOffset>? clock = null, Func<StartupScope, RegistryKey>? hives = null, Func<StartupScope, string>? folders = null) : IStartupWriter
{
    private static readonly string[] ApprovedKeys = ["Run", "Run32", "StartupFolder"];
    private static readonly string[] ReservedNames = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);

    // The registry hive and Startup folder of a scope. Tests hand in a scratch key and folder; on a real PC they are the real ones.
    private RegistryKey Hive(StartupScope scope) => hives?.Invoke(scope) ?? RegistryKey.OpenBaseKey(scope == StartupScope.User ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64);
    private string StartupFolderOf(StartupScope scope) => folders?.Invoke(scope) ?? Environment.GetFolderPath(scope == StartupScope.User ? Environment.SpecialFolder.Startup : Environment.SpecialFolder.CommonStartup);

    // A registry value name as the scan read it: no path separators, nothing unprintable, and no longer than a name has any reason to be.
    private static bool BadName(string name) => string.IsNullOrWhiteSpace(name) || name.Length > 260 || name.IndexOfAny(['\\', '/']) >= 0 || name.Any(char.IsControl);

    public void SetApproved(StartupScope scope, string subKey, string name, bool enabled)
    {
        if (Array.IndexOf(ApprovedKeys, subKey) < 0 || BadName(name)) throw new InvalidOperationException("That startup item cannot be changed.");
        try
        {
            using var root = Hive(scope);
            using var key = root.CreateSubKey($@"{WindowsStartupSystem.ApprovedPath}\{subKey}", writable: true);
            key.SetValue(name, StartupApproved.Make(enabled, now()), RegistryValueKind.Binary);
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void SetTask(string path, bool enabled) => WithTask(path, task => task.Enabled = enabled);

    // The changer only reaches a task in Windows' own folder when the scan listed it, which it does only for a task that runs a program that is not Windows'.
    private static void CheckTaskPath(string path)
    {
        if (StartupGuard.TaskPathProblem(path) is not null) throw new InvalidOperationException("That task cannot be changed.");
    }

    private static bool InWindowsFolder(string path) => path.StartsWith(WindowsStartupSystem.WindowsTaskFolder + @"\", StringComparison.OrdinalIgnoreCase);

    private static void WithTask(string path, Action<dynamic> change)
    {
        CheckTaskPath(path);
        try
        {
            dynamic service = Connect();
            var split = path.LastIndexOf('\\');
            dynamic task = service.GetFolder(split == 0 ? "\\" : path[..split]).GetTask(path[(split + 1)..]);
            change(task);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    public string RemoveTask(string path)
    {
        string xml = "";
        CheckTaskPath(path);
        try
        {
            dynamic service = Connect();
            var split = path.LastIndexOf('\\');
            dynamic folder = service.GetFolder(split == 0 ? "\\" : path[..split]);
            var name = path[(split + 1)..];
            dynamic task = folder.GetTask(name);
            xml = (string)task.Xml;
            if (xml.Length == 0) throw new InvalidOperationException("That task could not be saved, so it was left alone.");
            folder.DeleteTask(name, 0);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
        return xml;
    }

    public void RestoreTask(string path, string xml)
    {
        CheckTaskPath(path);
        if (xml.Length == 0 || xml.Length > StartupGuard.LargestTaskDefinition) throw new InvalidOperationException("That task cannot be put back.");
        try
        {
            dynamic service = Connect();
            var split = path.LastIndexOf('\\');
            dynamic folder = service.GetFolder(split == 0 ? "\\" : path[..split]);
            // 6 = create or update; the task's own definition names who it runs as, so no account is passed.
            // In Windows' own folder only 2 (create) is used, so a copy can never replace one of Windows' tasks.
            folder.RegisterTask(path[(split + 1)..], xml, InWindowsFolder(path) ? 2 : 6, null, null, 0, null);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    // ---- Taking an item out of startup, with a copy kept by the caller so it can be put back ----

    private const int LargestShortcut = StartupGuard.LargestFolderItem;

    // The registry key and the value name an item lives under. RunOnceEx items are named "subkey\value" and live one level down; every other name must be a plain value name.
    private static (string Key, string Value) RunTarget(StartupScope scope, string source, string name)
    {
        if (StartupLocations.PathFor(source) is not { } path || !StartupLocations.Exists(source, scope)) throw new InvalidOperationException("That startup item cannot be changed.");
        if (!StartupLocations.IsRunOnceEx(source))
            return BadName(name) ? throw new InvalidOperationException("That startup item cannot be changed.") : (path, name);
        // The split refuses anything that could point outside the RunOnceEx key (\"..\", more levels, control characters) and the Title and Flags values that describe a group.
        if (StartupLocations.SplitRunOnceEx(name) is not { } parts || BadName(parts.SubKey) || BadName(parts.Value)) throw new InvalidOperationException("That startup item cannot be changed.");
        return ($@"{path}\{parts.SubKey}", parts.Value);
    }

    private static void ForgetApproved(RegistryKey root, string subKey, string name)
    {
        using var key = root.OpenSubKey($@"{WindowsStartupSystem.ApprovedPath}\{subKey}", writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    public void RemoveRun(StartupScope scope, string source, string name)
    {
        var (path, value) = RunTarget(scope, source, name);
        try
        {
            using var root = Hive(scope);
            using var key = root.OpenSubKey(path, writable: true);
            if (key?.GetValue(value) is null) throw new InvalidOperationException("That startup item was not found.");
            key.DeleteValue(value);
            // A leftover on/off record would otherwise decide the fate of a different program that later uses the same name.
            if (StartupLocations.ApprovedKey(source) is { } approved) ForgetApproved(root, approved, name);
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void RestoreRun(StartupScope scope, string source, string name, string command, bool expandable)
    {
        var (path, value) = RunTarget(scope, source, name);
        if (command.Length == 0 || command.Length > 8192 || command.Any(char.IsControl)) throw new InvalidOperationException("That startup item cannot be put back.");
        try
        {
            using var root = Hive(scope);
            using var key = root.CreateSubKey(path, writable: true);
            key.SetValue(value, command, expandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
            // A stale "off" record from before the item was taken out would switch it off again the moment it is put back. Putting it back means it should run.
            if (StartupLocations.ApprovedKey(source) is { } approved)
                ClearOffRecords(scope, approved, name, () =>
                {
                    using var user = Hive(StartupScope.User);
                    using var own = user.OpenSubKey(path);
                    return own?.GetValue(value) is not null;
                });
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public (string Value, bool Expandable) ClearSetting(string id)
    {
        if (StartupLocations.SettingFor(id) is not { } setting) throw new InvalidOperationException("That setting cannot be changed.");
        var (path, name) = setting;
        try
        {
            using var user = Hive(StartupScope.User);
            using var key = user.OpenSubKey(path, writable: true);
            if (key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string { Length: > 0 } value) throw new InvalidOperationException("That setting was not found.");
            var expandable = key.GetValueKind(name) == RegistryValueKind.ExpandString;
            key.DeleteValue(name);
            return (value, expandable);
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void RestoreSetting(string id, string value, bool expandable)
    {
        if (StartupLocations.SettingFor(id) is not { } setting) throw new InvalidOperationException("That setting cannot be changed.");
        var (path, name) = setting;
        if (value.Length == 0 || value.Length > 8192) throw new InvalidOperationException("That setting cannot be put back.");
        try
        {
            using var user = Hive(StartupScope.User);
            using var key = user.CreateSubKey(path, writable: true);
            key.SetValue(name, value, expandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    private string FolderFile(StartupScope scope, string fileName)
    {
        var folder = StartupFolderOf(scope);
        // A plain file name: one Windows would not quietly rewrite (a trailing dot or space is dropped, CON and friends are devices) and that stays inside the folder.
        if (string.IsNullOrEmpty(folder) || fileName.Length == 0 || fileName.Length > 255 || Path.GetFileName(fileName) != fileName || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.EndsWith('.') || fileName.EndsWith(' ') || ReservedNames.Contains(fileName.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("That startup item cannot be changed.");
        return Path.Combine(folder, fileName);
    }

    public byte[] RemoveFolderItem(StartupScope scope, string fileName)
    {
        var file = FolderFile(scope, fileName);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) throw new InvalidOperationException("That startup item was not found.");
            if (info.Length > LargestShortcut) throw new InvalidOperationException("That file is too large to keep a copy of, so it was left alone.");
            var contents = File.ReadAllBytes(file);
            File.Delete(file);
            using var root = Hive(scope);
            ForgetApproved(root, "StartupFolder", fileName);
            return contents;
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void RestoreFolderItem(StartupScope scope, string fileName, byte[] contents)
    {
        var file = FolderFile(scope, fileName);
        if (contents.Length == 0 || contents.Length > LargestShortcut) throw new InvalidOperationException("That startup item cannot be put back.");
        if (File.Exists(file)) return;
        try
        {
            // Made new or not at all: a file or link that has appeared at this name in the meantime is neither overwritten nor followed.
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(contents);
            ClearOffRecords(scope, "StartupFolder", fileName, () => File.Exists(Path.Combine(StartupFolderOf(StartupScope.User), fileName)));
        }
        catch (IOException) when (File.Exists(file)) { }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }


    // ---- Adding an item: every one of these creates and never replaces, and clears a leftover "off" record so the newcomer starts out on ----

    // A leftover record under this name would switch a brand-new item off. A machine-wide item can also have been switched off for this person only; that record goes too,
    // unless this person has an item of their own by the same name, which the record then belongs to.
    private void ClearOffRecords(StartupScope scope, string subKey, string name, Func<bool> userHasOwn)
    {
        using (var root = Hive(scope)) ForgetApproved(root, subKey, name);
        if (scope != StartupScope.Machine || userHasOwn()) return;
        using var user = Hive(StartupScope.User);
        ForgetApproved(user, subKey, name);
    }

    public void AddRun(StartupScope scope, string source, string name, string command, bool expandable)
    {
        if (source is not (StartupLocations.Run or StartupLocations.RunOnce)) throw new InvalidOperationException("Items can only be added to the Run and RunOnce keys.");
        var (path, value) = RunTarget(scope, source, name);
        if (command.Length == 0 || command.Length > StartupAddBuilder.MaxCommand || command.Any(char.IsControl)) throw new InvalidOperationException("That command cannot be used.");
        try
        {
            using (var root = Hive(scope))
            {
                using var key = root.CreateSubKey(path, writable: true);
                // A value name is not case sensitive, so "Spotify" and "spotify" are the same item.
                if (key.GetValue(value) is not null) throw new InvalidOperationException($"Something named \"{name}\" already starts with Windows.");
                key.SetValue(value, command, expandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
            }
            if (StartupLocations.ApprovedKey(source) is { } approved)
                ClearOffRecords(scope, approved, name, () =>
                {
                    using var user = Hive(StartupScope.User);
                    using var own = user.OpenSubKey(path);
                    return own?.GetValue(value) is not null;
                });
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void AddFolderItem(StartupScope scope, string fileName, StartupShortcut shortcut)
    {
        var file = FolderFile(scope, fileName);
        var extension = Path.GetExtension(fileName);
        if (!(shortcut.IsInternet ? extension.Equals(".url", StringComparison.OrdinalIgnoreCase) : extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) || shortcut.Target.Length == 0
            || shortcut.Target.Any(char.IsControl) || shortcut.Arguments.Any(char.IsControl) || shortcut.WorkingDirectory.Any(char.IsControl))
            throw new InvalidOperationException("That startup item cannot be added.");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (File.Exists(file)) throw new InvalidOperationException($"\"{Path.GetFileNameWithoutExtension(fileName)}\" is already in the Startup folder.");
            if (shortcut.IsInternet)
            {
                // Made new or not at all: a file that has appeared at this name in the meantime is neither overwritten nor followed.
                using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(new UTF8Encoding(false).GetBytes($"[InternetShortcut]\r\nURL={shortcut.Target}\r\n"));
            }
            else
            {
                // Built where nobody is watching, then moved in without replacing anything.
                var temp = Path.Combine(Path.GetTempPath(), $"tidywindow-{Guid.NewGuid():N}.lnk");
                try
                {
                    WindowsStartupSystem.SaveShortcut(temp, shortcut);
                    File.Move(temp, file);
                }
                finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
            }
            ClearOffRecords(scope, "StartupFolder", fileName, () => File.Exists(Path.Combine(StartupFolderOf(StartupScope.User), fileName)));
        }
        catch (IOException ex) when (File.Exists(file) && ex is not FileNotFoundException and not DirectoryNotFoundException) { throw new InvalidOperationException($"\"{Path.GetFileNameWithoutExtension(fileName)}\" is already in the Startup folder.", ex); }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void AddTask(string path, string xml)
    {
        var folder = StartupAddBuilder.TaskFolder;
        // Only a task straight under TidyWindow's own folder: nothing here can reach Windows' tasks or anyone else's.
        if (StartupGuard.TaskPathProblem(path) is not null || !path.StartsWith(folder + @"\", StringComparison.OrdinalIgnoreCase) || path.IndexOf('\\', folder.Length + 1) >= 0)
            throw new InvalidOperationException("That task cannot be added.");
        if (xml.Length == 0 || xml.Length > StartupGuard.LargestTaskDefinition) throw new InvalidOperationException("That task cannot be added.");
        try
        {
            dynamic service = Connect();
            dynamic target;
            try { target = service.GetFolder(folder); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException || (ex is COMException com && (uint)com.HResult == 0x80070002))
            {
                dynamic root = service.GetFolder("\\");
                target = root.CreateFolder(folder[1..]);
            }
            // 2 = create only: a task with this name is never replaced. The definition names who it runs as, so no account is passed.
            target.RegisterTask(path[(folder.Length + 1)..], xml, 2, null, null, 0, null);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Exception ex) when ((uint)ex.HResult is 0x800700B7 or 0x80070050) { throw new InvalidOperationException($"A task named \"{path[(folder.Length + 1)..]}\" already exists.", ex); }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.\- ]{1,256}$")]
    private static partial Regex ServiceName();

    public void SetService(string name, int start, bool delayed)
    {
        if (!ServiceName().IsMatch(name) || start is not (2 or 3)) throw new InvalidOperationException("That service cannot be changed.");
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) throw Failure();
        try
        {
            var service = OpenService(manager, name, 0x0001 | 0x0002);
            if (service == IntPtr.Zero) throw Failure();
            try
            {
                if (!ChangeServiceConfig(service, 0xFFFFFFFF, (uint)start, 0xFFFFFFFF, null, null, IntPtr.Zero, null, null, null, null)) throw Failure();
                var info = new DelayedAutoStart { Delayed = delayed && start == 2 };
                if (!ChangeServiceConfig2(service, 3, ref info)) throw Failure();
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static Exception Failure()
    {
        var code = Marshal.GetLastWin32Error();
        return code == 5 ? new UnauthorizedAccessException("Administrator permission is needed to change a service.") : new Win32Exception(code);
    }

    public void SetStoreTask(string family, string taskId, bool enabled)
    {
        if (family.Length == 0 || taskId.Length == 0 || family.IndexOfAny(['\\', '/']) >= 0 || taskId.IndexOfAny(['\\', '/']) >= 0) throw new InvalidOperationException("That app's startup task cannot be changed.");
        var path = $@"{WindowsStartupSystem.StoreRoot}\{family}\{taskId}";
        // A task nobody has switched yet has no record of its own. It may be given one, but only for an app this person has installed.
        using var user = Hive(StartupScope.User);
        var existing = user.OpenSubKey(path, writable: true);
        if (existing is not null && existing.GetValue("State") is not int) { existing.Dispose(); existing = null; }
        using var key = existing
            ?? (WindowsStartupSystem.IsRegisteredFamily(family) ? user.CreateSubKey(path, writable: true) : null)
            ?? throw new InvalidOperationException("That app's startup task was not found.");
        // 2 is on and 1 is off by the person. Never 3 (off by policy): Windows then greys the switch out and the person cannot turn it back on.
        key.SetValue("State", enabled ? 2 : 1, RegistryValueKind.DWord);
        // Windows 11 marks a task the person has switched on themselves, and Settings and Task Manager both read it.
        if (enabled) key.SetValue("UserEnabledStartupOnce", 1, RegistryValueKind.DWord);
        // Windows itself writes this as a 64-bit number of Unix seconds (a 32-bit value is what an older TidyWindow left behind).
        if (!enabled) key.SetValue("LastDisabledTime", now().ToUnixTimeSeconds(), RegistryValueKind.QWord);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedAutoStart { [MarshalAs(UnmanagedType.Bool)] public bool Delayed; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint errorControl, string? path, string? group, IntPtr tag, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint level, ref DelayedAutoStart info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
