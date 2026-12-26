using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// The words of the six catalogs in the language on screen. These only choose what is shown: what a rule, fix or tweak does always
/// comes from the catalog compiled into the app.
/// </summary>
public static class CatalogLocalization
{
    private const string Cleanup = "cleanup";
    private const string Background = "background";
    private const string Tune = "tune";
    private const string Fixes = "fixes";
    private const string Debloat = "debloat";
    private const string Unstick = "unstick";

    private static string Text(string catalog, string key, string english) => L.Current.Catalog(catalog, key, english);

    public static string CleanupGroup(string group) => Text(Cleanup, "groups." + group, group);
    public static string DisplayName(this CleanupRule rule) => Text(Cleanup, $"items.{rule.Id}.name", rule.Name);
    public static string DisplayDetail(this CleanupRule rule) => Text(Cleanup, $"items.{rule.Id}.detail", rule.Detail);

    public static string BackgroundTopic(string topic) => Text(Background, "topics." + topic, topic);
    public static string DisplayName(this BackgroundItem item) => Text(Background, $"items.{item.Id}.name", item.Name);
    public static string DisplaySummary(this BackgroundItem item) => Text(Background, $"items.{item.Id}.summary", item.Summary);
    public static string DisplayEffect(this BackgroundItem item) => Text(Background, $"items.{item.Id}.effect", item.Effect);
    public static string DisplayBrief(this BackgroundItem item) => item.Brief.Length > 0 ? Text(Background, $"items.{item.Id}.brief", item.Brief) : "";
    public static string DisplayEffectBrief(this BackgroundItem item) => item.EffectBrief.Length > 0 ? Text(Background, $"items.{item.Id}.effectBrief", item.EffectBrief) : "";

    public static string TuneTopic(string topic) => Text(Tune, "topics." + topic, topic);
    public static string DisplayName(this TuneItem item) => Text(Tune, $"items.{item.Id}.name", item.Name);
    public static string DisplaySummary(this TuneItem item) => Text(Tune, $"items.{item.Id}.summary", item.Summary);
    public static string DisplayEffect(this TuneItem item) => Text(Tune, $"items.{item.Id}.effect", item.Effect);
    public static string DisplayGain(this TuneItem item) => item.Gain.Length > 0 ? Text(Tune, $"items.{item.Id}.gain", item.Gain) : "";
    public static string DisplayCost(this TuneItem item) => item.Cost.Length > 0 ? Text(Tune, $"items.{item.Id}.cost", item.Cost) : "";

    public static string DisplayName(this FixItem item) => Text(Fixes, $"items.{item.Id}.name", item.Name);
    public static string DisplayShort(this FixItem item) => item.Short.Length > 0 ? Text(Fixes, $"items.{item.Id}.short", item.Short) : item.DisplayName();
    public static string DisplayDoes(this FixItem item) => item.Does.Length > 0 ? Text(Fixes, $"items.{item.Id}.does", item.Does) : item.DisplayLead();
    public static string DisplaySummary(this FixItem item) => Text(Fixes, $"items.{item.Id}.summary", item.Summary);
    public static string DisplayEffect(this FixItem item) => Text(Fixes, $"items.{item.Id}.effect", item.Effect);
    public static string DisplayLead(this FixItem item) => Text(Fixes, $"items.{item.Id}.lead", item.Lead);
    public static string DisplayBrief(this FixItem item) => Text(Fixes, $"items.{item.Id}.brief", item.Brief);
    public static string DisplayNote(this FixItem item) => Text(Fixes, $"items.{item.Id}.note", item.Note);
    /// <param name="list">"changes" or "keeps".</param>
    public static string DisplayText(this FixPoint point, FixItem item, string list) => Text(Fixes, $"items.{item.Id}.{list}.{point.Key}.text", point.Text);
    public static string DisplayDetail(this FixPoint point, FixItem item, string list) => Text(Fixes, $"items.{item.Id}.{list}.{point.Key}.detail", point.Detail);
    public static string DisplayWork(this FixItem item) => Text(Fixes, $"items.{item.Id}.work", item.Work);
    public static string DisplayDuration(this FixItem item) => Text(Fixes, $"items.{item.Id}.duration", item.Duration);
    public static string DisplayLabel(this FixOption option, FixItem item) => Text(Fixes, $"items.{item.Id}.options.{option.Id}.label", option.Label);
    public static string DisplayDetail(this FixOption option, FixItem item) => Text(Fixes, $"items.{item.Id}.options.{option.Id}.detail", option.Detail);
    public static string DisplayTitle(this FixStep step, FixItem item) => Text(Fixes, $"items.{item.Id}.steps.{step.Key}.title", step.Title);

    public static string DebloatTopic(string topic) => Text(Debloat, "topics." + topic, topic);
    public static string DisplayName(this DebloatItem item) => Text(Debloat, $"items.{item.Id}.name", item.Name);
    public static string DisplaySummary(this DebloatItem item) => Text(Debloat, $"items.{item.Id}.summary", item.Summary);
    public static string DisplayEffect(this DebloatItem item) => Text(Debloat, $"items.{item.Id}.effect", item.Effect);
    public static string DisplayLose(this DebloatItem item) => item.Lose.Length > 0 ? Text(Debloat, $"items.{item.Id}.lose", item.Lose) : "";
    public static string DisplayKeep(this DebloatItem item) => item.Keep.Length > 0 ? Text(Debloat, $"items.{item.Id}.keep", item.Keep) : "";

    public static string DisplayName(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.name", action.Name);
    public static string DisplayButton(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.button", action.Button);
    public static string DisplayWhen(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.when", action.When);
    public static string DisplayDoes(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.does", action.Does);
    public static string DisplayNotice(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.notice", action.Notice);
    public static string DisplaySpeed(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.speed", action.Speed);
    public static string DisplayWhenBrief(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.whenBrief", action.WhenBrief);
    public static string DisplayNoticeBrief(this UnstickAction action) => Text(Unstick, $"items.{action.Id}.noticeBrief", action.NoticeBrief);

    /// <summary>A step title as an overlay key: "Create a restore point" gives "create-a-restore-point".</summary>
    public static string Slug(string text)
    {
        var slug = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(char.ToLowerInvariant(c));
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        return slug.ToString().TrimEnd('-');
    }
}
