using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>Programs that were running from an app's folder: the ones that were closed, and the ones left open because a person may be working in them.</summary>
public sealed record ClosedPrograms(IReadOnlyList<string> Closed, IReadOnlyList<string> StillOpen)
{
    public static ClosedPrograms None { get; } = new([], []);
}

/// <summary>What the uninstall ladder needs from the running PC besides the installed-programs list (<see cref="IInstallSystem"/>).</summary>
public interface IUninstallHost
{
    bool IsAdministrator { get; }
    /// <summary>Closes the programs running from <paramref name="folder"/>: windowed ones are asked to close and left alone if they stay open, background ones are ended.</summary>
    Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token);
    /// <summary>The first bytes of a file as text, to tell which installer built an uninstaller. Empty when the file cannot be read.</summary>
    string ReadHead(string path, int bytes);
    /// <summary>Executable names of the processes running from inside <paramref name="folder"/> (a read-only look: nothing is closed), or none.</summary>
    IReadOnlyList<string> RunningProgramsIn(string folder) => [];
    /// <summary>
    /// What runs from <paramref name="folders"/> or under one of the Store packages <paramref name="packageFullNames"/> and so blocks an update, sorted by what can be done about it (a read-only look).
    /// A host that cannot tell windows from background programs reports everything it finds as background.
    /// </summary>
    RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) =>
        new([], [.. folders.SelectMany(RunningProgramsIn).Distinct(StringComparer.OrdinalIgnoreCase)], [], []);
    /// <summary>Closes the programs that run under one of the Store packages' identity, wherever they run from; the same rules as <see cref="CloseProgramsInAsync"/>.</summary>
    Task<ClosedPrograms> ClosePackageProgramsAsync(IReadOnlyList<string> packageFullNames, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
    /// <summary>The program to run when <paramref name="fileName"/> is to run with administrator rights, and the reason it must not be, if any: see <see cref="ElevatedProgram"/>.</summary>
    (string FileName, string? Problem) Elevated(string fileName) => ElevatedProgram.Resolve(fileName);
}

/// <summary>A program's own uninstaller, run directly with the switches that make it silent.</summary>
public sealed partial record NativeUninstall(string FileName, IReadOnlyList<string> Arguments, string Engine, bool Machine)
{
    private static readonly string[] InnoSwitches = ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"];

    /// <summary>
    /// How to run the uninstaller a list entry names, silently. An engine that is not recognized gets null: its silent switches are not guessed.
    /// A Windows Installer product is removed by its code, whatever the entry says (many entries say <c>MsiExec /I</c>, which would open the installer, not remove it).
    /// </summary>
    /// <param name="machineExpand">Expands the variables in a command registered for the whole PC. Such a command runs with administrator rights, so only the variables every account sees take part (<see cref="MachineEnvironment"/>), never the person's own.</param>
    public static NativeUninstall? Plan(UninstallEntry entry, IInstallSystem system, Func<string, int, string> readHead, Func<string, string>? machineExpand = null)
    {
        var machine = InstallRepair.IsMachine(entry.Key);
        if (InstallRepair.ProductCode(entry) is { } code)
            return system.ProductState(code) == InstallRepair.Unknown ? null
                : new(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), ["/x", code, "/qn", "/norestart", "REBOOT=ReallySuppress"], "Windows Installer", machine);

        var quiet = entry.QuietUninstallString.Trim();
        var command = quiet.Length > 0 ? quiet : entry.UninstallString.Trim();
        var expanded = machine ? (machineExpand ?? MachineEnvironment.Expand)(command) : system.Expand(command);
        if (command.Length == 0 || !TryParse(expanded, system, out var program, out var arguments)) return null;
        if (quiet.Length > 0) return new(program, arguments, "its quiet uninstall command", machine);

        var name = Path.GetFileName(program);
        bool Has(string value) => arguments.Any(x => x.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (InnoUninstaller().IsMatch(name))
            return new(program, Has("/SILENT") || Has("/VERYSILENT") ? arguments : [.. arguments, .. InnoSwitches], "Inno Setup", machine);
        if (entry.BundleProvider.Length > 0 || program.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase))
            return new(program, [.. arguments, .. new[] { "/uninstall", "/quiet", "/norestart" }.Where(x => !Has(x))], "WiX Burn", machine);
        if (name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) && Has("--uninstall"))
            return new(program, Has("-s") ? arguments : [.. arguments, "-s"], "Squirrel", machine);
        if (NsisUninstaller().IsMatch(name) && readHead(program, 2_000_000) is var head && (head.Contains("Nullsoft", StringComparison.Ordinal) || head.Contains("NSIS Error", StringComparison.Ordinal)))
            return new(program, Has("/S") ? arguments : [.. arguments, "/S"], "NSIS", machine);
        return null;
    }

    /// <summary>Splits an uninstall command into the program it runs (which must exist) and its arguments.</summary>
    internal static bool TryParse(string command, IInstallSystem system, out string program, out List<string> arguments)
    {
        program = ""; arguments = [];
        var text = command.Trim();
        var quoted = text.StartsWith('"');
        foreach (var candidate in InstallRepair.Candidates(text))
        {
            var path = candidate.Trim().Trim('"');
            if (!Path.IsPathRooted(path) || !system.FileExists(path)) continue;
            program = path;
            var rest = quoted ? text[(text.IndexOf('"', 1) + 1)..] : text[Math.Min(candidate.Length, text.Length)..];
            arguments = Split(rest);
            return true;
        }
        return false;
    }

    private static List<string> Split(string text)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuote = false; var started = false;
        foreach (var c in text)
        {
            if (c == '"') { inQuote = !inQuote; started = true; }
            else if (char.IsWhiteSpace(c) && !inQuote) { if (started) result.Add(current.ToString()); current.Clear(); started = false; }
            else { current.Append(c); started = true; }
        }
        if (started) result.Add(current.ToString());
        return result;
    }

    [GeneratedRegex(@"^unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoUninstaller();
    [GeneratedRegex(@"^(?:uninst|uninstall|unins)[\w\- ]*\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex NsisUninstaller();
}

/// <summary>
/// Environment variables as every account on the PC has them before signing in: those Windows keeps for the whole PC (HKLM, Session Manager\Environment) and the folders Windows
/// itself fixes. A per-user variable, which any program running as the person can set, never takes part, so a command registered for the whole PC resolves to the program it was registered with.
/// </summary>
public static class MachineEnvironment
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> variables = new(Read);

    public static string Expand(string text) => Expand(text, variables.Value);

    /// <summary>Replaces each %NAME% with its value from <paramref name="variables"/>, values being expanded in turn; a name that is not there is left as it is, as Windows leaves it.</summary>
    internal static string Expand(string text, IReadOnlyDictionary<string, string> variables, int depth = 0)
    {
        if (depth > 8 || text.IndexOf('%') < 0) return text;
        var result = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var start = text.IndexOf('%', i);
            var end = start < 0 ? -1 : text.IndexOf('%', start + 1);
            if (end < 0) { result.Append(text, i, text.Length - i); break; }
            result.Append(text, i, start - i);
            var name = text[(start + 1)..end];
            if (name.Length > 0 && variables.TryGetValue(name, out var value)) { result.Append(Expand(value, variables, depth + 1)); i = end + 1; }
            else { result.Append('%'); i = start + 1; }
        }
        return result.ToString();
    }

    private static IReadOnlyDictionary<string, string> Read()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows()) ReadRegistry(found);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var (name, value) in new[]
        {
            ("SystemRoot", windows), ("windir", windows), ("SystemDrive", Path.GetPathRoot(windows)?.TrimEnd('\\') ?? ""),
            ("ProgramFiles", programs), ("ProgramW6432", programs), ("ProgramFiles(x86)", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
            ("CommonProgramFiles", common), ("CommonProgramW6432", common), ("CommonProgramFiles(x86)", Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86)),
            ("ProgramData", data), ("ALLUSERSPROFILE", data)
        })
            if (value.Length > 0) found[name] = value;
        return found;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadRegistry(Dictionary<string, string> found)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
            if (key is null) return;
            // Values are read unexpanded: Windows would otherwise fill them in from this process's environment, the person's included.
            foreach (var name in key.GetValueNames())
                if (name.Length > 0 && key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value) found[name] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}

/// <param name="Result">The last command that ran, which decides whether the uninstall worked.</param>
/// <param name="Trail">Each thing that was tried, in order, as a sentence a person can read.</param>
/// <param name="EntryRemoved">The app's leftover list entry was removed by the repair engine instead of an uninstaller running.</param>
public sealed record UninstallLadderResult(CommandResult Result, IReadOnlyList<string> Trail, bool EntryRemoved = false);

/// <summary>
/// What happens after WinGet fails to uninstall an app. One command is not enough: an uninstaller can fail because Windows Installer is busy, because the app is
/// still running, because it needs administrator rights, because WinGet matched the wrong source, or because the app's own record is broken. Each of those has
/// its own remedy, tried at most once and only when the failure points to it, then the app's own uninstaller is run directly, and last the repair engine
/// restores or (for a program that is gone) removes the broken record. Nothing here runs before the first failure, so a working uninstall behaves as it always did.
/// </summary>
public sealed class UninstallRecovery(IInstallSystem system, IUninstallHost host, ICommandRunner runner, RepairService? repair = null)
{
    /// <summary>How a retried WinGet command differs from the first one.</summary>
    public sealed record Variant(bool Elevated = false, bool WithoutSource = false, bool Interactive = false);

    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan BusyPoll { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How long an app's own uninstaller may run before it is ended: the same budget as any package operation (<see cref="PackageService.OperationTimeout"/>).</summary>
    public TimeSpan NativeTimeout { get; init; } = PackageService.OperationTimeout;
    /// <summary>Expands the variables in a command registered for the whole PC (see <see cref="MachineEnvironment"/>). Replaceable in tests.</summary>
    public Func<string, string> MachineExpand { get; init; } = MachineEnvironment.Expand;
    /// <summary>Whether restoring a broken record may fetch the program's original installer from WinGet (checked against the exact program before use), as the Repair page does by default.</summary>
    public bool AllowDownload { get; init; }
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (time, token) => Task.Delay(time, token);
    /// <summary>Where a package manager keeps an app's own files, for managers that do not register the app with Windows (Scoop). Null when the app has no such folder.</summary>
    public Func<ManagedPackage, string?> ManagedFolder { get; init; } = ScoopFolder;
    /// <summary>Remove-AppxPackage only works in Windows PowerShell 5.1; PowerShell 7 loads the module through a layer that fails.</summary>
    public string WindowsPowerShell { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// The key of the Windows list entry that is one installed copy of an app, which WinGet takes as a product code. Null when no single entry is that copy:
    /// a bundle and the package inside it list under the same name, and the bundle (not a Windows Installer package) is the one WinGet lists.
    /// </summary>
    public string? CopyProductCode(InstalledCopy copy)
    {
        var found = Safe(() => system.Entries().Where(x => !x.IsUpdate && x.Name.Trim().Equals(copy.Name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList());
        if (found is null or { Count: 0 }) return null;
        if (found.Count > 1) found = found.Where(x => !x.WindowsInstaller).ToList();
        return found.Count == 1 ? found[0].KeyName : null;
    }

    private static string? ScoopFolder(ManagedPackage app)
    {
        if (app.Manager != ManagerKind.Scoop || !PackageOutputParser.IsSafeId(app.Id)) return null;
        var root = app.Global
            ? Environment.GetEnvironmentVariable("SCOOP_GLOBAL") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop")
            : new ManagerLocations().Get(ManagerKind.Scoop).Root;
        return Path.Combine(root, "apps", app.Id.Split('/')[^1]);
    }

    /// <summary>The package full name a Store app's WinGet id carries (<c>MSIX\Name_1.0_x64__publisher</c>), only when it is made of the characters a package full name has.</summary>
    internal static string? StoreFullName(ManagedPackage app) =>
        app.Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(app.Id[5..], @"^[A-Za-z0-9._\-]+$") ? app.Id[5..] : null;

    private static bool Succeeded(CommandResult result) => result.ExitCode is 0 or 1641 or 3010;
    /// <summary>A command that never started: the runner's answer to a declined permission prompt, and the ladder's to a program that must not run with administrator rights.</summary>
    private static bool NotStarted(CommandResult result) => result.ExitCode == -1 && result.Output.Length == 0 && result.Error.Length > 0;
    private static bool Declined(CommandResult result) => result.Error.Contains("declined", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A command run through the Windows permission prompt cannot have its output captured. When it fails, keep what the run before it said, so the reason and
    /// the error code are not lost (the same thing <see cref="InstallFailure.RunAsync"/> does for its own retry).
    /// </summary>
    private static CommandResult Keep(CommandResult before, CommandResult after) =>
        Succeeded(after) || !string.IsNullOrWhiteSpace(after.Output) || !string.IsNullOrWhiteSpace(after.Error) ? after : after with { Output = before.Output, Error = before.Error };

    public async Task<UninstallLadderResult> RecoverAsync(ManagedPackage app, CommandResult first, Func<Variant, Task<CommandResult>> rerun, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var trail = new List<string>();
        var result = first;
        var variant = new Variant();
        // Only WinGet lists apps by their Windows registry entry; Chocolatey ids and Scoop names are not display names, so they are never matched to one.
        var winget = app.Manager == ManagerKind.Winget;
        var entry = winget ? Safe(() => FindEntry(app)) : null;
        var tried = new HashSet<string>();
        var removed = false;

        async Task<CommandResult> Again(string what)
        {
            Say(progress, what);
            var next = await rerun(variant).ConfigureAwait(false);
            var how = $"{(variant.Elevated ? " as administrator" : "")}{(variant.WithoutSource ? " without naming a WinGet source" : "")}{(variant.Interactive ? " with the uninstaller’s own window" : "")}";
            trail.Add(NotStarted(next) ? $"Did not run the uninstall again{how}: {next.Error.Trim()}" : $"Ran the uninstall again{how}; it returned {next.ExitCode}.");
            return variant.Elevated ? Keep(result, next) : next;
        }

        while (!Succeeded(result))
        {
            token.ThrowIfCancellationRequested();
            var inner = InstallFailure.InnerExitCode(result) ?? InstallFailure.ManagerExitCode(result);
            var code = winget ? unchecked((uint)result.ExitCode) : 0u;
            // 0x800704C7 is ERROR_CANCELLED: the person said no to the Windows permission prompt, so it is not asked a second time.
            var cancelled = inner == unchecked((int)0x800704C7) || unchecked((uint)result.ExitCode) == 0x800704C7;
            if (inner is 1602 or 1223 || code == 0x8A15010C || cancelled || result.Error.Contains("declined", StringComparison.OrdinalIgnoreCase)) break;

            // 0. WinGet refused before any uninstaller ran because several installed copies match. Nothing below fits that, and which copy goes is the person's choice (the Installed page asks).
            if (winget && InstallFailure.MultipleVersions(result))
            {
                trail.Add("This app is installed more than once and WinGet would not choose. Uninstall it from the Installed page again to pick which copy to remove.");
                break;
            }

            var folder = entry is not null ? Safe(() => ProgramFolder(entry)) : Safe(() => ManagedFolder(app) is { } own && system.FolderExists(own) ? own : null);
            var machine = entry is not null ? InstallRepair.IsMachine(entry.Key) : app.Id.StartsWith(@"ARP\User\", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null;

            // 1. Windows Installer is busy with something else: wait for it instead of failing the same way again.
            if ((inner == 1618 || code == 0x8A150102) && tried.Add("wait"))
            {
                Say(progress, "Waiting for another Windows Installer task to finish…");
                var idle = await WaitForInstallerAsync(token).ConfigureAwait(false);
                trail.Add(idle ? "Waited for the other Windows Installer task to finish." : $"Another Windows Installer task was still running after {BusyWait.TotalSeconds:0} seconds.");
                if (idle) result = await Again("Trying the uninstall again…").ConfigureAwait(false);
                continue;
            }

            // 2. The uninstaller needs administrator rights, which it cannot ask for when it runs without a window. This comes before closing programs: it ends nothing.
            if (winget && !host.IsAdministrator && !variant.Elevated && machine != false && NeedsAdministrator(result, inner, machine) && tried.Add("admin"))
            {
                variant = variant with { Elevated = true };
                var again = await Again("The uninstaller needs administrator permission. Asking Windows for it…").ConfigureAwait(false);
                // A run that was not started because WinGet's program must not be given administrator rights leaves the first failure in place; the other remedies are still worth trying.
                if (NotStarted(again) && !Declined(again)) { variant = variant with { Elevated = false }; continue; }
                result = again;
                continue;
            }

            // 3. The app is still running (or a helper of it is), which locks its files. WinGet only says so for some installers: Inno Setup, NSIS and Squirrel
            // uninstallers report a plain 1 or 2, and Scoop deletes the folder itself, so any failure with a known folder is worth looking there. Nothing running means nothing happens.
            if (folder is not null && inner is not (1602 or 1223 or 1618 or 1605 or 1612 or 1614 or 1714) && code != 0x8A150102 && tried.Add("close"))
            {
                Say(progress, $"Closing {app.Name} if it is running…");
                var closed = await host.CloseProgramsInAsync(folder, token).ConfigureAwait(false);
                if (closed.Closed.Count > 0) trail.Add($"Closed {string.Join(", ", closed.Closed)}, which {(closed.Closed.Count == 1 ? "was" : "were")} running from {folder}.");
                // A window that stayed open belongs to a person; every other remedy would run the uninstaller into it again.
                if (closed.StillOpen.Count > 0) { trail.Add($"{string.Join(", ", closed.StillOpen)} is still open. Close it yourself, then uninstall again."); break; }
                if (closed.Closed.Count > 0) result = await Again("Trying the uninstall again…").ConfigureAwait(false);
                continue;
            }

            // 3b. A Store app WinGet cannot remove is removed the way Windows removes one for the current user.
            if (winget && app.Origin == AppOrigin.StoreApp && StoreFullName(app) is { } fullName && tried.Add("appx"))
            {
                Say(progress, $"Removing {app.Name} with Windows PowerShell…");
                var script = $"$ErrorActionPreference='Stop';try{{Remove-AppxPackage -Package '{fullName}'}}catch{{[Console]::Error.WriteLine($_.Exception.Message);exit 1}}";
                result = await runner.RunAsync(new CommandSpec(WindowsPowerShell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], NativeTimeout) { Progress = progress }, token).ConfigureAwait(false);
                trail.Add($"Removed it with Windows PowerShell (Remove-AppxPackage); it returned {result.ExitCode}.");
                continue;
            }

            // 4. Windows' record of the app is broken: an entry for a program Windows Installer no longer has, a missing saved installer, a missing uninstaller.
            if (entry is not null && repair is not null && IsBrokenRecord(entry, inner) && tried.Add("repair"))
            {
                var (gone, restored) = await RepairAsync(entry, app, inner is 1612 or 1714, trail, progress, token).ConfigureAwait(false);
                if (gone) { removed = true; result = new(0, "", ""); break; }
                if (restored) result = await Again("The record is restored. Trying the uninstall again…").ConfigureAwait(false);
                continue;
            }

            // 5. WinGet was asked for its own catalog's copy of an app it only matched by name.
            if (winget && app.Origin == AppOrigin.Package && !app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) && !variant.WithoutSource && tried.Add("source"))
            {
                variant = variant with { WithoutSource = true };
                result = await Again("Trying again against what is installed on this PC, not WinGet’s catalog…").ConfigureAwait(false);
                continue;
            }

            // 6. Skip WinGet and run the app's own uninstaller.
            if (entry is not null && tried.Add("native"))
            {
                var plan = Safe(() => NativeUninstall.Plan(entry, system, host.ReadHead, MachineExpand));
                if (plan is null) { trail.Add("TidyWindow does not know a silent way to run this app’s own uninstaller, so it did not guess one."); continue; }
                // An uninstaller registered for the whole PC runs with administrator rights (asked for, or TidyWindow's own), so where it lives decides whether it runs at all.
                var file = plan.FileName;
                if (plan.Machine)
                {
                    var (resolved, problem) = host.Elevated(plan.FileName);
                    if (problem is not null) { trail.Add($"Did not run its own uninstaller ({plan.FileName}): {problem}"); continue; }
                    file = resolved;
                }
                trail.Add($"Running its own uninstaller directly ({plan.Engine}): {file}{(plan.Arguments.Count > 0 ? " " + string.Join(' ', plan.Arguments) : "")}");
                Say(progress, $"Running {app.Name}’s own uninstaller ({plan.Engine}) directly: {file}…");
                var direct = await runner.RunAsync(new CommandSpec(file, plan.Arguments, NativeTimeout, plan.Machine && !host.IsAdministrator) { Progress = progress, MayShowInstaller = true }, token).ConfigureAwait(false);
                trail.Add($"Its own uninstaller returned {direct.ExitCode}.");
                // The uninstaller's own exit code is the installer code WinGet would have printed, so say it in the same words and the rest of the ladder and the explanation read it.
                if (!Succeeded(direct) && !direct.Error.Contains("declined", StringComparison.OrdinalIgnoreCase))
                    direct = direct with { Output = (direct.Output + $"\nUninstaller failed with exit code: {direct.ExitCode}").Trim() };
                result = direct;
                continue;
            }

            // 7. Last resort: the app's own uninstaller started and failed even run silently, which usually means it needs its own window. WinGet opens it once.
            if (winget && app.Origin != AppOrigin.StoreApp && !variant.Interactive && inner is not null && !NotStarted(result) && tried.Add("interactive"))
            {
                variant = variant with { Interactive = true };
                result = await Again($"{app.Name}’s uninstaller failed silently. Opening its own window…").ConfigureAwait(false);
                continue;
            }
            break;
        }
        return new(result, trail, removed);
    }

    private static bool NeedsAdministrator(CommandResult result, int? inner, bool? machine) =>
        InstallFailure.NeedsAdministrator(result) || inner is 1925 or 5 or unchecked((int)0x80070005)
        // A generic installer failure of a program for every user, run without a window, is almost always a missing permission.
        || (inner is 1603 && machine != false);

    /// <summary>Whether the failure is Windows' own record of the app being wrong, which no amount of retrying fixes.</summary>
    private bool IsBrokenRecord(UninstallEntry entry, int? inner) =>
        inner is 1605 or 1612 or 1614 or 1714 || InstallRepair.ProductCode(entry) is null && Safe(() => !InstallRepair.HasUninstaller(system, entry));

    private async Task<(bool Removed, bool Restored)> RepairAsync(UninstallEntry entry, ManagedPackage app, bool patches, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        try
        {
            Say(progress, "Checking Windows’ install records for this app…");
            var scan = await Task.Run(() => InstallRepair.Scan(system, shortcuts: false), token).ConfigureAwait(false);
            var code = InstallRepair.ProductCode(entry);
            var related = scan.Findings.Where(x => Related(x, entry, code, patches) || app.AllCopies && SameStudioLeftover(x, entry)).ToList();
            if (related.Count == 0) { trail.Add("Looked at Windows’ install records for it; none of them needs repairing."); return (false, false); }
            var outcome = await repair!.FixAsync(related, $"Uninstall {app.Name}", token, new RepairOptions(Download: AllowDownload, RestoreOnly: true),
                new Inline<RepairProgress>(p => { if (p.Doing.Length > 0) Say(progress, p.Doing); })).ConfigureAwait(false);
            foreach (var result in outcome.Results ?? [])
                trail.Add(result.Status == RepairStatus.NotFixed ? $"Could not repair “{result.Title}”: {result.Summary}" : $"Repaired “{result.Title}”: {result.Summary}");
            var gone = !system.Entries().Any(x => string.Equals(x.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
            if (gone) trail.Add("Its list entry is gone. Repair › Undo can put it back.");
            return (gone, !gone && (outcome.Results?.Any(x => x.Status != RepairStatus.NotFixed) ?? false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            trail.Add("Repairing the record did not run: " + (ex is OperationCanceledException ? "administrator permission was declined." : ex.Message));
            return (false, false);
        }
    }

    /// <summary>Another leftover list entry of the same Visual Studio (the installer leaves one per version it replaced), which goes with the others when every copy of the app is removed.</summary>
    private bool SameStudioLeftover(RepairFinding finding, UninstallEntry entry) =>
        finding is { Kind: RepairKind.BrokenEntry, Alive: false, Entry: { } other } && string.Equals(other.Name, entry.Name, StringComparison.OrdinalIgnoreCase)
        && Safe(() => InstallRepair.StudioLeftover(system, entry) is not null && InstallRepair.StudioLeftover(system, other) is not null);

    private static bool Related(RepairFinding finding, UninstallEntry entry, string? code, bool patches)
    {
        bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return finding.Kind switch
        {
            RepairKind.MissingPatch => patches && entry.Name.Length > 0 && finding.Detail.Contains(entry.Name, StringComparison.OrdinalIgnoreCase),
            RepairKind.BrokenEntry or RepairKind.BundleRecord or RepairKind.InstallerRecord =>
                Same(finding.Id, "entry:" + entry.Key) || Same(finding.Entry?.Key, entry.Key) || code is not null && (Same(finding.Product?.Code, code) || Same(finding.Evidence, code)),
            _ => false
        };
    }

    private Task<bool> WaitForInstallerAsync(CancellationToken token) => WaitForInstallerAsync(system, BusyWait, BusyPoll, Delay, token);

    /// <summary>Waits until Windows Installer has nothing running (the <c>_MSIExecute</c> mutex is free), for at most <paramref name="busyWait"/>. Shared by the update ladder.</summary>
    internal static async Task<bool> WaitForInstallerAsync(IInstallSystem system, TimeSpan busyWait, TimeSpan poll, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken token)
    {
        var waited = TimeSpan.Zero;
        while (Safe(() => system.InstallerBusy() || system.Installers().Count > 0))
        {
            if (waited >= busyWait) return false;
            await delay(poll, token).ConfigureAwait(false);
            waited += poll;
        }
        return true;
    }

    /// <summary>The list entry an installed app is, found by the registry key WinGet named it by, or for an app WinGet matched to its catalog, by its display name.</summary>
    internal UninstallEntry? FindEntry(ManagedPackage app)
    {
        var entries = system.Entries();
        if (app.Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase)) return null;
        if (app.Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase))
        {
            var parts = app.Id.Split('\\', 4);
            if (parts.Length < 4) return null;
            var hive = parts[1].Equals("Machine", StringComparison.OrdinalIgnoreCase) ? @"HKLM\" : @"HKCU\";
            var matches = entries.Where(x => x.KeyName.Equals(parts[3], StringComparison.OrdinalIgnoreCase) && x.Key.StartsWith(hive, StringComparison.OrdinalIgnoreCase)).ToList();
            var wow = parts[2].Equals("X86", StringComparison.OrdinalIgnoreCase);
            return matches.FirstOrDefault(x => x.Key.Contains(@"\WOW6432Node\", StringComparison.OrdinalIgnoreCase) == wow) ?? matches.FirstOrDefault();
        }
        // Running the wrong program's uninstaller is worse than running none, so each step needs exactly one match, with the version breaking a tie.
        var candidates = entries.Where(x => !x.IsUpdate && x.Name.Trim().Length > 0).ToList();
        UninstallEntry? Single(IReadOnlyList<UninstallEntry> found) =>
            found.Count == 1 ? found[0] : found.Where(x => PackageOutputParser.SameVersion(x.Version, app.Version)).ToList() is [var only] ? only : null;

        if (Single(candidates.Where(x => x.Name.Trim().Equals(app.Name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()) is { } exact) return exact;
        // The same name apart from punctuation and a trailing "Installer" or "Setup" ("MSYS2 Installer" is listed as "MSYS2").
        var key = InstalledInventory.NameKey(app.Name);
        if (key.Length == 0) return null;
        if (Single(candidates.Where(x => InstalledInventory.NameKey(x.Name) == key).ToList()) is { } alike) return alike;
        // A catalog name that is the start of the entry's ("Python 3.13" and "Python 3.13.9 (64-bit)") is accepted only when the version agrees too.
        return key.Length >= 6 ? Single(candidates.Where(x => PackageOutputParser.SameVersion(x.Version, app.Version) && InstalledInventory.NameKey(x.Name).StartsWith(key, StringComparison.Ordinal)).ToList()) : null;
    }

    /// <summary>The folder an app runs from, when its entry says where that is and it exists.</summary>
    internal string? ProgramFolder(UninstallEntry entry)
    {
        // An entry registered for the whole PC is read with the PC's own variables, never the person's (see MachineEnvironment).
        Func<string, string> expand = InstallRepair.IsMachine(entry.Key) ? MachineExpand : system.Expand;
        var folders = new List<string> { expand(entry.InstallLocation.Trim().Trim('"')) };
        var icon = entry.DisplayIcon.Trim();
        icon = icon.StartsWith('"') && icon.IndexOf('"', 1) is > 0 and var end ? icon[1..end] : icon;
        if (icon.LastIndexOf(',') is > 0 and var comma && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma];
        if (Path.GetDirectoryName(expand(icon.Trim().Trim('"'))) is { Length: > 0 } iconFolder) folders.Add(iconFolder);
        return folders.FirstOrDefault(x => x.Length > 0 && Path.IsPathRooted(x) && system.FolderExists(x)
            && !x.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase) && !x.Contains(@"\Package Cache", StringComparison.OrdinalIgnoreCase));
    }

    internal static T? Safe<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or Win32Exception) { return default; }
    }

    private static void Say(IProgress<CommandOutput>? progress, string text)
    {
        try { progress?.Report(new(text, CommandOutputKind.Notice)); }
        catch { /* A display failure must not stop the uninstall. */ }
    }

    private sealed class Inline<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { try { report(value); } catch { /* A display failure must not stop the repair. */ } }
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsUninstallHost : IUninstallHost
{
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(8);
    public bool IsAdministrator => FixService.IsAdministrator();

    public string ReadHead(string path, int bytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[(int)Math.Min(bytes, stream.Length)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Encoding.Latin1.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>A running program that lies in a blocked folder or runs under a blocking package's identity, and whether TidyWindow may end it.</summary>
    private sealed record Found(Process Process, string Name, bool Endable);

    private static List<string> Roots(IReadOnlyList<string> folders) =>
        folders.Select(Normalize).OfType<string>().Where(x => !IsProtected(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// The programs running from <paramref name="roots"/> or under one of <paramref name="packages"/>. Where a program runs from is asked of Windows with the least access there is
    /// (<c>PROCESS_QUERY_LIMITED_INFORMATION</c>), which works for programs of other users, for administrator programs and for services, where reading the main module is refused.
    /// A program that cannot be opened for ending is one TidyWindow may not end. The caller disposes the processes.
    /// </summary>
    private static List<Found> Scan(IReadOnlyList<string> roots, IReadOnlyList<string> packages)
    {
        var found = new List<Found>();
        var prefixes = roots.Select(x => x + "\\").ToList();
        // One look at the whole process list, whose files and packages are remembered from earlier looks; a process object is made only for a program that is really in the way.
        foreach (var record in ProcessSnapshot.Capture().Processes)
        {
            if (record.Pid == Environment.ProcessId || record.Pid <= 4) continue;
            var path = record.Path;
            Process? process = null;
            try
            {
                if (path is null)
                {
                    try { process = Process.GetProcessById(record.Pid); path = process.MainModule?.FileName; }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException) { }
                }
                var inFolder = path is not null && prefixes.Any(x => path.StartsWith(x, StringComparison.OrdinalIgnoreCase));
                var inPackage = record.PackageFullName is not null && packages.Contains(record.PackageFullName, StringComparer.OrdinalIgnoreCase);
                if (!inFolder && !inPackage) continue;
                process ??= Process.GetProcessById(record.Pid);
                var name = path is not null ? Path.GetFileName(path) : record.Name + ".exe";
                found.Add(new(process, name, ProcessProbe.CanEnd(record.Pid)));
                process = null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException) { /* It ended while being looked at. */ }
            finally { process?.Dispose(); }
        }
        return found;
    }

    private static HashSet<uint> ServiceProcesses(IReadOnlyList<string> roots) =>
        roots.Count == 0 ? [] : [.. new WindowsServiceBackend().Running().Where(s => s.ProcessId != 0 && roots.Any(r => ServiceImagePath.IsInside(s.ImagePath, r))).Select(s => s.ProcessId)];

    public IReadOnlyList<string> RunningProgramsIn(string folder)
    {
        if (Normalize(folder) is not { } root || IsProtected(root)) return [];
        var found = Scan([root], []);
        try { return [.. found.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase)]; }
        finally { foreach (var item in found) item.Process.Dispose(); }
    }

    public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames)
    {
        var roots = Roots(folders);
        var packages = packageFullNames.Where(x => PackageFullName.IsValid(x)).ToList();
        if (roots.Count == 0 && packages.Count == 0) return RunningBlockers.None;
        var services = roots.Count == 0 ? [] : new WindowsServiceBackend().Running().Where(s => roots.Any(r => ServiceImagePath.IsInside(s.ImagePath, r))).ToList();
        var servicePids = services.Select(x => x.ProcessId).Where(x => x != 0).ToHashSet();
        var found = Scan(roots, packages);
        try
        {
            List<string> windowed = [], background = [], elevated = [];
            foreach (var item in found)
            {
                // A service's own program is reported as the service: it is stopped, not ended like a program.
                if (servicePids.Contains((uint)item.Process.Id)) continue;
                (!item.Endable ? elevated : HasWindow(item.Process) ? windowed : background).Add(item.Name);
            }
            return new(Distinct(windowed), Distinct(background), Distinct(elevated), [.. services.Select(x => new BlockingService(x.Name, x.DisplayName, x.AutoStart))]);
        }
        finally { foreach (var item in found) item.Process.Dispose(); }
    }

    private static List<string> Distinct(List<string> names) => names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token)
    {
        if (Normalize(folder) is not { } root || IsProtected(root)) return Task.FromResult(ClosedPrograms.None);
        return CloseAsync(Scan([root], []), [root], token);
    }

    public Task<ClosedPrograms> ClosePackageProgramsAsync(IReadOnlyList<string> packageFullNames, CancellationToken token)
    {
        var packages = packageFullNames.Where(x => PackageFullName.IsValid(x)).ToList();
        return packages.Count == 0 ? Task.FromResult(ClosedPrograms.None) : CloseAsync(Scan([], packages), [], token);
    }

    private async Task<ClosedPrograms> CloseAsync(List<Found> all, IReadOnlyList<string> roots, CancellationToken token)
    {
        try
        {
            // Only what TidyWindow may end: an administrator program or a service is left alone (a service is stopped by the helper that has the rights to).
            var services = ServiceProcesses(roots);
            var found = all.Where(x => x.Endable && !services.Contains((uint)x.Process.Id)).ToList();
            foreach (var process in found.Where(x => HasWindow(x.Process))) { try { process.Process.CloseMainWindow(); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } }
            var deadline = DateTime.UtcNow + Grace;
            while (DateTime.UtcNow < deadline && found.Any(x => HasWindow(x.Process) && !Exited(x.Process))) await Task.Delay(250, token).ConfigureAwait(false);

            var closed = new List<string>(); var open = new List<string>();
            foreach (var item in found)
            {
                if (Exited(item.Process)) closed.Add(item.Name);
                // A window that stayed open may be asking whether to save; a person decides that, not TidyWindow.
                else if (HasWindow(item.Process)) open.Add(item.Name);
                else if (End(item.Process)) closed.Add(item.Name);
                else open.Add(item.Name);
            }
            return new(closed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), open.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
        finally { foreach (var item in all) item.Process.Dispose(); }
    }

    private static bool HasWindow(Process process) { try { return process.MainWindowHandle != IntPtr.Zero; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; } }
    private static bool Exited(Process process) { try { return process.HasExited; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return true; } }
    private static bool End(Process process)
    {
        try { process.Kill(); return process.WaitForExit(3000); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return Exited(process); }
    }

    private static string? Normalize(string folder)
    {
        try { return Path.IsPathRooted(folder) ? Path.GetFullPath(folder).TrimEnd('\\') : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>A folder that holds Windows, other programs or the person's files is never an app's own folder, so nothing running from inside it is ended.</summary>
    internal static bool IsProtected(string root)
    {
        if (Path.GetPathRoot(root + "\\")?.TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase) ?? true) return true;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var places = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.SystemDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            local, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Path.Combine(local, "Programs"), Path.Combine(local, "Microsoft", "WindowsApps"),
            AppContext.BaseDirectory.TrimEnd('\\')
        };
        // Protected when the folder is one of these or contains one (so a folder above Program Files, or above TidyWindow itself, is refused too).
        return places.Where(x => x.Length > 0).Any(x => x.Equals(root, StringComparison.OrdinalIgnoreCase) || x.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));
    }
}
