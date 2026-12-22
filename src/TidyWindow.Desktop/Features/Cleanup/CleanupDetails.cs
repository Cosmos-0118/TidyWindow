using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The colour family a piece of text or a tile belongs to. The view picks the matching {ThemeResource} brush, so every theme (including High Contrast) follows.</summary>
public enum CleanupTone { Primary, Good, Warn, Info, Violet, Muted }

/// <summary>One line of the "At a glance" list in a cleanup item's details: a vector icon, a short title and a sentence.</summary>
public sealed record CleanupFact(string Icon, string Title, string Text, CleanupTone Tone)
{
    public Visibility GoodVisibility => Tone == CleanupTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => Tone == CleanupTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => Tone is not (CleanupTone.Good or CleanupTone.Warn) ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>What the details popup of a cleanup item says, worked out from the rule and what the scan found so tests can check it without a window.</summary>
public static class CleanupDetails
{
    public static IReadOnlyList<CleanupFact> Facts(CleanupFinding finding)
    {
        var rule = finding.Rule;
        var facts = new List<CleanupFact>();
        facts.Add(rule.Level == CleanupLevel.Recommended
            ? new("ShieldCheck", L.Get("common.safe"), L.Get("cleanup.plain_caches_and_temporary_files_that"), CleanupTone.Good)
            : new("Eye", L.Get("cleanup.review_first"), L.Get("cleanup.look_at_what_it_is_before_you_tick_it_it"), CleanupTone.Warn));
        if (rule.Quarantine)
            facts.Add(new("Cleanup", L.Get("cleanup.undoable"), L.Get("cleanup.files_are_held_for_14_days_so_you_can_put"), CleanupTone.Muted));
        if (rule.RemoveRoot)
            facts.Add(new("Package", L.Get("cleanup.made_again_by_your_next_build"), L.Get("cleanup.only_build_output_that_was_proven"), CleanupTone.Muted));
        if (rule.IsSystemAction)
            facts.Add(new("Shield", L.Get("cleanup.done_by_windows"), AdminPrompts.WillAsk ? L.Get("cleanup.windows_own_tools_do_this_clean_ticking") : L.Get("cleanup.windows_own_tools_do_this_clean"), CleanupTone.Muted));
        else if (finding.NeedsAdmin)
            facts.Add(new("Shield", L.Get("cleanup.needs_administrator_permission"), AdminPrompts.WillAsk ? L.Get("cleanup.some_of_these_files_belong_to_windows") : L.Get("cleanup.some_of_these_files_belong_to_windows_2"), CleanupTone.Muted));
        if (rule.MinAgeDays > 0)
            facts.Add(new("Clock", L.Get("cleanup.recent_files_are_kept"), L.Format("cleanup.anything_changed_in_the_last_is_left", ("days", Days(rule.MinAgeDays))), CleanupTone.Muted));
        if (rule.Masks is { Length: > 0 } masks)
            facts.Add(new("List", L.Get("cleanup.only_some_files"), L.Format("cleanup.only_files_matching_are_removed", ("value", string.Join(", ", masks))), CleanupTone.Muted));
        if (rule.Processes.Length > 0)
        {
            var apps = rule.Processes.Length == 1 ? rule.Processes[0] : string.Join(", ", rule.Processes[..^1]) + L.Get("cleanup.or") + rule.Processes[^1];
            facts.Add(finding.AppRunning
                ? new("Lock", L.Get("cleanup.app_open"), L.Get("cleanup.an_app_that_uses_these_files_is_open_now"), CleanupTone.Warn)
                : new("Lock", L.Get("cleanup.files_in_use_are_skipped"), L.Format("cleanup.if_is_running_the_files_it_is_using_are", ("apps", apps)), CleanupTone.Muted));
        }
        if (finding.Unmeasured)
            facts.Add(new("Info", L.Get("cleanup.size_shown_after_cleaning"), L.Get("cleanup.windows_can_only_tell_how_much_this_frees"), CleanupTone.Muted));
        if (finding.Unreadable > 0)
            facts.Add(new("Info", L.Get("cleanup.some_files_could_not_be_read"), L.Plural("cleanup.files_could_not_be_read_so_the_size_shown", finding.Unreadable, ("count", finding.Unreadable.ToString("N0", L.Culture))), CleanupTone.Muted));
        return facts;
    }

    private static string Days(int days) => days == 1 ? L.Get("cleanup.day") : days == 7 ? L.Get("cleanup.week") : L.Plural("cleanup.days", days);
}
