using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What a step is for: finding out what is wrong, repairing it, or proving that the repair worked. Checks and verifications only read.</summary>
public enum FixPhase { Repair, Check, Verify }

/// <summary>What a step has to say in one line a person can act on.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FixFindingKind>))]
public enum FixFindingKind
{
    /// <summary>Checked, and fine.</summary>
    Good,
    /// <summary>Something is wrong.</summary>
    Problem,
    /// <summary>Something unusual that may well be on purpose, such as a muted speaker. Said, but not an alarm.</summary>
    Maybe,
    /// <summary>Something this fix put right.</summary>
    Fixed,
    /// <summary>What is left for the person to do.</summary>
    Next
}

/// <param name="Options">The options of the fix that deal with this, so they can be ticked for the person. Null when it needs none.</param>
/// <param name="Past">Something that happened before, such as crashes in a log. It stays true after a repair, so a verification does not take it back.</param>
public sealed record FixFinding(FixFindingKind Kind, string Text, string[]? Options = null, bool Past = false);

/// <summary>
/// Findings in a script's output. A line such as <c>::problem:: Windows Audio is not running.</c> is a finding; one that names options,
/// <c>::problem[enable]:: Windows Audio is turned off.</c>, says which of the fix's options deal with it. The runner shows them as plain
/// sentences and ends the fix with them.
/// </summary>
public static partial class FixReport
{
    [GeneratedRegex(@"^::(good|problem|maybe|past|fixed|next)(?:\[([a-z0-9,\- ]*)\])?::\s*(.+?)\s*$")]
    private static partial Regex Marker();

    // "3 time(s)", "1 network folder connection(s) are": a script writes both, and the count decides which one is said.
    [GeneratedRegex(@"\b(?<count>\d+)(?<between>(?: [^\s().]+){0,4}) (?<word>\w+)\(s\)(?<are> are\b)?")]
    private static partial Regex Counted();

    private static string Count(string text) => Counted().Replace(text, x =>
    {
        var one = x.Groups["count"].Value == "1";
        return $"{x.Groups["count"].Value}{x.Groups["between"].Value} {x.Groups["word"].Value}{(one ? "" : "s")}{(x.Groups["are"].Success ? one ? " is" : " are" : "")}";
    });

    public static FixFinding? Parse(string line)
    {
        if (!line.StartsWith("::", StringComparison.Ordinal) || Marker().Match(line.TrimEnd()) is not { Success: true } match) return null;
        var kind = match.Groups[1].Value switch
        {
            "good" => FixFindingKind.Good,
            "problem" => FixFindingKind.Problem,
            "maybe" or "past" => FixFindingKind.Maybe,
            "fixed" => FixFindingKind.Fixed,
            _ => FixFindingKind.Next
        };
        var options = match.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new(kind, Count(match.Groups[3].Value), options.Length == 0 ? null : options, match.Groups[1].Value == "past");
    }

    /// <summary>A finding as the live output shows it.</summary>
    public static CommandOutput Show(FixFinding finding) => finding.Kind switch
    {
        FixFindingKind.Good => new($"OK: {finding.Text}\n"),
        FixFindingKind.Problem => new($"Problem: {finding.Text}\n", CommandOutputKind.Warning),
        FixFindingKind.Maybe => new($"Worth a look: {finding.Text}\n", CommandOutputKind.Notice),
        FixFindingKind.Fixed => new($"Fixed: {finding.Text}\n", CommandOutputKind.Success),
        _ => new($"Next: {finding.Text}\n", CommandOutputKind.Notice)
    };

    /// <summary>What one step that ran had to say. Order is its place in the run.</summary>
    /// <param name="Wrong">A check or verification that found a problem.</param>
    /// <param name="Told">Whether it could tell at all; one that broke half way settles nothing.</param>
    public sealed record Reading(int Order, FixPhase Phase, bool Wrong, bool Told, IReadOnlyList<FixFinding> Findings);

    /// <summary>
    /// Whether a later verification has taken a reading's place. Verifications look again at what the checks found, so what a check said is then what
    /// was wrong, not what is; and an earlier verification is out of date once another repair has run after it and been verified in turn.
    /// </summary>
    private static bool IsOutdated(Reading reading, IReadOnlyList<Reading> all) =>
        all.Any(verify => verify.Phase == FixPhase.Verify && verify.Told && verify.Order > reading.Order
            && (reading.Phase != FixPhase.Verify || all.Any(repair => repair.Phase == FixPhase.Repair && repair.Order > reading.Order && repair.Order < verify.Order)));

    /// <summary>What a finished fix has to say, the most important first, and how many things are still wrong.</summary>
    public static (IReadOnlyList<FixFinding> Findings, int Wrong) Final(IReadOnlyList<Reading> all)
    {
        var list = new List<FixFinding>();
        var silent = 0;
        foreach (var reading in all)
        {
            var outdated = IsOutdated(reading, all);
            foreach (var finding in reading.Findings)
            {
                // What a repair left for the person to do still stands after a verification; what a check said about the state before it does not.
                var stands = finding.Past || finding.Kind == FixFindingKind.Fixed || reading.Phase == FixPhase.Repair && finding.Kind is (FixFindingKind.Next or FixFindingKind.Maybe);
                if (outdated && !stands) continue;
                if (!list.Any(x => x.Kind == finding.Kind && x.Text.Equals(finding.Text, StringComparison.OrdinalIgnoreCase))) list.Add(finding);
            }
            if (!outdated && reading.Wrong && !reading.Findings.Any(x => x.Kind == FixFindingKind.Problem)) silent++;
        }
        return (list.OrderBy(x => Rank(x.Kind)).ToList(), list.Count(x => x.Kind == FixFindingKind.Problem) + silent);
    }

    private static int Rank(FixFindingKind kind) => kind switch { FixFindingKind.Problem => 0, FixFindingKind.Next => 1, FixFindingKind.Fixed => 2, FixFindingKind.Maybe => 3, _ => 4 };

    /// <summary>The findings as text for the top of a fix's record; empty when there are none.</summary>
    public static string Text(IReadOnlyList<FixFinding> findings, bool verified)
    {
        var text = new StringBuilder();
        void Part(string title, FixFindingKind kind)
        {
            var lines = findings.Where(x => x.Kind == kind).ToList();
            if (lines.Count == 0) return;
            text.Append(title).Append('\n');
            foreach (var line in lines) text.Append("  • ").Append(line.Text).Append('\n');
        }
        Part(verified ? "Still wrong" : "What is wrong", FixFindingKind.Problem);
        Part("What to do next", FixFindingKind.Next);
        Part("Fixed", FixFindingKind.Fixed);
        Part("Worth a look", FixFindingKind.Maybe);
        Part("Checked and fine", FixFindingKind.Good);
        return text.ToString();
    }
}
