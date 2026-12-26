using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class DrawerModelTests
{
    [Theory]
    [InlineData("**Safe to turn off.** Updates still install", "Safe to turn off.", " Updates still install")]
    [InlineData("No lead at all", "", "No lead at all")]
    [InlineData("A **later** pair stays as written", "", "A **later** pair stays as written")]
    [InlineData("**Never closed", "", "**Never closed")]
    [InlineData("", "", "")]
    public void OnlyAMarkedOpeningIsBold(string text, string lead, string rest) => Assert.Equal((lead, rest), DrawerLine.Split(text));

    [Theory]
    [InlineData(@"\Microsoft\Windows\PerformanceTrace\WhesvcToast", "WhesvcToast", @"\Microsoft\Windows\PerformanceTrace\")]
    [InlineData(@"C:\Program Files\Old Tool\", "Old Tool", @"C:\Program Files\")]
    [InlineData("whesvc", "whesvc", "")]
    [InlineData(@"C:\", @"C:\", "")]
    [InlineData("", "", "")]
    public void APathIsItsLastNameAndThePlaceThatHoldsIt(string path, string name, string where) => Assert.Equal((name, where), DrawerPart.SplitPath(path));

    [Theory]
    [InlineData(@"HKCU\Software\AppCompatFlags\Compatibility Assistant\Store", @"Compatibility Assistant\Store", @"HKCU\Software\AppCompatFlags\")]
    [InlineData(@"HKCU\Software", "Software", @"HKCU\")]
    public void AKeyCanKeepTheNameOfItsHolder(string path, string name, string where) => Assert.Equal((name, where), DrawerPart.SplitPath(path, parent: true));

    [Theory]
    [InlineData(0, 1, DrawerTone.Muted)]
    [InlineData(15, 0.5, DrawerTone.Muted)]
    [InlineData(27, 0.1, DrawerTone.Warn)]
    [InlineData(40, 0, DrawerTone.Warn)]
    public void ACountdownEmptiesAndTurnsAmberForItsLastDays(int day, double left, DrawerTone tone)
    {
        var from = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var line = DrawerLine.Countdown("text", from, from.AddDays(30), from.AddDays(day));
        Assert.Equal(left, line.Left!.Value, 6);
        Assert.Equal(tone, line.Tone);
    }

    [Fact]
    public void TheFullVersionFallsBackToTheShortOneAndCanLeaveALineOut()
    {
        Assert.Equal("short", new DrawerLine("Info", DrawerTone.Muted, "short").Shown(true));
        Assert.False(new DrawerLine("Info", DrawerTone.Muted, "short").HasMore);
        Assert.Equal("", new DrawerLine("Info", DrawerTone.Muted, "short", "").Shown(true));
        var onlyFull = new DrawerLine("Info", DrawerTone.Muted, "", "long");
        Assert.True(onlyFull.HasMore);
        Assert.Equal("", onlyFull.Shown(false));
        Assert.Equal("long", onlyFull.Shown(true));
    }

    [Fact]
    public void APartIsReadOutWithEverythingThatIsOnScreen()
    {
        Assert.Equal("whesvc, Service, PID 6240, Running", new DrawerPart("Server", "whesvc", "Service", "PID 6240", "Running", Good: true).AutomationName);
        Assert.Equal("MenuShowDelay, 400 → 200", new DrawerPart("Sliders", "MenuShowDelay", State: "200", Before: "400").AutomationName);
    }
}
