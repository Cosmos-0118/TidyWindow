using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What Scout asks Everything for: filters pushed down to it, the expressions it builds from typed text, and how matches are ranked.</summary>
public sealed class ScoutNativeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
    private const string Home = @"C:\Users\me";
    private static string Native(string text) => ScoutFilter.Parse(text, Now).Native();
    private static ScoutQuery Query(string text) => new(text, Home, Now);
    private static ScoutEntry Entry(string path, DateTimeOffset? modified = null, int runs = 0, bool folder = false) => new(path, folder, folder ? null : 100, modified ?? Now.AddDays(-400), RunCount: runs);

    // ---- filters pushed down to the index ----

    [Fact]
    public void ANegatedSizeIsPushedDownAndStillLeavesOutFolders()
    {
        var native = Native("-size:>1mb");
        Assert.Contains("!size:>=1048577", native);
        // A folder has no size here, so a negated size has to reject it as the in-app test does.
        Assert.Contains("file:", native);
        Assert.Contains("!size:<=1024", Native("-size:<=1kb"));
        Assert.DoesNotContain("!size", Native("size:>1mb"));
    }

    [Fact]
    public void ANegatedDateIsPushedDownAsADayRange()
    {
        var native = Native("-date:2026");
        Assert.StartsWith("!dm:2026-01-01..2026-12-31", native);
        Assert.Contains("dm:2026-01-01..2026-12-31", Native("date:2026"));
        Assert.DoesNotContain("!dm", Native("date:2026"));
    }

    [Fact]
    public void LeftOutWordsAndFoldersAreSearchedInWholePathsAndNamesOnlyInNameFilters()
    {
        Assert.Equal("!path:nowildcards:\"draft\"", Native("-draft"));
        Assert.Equal("!path:nowildcards:\"node_modules\"", Native("-in:node_modules"));
        Assert.Equal("nopath:nowildcards:\"setup\"", Native("name:setup"));
        Assert.Equal("<nopath:nowildcards:\"a\"|nopath:nowildcards:\"b\">", Native("name:a|b"));
        Assert.Equal("!nopath:nowildcards:\"x\"", Native("-name:x"));
        Assert.Equal("!<path:nowildcards:\"a\"|path:nowildcards:\"b\">", Native("-in:a|b"));
        // A folder to search in is matched by the search against whole paths, not pushed down as a term.
        Assert.Equal("", Native("in:downloads"));
    }

    [Fact]
    public void AKindThatIsFoldersOrExtensionsBecomesOneGroup()
    {
        Assert.StartsWith("<folder:|ext:", Native("kind:folder|image"));
        Assert.Contains("png", Native("kind:folder|image"));
        Assert.StartsWith("!<folder:|ext:", Native("-kind:folder|image"));
        Assert.Equal("file:", Native("kind:file|image"));
        Assert.Equal("folder:", Native("-kind:file"));
        Assert.Equal("folder:", Native("kind:folder"));
        Assert.Equal("", Native("kind:file|folder"));
    }

    [Fact]
    public void EmptyChildAndDepthFiltersAreNativeAndSayWhatTheyAre()
    {
        Assert.Equal("empty:", Native("is:empty"));
        Assert.Equal("empty:", Native("empty:yes"));
        Assert.Equal("!empty:", Native("-is:empty"));
        Assert.Equal("child:\"package.json\"", Native("child:package.json"));
        Assert.Equal("<child:\".git\"|child:\"package.json\">", Native("has:.git|package.json"));
        Assert.Equal("!child:\"x\"", Native("-child:x"));
        Assert.Equal("depth:3", Native("depth:3"));
        Assert.Equal("depth:2..4", Native("depth:2..4"));
        Assert.Equal("depth:>=3", Native("depth:>2"));
        Assert.Equal("depth:<=3", Native("depth:<4"));
        Assert.Contains("Empty folders", ScoutFilter.Parse("is:empty", Now).Chips);
        Assert.True(ScoutFilter.Parse("is:empty", Now).Narrows);
    }

    [Fact]
    public void DuplicateFiltersNeedEverythingAndAFolderSearchFindsNothingForThem()
    {
        Assert.Equal("dupe:", Native("dupe:name"));
        Assert.Equal("sizedupe:", Native("dupe:size"));
        var filter = ScoutFilter.Parse("dupe:size", Now);
        Assert.True(filter.RequiresEverything);
        Assert.False(filter.Allows(Entry(@"C:\a.txt")));
        Assert.False(ScoutFilter.Parse("kind:image", Now).RequiresEverything);
        // Not a filter: left as text rather than quietly matching everything.
        Assert.Equal("dupe:colour", ScoutFilter.Parse("dupe:colour", Now).Plain);
        Assert.Equal("-dupe:size", ScoutFilter.Parse("-dupe:size", Now).Plain);
    }

    [Fact]
    public void ValuesTheIndexCouldReadAsCommandsAreNeverFilters()
    {
        Assert.Equal("child:a\"b", ScoutFilter.Parse("child:a\"b", Now).Plain);
        Assert.Equal("child:a|b*", ScoutFilter.Parse("child:a|b*", Now).Plain);
        Assert.Equal("depth:x", ScoutFilter.Parse("depth:x", Now).Plain);
        Assert.Equal("depth:5..2", ScoutFilter.Parse("depth:5..2", Now).Plain);
        // Typed words stay inside their quotes, whatever they contain.
        var native = Native("-a<b>|c");
        Assert.Equal("!path:nowildcards:\"a<b>|c\"", native);
    }

    [Fact]
    public void UsedAndFrequentAreASortByRunCountAndTheIndexKeepsThatOrderReady()
    {
        Assert.Equal(ScoutSort.Frequent, ScoutFilter.Parse("sort:used", Now).Sort);
        Assert.Equal(ScoutSort.Frequent, ScoutFilter.Parse("sort:frequent", Now).Sort);
        Assert.Equal(20u, Query("report sort:used").NativeSort);
        var ranked = Query("report sort:used").Rank([Entry(@"C:\Users\me\report-a.txt", runs: 1), Entry(@"C:\Users\me\report-b.txt", runs: 9), Entry(@"C:\Users\me\report-c.txt")], ScoutItemKind.All);
        Assert.Equal(["report-b.txt", "report-a.txt", "report-c.txt"], ranked.Select(x => x.Name));
    }

    [Theory]
    [InlineData("kind:image size:>1mb date:30d -draft", true)]
    [InlineData("kind:folder|image", true)]
    [InlineData("-size:>1mb -date:2026 name:setup", true)]
    [InlineData("is:empty depth:3 child:x dupe:size", true)]
    [InlineData("kind:installer", false)]       // an .exe only counts when it is called setup, which the index cannot say
    [InlineData("-kind:installer", false)]
    [InlineData("name:café", false)]            // accents are compared in a different form
    [InlineData("-draft é", true)]              // plain words outside the filters are not part of the filter
    public void OnlyFiltersTheIndexCanAnswerExactlyAreFullyNative(string text, bool expected) =>
        Assert.Equal(expected, ScoutFilter.Parse(text, Now).IsFullyNative);

    [Fact]
    public void ANativeFilterAndTheInAppFilterAgreeOnWhatTheyKeep()
    {
        // The single-query path trusts the index, so the in-app test is held to the same answers.
        var filter = ScoutFilter.Parse("kind:folder|image -draft", Now);
        Assert.True(filter.IsFullyNative);
        Assert.True(filter.Allows(Entry(@"C:\p\photo.png")));
        Assert.True(filter.Allows(Entry(@"C:\p\pictures", folder: true)));
        Assert.False(filter.Allows(Entry(@"C:\p\draft-photo.png")));
        Assert.False(filter.Allows(Entry(@"C:\p\notes.txt")));
        // A negated size leaves out folders (they have none), exactly as the "file:" the index is given with it does.
        var sized = ScoutFilter.Parse("kind:folder|image -size:>1mb", Now);
        Assert.True(sized.IsFullyNative);
        Assert.True(sized.Allows(Entry(@"C:\p\photo.png")));
        Assert.False(sized.Allows(Entry(@"C:\p\pictures", folder: true)));
        Assert.False(sized.Allows(new ScoutEntry(@"C:\p\big.png", false, 5_000_000, Now)));
        Assert.Contains("file:", sized.Native());
    }

    [Fact]
    public void DepthIsCountedInParentFoldersLikeTheIndexCountsIt()
    {
        var filter = ScoutFilter.Parse("depth:3", Now);
        Assert.True(filter.Allows(Entry(@"C:\Users\me\a.txt")));
        Assert.False(filter.Allows(Entry(@"C:\Users\a.txt")));
        Assert.True(ScoutFilter.Parse("depth:2..4", Now).Allows(Entry(@"C:\Users\me\a.txt")));
        Assert.False(ScoutFilter.Parse("-depth:3", Now).Allows(Entry(@"C:\Users\me\a.txt")));
    }

    // ---- expressions built from typed text ----

    [Fact]
    public void OneNativeNameQueryFindsTheNameWithOrWithoutAnExtensionInsideTheFolderAndFilters()
    {
        Assert.Equal("<wfn:\"readme\"|wfn:\"readme.*\">", Query("readme").ExactAndStemExpression(ScoutItemKind.All, null));
        var scoped = Query("budget 2026 (final)").ExactAndStemExpression(ScoutItemKind.Files, @"C:\Users\me")!;
        Assert.StartsWith("file: <wfn:\"budget 2026 (final)\"|wfn:\"budget 2026 (final).*\">", scoped);
        Assert.EndsWith(" \"C:\\Users\\me\\\"", scoped);
        // The filters ride along, which the regular-expression pass it replaces could not do.
        Assert.Contains(" ext:", Query("kind:image readme").ExactAndStemExpression(ScoutItemKind.All, null));
        Assert.DoesNotContain("regex:", Query("readme").ExactAndStemExpression(ScoutItemKind.All, null));
    }

    [Theory]
    [InlineData("*.png")]
    [InlineData("d?ta")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a!b")]
    [InlineData("a:b")]
    [InlineData(@"docs\readme")]
    [InlineData("docs/readme")]
    [InlineData("\"quoted name\"")]
    [InlineData("kind:image")]
    public void TextThatCouldBeACommandOrAWildcardGetsNoExactNameQuery(string text) =>
        Assert.Null(Query(text).ExactAndStemExpression(ScoutItemKind.All, null));

    [Fact]
    public void NamesThatBeginWithOneWordAreAskedForOnlyForOnePlainWord()
    {
        Assert.Equal("startwith:\"report\"", Query("Report").StartWithExpression(ScoutItemKind.All, null));
        Assert.Equal("folder: startwith:\"report\" \"C:\\Users\\me\\\"", Query("report").StartWithExpression(ScoutItemKind.Folders, Home));
        Assert.Equal("startwith:\"report\"", Query("re\"port").StartWithExpression(ScoutItemKind.All, null));
        Assert.Null(Query("two words").StartWithExpression(ScoutItemKind.All, null));
        Assert.Null(Query("rep*").StartWithExpression(ScoutItemKind.All, null));
        Assert.Null(Query("report in:downloads").StartWithExpression(ScoutItemKind.All, null));
        // Whatever was typed stays inside its quotes.
        Assert.Equal("startwith:\"a<b>|c\"", Query("a<b>|c").StartWithExpression(ScoutItemKind.All, null));
    }

    [Fact]
    public void SeveralWordsAreSplitBetweenTheNameAndTheFolders()
    {
        var split = Query("tidywindow scout").SplitNameExpressions(ScoutItemKind.All, null);
        Assert.Equal(["nowildcards:\"scout\" path:nowildcards:\"tidywindow\"", "nowildcards:\"tidywindow\" path:nowildcards:\"scout\""], split);
        var three = Query("a1 b2 c3").SplitNameExpressions(ScoutItemKind.All, null);
        Assert.Equal("nowildcards:\"c3\" path:nowildcards:\"a1\" path:nowildcards:\"b2\"", three[0]);
        Assert.Equal("nowildcards:\"a1\" path:nowildcards:\"b2\" path:nowildcards:\"c3\"", three[1]);
        Assert.Empty(Query("a1 b2 c3 d4").SplitNameExpressions(ScoutItemKind.All, null));
        Assert.Empty(Query("one").SplitNameExpressions(ScoutItemKind.All, null));
        Assert.Empty(Query("a1 b*").SplitNameExpressions(ScoutItemKind.All, null));
        Assert.Empty(Query("a1 b2 in:downloads").SplitNameExpressions(ScoutItemKind.All, null));
        // Whatever was typed stays inside quotes.
        Assert.All(Query("a|b c<d").SplitNameExpressions(ScoutItemKind.All, null), x => Assert.DoesNotContain("<", x.Replace("\"c<d\"", "")));
    }

    [Fact]
    public void CloseMatchesTryTheCommonTypoFirstAndTheWiderNetOnlyIfThatFindsLittle()
    {
        var swaps = Query("reprot").SmartExpression(ScoutItemKind.All, null, ScoutSmartTier.Swaps)!;
        var full = Query("reprot").SmartExpression(ScoutItemKind.All, null, ScoutSmartTier.Full)!;
        Assert.Equal(full, Query("reprot").SmartExpression(ScoutItemKind.All, null));
        Assert.Contains("*report*", swaps);
        Assert.DoesNotContain("regex:", swaps);
        Assert.Contains("regex:", full);
        Assert.True(swaps.Length < full.Length);
        Assert.Null(Query("abc").SmartExpression(ScoutItemKind.All, null, ScoutSmartTier.Swaps));
        Assert.NotNull(Query("abc").SmartExpression(ScoutItemKind.All, null, ScoutSmartTier.Full));
    }

    // ---- ranking ----

    [Fact]
    public void OnlyFoldersDirectlyInTheProfileCountAsPersonal()
    {
        var query = Query("report");
        var mine = query.Score(Entry(@"C:\Users\me\Documents\report.txt"));
        var deep = query.Score(Entry(@"C:\Users\me\Tools\vendor\documents\report.txt"));
        var oneDrive = query.Score(Entry(@"C:\Users\me\OneDrive - Work\report.txt"));
        Assert.True(mine > deep, "a documents folder deep inside something else is not the person's Documents");
        Assert.True(oneDrive > deep);
        // Exactly the +30 for the personal folder: the paths are otherwise as deep as each other.
        Assert.Equal(30, query.Score(Entry(@"C:\Users\me\Documents\report.txt")) - query.Score(Entry(@"C:\Users\me\Projects\report.txt")));
    }

    [Fact]
    public void HiddenToolFoldersInTheProfileRankLowerUnlessTheSearchNamesThem()
    {
        var plain = Query("report");
        var hidden = plain.Score(Entry(@"C:\Users\me\.codex\report.txt"));
        var visible = plain.Score(Entry(@"C:\Users\me\codex\report.txt"));
        Assert.Equal(60, visible - hidden);
        Assert.True(plain.Score(Entry(@"C:\Users\me\.t3\report.txt")) < plain.Score(Entry(@"C:\Users\me\t3\report.txt")));
        // Asked for by name, the folder is not noise.
        var asked = Query("codex report");
        Assert.Equal(asked.Score(Entry(@"C:\Users\me\codex\report.txt")), asked.Score(Entry(@"C:\Users\me\.codex\report.txt")));
    }

    [Theory]
    [InlineData(@"C:\Users\me\Projects\app\cache\report.txt", "cache")]
    [InlineData(@"C:\Users\me\Projects\app\obj\report.txt", "obj")]
    [InlineData(@"C:\Users\me\Projects\app\bin\report.txt", "bin")]
    [InlineData(@"C:\Users\me\scoop\report.txt", "scoop")]
    public void ToolOutputFoldersRankLowerUnlessTheSearchNamesThem(string path, string folder)
    {
        var plain = Query("report");
        var neutral = path.Replace(@"\" + folder + @"\", @"\src\");
        Assert.True(plain.Score(Entry(path)) < plain.Score(Entry(neutral)));
        // Named in the search, the same folder is not noise: it scores as a folder that merely has the name inside a longer one.
        var asked = Query(folder + " report");
        Assert.Equal(asked.Score(Entry(path.Replace(@"\" + folder + @"\", @"\x" + folder + @"\"))), asked.Score(Entry(path)));
    }

    [Fact]
    public void WhatIsOpenedOftenRanksAboveAnEquallyGoodMatch()
    {
        var query = Query("report");
        var never = query.Score(Entry(@"C:\Users\me\Projects\report.txt"));
        var often = query.Score(Entry(@"C:\Users\me\Projects\report.txt", runs: 10));
        Assert.Equal(Math.Min(250, 40 + (int)(Math.Log2(11) * 45)), often - never);
        Assert.Equal(250, query.Score(Entry(@"C:\Users\me\Projects\report.txt", runs: 1_000_000)) - never);
        Assert.True(query.Score(Entry(@"C:\Users\me\Projects\report.txt", runs: 1)) > never);
        // Still only a tie-breaker between names: it cannot lift a path match over a name match.
        Assert.True(query.Score(Entry(@"C:\Users\me\Projects\report.txt")) > Query("report").Score(Entry(@"C:\Users\me\report\a.txt", runs: 1_000_000)));
    }

    [Fact]
    public void RecentChangesBreakTiesBetweenOtherwiseEqualMatches()
    {
        var query = Query("report");
        int At(double days) => query.Score(Entry(@"C:\Users\me\Projects\report.txt", Now.AddDays(-days)));
        Assert.Equal(25, At(2) - At(400));
        Assert.Equal(12, At(20) - At(400));
        Assert.Equal(0, At(60) - At(400));
        var ranked = query.Rank([Entry(@"C:\Users\me\Projects\a\report.txt", Now.AddDays(-300)), Entry(@"C:\Users\me\Projects\b\report.txt", Now.AddDays(-1))], ScoutItemKind.All);
        Assert.Equal(@"C:\Users\me\Projects\b\report.txt", ranked[0].FullPath);
    }
}
