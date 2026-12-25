using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One test under the dial of a running check: its number counting to each new result, a bar for each round, and a lift while it runs.</summary>
public sealed partial class LabTestCard : UserControl
{
    private const double CountMs = 450;
    private const float BarHeight = 34;

    private readonly bool animate = SystemUi.AnimationsEnabled;
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly Rectangle[] bars;
    private ProbeChip? chip;
    private double shown, from, to;
    private int grown;

    public LabTestCard()
    {
        InitializeComponent();
        bars = [Round1, Round2, Round3, Round4, Round5];
        ElementCompositionPreview.SetIsTranslationEnabled(Root, true);
        timer.Tick += (_, _) => Count();
        DataContextChanged += (_, _) => Watch(DataContext as ProbeChip);
        Loaded += (_, _) => Watch(DataContext as ProbeChip);
        Unloaded += (_, _) => { timer.Stop(); Watch(null); };
    }

    private void Watch(ProbeChip? next)
    {
        if (chip is not null) chip.PropertyChanged -= ChipChanged;
        chip = next;
        if (chip is null) return;
        chip.PropertyChanged += ChipChanged;
        Icon.Glyph = chip.Glyph;
        Title.Text = chip.Name;
        Unit.Text = chip.Unit;
        Lift(chip.Active);
        ShowSamples();
    }

    private void ChipChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProbeChip.Active)) Lift(chip!.Active);
        else if (e.PropertyName == nameof(ProbeChip.Samples)) ShowSamples();
    }

    private void Lift(bool active)
    {
        Lit.Opacity = active ? 1 : 0;
        var visual = ElementCompositionPreview.GetElementVisual(Root);
        var lift = new Vector3(0, active ? -8 : 0, 0);
        if (!animate) { visual.Properties.InsertVector3("Translation", lift); return; }
        var move = visual.Compositor.CreateSpringVector3Animation();
        move.FinalValue = lift;
        move.DampingRatio = 0.6f;
        move.Period = TimeSpan.FromMilliseconds(50);
        visual.StartAnimation("Translation", move);
    }

    private void ShowSamples()
    {
        var samples = chip!.Samples;
        var top = samples.Count == 0 ? 0 : samples.Max();
        for (var i = 0; i < bars.Length; i++)
        {
            if (i >= samples.Count) { bars[i].Visibility = Visibility.Collapsed; continue; }
            bars[i].Visibility = Visibility.Visible;
            var visual = ElementCompositionPreview.GetElementVisual(bars[i]);
            visual.CenterPoint = new Vector3(0, BarHeight, 0);
            var height = new Vector3(1, (float)(top <= 0 ? 1 : Math.Max(0.15, samples[i] / top)), 1);
            visual.StopAnimation("Scale");
            if (!animate || i < grown) { visual.Scale = height; continue; }
            var grow = visual.Compositor.CreateVector3KeyFrameAnimation();
            grow.InsertKeyFrame(0, new Vector3(1, 0, 1));
            grow.InsertKeyFrame(1, height, visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 1.4f), new Vector2(0.4f, 1)));
            grow.Duration = TimeSpan.FromMilliseconds(500);
            visual.StartAnimation("Scale", grow);
        }
        grown = samples.Count;

        if (samples.Count == 0) { timer.Stop(); shown = 0; Value.Text = "–"; return; }
        from = shown;
        to = samples[^1];
        if (!animate) { shown = to; Value.Text = ProbeRunner.Format(to); return; }
        clock.Restart();
        timer.Start();
    }

    private void Count()
    {
        var part = Math.Min(1, clock.Elapsed.TotalMilliseconds / CountMs);
        shown = from + (to - from) * (1 - Math.Pow(1 - part, 3));
        Value.Text = ProbeRunner.Format(part >= 1 ? to : shown);
        if (part >= 1) timer.Stop();
    }
}
