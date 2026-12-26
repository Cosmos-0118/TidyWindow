namespace TidyWindow.Next.Desktop;

internal enum ResourceKind { Brush, Color }

/// <summary>One named entry of the app's Light and Default theme dictionaries.</summary>
internal readonly record struct ThemeResource(string Key, ThemeColor Color, ResourceKind Kind);

/// <summary>
/// Every resource a theme sets, by key: this app's own brushes and the stock WinUI ones the controls draw with. App.xaml declares the same keys
/// (a test keeps the two lists equal) and ThemeEngine writes these values into them. Plain .NET, so the tests can read it.
/// Stock keys are listed one by one because the stock dictionary points many of them at each other; a key that is not overridden here would
/// keep drawing in Windows' own colours.
/// </summary>
internal static class ThemeResourceMap
{
    public static IReadOnlyList<ThemeResource> For(AppTheme t)
    {
        var all = new List<ThemeResource>(320);
        void Brush(ThemeColor color, params string[] keys) { foreach (var key in keys) all.Add(new(key, color, ResourceKind.Brush)); }
        void Colour(ThemeColor color, params string[] keys) { foreach (var key in keys) all.Add(new(key, color, ResourceKind.Color)); }

        var white = ThemeColor.FromRgb(0xFFFFFF);
        var black = ThemeColor.FromRgb(0x000000);
        var accentPressed = t.Accent.Mix(t.Canvas, 0.18);
        var inputHover = t.Input.Mix(t.Hover, 0.35);
        var inputPressed = t.Input.Mix(t.Hover, 0.6);
        var linkHover = t.AccentText.Mix(t.TextPrimary, 0.25);
        var linkPressed = t.AccentText.Mix(t.TextPrimary, 0.45);
        var selected = t.Accent.WithAlpha(0x3D);

        // This app's own keys
        Brush(t.TitleBar, "TitleBarBrush");
        Brush(t.Sidebar, "SidebarBrush");
        Brush(t.Canvas, "CanvasBrush");
        Brush(t.Panel, "PanelBrush");
        Brush(t.Elevated, "ElevatedBrush");
        Brush(t.Input, "InputBrush");
        Brush(t.Hover, "RowHoverBrush", "NavHoverBrush");
        Brush(t.Active, "ActiveBrush");
        Brush(t.Badge, "BadgeBrush");
        Brush(t.Border, "LineBrush");
        Brush(t.BorderStrong, "LineStrongBrush");
        Brush(t.TextPrimary, "InkBrush", "NavHoverForeground");
        Brush(t.TextMuted, "MutedBrush");
        Brush(t.TextDim, "DimBrush");
        Brush(t.Accent, "AccentBrush", "PrimaryFillBrush");
        Brush(t.AccentHover, "AccentHoverBrush", "PrimaryFillHoverBrush");
        Brush(t.AccentFg, "AccentForegroundBrush", "PrimaryTextBrush");
        Brush(t.AccentText, "AccentTextBrush");
        Brush(t.AccentSoft, "AccentSoftBrush");
        Brush(t.Good, "GoodBrush"); Brush(t.GoodSoft, "GoodSoftBrush");
        Brush(t.Warn, "WarnBrush"); Brush(t.WarnSoft, "WarnSoftBrush");
        Brush(t.Error, "ErrorBrush"); Brush(t.ErrorSoft, "ErrorSoftBrush");
        Brush(t.Info, "InfoBrush"); Brush(t.InfoSoft, "InfoSoftBrush");
        Brush(t.Violet, "VioletBrush"); Brush(t.VioletSoft, "VioletSoftBrush");
        Brush(t.GoodIcon, "GoodIconBrush"); Brush(t.WarnIcon, "WarnIconBrush"); Brush(t.ErrorIcon, "ErrorIconBrush");
        Brush(t.AccentIcon, "AccentIconBrush"); Brush(t.NeutralIcon, "NeutralIconBrush");
        Brush(t.ScrollThumb, "ScrollThumbBrush");
        Brush(t.ScrollThumbHover, "ScrollThumbHoverBrush");
        Brush(t.HeaderCount, "HeaderCountBrush");
        Brush(t.Tray, "TrayBrush");
        Brush(t.RowExpanded, "RowExpandedBrush");
        Brush(t.LineSubtle, "LineSubtleBrush");
        Brush(t.CodeWell, "CodeWellBrush");
        Brush(t.SegmentTrack, "SegmentTrackBrush");
        Brush(t.SegmentSelected, "SegmentSelectedBrush");
        Brush(t.SegmentSelectedBorder, "SegmentSelectedBorderBrush");
        Brush(t.SegmentSelectedForeground, "SegmentSelectedForegroundBrush");
        Colour(t.LoadingTint, "LoadingTintColor");
        Colour(t.LoadingFallback, "LoadingFallbackColor");
        Colour(t.LoadingAccentStart, "LoadingAccentStart");
        Colour(t.LoadingAccentEnd, "LoadingAccentEnd");
        Brush(t.LoadingGold, "LoadingGoldBrush");
        Brush(t.LoadingQuiet, "LoadingQuietBrush");

        // Text
        Brush(t.TextPrimary, "TextFillColorPrimaryBrush", "SystemControlForegroundBaseHighBrush", "SystemControlPageTextBaseHighBrush", "ApplicationForegroundThemeBrush");
        Brush(t.TextMuted, "TextFillColorSecondaryBrush");
        Brush(t.TextDim, "TextFillColorTertiaryBrush", "TextFillColorDisabledBrush");

        // Accent
        Brush(t.Accent, "AccentFillColorDefaultBrush", "AccentFillColorSelectedTextBackgroundBrush");
        Brush(t.AccentHover, "AccentFillColorSecondaryBrush");
        Brush(accentPressed, "AccentFillColorTertiaryBrush");
        Brush(t.AccentText, "AccentTextFillColorPrimaryBrush");
        Brush(linkHover, "AccentTextFillColorSecondaryBrush");
        Brush(linkPressed, "AccentTextFillColorTertiaryBrush");
        Brush(t.AccentFg, "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush");
        Colour(t.Accent, "SystemAccentColor");
        Colour(t.Accent.Mix(white, 0.2), "SystemAccentColorLight1");
        Colour(t.Accent.Mix(white, 0.4), "SystemAccentColorLight2");
        Colour(t.Accent.Mix(white, 0.6), "SystemAccentColorLight3");
        Colour(t.Accent.Mix(black, 0.2), "SystemAccentColorDark1");
        Colour(t.Accent.Mix(black, 0.4), "SystemAccentColorDark2");
        Colour(t.Accent.Mix(black, 0.6), "SystemAccentColorDark3");

        // Status fills the system controls (info bars and the like) draw with
        Brush(t.Info, "SystemFillColorAttentionBrush", "InfoBarInformationalSeverityIconBackground");
        Brush(t.InfoSoft, "SystemFillColorAttentionBackgroundBrush", "InfoBarInformationalSeverityBackgroundBrush");
        Brush(t.Good, "SystemFillColorSuccessBrush", "InfoBarSuccessSeverityIconBackground");
        Brush(t.GoodSoft, "SystemFillColorSuccessBackgroundBrush", "InfoBarSuccessSeverityBackgroundBrush");
        Brush(t.Warn, "SystemFillColorCautionBrush", "InfoBarWarningSeverityIconBackground");
        Brush(t.WarnSoft, "SystemFillColorCautionBackgroundBrush", "InfoBarWarningSeverityBackgroundBrush");
        Brush(t.Error, "SystemFillColorCriticalBrush", "InfoBarErrorSeverityIconBackground");
        Brush(t.ErrorSoft, "SystemFillColorCriticalBackgroundBrush", "InfoBarErrorSeverityBackgroundBrush");
        Brush(t.Panel, "SystemFillColorNeutralBackgroundBrush", "InfoBarBackground");
        Brush(t.Border, "InfoBarBorderBrush");

        // Surfaces and strokes
        Brush(t.Canvas, "SolidBackgroundFillColorBaseBrush");
        Brush(t.Sidebar, "SolidBackgroundFillColorSecondaryBrush");
        Brush(t.Panel, "SolidBackgroundFillColorTertiaryBrush", "CardBackgroundFillColorDefaultBrush", "LayerFillColorDefaultBrush", "ControlFillColorDisabledBrush");
        Brush(t.Elevated, "SolidBackgroundFillColorQuarternaryBrush", "ControlFillColorDefaultBrush");
        Brush(t.Hover, "ControlFillColorSecondaryBrush", "SubtleFillColorSecondaryBrush");
        Brush(t.Active, "ControlFillColorTertiaryBrush", "SubtleFillColorTertiaryBrush");
        Brush(t.Input, "ControlFillColorInputActiveBrush");
        Brush(t.Canvas.WithAlpha(0xB3), "SmokeFillColorDefaultBrush");
        Brush(t.Border, "CardStrokeColorDefaultBrush", "ControlStrokeColorDefaultBrush", "SurfaceStrokeColorFlyoutBrush", "DividerStrokeColorDefaultBrush");
        Brush(t.BorderStrong, "ControlStrokeColorSecondaryBrush");
        Brush(t.TextMuted, "ControlStrongStrokeColorDefaultBrush");

        // Buttons
        Brush(t.Elevated, "ButtonBackground");
        Brush(t.Active, "ButtonBackgroundPointerOver");
        Brush(t.Hover, "ButtonBackgroundPressed");
        Brush(t.Panel, "ButtonBackgroundDisabled");
        Brush(t.TextPrimary, "ButtonForeground", "ButtonForegroundPointerOver", "ButtonForegroundPressed");
        Brush(t.TextDim, "ButtonForegroundDisabled");
        Brush(t.Border, "ButtonBorderBrush", "ButtonBorderBrushDisabled");
        Brush(t.BorderStrong, "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed");
        Brush(t.Accent, "AccentButtonBackground", "AccentButtonBorderBrush");
        Brush(t.AccentHover, "AccentButtonBackgroundPointerOver", "AccentButtonBorderBrushPointerOver");
        Brush(accentPressed, "AccentButtonBackgroundPressed", "AccentButtonBorderBrushPressed");
        Brush(t.Panel, "AccentButtonBackgroundDisabled");
        Brush(t.AccentFg, "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed");
        Brush(t.TextDim, "AccentButtonForegroundDisabled");

        // Inputs
        Brush(t.Input, "TextControlBackground", "TextControlBackgroundFocused");
        Brush(inputHover, "TextControlBackgroundPointerOver");
        Brush(t.Border, "TextControlBorderBrush");
        Brush(t.BorderStrong, "TextControlBorderBrushPointerOver");
        Brush(t.Accent, "TextControlBorderBrushFocused", "TextControlSelectionHighlightColor");
        Brush(t.TextPrimary, "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused");
        Brush(t.TextDim, "TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver", "TextControlPlaceholderForegroundFocused");
        Brush(t.Input, "ComboBoxBackground");
        Brush(inputHover, "ComboBoxBackgroundPointerOver");
        Brush(inputPressed, "ComboBoxBackgroundPressed");
        Brush(t.Border, "ComboBoxBorderBrush", "ComboBoxDropDownBorderBrush");
        Brush(t.BorderStrong, "ComboBoxBorderBrushPointerOver");
        Brush(t.TextPrimary, "ComboBoxForeground", "ComboBoxItemForeground", "ComboBoxItemForegroundSelected");
        Brush(t.Elevated, "ComboBoxDropDownBackground");
        Brush(t.Hover, "ComboBoxItemBackgroundPointerOver");
        Brush(t.AccentSoft, "ComboBoxItemBackgroundSelected");
        Brush(selected, "ComboBoxItemBackgroundSelectedPointerOver");

        // Switches, checkboxes and radio buttons
        Brush(t.Accent, "ToggleSwitchFillOn", "ToggleSwitchStrokeOn");
        Brush(t.AccentHover, "ToggleSwitchFillOnPointerOver", "ToggleSwitchStrokeOnPointerOver");
        Brush(accentPressed, "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOnPressed");
        Brush(t.AccentFg, "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed");
        Brush(t.Input, "ToggleSwitchFillOff");
        Brush(inputHover, "ToggleSwitchFillOffPointerOver");
        Brush(inputPressed, "ToggleSwitchFillOffPressed");
        Brush(t.BorderStrong, "ToggleSwitchStrokeOff");
        Brush(t.TextMuted, "ToggleSwitchStrokeOffPointerOver", "ToggleSwitchStrokeOffPressed");
        Brush(t.TextMuted, "ToggleSwitchKnobFillOff");
        Brush(t.TextPrimary, "ToggleSwitchKnobFillOffPointerOver", "ToggleSwitchKnobFillOffPressed", "ToggleSwitchContentForeground", "ToggleSwitchHeaderForeground");
        Brush(t.Accent, "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminate");
        Brush(t.AccentHover, "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundFillIndeterminatePointerOver", "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver");
        Brush(accentPressed, "CheckBoxCheckBackgroundFillCheckedPressed", "CheckBoxCheckBackgroundStrokeCheckedPressed", "CheckBoxCheckBackgroundFillIndeterminatePressed", "CheckBoxCheckBackgroundStrokeIndeterminatePressed");
        Brush(t.AccentFg, "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver", "CheckBoxCheckGlyphForegroundCheckedPressed", "CheckBoxCheckGlyphForegroundIndeterminate", "CheckBoxCheckGlyphForegroundIndeterminatePointerOver", "CheckBoxCheckGlyphForegroundIndeterminatePressed");
        Brush(t.Input, "CheckBoxCheckBackgroundFillUnchecked");
        Brush(inputHover, "CheckBoxCheckBackgroundFillUncheckedPointerOver");
        Brush(t.TextMuted, "CheckBoxCheckBackgroundStrokeUnchecked", "CheckBoxCheckBackgroundStrokeUncheckedPointerOver");
        Brush(t.TextPrimary, "CheckBoxForegroundUnchecked", "CheckBoxForegroundChecked", "CheckBoxForegroundUncheckedPointerOver", "CheckBoxForegroundCheckedPointerOver");
        Brush(t.TextPrimary, "RadioButtonForeground", "RadioButtonForegroundPointerOver", "RadioButtonForegroundPressed");
        Brush(t.Input, "RadioButtonOuterEllipseFill");
        Brush(t.TextMuted, "RadioButtonOuterEllipseStroke", "RadioButtonOuterEllipseStrokePointerOver");
        Brush(t.Accent, "RadioButtonOuterEllipseCheckedFill", "RadioButtonOuterEllipseCheckedStroke");
        Brush(t.AccentFg, "RadioButtonCheckGlyphFill", "RadioButtonCheckGlyphFillPointerOver", "RadioButtonCheckGlyphFillPressed");

        // Dialogs, flyouts, tooltips, expanders, progress, links and lists
        Brush(t.Elevated, "ContentDialogBackground", "ContentDialogTopOverlay", "FlyoutPresenterBackground", "MenuFlyoutPresenterBackground", "ToolTipBackground");
        Brush(t.Border, "ContentDialogBorderBrush", "ContentDialogSeparatorBorderBrush", "FlyoutBorderThemeBrush", "MenuFlyoutPresenterBorderBrush", "MenuFlyoutSeparatorThemeBrush");
        Brush(t.BorderStrong, "ToolTipBorderBrush");
        Brush(t.TextPrimary, "ContentDialogForeground", "MenuFlyoutItemForeground", "MenuFlyoutItemForegroundPointerOver", "MenuFlyoutItemForegroundPressed", "ToolTipForeground");
        Brush(t.Hover, "MenuFlyoutItemBackgroundPointerOver");
        Brush(t.Active, "MenuFlyoutItemBackgroundPressed");
        Brush(t.Panel, "ExpanderHeaderBackground");
        Brush(t.Hover, "ExpanderHeaderBackgroundPointerOver");
        Brush(t.Border, "ExpanderHeaderBorderBrush", "ExpanderContentBorderBrush");
        Brush(t.Canvas, "ExpanderContentBackground");
        Brush(t.TextPrimary, "ExpanderHeaderForeground");
        Brush(t.Accent, "ProgressBarForeground", "ProgressRingForeground");
        Brush(t.Active, "ProgressBarBackground");
        Brush(t.AccentText, "HyperlinkButtonForeground");
        Brush(linkHover, "HyperlinkButtonForegroundPointerOver");
        Brush(linkPressed, "HyperlinkButtonForegroundPressed");
        Brush(t.Hover, "ListViewItemBackgroundPointerOver");
        Brush(t.Active, "ListViewItemBackgroundPressed");
        Brush(t.AccentSoft, "ListViewItemBackgroundSelected");
        Brush(selected, "ListViewItemBackgroundSelectedPointerOver", "ListViewItemBackgroundSelectedPressed");
        Brush(t.TextPrimary, "ListViewItemForeground", "ListViewItemForegroundPointerOver", "ListViewItemForegroundSelected");
        Brush(t.Accent, "ListViewItemSelectionIndicatorBrush");

        return all;
    }
}
