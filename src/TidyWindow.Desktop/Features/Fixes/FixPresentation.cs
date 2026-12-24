using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>Which fixes the page lists: all of them, only the ones without a trade-off, or only the ones that ask first.</summary>
public enum FixFilter { All, Safe, Careful }
public enum FixLayoutMode { Cards, List }
public enum FixDialogTab { Overview, Commands, Output }

/// <summary>Computed dimensions for the details popup so it scales comfortably with the window and never overflows.</summary>
public readonly record struct FixDialogSize(double MaxWidth, double ContentWidth, double MaxHeight, double BodyHeight);
/// <summary>One step a fix will take, with the exact command beside its plain-English title.</summary>
public sealed class FixStepView : ObservableState
{
    /// <summary>Commands longer than this start folded to a few lines; Copy still copies all of it.</summary>
    public const int LongCommand = 220;
    private bool expanded;
    private bool copied;
    private readonly FixStep step;
    private readonly FixItem? item;

    public FixStepView(int number, FixStep step, FixItem? item = null)
    {
        Number = number;
        this.step = step;
        this.item = item;
        Command = FixPlan.Describe(step);
        // Every check may fail without stopping the fix, so marking them says nothing; on a repair it does.
        Optional = step.Optional && step.Phase == FixPhase.Repair;
        IfNeeded = step.If.Length > 0;
        Always = step.Always;
        Uninterruptible = step.Uninterruptible;
    }

    public int Number { get; }
    public string NumberText => Number.ToString(CultureInfo.CurrentCulture);
    public string Title => item is null ? step.Title : step.DisplayTitle(item);
    public string Command { get; }
    public bool Optional { get; }
    public bool Always { get; }
    /// <summary>A step that only runs when a check before it found something wrong.</summary>
    public bool IfNeeded { get; }
    public Visibility IfNeededVisibility => IfNeeded ? Visibility.Visible : Visibility.Collapsed;
    public bool Uninterruptible { get; }
    public Visibility OptionalVisibility => Optional ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AlwaysVisibility => Always ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninterruptibleVisibility => Uninterruptible ? Visibility.Visible : Visibility.Collapsed;

    public bool IsLong => Command.Length > LongCommand;
    public bool Expanded => expanded;
    /// <summary>0 means no limit, which is how a TextBlock reads it.</summary>
    public int CommandMaxLines => IsLong && !expanded ? 4 : 0;
    public Visibility ToggleVisibility => IsLong ? Visibility.Visible : Visibility.Collapsed;
    public string ToggleText => expanded ? L.Get("common.show_less") : L.Get("fixes.show_full_command");
    public void ToggleCommand() { expanded = !expanded; Changed(nameof(Expanded)); Changed(nameof(CommandMaxLines)); Changed(nameof(ToggleText)); }

    public string CopyGlyph => copied ? "" : "";
    public void SetCopied(bool value) { if (copied == value) return; copied = value; Changed(nameof(CopyGlyph)); }

    public string CopyName => L.Format("fixes.copy_the_command_for_step", ("number", Number), ("title", Title));
    public string ToggleName => L.Format("fixes.for_step", ("toggleText", ToggleText), ("number", Number));
    public override string ToString() => L.Format("fixes.step", ("number", Number), ("title", Title));
}

/// <summary>The short words and responsive metrics the Fixes page uses, worked out without a window so tests can verify them.</summary>
public static partial class FixText
{
    [GeneratedRegex(@"^(\d+)\s+to\s+(\d+)\s+minutes?$", RegexOptions.IgnoreCase)]
    private static partial Regex MinuteRange();
    [GeneratedRegex(@"^(?:about\s+)?(\d+)\s+seconds?$", RegexOptions.IgnoreCase)]
    private static partial Regex Seconds();
    [GeneratedRegex(@"^(?:about\s+)?(\d+)\s+minutes?$", RegexOptions.IgnoreCase)]
    private static partial Regex Minutes();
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
    /// <summary>A card-sized take on the catalog's duration, such as "Seconds", "~1 min" or "20–60 min". Empty when it has no short form.</summary>
    public static string ShortDuration(string duration, string? display = null)
    {
        // "A minute, then OneDrive syncs again": the time is the part before the comma; the rest stays in the tooltip.
        var head = duration.Split(',', 2)[0].Trim().TrimEnd('.');
        if (head.Length == 0) return "";
        if (MinuteRange().Match(head) is { Success: true } range) return L.Format("fixes.min", ("groups", range.Groups[1].Value), ("groups2", range.Groups[2].Value));
        if (Seconds().Match(head) is { Success: true } seconds) return L.Format("fixes.sec", ("groups", seconds.Groups[1].Value));
        if (Minutes().Match(head) is { Success: true } minutes) return L.Format("fixes.min_2", ("groups", minutes.Groups[1].Value));
        return head.ToLowerInvariant() switch
        {
            "a few seconds" or "seconds" => L.Get("fixes.seconds"),
            "about half a minute" or "half a minute" => L.Get("fixes.30_sec"),
            "under a minute" or "less than a minute" => L.Get("fixes.1_min"),
            "a minute" or "about a minute" => L.Get("fixes.1_min_2"),
            "a few minutes" => L.Get("fixes.few_min"),
            // No short form: the words as written, in the language on screen. The time is still worked out from the English.
            _ => head.Length <= 14 ? (display ?? duration).Split(',', 2)[0].Trim().TrimEnd('.') : ""
        };
    }

    public static string StepCount(int count) => L.Plural("fixes.steps", count, ("count", count.ToString("N0", L.Culture)));

    /// <summary>"2 options", or "1/2 options" once the ticks differ from what the fix starts with, so a customised fix shows at a glance.</summary>
    public static string OptionsBadge(IReadOnlyList<FixOption> options, IReadOnlyCollection<string> selected)
    {
        if (options.Count == 0) return "";
        var on = options.Count(x => selected.Contains(x.Id, StringComparer.OrdinalIgnoreCase));
        var customised = options.Any(x => x.Default != selected.Contains(x.Id, StringComparer.OrdinalIgnoreCase));
        var total = options.Count;
        return customised ? L.Plural("fixes.options_changed", total, ("on", on)) : L.Plural("fixes.options", total);
    }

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

    public static bool Matches(FixItem item, FixFilter filter) => filter switch
    {
        FixFilter.Safe => item.Risk == FixRisk.Safe,
        FixFilter.Careful => item.Risk == FixRisk.Careful,
        _ => true
    };
}
