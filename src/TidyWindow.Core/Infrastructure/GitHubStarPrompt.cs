using System.Globalization;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>When the GitHub star request may appear: only for someone who has really used TidyWindow, only a couple of times, and never once it has been answered.</summary>
public static class GitHubStarPromptPolicy
{
    public const int MinSessions = 3;
    public const int MinActiveDays = 2;
    public const int MinSuccessfulActions = 3;
    public const int MaxIgnoredImpressions = 2;
    public static readonly TimeSpan RepeatCooldown = TimeSpan.FromDays(7);
}

/// <summary>
/// What is remembered about how much the person has used TidyWindow and what became of the star request. Each change returns a new state, so the
/// rules stay plain and testable; <see cref="GitHubStarPromptStore"/> keeps it on disk.
/// </summary>
/// <param name="LastSeenDate">The local date of the last session, as yyyy-MM-dd.</param>
/// <param name="IgnoredImpressions">How many times the request was shown. A request that is answered ends it, so these are the ones that were not.</param>
public sealed record GitHubStarPromptState(
    int Sessions = 0,
    int ActiveDays = 0,
    string? LastSeenDate = null,
    int SuccessfulActions = 0,
    bool Dismissed = false,
    bool Starred = false,
    int IgnoredImpressions = 0,
    DateTimeOffset? LastPromptedUtc = null)
{
    /// <summary>A session began on <paramref name="today"/> (the local date). A new date is also a new day of use.</summary>
    public GitHubStarPromptState RecordSession(DateOnly today)
    {
        var date = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var newDay = LastSeenDate != date;
        return this with { Sessions = Sessions + 1, ActiveDays = newDay ? ActiveDays + 1 : ActiveDays, LastSeenDate = date };
    }

    /// <summary>Something the person asked for worked. Not counted once the request is answered.</summary>
    public GitHubStarPromptState RecordSuccess() => Dismissed || Starred ? this : this with { SuccessfulActions = SuccessfulActions + 1 };

    public bool IsEligible(DateTimeOffset nowUtc) =>
        !Dismissed && !Starred
        && IgnoredImpressions < GitHubStarPromptPolicy.MaxIgnoredImpressions
        && (LastPromptedUtc is not { } last || nowUtc - last >= GitHubStarPromptPolicy.RepeatCooldown)
        && Sessions >= GitHubStarPromptPolicy.MinSessions
        && ActiveDays >= GitHubStarPromptPolicy.MinActiveDays
        && SuccessfulActions >= GitHubStarPromptPolicy.MinSuccessfulActions;

    public GitHubStarPromptState RecordImpression(DateTimeOffset nowUtc) => this with { IgnoredImpressions = IgnoredImpressions + 1, LastPromptedUtc = nowUtc };
    public GitHubStarPromptState MarkDismissed() => this with { Dismissed = true };
    public GitHubStarPromptState MarkStarred() => this with { Starred = true, Dismissed = true };
}

/// <summary>The star request's state, kept on disk.</summary>
public sealed class GitHubStarPromptStore(string? path = null)
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "github-star-prompt.json");
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    private readonly string path = path ?? DefaultPath;

    /// <summary>
    /// The saved state; a fresh one when nothing was saved yet. Null when a file is there but cannot be read: asking would risk nagging someone whose
    /// answer was lost, so the request stays away until the file is readable again.
    /// </summary>
    public GitHubStarPromptState? Load()
    {
        try
        {
            if (!File.Exists(path)) return new GitHubStarPromptState();
            return JsonSerializer.Deserialize<GitHubStarPromptState>(File.ReadAllText(path), Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException) { return null; }
    }

    /// <summary>Saves the state in one step, so a crash never leaves half a file. False when the disk would not take it.</summary>
    public bool Save(GitHubStarPromptState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, Options));
            File.Move(temporary, path, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
