using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class PixelSceneTests
{
    private const int Columns = 30, Rows = 12;

    [Theory]
    [InlineData(PixelSceneKind.Ready)]
    [InlineData(PixelSceneKind.Wake)]
    [InlineData(PixelSceneKind.Work)]
    [InlineData(PixelSceneKind.Copy)]
    [InlineData(PixelSceneKind.Random)]
    public void EverySceneLightsSomethingAndStaysInRange(PixelSceneKind scene)
    {
        var cells = new double[Columns * Rows];
        var random = new Random(1);
        for (var frame = 0; frame < 40; frame++)
        {
            PixelScene.Step(cells, Columns, Rows, scene, frame, random);
            Assert.All(cells, x => Assert.InRange(x, 0, 1));
            Assert.Contains(cells, x => x >= 0.99);
        }
    }

    [Fact]
    public void TheMeterStandsOnTheBottomRow()
    {
        var cells = new double[Columns * Rows];
        PixelScene.Step(cells, Columns, Rows, PixelSceneKind.Work, 0, new Random(1));
        for (var c = 0; c < Columns; c++) Assert.True(cells[(Rows - 1) * Columns + c] > 0, $"column {c} has no base");
    }

    [Fact]
    public void LitCellsFadeWhenNothingNewLandsOnThem()
    {
        var cells = new double[Columns * Rows];
        cells[Columns - 1] = 1;
        // On frame 0 the beam is in the first column, so the last one only fades.
        PixelScene.Step(cells, Columns, Rows, PixelSceneKind.Ready, 0, new Random(1));
        Assert.InRange(cells[Columns - 1], 0.01, 0.99);
    }

    [Fact]
    public void OpacitySnapsToAFewSteps()
    {
        Assert.Equal(PixelScene.Floor, PixelScene.Opacity(0));
        Assert.Equal(PixelScene.Floor, PixelScene.Opacity(0.1));
        Assert.Equal(1, PixelScene.Opacity(1));
        var steps = Enumerable.Range(0, 101).Select(i => PixelScene.Opacity(i / 100.0)).Distinct().ToList();
        Assert.True(steps.Count <= 5, $"{steps.Count} distinct opacities");
    }

    [Fact]
    public void AMismatchedGridIsRefused() =>
        Assert.Throws<ArgumentException>(() => PixelScene.Step(new double[5], Columns, Rows, PixelSceneKind.Work, 0, new Random(1)));
}
