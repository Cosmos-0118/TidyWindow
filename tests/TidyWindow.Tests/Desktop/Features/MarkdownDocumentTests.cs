using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class MarkdownDocumentTests
{
    private static IReadOnlyList<MarkdownBlock> Blocks(string markdown) => MarkdownDocument.Parse(markdown).Blocks;
    private static IReadOnlyList<MarkdownInline> Inlines(string markdown) => Assert.IsType<ParagraphBlock>(Assert.Single(Blocks(markdown))).Inlines;
    private static T Only<T>(string markdown) where T : MarkdownBlock => Assert.IsType<T>(Assert.Single(Blocks(markdown)));

    // ---- empty input ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t\n ")]
    [InlineData("<!-- only a template comment -->")]
    public void NothingToShowGivesAnEmptyDocument(string? markdown) => Assert.True(MarkdownDocument.Parse(markdown).IsEmpty);

    [Fact]
    public void CommentsAreHiddenLikeGitHubDoes()
    {
        var blocks = Blocks("Before\n\n<!-- hidden\nacross lines -->\n\nAfter <!-- inline --> text");
        Assert.Equal(2, blocks.Count);
        Assert.Equal("After  text", MarkdownDocument.PlainText(((ParagraphBlock)blocks[1]).Inlines));
    }

    // ---- headings ----

    [Theory]
    [InlineData("# One", 1)]
    [InlineData("## Two", 2)]
    [InlineData("### Three", 3)]
    [InlineData("#### Four", 4)]
    [InlineData("##### Five", 5)]
    [InlineData("###### Six", 6)]
    public void HeadingsKeepTheirLevel(string markdown, int level)
    {
        var heading = Only<HeadingBlock>(markdown);
        Assert.Equal(level, heading.Level);
        Assert.NotEmpty(heading.Inlines);
    }

    [Fact]
    public void HeadingsDropTheirClosingHashesAndKeepInlineFormatting()
    {
        var heading = Only<HeadingBlock>("## What's **new** ##");
        Assert.Equal("What's new", MarkdownDocument.PlainText(heading.Inlines));
        Assert.Contains(heading.Inlines, x => x is BoldInline);
    }

    [Theory]
    [InlineData("#nospace")]
    [InlineData("####### seven")]
    public void HashesWithoutASpaceOrPastSixAreOrdinaryText(string markdown) => Assert.IsType<ParagraphBlock>(Assert.Single(Blocks(markdown)));

    [Fact]
    public void ATitleEndingInAHashKeepsIt() => Assert.Equal("C#", MarkdownDocument.PlainText(Only<HeadingBlock>("# C#").Inlines));

    // ---- paragraphs ----

    [Fact]
    public void SoftWrappedLinesJoinIntoOneParagraph()
    {
        var inlines = Inlines("first line\nsecond line\r\nthird line");
        Assert.Equal("first line second line third line", Assert.IsType<TextInline>(Assert.Single(inlines)).Text);
    }

    [Fact]
    public void ABlankLineStartsANewParagraph() => Assert.Equal(2, Blocks("one\n\ntwo").Count);

    [Fact]
    public void TwoTrailingSpacesOrABackslashMakeAHardBreak()
    {
        Assert.Contains(Inlines("a  \nb"), x => x is LineBreakInline);
        Assert.Contains(Inlines("a\\\nb"), x => x is LineBreakInline);
        Assert.Contains(Inlines("a<br>b"), x => x is LineBreakInline);
    }

    // ---- emphasis ----

    [Fact]
    public void BoldInBothSpellings()
    {
        Assert.Equal("bold", MarkdownDocument.PlainText(Assert.IsType<BoldInline>(Assert.Single(Inlines("**bold**"))).Children));
        Assert.IsType<BoldInline>(Assert.Single(Inlines("__bold__")));
    }

    [Fact]
    public void ItalicInBothSpellings()
    {
        Assert.IsType<ItalicInline>(Assert.Single(Inlines("*italic*")));
        Assert.IsType<ItalicInline>(Assert.Single(Inlines("_italic_")));
    }

    [Fact]
    public void BoldItalicWithThreeMarks()
    {
        var node = Assert.IsType<BoldItalicInline>(Assert.Single(Inlines("***both***")));
        Assert.Equal("both", MarkdownDocument.PlainText(node.Children));
    }

    [Fact]
    public void StrikethroughNeedsTwoTildes()
    {
        Assert.IsType<StrikeInline>(Assert.Single(Inlines("~~gone~~")));
        Assert.Equal("~kept~", Assert.IsType<TextInline>(Assert.Single(Inlines("~kept~"))).Text);
    }

    [Fact]
    public void EmphasisNestsAndSitsInsideSentences()
    {
        var inlines = Inlines("Fixed **a *very* bad** crash in _setup_.");
        Assert.Equal(5, inlines.Count);
        var bold = Assert.IsType<BoldInline>(inlines[1]);
        Assert.Contains(bold.Children, x => x is ItalicInline);
        Assert.IsType<ItalicInline>(inlines[3]);
        Assert.Equal("Fixed a very bad crash in setup.", MarkdownDocument.PlainText(inlines));
    }

    [Theory]
    [InlineData("foo_bar_baz")]
    [InlineData("call my_function_name() now")]
    [InlineData("SOME_CONSTANT_VALUE")]
    public void SnakeCaseWordsAreLeftAlone(string markdown)
    {
        var inline = Assert.IsType<TextInline>(Assert.Single(Inlines(markdown)));
        Assert.Equal(markdown, inline.Text);
    }

    [Fact]
    public void AMarkFollowedByASpaceIsNotEmphasis() => Assert.Equal("2 * 3 * 4", Assert.IsType<TextInline>(Assert.Single(Inlines("2 * 3 * 4"))).Text);

    // ---- code ----

    [Fact]
    public void InlineCodeKeepsItsTextExactly()
    {
        var inlines = Inlines("Run `winget upgrade --all` then **wait**");
        Assert.Equal("winget upgrade --all", Assert.IsType<CodeInline>(inlines[1]).Code);
        Assert.IsType<BoldInline>(inlines[3]);
    }

    [Fact]
    public void FormattingInsideCodeIsNotInterpreted() => Assert.Equal("**not bold** and _x_", Assert.IsType<CodeInline>(Assert.Single(Inlines("`**not bold** and _x_`"))).Code);

    [Fact]
    public void DoubleBackticksHoldASingleOne() => Assert.Equal("a`b", Assert.IsType<CodeInline>(Assert.Single(Inlines("``a`b``"))).Code);

    [Fact]
    public void FencedCodeKeepsLanguageAndLayout()
    {
        var code = Only<CodeBlock>("```csharp\nvar x = 1;\n\n  if (x) { }\n```");
        Assert.Equal("csharp", code.Language);
        Assert.Equal("var x = 1;\n\n  if (x) { }", code.Code);
    }

    [Fact]
    public void TildeFencesWorkAndNeedNoLanguage()
    {
        var code = Only<CodeBlock>("~~~\nplain\n~~~");
        Assert.Equal("", code.Language);
        Assert.Equal("plain", code.Code);
    }

    [Fact]
    public void ALongerFenceIsClosedOnlyByAnotherAsLongAndMarkdownInsideStaysText()
    {
        var code = Only<CodeBlock>("````md\n```\n# not a heading\n```\n````");
        Assert.Equal("```\n# not a heading\n```", code.Code);
    }

    [Fact]
    public void AnUnclosedFenceRunsToTheEnd()
    {
        var blocks = Blocks("Intro\n\n```\nline 1\nline 2");
        Assert.Equal(2, blocks.Count);
        Assert.Equal("line 1\nline 2", Assert.IsType<CodeBlock>(blocks[1]).Code);
    }

    // ---- links ----

    [Fact]
    public void LinksKeepLabelAndAddress()
    {
        var link = Assert.IsType<LinkInline>(Assert.Single(Inlines("[the repo](https://github.com/Cosmos-0118/TidyWindow)")));
        Assert.Equal("the repo", link.Label);
        Assert.Equal("https://github.com/Cosmos-0118/TidyWindow", link.Url);
    }

    [Theory]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("[run](file:///C:/Windows/System32/calc.exe)")]
    [InlineData("[mail](mailto:someone@example.com)")]
    [InlineData("[odd](ms-settings:network)")]
    [InlineData("[relative](docs/readme.md)")]
    [InlineData("[data](data:text/html;base64,AAAA)")]
    public void OnlyWebAddressesBecomeLinks(string markdown)
    {
        var inlines = Inlines(markdown);
        Assert.DoesNotContain(inlines, x => x is LinkInline);
        // The label is still there to read.
        Assert.StartsWith(markdown[1..markdown.IndexOf(']')], MarkdownDocument.PlainText(inlines));
    }

    [Fact]
    public void BareAddressesBecomeLinksWithoutTheirTrailingPunctuation()
    {
        var inlines = Inlines("See https://example.com/a_b?x=1, and (http://example.org/page).");
        var links = inlines.OfType<LinkInline>().ToList();
        Assert.Equal(["https://example.com/a_b?x=1", "http://example.org/page"], links.Select(x => x.Url));
        Assert.All(links, link => Assert.Equal(link.Url, link.Label));
        Assert.Equal(",", ((TextInline)inlines[2]).Text[..1]);
    }

    [Fact]
    public void AngleBracketAddressesAreLinks()
    {
        var link = Assert.IsType<LinkInline>(Assert.Single(Inlines("<https://example.com/x>")));
        Assert.Equal("https://example.com/x", link.Url);
        Assert.DoesNotContain(Inlines("<javascript:alert(1)>"), x => x is LinkInline);
    }

    [Fact]
    public void AnAddressThatIsNotAWordBoundaryIsLeftAlone() => Assert.DoesNotContain(Inlines("xhttps://example.com"), x => x is LinkInline);

    [Fact]
    public void FormattedLabelsAreFlattenedAndImagesBecomeLinks()
    {
        Assert.Equal("bold link", Assert.IsType<LinkInline>(Assert.Single(Inlines("[**bold** link](https://example.com)"))).Label);
        var image = Assert.IsType<LinkInline>(Assert.Single(Inlines("![screenshot](https://example.com/a.png)")));
        Assert.Equal("screenshot", image.Label);
        Assert.Equal("https://example.com/a.png", image.Url);
    }

    [Fact]
    public void AddressesWithParenthesesAndTitlesAreRead()
    {
        Assert.Equal("https://en.wikipedia.org/wiki/Foo_(bar)", Assert.IsType<LinkInline>(Assert.Single(Inlines("[wiki](https://en.wikipedia.org/wiki/Foo_(bar))"))).Url);
        Assert.Equal("https://example.com", Assert.IsType<LinkInline>(Assert.Single(Inlines("[t](https://example.com \"a title\")"))).Url);
    }

    // ---- lists ----

    [Theory]
    [InlineData("- one\n- two", 2)]
    [InlineData("* one\n* two", 2)]
    [InlineData("+ one\n+ two", 2)]
    public void BulletsInEveryStyle(string markdown, int count)
    {
        var list = Only<ListBlock>(markdown);
        Assert.False(list.Ordered);
        Assert.Equal(count, list.Items.Count);
        Assert.All(list.Items, item => { Assert.Equal(0, item.IndentLevel); Assert.Null(item.Number); Assert.Null(item.Checked); });
    }

    [Fact]
    public void NumberedListsKeepTheirNumbers()
    {
        var list = Only<ListBlock>("1. first\n2. second\n3) third");
        Assert.True(list.Ordered);
        Assert.Equal([1, 2, 3], list.Items.Select(x => x.Number!.Value));
        var later = Only<ListBlock>("4. four\n5. five");
        Assert.Equal(4, later.Items[0].Number);
    }

    [Theory]
    [InlineData("- top\n  - nested\n    - deeper\n- back", new[] { 0, 1, 2, 0 })]
    [InlineData("- top\n    - nested by four\n- back", new[] { 0, 1, 0 })]
    [InlineData("1. step\n   - detail\n2. step", new[] { 0, 1, 0 })]
    [InlineData("- top\n\t- nested by a tab", new[] { 0, 1 })]
    public void NestingFollowsTheIndentation(string markdown, int[] levels)
    {
        var list = Only<ListBlock>(markdown);
        Assert.Equal(levels, list.Items.Select(x => x.IndentLevel));
    }

    [Fact]
    public void TaskItemsKeepWhetherTheyAreTicked()
    {
        var list = Only<ListBlock>("- [x] done\n- [X] also done\n- [ ] to do\n- [x]no space\n- plain");
        Assert.Equal([true, true, false, null, null], list.Items.Select(x => x.Checked));
        Assert.Equal("done", MarkdownDocument.PlainText(list.Items[0].Inlines));
        Assert.Equal("to do", MarkdownDocument.PlainText(list.Items[2].Inlines));
        Assert.Equal("[x]no space", MarkdownDocument.PlainText(list.Items[3].Inlines));
    }

    [Fact]
    public void ListItemsKeepTheirFormattingAndWrappedLines()
    {
        var list = Only<ListBlock>("- **Fixed**: a crash\n  that carried on\n- Added `--quiet`");
        Assert.Equal(2, list.Items.Count);
        Assert.IsType<BoldInline>(list.Items[0].Inlines[0]);
        Assert.Equal("Fixed: a crash that carried on", MarkdownDocument.PlainText(list.Items[0].Inlines));
        Assert.Contains(list.Items[1].Inlines, x => x is CodeInline);
    }

    [Fact]
    public void ABlankLineBetweenItemsKeepsOneList() => Assert.Equal(3, Only<ListBlock>("- a\n\n- b\n\n- c").Items.Count);

    [Fact]
    public void AListThatSwitchesKindStartsAnother()
    {
        var blocks = Blocks("- bullet\n1. number");
        Assert.Equal(2, blocks.Count);
        Assert.False(((ListBlock)blocks[0]).Ordered);
        Assert.True(((ListBlock)blocks[1]).Ordered);
    }

    [Fact]
    public void AListRightAfterAParagraphLineStillStarts()
    {
        var blocks = Blocks("Fixes:\n- one\n- two");
        Assert.IsType<ParagraphBlock>(blocks[0]);
        Assert.Equal(2, ((ListBlock)blocks[1]).Items.Count);
    }

    [Fact]
    public void EmphasisAtTheStartOfALineIsNotABullet()
    {
        Assert.IsType<ItalicInline>(Inlines("*emphasised* start")[0]);
        Assert.IsType<BoldInline>(Inlines("**bold** start")[0]);
    }

    // ---- quotes and callouts ----

    [Fact]
    public void ABlockQuoteJoinsItsLines()
    {
        var quote = Only<QuoteBlock>("> first\n> second with **bold**");
        Assert.Equal(CalloutKind.None, quote.Callout);
        Assert.Equal("first second with bold", MarkdownDocument.PlainText(quote.Inlines));
    }

    [Theory]
    [InlineData("NOTE", CalloutKind.Note)]
    [InlineData("TIP", CalloutKind.Tip)]
    [InlineData("IMPORTANT", CalloutKind.Important)]
    [InlineData("WARNING", CalloutKind.Warning)]
    [InlineData("CAUTION", CalloutKind.Caution)]
    [InlineData("warning", CalloutKind.Warning)]
    public void GitHubCalloutsAreRecognisedAndTheirMarkerDropped(string name, CalloutKind kind)
    {
        var quote = Only<QuoteBlock>($"> [!{name}]\n> Back up first.");
        Assert.Equal(kind, quote.Callout);
        Assert.Equal("Back up first.", MarkdownDocument.PlainText(quote.Inlines));
    }

    [Fact]
    public void AnUnknownCalloutNameIsJustQuotedText()
    {
        var quote = Only<QuoteBlock>("> [!MAYBE]\n> text");
        Assert.Equal(CalloutKind.None, quote.Callout);
        Assert.Contains("[!MAYBE]", MarkdownDocument.PlainText(quote.Inlines));
    }

    [Fact]
    public void ACalloutWithItsTextOnTheMarkerLineIsNotACallout() => Assert.Equal(CalloutKind.None, Only<QuoteBlock>("> [!NOTE] inline").Callout);

    // ---- rules and tables ----

    [Theory]
    [InlineData("---")]
    [InlineData("***")]
    [InlineData("___")]
    [InlineData("- - -")]
    [InlineData("-----")]
    public void HorizontalRules(string markdown) => Only<RuleBlock>(markdown);

    [Fact]
    public void RulesSeparateBlocks()
    {
        var blocks = Blocks("above\n\n---\n\nbelow");
        Assert.Collection(blocks, x => Assert.IsType<ParagraphBlock>(x), x => Assert.IsType<RuleBlock>(x), x => Assert.IsType<ParagraphBlock>(x));
    }

    [Fact]
    public void PipeTablesHaveHeadersAndRows()
    {
        var table = Only<TableBlock>("| Name | Size |\n|------|:----:|\n| `setup.exe` | 42 MB |\n| **zip** | 41 MB |");
        Assert.Equal(["Name", "Size"], table.Headers.Select(MarkdownDocument.PlainText));
        Assert.Equal(2, table.Rows.Count);
        Assert.IsType<CodeInline>(Assert.Single(table.Rows[0][0]));
        Assert.Equal("42 MB", MarkdownDocument.PlainText(table.Rows[0][1]));
        Assert.IsType<BoldInline>(Assert.Single(table.Rows[1][0]));
    }

    [Fact]
    public void TablesWithoutOuterPipesAndShortRowsAreEvened()
    {
        var table = Only<TableBlock>("a | b | c\n--- | --- | ---\n1 | 2\nx | y | z | extra");
        Assert.Equal(3, table.Headers.Count);
        Assert.All(table.Rows, row => Assert.Equal(3, row.Count));
        Assert.Empty(table.Rows[0][2]);
        Assert.Equal("z", MarkdownDocument.PlainText(table.Rows[1][2]));
    }

    [Fact]
    public void AnEscapedPipeStaysInsideItsCell()
    {
        var table = Only<TableBlock>("| a | b |\n|---|---|\n| x \\| y | z |");
        Assert.Equal("x | y", MarkdownDocument.PlainText(table.Rows[0][0]));
    }

    [Fact]
    public void ATableEndsAtTheFirstLineWithoutPipes()
    {
        var blocks = Blocks("| a |\n|---|\n| 1 |\nafter");
        Assert.IsType<TableBlock>(blocks[0]);
        Assert.IsType<ParagraphBlock>(blocks[1]);
    }

    [Theory]
    [InlineData("| a | b |\n| nothing | here |")]
    [InlineData("| a | b |\n|---|")]
    [InlineData("a | b")]
    public void PipesWithoutAProperSeparatorRowAreNotATable(string markdown) => Assert.DoesNotContain(Blocks(markdown), x => x is TableBlock);

    // ---- a whole release body ----

    [Fact]
    public void ARealisticReleaseBodyParsesIntoItsParts()
    {
        const string body = """
        ## What's New
        - **Update pill** in the sidebar
        - Rich release notes, see [the guide](https://example.com/guide)

        ### Fixes
        1. Setup no longer hangs
        2. `winget` output is shown

        > [!WARNING]
        > Close other windows first.

        | File | Size |
        |---|---|
        | Setup | 42 MB |

        ```powershell
        winget upgrade TidyWindow
        ```

        ---
        **Full Changelog**: https://github.com/Cosmos-0118/TidyWindow/compare/v5.0.0...v5.1.0
        """;
        var blocks = Blocks(body);
        Assert.Collection(blocks,
            x => Assert.Equal(2, Assert.IsType<HeadingBlock>(x).Level),
            x => Assert.Equal(2, Assert.IsType<ListBlock>(x).Items.Count),
            x => Assert.Equal(3, Assert.IsType<HeadingBlock>(x).Level),
            x => Assert.True(Assert.IsType<ListBlock>(x).Ordered),
            x => Assert.Equal(CalloutKind.Warning, Assert.IsType<QuoteBlock>(x).Callout),
            x => Assert.IsType<TableBlock>(x),
            x => Assert.Equal("powershell", Assert.IsType<CodeBlock>(x).Language),
            x => Assert.IsType<RuleBlock>(x),
            x => Assert.Contains(Assert.IsType<ParagraphBlock>(x).Inlines, i => i is LinkInline));
    }

    // ---- malformed input ----

    [Theory]
    [InlineData("**bold never closed", "**bold never closed")]
    [InlineData("a *", "a *")]
    [InlineData("_", "_")]
    [InlineData("a ****", "a ****")]
    [InlineData("~~", "~~")]
    [InlineData("a `code never closed", "a `code never closed")]
    [InlineData("[label](https://example.com", "[label](https://example.com")]
    [InlineData("[no target] and [another", "[no target] and [another")]
    [InlineData("\\", "\\")]
    [InlineData("<", "<")]
    public void UnclosedSyntaxStaysAsTheTextItWas(string markdown, string expected)
    {
        var text = MarkdownDocument.PlainText(Inlines(markdown));
        // A bare address inside is turned into a link whose label is the same text, so the plain text is the same either way.
        Assert.Equal(expected, text);
    }

    [Fact]
    public void ManyUnclosedMarksFinishQuickly()
    {
        var hostile = string.Concat(Enumerable.Repeat("**a *b _c ~~d `e [f ", 3000));
        var started = DateTime.UtcNow;
        var document = MarkdownDocument.Parse(hostile);
        Assert.False(document.IsEmpty);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void DeeplyNestedAndHugeInputNeitherHangsNorThrows()
    {
        var nested = string.Concat(Enumerable.Repeat("**_~~", 2000)) + "x" + string.Concat(Enumerable.Repeat("~~_**", 2000));
        Assert.False(MarkdownDocument.Parse(nested).IsEmpty);
        var huge = new string('a', MarkdownDocument.MaxLength * 2);
        var text = MarkdownDocument.PlainText(Inlines(huge));
        Assert.Equal(MarkdownDocument.MaxLength, text.Length);
        Assert.False(MarkdownDocument.Parse(string.Concat(Enumerable.Repeat("> ", 5000)) + "quote").IsEmpty);
        Assert.False(MarkdownDocument.Parse(string.Concat(Enumerable.Repeat("- ", 5000)) + "item").IsEmpty);
    }

    [Fact]
    public void StrayControlCharactersAndLoneBracketsAreHarmless()
    {
        Assert.False(MarkdownDocument.Parse("\0\u0001 ]]] ((( )))[ ](\n|\n|||\n---|").IsEmpty);
        Assert.False(MarkdownDocument.Parse("| |\n|-|\n").IsEmpty);
    }
}
