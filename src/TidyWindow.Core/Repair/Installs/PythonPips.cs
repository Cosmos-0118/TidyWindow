using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>
/// The pip of every Python that Windows knows of. Python's setup makes pip on the PC with Python's own <c>ensurepip</c>, so Windows Installer has no record of its files and never puts them back;
/// the copy it is made from (a <c>.whl</c> file) stays inside that Python, and is all that putting it back needs.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class PythonPips
{
    public static IReadOnlyList<PythonPip> All()
    {
        var found = new List<PythonPip>();
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var list = root.OpenSubKey(@"SOFTWARE\Python\PythonCore");
                foreach (var id in list?.GetSubKeyNames() ?? [])
                {
                    using var key = list!.OpenSubKey($@"{id}\InstallPath");
                    if (key?.GetValue(null) is not string { Length: > 3 } folder || !File.Exists(Path.Combine(folder, "python.exe"))) continue;
                    folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                    if (!found.Any(x => string.Equals(x.Folder, folder, StringComparison.OrdinalIgnoreCase))) found.Add(new(id, folder, hive == RegistryHive.LocalMachine, Lost(folder)));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { }
        return found;
    }

    /// <summary>The files of pip that are gone: its first two, the command, and every module its own list of files names.</summary>
    internal static IReadOnlyList<string> Lost(string folder)
    {
        var packages = Path.Combine(folder, "Lib", "site-packages");
        var first = new[] { Path.Combine(packages, "pip", "__init__.py"), Path.Combine(packages, "pip", "__main__.py"), Path.Combine(folder, "Scripts", "pip.exe") }.Where(x => !File.Exists(x)).ToList();
        if (!Directory.Exists(Path.Combine(packages, "pip"))) return first;
        try
        {
            // An upgrade that was cut short can leave two lists; the pip that is there matches one of them.
            var lists = Directory.EnumerateDirectories(packages, "pip-*.dist-info").Select(x => Path.Combine(x, "RECORD")).Where(File.Exists).ToList();
            if (lists.Count == 0) return first;
            var there = Directory.EnumerateFiles(Path.Combine(packages, "pip"), "*.py", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(packages, x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. first.Union(lists.Select(list => File.ReadLines(list).Select(x => x.Split(',')[0].Trim('"').Replace('/', '\\')).Where(x => x.StartsWith(@"pip\", StringComparison.OrdinalIgnoreCase) && x.EndsWith(".py", StringComparison.OrdinalIgnoreCase) && !there.Contains(x))
                .Select(x => Path.Combine(packages, x)).ToList()).MinBy(x => x.Count)!, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return first; }
    }

    /// <summary>
    /// Makes pip again from the copy the Python carries. A pip that is there is replaced; where its own list of files is gone it cannot be taken out, so it is written over.
    /// Python runs apart from everything of the account (<c>-I</c>, <c>--isolated</c>): no settings, folders or packages of it are read.
    /// </summary>
    public static RunResult Restore(string folder, CancellationToken cancellationToken)
    {
        var python = Path.Combine(folder, "python.exe");
        var bundled = Path.Combine(folder, "Lib", "ensurepip", "_bundled");
        var wheel = Directory.Exists(bundled) ? Directory.EnumerateFiles(bundled, "pip-*.whl").FirstOrDefault() : null;
        if (!File.Exists(python) || wheel is null) return new(2, "This Python no longer has the copy of pip it came with. Repair Python itself first.");
        RunResult Install(string how) => Run(python, folder, cancellationToken, "-I", "-c", Start, wheel, "--isolated", "install", "--no-index", "--no-deps", "--disable-pip-version-check", "--no-cache-dir", how, wheel);
        var result = Install("--force-reinstall");
        return result.ExitCode == 0 || cancellationToken.IsCancellationRequested ? result : Install("--ignore-installed");
    }

    // What ensurepip itself does: pip run from inside the copy. Started by its own name instead, pip refuses to replace pip.
    private const string Start = "import runpy, sys; sys.path.insert(0, sys.argv.pop(1)); runpy.run_module('pip', run_name='__main__', alter_sys=True)";

    private static RunResult Run(string program, string folder, CancellationToken cancellationToken, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var lease = ChildProcesses.Begin();
            using var process = Process.Start(start);
            if (process is null) return new(1, "Python could not be started.");
            ProcessJob.TryAttach(process);
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var stop = cancellationToken.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
            if (!process.WaitForExit(TimeSpan.FromMinutes(5))) { try { process.Kill(true); } catch (InvalidOperationException) { } return new(1460, "Python did not finish in time."); }
            var said = errors.GetAwaiter().GetResult().Trim() is { Length: > 0 } error ? error : output.GetAwaiter().GetResult().Trim();
            return new(process.ExitCode, said.Split('\n')[^1].Trim());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return new(1, "Python could not be started: " + ex.Message); }
    }
}
