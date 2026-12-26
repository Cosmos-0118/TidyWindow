using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The lightning bolt that marks something as running, in the same family as <see cref="StateMark"/>. While it runs the bolt is
/// solid with a soft glow that swells and settles; the bolt itself never goes away, so there is no blinking. Every bolt follows
/// <see cref="CueClock"/>, so a list of them breathes as one. It only moves while loaded and visible, and not at all when OS
/// animations are off.
/// </summary>
public sealed class RunningBolt : UserControl
{
    private readonly Path halo = StateMark.Layer(), body = StateMark.Layer(), facet = StateMark.Layer();
    // The beat drives the opacity of these holders, so the layers inside keep the opacity the theme gives them.
    private readonly Grid glow, sheen;
    private bool glowing, shining;

    public RunningBolt()
    {
        halo.Data = StateMark.Shape(StateMark.BoltShape);
        body.Data = StateMark.Shape(StateMark.BoltShape);
        facet.Data = StateMark.Shape(StateMark.BoltFacet);
        halo.StrokeThickness = 5;
        halo.Opacity = 0.32;
        body.StrokeThickness = 1.25;

        glow = new Grid { Children = { halo } };
        sheen = new Grid { Children = { facet } };

        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        Loc.SetAutomationName(this, "control.running");
        Loc.SetToolTip(this, "control.running");
        Content = StateMark.Box(glow, body, sheen);
        ApplyTheme();

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; Stop(); };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        halo.Stroke = body.Fill = body.Stroke = StateMark.Ink(ThemeEngine.Effective.AccentIcon);
        StateMark.LightFacet(facet);
    }

    private void Sync()
    {
        if (IsLoaded && Visibility == Visibility.Visible && SystemUi.AnimationsEnabled) Start();
        else Stop();
    }

    private void Start()
    {
        if (!glowing) glowing = CueClock.Follow(glow, 0.15f);
        if (!shining) shining = CueClock.Follow(sheen, 0.5f);
    }

    private void Stop()
    {
        if (glowing) { glowing = false; CueClock.Leave(glow); }
        if (shining) { shining = false; CueClock.Leave(sheen); }
    }
}
