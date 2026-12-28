using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>
/// One registry value kept exactly as it was. New copies hold the raw type and bytes, so every kind of value comes back identical;
/// copies saved by older versions hold the typed fields and are still restored.
/// </summary>
public sealed record ValueBackup(string Name, string Kind, string? Text = null, long? Number = null, byte[]? Bytes = null, string[]? Lines = null, int? RawType = null);

/// <summary>
/// A registry key with all its values, its subkeys and its permissions (as SDDL). This is what an undo restores.
/// <see cref="ValuesOnly"/> means only some values were removed or changed in a key other programs also use, so only those values are put back;
/// <see cref="Absent"/> names values that did not exist before a change, which an undo removes again.
/// <see cref="Token"/> names the administrator helper's own protected copy of the same key, when the helper made the change: an undo through the helper puts back that copy, never this one.
/// </summary>
public sealed record KeyBackup(string Path, IReadOnlyList<ValueBackup> Values, IReadOnlyList<KeyBackup> Children, string? Sddl = null, bool ValuesOnly = false, IReadOnlyList<string>? Absent = null, string? Token = null);

/// <summary>
/// Removes and restores the few registry keys that leftovers of a failed install live in. It only ever touches keys that match an allow-list,
/// whoever asks, hands back a full copy (values as raw bytes, permissions included) of what it removed, and never removes what it could not copy.
/// A key whose permissions say no is taken over first, and the copy puts the original permissions back.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryRepair : IKeyEditor
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Wow64Uninstall = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Installer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer";
    private const string Packed = @"[0-9A-F]{32}";

    private readonly IReadOnlyList<Regex> allowed;
    private readonly IReadOnlyList<(Regex Path, Regex Name)> values;
    private readonly IReadOnlyList<(Regex Path, Regex Name)> removable;
    private readonly RegistryRoots roots;
    private readonly string? userSid;
    private readonly bool privileged;
    private readonly bool services;

    /// <param name="allowed">Key paths that may be removed or restored.</param>
    /// <param name="roots">Where the hives come from; the real ones unless a test supplies its own.</param>
    /// <param name="userSid">When set, HKCU means that user's hive, so a helper running as another administrator reaches the right one.</param>
    /// <param name="values">Single values that may be removed from a shared key, as key path and value name.</param>
    /// <param name="privileged">Use the backup and restore privileges when permissions say no. Only the elevated helper has them.</param>
    /// <param name="services">Windows services whose program is gone may be removed too (see <see cref="IsDeadService"/>).</param>
    /// <param name="removable">Single values that may only be taken out and put back, never written: the startup lists, where a removed program left its entry. Writing one would start a program at every sign-in, so nothing here can set one.</param>
    public RegistryRepair(IReadOnlyList<Regex> allowed, RegistryRoots? roots = null, string? userSid = null, IReadOnlyList<(Regex Path, Regex Name)>? values = null, bool privileged = false, IReadOnlyList<(Regex Path, Regex Name)>? removable = null, bool services = false)
    {
        this.services = services;
        this.removable = removable ?? [];
        this.allowed = allowed;
        this.roots = roots ?? RegistryRoots.Real;
        this.userSid = userSid;
        this.values = values ?? [];
        this.privileged = privileged;
    }

    // The group keeps "^" and "$" around every alternative of a pattern such as "A|B", not only the first and the last.
    private static Regex Rule(string pattern) => new("^(?:" + pattern + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The keys directly under SOFTWARE that belong to Windows, a driver or a shared component, or to TidyWindow. A program's own key is any other: a leftover rule never reaches these,
    // so every path under HKLM\SOFTWARE\Microsoft is still decided only by the narrow Windows Installer rules above.
    private static readonly string[] ProtectedSoftware =
    [
        "Microsoft", "Windows", "Windows NT", "Classes", "Clients", "Policies", "RegisteredApplications", "WOW6432Node", "ODBC", "AppDataLow", "DirectX", "Driver", "Drivers", "Fonts", "System",
        "Khronos", "Vulkan", "OpenCL", "OpenGL", "Intel", "AMD", "NVIDIA Corporation", "ATI", "Realtek", "Qualcomm"
    ];

    private static readonly string Program = @"(?!(?:" + string.Join("|", ProtectedSoftware.Select(Regex.Escape)) + @"|TidyWindow[^\\]*)(?:\\|$))[^\\]+";

    /// <summary>A program's own key under SOFTWARE (<c>SOFTWARE\App</c> or <c>SOFTWARE\Vendor\App</c>, also under WOW6432Node), which is where a removed program's settings stay behind.</summary>
    private static IEnumerable<Regex> LeftoverKeyRules(string hive, bool virtualStore) =>
    [
        Rule(hive + @"\\SOFTWARE\\" + Program),
        Rule(hive + @"\\SOFTWARE\\" + Program + @"\\[^\\]+"),
        Rule(hive + @"\\SOFTWARE\\WOW6432Node\\" + Program),
        Rule(hive + @"\\SOFTWARE\\WOW6432Node\\" + Program + @"\\[^\\]+"),
        .. virtualStore ? (Regex[])
        [
            Rule(hive + @"\\SOFTWARE\\Classes\\VirtualStore\\MACHINE\\SOFTWARE\\" + Program),
            Rule(hive + @"\\SOFTWARE\\Classes\\VirtualStore\\MACHINE\\SOFTWARE\\" + Program + @"\\[^\\]+"),
            Rule(hive + @"\\SOFTWARE\\Classes\\VirtualStore\\MACHINE\\SOFTWARE\\WOW6432Node\\" + Program),
            Rule(hive + @"\\SOFTWARE\\Classes\\VirtualStore\\MACHINE\\SOFTWARE\\WOW6432Node\\" + Program + @"\\[^\\]+")
        ] : []
    ];

    private const string RunKeys = @"SOFTWARE\\(?:WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Run(?:Once)?";
    private const string AppCompatStore = @"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Compatibility Assistant\\Store";
    // The enabled/disabled notes Windows keeps for startup entries: one value per entry, left behind when the entry is removed.
    private const string StartupApproved = @"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\(?:Run|Run32|StartupFolder)";
    private const string AppPaths = @"SOFTWARE\\(?:WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\App Paths";

    // Keys the system keeps whether or not they hold anything: removing the last value of one leaves the key, as Windows made it.
    private static readonly Regex Permanent = new(@"^(?:HKCU|HKLM|HKU\\[^\\]+)\\(?:" + RunKeys + "|" + AppCompatStore + "|" + StartupApproved + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A browser's list of helper programs it may start for an extension (native messaging hosts): one key per host, under a browser's or a program's own key.
    // Only the host's own key is ever listed; the browser's key and the list itself stay out of reach.
    private static IEnumerable<Regex> HostRules(string hive) =>
    [
        Rule(hive + @"\\SOFTWARE\\(?:WOW6432Node\\)?Microsoft\\Edge\\NativeMessagingHosts\\[^\\]+"),
        Rule(hive + @"\\SOFTWARE\\(?:WOW6432Node\\)?" + Program + @"\\NativeMessagingHosts\\[^\\]+"),
        Rule(hive + @"\\SOFTWARE\\(?:WOW6432Node\\)?" + Program + @"\\[^\\]+\\NativeMessagingHosts\\[^\\]+")
    ];

    private static IEnumerable<Regex> UserRules(string hive) =>
    [
        Rule(hive + @"\\" + Regex.Escape(Uninstall) + @"\\[^\\]+"),
        Rule(hive + @"\\" + Regex.Escape(Wow64Uninstall) + @"\\[^\\]+"),
        Rule(hive + @"\\SOFTWARE\\Microsoft\\Installer\\(?:Products|Features|UpgradeCodes|Patches)\\" + Packed),
        Rule(hive + @"\\SOFTWARE\\Classes\\Installer\\(?:Products|Features|UpgradeCodes|Patches)\\" + Packed),
        Rule(hive + @"\\" + Regex.Escape(Installer) + @"\\UpgradeCodes\\" + Packed),
        Rule(hive + @"\\SOFTWARE\\Classes\\Installer\\Dependencies\\[^\\]+(?:\\Dependents\\[^\\]+)?"),
        Rule(hive + @"\\" + AppPaths + @"\\[^\\]+"),
        .. HostRules(hive),
        .. LeftoverKeyRules(hive, virtualStore: true)
    ];

    /// <summary>The hive pattern for the elevated helper: HKCU, or the one user's hive under HKU that the helper was started for; never another account's.</summary>
    private static string HiveOf(string userSid) => userSid.Length > 0 ? @"(?:HKCU|HKU\\" + Regex.Escape(userSid) + ")" : "HKCU";

    private static IEnumerable<Regex> MachineRules() =>
    [
        Rule(@"HKLM\\" + Regex.Escape(Uninstall) + @"\\[^\\]+"),
        Rule(@"HKLM\\" + Regex.Escape(Wow64Uninstall) + @"\\[^\\]+"),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UserData\\S-1-[0-9-]+\\(?:Products|Patches)\\" + Packed),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UserData\\S-1-[0-9-]+\\Components\\" + Packed),
        // An update a program wears: the program's own link to a patch whose saved file is gone.
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UserData\\S-1-[0-9-]+\\Products\\" + Packed + @"\\Patches\\" + Packed),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\Managed\\S-1-[0-9-]+\\Installer\\(?:Products|Features|UpgradeCodes|Patches)\\" + Packed),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\(?:Products|Features|UpgradeCodes)\\" + Packed),
        Rule(@"HKLM\\SOFTWARE\\Classes\\Installer\\(?:Products|Features|UpgradeCodes|Patches)\\" + Packed),
        Rule(@"HKLM\\SOFTWARE\\Classes\\Installer\\Dependencies\\[^\\]+(?:\\Dependents\\[^\\]+)?"),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\InProgress"),
        Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\Rollback"),
        Rule(@"HKLM\\" + AppPaths + @"\\[^\\]+"),
        .. HostRules("HKLM"),
        .. LeftoverKeyRules("HKLM", virtualStore: false)
    ];

    // A product's link in a key every product with that upgrade code or component shares: only that one value goes.
    // The command a list entry runs to uninstall: pointed at an uninstaller that is still there when the one it names is gone.
    private static IEnumerable<(Regex Path, Regex Name)> MachineValueRules() =>
    [
        (Rule(@"HKLM\\SOFTWARE\\Classes\\Installer\\UpgradeCodes\\" + Packed), Rule(Packed)),
        (Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UpgradeCodes\\" + Packed), Rule(Packed)),
        (Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\Managed\\S-1-[0-9-]+\\Installer\\UpgradeCodes\\" + Packed), Rule(Packed)),
        (Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UserData\\S-1-[0-9-]+\\Components\\" + Packed), Rule(Packed)),
        (Rule(@"HKLM\\(?:" + Regex.Escape(Uninstall) + "|" + Regex.Escape(Wow64Uninstall) + @")\\[^\\]+"), Rule("UninstallString|QuietUninstallString")),
        // The ways a product records an update it wears besides its own key: the list of every update (AllPatches), the list of the product's updates (Patches),
        // and the update's transform (a value named by the update's packed code, such as ":SP1.1;:#SP1.1").
        (Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\UserData\\S-1-[0-9-]+\\Products\\" + Packed + @"\\Patches"), Rule("AllPatches")),
        (Rule(@"HKLM\\SOFTWARE\\Classes\\Installer\\Products\\" + Packed + @"\\Patches"), Rule("Patches|" + Packed)),
        (Rule(@"HKLM\\" + Regex.Escape(Installer) + @"\\Managed\\S-1-[0-9-]+\\Installer\\Products\\" + Packed + @"\\Patches"), Rule("Patches|" + Packed))
    ];

    // A startup entry a removed program left: one value of the list every program shares. It can be taken out (and put back from the copy), never written.
    private static IEnumerable<(Regex Path, Regex Name)> MachineRemovableRules() =>
    [
        (Rule(@"HKLM\\" + RunKeys), Rule(@"[^\\]+")),
        (Rule(@"HKLM\\" + StartupApproved), Rule(@"[^\\]+"))
    ];

    private static IEnumerable<(Regex Path, Regex Name)> UserValueRules(string hive) =>
    [
        (Rule(hive + @"\\SOFTWARE\\(?:Microsoft|Classes)\\Installer\\UpgradeCodes\\" + Packed), Rule(Packed)),
        (Rule(hive + @"\\" + Regex.Escape(Installer) + @"\\UpgradeCodes\\" + Packed), Rule(Packed)),
        (Rule(hive + @"\\(?:" + Regex.Escape(Uninstall) + "|" + Regex.Escape(Wow64Uninstall) + @")\\[^\\]+"), Rule("UninstallString|QuietUninstallString")),
        (Rule(hive + @"\\SOFTWARE\\(?:Microsoft|Classes)\\Installer\\Products\\" + Packed + @"\\Patches"), Rule("Patches|" + Packed))
    ];

    private static IEnumerable<(Regex Path, Regex Name)> UserRemovableRules(string hive) =>
    [
        (Rule(hive + @"\\" + RunKeys), Rule(@"[^\\]+")),
        (Rule(hive + @"\\" + StartupApproved), Rule(@"[^\\]+")),
        // The note Windows keeps about a program it ran with compatibility settings: named by the program's full path, which is why the name may hold backslashes.
        (Rule(hive + @"\\" + AppCompatStore), Rule(".+"))
    ];

    /// <summary>Windows-wide keys. Only the elevated helper uses these.</summary>
    public static RegistryRepair Machine { get; } = new([.. MachineRules()], values: [.. MachineValueRules()], removable: [.. MachineRemovableRules()], services: true);

    /// <summary>Keys of the signed-in user, which need no administrator permission.</summary>
    public static RegistryRepair User { get; } = new([.. UserRules("HKCU")], values: [.. UserValueRules("HKCU")], removable: [.. UserRemovableRules("HKCU")]);

    /// <summary>The rules of <see cref="User"/> on hives of the caller's choosing, so the same code can run against a throwaway registry tree.</summary>
    public static RegistryRepair UserFor(RegistryRoots roots, string? userSid = null) =>
        new([.. UserRules("HKCU")], roots, userSid, [.. UserValueRules("HKCU")], removable: [.. UserRemovableRules("HKCU")]);

    /// <summary>
    /// What the elevated helper may change: the Windows-wide keys and the one user's own, reached through that user's hive (HKCU, or HKU\<paramref name="userSid"/> spelled out).
    /// Another account's hive, loaded under HKU, is never on the list: the helper was started for this one account.
    /// </summary>
    public static RegistryRepair Elevated(string userSid, RegistryRoots? roots = null) =>
        new([.. MachineRules(), .. UserRules(HiveOf(userSid))], roots, userSid, [.. MachineValueRules(), .. UserValueRules(HiveOf(userSid))], privileged: true, removable: [.. MachineRemovableRules(), .. UserRemovableRules(HiveOf(userSid))], services: true);

    public bool IsAllowed(string path) => !path.Contains("..") && (allowed.Any(x => x.IsMatch(path)) || (services && IsDeadService(path)));

    private static readonly Regex Service = Rule(@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\[^\\]+");

    /// <summary>
    /// The one part of the Windows services list that may change: a service whose own program is gone from a drive that is there. It is looked at here again, whoever asks, so no working service, driver or part
    /// of Windows can be removed by asking for it.
    /// </summary>
    private bool IsDeadService(string path)
    {
        if (!Service.IsMatch(path)) return false;
        try
        {
            var (root, sub) = Open(path);
            using var parent = root;
            using var key = OpenKey(parent, sub, false);
            return key?.GetValue("Type") is int type && OwnProgram(type) && key.GetValue("ImagePath") is string command && WindowsInstallSystem.ServiceFile(command) is { } program && !program.Contains(@":\Windows\", StringComparison.OrdinalIgnoreCase)
                && !File.Exists(program) && new WindowsInstallSystem().FileGone(program);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { return false; }
    }
    public bool IsValueAllowed(string path, string name) => !path.Contains("..") && values.Any(x => x.Path.IsMatch(path) && x.Name.IsMatch(name));
    /// <summary>Whether this value may be taken out: what may also be changed, and the startup lists' values, which can only ever be removed.</summary>
    public bool IsValueRemovable(string path, string name) => IsValueAllowed(path, name) || (!path.Contains("..") && removable.Any(x => x.Path.IsMatch(path) && x.Name.IsMatch(name)));

    /// <summary>A service that is a program of its own: not a driver, and not one of the copies Windows makes for each person.</summary>
    private static bool OwnProgram(long type) => (type & 0x30) != 0 && (type & 0xC0) == 0;

    /// <summary>A service that was removed is put back from its copy, and only where there is none of that name: a service that is there is never written over, and a driver is never made.</summary>
    private bool IsRemovedService(KeyBackup backup)
    {
        if (!services || backup.Path.Contains("..") || backup.ValuesOnly || !Service.IsMatch(backup.Path)) return false;
        var type = backup.Values.FirstOrDefault(x => string.Equals(x.Name, "Type", StringComparison.OrdinalIgnoreCase));
        return (type?.Number ?? (type?.Bytes is { Length: 4 } bytes ? BitConverter.ToInt32(bytes) : 0)) is var kind && OwnProgram(kind) && !Exists(backup.Path);
    }

    /// <summary>A copy may be put back when its key is on the list, or when it holds only values (and no keys under it) that are: a value taken out of a shared key is put back without that key being removable.</summary>
    public bool CanRestore(KeyBackup backup) =>
        IsAllowed(backup.Path) || IsRemovedService(backup)
        || (backup.ValuesOnly && backup.Children.Count == 0 && backup.Values.Count + (backup.Absent?.Count ?? 0) > 0
            && backup.Values.All(x => IsValueRemovable(backup.Path, x.Name)) && (backup.Absent ?? []).All(x => IsValueAllowed(backup.Path, x)));

    // ---- Reading, for planning and for checking afterwards ----

    public bool Exists(string path)
    {
        var (root, sub) = Open(path);
        using var parent = root;
        return Present(parent, sub);
    }

    public IReadOnlyList<string> SubKeys(string path)
    {
        var (root, sub) = Open(path);
        using var parent = root;
        using var key = OpenKey(parent, sub, false);
        return key?.GetSubKeyNames() ?? [];
    }

    public IReadOnlyList<string> ValueNames(string path)
    {
        var (root, sub) = Open(path);
        using var parent = root;
        using var key = OpenKey(parent, sub, false);
        return key?.GetValueNames() ?? [];
    }

    public string? ReadText(string path, string name)
    {
        var (root, sub) = Open(path);
        using var parent = root;
        using var key = OpenKey(parent, sub, false);
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public KeyBackup? Snapshot(string path)
    {
        var (root, sub) = Open(path);
        using var parent = root;
        using var key = OpenKey(parent, sub, false);
        return key is null ? null : Capture(key, path);
    }

    public FootprintPlan Footprint(FootprintRequest request) => new InstallerFootprint(this, userSid ?? CurrentSid()).Plan(request);

    public static string CurrentSid() => WindowsIdentity.GetCurrent().User?.Value ?? "";

    // ---- Removing ----

    /// <summary>Copies the key and removes it. A key that is already gone counts as done, with no copy. A key that cannot be copied in full is never removed.</summary>
    public KeyBackup? Delete(string path)
    {
        if (!IsAllowed(path)) throw new InvalidOperationException("TidyWindow does not change that part of the registry.");
        var (root, sub) = Open(path);
        using var parent = root;
        KeyBackup copy;
        using (var key = OpenKey(parent, sub, false))
        {
            if (key is null) return null;
            copy = Capture(key, path);
        }
        try
        {
            // Windows answers a key whose permissions forbid the removal either with an error or by quietly leaving it. Either way the
            // permissions are replaced for the removal (the copy holds the originals for an undo) and it is tried once more.
            for (var attempt = 0; ; attempt++)
            {
                try { parent.DeleteSubKeyTree(sub, throwOnMissingSubKey: false); }
                catch (Exception ex) when (attempt == 0 && ex is UnauthorizedAccessException or SecurityException) { TakeControl(parent, sub); continue; }
                if (!Present(parent, sub)) break;
                if (attempt > 0) throw new IOException($"Windows would not remove '{Describe(path)}'.");
                TakeControl(parent, sub);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            // Part of the tree may be gone already; put the rest of it back so nothing is left half removed.
            try { Write(parent, sub, copy); } catch (Exception back) when (back is UnauthorizedAccessException or SecurityException or IOException) { }
            if (ex is SecurityException) throw new UnauthorizedAccessException(ex.Message, ex);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            throw;
        }
        // Windows keeps its own list of services in memory until it restarts: a name left in it makes the program's next installer fail with "the service already exists".
        if (services && ReferenceEquals(roots, RegistryRoots.Real) && Service.IsMatch(path)) RegistryNative.ForgetService(path[(path.LastIndexOf('\\') + 1)..]);
        return copy;
    }

    /// <summary>Removes one value from a key other programs also use. The key goes too when that leaves it empty, as Windows Installer does itself.</summary>
    public KeyBackup? DeleteValue(string path, string name)
    {
        if (!IsValueRemovable(path, name)) throw new InvalidOperationException("TidyWindow does not change that part of the registry.");
        var (root, sub) = Open(path);
        using var parent = root;
        ValueBackup copy;
        string? sddl;
        using (var read = OpenKey(parent, sub, false))
        {
            if (read is null) return null;
            if (RegistryNative.ReadValues(read).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } found) return null;
            copy = found;
            sddl = SecurityOf(read);
        }
        try
        {
            var borrowed = RemoveValue(parent, sub, copy.Name);
            using var left = OpenKey(parent, sub, false);
            if (left is not null && left.ValueCount == 0 && left.SubKeyCount == 0 && !Permanent.IsMatch(path)) { left.Close(); parent.DeleteSubKey(sub, throwOnMissingSubKey: false); }
            else if (borrowed && sddl is not null && Present(parent, sub)) ApplySecurity(parent, sub, sddl, path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new UnauthorizedAccessException($"Access to the registry key '{Describe(path)}' is denied.", ex);
        }
        return new(path, [copy], [], sddl, ValuesOnly: true);
    }

    /// <summary>Changes one text value of a list entry, keeping its type, and hands back the old value (or the fact that there was none) so it can be put back.</summary>
    public KeyBackup? SetText(string path, string name, string value)
    {
        if (!IsValueAllowed(path, name)) throw new InvalidOperationException("TidyWindow does not change that part of the registry.");
        var (root, sub) = Open(path);
        using var parent = root;
        ValueBackup? old;
        string? sddl;
        using (var read = OpenKey(parent, sub, false))
        {
            if (read is null) return null;
            old = RegistryNative.ReadValues(read).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            sddl = SecurityOf(read);
        }
        var kind = old?.RawType == 2 ? RegistryValueKind.ExpandString : RegistryValueKind.String;
        try
        {
            try { using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException(); key.SetValue(name, value, kind); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { TakeControl(parent, sub, recurse: false); using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException(); key.SetValue(name, value, kind); }
            // The permissions the entry had are put back, so a change made with borrowed rights leaves no trace.
            if (sddl is not null) ApplySecurity(parent, sub, sddl, path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new UnauthorizedAccessException($"Access to the registry key '{Describe(path)}' is denied.", ex);
        }
        return new(path, old is null ? [] : [old], [], sddl, ValuesOnly: true, Absent: old is null ? [name] : null);
    }

    /// <summary>
    /// Takes one entry out of a list value (REG_MULTI_SZ) of a key other programs also use, leaving the others as they are; the value goes when that empties it, and the key with it when that leaves it bare.
    /// Hands back the whole old value and the key's permissions, so an undo puts back exactly what was there. Null when the value, or the entry in it, is not there.
    /// </summary>
    public KeyBackup? RemoveMultiStringItem(string path, string name, string item)
    {
        if (!IsValueAllowed(path, name)) throw new InvalidOperationException("TidyWindow does not change that part of the registry.");
        var (root, sub) = Open(path);
        using var parent = root;
        ValueBackup copy;
        string? sddl;
        using (var read = OpenKey(parent, sub, false))
        {
            if (read is null) return null;
            if (RegistryNative.ReadValues(read).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) is not { RawType: 7 } found) return null;
            copy = found;
            sddl = SecurityOf(read);
        }
        var entries = System.Text.Encoding.Unicode.GetString(copy.Bytes ?? []).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var left = entries.Where(x => !string.Equals(x, item, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (left.Length == entries.Length) return null;
        try
        {
            var borrowed = false;
            if (left.Length == 0)
            {
                borrowed = RemoveValue(parent, sub, copy.Name);
                using var empty = OpenKey(parent, sub, false);
                if (empty is not null && empty.ValueCount == 0 && empty.SubKeyCount == 0) { empty.Close(); parent.DeleteSubKey(sub, throwOnMissingSubKey: false); }
            }
            else
            {
                try { using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException(); key.SetValue(copy.Name, left, RegistryValueKind.MultiString); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
                {
                    TakeControl(parent, sub, recurse: false); borrowed = true;
                    using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException(); key.SetValue(copy.Name, left, RegistryValueKind.MultiString);
                }
            }
            // The permissions the key had are put back after a change made with borrowed rights, so it leaves no trace.
            if (borrowed && sddl is not null && Present(parent, sub)) ApplySecurity(parent, sub, sddl, path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new UnauthorizedAccessException($"Access to the registry key '{Describe(path)}' is denied.", ex);
        }
        return new(path, [copy], [], sddl, ValuesOnly: true);
    }

    private bool RemoveValue(RegistryKey parent, string sub, string name)
    {
        try
        {
            using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException();
            key.DeleteValue(name, throwOnMissingValue: false);
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            TakeControl(parent, sub, recurse: false);
            using var key = OpenKey(parent, sub, true) ?? throw new UnauthorizedAccessException();
            key.DeleteValue(name, throwOnMissingValue: false);
            return true;
        }
    }

    // ---- Restoring ----

    /// <summary>Writes a removed key back with its values, subkeys and permissions. Values that already exist are replaced.</summary>
    public void Restore(KeyBackup backup)
    {
        if (!CanRestore(backup)) throw new InvalidOperationException("TidyWindow does not change that part of the registry.");
        var (root, sub) = Open(backup.Path);
        using var parent = root;
        Write(parent, sub, backup);
    }

    private void Write(RegistryKey parent, string sub, KeyBackup backup)
    {
        var existed = Present(parent, sub);
        using (var key = CreateKey(parent, sub, backup.Path))
        {
            foreach (var value in backup.Values)
            {
                try { RegistryNative.WriteValue(key, value); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
                { throw new UnauthorizedAccessException($"Access to the registry key '{Describe(backup.Path)}' is denied.", ex); }
            }
        }
        foreach (var child in backup.Children)
            Write(parent, sub + "\\" + child.Path[(child.Path.LastIndexOf('\\') + 1)..], child);
        if (backup.Absent is { Count: > 0 } absent)
        {
            using var key = OpenKey(parent, sub, true);
            foreach (var name in absent) key?.DeleteValue(name, throwOnMissingValue: false);
        }
        // Permissions go on last: the originals may forbid the writes that were just made.
        if (backup.Sddl is not null && (!backup.ValuesOnly || !existed)) ApplySecurity(parent, sub, backup.Sddl, backup.Path);
    }

    private RegistryKey CreateKey(RegistryKey parent, string sub, string path)
    {
        try { return parent.CreateSubKey(sub, true) ?? throw new IOException($"Windows would not create '{Describe(path)}'."); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            if (Present(parent, sub))
            {
                // The key is there, with permissions that keep this account out. Take it over; the copy's permissions go back after the values do.
                TakeControl(parent, sub, recurse: false);
                try { return parent.CreateSubKey(sub, true)!; } catch (Exception again) when (again is UnauthorizedAccessException or SecurityException) { }
            }
            if (privileged && RegistryNative.CreatePrivileged(parent, sub) is { } made) return made;
            throw new UnauthorizedAccessException($"Access to the registry key '{Describe(path)}' is denied.", ex);
        }
    }

    // ---- Permissions ----

    private static string? SecurityOf(RegistryKey key)
    {
        const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        // The managed read keeps the auto-inherited marker, which putting the list back relies on; it fails on a key opened with the backup privilege, which the native read handles.
        try { return key.GetAccessControl(Sections).GetSecurityDescriptorSddlForm(Sections); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { return RegistryNative.GetSddl(key); }
    }

    private void ApplySecurity(RegistryKey parent, string sub, string sddl, string path)
    {
        // The owner first, while this account can still change it; handing it back to another account needs the restore privilege, so that part may fail quietly.
        try
        {
            using var key = parent.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership) ?? RegistryNative.OpenPrivileged(parent, sub, true);
            if (key is not null)
            {
                var owner = new RegistrySecurity();
                owner.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Owner | AccessControlSections.Group);
                key.SetAccessControl(owner);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or InvalidOperationException or IOException) { }
        try
        {
            using var key = OpenForPermissions(parent, sub) ?? throw new UnauthorizedAccessException();
            var dacl = new RegistrySecurity();
            dacl.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            key.SetAccessControl(dacl);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            throw new UnauthorizedAccessException($"The permissions of '{Describe(path)}' could not be put back.", ex);
        }
    }

    private RegistryKey? OpenForPermissions(RegistryKey parent, string sub)
    {
        try { return parent.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ReadPermissions | RegistryRights.ChangePermissions); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { return privileged ? TakeOwnership(parent, sub) : null; }
    }

    /// <summary>
    /// The classic way in to a key that only SYSTEM may change: the take-ownership privilege lets this account become the owner, and an owner may change the permissions.
    /// The key is backed up with its original owner first, so an undo gives it back.
    /// </summary>
    private static RegistryKey? TakeOwnership(RegistryKey parent, string sub)
    {
        try
        {
            using (var key = parent.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
            {
                if (key is null) return null;
                var security = new RegistrySecurity();
                security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
                key.SetAccessControl(security);
            }
            return parent.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { return RegistryNative.OpenPrivileged(parent, sub, true); }
    }

    /// <summary>Gives this account full control of a key and everything under it, so it can be changed or removed. Needs to own the key, or the backup privileges.</summary>
    private void TakeControl(RegistryKey parent, string sub, bool recurse = true)
    {
        var me = WindowsIdentity.GetCurrent().User?.Value ?? "";
        using (var key = OpenForPermissions(parent, sub))
        {
            if (key is null) throw new UnauthorizedAccessException($"Access to the registry key '{sub}' is denied, and this account does not own it.");
            var security = new RegistrySecurity();
            security.SetSecurityDescriptorSddlForm($"D:P(A;CI;KA;;;{me})(A;CI;KA;;;BA)(A;CI;KA;;;SY)", AccessControlSections.Access);
            key.SetAccessControl(security);
        }
        if (!recurse) return;
        using var opened = OpenKey(parent, sub, false);
        foreach (var child in opened?.GetSubKeyNames() ?? []) TakeControl(parent, sub + "\\" + child);
    }

    // ---- Finding the key ----

    private (RegistryKey Root, string Sub) Open(string path)
    {
        var split = path.IndexOf('\\');
        if (split < 0) throw new ArgumentException("A registry path needs a key under the hive.", nameof(path));
        var hive = path[..split].ToUpperInvariant();
        var rest = path[(split + 1)..];
        // The Windows-wide WOW6432Node keys are named in full, so one view reaches every key without the redirection getting in the way.
        if (hive == "HKCU" && userSid is not null) { hive = "HKU"; rest = userSid + "\\" + rest; }
        if (hive is not ("HKLM" or "HKCU" or "HKU")) throw new ArgumentException("Only HKLM, HKCU and HKU are supported.", nameof(path));
        return (roots.Open(hive) ?? throw new IOException("That part of the registry is not available."), rest);
    }

    private static string Describe(string path) => path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase) ? "HKEY_CURRENT_USER" + path[4..] : path.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ? "HKEY_LOCAL_MACHINE" + path[4..] : path;

    private bool Present(RegistryKey parent, string sub)
    {
        try { using var key = parent.OpenSubKey(sub); return key is not null; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { return true; }
    }

    private RegistryKey? OpenKey(RegistryKey parent, string sub, bool write)
    {
        try { return write ? parent.OpenSubKey(sub, true) : parent.OpenSubKey(sub); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            if (privileged && RegistryNative.OpenPrivileged(parent, sub, write) is { } key) return key;
            throw new UnauthorizedAccessException($"Access to the registry key '{sub}' is denied.", ex);
        }
    }

    private KeyBackup Capture(RegistryKey key, string path)
    {
        var children = new List<KeyBackup>();
        foreach (var child in key.GetSubKeyNames())
        {
            using var sub = OpenKey(key, child, false);
            if (sub is not null) children.Add(Capture(sub, path + "\\" + child));
        }
        string? sddl;
        try { sddl = SecurityOf(key); }
        catch (UnauthorizedAccessException ex) { throw new UnauthorizedAccessException($"The permissions of '{Describe(path)}' cannot be read ({ex.Message}).", ex); }
        return new(path, RegistryNative.ReadValues(key), children, sddl);
    }
}

/// <summary>Where the registry hives come from. The real ones, or a test's own throwaway tree.</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryRoots(Func<string, RegistryKey?> open)
{
    public RegistryKey? Open(string hive) => open(hive.ToUpperInvariant());

    public static RegistryRoots Real { get; } = new(hive => hive switch
    {
        "HKLM" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        "HKCU" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        "HKU" => RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64),
        _ => null
    });

    /// <summary>Every hive is a key under <paramref name="sandbox"/>, so real permissions apply but nothing on the PC is touched.</summary>
    public static RegistryRoots Under(RegistryKey sandbox) => new(hive => sandbox.CreateSubKey(hive, true));
}

/// <summary>Everything one repair changed, kept so the whole repair can be undone in one go: the registry keys it removed or changed, and the files it put back (a setup program in the package cache).</summary>
public sealed record RepairBatch(string Id, DateTimeOffset Created, string Title, IReadOnlyList<KeyBackup> Keys, IReadOnlyList<string>? Files = null, IReadOnlyList<ShortcutBackup>? Links = null, IReadOnlyList<FolderBackup>? Moved = null)
{
    public IReadOnlyList<string> PutBack => Files ?? [];
    /// <summary>The folders the repair set aside (installer caches, a program's own folder), in the order they were set aside.</summary>
    public IReadOnlyList<FolderBackup> SetAside => Moved ?? [];
    /// <summary>The shortcut files and empty folders the repair removed, in the order they were removed.</summary>
    public IReadOnlyList<ShortcutBackup> Shortcuts => Links ?? [];
}

/// <summary>
/// Remembers repairs on disk, as plain JSON files: the latest <c>keep</c> of them, and any that still hold folders in the quarantine for 30 days.
/// What is read is kept in memory until its file changes, so a list of thousands is read from disk once.
/// </summary>
public sealed class RepairHistory(string folder, int keep = 1000)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Dictionary<string, (long Stamp, long Length, RepairBatch Batch)> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    public RepairBatch Save(string title, IReadOnlyList<KeyBackup> keys, DateTimeOffset? now = null, IReadOnlyList<string>? files = null, IReadOnlyList<ShortcutBackup>? shortcuts = null, IReadOnlyList<FolderBackup>? folders = null)
    {
        Directory.CreateDirectory(folder);
        var created = now ?? DateTimeOffset.Now;
        var batch = new RepairBatch(created.ToString("yyyyMMdd-HHmmss-fff"), created, title, keys, files is { Count: > 0 } ? files : null, shortcuts is { Count: > 0 } ? shortcuts : null, folders is { Count: > 0 } ? folders : null);
        // Written to the side first, so a crash or a full disk never leaves a copy that cannot be read.
        var file = FileFor(batch.Id);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(batch, Json));
        File.Move(temporary, file, overwrite: true);
        // The oldest repairs beyond the limit go; one that still holds folders leaves by the clock instead (see Expire), so the quarantine is never cut short by newer repairs.
        foreach (var old in All().Skip(keep).Where(x => x.SetAside.Count == 0)) Remove(old.Id);
        Expire(created);
        return batch;
    }

    public IReadOnlyList<RepairBatch> All()
    {
        if (!Directory.Exists(folder)) return [];
        var batches = new List<RepairBatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    var info = new FileInfo(file);
                    seen.Add(file);
                    if (cache.TryGetValue(file, out var known) && known.Stamp == info.LastWriteTimeUtc.Ticks && known.Length == info.Length) { batches.Add(known.Batch); continue; }
                    if (JsonSerializer.Deserialize<RepairBatch>(File.ReadAllText(file), Json) is not { } batch) continue;
                    cache[file] = (info.LastWriteTimeUtc.Ticks, info.Length, batch);
                    batches.Add(batch);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
            }
            foreach (var gone in cache.Keys.Where(x => !seen.Contains(x)).ToList()) cache.Remove(gone);
        }
        return batches.OrderByDescending(x => x.Created).ToList();
    }

    /// <summary>
    /// Deletes the folders a repair set aside once it is 30 days old, and says how many went. The repair itself stays in the Undo list for what else it changed.
    /// A folder that cannot be deleted from here (it keeps the permissions it had in Program Files) is left, and tried again next time.
    /// </summary>
    public int Expire(DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        var expired = 0;
        foreach (var batch in All().Where(x => x.SetAside.Count > 0 && at - x.Created > QuarantineRetention))
        {
            var gone = batch.SetAside.Where(DeleteStored).ToList();
            if (gone.Count == 0) continue;
            Update(batch.Id, current => current with { Moved = current.SetAside.Where(x => !gone.Contains(x)).ToList() });
            expired += gone.Count;
        }
        return expired;
    }

    // True once the kept copy is gone (or was never there). Only the app's own quarantine is deleted from here; the helper's (where only administrators can write) is the helper's to clear,
    // and a folder of its that is gone counts as expired.
    private bool DeleteStored(FolderBackup kept)
    {
        try
        {
            if (Path.GetDirectoryName(kept.Stored) is not { } holder) return false;
            if (!kept.Stored.StartsWith(SetAsideFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return !Directory.Exists(kept.Stored);
            if (Directory.Exists(kept.Stored)) Directory.Delete(holder, true);
            else if (Directory.Exists(holder) && !Directory.EnumerateFileSystemEntries(holder).Any()) Directory.Delete(holder);
            return !Directory.Exists(kept.Stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>When a quarantined item is deleted automatically.</summary>
    public static DateTimeOffset ExpiresAt(DateTimeOffset created) => created + QuarantineRetention;

    public RepairBatch? Latest() => All().FirstOrDefault();

    public static readonly TimeSpan QuarantineRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Rewrites one saved repair, as when the person kept or removed one of the things it set aside. A repair with nothing left to undo is removed.
    /// </summary>
    public void Update(string id, Func<RepairBatch, RepairBatch> change)
    {
        var batch = All().FirstOrDefault(x => x.Id == id);
        if (batch is null) return;
        var next = change(batch);
        if (next.Keys.Count == 0 && next.PutBack.Count == 0 && next.Shortcuts.Count(x => x.Data is not null) == 0 && next.SetAside.Count == 0) { Remove(id); return; }
        var file = FileFor(id);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
        File.Move(temporary, file, overwrite: true);
    }

    /// <summary>Where the folders a repair sets aside are kept until the repair leaves the Undo tab.</summary>
    public string SetAsideFolder => Path.Combine(folder, "SetAside");

    public void Remove(string id)
    {
        // A repair that leaves the Undo tab (an undone one, or the oldest of ten) takes with it the folders it kept; one an undo put back is no longer there to delete.
        try
        {
            if (File.Exists(FileFor(id)) && JsonSerializer.Deserialize<RepairBatch>(File.ReadAllText(FileFor(id)), Json) is { } batch)
                foreach (var kept in batch.SetAside)
                    if (kept.Stored.Contains(@"\SetAside\", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(kept.Stored) is { } holder && Directory.Exists(holder))
                    {
                        if (Directory.Exists(kept.Stored)) Directory.Delete(holder, true);
                        else if (!Directory.EnumerateFileSystemEntries(holder).Any()) Directory.Delete(holder);
                    }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        try { File.Delete(FileFor(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string FileFor(string id) => Path.Combine(folder, id + ".json");
}
