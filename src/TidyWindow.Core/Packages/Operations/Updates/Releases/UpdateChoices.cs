using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What the person decided about one app's updates.</summary>
/// <param name="Name">The app's name without its version, so the choice still finds the app after an update gave it a new id.</param>
/// <param name="Ignored">No update is offered at all.</param>
/// <param name="Skipped">The one version that is not offered; a newer one is.</param>
/// <param name="Repository">The GitHub repository (<c>owner/repo</c>) the person said the app comes from.</param>
/// <param name="Approved">The <see cref="ReleaseSource.Key"/> the person trusts for an app that is not signed.</param>
public sealed record UpdateChoice(string Name, bool Ignored = false, string? Skipped = null, string? Repository = null, string? Approved = null)
{
    internal bool IsEmpty => !Ignored && Skipped is null && Repository is null && Approved is null;
}

/// <summary>
/// The person's own decisions about updates, kept on disk: apps to leave alone, versions to skip, where an app comes from and which unsigned sources they trust. A missing or damaged file is no decisions. Unlike
/// <see cref="SkippedUpdates"/>, which records what a package manager could not do, nothing is ever written here unless the person asked for it. With no path it lives in memory only.
/// </summary>
public sealed partial class UpdateChoices(string? path = null)
{
    internal sealed record Stored(Dictionary<string, UpdateChoice>? Apps);

    private readonly Lock gate = new();
    private Dictionary<string, UpdateChoice>? apps;

    [GeneratedRegex(@"[\s\-_]+(?:version\s+)?v?\d+(?:\.\d+)+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTail();

    /// <summary>The app's name without the version some installers put in it ("LucidFrame 2.3.0", "Vireo version 0.24.0").</summary>
    public static string PlainName(string name) => VersionTail().Replace(name.Trim(), "") is { Length: > 0 } plain ? plain : name.Trim();

    private Dictionary<string, UpdateChoice> Load() =>
        apps ??= DiskCache.Restore(DiskCache.Load<Stored>(path)?.Apps?.Where(x => x.Value?.Name is not null).ToDictionary(x => x.Key, x => x.Value));

    private static IEnumerable<string> Keys(ManagedPackage app) => [app.Key, .. (app.MergedIds ?? []).Select(id => $"{app.Manager}:{id}:{app.Global}")];

    private string? KeyOf(ManagedPackage app)
    {
        var stored = Load();
        if (stored.Count == 0) return null;
        if (Keys(app).FirstOrDefault(stored.ContainsKey) is { } exact) return exact;
        // The id changed (a new Windows Installer product code): the name finds it, only when it is that one app's.
        var prefix = app.Manager + ":"; var name = PlainName(app.Name);
        var named = stored.Where(x => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && x.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return named.Length == 1 ? named[0].Key : null;
    }

    public UpdateChoice? Find(ManagedPackage app) { lock (gate) return KeyOf(app) is { } key ? Load()[key] : null; }

    public void Change(ManagedPackage app, Func<UpdateChoice, UpdateChoice> change)
    {
        lock (gate)
        {
            var key = KeyOf(app); var stored = Load();
            var next = change(key is null ? new(PlainName(app.Name)) : stored[key]);
            if (key is not null) stored.Remove(key);
            if (!next.IsEmpty) stored[app.Key] = next with { Name = PlainName(app.Name) };
            DiskCache.Save(path, new Stored(stored));
        }
    }

    public bool IsApproved(ManagedPackage app, string sourceKey) => sourceKey.Equals(Find(app)?.Approved, StringComparison.Ordinal);

    /// <summary>The version a row offers now, whoever offers it; null when it offers none.</summary>
    public static string? Offered(ManagedPackage app) => app.Held ? null : app.AvailableVersion ?? (app.HasStoreUpdate ? app.StoreVersion : app.HasExternalUpdate ? app.ExternalVersion : null);

    /// <summary>The app with the person's decision applied: an update they turned off or skipped is not offered, and the note says so instead of nothing.</summary>
    public ManagedPackage Apply(ManagedPackage app)
    {
        if (app.Held || Find(app) is not { } choice) return app;
        if (choice.Ignored) return app.WithoutUpdates() with { Note = "You turned off updates for this app.", NoteKind = PackageNoteKind.UpdatesOff };
        return choice.Skipped is { } skipped && Offered(app) is { } offered && (skipped.Equals(offered, StringComparison.OrdinalIgnoreCase) || PackageVersionComparer.Same(skipped, offered))
            ? app.WithoutUpdates() with { Note = $"You skipped version {skipped}. A newer one will be offered.", NoteKind = PackageNoteKind.Skipped } : app;
    }

    public ManagedInventory Apply(ManagedInventory inventory)
    {
        lock (gate) if (Load().Count == 0) return inventory;
        return inventory with { Packages = [.. inventory.Packages.Select(Apply)] };
    }
}
