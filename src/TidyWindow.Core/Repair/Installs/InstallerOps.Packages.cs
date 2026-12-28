namespace TidyWindow.Next.Core;

public sealed partial class WindowsInstallerOps
{
    // ---- What WinGet, Python and Microsoft's own DirectX setup put back ----

    private const string NoWinget = "WinGet's App Installer package was not found for this account, so it is not run with administrator rights.";

    /// <summary>WinGet as this account may run it: with administrator rights, only the copy that ordinary accounts cannot change.</summary>
    private string? Winget() => elevated ? ElevatedProgram.Winget() : "winget.exe";

    public RunResult InstallPackage(WingetMatch match, CancellationToken cancellationToken = default) =>
        Winget() is { } winget ? WingetFetcher.Install(winget, match, cancellationToken) : new(87, NoWinget);

    /// <remarks>
    /// The helper downloads the installer itself. One the app downloaded lies in the account's own folder, where anything could have changed it, and so needs its publisher's signature; many good installers have none
    /// (7-Zip), or one in another name (KeePassXC's is its developer's company). One WinGet puts straight into the helper's own folder has been held against the checksum in WinGet's signed list, and nobody but an
    /// administrator can touch it after that.
    /// </remarks>
    public RunResult ReinstallFromWinget(WingetMatch match, MsiProduct product, CancellationToken cancellationToken = default)
    {
        if (!elevated || vault is null) return new(87, "Only the administrator helper does this.");
        if (Winget() is not { } winget) return new(87, NoWinget);
        var folder = Path.Combine(vault.Stage, "TidyWindow-stage-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var registered = RegisteredPackageCode(product);
            var files = WingetFetcher.DownloadWith(winget, match, folder, match.Architecture, cancellationToken);
            foreach (var file in files.Concat(files.Where(x => x.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList().SelectMany((x, at) => ExpandArchive(x, Path.Combine(folder, "zip" + at)))).Where(x => x.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                if (!IsThisBuild(ReadPackage(file), product, registered, out _)) continue;
                // Windows Installer looks for the installer under the name it was first run with.
                var named = Path.Combine(Path.GetDirectoryName(file)!, RegisteredPackageName(product) is { } name && name == Path.GetFileName(name) ? name : Path.GetFileName(file));
                if (!string.Equals(named, file, StringComparison.OrdinalIgnoreCase)) File.Move(file, named);
                ClearStaleRollbackFolders();
                return RunMsiExec(SourceFlags, named, "/qn", cancellationToken);
            }
            return new(87, "What WinGet downloaded is not this build of the program.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return new(87, ex.Message); }
        finally { DeleteFolder(folder); }
    }

    public RunResult MarkStoreApp(string fullName, bool damaged, CancellationToken cancellationToken = default) =>
        damaged && !StoreApps.IsBroken(fullName) ? new(87, "That app has all its files.") : StoreApps.Mark(fullName, damaged, cancellationToken);

    public RunResult RestorePip(string python, CancellationToken cancellationToken = default)
    {
        if (PythonPips.All().FirstOrDefault(x => string.Equals(x.Folder, python, StringComparison.OrdinalIgnoreCase)) is not { } found) return new(87, "Windows has no record of that Python.");
        // With administrator rights only a Python that ordinary accounts cannot change is started: one in C:\Python312 usually can be, and is repaired without them.
        if (elevated && (!found.Machine || ElevatedProgram.ProtectedPathProblem(Path.Combine(found.Folder, "python.exe")) is not null)) return new(87, "That Python is in a folder anyone could change, so it is not run with administrator rights.");
        return PythonPips.Restore(found.Folder, cancellationToken);
    }

    /// <summary>Microsoft's own small setup for the DirectX parts older games need. It downloads the rest itself, and leaves out what is there.</summary>
    private const string DirectXSetup = "https://download.microsoft.com/download/1/7/1/1718CCC4-6315-4D8E-9543-8E28A4E18C4C/dxwebsetup.exe";

    public RunResult InstallDirectX(CancellationToken cancellationToken = default)
    {
        if (!elevated || vault is null) return new(87, "Only the administrator helper does this.");
        var folder = Path.Combine(vault.Stage, "TidyWindow-stage-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(folder);
            var setup = Path.Combine(folder, "dxwebsetup.exe");
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 20 * 1024 * 1024 })
                File.WriteAllBytes(setup, client.GetByteArrayAsync(DirectXSetup, cancellationToken).GetAwaiter().GetResult());
            if (InstallerTrust.SignatureProblem(setup, "Microsoft Corporation") is { } problem) return new(87, $"The DirectX setup from Microsoft {problem}, so it was not run.");
            using var lease = ChildProcesses.Begin();
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup, "/Q") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder });
            if (process is null) return new(1, "The DirectX setup could not be started.");
            using var stop = cancellationToken.Register(() => End(process));
            if (!process.WaitForExit(TimeSpan.FromMinutes(10))) { End(process); return new(1460, "The DirectX setup did not finish in time."); }
            return new(process.ExitCode, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException or System.ComponentModel.Win32Exception) { return new(1, ex.Message); }
        finally { DeleteFolder(folder); }
    }

    private static void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
