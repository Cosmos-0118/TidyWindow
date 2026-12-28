using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

public enum ManagerKind { Winget, Chocolatey, Scoop }
public enum ManagerHealth { Ready, Missing, Unavailable, ConnectionIssue, Restricted }
public enum ManagerProblem { None, NotInstalled, Executable, Configuration, Source, Network, Policy, Timeout }

public sealed record ManagerDefinition(ManagerKind Kind, string Name, string Description, string SetupUrl)
{
    public static IReadOnlyList<ManagerDefinition> All { get; } =
    [
        new(ManagerKind.Winget, "WinGet", "The Windows package manager", "https://learn.microsoft.com/windows/package-manager/winget/"),
        new(ManagerKind.Chocolatey, "Chocolatey", "Community-powered Windows software", "https://chocolatey.org/install"),
        new(ManagerKind.Scoop, "Scoop", "Command-line tools, installed for you", "https://scoop.sh/")
    ];
}

/// <param name="AvailableVersion">The newest release of the manager itself when it is newer than <paramref name="Version"/>, or null: up to date, not known, or not looked up. It never affects <paramref name="Health"/>.</param>
public sealed record ManagerStatus(ManagerDefinition Definition, ManagerHealth Health, string Version, string? Executable, string Detail, ManagerProblem Problem = ManagerProblem.None, string? AvailableVersion = null);
public sealed record Package(ManagerKind Manager, string Id, string Name, string Version, string Source)
{
    public string Key => $"{Manager}:{Id}";
    /// <summary>Other names the package answers to (WinGet's moniker, a command it installs), so a search for <c>vscode</c> can rank "Visual Studio Code" first. Only used for ranking, never shown or installed by.</summary>
    public string Hint { get; init; } = "";
    /// <summary>The version to show: the catalog's, or "Latest" when there is none to name (a starter app, or a Store listing, which says "Unknown" and always installs the newest).</summary>
    public string DisplayVersion => Version.Length > 0 && !Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? Version : "Latest";
    /// <summary>Where the package is installed from, in words: the Microsoft Store (WinGet's <c>msstore</c> source) or the manager itself.</summary>
    public string SourceName => Manager == ManagerKind.Winget && Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? "Microsoft Store" : ManagerName;
    public string ManagerName => ManagerDefinition.All.Single(x => x.Kind == Manager).Name;
}
public sealed record SearchResult(ManagerKind Manager, IReadOnlyList<Package> Packages, string? Error = null)
{
    /// <summary>What to call the source in a message when it is not just the manager: the Microsoft Store is searched through WinGet.</summary>
    public string? Label { get; init; }
}
/// <summary>Transfer carries how far a download has got ("Downloading 42%", or empty once it is over). It is shown beside the operation and never added to its output.</summary>
public enum CommandOutputKind { Output, Error, Notice, Information, Warning, Progress, Success, Transfer, Command }
public sealed record CommandOutput(string Text, CommandOutputKind Kind = CommandOutputKind.Output);
public sealed record CommandSpec(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout, bool Elevate = false)
{
    public IProgress<CommandOutput>? Progress { get; init; }
    public bool MayShowInstaller { get; init; }
    /// <summary>
    /// Start the program through the Windows shell without the administrator prompt TidyWindow itself asks for: Windows reads the program's own manifest, so one that needs administrator
    /// rights shows the permission prompt with its verified publisher and one that does not simply runs. Output cannot be captured, and the program starts in the system folder.
    /// </summary>
    public bool ShellExecute { get; init; }
    /// <summary>
    /// Text put at the very end of the command line exactly as it is, never quoted. Only for a program that reads the rest of its line itself: NSIS takes the folder after <c>/D=</c> that way, spaces and all, and does not
    /// understand quotes there.
    /// </summary>
    public string? RawTail { get; init; }
    /// <summary>Extra environment variables for the program. Applied only when its output is captured (not for <see cref="Elevate"/> or <see cref="ShellExecute"/>).</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    /// <summary>Close the program's standard input as soon as it starts, so one that tries to read an answer ends instead of waiting for it. Off by default.</summary>
    public bool CloseStandardInput { get; init; }
    /// <summary>The program's starting folder, for a captured run. Null: the person's profile folder. The administrator helper sets the system folder, which no ordinary account can change.</summary>
    public string? WorkingDirectory { get; init; }
    /// <summary>How many characters of output are kept unless a command says otherwise: plenty for a log or an error message.</summary>
    public const int DefaultOutputLimit = 128 * 1024;
    /// <summary>
    /// How many characters of the program's output are kept. Past it the oldest are dropped, which suits a log (the end says how it went) but not output that is parsed:
    /// a table without its header cannot be read. A command whose output is parsed and can be long raises this and checks <see cref="CommandResult.OutputTruncated"/>.
    /// </summary>
    public int OutputLimit { get; init; } = DefaultOutputLimit;
    /// <summary>
    /// What an elevated package operation is, as fields rather than a command line. When <see cref="Elevate"/> is set and the run goes through the administrator helper (<see cref="PackageSession"/>),
    /// only these fields are sent and the helper builds the command line itself; a command without them keeps using the separate administrator window.
    /// </summary>
    public PackageRequest? Package { get; init; }
    /// <summary>What an elevated manager recovery is, as fields. See <see cref="Package"/>.</summary>
    public RecoveryRequest? Recovery { get; init; }
}
public sealed record CommandResult(int ExitCode, string Output, string Error)
{
    /// <summary>An app's own updater answered, by itself, that no update is offered to this PC (Omaha's NoUpdate): nothing ran, so there is nothing to verify.</summary>
    public bool NoUpdateOffered { get; init; }
    /// <summary>An app's own updater has only an older version than the one WinGet lists, so it started nothing: <see cref="Output"/> says so, and the caller goes on with WinGet.</summary>
    public bool LeaveToWinget { get; init; }
    /// <summary>The program wrote more than <see cref="CommandSpec.OutputLimit"/>, so the start of <see cref="Output"/> is missing.</summary>
    public bool OutputTruncated { get; init; }
}

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default);
}

public interface IExecutableLocator
{
    string? Find(ManagerKind manager);
    string PowerShell { get; }
    /// <summary>The program to run when <paramref name="fileName"/> is to run with administrator rights, and the reason it must not be, if any: see <see cref="ElevatedProgram"/>.</summary>
    (string FileName, string? Problem) Elevated(string fileName) => ElevatedProgram.Resolve(fileName);
}

/// <summary>
/// Where a program has to be before TidyWindow runs it with administrator rights. The Windows permission prompt approves whatever file is at the path by then, so a program
/// in a folder that accounts without administrator rights can change (the person's own profile, the temporary folder, anything whose permissions let ordinary accounts write)
/// is refused: a program planted there by anything running as the person would otherwise run as an administrator on TidyWindow's say-so. WinGet's command is an App Execution
/// Alias in the profile that stands for the packaged program under Program Files\WindowsApps; that program is what is checked and run.
/// </summary>
public static partial class ElevatedProgram
{
    internal enum FolderAccess { Protected, Open, Unknown }

    /// <summary>The reason <paramref name="fileName"/> must not run with administrator rights, or null when it may.</summary>
    public static string? Problem(string fileName) => Resolve(fileName).Problem;

    /// <summary>The program to run with administrator rights (an alias replaced by the program it stands for) and the reason it must not be run that way, if any.</summary>
    public static (string FileName, string? Problem) Resolve(string fileName) =>
        Resolve(fileName, File.Exists, OperatingSystem.IsWindows() ? AppExecutionAlias.Target : (_ => null), folder => OperatingSystem.IsWindows() ? Access(folder) : FolderAccess.Unknown, IsLink);

    /// <summary>A link (symbolic link, junction) can be pointed at any program after it has been checked.</summary>
    private static bool IsLink(string path)
    {
        try { var file = new FileInfo(path); return file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    /// <summary>The command made ready for an elevated run, or an exception saying why its program (or the <paramref name="script"/> that program would run) must not run with administrator rights.</summary>
    public static CommandSpec Checked(CommandSpec command, IExecutableLocator locator, string? script = null)
    {
        if (!command.Elevate) return command;
        var (file, problem) = locator.Elevated(command.FileName);
        if (problem is null && script is not null) problem = locator.Elevated(script).Problem;
        if (problem is not null) throw new InvalidOperationException(problem);
        return command with { FileName = file };
    }

    internal static (string FileName, string? Problem) Resolve(string fileName, Func<string, bool> fileExists, Func<string, string?> aliasTarget, Func<string, FolderAccess> access, Func<string, bool>? isLink = null)
    {
        var name = Path.GetFileName(fileName) is { Length: > 0 } file ? file : fileName;
        var found = Locate(fileName, fileExists);
        if (found is null) return (fileName, $"{name} could not be found, so TidyWindow will not run it with administrator rights.");
        if (aliasTarget(found) is { } target)
        {
            if (!Path.IsPathFullyQualified(target) || !fileExists(target)) return (found, $"{name} stands for a packaged program that is not there ({target}), so TidyWindow will not run it with administrator rights.");
            found = Path.GetFullPath(target);
        }
        // An alias was followed above to the program it stands for; any other link is refused, and so is the program the alias leads to if that is one.
        if (isLink?.Invoke(found) == true) return (found, $"{found} is a link, and a link can be pointed at any program, so TidyWindow will not run it with administrator rights.");
        var folder = Path.GetDirectoryName(found) ?? found;
        if (UserPlaces().Any(place => IsWithin(folder, place))) return (found, Open(name, folder));
        return access(folder) switch
        {
            FolderAccess.Protected => (found, null),
            FolderAccess.Open => (found, Open(name, folder)),
            _ => (found, $"TidyWindow could not check who can change the folder {name} is in ({folder}), so it will not run it with administrator rights.")
        };
    }

    private static string Open(string name, string folder) =>
        $"{name} is installed in a folder that any program on this PC could change ({folder}), so TidyWindow will not run it with administrator rights.";

    /// <summary>A bare name is found the way Windows finds it for a new process (the system folders, then PATH, which can hold the person's own folders); where it is found decides whether it may run.</summary>
    private static string? Locate(string fileName, Func<string, bool> fileExists)
    {
        if (fileName.Trim().Length == 0 || fileName.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try
        {
            if (Path.IsPathRooted(fileName)) return fileExists(fileName) ? Path.GetFullPath(fileName) : null;
            var folders = new List<string> { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(x => x.Trim().Trim('"')));
            foreach (var folder in folders.Where(x => x.Length > 0))
            {
                var candidate = Path.GetFullPath(Path.Combine(folder, fileName));
                if (fileExists(candidate)) return candidate;
                if (!Path.HasExtension(fileName) && fileExists(candidate + ".exe")) return candidate + ".exe";
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return null;
    }

    /// <summary>Folders every account on the PC gets to write to, whatever their permissions say today: the profiles, the temporary folder, the shared Public profile.</summary>
    private static IEnumerable<string> UserPlaces()
    {
        var profiles = OperatingSystem.IsWindows() ? ProfilesFolder() : Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "";
        string[] places =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.GetTempPath(), profiles, profiles.Length > 0 ? Path.Combine(profiles, "Public") : ""
        ];
        return places.Where(x => x.Length > 0);
    }

    [SupportedOSPlatform("windows")]
    private static string ProfilesFolder()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key?.GetValue("ProfilesDirectory") is string value && value.Length > 0) return Path.GetFullPath(Environment.ExpandEnvironmentVariables(value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
        return Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
    }

    /// <summary>
    /// Walks the folder and every folder above it, reading who may change what (the rules the Windows-wide PATH guard applies). Windows installs packaged apps under
    /// WindowsApps and lets ordinary accounts neither read its permissions nor touch anything in it, so that one folder is passed over; the package folder and Program Files are checked as usual.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static FolderAccess Access(string folder)
    {
        string full;
        try { full = Path.GetFullPath(folder); }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException) { return FolderAccess.Unknown; }
        var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        var target = true;
        for (var directory = new DirectoryInfo(full); directory is not null; directory = directory.Parent, target = false)
        {
            DirectorySecurity security;
            try { security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                if (IsWithin(directory.FullName, windowsApps) && IsWithin(windowsApps, directory.FullName)) continue;
                return FolderAccess.Unknown;
            }
            if (MachinePathGuard.Opens(security, target)) return FolderAccess.Open;
        }
        return FolderAccess.Protected;
    }

    private static bool IsWithin(string path, string root)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(root);
        var full = Path.TrimEndingDirectorySeparator(path);
        return full.Equals(trimmed, StringComparison.OrdinalIgnoreCase) || full.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Reads where an App Execution Alias (the small reparse-point file Windows keeps in the profile for a packaged app's command, such as winget.exe) really points.</summary>
[SupportedOSPlatform("windows")]
internal static class AppExecutionAlias
{
    private const uint Tag = 0x8000001B, GetReparsePoint = 0x000900A8, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000, OpenExisting = 3, ShareAll = 7;

    /// <summary>The packaged program the alias stands for, or null when the file is not an alias or cannot be read.</summary>
    public static string? Target(string path)
    {
        try
        {
            if (!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            var buffer = new byte[16 * 1024];
            if (!DeviceIoControl(handle, GetReparsePoint, IntPtr.Zero, 0, buffer, buffer.Length, out var size, IntPtr.Zero) || size < 12) return null;
            if (BitConverter.ToUInt32(buffer, 0) != Tag) return null;
            // After the tag and length: a version (3), then NUL-separated text: the package, the app, the program's path, the app's type.
            var length = Math.Min(BitConverter.ToUInt16(buffer, 4), size - 8);
            if (length < 6 || BitConverter.ToUInt32(buffer, 8) != 3) return null;
            var parts = Encoding.Unicode.GetString(buffer, 12, length - 4).Split('\0');
            return parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
