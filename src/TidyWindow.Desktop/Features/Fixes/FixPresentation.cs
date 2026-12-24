using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>Which fixes the page lists: all of them, only the ones without a trade-off, or only the ones that ask first.</summary>
public enum FixFilter { All, Safe, Careful }
/// <summary>The pages of a fix's popup. Home is where it opens; the others are one click away and come back to it.</summary>
public enum FixPage { Home, How, Changes, Commands, Run }

/// <summary>Computed dimensions for the details popup so it scales comfortably with the window and never overflows.</summary>
public readonly record struct FixDialogSize(double MaxWidth, double ContentWidth, double MaxHeight, double BodyHeight);
/// <summary>One step a fix will take, with the exact command beside its plain-English title.</summary>
public sealed class FixStepView(int number, FixStep step, FixItem? item = null)
{
    public int Number { get; } = number;
    public string Title => item is null ? step.Title : step.DisplayTitle(item);
    public string Command { get; } = FixPlan.Describe(step);
    public override string ToString() => L.Format("fixes.step", ("number", Number), ("title", Title));
}

/// <summary>The short words and responsive metrics the Fixes page uses, worked out without a window so tests can verify them.</summary>
public static partial class FixText
{
    // Matches a sentence break (". " followed by an uppercase letter or opening quote); IPs like 1.1.1.1 and extensions like .bak have no space after the dot.
    [GeneratedRegex(@"\.\s+(?=[\p{Lu}“""])|[。！？]")]
    private static partial Regex SentenceBreak();

    /// <summary>First sentence only, keeping the UI crisp while full prose stays available on demand.</summary>
    public static string FirstSentence(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return "";
        var match = SentenceBreak().Match(trimmed);
        return match.Success ? trimmed[..(match.Index + 1)].Trim() : trimmed;
    }

    /// <summary>A text taken apart into its sentences.</summary>
    public static IReadOnlyList<string> Sentences(string text)
    {
        var found = new List<string>();
        var at = 0;
        foreach (Match match in SentenceBreak().Matches(text))
        {
            found.Add(text[at..(match.Index + 1)].Trim());
            at = match.Index + match.Length;
        }
        if (text[at..].Trim() is { Length: > 0 } rest) found.Add(rest);
        return found;
    }

    /// <summary>The size of a fix's popup: one calm column, the same width on every page. The body scrolls when the window is too low for it.</summary>
    public static (double Width, double Height, double Body) PopupSizeFor(double availableWidth, double availableHeight)
    {
        var width = Math.Clamp((availableWidth > 0 ? availableWidth : 1200) - 48, 340, 540);
        var height = Math.Clamp((availableHeight > 0 ? availableHeight : 800) - 64, 300, 760);
        return (width, height, Math.Max(150, height - 118));
    }

    /// <summary>A tight, scannable one-line summary for cards and dialog headers.</summary>
    public static string ShortSummary(string summary)
    {
        var first = FirstSentence(summary);
        if (first.Length <= 110) return first;
        // Drop long colon elaborations (e.g. ": often after a VPN...") when the opening clause already says what it is for.
        var colon = first.IndexOf(": ", StringComparison.Ordinal);
        if (colon >= 32) return first[..colon].TrimEnd(',', ';', '.') + ".";
        return first;
    }

    /// <summary>Computes a generous, well-proportioned dialog size that adapts to the current window / screen space.</summary>
    public static FixDialogSize DialogSizeFor(double availableWidth, double availableHeight)
    {
        var w = availableWidth > 0 ? availableWidth : 1200;
        var h = availableHeight > 0 ? availableHeight : 800;
        var maxW = Math.Clamp(Math.Round(w * 0.62), 540, 920);
        maxW = Math.Min(maxW, Math.Max(360, Math.Round(w - 64)));
        var contentW = Math.Max(300, maxW - 48);
        var maxH = Math.Clamp(Math.Round(h * 0.82), 420, 820);
        maxH = Math.Min(maxH, Math.Max(340, Math.Round(h - 64)));
        var bodyH = Math.Max(220, maxH - 210);
        return new FixDialogSize(maxW, contentW, maxH, bodyH);
    }
    public static string StepCount(int count) => L.Plural("fixes.steps", count, ("count", count.ToString("N0", L.Culture)));

    /// <summary>How a run ended, in the words the page uses.</summary>
    public static string OutcomeWords(string outcome) => outcome switch
    {
        nameof(ActionOutcome.Completed) => L.Get("fixes.finished"),
        nameof(ActionOutcome.RestartRequired) => L.Get("fixes.finished_restart_needed"),
        nameof(ActionOutcome.Unverified) => L.Get("fixes.finished_with_warnings"),
        _ => L.Get("fixes.did_not_finish")
    };

    public static bool WentWell(string outcome) => outcome is nameof(ActionOutcome.Completed) or nameof(ActionOutcome.RestartRequired);

    /// <summary>"Finished · 4 Nov": the outcome in a word and the day, for a card. The year is added only when it is not this one.</summary>
    public static string ShortLast(string outcome, DateTimeOffset when, DateTimeOffset now, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var word = outcome switch
        {
            nameof(ActionOutcome.Completed) => L.Get("fixes.finished"),
            nameof(ActionOutcome.RestartRequired) => L.Get("fixes.restart_needed"),
            nameof(ActionOutcome.Unverified) => L.Get("fixes.warnings"),
            _ => L.Get("fixes.didnt_finish")
        };
        var day = when.Date == now.Date ? L.Get("fixes.today") : when.Year == now.Year ? when.ToString("d MMM", culture) : when.ToString("d MMM yyyy", culture);
        return $"{word} · {day}";
    }

    /// <summary>The whole story of the last run for a tooltip: outcome, full time and the message it ended with.</summary>
    public static string LastTip(string outcome, DateTimeOffset when, string message, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var text = L.Format("fixes.last_run", ("outcome", OutcomeWords(outcome).ToLower(CultureInfo.CurrentCulture)), ("when", when.ToString("dddd d MMMM yyyy, h:mm tt", culture)));
        return message.Length > 0 ? $"{text}\n{message}" : text;
    }

    public static string FullTime(DateTimeOffset when, IFormatProvider? culture = null) => when.ToString("dddd d MMMM yyyy, h:mm tt", culture ?? CultureInfo.CurrentCulture);

    /// <summary>The steps that will run for these options, numbered the way the runner takes them.</summary>
    public static IReadOnlyList<FixStepView> BuildSteps(FixItem item, IEnumerable<string> options) =>
        FixPlan.Build(item, options).Select((step, i) => new FixStepView(i + 1, step, item)).ToList();

    /// <summary>Every step and its command, numbered, for pasting into a note or a support chat.</summary>
    public static string CopyAll(string name, IReadOnlyList<FixStepView> steps)
    {
        var text = new StringBuilder().Append(name).Append(" (").Append(StepCount(steps.Count)).Append(')').AppendLine();
        foreach (var step in steps) text.AppendLine().Append(step.Number).Append(". ").AppendLine(step.Title).Append("   ").AppendLine(step.Command);
        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    // Words that say something is wrong, which every fix is about: "internet problems" means "internet".
    private static readonly HashSet<string> SaysNothing = new(StringComparer.OrdinalIgnoreCase) { "problem", "problems", "issue", "issues", "trouble", "troubles", "help", "please", "my", "is", "are", "the", "a", "an", "not", "isn't", "isn’t", "doesn't", "doesn’t", "won't", "won’t", "does", "will", "working", "work", "works", "with", "fix" };

    /// <summary>The words of a search that tell one fix from another. A search made only of the other kind is kept as it is.</summary>
    public static string Meaning(string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var telling = words.Where(x => !SaysNothing.Contains(x.Trim(',', '.', '?', '!'))).ToList();
        return telling.Count == 0 ? query : string.Join(' ', telling);
    }

    /// <summary>
    /// The items a search is about, best first. One that only brushes the words, far behind the best answer, is left out: a page of fixes that have
    /// nothing to do with the problem hides the one that does.
    /// </summary>
    public static IReadOnlyList<T> Search<T>(IEnumerable<T> items, string query, Func<T, IReadOnlyList<SearchField>> fields)
    {
        var meaning = Meaning(query);
        var scored = items.Select(x => (Item: x, Score: SmartSearch.Score(meaning, fields(x)))).Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToList();
        return scored.Count == 0 ? [] : scored.Where(x => x.Score >= scored[0].Score * Close).Select(x => x.Item).ToList();
    }
    private const double Close = 0.55;

    public static bool Matches(FixItem item, FixFilter filter) => filter switch
    {
        FixFilter.Safe => item.Risk == FixRisk.Safe,
        FixFilter.Careful => item.Risk == FixRisk.Careful,
        _ => true
    };
}
