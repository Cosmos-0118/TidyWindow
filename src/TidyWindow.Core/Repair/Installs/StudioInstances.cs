using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What Visual Studio's installer has saved about the instances it has set up: the folder each one lives in, and the id (the folder name under <c>_Instances</c>) it goes by.</summary>
public sealed class StudioInstances
{
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder unparsed = new();

    /// <summary>Records instances by their id and folder. A convenience for callers that already know them.</summary>
    public static StudioInstances Of(IEnumerable<(string Id, string Path)> instances)
    {
        var records = new StudioInstances();
        foreach (var (id, path) in instances)
        {
            records.AddInstance(id);
            records.AddPath(path, id);
        }
        return records;
    }

    /// <summary>One instance's saved state. <paramref name="instanceId"/> is the name of the folder the file was in, when it is known.</summary>
    public void Add(string json, string? instanceId = null)
    {
        var before = paths.Count;
        if (!string.IsNullOrWhiteSpace(instanceId)) ids.Add(instanceId.Trim());
        try { using var document = JsonDocument.Parse(json); Collect(document.RootElement, instanceId); }
        catch (JsonException) { }
        // A file that is not the expected JSON is searched as plain text instead.
        if (paths.Count == before) unparsed.AppendLine(json);
    }

    /// <summary>An instance the installer keeps a folder for, whether or not its state could be read.</summary>
    public void AddInstance(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
    }

    private void Collect(JsonElement element, string? owner)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String && property.Name.Equals("installationPath", StringComparison.OrdinalIgnoreCase)) AddPath(property.Value.GetString(), owner);
                    else Collect(property.Value, owner);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Collect(item, owner);
                break;
        }
    }

    private void AddPath(string? path, string? owner)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            paths.Add(full);
            if (!string.IsNullOrWhiteSpace(owner)) owners.TryAdd(full, owner.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    /// <summary>Whether any instance record names this folder.</summary>
    public bool Names(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (paths.Contains(full)) return true;
        var text = unparsed.ToString();
        return text.Contains(full, StringComparison.OrdinalIgnoreCase) || text.Contains(full.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the installer keeps an instance under this id (the 8-character folder name, such as 54c2c78c).</summary>
    public bool HasInstance(string id) => !string.IsNullOrWhiteSpace(id) && ids.Contains(id.Trim());

    /// <summary>The id of the instance recorded at this folder; null when no record says (or the record's folder did not name its instance).</summary>
    public string? OwnerOf(string folder)
    {
        try { return owners.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), out var id) ? id : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}

/// <summary>Reading the commands Visual Studio's installer puts in Windows' list of programs.</summary>
public static partial class VisualStudioEntries
{
    /// <summary>
    /// The folder a Visual Studio list entry's uninstall command is aimed at (<c>--installPath</c>), only when the command runs the shared Visual Studio Installer's
    /// <c>setup.exe</c> (...\Microsoft Visual Studio\Installer\setup.exe). Null for any other command.
    /// </summary>
    public static string? InstallPath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || InstallerSetup().Match(command) is not { Success: true } program) return null;
        var rest = command[(program.Index + program.Length)..];
        if (InstallPathArgument().Match(rest) is not { Success: true } argument) return null;
        var value = (argument.Groups[1].Success ? argument.Groups[1].Value : argument.Groups[2].Value).Trim().Trim('"');
        return value.Length > 0 ? value : null;
    }

    /// <summary>The folder the entry's uninstall command (or, failing that, its quiet one) is aimed at.</summary>
    public static string? InstallPath(UninstallEntry entry) => InstallPath(entry.UninstallString) ?? InstallPath(entry.QuietUninstallString);

    /// <summary>Whether a name is one of Visual Studio's instance ids: eight hexadecimal characters (0dbc7732).</summary>
    public static bool IsInstanceId(string name) => InstanceId().IsMatch(name);

    [GeneratedRegex(@"^\s*""?[^""]*\\Microsoft Visual Studio\\Installer\\setup\.exe""?(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerSetup();

    [GeneratedRegex(@"(?:^|\s)--installPath(?:\s+|=)(?:""([^""]*)""|(.+?)(?=\s+--|\s*$))", RegexOptions.IgnoreCase)]
    private static partial Regex InstallPathArgument();

    [GeneratedRegex("^[0-9A-Fa-f]{8}$")]
    private static partial Regex InstanceId();
}
