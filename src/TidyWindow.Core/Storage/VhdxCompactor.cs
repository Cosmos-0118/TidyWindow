using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public sealed record VhdxCompactRequest(string Path, string? Distro = null, bool Trim = true);

public sealed record VhdxCompactResult(long BeforeBytes, long AfterBytes, long ReclaimedBytes, bool Trimmed, TimeSpan Elapsed, string Detail);

/// <summary>
/// What a virtual disk path or distribution name must look like before anything is run on it. The path ends up inside a script for an administrator tool, so it is not enough that
/// it names a file: it must contain nothing that tool could read as anything else. The helper checks again on its own side, whatever the app sent.
/// </summary>
public static partial class VhdxPathValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex DistroName();

    /// <summary>Why a path cannot be compacted or deleted, or null when it can.</summary>
    public static string? Validate(string? path, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "No disk file was given.";
        if (path.Any(c => char.IsControl(c) || c is '"' or ';' or '<' or '>' or '|' or '&' or '%' or '^' or '`')) return "That path has characters a disk file's path cannot safely have.";
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return "The disk file must be on a local drive, with its full path.";
        if (!string.Equals(Path.GetExtension(path), ".vhdx", StringComparison.OrdinalIgnoreCase)) return "Only .vhdx files can be used here.";
        return (exists ?? File.Exists)(path) ? null : "That disk file is not there.";
    }

    /// <summary>Why a distribution name is refused, or null when it is a plain name.</summary>
    public static string? ValidateDistro(string? distro) => distro is null || DistroName().IsMatch(distro) ? null : "That is not a distribution name.";
}

/// <summary>
/// Shrinks a virtual disk file after its guest has freed space, which Windows never does by itself: WSL 2 and Docker Desktop disks only ever grow. The steps are the ones
/// Microsoft documents, in the safe order: tell Linux to hand its free blocks back (fstrim), stop WSL so nothing holds the file, then have Windows' own disk tool compact it. That tool is
/// the same one on Windows Home and Pro, so nothing depends on Hyper-V. Nothing inside the disk changes; only the file on this drive gets smaller. Runs in the elevated helper.
/// </summary>
public sealed class VhdxCompactor
{
    internal delegate Task<StorageProcess.Outcome?> Runner(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

    private static readonly TimeSpan TrimLimit = TimeSpan.FromSeconds(90), ShutdownLimit = TimeSpan.FromSeconds(30), UnlockLimit = TimeSpan.FromSeconds(10), CompactLimit = TimeSpan.FromHours(4);
    private readonly Runner run;
    private readonly Func<string, bool> unlocked;
    private readonly Func<string, long> size;
    private readonly string scriptFolder;
    private readonly TimeSpan unlockLimit;

    public VhdxCompactor() : this((file, arguments, timeout, token) => StorageProcess.RunAsync(file, arguments, timeout, token), CanOpenAlone, OnDiskBytes, ScriptFolder()) { }

    internal VhdxCompactor(Runner run, Func<string, bool> unlocked, Func<string, long> size, string scriptFolder, TimeSpan? unlockLimit = null)
    {
        this.run = run; this.unlocked = unlocked; this.size = size; this.scriptFolder = scriptFolder; this.unlockLimit = unlockLimit ?? UnlockLimit;
    }

    /// <summary>The lines diskpart is given. The first form attaches the disk read-only, which lets Windows compact it fully; the second is the way for the Windows versions that refuse that.</summary>
    public static string DiskpartScript(string path, bool attachReadOnly) =>
        $"select vdisk file=\"{path}\"\r\n{(attachReadOnly ? "attach vdisk readonly\r\n" : "")}compact vdisk\r\n{(attachReadOnly ? "detach vdisk\r\n" : "")}exit\r\n";

    /// <summary>Compacts one disk. <paramref name="say"/> is told each step as it starts.</summary>
    /// <exception cref="InvalidOperationException">The request was refused, or the disk could not be freed or compacted. The message says why in plain words.</exception>
    public async Task<VhdxCompactResult> CompactAsync(VhdxCompactRequest request, Action<string>? say, CancellationToken cancellationToken)
    {
        if (VhdxPathValidator.Validate(request.Path) is { } refused) throw new InvalidOperationException(refused);
        if (VhdxPathValidator.ValidateDistro(request.Distro) is { } badName) throw new InvalidOperationException(badName);
        var clock = Stopwatch.StartNew();
        var before = size(request.Path);

        // A trim that cannot run (an older kernel, a distribution that will not start) only means less is given back; it never stops the compaction.
        var trimmed = false;
        if (request.Trim && request.Distro is { Length: > 0 } distro)
        {
            say?.Invoke("Handing free space back to Windows");
            trimmed = await Trim(["-d", distro, "-u", "root", "--", "fstrim", "-a"], cancellationToken).ConfigureAwait(false)
                || await Trim(["-d", distro, "-u", "root", "--", "fstrim", "/"], cancellationToken).ConfigureAwait(false);
        }

        say?.Invoke("Stopping WSL so nothing holds the disk");
        await run(WindowsTool("wsl.exe"), ["--shutdown"], ShutdownLimit, cancellationToken).ConfigureAwait(false);
        if (!await WaitUnlockedAsync(request.Path, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The disk is still in use. Close Docker Desktop and anything running in WSL, then try again.");

        say?.Invoke("Compacting the disk. This can take several minutes");
        var compacted = await Diskpart(request.Path, attachReadOnly: true, cancellationToken).ConfigureAwait(false)
            || await Diskpart(request.Path, attachReadOnly: false, cancellationToken).ConfigureAwait(false);
        // A failed attempt may have left the disk attached, which would keep it locked; letting go of it is always safe.
        if (!compacted) await Detach(request.Path, CancellationToken.None).ConfigureAwait(false);
        if (!compacted) throw new InvalidOperationException("Windows could not compact this disk. It may be in use, or its file system may not allow it.");

        var after = size(request.Path);
        var reclaimed = Math.Max(0, before - after);
        return new VhdxCompactResult(before, after, reclaimed, trimmed, clock.Elapsed, trimmed ? "Free space was handed back first." : "Free space was not handed back first, so less may be given back.");
    }

    private async Task<bool> Trim(string[] arguments, CancellationToken cancellationToken) =>
        await run(WindowsTool("wsl.exe"), arguments, TrimLimit, cancellationToken).ConfigureAwait(false) is { ExitCode: 0 };

    /// <summary>Waits a few seconds for Windows to let go of the file after WSL stops.</summary>
    private async Task<bool> WaitUnlockedAsync(string path, CancellationToken cancellationToken)
    {
        var limit = Stopwatch.StartNew();
        while (!unlocked(path))
        {
            if (limit.Elapsed >= unlockLimit) return false;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private async Task<bool> Diskpart(string path, bool attachReadOnly, CancellationToken cancellationToken)
    {
        var script = System.IO.Path.Combine(scriptFolder, $"tidywindow-compact-{Guid.NewGuid():N}.txt");
        try
        {
            // UTF-16 LE with BOM lets diskpart read paths with non-ASCII user names regardless of the system code page.
            await File.WriteAllTextAsync(script, DiskpartScript(path, attachReadOnly), System.Text.Encoding.Unicode, cancellationToken).ConfigureAwait(false);
            return await run(WindowsTool("diskpart.exe"), ["/s", script], CompactLimit, cancellationToken).ConfigureAwait(false) is { ExitCode: 0 };
        }
        finally { TryDelete(script); }
    }

    private async Task Detach(string path, CancellationToken cancellationToken)
    {
        var script = System.IO.Path.Combine(scriptFolder, $"tidywindow-detach-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(script, $"select vdisk file=\"{path}\"\r\ndetach vdisk\r\nexit\r\n", System.Text.Encoding.Unicode, cancellationToken).ConfigureAwait(false);
            await run(WindowsTool("diskpart.exe"), ["/s", script], TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        finally { TryDelete(script); }
    }

    internal static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Where the script is written. This runs with administrator rights, so the script must not sit where an ordinary program could change it before diskpart reads it: the Windows
    /// temporary folder lets everyone add files but only the owner change them, unlike the person's own temporary folder.
    /// </summary>
    internal static string ScriptFolder()
    {
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        return Directory.Exists(folder) ? folder : System.IO.Path.GetTempPath();
    }

    internal static string WindowsTool(string name)
    {
        var path = System.IO.Path.Combine(Environment.SystemDirectory, name);
        return File.Exists(path) ? path : name;
    }

    /// <summary>True when nothing else has the file open, which is when it can be compacted.</summary>
    internal static bool CanOpenAlone(string path)
    {
        try { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static long OnDiskBytes(string path)
    {
        try { return StorageWin32.SizeOnDisk(path) ?? new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
