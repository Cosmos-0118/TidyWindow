using System.Text.Json;
using System.Text.Json.Serialization;

namespace TidyWindow.Next.Core;

/// <summary>
/// A person's own rules (<c>locked-off.json</c>) and what was done about them (<c>guard-status.json</c>), in their profile. Written the way
/// <see cref="StartupHistory"/> is, to a temporary file that is then moved over the real one, so the watcher and the app never read half a file.
/// The watcher and the app both write the status file, and each reads it fresh, so a Resume from the app is seen by the watcher's next look.
/// </summary>
public sealed class FileStartupLockStore(string folder) : IStartupLockStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly object gate = new();

    public string RulesFile => Path.Combine(folder, "locked-off.json");
    public string StatusFile => Path.Combine(folder, "guard-status.json");

    public IReadOnlyList<StartupLockRule> Rules() { lock (gate) return Load<StartupLockRule>(RulesFile); }

    public void Save(StartupLockRule rule)
    {
        lock (gate)
        {
            var list = Load<StartupLockRule>(RulesFile).Where(x => !string.Equals(x.Id, rule.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(rule);
            Write(RulesFile, list);
        }
    }

    public bool Remove(string id)
    {
        lock (gate)
        {
            var list = Load<StartupLockRule>(RulesFile);
            if (list.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) == 0) return false;
            Write(RulesFile, list);
            // What was done about a rule goes with it, so a new rule for the same item starts from nothing.
            var statuses = Load<StartupLockStatus>(StatusFile);
            if (statuses.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) > 0) Write(StatusFile, statuses);
            return true;
        }
    }

    public IReadOnlyDictionary<string, StartupLockStatus> Statuses()
    {
        lock (gate) return Load<StartupLockStatus>(StatusFile).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
    }

    public void SaveStatuses(IReadOnlyCollection<StartupLockStatus> statuses) { lock (gate) Write(StatusFile, [.. statuses]); }

    private static List<T> Load<T>(string file)
    {
        try { return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(file), Json) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private void Write<T>(string file, List<T> list)
    {
        Directory.CreateDirectory(folder);
        // A name of its own, so two writers never share a temporary file.
        var temp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list, Json));
        File.Move(temp, file, overwrite: true);
    }
}

/// <summary>
/// The machine-wide rules, in <see cref="ProtectedStore"/> (administrators write, everyone reads) and what the SYSTEM sweep did about them in a second one,
/// so that the person's own watcher and the Startup page can read both without being able to change either.
/// </summary>
public sealed class ProtectedStartupLockStore(ProtectedStore rules, ProtectedStore status) : IStartupLockStore
{
    public const string RulesArea = "startup-lock", StatusArea = "startup-lock-status";

    public static ProtectedStartupLockStore ForThisPc() => new(new ProtectedStore(RulesArea), new ProtectedStore(StatusArea));

    public IReadOnlyList<StartupLockRule> Rules() => rules.LoadAll<StartupLockRule>();

    public void Save(StartupLockRule rule) => rules.Save(rule.Id, rule);

    public bool Remove(string id)
    {
        var removed = rules.Delete(id);
        status.Delete(id);
        return removed;
    }

    public IReadOnlyDictionary<string, StartupLockStatus> Statuses() =>
        status.LoadAll<StartupLockStatus>().GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

    public void SaveStatuses(IReadOnlyCollection<StartupLockStatus> statuses)
    {
        var keep = statuses.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in status.LoadAll<StartupLockStatus>()) if (!keep.Contains(old.Id)) status.Delete(old.Id);
        foreach (var item in statuses) status.Save(item.Id, item);
    }
}
