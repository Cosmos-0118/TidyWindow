using System.Diagnostics;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <param name="Path">The .vhdx file to remove.</param>
/// <param name="Kind">What owns it. A Docker Desktop disk is only removed while Docker Desktop is closed.</param>
/// <param name="Distro">The WSL distribution that lives on the disk, if any: it is unregistered first so WSL does not keep a dead entry.</param>
public sealed record VhdxDeleteRequest(string Path, VhdxKind Kind, string? Distro = null);

/// <summary>What deleting a disk did. <see cref="FreedBytes"/> is what the file took on the drive before it went.</summary>
public sealed record VhdxDeleteResult(long FreedBytes, bool UnregisteredWsl, bool DetachedVhd, bool CleanedRegistry, bool RemovedEmptyFolder, TimeSpan Elapsed, string Detail);

/// <summary>
/// Removes a virtual disk completely: the WSL registration that points at it, the file, and the empty folder WSL or Docker made for it. It runs in the person's own session, never
/// in the administrator helper, because <c>wsl.exe</c> and the registration under <c>HKEY_CURRENT_USER</c> belong to the signed-in person, and an elevated account may be someone else.
/// Only when Windows itself holds the file (it is attached as a drive, for example) is the administrator helper asked to detach it and delete it (see <see cref="VhdxElevatedDeleter"/>),
/// so a plain WSL removal never shows a permission prompt. Every step is checked afterwards: the call only returns when the file is really gone.
/// </summary>
public sealed class VhdxDeleter
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromSeconds(60), ShutdownLimit = TimeSpan.FromSeconds(30);

    /// <summary>Everything that touches the PC, in one place tests can replace.</summary>
    internal sealed class Seams
    {
        public VhdxCompactor.Runner Run { get; init; } = (file, arguments, timeout, token) => StorageProcess.RunAsync(file, arguments, timeout, token);
        public Func<string, bool> FileExists { get; init; } = File.Exists;
        public Func<string, bool> CanOpenAlone { get; init; } = VhdxCompactor.CanOpenAlone;
        public Func<string, long> SizeOnDisk { get; init; } = VhdxCompactor.OnDiskBytes;
        /// <summary>Clears a read-only mark if there is one, then deletes the file.</summary>
        public Action<string> DeleteFile { get; init; } = VhdxFiles.Delete;
        public Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;
        public Func<string, bool> HasEntries { get; init; } = directory => Directory.EnumerateFileSystemEntries(directory).Any();
        /// <summary>Removes a folder only if it is empty (never its contents).</summary>
        public Action<string> DeleteEmptyDirectory { get; init; } = directory => Directory.Delete(directory, recursive: false);
        public Func<bool> IsDockerRunning { get; init; } = VhdxDiscovery.DockerRunning;
        public string? LocalAppData { get; init; } = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        public Func<IReadOnlyList<VhdxDiscovery.Distribution>> ReadRegistry { get; init; } = VhdxDiscovery.ReadRegistry;
        public Func<string, bool> DeleteRegistryKey { get; init; } = WslRegistry.DeleteKey;
        public Func<string?> ReadDefaultDistribution { get; init; } = WslRegistry.ReadDefault;
        public Action DeleteDefaultDistribution { get; init; } = WslRegistry.DeleteDefault;
        /// <summary>How long Windows is given to let go of a file after WSL stops, and how often that is checked.</summary>
        public TimeSpan TerminateWait { get; init; } = TimeSpan.FromSeconds(4);
        public TimeSpan UnlockWait { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan PollEvery { get; init; } = TimeSpan.FromMilliseconds(250);
    }

    private readonly Seams seams;

    public VhdxDeleter() : this(new Seams()) { }

    internal VhdxDeleter(Seams seams) => this.seams = seams;

    /// <param name="elevatedDetachAndDelete">Detaches the disk and deletes it with administrator rights, for a disk Windows itself holds. Only called when the file could not be removed otherwise.</param>
    /// <param name="say">Told each step as it starts.</param>
    /// <exception cref="InvalidOperationException">The request was refused, or the file could not be removed. The message says why in plain words.</exception>
    public async Task<VhdxDeleteResult> DeleteAsync(VhdxDeleteRequest request, Func<string, Action<string>?, CancellationToken, Task> elevatedDetachAndDelete, Action<string>? say, CancellationToken cancellationToken)
    {
        if (VhdxPathValidator.Validate(request.Path, seams.FileExists) is { } refused) throw new InvalidOperationException(refused);
        if (VhdxPathValidator.ValidateDistro(request.Distro) is { } badName) throw new InvalidOperationException(badName);
        var clock = Stopwatch.StartNew();
        var before = seams.SizeOnDisk(request.Path);

        // A running Docker Desktop holds its disk and owns the engine on top of it. Taking the disk from under it would corrupt a live daemon, so it is asked to close instead.
        if (request.Kind == VhdxKind.Docker && seams.IsDockerRunning())
            throw new InvalidOperationException("Docker Desktop is running and may hold this disk. Quit Docker Desktop from the system tray, then try again.");

        var shutDown = false;
        var unregistered = false;
        if (request.Distro is { Length: > 0 } distro)
        {
            say?.Invoke($"Stopping {distro}");
            await Wsl(["--terminate", distro], CommandLimit, cancellationToken).ConfigureAwait(false);
            await WaitUnlockedAsync(request.Path, seams.TerminateWait, cancellationToken).ConfigureAwait(false);

            say?.Invoke($"Unregistering {distro} from WSL");
            unregistered = await Unregister(distro, cancellationToken).ConfigureAwait(false);
            if (!unregistered)
            {
                // Something still holds the distribution (its VM, a terminal): stopping all of WSL lets go of it, and the second try is the last.
                say?.Invoke("Stopping WSL so nothing holds the disk");
                await Wsl(["--shutdown"], ShutdownLimit, cancellationToken).ConfigureAwait(false);
                shutDown = true;
                await WaitUnlockedAsync(request.Path, seams.UnlockWait, cancellationToken).ConfigureAwait(false);
                unregistered = await Unregister(distro, cancellationToken).ConfigureAwait(false);
            }
        }

        var cleanedRegistry = CleanRegistry(request, say);

        var detached = false;
        if (seams.FileExists(request.Path))
        {
            // Windows lets go of a file a moment after wsl.exe is done with it, not at once.
            var free = await WaitUnlockedAsync(request.Path, seams.UnlockWait, cancellationToken).ConfigureAwait(false);
            if (!free && request.Kind is VhdxKind.Wsl or VhdxKind.Docker && !shutDown)
            {
                say?.Invoke("Stopping WSL so nothing holds the disk");
                await Wsl(["--shutdown"], ShutdownLimit, cancellationToken).ConfigureAwait(false);
                free = await WaitUnlockedAsync(request.Path, seams.UnlockWait, cancellationToken).ConfigureAwait(false);
            }
            var needsElevation = !free;
            if (free)
            {
                try { seams.DeleteFile(request.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { needsElevation = true; }
            }
            if (needsElevation && seams.FileExists(request.Path))
            {
                say?.Invoke("Detaching and removing the virtual disk");
                await elevatedDetachAndDelete(request.Path, say, cancellationToken).ConfigureAwait(false);
                detached = true;
            }
        }

        // Only a folder the WSL or Docker installers made for this disk, and only once it is empty, goes with it.
        var removedFolder = !seams.FileExists(request.Path) && RemoveEmptyManagedFolder(request.Path);

        if (seams.FileExists(request.Path))
            throw new InvalidOperationException("The virtual disk file could not be removed. Make sure nothing is using it and try again.");
        return new VhdxDeleteResult(before, unregistered, detached, cleanedRegistry, removedFolder, clock.Elapsed, Describe(unregistered, cleanedRegistry, detached, removedFolder));
    }

    private async Task<bool> Unregister(string distro, CancellationToken cancellationToken) =>
        await Wsl(["--unregister", distro], CommandLimit, cancellationToken).ConfigureAwait(false) is { ExitCode: 0 };

    private Task<StorageProcess.Outcome?> Wsl(string[] arguments, TimeSpan limit, CancellationToken cancellationToken) =>
        seams.Run(VhdxCompactor.WindowsTool("wsl.exe"), arguments, limit, cancellationToken);

    private async Task<bool> WaitUnlockedAsync(string path, TimeSpan limit, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (seams.FileExists(path) && !seams.CanOpenAlone(path))
        {
            if (clock.Elapsed >= limit) return false;
            await Task.Delay(seams.PollEvery, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// Removes the registrations that still name this distribution or point at this very file: WSL leaves one behind when the disk was deleted by hand, and keeps naming it as the default.
    /// Returns true when anything was removed.
    /// </summary>
    private bool CleanRegistry(VhdxDeleteRequest request, Action<string>? say)
    {
        var target = CanonicalPath.Normalize(request.Path);
        var matches = seams.ReadRegistry().Where(x => x.RegistryKey is { Length: > 0 } && (NamesDistro(x, request.Distro) || PointsAt(x, target))).ToList();
        if (matches.Count == 0) return false;
        say?.Invoke("Cleaning WSL registration records");
        var removed = new List<string>();
        foreach (var match in matches)
            if (seams.DeleteRegistryKey(match.RegistryKey!)) removed.Add(match.RegistryKey!);
        // WSL must never be left pointing at a registration that is gone.
        if (seams.ReadDefaultDistribution() is { Length: > 0 } current && removed.Contains(current, StringComparer.OrdinalIgnoreCase)) seams.DeleteDefaultDistribution();
        return removed.Count > 0;
    }

    private static bool NamesDistro(VhdxDiscovery.Distribution registration, string? distro) =>
        distro is { Length: > 0 } && string.Equals(registration.Name, distro, StringComparison.OrdinalIgnoreCase);

    private static bool PointsAt(VhdxDiscovery.Distribution registration, string target)
    {
        if (target.Length == 0 || string.IsNullOrWhiteSpace(registration.BasePath)) return false;
        var folder = registration.BasePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? registration.BasePath[4..] : registration.BasePath;
        return string.Equals(CanonicalPath.Normalize(Path.Combine(folder, registration.VhdFileName ?? "ext4.vhdx")), target, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the disk's folder was empty, was one WSL or Docker Desktop made, and was removed.</summary>
    private bool RemoveEmptyManagedFolder(string vhdxPath)
    {
        try
        {
            if (Path.GetDirectoryName(vhdxPath) is not { Length: > 0 } folder || !IsManagedFolder(folder, seams.LocalAppData)) return false;
            if (!seams.DirectoryExists(folder) || seams.HasEntries(folder)) return false;
            seams.DeleteEmptyDirectory(folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// True for a folder strictly inside <c>%LOCALAPPDATA%\wsl</c> or <c>%LOCALAPPDATA%\Docker\wsl</c>: the places WSL and Docker Desktop make a folder per disk. Those two folders themselves,
    /// a drive, a profile folder and every other place are never removed.
    /// </summary>
    internal static bool IsManagedFolder(string folder, string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData)) return false;
        var normalized = CanonicalPath.Normalize(folder).TrimEnd('\\');
        if (normalized.Length == 0) return false;
        foreach (var managed in new[] { Path.Combine(localAppData, "wsl"), Path.Combine(localAppData, "Docker", "wsl") })
        {
            var root = CanonicalPath.Normalize(managed).TrimEnd('\\') + '\\';
            if (normalized.Length > root.Length && normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string Describe(bool unregistered, bool cleanedRegistry, bool detached, bool removedFolder)
    {
        var parts = new List<string>();
        if (unregistered) parts.Add("unregistered from WSL");
        if (cleanedRegistry) parts.Add(unregistered ? "cleaned up a leftover registration" : "cleaned its WSL registration");
        parts.Add(detached ? "detached and removed the virtual disk" : "removed the virtual disk");
        if (removedFolder) parts.Add("cleaned up its folder");
        var text = parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1];
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }
}

/// <summary>
/// The administrator half of deleting a disk, for one Windows itself holds (attached as a drive, opened by Disk Management or by a service). It asks Windows' own disk tool to detach the
/// disk, waits for the file to be free, and deletes it. Runs only in the elevated helper, which checks the path again on its own side whatever the app sent.
/// </summary>
public sealed class VhdxElevatedDeleter
{
    private static readonly TimeSpan DetachLimit = TimeSpan.FromMinutes(2), UnlockLimit = TimeSpan.FromSeconds(10);
    private readonly VhdxCompactor.Runner run;
    private readonly Func<string, bool> unlocked;
    private readonly Func<string, bool> exists;
    private readonly Action<string> delete;
    private readonly string scriptFolder;
    private readonly TimeSpan unlockLimit;

    public VhdxElevatedDeleter() : this((file, arguments, timeout, token) => StorageProcess.RunAsync(file, arguments, timeout, token), VhdxCompactor.CanOpenAlone, File.Exists, VhdxFiles.Delete, VhdxCompactor.ScriptFolder()) { }

    internal VhdxElevatedDeleter(VhdxCompactor.Runner run, Func<string, bool> unlocked, Func<string, bool> exists, Action<string> delete, string scriptFolder, TimeSpan? unlockLimit = null)
    {
        this.run = run; this.unlocked = unlocked; this.exists = exists; this.delete = delete; this.scriptFolder = scriptFolder; this.unlockLimit = unlockLimit ?? UnlockLimit;
    }

    /// <summary>The lines diskpart is given. A disk that is not attached makes it report a failure, which does no harm: the file is then simply deleted.</summary>
    public static string DetachScript(string path) => $"select vdisk file=\"{path}\"\r\ndetach vdisk\r\nexit\r\n";

    /// <exception cref="InvalidOperationException">The path was refused, or the disk is still in use or could not be removed. The message says why in plain words.</exception>
    public async Task DeleteAsync(string path, Action<string>? say, CancellationToken cancellationToken)
    {
        if (VhdxPathValidator.Validate(path, exists) is { } refused) throw new InvalidOperationException(refused);

        say?.Invoke("Detaching virtual disk");
        await Detach(path, cancellationToken).ConfigureAwait(false);
        if (!await WaitUnlockedAsync(path, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The virtual disk is still in use. Close any virtual machine, Docker Desktop, or WSL session using it and try again.");

        say?.Invoke("Removing virtual disk file");
        try { delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidOperationException("The virtual disk file could not be removed: " + ex.Message, ex); }
        if (exists(path)) throw new InvalidOperationException("The virtual disk file could not be removed. Make sure nothing is using it and try again.");
    }

    private async Task Detach(string path, CancellationToken cancellationToken)
    {
        var script = Path.Combine(scriptFolder, $"tidywindow-delete-{Guid.NewGuid():N}.txt");
        try
        {
            // UTF-16 LE with BOM lets diskpart read paths with non-ASCII user names regardless of the system code page.
            await File.WriteAllTextAsync(script, DetachScript(path), System.Text.Encoding.Unicode, cancellationToken).ConfigureAwait(false);
            await run(VhdxCompactor.WindowsTool("diskpart.exe"), ["/s", script], DetachLimit, cancellationToken).ConfigureAwait(false);
        }
        finally { VhdxCompactor.TryDelete(script); }
    }

    private async Task<bool> WaitUnlockedAsync(string path, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (exists(path) && !unlocked(path))
        {
            if (clock.Elapsed >= unlockLimit) return false;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }
}

/// <summary>File operations shared by both halves of deleting a disk.</summary>
internal static class VhdxFiles
{
    /// <summary>Deletes a file, clearing a read-only mark first (a disk someone protected would otherwise refuse).</summary>
    public static void Delete(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }
}

/// <summary>The WSL registrations under the current user's registry, which only the signed-in person may change.</summary>
internal static class WslRegistry
{
    /// <summary>Removes one registration by its key name. False when the registry could not be written.</summary>
    public static bool DeleteKey(string name)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(name) || name.Contains('\\')) return false;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(VhdxDiscovery.LxssKey, writable: true);
            if (root is null) return false;
            root.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    public static string? ReadDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(VhdxDiscovery.LxssKey);
            return root?.GetValue("DefaultDistribution") as string;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    public static void DeleteDefault()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(VhdxDiscovery.LxssKey, writable: true);
            root?.DeleteValue("DefaultDistribution", throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
