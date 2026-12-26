namespace TidyWindow.Next.Desktop;

internal enum ThemeGroup { Dark, Light, Originals }

/// <summary>
/// Every colour the window wears, for one theme. Built from the few colours a theme author chooses (see <see cref="ThemeCatalog"/>); the rest are
/// derived here so each theme gets the same rules: cards stand clearly off the canvas, body text and muted text stay legible, and a status
/// colour is readable as text on every surface it can land on.
/// </summary>
internal sealed record AppTheme
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Tagline { get; init; }
    public required bool IsLight { get; init; }
    public required ThemeGroup Group { get; init; }
    public bool IsOriginal => Group == ThemeGroup.Originals;

    // Surfaces
    public required ThemeColor TitleBar { get; init; }
    public required ThemeColor Sidebar { get; init; }
    public required ThemeColor Canvas { get; init; }
    /// <summary>Cards and groups: always a visible step off <see cref="Canvas"/>.</summary>
    public required ThemeColor Panel { get; init; }
    /// <summary>Icon tiles, toasts and flyouts: a second, stronger step off <see cref="Canvas"/>.</summary>
    public required ThemeColor Elevated { get; init; }
    public required ThemeColor Input { get; init; }
    public required ThemeColor Hover { get; init; }
    public required ThemeColor Active { get; init; }
    public required ThemeColor Badge { get; init; }
    public required ThemeColor Border { get; init; }
    public required ThemeColor BorderStrong { get; init; }

    // Text
    public required ThemeColor TextPrimary { get; init; }
    public required ThemeColor TextMuted { get; init; }
    public required ThemeColor TextDim { get; init; }

    // Accent
    public required ThemeColor Accent { get; init; }
    public required ThemeColor AccentHover { get; init; }
    public required ThemeColor AccentFg { get; init; }
    /// <summary>The accent as text on the canvas or a card: the accent itself, nudged only as far as legibility needs.</summary>
    public required ThemeColor AccentText { get; init; }
    public required ThemeColor AccentSoft { get; init; }

    // Status
    public required ThemeColor Good { get; init; }
    public required ThemeColor GoodSoft { get; init; }
    public required ThemeColor Warn { get; init; }
    public required ThemeColor WarnSoft { get; init; }
    public required ThemeColor Error { get; init; }
    public required ThemeColor ErrorSoft { get; init; }
    public required ThemeColor Info { get; init; }
    public required ThemeColor InfoSoft { get; init; }
    public required ThemeColor Violet { get; init; }
    public required ThemeColor VioletSoft { get; init; }

    // Icons. A shape needs less contrast than small text, so these stay closer to the theme's own colours than the text colours above.
    public required ThemeColor GoodIcon { get; init; }
    public required ThemeColor WarnIcon { get; init; }
    public required ThemeColor ErrorIcon { get; init; }
    public required ThemeColor AccentIcon { get; init; }
    /// <summary>Icons that only explain. The accent, calmed toward the muted text in the few themes whose accent could be taken for a warning.</summary>
    public required ThemeColor NeutralIcon { get; init; }

    // Scrollbars and the loading screen
    public required ThemeColor ScrollThumb { get; init; }
    public required ThemeColor ScrollThumbHover { get; init; }
    public required ThemeColor LoadingAccentStart { get; init; }
    public required ThemeColor LoadingAccentEnd { get; init; }
    public required ThemeColor LoadingGold { get; init; }
    public required ThemeColor LoadingQuiet { get; init; }

    // The four dots of a theme's preview swatch
    public required ThemeColor SwatchCanvas { get; init; }
    public required ThemeColor SwatchPrimary { get; init; }
    public required ThemeColor SwatchGood { get; init; }
    public required ThemeColor SwatchAccent { get; init; }

    /// <summary>What the loading screen's glass is tinted with, and the solid colour it falls back to when the glass is unavailable.</summary>
    public ThemeColor LoadingTint => Canvas;
    public ThemeColor LoadingFallback => Canvas.WithAlpha(0xE6);

    /// <summary>The tab count chip in page headers: a faint wash of the theme's own ink, so it reads on the track, on a hovered tab and on the accented open tab.</summary>
    public ThemeColor HeaderCount => TextPrimary.WithAlpha(IsLight ? (byte)0x14 : (byte)0x1F);

    /// <summary>The recessed surface of an expanded row's drawer: one calm step off the card, toward the canvas on dark themes and toward the elevated tone on light ones.</summary>
    public ThemeColor Tray => DeriveTray(Panel, Canvas, Elevated, IsLight);

    /// <summary>The faint tint an expanded row's header wears so the header and its drawer read as one surface.</summary>
    public ThemeColor RowExpanded => Panel.Mix(Hover, IsLight ? 0.35 : 0.30);

    /// <summary>A quiet hairline: between a row header and its drawer, and between the fact rows inside the drawer.</summary>
    public ThemeColor LineSubtle => Border.Mix(Panel, 0.45);

    /// <summary>The inset well behind multi-line monospace values (services, commands, registry paths). On light themes it is the paper tone inside the tinted <see cref="Tray"/>; on dark ones it is the deepest step.</summary>
    public ThemeColor CodeWell => DeriveCodeWell(Input, Canvas, IsLight);

    /// <summary>The recessed, fully opaque well a segmented switcher sits in.</summary>
    public ThemeColor SegmentTrack => IsLight ? Panel.Mix(Hover, 0.45) : Panel.Mix(Canvas, 0.35);

    /// <summary>The open segment: an opaque, elevated pill that stands off <see cref="SegmentTrack"/> without a neon edge.</summary>
    public ThemeColor SegmentSelected => IsLight ? Canvas.Mix(ThemeColor.FromRgb(0xFFFFFF), 0.5) : Reach(Elevated.Mix(Active, 0.50).Mix(Accent, 0.10), TextContrast, Canvas, TextPrimary);

    /// <summary>A quiet, opaque hairline round the open segment.</summary>
    public ThemeColor SegmentSelectedBorder => IsLight ? Border.Mix(TextPrimary, 0.08) : SegmentSelected.Mix(TextPrimary, 0.16);

    /// <summary>The ink of the open segment.</summary>
    public ThemeColor SegmentSelectedForeground => TextPrimary;

    private static ThemeColor DeriveTray(ThemeColor panel, ThemeColor canvas, ThemeColor elevated, bool light) => light ? panel.Mix(elevated, 0.35) : panel.Mix(canvas, 0.58);

    private static ThemeColor DeriveCodeWell(ThemeColor input, ThemeColor canvas, bool light) => light ? canvas.Mix(input, 0.5) : input.Mix(canvas, 0.35);

    /// <summary>The colours that must read as text on both <see cref="Canvas"/> and <see cref="Panel"/>.</summary>
    internal const double TextContrast = 4.5;

    /// <summary>
    /// The source colours of one theme, in the order Vireo's theme files list them, turned into a full theme. Nothing here depends on WinUI.
    /// </summary>
    public static AppTheme Build(
        string id, string name, string tagline, bool light, ThemeGroup group,
        string titleBar, string sidebar, string canvas, string panel, string elevated, string hover, string active, string input, string border,
        string text, string muted, string dim, string accent, string accentHover, string accentFg,
        string good, string warn, string error, string info, string violet, string keyword, string stringColor)
    {
        var canvasColor = ThemeColor.Parse(canvas);
        var hoverColor = ThemeColor.Parse(hover);
        var textColor = ThemeColor.Parse(text);
        var accentColor = ThemeColor.Parse(accent);
        var pole = light ? ThemeColor.FromRgb(0x000000) : ThemeColor.FromRgb(0xFFFFFF);

        // Cards sit on the canvas, so the card surface has to be visibly different from it. Dark themes lift it a little toward the elevated
        // surface; light themes dim it toward the panel colour. Where a theme's own colours are too close, borrow the hover colour instead.
        var panelColor = light ? ThemeColor.Parse(panel) : canvasColor.Mix(ThemeColor.Parse(elevated), 0.6);
        if (ThemeColor.Contrast(panelColor, canvasColor) < 1.05) panelColor = canvasColor.Mix(hoverColor, 0.55);
        var elevatedColor = ThemeColor.Parse(elevated);
        if (ThemeColor.Contrast(elevatedColor, canvasColor) < 1.08) elevatedColor = canvasColor.Mix(hoverColor, 0.85);

        // Muted text also labels the rows inside an expanded drawer, so it has to read on the recessed tray and the code well too.
        var inputColor = ThemeColor.Parse(input);
        var trayColor = DeriveTray(panelColor, canvasColor, elevatedColor, light);
        var codeWellColor = DeriveCodeWell(inputColor, canvasColor, light);
        var mutedColor = Reach(ThemeColor.Parse(muted), TextContrast, textColor, canvasColor, panelColor, elevatedColor, trayColor, codeWellColor);

        // Dark text on a light accent, light text on a dark one; the theme's own choice wins whenever it already reads.
        var accentFgColor = ThemeColor.Parse(accentFg);
        if (ThemeColor.Contrast(accentFgColor, accentColor) < TextContrast)
        {
            var white = ThemeColor.FromRgb(0xFFFFFF);
            var black = ThemeColor.FromRgb(0x000000);
            accentFgColor = ThemeColor.Contrast(white, accentColor) >= ThemeColor.Contrast(black, accentColor) ? white : black;
        }
        // The hovered accent has to carry the same text, so it moves back toward the accent only if it drifted too far the other way.
        var hoverAccent = Reach(ThemeColor.Parse(accentHover), TextContrast, accentColor, accentFgColor);

        // Status colours are used as text on cards and on their own tinted fills, so they get headroom over the minimum.
        const double statusContrast = 5.0;
        var goodColor = Reach(ThemeColor.Parse(good), statusContrast, pole, canvasColor, panelColor);
        var warnColor = Reach(ThemeColor.Parse(warn), statusContrast, pole, canvasColor, panelColor);
        var errorColor = Reach(ThemeColor.Parse(error), statusContrast, pole, canvasColor, panelColor);
        var infoColor = Reach(ThemeColor.Parse(info), statusContrast, pole, canvasColor, panelColor);
        var violetColor = Reach(ThemeColor.Parse(violet), statusContrast, pole, canvasColor, panelColor);
        var accentTextColor = Reach(accentColor, TextContrast, pole, canvasColor, panelColor);

        var tint = light ? 0.12 : 0.16;
        ThemeColor Soft(ThemeColor color) => canvasColor.Mix(color, tint);

        // Icons land on the cards, on an opened row and its drawer, on icon tiles and on their own tinted fills.
        var surfaces = new[] { canvasColor, panelColor, elevatedColor, trayColor, panelColor.Mix(hoverColor, light ? 0.35 : 0.30) };
        ThemeColor Icon(ThemeColor color, ThemeColor soft) => IconColour(color, light, [.. surfaces, soft]);
        var (goodIcon, warnIcon) = Apart(ThemeColor.Parse(good), ThemeColor.Parse(warn), c => Icon(c, Soft(goodColor)), c => Icon(c, Soft(warnColor)));
        var errorIcon = Icon(ThemeColor.Parse(error), Soft(errorColor));
        var accentIcon = Icon(accentColor, canvasColor);
        var alarming = Distance(accentIcon, warnIcon) < IconDistance || Distance(accentIcon, errorIcon) < IconDistance;
        var neutralIcon = alarming ? Icon(accentIcon.MixOklab(mutedColor, 0.55), canvasColor) : accentIcon;

        return new AppTheme
        {
            Id = id, Name = name, Tagline = tagline, IsLight = light, Group = group,
            TitleBar = ThemeColor.Parse(titleBar), Sidebar = ThemeColor.Parse(sidebar), Canvas = canvasColor, Panel = panelColor, Elevated = elevatedColor,
            Input = inputColor, Hover = hoverColor, Active = ThemeColor.Parse(active), Badge = hoverColor,
            Border = ThemeColor.Parse(border), BorderStrong = ThemeColor.Parse(border).Mix(mutedColor, 0.4),
            TextPrimary = textColor, TextMuted = mutedColor, TextDim = ThemeColor.Parse(dim),
            Accent = accentColor, AccentHover = hoverAccent, AccentFg = accentFgColor, AccentText = accentTextColor,
            AccentSoft = accentColor.WithAlpha((byte)(light ? 0x1F : 0x29)),
            Good = goodColor, GoodSoft = Soft(goodColor), Warn = warnColor, WarnSoft = Soft(warnColor), Error = errorColor, ErrorSoft = Soft(errorColor),
            Info = infoColor, InfoSoft = Soft(infoColor), Violet = violetColor, VioletSoft = Soft(violetColor),
            GoodIcon = goodIcon, WarnIcon = warnIcon, ErrorIcon = errorIcon, AccentIcon = accentIcon, NeutralIcon = neutralIcon,
            ScrollThumb = mutedColor.WithAlpha(0x70), ScrollThumbHover = mutedColor.WithAlpha(0xB8),
            LoadingAccentStart = accentColor, LoadingAccentEnd = violetColor, LoadingGold = warnColor, LoadingQuiet = violetColor.Mix(textColor, 0.35),
            SwatchCanvas = canvasColor, SwatchPrimary = ThemeColor.Parse(keyword), SwatchGood = ThemeColor.Parse(stringColor), SwatchAccent = accentColor
        };
    }

    /// <summary>What a shape needs to stand out from what is behind it (WCAG 1.4.11).</summary>
    internal const double IconContrast = 3.0;
    /// <summary>How far apart "safe" and "careful" have to be in OKLab to be told apart at 16 pixels.</summary>
    internal const double IconDistance = 0.10;

    /// <summary>The distance between two colours as the eye sees it, in OKLab.</summary>
    internal static double Distance(ThemeColor first, ThemeColor second)
    {
        var (l1, a1, b1) = first.ToOklab();
        var (l2, a2, b2) = second.ToOklab();
        return Math.Sqrt((l1 - l2) * (l1 - l2) + (a1 - a2) * (a1 - a2) + (b1 - b2) * (b1 - b2));
    }

    /// <summary>
    /// <paramref name="color"/> as an icon: untouched when it stands out already, otherwise darker or lighter in small steps. Only the lightness moves, so an amber
    /// stays amber instead of going brown the way a mix with black does.
    /// </summary>
    private static ThemeColor IconColour(ThemeColor color, bool light, ThemeColor[] surfaces)
    {
        var (l, c, h) = color.ToOklch();
        for (var step = 0; step <= 100; step++)
        {
            var candidate = step == 0 ? color : ThemeColor.FromOklch(l + (light ? -0.01 : 0.01) * step, c, h);
            if (surfaces.All(s => ThemeColor.Contrast(candidate, s) >= IconContrast)) return candidate;
        }
        return light ? ThemeColor.FromRgb(0x000000) : ThemeColor.FromRgb(0xFFFFFF);
    }

    /// <summary>
    /// The safe and careful icon colours. Where a theme's green and amber are nearly the same (Solarized, Everforest), green turns toward a true green and amber
    /// toward orange, only until they can be told apart.
    /// </summary>
    private static (ThemeColor Good, ThemeColor Warn) Apart(ThemeColor good, ThemeColor warn, Func<ThemeColor, ThemeColor> goodIcon, Func<ThemeColor, ThemeColor> warnIcon)
    {
        const double trueGreen = 150, orange = 58;
        static ThemeColor Turn(ThemeColor color, double degrees, double stop)
        {
            var (l, c, h) = color.ToOklch();
            var turned = degrees > 0 ? Math.Max(h, Math.Min(h + degrees, stop)) : Math.Min(h, Math.Max(h + degrees, stop));
            return turned == h ? color : ThemeColor.FromOklch(l, c, turned);
        }
        for (var turn = 0; ; turn += 2)
        {
            var pair = (Good: goodIcon(Turn(good, turn, trueGreen)), Warn: warnIcon(Turn(warn, -turn, orange)));
            if (turn >= 60 || Distance(pair.Good, pair.Warn) >= IconDistance) return pair;
        }
    }

    /// <summary><paramref name="color"/> as text on <paramref name="surface"/>: untouched when it already reads, otherwise nudged only as far as it must.</summary>
    internal static ThemeColor Readable(ThemeColor color, bool light, ThemeColor surface) =>
        Reach(color, TextContrast, light ? ThemeColor.FromRgb(0x000000) : ThemeColor.FromRgb(0xFFFFFF), surface);

    /// <summary>
    /// <paramref name="color"/>, moved toward <paramref name="toward"/> in small steps until it reaches <paramref name="target"/> contrast on every
    /// surface in <paramref name="surfaces"/>. A colour that already reads is returned untouched, so a theme only changes where it has to.
    /// </summary>
    private static ThemeColor Reach(ThemeColor color, double target, ThemeColor toward, params ThemeColor[] surfaces)
    {
        for (var step = 0; step <= 25; step++)
        {
            var candidate = color.Mix(toward, step * 0.04);
            if (surfaces.All(s => ThemeColor.Contrast(candidate, s) >= target)) return candidate;
        }
        return toward;
    }
}
