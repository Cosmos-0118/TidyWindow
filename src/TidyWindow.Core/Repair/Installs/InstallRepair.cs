using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum RepairKind { BrokenEntry, InstallerRecord, InstallLock, RunningInstaller, PendingRestart, BundleRecord, DanglingLinks, InstallerService, MissingPatch, BrokenShortcut, EmptyFolder, InstallerFiles, DamagedProgram, MissingRuntime, DeadService }
public enum RepairLevel { Recommended, Review, Info }

/// <summary>One program as Windows lists it in "Installed apps", read from the registry.</summary>
public sealed record UninstallEntry(string Key, string Name, string Version, string Publisher, string UninstallString, string QuietUninstallString,
    string InstallLocation, string DisplayIcon, bool WindowsInstaller, bool SystemComponent, bool NoRemove, bool IsUpdate, string BundleProvider = "", string InstallSource = "", string WingetId = "", bool Portable = false)
{
    public string KeyName => Key[(Key.LastIndexOf('\\') + 1)..];

    /// <summary>
    /// Installed from the Visual Studio Installer's package cache, which is where everything Visual Studio sets up comes from. Most of it repairs like any other program (IIS Express, Web Deploy, LocalDB),
    /// but a few packages (the .NET SDK) refuse to run on their own, which only the package's launch conditions say: <see cref="IInstallSystem.RefusesWithoutVisualStudio"/> decides, this only says where to look.
    /// </summary>
    public bool FromVisualStudioCache => InstallSource.Replace('/', '\\').Contains(@"\Microsoft\VisualStudio\Packages\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Visual Studio puts " from Visual Studio" in the name of the packages that refuse to run without it: enough on its own when the saved installer cannot be read.</summary>
    public bool NamedFromVisualStudio => Name.Contains(" from Visual Studio", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A product Windows Installer knows about. <see cref="Context"/> is Machine, User or Managed (installed for one user by an administrator). <see cref="Publisher"/> is who its record says made it, when it says.</summary>
public sealed record MsiProduct(string Code, string Context, string Sid, string Name, string? LocalPackage, string Publisher = "");

public sealed record RunningInstaller(int Id, string Name, DateTimeOffset? Started);

/// <summary>
/// An update (patch) a program wears whose saved .msp file is gone, or is there but empty or not a patch (<see cref="Damaged"/>). <see cref="Keys"/> are the registrations of that patch to remove: the program's own links to it, and the patch's shared records when nothing else wears it.
/// <see cref="TransformValues"/> are the values inside keys the program keeps for itself that name the update (the update's transform, such as ":SP1.1;:#SP1.1"), and <see cref="MultiStringValues"/> the lists
/// (AllPatches, Patches) the update's packed code is one entry of; the entry goes, and the list with the other entries stays.
/// </summary>
public sealed record DeadPatch(string Patch, string File, IReadOnlyList<string> Programs, IReadOnlyList<string> Keys, bool Damaged = false, IReadOnlyList<ValueRef>? TransformValues = null, IReadOnlyList<ValueRef>? MultiStringValues = null);

/// <summary>Something wrong that a repair can fix, with exactly the registry keys that fixing it removes. <see cref="Missing"/> and <see cref="Damaged"/> are the files an installed program has lost or that are broken, which fixing it puts back.</summary>
public sealed record RepairFinding(string Id, RepairKind Kind, string Title, string Detail, string Evidence, RepairLevel Level, IReadOnlyList<string> Keys, int? ProcessId = null,
    FootprintRequest? Footprint = null, IReadOnlyList<ValueRef>? Links = null, MsiProduct? Product = null, bool Alive = false, bool ServiceStuck = false, UninstallEntry? Entry = null,
    IReadOnlyList<string>? Shortcuts = null, bool MachineShortcuts = false, IReadOnlyList<string>? Folders = null, bool MachineFolders = false, DeadPatch? Patch = null, bool ServiceDisabled = false,
    IReadOnlyList<string>? Missing = null, IReadOnlyList<string>? Damaged = null, RuntimeNeed? Runtime = null, PythonPip? Pip = null, BrokenStoreApp? Store = null)
{
    /// <summary>Every file fixing this has to put back.</summary>
    public IReadOnlyList<string> Lost => [.. Missing ?? [], .. Damaged ?? []];

    // A product's record always reaches Windows-wide keys, even a per-user one, because Windows Installer keeps its bookkeeping under UserData.
    // A Burn bundle's record is only its list entry and its dependency records, which sit in the same hive as the entry: a per-user bundle never reaches Windows-wide keys.
    public bool NeedsAdmin => (Footprint is not null && (Footprint.Kind != "bundle" || Keys.Any(InstallRepair.IsMachine))) || ServiceStuck || ServiceDisabled || MachineShortcuts || MachineFolders || Keys.Any(InstallRepair.IsMachine) || (Links?.Any(x => InstallRepair.IsMachine(x.Path)) ?? false)
        || (Kind == RepairKind.DamagedProgram && (Product is not null ? Product.Context != "User" : Store is not null || (Pip?.Machine ?? (Entry is not null && InstallRepair.IsMachine(Entry.Key))))) || Runtime is not null;
    public bool CanFix => Keys.Count > 0 || ProcessId is not null || Footprint is not null || Links is { Count: > 0 } || ServiceStuck || ServiceDisabled || Shortcuts is { Count: > 0 } || Folders is { Count: > 0 }
        || (Kind == RepairKind.DamagedProgram && Level != RepairLevel.Info) || Runtime is not null;
}

public sealed record RepairScan(IReadOnlyList<UninstallEntry> Entries, IReadOnlyList<MsiProduct> Products, IReadOnlyList<RepairFinding> Findings);

/// <summary>Everything the scan needs to know about the PC, so the checks can be tested without touching a real one.</summary>
public interface IInstallSystem
{
    IReadOnlyList<UninstallEntry> Entries();
    IReadOnlyList<MsiProduct> Products();
    /// <summary>Windows Installer's own answer for a product code; -1 means it has never heard of it.</summary>
    int ProductState(string code);
    bool FileExists(string path);
    bool FolderExists(string path);
    bool DriveAvailable(string path);
    string? FindOnPath(string fileName);
    string Expand(string text);
    bool InstallLockExists();
    bool InstallerBusy();
    IReadOnlyList<RunningInstaller> Installers();
    IReadOnlyList<string> PendingRestart();
    bool EndProcess(int id);
    /// <summary>Programs Windows Installer holds only part of a record for, which it cannot repair, remove or reinstall.</summary>
    IReadOnlyList<MsiProduct> Ghosts() => [];
    /// <summary>Links under upgrade codes that name a program Windows Installer no longer has.</summary>
    IReadOnlyList<ValueRef> DanglingLinks() => [];
    /// <summary>Whether any file or folder Windows Installer recorded for the product is still on the PC: a program with no install folder in its list entry can still be installed.</summary>
    bool ProductFilesPresent(MsiProduct product) => false;
    /// <summary>The program and library files Windows Installer put on the PC for a product, and which of them are certainly gone.</summary>
    ProductFiles FilesOf(MsiProduct product) => new(0, []);
    /// <summary>The products Windows Installer put each of these files on the PC for, by product code.</summary>
    IReadOnlyList<(string File, string Code)> OwnersOf(IReadOnlyCollection<string> files) => [];
    /// <summary>Whether Windows says this file is not there. One it will not answer about (no permission, a drive that is not plugged in) is not called gone.</summary>
    bool FileGone(string path) => !FileExists(path) && !FolderExists(path) && DriveAvailable(path);
    /// <summary>The libraries a program or library file is linked to by name, all of which Windows must find before the program can start; none when it cannot be read.</summary>
    IReadOnlyList<string> LibrariesOf(string program) => [];
    /// <summary>Whether Windows would find (or could find, when it cannot be told) a library outside the program's own folder: in Windows, on the PATH, in a folder the program is registered with.</summary>
    bool LibraryElsewhere(string program, string library) => false;
    /// <summary>Whether a program or library file was changed after it was installed and is no longer what its maker signed: a bad disk or memory, a virus, or a patch. A file its maker never signed is never called changed.</summary>
    bool Altered(string path) => false;
    /// <summary>Whether a program is built for 64-bit Windows (true) or 32-bit (false); null for any other kind, or when it cannot be read.</summary>
    bool? Is64Bit(string program) => null;
    /// <summary>Whether Windows' own library folder for 64-bit or 32-bit programs holds this library.</summary>
    bool LibraryInWindows(string library, bool bits64) => false;
    /// <summary>The text of a small settings file, or null when there is none or it cannot be read.</summary>
    string? ReadSmallText(string path) => null;
    /// <summary>The shared .NET runtimes on the PC, by framework name.</summary>
    IReadOnlyList<(string Name, Version Version)> DotNetRuntimes(bool bits64) => [];
    /// <summary>The Windows services that are programs of their own (not drivers, not the ones Windows hosts itself).</summary>
    IReadOnlyList<ServiceProgram> ServicePrograms() => [];
    /// <summary>The Store-style apps of this account that have lost or broken program files.</summary>
    IReadOnlyList<BrokenStoreApp> BrokenStoreApps() => [];
    /// <summary>The Pythons on the PC, each with what its pip has lost.</summary>
    IReadOnlyList<PythonPip> PythonPips() => [];
    /// <summary>The program files WinGet's own record says a portable package consists of.</summary>
    IReadOnlyList<string> PortableFiles(UninstallEntry entry) => [];
    /// <summary>The folders directly in a folder, or none when it cannot be read.</summary>
    IReadOnlyList<string> FoldersIn(string folder) => [];
    /// <summary>Whether a file of this name is in the folder or a few levels below it.</summary>
    bool ContainsFile(string folder, string fileName) => false;
    /// <summary>A Burn bundle (by its own id) that still has installed Windows Installer products listing it as their dependent: its program is still on the PC.</summary>
    bool BundleHasChildren(string bundleId) => false;
    /// <summary>The Windows Installer service is stuck starting or stopping, with nothing installing.</summary>
    bool InstallerServiceStuck() => false;
    /// <summary>The Windows Installer service is set to Disabled, which fails every install with error 1719 (the Windows Installer Service could not be accessed).</summary>
    bool InstallerServiceDisabled() => false;
    /// <summary>Whether a program's uninstaller file is certainly broken: an executable or library that is cut short or does not start like one (an empty file, a corrupt download), or an .msi that is not an installer file. A file that merely cannot be read right now is not called damaged.</summary>
    bool UninstallerDamaged(string path) => false;
    /// <summary>Whether the unins000.dat that an Inno Setup uninstaller needs is certainly broken (too small to hold its data). One that cannot be read right now is not called damaged.</summary>
    bool InnoDataDamaged(string path) => false;
    /// <summary>Called once at the start of every scan, so anything read from the registry for the last scan is read again.</summary>
    void BeginScan() { }
    /// <summary>Called once every check of a scan is done, so what it learned can be kept for the next.</summary>
    void EndScan() { }
    /// <summary>Updates whose saved patch file is gone (or is there but empty or not a patch) while a program still wears them: what repairing, updating or removing that program trips over (error 1612 or 1714).</summary>
    IReadOnlyList<DeadPatch> DeadPatches() => [];
    /// <summary>Whether the file Windows Installer saved for a program is there but unusable: empty, cut short, not an installer file at all, or another program's. A file that merely cannot be read right now is not called damaged.</summary>
    bool SavedCopyDamaged(MsiProduct product) => false;
    /// <summary>Whether the program's own saved installer says it can only be changed through the Visual Studio Installer (a launch condition refuses every other run).</summary>
    bool RefusesWithoutVisualStudio(MsiProduct product) => false;
    /// <summary>Windows Installer's saved rollback information, left behind by an install that was cut short.</summary>
    bool InstallRollbackExists() => false;
    /// <summary>Removes a folder only if nothing is in it; returns whether it is gone.</summary>
    bool RemoveEmptyFolder(string path) => true;
    /// <summary>The files directly in a folder, or none when it cannot be read.</summary>
    IReadOnlyList<string> FilesIn(string folder) => [];
    /// <summary>The folders Windows lists shortcuts from: the Start menu, the desktops, the taskbar's pins and the Send to menu.</summary>
    IReadOnlyList<ShortcutRoot> ShortcutRoots() => [];
    /// <summary>Every .lnk and .url file in those folders (the Start menu's subfolders included), read without resolving them.</summary>
    IReadOnlyList<ShortcutFile> Shortcuts() => [];
    /// <summary>Every folder under a Start menu, with what is directly in it.</summary>
    IReadOnlyList<ShortcutFolder> ShortcutFolders() => [];
    /// <summary>Tells Windows these shortcuts or folders changed, so the Start menu, search and Explorer drop them without a restart.</summary>
    void ShellChanged(IReadOnlyList<string> paths) { }
    /// <summary>
    /// The folders Windows Installer and Burn keep for a product code that are still on disk: the icon folders (C:\Windows\Installer, %APPDATA%\Microsoft\Installer),
    /// and with <paramref name="packageCache"/> the Package Cache folders named after it.
    /// </summary>
    IReadOnlyList<string> InstallerLeftovers(string code, bool packageCache) => [];
    /// <summary>Icon folders under C:\Windows\Installer (and the per-user one) whose product Windows Installer has no record of anywhere, and that have not changed for two days.</summary>
    IReadOnlyList<string> OrphanInstallerFolders() => [];
    /// <summary>Visual Studio instance folders (Program Files\Microsoft Visual Studio\18\Community) that hold files but that Visual Studio has no record of: its installer refuses to install into them.</summary>
    IReadOnlyList<string> OrphanProgramFolders() => [];
    /// <summary>The hidden C:\Config.Msi where an install that was cut short left its rollback files; null when it is not there.</summary>
    string? RollbackFolder() => null;
    /// <summary>The instances Visual Studio's installer has records of (their folders and ids); null when those records cannot be found or read, so nothing is called leftover on a guess.</summary>
    StudioInstances? VisualStudioInstances() => null;
    /// <summary>Visual Studio is being installed, changed or used (or Windows Installer is busy): its list entries and folders are in flux and nothing about them is judged.</summary>
    bool VisualStudioBusy() => InstallerBusy();
}

/// <summary>Whatever changes registry keys: the signed-in user's own, or the elevated helper. Every change hands back a full copy so it can be undone.</summary>
public interface IKeyEditor
{
    bool IsAllowed(string path) => true;
    /// <summary>Whether this one value of the key may be removed or changed. By default whatever may be changed on the key.</summary>
    bool IsValueAllowed(string path, string name) => IsAllowed(path);
    /// <summary>Whether this one value may be taken out of its key: by default what may also be changed. The startup lists' values can be removed but never written.</summary>
    bool IsValueRemovable(string path, string name) => IsValueAllowed(path, name);
    /// <summary>Whether a copy may be put back: its key may be changed, or it holds only values that may be.</summary>
    bool CanRestore(KeyBackup backup) => IsAllowed(backup.Path);
    bool Exists(string path);
    KeyBackup? Snapshot(string path);
    KeyBackup? Delete(string path);
    KeyBackup? DeleteValue(string path, string name);
    KeyBackup? SetText(string path, string name, string value);
    /// <summary>Takes one entry out of a list value (REG_MULTI_SZ), leaving the others. Hands back a copy of the old value, or null when the value or the entry is not there.</summary>
    KeyBackup? RemoveMultiStringItem(string path, string name, string item) => null;
    void Restore(KeyBackup backup);
    FootprintPlan Footprint(FootprintRequest request);
}

public static partial class InstallRepair
{
    public const int Unknown = -1;

    public static bool IsMachine(string path) => path.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase);

    public const string InstallLockKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress";
    public const string InstallRollbackKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Rollback";
    /// <summary>INSTALLSTATE_DEFAULT: Windows Installer says the program is installed on this PC.</summary>
    private const int InstalledState = 5;
    private static readonly string[] UpdateTypes = ["Update", "Hotfix", "Security Update", "Update Rollup", "Service Pack"];

    /// <param name="shortcuts">Also look through the Start menu, desktops, taskbar and Send to menu for shortcuts that lead nowhere; a caller that only wants the install records leaves it out.</param>
    /// <param name="listed">Told the programs and products as soon as they are read, on a thread of its own, while the checks run.</param>
    /// <remarks>Nothing here changes the PC, so the checks run at the same time; what they find is still listed in one fixed order.</remarks>
    public static RepairScan Scan(IInstallSystem system, bool shortcuts = true, Action<IReadOnlyList<UninstallEntry>, IReadOnlyList<MsiProduct>>? listed = null)
    {
        system.BeginScan();
        IReadOnlyList<UninstallEntry> entries = [];
        IReadOnlyList<MsiProduct> products = [];
        Together(() => entries = system.Entries(), () => products = system.Products());
        // Which shortcuts there are says what a program is opened by, and which of them lead nowhere: they are read once for both.
        var links = new Lazy<IReadOnlyList<ShortcutFile>>(() => shortcuts ? system.Shortcuts() : []);

        IReadOnlyList<ShortcutGroup> stale = [];
        List<(MsiProduct Product, ProductFiles Files)> lost = [];
        // Runtimes programs wait for are noted along the way, by every check that looks at a program.
        var needs = new System.Collections.Concurrent.ConcurrentBag<(string Program, string File, RuntimeNeed Need)>();
        var services = new Lazy<IReadOnlyList<ServiceProgram>>(() => DeadServices(system));
        Func<IEnumerable<RepairFinding>>[] checks =
        [
            () => BrokenEntries(system, entries),
            () => BrokenRecords(system, products, entries),
            () => Ghosts(system, products),
            () => DeadPatches(system),
            () => DanglingLinks(system),
            () => StuckInstalls(system),
            () => DamagedEntries(system, entries, links, services, needs.Add),
            () => shortcuts ? OrphanedInstallerFindings(system) : [],
            () => shortcuts ? OrphanedProgramFindings(system) : [],
            () => BrokenPips(system, products),
            () => shortcuts ? StoreAppFindings(system) : []
        ];
        var found = new List<RepairFinding>[checks.Length];
        Together([
            .. checks.Select((check, at) => (Action)(() => found[at] = [.. check()])),
            () => lost = LostFiles(system, products, entries, needs.Add),
            () => { if (shortcuts) stale = StaleShortcuts(system, links.Value); },
            () => listed?.Invoke(entries, products)
        ]);

        // A program with nothing left to repair it from is already reported as that, and a shortcut that is dead only because its program lost the file works again once the program is repaired.
        var recorded = found[1].Select(x => x.Evidence).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dead = stale.SelectMany(x => x.Links).SelectMany(x => NeededBy(system, x.File)).Where(system.FileGone).Concat(services.Value.Select(x => x.Program)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AddOwned(system, lost, products, dead);
        var damaged = DamagedProducts(system, [.. lost.Where(x => !recorded.Contains(x.Product.Code))], entries, dead).Concat(found[6]).ToList();
        var coming = damaged.Where(x => x.CanFix).SelectMany(x => x.Lost)
            // The same for one whose saved installer is lost as well: getting that back brings its files back.
            .Concat(lost.Where(x => recorded.Contains(x.Product.Code)).SelectMany(x => x.Files.Missing))
            // A program that also lost its uninstaller is reported for that, and is just as much still here.
            .Concat(found[0].Where(x => x is { Alive: true, Entry: not null }).Select(x => MainFile(system, x.Entry!)).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = damaged.SelectMany(x => x.Lost).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A runtime that is installed but has lost its own files is repaired as that, and is then there again.
        var needed = needs.Where(x => !files.Any(y => string.Equals(Path.GetFileName(y), x.Need.Wanted, StringComparison.OrdinalIgnoreCase)));
        found[6] = [.. damaged, .. RuntimeFindings(needed), .. DeadServiceFindings(system, services.Value, entries, files), .. StaleShortcutFindings(system, stale, coming)];
        system.EndScan();
        return new(entries, products, [.. found.SelectMany(x => x)]);
    }

    // ---- Programs that Windows still lists but that cannot be removed or reinstalled ----

    private static IEnumerable<RepairFinding> BrokenEntries(IInstallSystem system, IReadOnlyList<UninstallEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.IsUpdate) continue;
            var code = ProductCode(entry);
            // A hidden entry is checked only when it is a Windows Installer product: Burn's child packages hide themselves, and one Windows Installer has forgotten still blocks a reinstall.
            if (entry.SystemComponent && code is null) continue;
            if (code is not null)
            {
                if (system.ProductState(code) != Unknown) continue;
                yield return new($"entry:{entry.Key}", RepairKind.BrokenEntry, entry.Name,
                    "Windows Installer has no record of this program any more, so removing or reinstalling it fails. Only the list entry is left over.",
                    entry.Key, RepairLevel.Recommended, [entry.Key]);
                continue;
            }

            // WinGet removes a portable package itself, so its uninstall command always looks fine; with its folder gone there is nothing left to remove but the entry.
            if (PortableGone(system, entry))
            {
                yield return new($"entry:{entry.Key}", RepairKind.BrokenEntry, entry.Name, "WinGet unpacked this program into a folder that is gone, so only the list entry is left over.",
                    entry.Key, RepairLevel.Recommended, [entry.Key], Alive: false, Entry: entry);
                continue;
            }

            // Visual Studio's installer outlives the instances it removed, so an entry for one that is gone still has an uninstaller that exists: the instance records say whether the instance does.
            if (StudioLeftover(system, entry) is { } leftover)
            {
                yield return new($"entry:{entry.Key}", RepairKind.BrokenEntry, entry.Name, leftover, entry.Key, RepairLevel.Recommended, [entry.Key], Alive: false, Entry: entry);
                continue;
            }
            var command = string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString;
            string reason;
            string? innoData = null;
            var broken = false;
            if (string.IsNullOrWhiteSpace(command))
            {
                if (entry.NoRemove) continue;
                reason = "It has no uninstaller.";
            }
            else
            {
                var found = Launched(system, command);
                innoData = MissingInnoData(system, command);
                if (innoData is null)
                {
                    if (found.Count == 0 || found.Any(x => Usable(system, x) || IsUri(x))) continue;
                    // A program on a drive that is not plugged in is not broken, only out of reach.
                    if (found.Any(x => !system.DriveAvailable(system.Expand(x)))) continue;
                    // An uninstaller that is there but empty or cut short (a failed download, a crash while it was written) fails just the same, and is the program's own proof that it is installed.
                    broken = found.Any(x => Exists(system, x));
                    reason = broken ? "Its uninstaller file is empty or damaged." : "Its uninstaller is missing.";
                }
                else reason = system.FileExists(innoData) ? $"Its uninstaller needs {Path.GetFileName(innoData)}, which is empty or damaged." : $"Its uninstaller needs {Path.GetFileName(innoData)}, which is missing.";
            }

            // An uninstaller that is there is proof enough that the program is.
            var alive = innoData is not null || broken || StillThere(system, entry) || (entry.BundleProvider.Length > 0 && system.BundleHasChildren(entry.KeyName));
            // Only an entry that says where the program lives, with every one of those places gone, is called safe to remove.
            var named = entry.InstallLocation.Trim().Length > 0 || entry.DisplayIcon.Trim().Length > 0;
            var cached = CacheMarker().IsMatch(command ?? "");
            var (detail, level) =
                innoData is not null ? ($"{reason} Inno Setup writes that file when the program is installed and it cannot be rebuilt, so Windows cannot uninstall the program. Installing the same version over it puts it back, which TidyWindow can do with WinGet when downloading is allowed.", RepairLevel.Review)
                : broken ? ($"{reason} The program's files are probably still on this PC, so check that you no longer need it before removing the entry. TidyWindow first looks for another uninstaller in the program's folder, and failing that for the original installer to put one back.", RepairLevel.Review)
                : alive ? ($"{reason} The program's files are still on this PC, so check that you no longer need it before removing the entry.", RepairLevel.Review)
                : cached ? ($"{reason} Windows keeps it in a cache that has been cleared. Running the program's installer again restores it; remove the entry only if you do not want the program.", RepairLevel.Review)
                : !named ? ($"{reason} It does not say where the program lives, so TidyWindow cannot tell whether it is still installed.", RepairLevel.Review)
                : ($"{reason} The program's files are gone too, so this entry only blocks reinstalling.", RepairLevel.Recommended);
            // A Burn bundle (Python, Visual C++ and many more) also keeps dependency records that name it, and they go with it.
            yield return entry.BundleProvider.Length > 0
                ? new($"entry:{entry.Key}", RepairKind.BundleRecord, entry.Name, detail, entry.Key, level, [entry.Key], Footprint: new("bundle", Keys: [entry.Key]), Alive: alive, Entry: entry)
                : new($"entry:{entry.Key}", RepairKind.BrokenEntry, entry.Name, detail, entry.Key, level, [entry.Key], Alive: alive, Entry: entry);
        }
    }

    public static string? ProductCode(UninstallEntry entry)
    {
        var name = entry.KeyName;
        var msiexec = MsiExec().IsMatch(entry.UninstallString) || MsiExec().IsMatch(entry.QuietUninstallString);
        if (ProductGuid().IsMatch(name) && (entry.WindowsInstaller || msiexec)) return name.ToUpperInvariant();
        foreach (var text in new[] { entry.UninstallString, entry.QuietUninstallString })
            if (MsiExec().IsMatch(text) && MsiCode().Match(text) is { Success: true } match) return match.Groups[1].Value.ToUpperInvariant();
        return null;
    }

    /// <summary>Whether the command a list entry runs to uninstall points at something that is there.</summary>
    public static bool HasUninstaller(IInstallSystem system, UninstallEntry entry)
    {
        // The shared Visual Studio Installer is there, but it has no installation left to uninstall.
        if (StudioLeftover(system, entry) is not null) return false;
        var command = string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString;
        if (string.IsNullOrWhiteSpace(command)) return false;
        var found = Launched(system, command);
        return found.Count > 0 && found.Any(x => Usable(system, x) || IsUri(x)) && MissingInnoData(system, command) is null;
    }

    /// <summary>Whether an uninstall command's file is there and not certainly broken (an empty or cut-short file).</summary>
    internal static bool Usable(IInstallSystem system, string candidate)
    {
        if (!Exists(system, candidate)) return false;
        var path = system.Expand(candidate.Trim().Trim('"'));
        // A bare name found through PATH is a system program, which is never judged by its bytes.
        return path.IndexOfAny(['\\', '/']) < 0 || !system.UninstallerDamaged(path);
    }

    /// <summary>
    /// Inno Setup's uninstaller (unins000.exe) only runs with the unins000.dat beside it. The .dat is written when the program is installed and is not in the setup program,
    /// so a program whose .dat is gone, or is empty or cut short, cannot be uninstalled. Returns that .dat, or null when the command is not an Inno uninstaller or has its data.
    /// </summary>
    internal static string? MissingInnoData(IInstallSystem system, string command)
    {
        foreach (var candidate in Launched(system, command))
        {
            var path = system.Expand(candidate.Trim().Trim('"'));
            if (!InnoUninstaller().IsMatch(Path.GetFileName(path)) || !system.FileExists(path)) continue;
            return InnoDataProblem(system, path);
        }
        return null;
    }

    /// <summary>The unins000.dat beside an Inno Setup uninstaller when it is gone or empty or cut short; null when the file is not an Inno uninstaller or has its data.</summary>
    internal static string? InnoDataProblem(IInstallSystem system, string uninstallerPath)
    {
        if (!InnoUninstaller().IsMatch(Path.GetFileName(uninstallerPath))) return null;
        var data = Path.ChangeExtension(uninstallerPath, ".dat");
        return system.FileExists(data) && !system.InnoDataDamaged(data) ? null : data;
    }

    private static readonly string[] Hosts = ["cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "rundll32", "sdbinst"];

    /// <summary>
    /// What an uninstall command has to find to work. Where it only hands a script or library to a system host (cmd, PowerShell, rundll32), that script or library is what counts:
    /// the host itself is always there, so a deleted script would otherwise look healthy.
    /// </summary>
    private static List<string> Launched(IInstallSystem system, string command)
    {
        var found = Candidates(command).ToList();
        if (found.Count == 0 || !Hosts.Contains(Path.GetFileNameWithoutExtension(system.Expand(found[0].Trim().Trim('"'))), StringComparer.OrdinalIgnoreCase)) return found;
        var wrapped = IconCommand.Targets(command, system.Expand).Select(x => x.Path).Where(x => x.IndexOfAny(['\\', '/']) >= 0).ToList();
        // The application-compatibility installer is what the system provides; the database it is handed is what the command needs.
        if (string.Equals(Path.GetFileNameWithoutExtension(system.Expand(found[0].Trim().Trim('"'))), "sdbinst", StringComparison.OrdinalIgnoreCase))
        {
            wrapped.RemoveAll(x => string.Equals(Path.GetFileNameWithoutExtension(x), "sdbinst", StringComparison.OrdinalIgnoreCase));
            wrapped.AddRange(RootedFiles(command, [".sdb"]).Select(system.Expand));
        }
        return wrapped.Count > 0 ? wrapped : found;
    }

    private static bool Exists(IInstallSystem system, string candidate)
    {
        var path = system.Expand(candidate.Trim().Trim('"'));
        if (path.Length == 0) return false;
        if (path.IndexOfAny(['\\', '/']) < 0)
            return system.FindOnPath(path) is not null || (!Path.HasExtension(path) && system.FindOnPath(path + ".exe") is not null);
        return system.FileExists(path) || (!Path.HasExtension(path) && system.FileExists(path + ".exe"));
    }

    private static bool IsUri(string candidate) => candidate.Contains(':') && !candidate.Contains('\\') && !candidate.Contains('/');

    /// <summary>The files an uninstall command might be running: quoted text, text up to an executable extension, or each leading run of words.</summary>
    public static IEnumerable<string> Candidates(string command)
    {
        var text = command.Trim();
        if (text.Length == 0) yield break;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end > 1) yield return text[1..end];
            yield break;
        }
        if (ExecutablePrefix().Match(text) is { Success: true } match)
        {
            yield return match.Groups[1].Value;
            // A prefix that swallowed a switch ("uninst /app=C:\Vendor\app.exe") may have taken an argument for the program's name.
            if (!SwitchInside().IsMatch(match.Groups[1].Value)) yield break;
        }
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var count = words.Length; count >= 1; count--) yield return string.Join(' ', words.Take(count));
    }

    private static bool StillThere(IInstallSystem system, UninstallEntry entry)
    {
        var folder = system.Expand(entry.InstallLocation.Trim().Trim('"'));
        if (folder.Length > 0 && system.FolderExists(folder)) return true;
        var icon = entry.DisplayIcon.Trim();
        if (icon.Length == 0) return false;
        icon = icon.StartsWith('"') && icon.IndexOf('"', 1) is > 0 and var end ? icon[1..end] : icon;
        var comma = icon.LastIndexOf(',');
        if (comma > 0 && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma];
        return system.FileExists(system.Expand(icon.Trim().Trim('"')));
    }

    // ---- Windows Installer records whose saved installer file is gone ----

    // Every saved copy is opened and checked against its product, which is worth several threads on a PC with hundreds of them.
    private static IEnumerable<RepairFinding> BrokenRecords(IInstallSystem system, IReadOnlyList<MsiProduct> products, IReadOnlyList<UninstallEntry> entries) =>
        products.AsParallel().AsOrdered().WithDegreeOfParallelism(Workers).Select(x => BrokenRecord(system, x, entries)).OfType<RepairFinding>();

    private static RepairFinding? BrokenRecord(IInstallSystem system, MsiProduct product, IReadOnlyList<UninstallEntry> entries)
    {
        // A record with no saved copy named at all is as broken as one naming a file that is gone, but only when Windows Installer says the program is installed:
        // a program that is only advertised has no saved copy yet.
        var unnamed = string.IsNullOrWhiteSpace(product.LocalPackage);
        var damaged = false;
        if (unnamed ? system.ProductState(product.Code) != InstalledState : system.FileExists(product.LocalPackage!) && !(damaged = system.SavedCopyDamaged(product))) return null;
        var arp = entries.Where(x => string.Equals(x.KeyName, product.Code, StringComparison.OrdinalIgnoreCase)).ToList();
        var alive = arp.Any(x => StillThere(system, x)) || system.ProductFilesPresent(product);
        var name = string.IsNullOrWhiteSpace(product.Name) ? arp.FirstOrDefault()?.Name ?? product.Code : product.Name;
        var keys = RecordKeys(product).Concat(arp.Select(x => x.Key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var lost = unnamed ? "Windows Installer has no saved copy recorded that it needs to repair or uninstall this program"
            : damaged ? "Windows Installer's saved copy of this program's installer is damaged (empty, cut short or not its installer), so it cannot repair or uninstall the program"
            : "Windows Installer lost the saved copy it needs to repair or uninstall this program";
        return new($"record:{product.Code}", RepairKind.InstallerRecord, name,
            alive ? $"{lost}, and the program is still on this PC. TidyWindow first tries to restore the copy from the program's own installer files; if it cannot, it removes the record so the program can be installed again."
                  : $"{lost}, and the program is gone. Its leftover record blocks installing it again.",
            product.Code, alive ? RepairLevel.Review : RepairLevel.Recommended, keys,
            Footprint: new("product", product.Code, product.Context, product.Sid, arp.Select(x => x.Key).ToList()), Product: product, Alive: alive);
    }

    /// <summary>Programs whose record Windows Installer holds only half of, as an interrupted repair or a half-finished undo leaves them.</summary>
    private static IEnumerable<RepairFinding> Ghosts(IInstallSystem system, IReadOnlyList<MsiProduct> products)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ghost in system.Ghosts())
        {
            if (products.Any(x => string.Equals(x.Code, ghost.Code, StringComparison.OrdinalIgnoreCase)) || !seen.Add(ghost.Code)) continue;
            yield return new($"ghost:{ghost.Code}", RepairKind.InstallerRecord, string.IsNullOrWhiteSpace(ghost.Name) ? ghost.Code : ghost.Name,
                "Windows Installer holds part of this program's record but not the rest, so it can neither repair, remove nor reinstall it. This is what an install or repair that was cut short leaves behind. Removing the rest of the record lets the program be installed again.",
                ghost.Code, RepairLevel.Review, RecordKeys(ghost), Footprint: new("product", ghost.Code, ghost.Context, ghost.Sid), Product: ghost);
        }
    }

    /// <summary>Updates whose saved file is gone: the program still lists them, so repairing, updating or removing it asks for a file that no longer exists.</summary>
    private static IEnumerable<RepairFinding> DeadPatches(IInstallSystem system)
    {
        foreach (var patch in system.DeadPatches())
        {
            var programs = patch.Programs.Count == 0 ? "a program" : string.Join(", ", patch.Programs.Take(3)) + (patch.Programs.Count > 3 ? $" and {patch.Programs.Count - 3} more" : "");
            yield return new($"patch:{patch.Patch}", RepairKind.MissingPatch, $"{(patch.Damaged ? "Damaged" : "Missing")} update file for {(patch.Programs.Count == 0 ? "a program" : patch.Programs[0])}",
                $"{programs} wears an update whose saved file ({Path.GetFileName(patch.File)}) is {(patch.Damaged ? "damaged" : "gone")}, so repairing, updating or removing it can fail with error 1612 or 1714. TidyWindow first looks for that update's own .msp file and puts it back; only when none is found does it remove the update's registration, which lets Windows Installer carry on (the changes the update made to the program's files stay).",
                patch.File, RepairLevel.Review, patch.Keys, Patch: patch);
        }
    }

    private static IEnumerable<RepairFinding> DanglingLinks(IInstallSystem system)
    {
        var links = system.DanglingLinks();
        if (links.Count == 0) yield break;
        yield return new("links", RepairKind.DanglingLinks, "Leftover links to removed programs",
            "Windows Installer still has links to older versions of programs that are no longer installed. A new install of the same program can follow one and ask for an installer file that no longer exists.",
            links.Count == 1 ? "1 link" : $"{links.Count} links", RepairLevel.Recommended, [], Links: links);
    }

    /// <summary>The registry keys Windows Installer keeps for one product.</summary>
    public static IReadOnlyList<string> RecordKeys(MsiProduct product)
    {
        var packed = Pack(product.Code);
        var data = $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\{(product.Context == "Machine" ? "S-1-5-18" : product.Sid)}\Products\{packed}";
        if (product.Context == "Managed")
        {
            var managed = $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Managed\{product.Sid}\Installer";
            return [data, $@"{managed}\Products\{packed}", $@"{managed}\Features\{packed}"];
        }
        return product.Context == "Machine"
            ? [data, $@"HKLM\SOFTWARE\Classes\Installer\Products\{packed}", $@"HKLM\SOFTWARE\Classes\Installer\Features\{packed}"]
            : [data, $@"HKCU\SOFTWARE\Microsoft\Installer\Products\{packed}", $@"HKCU\SOFTWARE\Microsoft\Installer\Features\{packed}"];
    }

    /// <summary>What it takes to remove one program from the list by hand: its entry, plus Windows Installer's record when it has one.</summary>
    public static IReadOnlyList<string> RemovalKeys(UninstallEntry entry, IReadOnlyList<MsiProduct> products)
    {
        var keys = new List<string> { entry.Key };
        if (ProductCode(entry) is { } code)
            foreach (var product in products.Where(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
                keys.AddRange(RecordKeys(product));
        return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Turns {AABBCCDD-EEFF-GGHH-IIJJ-KKLLMMNNOOPP} into the 32 characters Windows Installer uses as a key name.</summary>
    public static string Pack(string code)
    {
        var hex = code.Trim('{', '}').Replace("-", "");
        if (hex.Length != 32) throw new ArgumentException("That is not a product code.", nameof(code));
        var packed = new StringBuilder(32);
        packed.Append(Reverse(hex[..8])).Append(Reverse(hex[8..12])).Append(Reverse(hex[12..16]));
        for (var i = 16; i < 32; i += 2) packed.Append(hex[i + 1]).Append(hex[i]);
        return packed.ToString().ToUpperInvariant();
    }

    /// <summary>The reverse of <see cref="Pack"/>: the product code a 32 character key name stands for.</summary>
    public static string Unpack(string packed)
    {
        if (packed.Length != 32) throw new ArgumentException("That is not a packed code.", nameof(packed));
        var code = Pack("{" + packed.Insert(20, "-").Insert(16, "-").Insert(12, "-").Insert(8, "-") + "}");
        return "{" + code.Insert(20, "-").Insert(16, "-").Insert(12, "-").Insert(8, "-") + "}";
    }

    private static string Reverse(string text) { var chars = text.ToCharArray(); Array.Reverse(chars); return new string(chars); }

    // ---- An interrupted install that is still in the way ----

    private static IEnumerable<RepairFinding> StuckInstalls(IInstallSystem system)
    {
        var installers = system.Installers();
        var lockExists = system.InstallLockExists();
        if (lockExists && !system.InstallerBusy() && installers.Count == 0)
        {
            // The rollback information an interrupted install saved goes with its marker; on its own it is left alone.
            var rollback = system.InstallRollbackExists();
            yield return new("lock", RepairKind.InstallLock, "Windows thinks an install is still running",
                "An install was interrupted and left its marker behind. Every new install fails with “another installation is in progress” until the marker is removed."
                + (rollback ? " Its saved rollback information is removed with it." : ""),
                InstallLockKey, RepairLevel.Recommended, rollback ? [InstallLockKey, InstallRollbackKey] : [InstallLockKey]);
        }
        else if (!lockExists && !system.InstallerBusy() && installers.Count == 0 && !system.InstallRollbackExists() && system.RollbackFolder() is { } rollbackFolder)
        {
            yield return new("rollback-folder", RepairKind.InstallLock, "Leftover rollback folder from an interrupted install",
                "Windows Installer's temporary Config.Msi folder is still on the drive while no install is running. When its permissions are locked, repairs and installs roll back at the end with error 1603 until it is set aside.",
                rollbackFolder, RepairLevel.Recommended, [], Folders: [rollbackFolder], MachineFolders: RepairFolders.IsMachine(rollbackFolder));
        }

        // A disabled service is not the same as a stuck one: nothing starts it, and every install says error 1719 until it is set back to start on demand.
        if (system.InstallerServiceDisabled())
            yield return new("service-disabled", RepairKind.InstallerService, "The Windows Installer service is disabled",
                "The service that runs installs is switched off, so every install, repair and uninstall fails with “The Windows Installer Service could not be accessed” (error 1719). Setting it back to start when needed is what Windows ships it as.",
                "msiserver", RepairLevel.Recommended, [], ServiceDisabled: true);

        if (!system.InstallerBusy() && installers.Count == 0 && system.InstallerServiceStuck())
            yield return new("service", RepairKind.InstallerService, "The Windows Installer service is stuck",
                "The service that runs installs is stuck starting or stopping, so installs hang or fail. Stopping it makes Windows start a fresh one.",
                "msiserver", RepairLevel.Recommended, [], ServiceStuck: true);

        foreach (var installer in installers)
        {
            var since = installer.Started is { } started ? $" It started {Ago(DateTimeOffset.Now - started)} ago." : "";
            yield return new($"process:{installer.Id}", RepairKind.RunningInstaller, $"{installer.Name} is still running",
                $"If an install is in progress, let it finish. If nothing is installing, ending it unblocks new installs.{since}",
                $"Process {installer.Id}", RepairLevel.Review, [], installer.Id);
        }

        var reasons = system.PendingRestart();
        if (reasons.Count > 0)
            yield return new("restart", RepairKind.PendingRestart, "Windows is waiting for a restart",
                "An update or install needs a restart to finish. New installs can fail until you restart.", string.Join("; ", reasons), RepairLevel.Info, []);
    }

    private static string Ago(TimeSpan span) => span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min" : "moments";

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex ProductGuid();
    [GeneratedRegex(@"\\Package Cache\\", RegexOptions.IgnoreCase)]
    private static partial Regex CacheMarker();
    [GeneratedRegex(@"^unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoUninstaller();
    [GeneratedRegex(@"msiexec", RegexOptions.IgnoreCase)]
    private static partial Regex MsiExec();
    // msiexec takes "/" or "-" for its switches: /x, /i, /f..., /uninstall and /package all name a product by its code.
    [GeneratedRegex(@"(?:^|\s)[/-](?:[xif][a-z]*|uninstall|package)\s*(\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\})", RegexOptions.IgnoreCase)]
    private static partial Regex MsiCode();
    [GeneratedRegex(@"\s(?:/[A-Za-z?]|--?[A-Za-z])")]
    private static partial Regex SwitchInside();
    [GeneratedRegex(@"^(.+?\.(?:exe|bat|cmd|com|msi|cpl|msc|lnk|vbs|ps1))(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExecutablePrefix();
}

