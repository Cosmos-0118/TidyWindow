using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class FixCardsTests
{
    private static IReadOnlyList<SearchField> Fields(FixItem x) =>
        [new(x.Name, 4), new(x.DisplayShort(), 4), new(string.Join(' ', x.Keywords), 3), new(x.Id.Replace('-', ' '), 2), new(x.Summary, 2), new(x.Effect, 1)];
    private static List<string> Find(string query) => FixText.Search(FixCatalog.Load(), query, Fields).Select(x => x.Id).ToList();

    [Fact]
    public void ACardHasAShortNameAndOneLine() => Assert.All(FixCatalog.Load(), x =>
    {
        Assert.InRange(x.DisplayShort().Length, 4, 34);
        Assert.InRange(x.DisplayDoes().Length, 10, 72);
        Assert.EndsWith(".", x.DisplayDoes());
        // A short name is only written when it says something the full one does not already say as briefly.
        Assert.True(x.Short.Length == 0 || x.Short.Length <= x.Name.Length, x.Id);
    });

    [Fact]
    public void CardsHaveDifferentNames()
    {
        var names = FixCatalog.Load().Select(x => x.DisplayShort()).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void WhatOnlyLooksIsKnownFromItsSteps()
    {
        var catalog = FixCatalog.Load();
        Assert.All(catalog.Where(x => x.IsDiagnosis), x => Assert.True(FixPlan.OnlyLooks(x), x.Id));
        // These two can change something, but only when an option is ticked.
        Assert.True(FixPlan.OnlyLooks(catalog.Single(x => x.Id == "fix-sleep")));
        Assert.True(FixPlan.OnlyLooks(catalog.Single(x => x.Id == "diagnose-audio")));
        Assert.False(FixPlan.OnlyLooks(catalog.Single(x => x.Id == "reset-dns")));
    }

    [Theory]
    [InlineData("internet problems", "internet")]
    [InlineData("my printer is not working!", "printer")]
    [InlineData("error 0x80070002", "error 0x80070002")]
    [InlineData("problems", "problems")]
    [InlineData("", "")]
    public void WordsThatOnlySaySomethingIsWrongAreLeftOut(string query, string meaning) => Assert.Equal(meaning, FixText.Meaning(query));

    [Theory]
    [InlineData("internet problems", "diagnose-network", "diagnose-printer")]
    [InlineData("internet problems", "refresh-network", "fix-printing")]
    [InlineData("printer not working", "diagnose-printer", "diagnose-network")]
    [InlineData("no sound", "diagnose-audio", "reset-dns")]
    [InlineData("wifi", "restart-wifi-services", "fix-printing")]
    [InlineData("0x80070002", "reset-windows-update", "restart-audio")]
    public void ASearchShowsWhatItIsAboutAndNotWhatOnlyBrushesTheWords(string query, string shown, string hidden)
    {
        var found = Find(query);
        Assert.Contains(shown, found);
        Assert.DoesNotContain(hidden, found);
    }
}
