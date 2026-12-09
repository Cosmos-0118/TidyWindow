using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class PackageVersionComparerTests
{
    [Theory]
    [InlineData("1.0.9271", "1.0.9272", true)]            // Discord
    [InlineData("1.9", "1.10", true)]                      // numbers, not text
    [InlineData("20260611", "20260927", true)]             // MSYS2's calendar version
    [InlineData("1.0.114", "1.0.123", true)]               // GitHub Copilot CLI
    [InlineData("v1.2.3", "1.2.4", true)]                  // a leading v is not part of the version
    [InlineData("6.7.0.0", "6.7", false)]                  // trailing .0 is the same version
    [InlineData("6.7", "6.7.0.1", true)]
    [InlineData("1.0.1", "1.0.0", false)]                  // never a downgrade
    [InlineData("2.0", "2.0", false)]
    [InlineData("Unknown", "1.0", false)]                  // an unreadable version is never "older"
    [InlineData("1.0", "Unknown", false)]
    [InlineData("", "1.0", false)]
    [InlineData("< 1.2", "1.3", false)]                    // a range is not a version
    [InlineData("1.2.3…", "1.2.4", false)]                 // cut off by a narrow column
    public void OnlyARealStepForwardIsNewer(string installed, string available, bool expected)
        => Assert.Equal(expected, PackageVersionComparer.IsNewer(installed, available));

    [Theory]
    [InlineData("1.0.0-beta", "1.0.0")]      // same number: the stable release is a downgrade for a pre-release build per PreReleaseGuard
    [InlineData("0.1.14-nightly.20261205.5748", "0.1.14")]
    [InlineData("3.0.0-rc1", "2.9.9")]
    public void AStableReleaseIsNeverOfferedToANewerOrEqualPreRelease(string installed, string stable) =>
        Assert.False(PackageVersionComparer.IsNewer(installed, stable));

    [Fact]
    public void APreReleaseIsOlderThanItsOwnReleaseButNotOfferedItWhenGuarded()
    {
        Assert.True(PackageVersionComparer.Compare("1.0.0-beta.1", "1.0.0") < 0);
        Assert.True(PackageVersionComparer.Compare("1.0.0-beta.1", "1.0.0-beta.2") < 0);
        Assert.True(PackageVersionComparer.Compare("1.0.0-alpha", "1.0.0-beta") < 0);
        Assert.True(PackageVersionComparer.IsNewer("1.0.0-beta.1", "1.1.0"));
    }

    [Theory]
    [InlineData("6.7.0.0", "6.7", true)]
    [InlineData("v2", "2.0", true)]
    [InlineData("1.2", "1.3", false)]
    public void TheSameVersionIgnoresTrailingZerosAndPrefix(string left, string right, bool expected) =>
        Assert.Equal(expected, PackageVersionComparer.Same(left, right));

    [Theory]
    [InlineData("1.0.9271", true)]
    [InlineData("20260611", true)]
    [InlineData("Unknown", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ComparableMeansItIsAUsableVersion(string? text, bool expected) => Assert.Equal(expected, PackageVersionComparer.IsComparable(text));

    [Theory]
    [InlineData("26.1", "2026.1", false)]        // a calendar version for a small-number program is another scheme
    [InlineData("1.0.9271", "1.0.9272", true)]
    [InlineData("20260611", "20260927", true)]
    [InlineData("142.0.7444.60", "143.0.7500.1", true)]
    public void ACatalogVersionInAnotherNumberingSchemeIsNotAnUpdate(string installed, string latest, bool expected) =>
        Assert.Equal(expected, PackageVersionComparer.IsPlausibleUpdate(installed, latest));
}
