using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>An app's own updater, run directly with the switches that make it quiet.</summary>
/// <param name="Engine">Who updates it, in words a person can read ("the Visual Studio Installer").</param>
/// <param name="Background">The updater hands the work to a background service and returns at once, so a version that has not changed yet is not a failure.</param>
public sealed record NativeUpdatePlan(string Engine, string FileName, IReadOnlyList<string> Arguments, bool Elevate, bool Background);

/// <summary>
/// Tier 1 of an update: some apps are kept current by their own engine, and WinGet fights it (Visual Studio, Microsoft 365) or cannot do it at all (Edge and Chrome update
/// themselves). Where such an engine is installed in a place only administrators can change, it is run directly. Nothing is guessed: no engine, no match, or a program in a
/// folder anyone could write to, and the caller goes on with WinGet.
/// </summary>
public sealed partial class NativeUpdate(ICommandRunner runner, IUninstallHost host)
{
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string CommonProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    public Func<string, bool> FolderExists { get; init; } = Directory.Exists;
    /// <summary>Why a program must not run with administrator rights, or null when it may (<see cref="ElevatedProgram.ProtectedPathProblem"/>). Replaceable in tests.</summary>
    public Func<string, string?> ProtectedProblem { get; init; } = ElevatedProgram.ProtectedPathProblem;

    private sealed record Omaha(string Id, string Name, string Folder, string File);
    private static readonly Omaha[] Browsers =
    [
        new("Microsoft.Edge", "Microsoft Edge", @"Microsoft\EdgeUpdate", "MicrosoftEdgeUpdate.exe"),
        new("Google.Chrome", "Google Chrome", @"Google\Update", "GoogleUpdate.exe"),
        new("Brave.Brave", "Brave", @"BraveSoftware\Update", "BraveUpdate.exe")
    ];

    [GeneratedRegex(@"^Microsoft\.VisualStudio\.(?:(\d{4})\.)?(Community|Professional|Enterprise|BuildTools)(\.Preview)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudioId();

    /// <summary>Whether TidyWindow knows an updater of the app's own for this package id. It does not say the updater is installed.</summary>
    public static bool Handles(string id) =>
        VisualStudioId().IsMatch(id) || id.Equals("Microsoft.Office", StringComparison.OrdinalIgnoreCase) || Browsers.Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The updater to run for <paramref name="app"/> and, when the app has one that could not be used, the reason (so the trail can say why WinGet was used).</summary>
    public async Task<(NativeUpdatePlan? Plan, string? Note)> PlanAsync(ManagedPackage app, bool interactive, CancellationToken token)
    {
        if (app.Manager != ManagerKind.Winget || app.Origin != AppOrigin.Package || !Handles(app.Id)) return (null, null);
        if (VisualStudioId().Match(app.Id) is { Success: true } vs) return await VisualStudioAsync(vs, interactive, token).ConfigureAwait(false);
        if (app.Id.Equals("Microsoft.Office", StringComparison.OrdinalIgnoreCase))
        {
            var client = Path.Combine(CommonProgramFiles, "Microsoft Shared", "ClickToRun", "OfficeC2RClient.exe");
            if (!FileExists(client)) return (null, "Microsoft 365’s own updater (OfficeC2RClient) was not found, so TidyWindow used WinGet.");
            if (Refused(client, "Microsoft 365’s updater") is { } refused) return (null, refused);
            return (new("Microsoft 365’s own updater", client, ["/update", "user", $"displaylevel={(interactive ? "true" : "false")}", "forceappshutdown=false"], false, Background: true), null);
        }
        var browser = Browsers.Single(x => x.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase));
        var updater = Path.Combine(ProgramFilesX86, browser.Folder, browser.File);
        if (!FileExists(updater)) return (null, $"{browser.Name}’s own updater was not found, so TidyWindow used WinGet.");
        if (Refused(updater, $"{browser.Name}’s updater") is { } blocked) return (null, blocked);
        return (new($"{browser.Name}’s own updater", updater, ["/ua", "/installsource", "scheduler"], false, Background: true), null);
    }

    private string? Refused(string file, string what) =>
        ProtectedProblem(file) is { } problem ? $"TidyWindow did not run {what} ({file}): {problem} It used WinGet instead." : null;

    private async Task<(NativeUpdatePlan?, string?)> VisualStudioAsync(Match id, bool interactive, CancellationToken token)
    {
        var installer = Path.Combine(ProgramFilesX86, "Microsoft Visual Studio", "Installer");
        var vswhere = Path.Combine(installer, "vswhere.exe");
        var setup = Path.Combine(installer, "setup.exe");
        if (!FileExists(vswhere) || !FileExists(setup)) return (null, "The Visual Studio Installer (vswhere.exe and setup.exe) was not found, so TidyWindow used WinGet.");
        if (Refused(vswhere, "vswhere") is { } a) return (null, a);
        if (Refused(setup, "the Visual Studio Installer") is { } b) return (null, b);

        var preview = id.Groups[3].Success;
        string[] arguments = preview ? ["-products", "*", "-prerelease", "-format", "json", "-utf8"] : ["-products", "*", "-format", "json", "-utf8"];
        var run = await runner.RunAsync(new CommandSpec(vswhere, arguments, TimeSpan.FromSeconds(30)), token).ConfigureAwait(false);
        if (run.ExitCode != 0) return (null, "vswhere could not list the Visual Studio installations, so TidyWindow used WinGet.");
        var edition = id.Groups[2].Value;
        var year = id.Groups[1].Success ? id.Groups[1].Value : null;
        var found = Instances(run.Output).Where(x => x.Product.Equals("Microsoft.VisualStudio.Product." + edition, StringComparison.OrdinalIgnoreCase) && x.Prerelease == preview).ToList();
        if (year is not null) found = found.Where(x => x.Line == year || x.Name.Contains(year, StringComparison.Ordinal)).ToList();
        // Which of several installations to update is not a guess to make.
        if (found.Count != 1) return (null, found.Count == 0 ? "No matching Visual Studio installation was listed, so TidyWindow used WinGet." : "More than one matching Visual Studio installation is installed, so TidyWindow used WinGet.");
        var path = found[0].Path;
        if (!Path.IsPathFullyQualified(path) || path.Contains('"') || path.StartsWith(@"\\", StringComparison.Ordinal) || !FolderExists(path))
            return (null, "Visual Studio’s install folder could not be confirmed, so TidyWindow used WinGet.");
        string[] update = ["update", "--installPath", path, .. (interactive ? Array.Empty<string>() : new[] { "--passive" }), "--norestart", "--wait"];
        return (new NativeUpdatePlan("the Visual Studio Installer", setup, update, Elevate: !host.IsAdministrator, Background: false), null);
    }

    private sealed record Instance(string Product, string Path, string Name, string? Line, bool Prerelease);

    private static List<Instance> Instances(string output)
    {
        var result = new List<Instance>();
        try
        {
            var start = output.IndexOf('[');
            if (start < 0) return result;
            using var document = JsonDocument.Parse(output[start..]);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var row in document.RootElement.EnumerateArray())
            {
                string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var product = Text(row, "productId"); var path = Text(row, "installationPath");
                if (product is null || path is null) continue;
                var line = row.TryGetProperty("catalog", out var catalog) ? Text(catalog, "productLineVersion") : null;
                var pre = row.TryGetProperty("isPrerelease", out var p) && p.ValueKind == JsonValueKind.True;
                result.Add(new(product, path, Text(row, "displayName") ?? "", line, pre));
            }
        }
        catch (JsonException) { }
        return result;
    }
}
