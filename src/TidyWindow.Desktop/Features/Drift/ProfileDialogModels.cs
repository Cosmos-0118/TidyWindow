using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>How the dialogs word a profile section.</summary>
public static class ProfileText
{
    public static string Title(ProfileSection section) => section switch
    {
        ProfileSection.Tune => L.Get("drift.tune_tweaks"),
        ProfileSection.Quiet => L.Get("drift.quiet_items"),
        ProfileSection.Debloat => L.Get("drift.removed_apps"),
        ProfileSection.Packages => L.Get("drift.installed_apps"),
        ProfileSection.ScoopBuckets => L.Get("drift.scoop_buckets"),
        ProfileSection.Paths => L.Get("drift.path_folders"),
        _ => L.Get("drift.terminal_look")
    };

    public static string Hint(ProfileSection section) => section switch
    {
        ProfileSection.Tune => L.Get("drift.settings_you_applied_on_the_tune_page"),
        ProfileSection.Quiet => L.Get("drift.background_items_you_turned_off"),
        ProfileSection.Debloat => L.Get("drift.apps_you_removed_on_the_debloat_page"),
        ProfileSection.Packages => L.Get("drift.apps_from_winget_chocolatey_and_scoop"),
        ProfileSection.ScoopBuckets => L.Get("drift.extra_bucket_lists_you_added_to_scoop"),
        ProfileSection.Paths => L.Get("drift.folders_on_your_own_path"),
        _ => L.Get("drift.whether_the_terminal_kit_is_set_up_here")
    };
}

/// <summary>One line of the export dialog: a section, a tick and how much of it this PC has.</summary>
public sealed class ExportSectionRow : ObservableState
{
    private readonly Action changed;
    private bool chosen;

    public ExportSectionRow(ProfileSection section, int count, Action changed)
    {
        Section = section; Count = count; this.changed = changed; chosen = count > 0;
    }

    public ProfileSection Section { get; }
    public int Count { get; }
    public string Title => ProfileText.Title(Section);
    public string Hint => ProfileText.Hint(Section);
    public bool Available => Count > 0;
    public string CountText => Section == ProfileSection.Terminal ? Count > 0 ? L.Get("drift.set_up") : L.Get("drift.not_set_up") : Count > 0 ? Count.ToString("N0") : L.Get("drift.none");
    public bool Chosen { get => chosen && Available; set { if (Set(ref chosen, value)) changed(); } }
    public string AutomationName => L.Format("drift.include_2", ("title", Title), ("countText", CountText));
}

/// <summary>What the export dialog asks for: a name, a description, and which sections to write. Only what is ticked goes into the file.</summary>
public sealed class ProfileExportModel : ObservableState
{
    private string name = "", description = "";

    public ProfileExportModel(ProfileInventory inventory)
    {
        Rows = [.. Enum.GetValues<ProfileSection>().Select(x => new ExportSectionRow(x, inventory.Count(x), () => { Changed(nameof(CanSave)); Changed(nameof(SaveLabel)); }))];
    }

    public IReadOnlyList<ExportSectionRow> Rows { get; }
    public string Name { get => name; set => Set(ref name, value); }
    public string Description { get => description; set => Set(ref description, value); }
    public IReadOnlySet<ProfileSection> Chosen => Rows.Where(x => x.Chosen).Select(x => x.Section).ToHashSet();
    public bool CanSave => Rows.Any(x => x.Chosen);
    public string SaveLabel => CanSave ? L.Get("drift.save") : L.Get("drift.nothing_to_save");

    public string SuggestedFileName
    {
        get
        {
            var text = name.Trim();
            foreach (var bad in Path.GetInvalidFileNameChars()) text = text.Replace(bad.ToString(), "");
            text = text.Trim(' ', '.');
            return text.Length > 0 ? text : L.Get("drift.my_tidywindow_profile");
        }
    }
}

/// <summary>One entry of the import preview, with a bare dot for what will happen to it.</summary>
public sealed class ImportItemRow(PlanItem item)
{
    public string Name => item.Name;
    public string Reason => item.Reason ?? item.Status switch { PlanStatus.AlreadySet => L.Get("drift.already_set"), _ => "" };
    public Visibility ReasonVisibility => Reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ApplyVisibility => item.Status == PlanStatus.Apply ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SetVisibility => item.Status == PlanStatus.AlreadySet ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SkipVisibility => item.Status == PlanStatus.Unavailable ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ManualVisibility => item.Status == PlanStatus.Manual ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One section of the import preview: its counts, a tick, and the entries behind them.</summary>
public sealed class ImportSectionRow : ObservableState
{
    private readonly Action changed;
    private bool chosen;

    public ImportSectionRow(SectionPlan plan, Action changed)
    {
        Plan = plan; this.changed = changed; chosen = plan.ToApply > 0;
        Items = [.. plan.Items.Select(x => new ImportItemRow(x))];
    }

    public SectionPlan Plan { get; }
    public ProfileSection Section => Plan.Section;
    public IReadOnlyList<ImportItemRow> Items { get; }
    public string Title => ProfileText.Title(Section);
    public string Summary => Plan.Summary;
    public bool CanChoose => Plan.ToApply > 0;
    public bool Chosen { get => chosen && CanChoose; set { if (Set(ref chosen, value)) changed(); } }
    public string AutomationName => L.Format("drift.apply", ("title", Title), ("summary", Summary));
}

/// <summary>What the import dialog shows and asks: the profile, what each section would do here, and which sections to apply.</summary>
public sealed class ProfileImportModel : ObservableState
{
    public ProfileImportModel(string fileName, ProfilePlan plan, IReadOnlyList<string> warnings)
    {
        Plan = plan;
        Sections = [.. plan.Sections.Select(x => new ImportSectionRow(x, () => { Changed(nameof(ApplyCount)); Changed(nameof(CanApply)); Changed(nameof(ApplyLabel)); }))];
        var profile = plan.Profile;
        Title = profile.Name is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(fileName);
        Description = profile.Description ?? "";
        var origin = new List<string>();
        if (profile.ExportedAt is { } at) origin.Add(L.Format("drift.made", ("toLocalTime", at.ToLocalTime().ToString("d MMM yyyy", L.Culture))));
        if (!string.IsNullOrWhiteSpace(profile.Source?.Windows)) origin.Add(profile.Source!.Windows!);
        if (!string.IsNullOrWhiteSpace(profile.AppVersion)) origin.Add($"TidyWindow {profile.AppVersion}");
        Origin = string.Join(" · ", origin);
        Notes = warnings.Count == 0 ? "" : (warnings.Count <= 4 ? string.Join("\n", warnings) : string.Join("\n", warnings.Take(4)) + L.Format("drift.and_more", ("count", warnings.Count - 4)));
    }

    public ProfilePlan Plan { get; }
    public IReadOnlyList<ImportSectionRow> Sections { get; }
    public string Title { get; }
    public string Description { get; }
    public string Origin { get; }
    public string Notes { get; }
    public Visibility DescriptionVisibility => Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OriginVisibility => Origin.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotesVisibility => Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => Sections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlySet<ProfileSection> Chosen => Sections.Where(x => x.Chosen).Select(x => x.Section).ToHashSet();
    public int ApplyCount => Sections.Where(x => x.Chosen).Sum(x => x.Plan.ToApply);
    public bool CanApply => ApplyCount > 0;
    public string ApplyLabel => ApplyCount > 0 ? L.Format("drift.apply_2", ("applyCount", ApplyCount.ToString("N0", L.Culture))) : L.Get("drift.nothing_to_apply");
}
