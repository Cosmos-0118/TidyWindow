namespace TidyWindow.Next.Core;

/// <summary>
/// What an uninstall looked like just before it ran: enough to recognise what the program left behind afterwards.
/// <see cref="ExecutableNames"/> are the top-level program names (without .exe) that were in the install folder before the uninstaller removed them.
/// </summary>
public sealed record UninstalledAppFingerprint(string Id, string Name, string Publisher, string InstallLocation, string ProductCode, string UninstallKey, string DisplayIcon,
    string UninstallString, string PackageId, IReadOnlyList<string> ExecutableNames, DateTimeOffset UninstalledAt);

public enum LeftoverKind { Folder, RegistryKey, RegistryValue, Shortcut }

public enum LeftoverArea { ProgramFiles, AppDataRoaming, AppDataLocal, AppDataLocalLow, ProgramData, Shortcuts, RegistrySoftware, RegistryStartup, RegistryUninstall, RegistryAppCompat }

/// <summary>High is pre-ticked, Review is shown unticked with an amber cue, Low is hidden unless the person asks to see uncertain matches.</summary>
public enum LeftoverConfidence { High, Review, Low }

/// <summary>One reason a thing looks like a leftover, worth <see cref="Score"/> points, in words a person can read.</summary>
public sealed record ConfidenceSignal(int Score, string Reason);

/// <param name="Path">The folder, the registry key (HKCU\… or HKLM\…), or the shortcut file.</param>
/// <param name="ValueName">The value inside <see cref="Path"/> for a <see cref="LeftoverKind.RegistryValue"/>; null otherwise.</param>
/// <param name="IsTargeted">Found by looking for one known removed app, not by sweeping the whole PC for orphans.</param>
public sealed record LeftoverFinding(string Id, string AppName, LeftoverKind Kind, LeftoverArea Area, string Path, string? ValueName, long SizeBytes, int FileCount, DateTimeOffset? LastModified,
    LeftoverConfidence Confidence, int Score, IReadOnlyList<ConfidenceSignal> Signals, bool NeedsAdmin, bool IsTargeted)
{
    /// <summary>The signals as one plain sentence ("Exact name match · Inside publisher folder").</summary>
    public string Why => string.Join(" · ", Signals.Where(x => x.Score != 0).OrderByDescending(x => x.Score).Select(x => x.Reason));
}

public sealed record LeftoverScanResult(IReadOnlyList<LeftoverFinding> Findings, string? TargetAppName, DateTimeOffset ScannedAt)
{
    public static LeftoverScanResult Empty(string? app, DateTimeOffset now) => new([], app, now);
    public IReadOnlyList<LeftoverFinding> Shown => [.. Findings.Where(x => x.Confidence != LeftoverConfidence.Low)];
}

/// <summary>The places leftovers are looked for, and the folders that are never touched. Supplied by the system so tests can use made-up drives.</summary>
/// <param name="Self">TidyWindow's own folders (its install folder, its data folders): never flagged.</param>
public sealed record LeftoverRoots(IReadOnlyList<string> ProgramFiles, string LocalPrograms, string AppDataRoaming, string AppDataLocal, string AppDataLocalLow, string ProgramData,
    string UserProfile, string Windows, IReadOnlyList<string> Self);

/// <summary>What is known about a folder after a bounded look. <see cref="Complete"/> is false when the look was cut short, and then nothing may be said about what the folder does not hold.</summary>
public sealed record FolderFacts(string Path, long SizeBytes, int FileCount, bool HasExecutables, bool Complete, DateTimeOffset? LastWrite, bool IsReparsePoint, bool HasReparseAncestor,
    IReadOnlyList<string> ChildFolders, IReadOnlyList<string> ChildFiles);

public sealed record RegistryText(string Name, string Data);

/// <summary>A program that is installed without a list entry of its own: a Steam game (one with a real manifest), a Scoop app or a Chocolatey package. <see cref="Folder"/> is where it lives, when known.</summary>
public sealed record ManagedApp(string Name, string Source, string Folder = "");

/// <summary>
/// Everything that is in use on the PC right now, read once per scan. Whatever it names is never flagged.
/// <paramref name="Managed"/> are the programs a launcher or package manager keeps (Steam games, Scoop apps, Chocolatey packages); left out, none are known.
/// <paramref name="SteamCommon"/> are the <c>steamapps\common</c> folders of the Steam libraries, where a game's files live whether or not Steam still lists the game.
/// </summary>
public sealed record ActiveFootprint(IReadOnlyList<UninstallEntry> Entries, IReadOnlyList<MsiProduct> Products, IReadOnlyList<AppxPackageInfo> Packages, IReadOnlyList<string> ProcessFiles,
    IReadOnlyList<string> ServiceFiles, IReadOnlyList<ShortcutFile> Shortcuts, IReadOnlyList<string> PathFolders, IReadOnlyList<ManagedApp>? Managed = null,
    IReadOnlyList<string>? SteamCommon = null)
{
    public static ActiveFootprint None { get; } = new([], [], [], [], [], [], []);
}

/// <summary>
/// The PC as the leftover scan sees it. Everything is a read: the real implementation never changes anything, and a test implementation makes a whole PC out of a few lines.
/// Registry paths are written the way the repair rules take them (<c>HKCU\SOFTWARE\Vendor\App</c>, <c>HKLM\SOFTWARE\WOW6432Node\…</c>).
/// </summary>
public interface ILeftoverSystem
{
    LeftoverRoots Roots();
    /// <summary>An environment variable, the way <see cref="RepairFolders.Classify"/> asks for them.</summary>
    string? Env(string name);
    /// <summary>The full paths of the folders directly in <paramref name="path"/>. Links to other places are not listed. Empty when it cannot be read.</summary>
    IReadOnlyList<string> Folders(string path);
    /// <summary>A bounded look at one folder, or null when it is not there.</summary>
    FolderFacts? Folder(string path);
    IReadOnlyList<string> RegistrySubKeys(string key);
    IReadOnlyList<RegistryText> RegistryValues(string key);
    bool RegistryKeyExists(string key);
    ActiveFootprint Footprint();
    bool FileExists(string path);
    bool FolderExists(string path);
    /// <summary>False for a drive that is not there right now (removed, disconnected, a network share that is off): nothing on it is called missing.</summary>
    bool DriveAvailable(string path);
    IReadOnlyList<ShortcutRoot> ShortcutRoots();
    IReadOnlyList<ShortcutFile> ShortcutsIn(ShortcutRoot root);
    string Expand(string text);
    /// <summary>Windows Installer or an installer program is running: folders are in flux and program folders are not judged.</summary>
    bool InstallerBusy() => false;
    /// <summary>Called once at the start of a scan so anything cached for the last one is read again.</summary>
    void BeginScan() { }
}
