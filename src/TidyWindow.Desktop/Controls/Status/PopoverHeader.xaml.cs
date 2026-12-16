using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The top of a popup: a small tone icon level with the title, and an optional line under it. <see cref="Tone"/> takes a <see cref="CleanupTone"/> or a plain word
/// (Info, Good, Warn, Error); anything else hides the icon. It never sets its own data context, so bindings on its properties keep reading from the popup.
/// </summary>
public sealed partial class PopoverHeader : UserControl
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(object), typeof(PopoverHeader), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(PopoverHeader), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(PopoverHeader), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty SubtitleSelectableProperty = DependencyProperty.Register(nameof(SubtitleSelectable), typeof(bool), typeof(PopoverHeader), new PropertyMetadata(false, Changed));

    /// <summary>Info, Good, Warn or Error (a string or a <see cref="CleanupTone"/>), compared without regard to case. Anything else shows no badge.</summary>
    public object? Tone { get => GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Subtitle { get => (string?)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
    public bool SubtitleSelectable { get => (bool)GetValue(SubtitleSelectableProperty); set => SetValue(SubtitleSelectableProperty, value); }

    public PopoverHeader()
    {
        InitializeComponent();
        Apply();
    }

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs e) => ((PopoverHeader)sender).Apply();

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void Apply()
    {
        if (TitleBlock is null) return;
        var tone = Tone?.ToString()?.Trim().ToLowerInvariant();
        InfoBadge.Visibility = Show(tone == "info");
        GoodBadge.Visibility = Show(tone == "good");
        WarnBadge.Visibility = Show(tone == "warn");
        ErrorBadge.Visibility = Show(tone == "error");
        var badge = tone is "info" or "good" or "warn" or "error";
        BadgeHost.Visibility = Show(badge);
        Root.ColumnSpacing = badge ? 10 : 0;

        TitleBlock.Text = Title?.Trim() ?? "";
        TitleBlock.Visibility = Show(!string.IsNullOrWhiteSpace(Title));
        var subtitle = !string.IsNullOrWhiteSpace(Subtitle);
        SubtitleBlock.Text = Subtitle?.Trim() ?? "";
        SubtitleBlock.Visibility = Show(subtitle);
        SubtitleBlock.IsTextSelectionEnabled = SubtitleSelectable;
    }
}
