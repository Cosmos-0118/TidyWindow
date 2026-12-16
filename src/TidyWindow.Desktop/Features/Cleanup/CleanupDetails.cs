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
            ? new("ShieldCheck", "Safe", "Plain caches and temporary files that apps and Windows make again.", CleanupTone.Good)
            : new("Eye", "Review first", "Look at what it is before you tick it. It is never ticked for you.", CleanupTone.Warn));
        if (rule.Quarantine)
            facts.Add(new("Cleanup", "Undoable", "Files are held for 14 days, so you can put them back from this page.", CleanupTone.Muted));
        if (rule.RemoveRoot)
            facts.Add(new("Package", "Made again by your next build", "Only build output that was proven rebuildable is listed, and the folders go once they are empty. Source files, Git-tracked files and virtual environments are never touched.", CleanupTone.Muted));
        if (rule.IsSystemAction)
            facts.Add(new("Shield", "Done by Windows", AdminPrompts.WillAsk ? "Windows' own tools do this clean. Ticking it asks for administrator permission." : "Windows' own tools do this clean.", CleanupTone.Muted));
        else if (finding.NeedsAdmin)
            facts.Add(new("Shield", "Needs administrator permission", AdminPrompts.WillAsk ? "Some of these files belong to Windows. Ticking it asks for permission, then it is measured." : "Some of these files belong to Windows. Ticking it measures them.", CleanupTone.Muted));
        if (rule.MinAgeDays > 0)
            facts.Add(new("Clock", "Recent files are kept", $"Anything changed in the last {Days(rule.MinAgeDays)} is left alone.", CleanupTone.Muted));
        if (rule.Masks is { Length: > 0 } masks)
            facts.Add(new("List", "Only some files", $"Only files matching {string.Join(", ", masks)} are removed.", CleanupTone.Muted));
        if (rule.Processes.Length > 0)
        {
            var apps = rule.Processes.Length == 1 ? rule.Processes[0] : string.Join(", ", rule.Processes[..^1]) + " or " + rule.Processes[^1];
            facts.Add(finding.AppRunning
                ? new("Lock", "App open", "An app that uses these files is open now, so the files it is using will be skipped, not forced.", CleanupTone.Warn)
                : new("Lock", "Files in use are skipped", $"If {apps} is running, the files it is using are skipped, not forced.", CleanupTone.Muted));
        }
        if (finding.Unmeasured)
            facts.Add(new("Info", "Size shown after cleaning", "Windows can only tell how much this frees once it has run.", CleanupTone.Muted));
        if (finding.Unreadable > 0)
            facts.Add(new("Info", "Some files could not be read", $"{finding.Unreadable:N0} {(finding.Unreadable == 1 ? "file" : "files")} could not be read, so the size shown is a lower bound.", CleanupTone.Muted));
        return facts;
    }

    private static string Days(int days) => days == 1 ? "day" : days == 7 ? "week" : $"{days} days";
}
