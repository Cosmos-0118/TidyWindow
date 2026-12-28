using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>Something Windows shares between programs (a Visual C++, .NET or DirectX runtime) that a program needs and that is not on the PC.</summary>
/// <param name="Package">The WinGet package that puts it there, in its newest version; for DirectX only its name.</param>
/// <param name="Name">What people see it called.</param>
/// <param name="Wanted">What exactly was looked for: a library's file name, or a framework and its version.</param>
/// <param name="Bits64">Which of the two copies: the 64-bit one, or the 32-bit one.</param>
public sealed record RuntimeNeed(string Package, string Name, string Wanted, bool Bits64)
{
    public string Id => $"{Package}:{(Bits64 ? "x64" : "x86")}";
}

/// <summary>A Windows service that is a program of its own.</summary>
/// <param name="Program">The program file it runs, in full.</param>
public sealed record ServiceProgram(string Name, string Title, string Program, bool Disabled);

/// <summary>A Python on this PC and what is wrong with the pip it came with.</summary>
/// <param name="Id">The name Windows' registry has it under, such as 3.12 or 3.12-32.</param>
/// <param name="Lost">The files of pip that are gone; empty when pip is whole.</param>
public sealed record PythonPip(string Id, string Folder, bool Machine, IReadOnlyList<string> Lost)
{
    public string Version => Id.Split('-')[0];
    public bool Bits32 => Id.EndsWith("-32", StringComparison.Ordinal);
}

public static partial class InstallRepair
{
    // ---- What programs need that is not theirs: the runtimes Microsoft hands out separately ----

    // Debug builds ("140d") are left out on purpose: those libraries only come with Visual Studio.
    [GeneratedRegex(@"^(?:vcruntime|msvc[rp]|concrt|vccorlib|vcomp|vcamp|mfcm?|atl)(1[0-4]0)(?:u|_\d|_threads|_atomic_wait|_codecvt_ids|chs|cht|deu|enu|esn|fra|ita|jpn|kor|rus)?\.dll$", RegexOptions.IgnoreCase)]
    private static partial Regex CppRuntime();

    [GeneratedRegex(@"^(?:d3dx(?:9|10|11)_\d\d|d3dcompiler_(?:3\d|4[0-3])|xinput1_[123]|x3daudio1_\d|xapofx1_\d|xaudio2_[0-7]|xactengine\d_\d+)\.dll$", RegexOptions.IgnoreCase)]
    private static partial Regex OldDirectX();

    /// <summary>The runtime a library comes from when it is one of those Microsoft hands out separately; null for any other library.</summary>
    internal static RuntimeNeed? RuntimeOf(string library, bool bits64)
    {
        var part = bits64 ? "x64" : "x86";
        if (CppRuntime().Match(library) is { Success: true } cpp)
            return cpp.Groups[1].Value switch
            {
                "140" => new($"Microsoft.VCRedist.2015+.{part}", $"Microsoft Visual C++ Redistributable ({part})", library, bits64),
                "120" => new($"Microsoft.VCRedist.2013.{part}", $"Microsoft Visual C++ 2013 Redistributable ({part})", library, bits64),
                "110" => new($"Microsoft.VCRedist.2012.{part}", $"Microsoft Visual C++ 2012 Redistributable ({part})", library, bits64),
                "100" => new($"Microsoft.VCRedist.2010.{part}", $"Microsoft Visual C++ 2010 Redistributable ({part})", library, bits64),
                _ => null
            };
        // One package holds both copies.
        return OldDirectX().IsMatch(library) ? new(RepairService.DirectX, "DirectX End-User Runtime", library, bits64) : null;
    }

    /// <summary>The .NET runtimes a program built to use the shared one asks for, and that are not there. Without them Windows only says "You must install or update .NET to run this application".</summary>
    internal static IReadOnlyList<RuntimeNeed> DotNetNeeds(IInstallSystem system, string program)
    {
        if (system.ReadSmallText(Path.ChangeExtension(program, ".runtimeconfig.json")) is not { } text || system.Is64Bit(program) is not { } bits64) return [];
        try
        {
            using var config = JsonDocument.Parse(text, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            // A program that brings its own .NET lists what it includes instead of what it needs.
            if (!config.RootElement.TryGetProperty("runtimeOptions", out var options) || options.TryGetProperty("includedFrameworks", out _)) return [];
            var asked = new List<JsonElement>();
            if (options.TryGetProperty("framework", out var one)) asked.Add(one);
            if (options.TryGetProperty("frameworks", out var several) && several.ValueKind == JsonValueKind.Array) asked.AddRange(several.EnumerateArray());
            var forward = options.TryGetProperty("rollForward", out var policy) ? policy.GetString() ?? "" : "";
            var installed = system.DotNetRuntimes(bits64);
            var needs = new List<RuntimeNeed>();
            foreach (var framework in asked)
                if (framework.TryGetProperty("name", out var named) && named.GetString() is { } name && framework.TryGetProperty("version", out var at) && Version.TryParse((at.GetString() ?? "").Split('-')[0], out var version)
                    && !installed.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) && Serves(x.Version, version, forward)) && DotNetPackage(name, version, bits64) is { } need) needs.Add(need);
            // The desktop and web runtimes bring the plain one along.
            return needs.Count > 1 ? [.. needs.Where(x => !x.Package.StartsWith("Microsoft.DotNet.Runtime.", StringComparison.Ordinal))] : needs;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return []; }
    }

    /// <summary>Whether .NET would run a program that asks for one version on another that is installed. Where its rules are narrower than this, the program is given the benefit of the doubt.</summary>
    private static bool Serves(Version installed, Version asked, string forward) =>
        forward.Contains("Major", StringComparison.OrdinalIgnoreCase) ? installed.Major >= asked.Major
        : installed.Major == asked.Major && (forward.Equals("Disable", StringComparison.OrdinalIgnoreCase) || forward.Equals("LatestPatch", StringComparison.OrdinalIgnoreCase) ? installed.Minor == asked.Minor : installed.Minor >= asked.Minor);

    private static RuntimeNeed? DotNetPackage(string name, Version version, bool bits64)
    {
        // WinGet names the versions before 5 by both numbers: 3_1.
        var line = version.Major >= 5 ? $"{version.Major}" : $"{version.Major}_{version.Minor}";
        var (kind, title) = name switch
        {
            "Microsoft.WindowsDesktop.App" => ("DesktopRuntime", "Desktop Runtime"),
            "Microsoft.AspNetCore.App" => ("AspNetCore", "ASP.NET Core Runtime"),
            "Microsoft.NETCore.App" => ("Runtime", "Runtime"),
            _ => ("", "")
        };
        return kind.Length == 0 ? null : new($"Microsoft.DotNet.{kind}.{line}", $"Microsoft .NET {line.Replace('_', '.')} {title} ({(bits64 ? "x64" : "x86")})", $"{name} {version}", bits64);
    }

    /// <summary>One finding for each missing runtime, however many programs wait for it.</summary>
    private static IEnumerable<RepairFinding> RuntimeFindings(IEnumerable<(string Program, string File, RuntimeNeed Need)> needs)
    {
        foreach (var group in needs.GroupBy(x => x.Need.Id, StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var need = group.First().Need;
            var programs = group.Select(x => x.Program).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
            var who = string.Join(", ", programs.Take(3)) + (programs.Count > 3 ? $" and {programs.Count - 3} more" : "");
            var wanted = string.Join(", ", group.Select(x => x.Need.Wanted).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
            yield return new($"runtime:{need.Id}", RepairKind.MissingRuntime, need.Name,
                $"{who} cannot start without it: Windows looks for {wanted} and does not find it. It is a free part from Microsoft that programs share, and cleaners or other programs' uninstallers sometimes take it away. TidyWindow installs it from Microsoft, when downloading is allowed.",
                group.First().File, RepairLevel.Review, [], Runtime: need);
        }
    }

    // ---- Windows services ----

    private const string ServicesKey = @"HKLM\SYSTEM\CurrentControlSet\Services\";

    /// <summary>
    /// Services whose program is gone and that no installed program answers for: Windows tries to start each one and fails, every time the PC starts. One whose program is still installed is that program's loss.
    /// </summary>
    private static IEnumerable<RepairFinding> DeadServiceFindings(IInstallSystem system, IReadOnlyList<ServiceProgram> dead, IReadOnlyList<UninstallEntry> entries, HashSet<string> coming)
    {
        if (dead.Count == 0 || system.InstallerBusy()) yield break;
        var homes = entries.Where(x => !x.IsUpdate).Select(x => HomeOf(system, x)).Where(x => x.Length > 0 && system.FolderExists(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var service in dead)
        {
            if (coming.Contains(service.Program) || homes.Any(x => ShortcutPlaces.Under(service.Program, x))) continue;
            var key = ServicesKey + service.Name;
            yield return new($"service:{service.Name}", RepairKind.DeadService, service.Title,
                $"This Windows service runs {Path.GetFileName(service.Program)}, which is gone, and no installed program owns it any more, so Windows fails each time it tries to start it. TidyWindow removes the service's registration and keeps a copy for Undo.",
                key, RepairLevel.Review, [key]);
        }
    }

    /// <summary>The services Windows would try to run whose program is certainly gone. Windows' own are never judged: features that are turned off leave some without a file.</summary>
    private static IReadOnlyList<ServiceProgram> DeadServices(IInstallSystem system) =>
        [.. system.ServicePrograms().Where(x => !x.Disabled && !x.Program.Contains(@":\Windows\", StringComparison.OrdinalIgnoreCase) && system.DriveAvailable(x.Program) && system.FileGone(x.Program))];

    /// <summary>The folder a program lives in: the one its list entry names, or the one its uninstaller is in when it names none.</summary>
    internal static string HomeOf(IInstallSystem system, UninstallEntry entry)
    {
        var folder = system.Expand(entry.InstallLocation.Trim().Trim('"')).TrimEnd('\\', '/');
        if (folder.Length > 0 || ProductCode(entry) is not null) return folder;
        var uninstaller = Candidates(string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString).Select(x => system.Expand(x.Trim().Trim('"')))
            .FirstOrDefault(x => x.Length > 3 && x[1] == ':' && UninstallerLike().IsMatch(Path.GetFileName(x)) && !Array.Exists(NotAProgram, y => x.Contains(y, StringComparison.OrdinalIgnoreCase)));
        return uninstaller is not null && Path.GetDirectoryName(uninstaller) is { } home && IsSpecificFolder(home) ? home : "";
    }

    // ---- Store-style apps ----

    private static IEnumerable<RepairFinding> StoreAppFindings(IInstallSystem system) =>
        system.BrokenStoreApps().Select(app => new RepairFinding($"store:{app.Family}", RepairKind.DamagedProgram, app.Title,
            $"{Tell(new(app.Missing, app.Damaged))} in this Microsoft Store-style app, so it can fail to open. Windows still counts it as fine, and installing it again changes nothing by itself. TidyWindow tells Windows the app is damaged and then has WinGet install it again, when downloading is allowed. Your data in the app stays.",
            app.Missing.Concat(app.Damaged).First(), RepairLevel.Review, [], Alive: true, Missing: app.Missing, Damaged: app.Damaged, Store: app));

    // ---- pip, which Python's setup makes on the PC instead of bringing it as files ----

    /// <summary>
    /// Pythons installed with pip that have lost it or part of it. No installer holds pip's files, so repairing Python does not bring them back, but every Python carries a copy to make it from.
    /// Only a Python whose own setup was told to include pip is judged: that choice is a product of its own in Windows Installer's list.
    /// </summary>
    private static IEnumerable<RepairFinding> BrokenPips(IInstallSystem system, IReadOnlyList<MsiProduct> products)
    {
        var wanted = products.Where(x => x.Name.Contains(" pip Bootstrap", StringComparison.OrdinalIgnoreCase)).ToList();
        if (wanted.Count == 0 || system.InstallerBusy()) yield break;
        foreach (var pip in system.PythonPips())
        {
            if (pip.Lost.Count == 0 || !wanted.Any(x => x.Name.StartsWith($"Python {pip.Version}.", StringComparison.OrdinalIgnoreCase) && (x.Context != "User") == pip.Machine && x.Name.Contains("(32-bit)", StringComparison.OrdinalIgnoreCase) == pip.Bits32)) continue;
            yield return new($"pip:{(pip.Machine ? "all" : "me")}:{pip.Id}", RepairKind.DamagedProgram, $"pip for Python {pip.Version}{(pip.Bits32 ? " (32-bit)" : "")}",
                $"pip, the tool Python installs packages with, has lost {(pip.Lost.Count == 1 ? "a file" : $"{pip.Lost.Count} files")} ({Names(pip.Lost)}), so it does not work. TidyWindow puts it back from the copy this Python carries, without downloading anything. Packages you installed with it stay as they are.",
                pip.Lost[0], RepairLevel.Review, [], Alive: true, Missing: pip.Lost, Pip: pip);
        }
    }
}
