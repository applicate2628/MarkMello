using System.Reflection;
using System.Runtime.CompilerServices;
using MarkMello.Domain.Diagnostics;

namespace MarkMello.Domain.Tests;

public sealed class MarkdownMathHealthAnalyzerTests
{
    private static readonly string[] ExpectedDefectKinds =
    {
        "WrappedInlineMath",
        "LatexDisplayMath",
        "BareParenthesizedInlineMath",
        "CorruptedLatexCommandEscape",
    };

    // The analyzer offers only analyzer-minted, line-local range repairs and produces
    // no text outside explicit application. These three helpers carry the oracles the
    // retired members used to carry, so an assertion below means what it meant before.
    //
    //   ApplyAll            — the "apply everything" convenience production
    //                         deliberately no longer offers. Asserting the SOURCE comes
    //                         back is strictly stronger than the old
    //                         "RepairedText == text": it says the offered edits are
    //                         non-destructive, not merely that a string the flow will
    //                         never use happened to match.
    //   KnownCorrections    — exactly the retired RepairableDefectCount: it was
    //                         incremented once per Repaired: true defect and never
    //                         otherwise.
    //   WithoutKnownCorrection — likewise the retired UnrepairableDefectCount.
    //
    // What no helper can carry is the fold's OUTPUT text, because nothing produces it
    // any more. Those assertions became (HasKnownCorrection, JoinedLineCount) pairs:
    // the span closed, and it spanned exactly these lines. The whitespace normalization
    // inside a fold is no longer observable, and that is an accepted coverage loss.

    private static string ApplyAll(MarkdownMathHealthResult result)
        => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
            result,
            result.Defects.SelectMany(defect => defect.DelimiterFixes));

    private static int Fixable(MarkdownMathHealthResult result)
        => result.Defects.Count(defect => defect.DelimiterFixes.Count > 0);

    private static int KnownCorrections(MarkdownMathHealthResult result)
        => result.Defects.Count(defect => defect.HasKnownCorrection);

    private static int WithoutKnownCorrection(MarkdownMathHealthResult result)
        => result.Defects.Count(defect => !defect.HasKnownCorrection);

    /// <summary>
    /// A string instance no literal is interned to, so <c>Assert.Same</c> below tests
    /// reference identity rather than the interning table.
    /// </summary>
    private static string Fresh(string text) => new(text.ToCharArray());

    [Fact]
    public void CleanDocumentHasNoDefects()
    {
        const string text = "Intro $a + b = c$ done.\n\nNext $x^2$ line.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void WrappedInlineMathIsDetectedAndClassifiedButOffersNoEdit()
    {
        // A single $…$ span hard-wrapped across two source lines. The analyzer knows
        // what the corrected text would be; it offers no way to write it, because
        // writing it means combining two source lines.
        const string text = "Notation: $W_{ij} \\equiv\n\\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.Equal(1, defect.LineNumber);
        Assert.True(defect.HasKnownCorrection);
        Assert.Equal(2, defect.JoinedLineCount);
        Assert.Empty(defect.DelimiterFixes);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void TwoWrappedSpansAreEachClassifiedAndNeitherOffersAnEdit()
    {
        const string text = "$W_{ij} \\equiv\n\\lambda_{i}$ tail\nplain line\n$a =\nb$ end\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, KnownCorrections(result));
        Assert.Equal(0, Fixable(result));
        Assert.All(
            result.Defects,
            defect => Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind));
        Assert.All(result.Defects, defect => Assert.Empty(defect.DelimiterFixes));
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void CrlfLineEndingsSurviveAWrappedSpanClassification()
    {
        const string text = "plain\r\n$a +\r\nb$ tail\r\nmore\r\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result)); // byte-identical, CRLF intact
    }

    [Fact]
    public void DollarInsideInlineCodeIsIgnored()
    {
        const string text = "Use `price = $5` here and `$x$` literal.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void DollarInsideFencedCodeBlockIsIgnored()
    {
        const string text = "```bash\necho $HOME\nx=$((1+2))\n```\n$a + b$ ok\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void EscapedDollarIsLiteralNotADelimiter()
    {
        const string text = "Costs \\$5 and \\$10 today.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void DisplayMathBlockIsNotTreatedAsInline()
    {
        const string text = "before\n$$\na + b = c\n$$\nafter $x$ ok\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void WholeLineDisplayMathIsNotTreatedAsInline()
    {
        const string text = "intro\n$$a + b = c$$\noutro\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void JoinDoesNotCrossBlankLineLeavingResidueWithoutAKnownCorrection()
    {
        // Open span, then a blank line before any close → genuine missing $.
        const string text = "$a +\n\nb plain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(1, WithoutKnownCorrection(result));
        // The fold stopped at the blank line: it consumed nothing.
        Assert.Equal(1, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void JoinedButStillOpenSpanHasNoKnownCorrectionAndOffersNoEdit()
    {
        // A missing closing $ whose span crosses NON-blank lines: the fold walks them
        // but the span is STILL open afterward. It must be reported exactly ONCE and
        // never as a correction the analyzer knows — while this pass still produced
        // text, counting it repairable let the banner offer a "fix" that collapsed the
        // lines WITHOUT closing the math, then hid the still-broken document behind a
        // re-scan.
        const string text = "$a +\nb plain\nc plain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(1, WithoutKnownCorrection(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.False(defect.HasKnownCorrection);
        Assert.Empty(defect.DelimiterFixes);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void MultiLineWrapIsOneDefectSpanningAllSegments()
    {
        const string text = "$a +\nb +\nc$ done\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(3, result.Defects[0].JoinedLineCount);
        Assert.Empty(result.Defects[0].DelimiterFixes);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void TwoSeparateWrapsAreBothClassified()
    {
        const string text = "$a =\nb$ first\nplain middle\n$c =\nd$ second\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal("1,4", string.Join(",", result.Defects.Select(defect => defect.LineNumber)));
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void BridgingLineClosesOneSpanAndOpensTheNextInOneFoldSession()
    {
        // The middle source line closes the first span AND opens the second, so both
        // interior newlines are inside a span — one fold session spanning three lines.
        const string text = "$a =\nb$ mid text $c =\nd$ end\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(3, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void NullOrEmptyIsClean()
    {
        Assert.False(MarkdownMathHealthAnalyzer.Analyze("").HasDefects);
        Assert.False(MarkdownMathHealthAnalyzer.Analyze(null!).HasDefects);
        Assert.Equal(string.Empty, MarkdownMathHealthAnalyzer.Analyze("").SourceText);
        Assert.Equal(string.Empty, MarkdownMathHealthAnalyzer.Analyze(null!).SourceText);
    }

    [Fact]
    public void MultiLineLatexDisplayIsConvertedToDollarDisplay()
    {
        const string text = "Maxwell:\n\n\\[\n\\nabla \\times \\mathbf E = -j\\omega \\mathbf B,\n\\]\n\ntail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, Fixable(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(3, defect.LineNumber); // 1-based line of the "\[" open
        Assert.Equal(3, defect.JoinedLineCount); // \[ + body + \]
        Assert.True(defect.HasKnownCorrection);
        // One fix per DELIMITER line. The body line between them is named by neither,
        // so no set of fixes can reach it.
        Assert.Equal("3,5", string.Join(",", defect.DelimiterFixes.Select(fix => fix.LineNumber)));
        Assert.Equal("2,4", string.Join(",", defect.DelimiterFixes.Select(fix => fix.LineIndex)));
        Assert.Equal(
            "Maxwell:\n\n$$\n\\nabla \\times \\mathbf E = -j\\omega \\mathbf B,\n$$\n\ntail\n",
            ApplyAll(result));
    }

    [Fact]
    public void SingleLineLatexDisplayIsConvertedToDollarDisplay()
    {
        const string text = "before\n\\[ E = mc^2 \\]\nafter\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, Fixable(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(1, defect.JoinedLineCount);
        Assert.Equal(2, Assert.Single(defect.DelimiterFixes).LineNumber);
        Assert.Equal("before\n$$ E = mc^2 $$\nafter\n", ApplyAll(result));
    }

    [Fact]
    public void InlineLatexDelimitersAreLeftUntouched()
    {
        // The renderer already accepts \( … \); it is not a defect.
        const string text = "With \\(e^{j\\omega t}\\) and \\(j^2=-1\\) inline.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void LatexDisplayConversionPreservesCrlf()
    {
        const string text = "a\r\n\\[\r\nx = y\r\n\\]\r\nb\r\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, Fixable(result));
        Assert.Equal("a\r\n$$\r\nx = y\r\n$$\r\nb\r\n", ApplyAll(result));
    }

    [Fact]
    public void LatexDisplayInsideFencedCodeBlockIsIgnored()
    {
        const string text = "```text\n\\[\nnot math\n\\]\n```\nplain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void MultipleLatexDisplayBlocksAreAllConverted()
    {
        const string text = "\\[\na = b\n\\]\n\n\\[\nc = d\n\\]\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, Fixable(result));
        Assert.Equal("$$\na = b\n$$\n\n$$\nc = d\n$$\n", ApplyAll(result));
    }

    [Fact]
    public void UnterminatedLatexDisplayOpenIsReportedWithoutAKnownCorrection()
    {
        // "\[" with no matching "\]" before the blank-line boundary.
        const string text = "\\[\na = b\n\nplain paragraph\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(1, WithoutKnownCorrection(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.False(defect.HasKnownCorrection);
        // Not knowing where the block ends means not knowing which lines to name, so
        // no fix is minted and the surface offers nothing here.
        Assert.Empty(defect.DelimiterFixes);
        Assert.Equal(text, ApplyAll(result)); // unchanged — no guess
    }

    [Fact]
    public void LatexDisplayAndWrappedInlineAreBothDetectedAndOrdered()
    {
        // A \[ … \] display block followed by a hard-wrapped $…$ inline span. THE
        // headline of this contract: applying everything offered converts the
        // delimiters and leaves the wrapped span exactly where the author put it.
        const string text = "\\[\na = b\n\\]\nNote $x +\ny$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, KnownCorrections(result));
        Assert.Equal(1, Fixable(result));
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, result.Defects[0].Kind);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, result.Defects[1].Kind);
        Assert.True(result.Defects[0].LineNumber < result.Defects[1].LineNumber);
        Assert.Equal("$$\na = b\n$$\nNote $x +\ny$ tail\n", ApplyAll(result));
    }

    [Fact]
    public void ApplyingEveryDelimiterFixLeavesNothingLeftToFix()
    {
        const string text = "\\[\n\\nabla \\cdot \\mathbf D = \\rho\n\\]\n";

        var first = MarkdownMathHealthAnalyzer.Analyze(text);
        Assert.Equal(1, Fixable(first));

        var applied = ApplyAll(first);
        var second = MarkdownMathHealthAnalyzer.Analyze(applied);

        Assert.False(second.HasDefects);
        Assert.Equal(applied, ApplyAll(second));
    }

    [Fact]
    public void TableRowWithOddCurrencyDollarsIsNotADefect()
    {
        // A price row carries an ODD number of currency '$'. The per-line span scan
        // necessarily reads that as "an inline span is still open", but a table row
        // is exactly one line by the format's rules — this is currency, not a
        // hard-wrapped formula.
        const string text =
            "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | Plus $20; more in Pro $100/$200 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(text, ApplyAll(result)); // byte-identical
    }

    [Fact]
    public void MultiRowCurrencyTableSurvivesIntact()
    {
        // The operator's shape: several rows each carrying an odd '$' count. Before
        // the table-row boundary the fold swallowed rows 1-3 into a single line and
        // rows 4-5 into another, silently eating four of the table's rows and
        // reporting it as a successful repair.
        const string text =
            "| # | Model | Price |\n"
            + "| ---: | --- | --- |\n"
            + "| 1 | Alpha | Plus $20; more in Pro $100/$200 |\n"
            + "| 2 | Beta | Max $100/$200 |\n"
            + "| 3 | Gamma | Pro $20; more in Max $100/$200 |\n"
            + "| 4 | Delta | Qoder Pro $20; Pro+ $60; Ultra $200 |\n"
            + "| 5 | Eps | Moderato $19; Allegro $99 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
        // 7 source lines + the empty tail after the trailing newline: no row eaten.
        Assert.Equal(8, ApplyAll(result).Split('\n').Length);
    }

    [Fact]
    public void HardWrappedInlineMathIsStillDetectedWhenATableIsPresent()
    {
        // The boundary must not disable the pass: a genuine hard-wrapped span next
        // to a currency table is still detected and classified.
        const string text =
            "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | Plus $20; Max $100/$200 |\n"
            + "\n"
            + "Notation: $W_{ij} \\equiv\n"
            + "\\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.Equal(5, defect.LineNumber);
        Assert.True(defect.HasKnownCorrection);
        Assert.Equal(2, defect.JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void WrapJoinNeverSwallowsATableRow()
    {
        // A genuinely unclosed span sitting directly above a table: the fold must stop
        // at the table's header row rather than walk it. JoinedLineCount == 1 is what
        // pins that — without the boundary the fold reaches an even '$' count on the
        // last row, "closes", and reports a four-line correction over the table.
        const string text =
            "Note $a +\n"
            + "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | $20; Max $100/$200 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(1, WithoutKnownCorrection(result));
        Assert.Equal(1, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void TableHeaderRowWithOddDollarIsNotADefect()
    {
        // The header line above the delimiter is part of the table too. A lone '$'
        // in a column title is not an unclosed span, and reporting it would put the
        // banner's "this document is broken" on a perfectly good table.
        const string text =
            "| Plan | Price in $ |\n"
            + "| --- | --- |\n"
            + "| Pro | 20 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void PipelessTableRowWithOddCurrencyIsNotADefect()
    {
        // Markdown allows rows without leading/trailing pipes. The rule is anchored
        // on the delimiter row, so those tables are recognized too.
        const string text =
            "Plan | Price\n"
            + "--- | ---\n"
            + "Pro | Plus $20; Ultra $100/$200\n"
            + "Free | none\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void PipelessDashRunIsNotATableDelimiterSoWrappedMathStillFolds()
    {
        // "---" with no pipe is a setext underline / thematic break, never a table
        // delimiter. Accepting it as one would start a phantom table and suppress
        // the real detection on the lines below.
        const string text = "a | b\n---\n$x +\ny$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void DelimiterShapedLineInsideFencedCodeDoesNotStartATable()
    {
        // A fenced block holding table-looking text must not mark the lines that
        // follow the fence as table rows, or a real wrap below it stops being seen.
        const string text =
            "```text\n"
            + "Plan | Price\n"
            + "--- | ---\n"
            + "```\n"
            + "Notation: $a +\n"
            + "b$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(5, Assert.Single(result.Defects).LineNumber);
        Assert.Equal(2, result.Defects[0].JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    // --- INDENTED code blocks. The fenced block's twin, and blind in exactly the
    // same way until MarkdownIndentedCodeTracker was shared with this analyzer.
    // Measured before the fix: '    $ echo one' / '    $ echo two' produced
    // defects=1 repairable=1 and a "repair" that emitted
    // '    $ echo one $ echo two' — two shell commands merged into one line the
    // reader would then copy and run. ---

    [Fact]
    public void IndentedCodeBlockWithTwoShellPromptsIsNotADefect()
    {
        const string text = "Run this:\n\n    $ echo one\n    $ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(text, ApplyAll(result)); // byte-identical
    }

    [Fact]
    public void IndentedCodePriceLinesAreNotFolded()
    {
        // The same shape carrying currency instead of a prompt: an odd '$' count
        // per line, which the per-line span scan necessarily reads as "still open".
        const string text = "Costs:\n\n    $20 and\n    $30 total\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void LatexDisplayInsideAnIndentedCodeBlockIsNotConverted()
    {
        // Pass 1 was blind the same way pass 2 was: measured before the fix, the
        // indented line came back as '    $$ x $$', silently editing code.
        const string text = "Run this:\n\n    \\[ x \\]\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, Fixable(result));
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void BareLatexOpenInsideAnIndentedCodeBlockIsNotConverted()
    {
        const string text = "Run this:\n\n    \\[\n    x\n    \\]\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, Fixable(result));
        Assert.Equal(text, ApplyAll(result));
    }

    [Theory]
    [InlineData("- item\n\n      \\[ x \\]\n")]
    [InlineData("- item\n# heading\n\n    \\[ x \\]\n")]
    [InlineData("paragraph\nordinary lazy continuation\n2. lazy ordered\n\n    \\[ x \\]\n")]
    [InlineData("- item\n> quote\n\noutside\n\n    \\[ x \\]\n")]
    public void R45CodeOutcomesDoNotOfferLatexDisplayRepairs(string text)
    {
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void FourSpaceIndentedWrappedMathInsideAListItemIsStillDetected()
    {
        // THE trade the predicate exists to protect. CommonMark 0.31.2: "if there
        // is any ambiguity between an interpretation of indentation as a code
        // block and as indicating that material belongs to a list item, the list
        // item interpretation takes precedence."
        const string text =
            "- item\n"
            + "\n"
            + "    Notation: $W_{ij} \\equiv\n"
            + "    \\lambda_{i}$ **(11)**\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void IndentedContinuationOfAParagraphIsStillDetected()
    {
        // CommonMark: "an indented code block cannot interrupt a paragraph, so
        // there must be a blank line between a paragraph and a following indented
        // code block." An author who indents the continuation of a hard-wrapped
        // formula is writing prose, and the fold must still reach it.
        //
        // This is also the shape that would break first if the tracker ever widened
        // to open a block after a non-blank line: measured, under such a widening the
        // fold loop's indented-code arm turns THIS test red, and with that arm removed
        // the same widening walks the "code" line into the formula with the whole
        // suite still green. The arm is inert today and load-bearing the moment the
        // predicate moves.
        const string text = "Notation: $W_{ij} \\equiv\n    \\lambda_{i}$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(0, WithoutKnownCorrection(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void ThreeSpaceIndentedWrappedMathIsStillDetected()
    {
        // Three columns is one short of a code block, so this is mathematics.
        const string text = "Text.\n\n   $W_{ij} \\equiv\n   \\lambda_{i}$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void TabIndentedCodeBlockIsNotADefect()
    {
        // CommonMark "Tabs": a tab advances to the next 4-column tab stop, so one
        // leading tab opens a code block exactly as four spaces do.
        const string text = "Run this:\n\n\t$ echo one\n\t$ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void IndentedCodeAtTheStartOfTheDocumentIsNotADefect()
    {
        // There is no blank line to enter on, so the start of the text has to
        // count as one — otherwise a document that opens with a transcript is
        // reported on its first two lines.
        const string text = "    $ echo one\n    $ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void IndentedCodeDetectionResumesOnceTheListHasClosed()
    {
        // A container marker latches detection OFF (see the list-item test above).
        // It must latch back ON, or one bullet near the top of a README disables
        // the boundary for every transcript below it — and the operator's own
        // buglog README is exactly that document.
        const string text =
            "- item\n"
            + "\n"
            + "Paragraph.\n"
            + "\n"
            + "    $ echo one\n"
            + "    $ echo two\n"
            + "\n"
            + "Done.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void CodeBlockEndsAtTheFirstUnindentedLineSoAWrapBelowItIsStillSeen()
    {
        // The exit rule: "any non-blank line with fewer than four spaces of
        // indentation ends the code block immediately." Without it the block runs
        // to the end of the document and the pass is dead below the first
        // transcript.
        const string text = "Run this:\n\n    $ echo one\n\nNotation: $a +\nb$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(5, Assert.Single(result.Defects).LineNumber);
        Assert.Equal(2, result.Defects[0].JoinedLineCount);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void TrackerStateIsFrozenAcrossAFencedBlockJustAsItIsInTheRenderer()
    {
        // Fenced lines are consumed before the tracker sees them — here and in the
        // renderer alike — so tracker state is frozen across a fence and an open
        // indented block stays open. What the freeze answers HERE is right:
        // measured against Markdig, the renderer's own CommonMark parser, the two
        // prompt lines below parse as their own CodeBlock, because a fenced block
        // is not a paragraph and an indented code block therefore has nothing to
        // interrupt. The parity with the renderer is the point: one predicate, fed
        // the same way from both callers.
        //
        // What this does NOT pin is that the freeze is harmless. It errs toward
        // NOT code: measured, "Text." / fence / "    $ echo one" / "    $ echo two"
        // is folded into one accumulated line and reported as a known correction.
        // That path is filed as
        // work-items/bugs/2026-08-20-health-analyzer-repair-merges-indented-code-lines.md
        // and is not fixed by this change. Under this contract it can no longer
        // WRITE that line — the fold produces no text — but a wrong report is still
        // a wrong report.
        const string text =
            "Text.\n"
            + "\n"
            + "    $ echo one\n"
            + "```text\n"
            + "x\n"
            + "```\n"
            + "    $ echo two\n"
            + "    $ echo three\n"
            + "\n"
            + "Done.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void AWholeLineDisplayFormulaBreaksTheFoldAndIsNotSwallowed()
    {
        // The fold is the SECOND line-consuming mechanism in this pass, and its
        // break set has to mirror the loop's skip set member for member. The
        // whole-line "$$ ... $$" member was missing, so a line with an open inline
        // span folded the display formula below it into the paragraph: the source
        // below became "Notation: $W = $$ E = mc^2 $$ x$ tail" and the rendered
        // document went from three blocks (paragraph, math, paragraph) to one.
        //
        // JoinedLineCount == 1 on every defect is what pins the break now that the
        // accumulated text is not observable: the fold consumed nothing.
        const string text =
            "Notation: $W =\n"
            + "$$ E = mc^2 $$\n"
            + "x$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Fact]
    public void AListItemBelowAnOpenSpanIsNotAContinuationSoBothPricesSurvive()
    {
        // Rule G. The fold strips WHITESPACE from the line it appends, and a list
        // marker is not whitespace, so it used to survive into the middle of the
        // accumulated line: these two items became "- Basic $20 - Pro $30", out of
        // which the renderer built a formula reading "20 - Pro" — fabricated entirely
        // from the second line's marker.
        const string text = "- Basic $20\n- Pro $30\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Fact]
    public void AQuotedContinuationIsRefusedWhileALazyOneStillFolds()
    {
        // THE discrimination rule G exists to make: same quote, same formula, and
        // the two differ only in whether line two carries the marker.
        //
        // Marked — line two opens a block of its own, so it is not the rest of line
        // one's inline content. Folding it put the marker INSIDE the span, which
        // then closed around "= >", a different formula than the author wrote.
        const string marked = "> Text $E =\n> mc^2$ more.\n";

        var markedResult = MarkdownMathHealthAnalyzer.Analyze(marked);

        Assert.Equal(marked, ApplyAll(markedResult));
        Assert.Equal(0, KnownCorrections(markedResult));
        Assert.All(markedResult.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));

        // Lazy — line two carries no marker, so markdown reads it as a lazy
        // continuation of the quoted paragraph. It IS the rest of the span.
        const string lazy = "> Text $E =\nmc^2$ more.\n";

        var lazyResult = MarkdownMathHealthAnalyzer.Analyze(lazy);

        Assert.Equal(lazy, ApplyAll(lazyResult));
        Assert.Equal(1, KnownCorrections(lazyResult));
        Assert.Equal(2, Assert.Single(lazyResult.Defects).JoinedLineCount);
    }

    [Fact]
    public void AQuoteMarkerIsRefusedAtAnyDepthOrNesting()
    {
        // Rule G is derived from "a line that opens a block is never a
        // continuation", not enumerated from the shapes it happens to catch, so
        // extra quote depth and a list nested inside a quote need no separate arms
        // — they are the same invariant.
        const string deeper = ">> Text $E =\n>> mc^2$ more.\n";
        const string nested = "> - item $E =\n>   mc^2$ done.\n";

        var deeperResult = MarkdownMathHealthAnalyzer.Analyze(deeper);
        var nestedResult = MarkdownMathHealthAnalyzer.Analyze(nested);

        Assert.Equal(deeper, ApplyAll(deeperResult));
        Assert.Equal(0, KnownCorrections(deeperResult));
        Assert.Equal(nested, ApplyAll(nestedResult));
        Assert.Equal(0, KnownCorrections(nestedResult));
    }

    [Fact]
    public void IndentedCodeInsideABlockQuoteIsNoLongerMergedIntoOneLine()
    {
        // The tracker latches OFF inside a container, so these lines are not
        // reported as indented code and the fold used to reach them, merging two
        // shell commands and gluing the quote marker in mid-line:
        // ">     $ echo one >     $ echo two". Rule G stops it at the marker. The
        // container-relative code predicate that would ALSO catch this is a
        // separate, filed change; this pins only the marker refusal.
        const string text = "> quoted\n\n>     $ echo one\n>     $ echo two\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Fact]
    public void MathWrappedInsideAListItemStillFolds()
    {
        // THE GUARD against an over-broad rule G. The continuation here is indented
        // under a list item and carries no marker of its own, so it is genuinely
        // the rest of the span.
        const string text = "- item\n\n    $E =\n    mc^2$ done.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
    }

    [Fact]
    public void AnUnmarkedContinuationFoldsEvenOnAListLineOrAcrossThreeLines()
    {
        // Second half of the guard: rule G keys on the CONTINUATION line opening a
        // block, never on the line being folded FROM. A wrap that starts on a list
        // item still folds, and a multi-line wrap still folds all the way.
        const string onListLine = "- item $a +\n  b$ tail\n";
        const string threeLines = "Text $a +\nb +\nc$ tail\n";

        var onListLineResult = MarkdownMathHealthAnalyzer.Analyze(onListLine);
        var threeLinesResult = MarkdownMathHealthAnalyzer.Analyze(threeLines);

        Assert.Equal(onListLine, ApplyAll(onListLineResult));
        Assert.Equal(1, KnownCorrections(onListLineResult));
        Assert.Equal(2, Assert.Single(onListLineResult.Defects).JoinedLineCount);
        Assert.Equal(threeLines, ApplyAll(threeLinesResult));
        Assert.Equal(1, KnownCorrections(threeLinesResult));
        Assert.Equal(3, Assert.Single(threeLinesResult.Defects).JoinedLineCount);
    }

    [Theory]
    [InlineData("Text $a +\n# Heading b$ here\n")]
    [InlineData("Text $a +\n### Deeper b$ here\n")]
    [InlineData("Text $a +\n###### Six b$ here\n")]
    [InlineData("Text $a +\n#\nb$ tail\n")]
    [InlineData("Text $a +\n#\tTab b$ here\n")]
    [InlineData("Text $a +\n   # Three spaces b$ here\n")]
    public void AHeadingBelowAnOpenSpanIsNotAContinuationSoTheHeadingSurvives(string text)
    {
        // Rule G's leaf half. Measured against Markdig 1.3.2 — the parser this
        // repository ships — every one of these parses as a paragraph followed by
        // a HEADING, so line two is not the rest of line one's inline content.
        // The fold strips only whitespace, so walking it dragged the hashes into
        // mid-line: "Text $a + # Heading b$ here", one paragraph carrying a
        // formula the author never wrote.
        //
        // The shapes here are the ones CommonMark 0.31.2 §4.2 admits: one to six
        // hashes followed by a space, a tab, or the end of line, at up to three
        // spaces of indentation.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Fact]
    public void AHashThatOpensNoHeadingStillFolds()
    {
        // The other side of the ATX arm, and the reason it counts the run and
        // checks what follows it instead of testing the first character. Markdig
        // parses BOTH of these as one paragraph: "#tag" has no space after the
        // hash, and seven hashes exceed the six §4.2 allows.
        const string noSpace = "Text $a +\n#tag b$ here\n";
        const string sevenHashes = "Text $a +\n####### Seven b$ here\n";

        var noSpaceResult = MarkdownMathHealthAnalyzer.Analyze(noSpace);
        var sevenResult = MarkdownMathHealthAnalyzer.Analyze(sevenHashes);

        Assert.Equal(noSpace, ApplyAll(noSpaceResult));
        Assert.Equal(1, KnownCorrections(noSpaceResult));
        Assert.Equal(2, Assert.Single(noSpaceResult.Defects).JoinedLineCount);
        Assert.Equal(sevenHashes, ApplyAll(sevenResult));
        Assert.Equal(1, KnownCorrections(sevenResult));
        Assert.Equal(2, Assert.Single(sevenResult.Defects).JoinedLineCount);
    }

    [Theory]
    [InlineData("Text $a +\n***\nb$ tail\n")]
    [InlineData("Text $a +\n___\nb$ tail\n")]
    [InlineData("Text $a +\n----\nb$ tail\n")]
    [InlineData("Text $a +\n_ _ _\nb$ tail\n")]
    [InlineData("Text $a +\n***  \nb$ tail\n")]
    public void AThematicBreakBelowAnOpenSpanIsNotAContinuation(string text)
    {
        // CommonMark 0.31.2 §4.1: three or more matching '-', '_' or '*', each
        // followed optionally by spaces or tabs, and a thematic break CAN
        // interrupt a paragraph. Markdig agrees on every line here, including the
        // spaced "_ _ _" spelling — the '*' and '-' spellings of that one were
        // already refused through the list-bullet arm, the '_' one was not.
        //
        // Folding swallowed the break into the paragraph and built a formula out
        // of it: "Text $a + *** b$ tail".
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Theory]
    [InlineData("Text $a +\n---\nb$ tail\n")]
    [InlineData("Text $a +\n--\nb$ tail\n")]
    [InlineData("Text $a +\n===\nb$ tail\n")]
    [InlineData("Text $a +\n=\nb$ tail\n")]
    public void ASetextUnderlineBelowAnOpenSpanIsNotAContinuation(string text)
    {
        // CommonMark 0.31.2 §4.3: a setext underline is a contiguous run of '='
        // or of '-' with nothing after it but spaces or tabs, at ANY length — a
        // lone '=' counts. It does not open the block below; it makes the line
        // ABOVE a heading, which is the reading that motivates refusing it here:
        // measured, Markdig parses "Text a +" / "---" as HeadingBlock(2) and
        // "Text a +" / "===" as HeadingBlock(1). Either way line two is not
        // inline continuation text.
        //
        // §4.3 also settles the overlap with §4.1 — "if a line of dashes ... could
        // also be interpreted as the underline of a setext heading, the
        // interpretation as a setext heading takes precedence" — so "---" is
        // refused as an underline, not as a break.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(0, KnownCorrections(result));
        Assert.All(result.Defects, defect => Assert.Equal(1, defect.JoinedLineCount));
    }

    [Fact]
    public void AMarkerRunIsRefusedWithContentAfterItButAnEqualsRunIsNot()
    {
        // The one place this rule is deliberately WIDER than the spec, and the
        // one place it is not, side by side.
        //
        // WIDER: "*** b$ here" is not a thematic break — §4.1 needs the line to
        // hold nothing but the markers, and Markdig duly parses it as a single
        // paragraph. It is refused anyway, on the same "could open a block in a
        // vacuum" bias the list-bullet arm already ships.
        const string starRun = "Text $a +\n*** b$ here\n";

        var starResult = MarkdownMathHealthAnalyzer.Analyze(starRun);

        Assert.Equal(starRun, ApplyAll(starResult));
        Assert.Equal(0, KnownCorrections(starResult));

        // NOT WIDER: '=' gets no such bias, because a setext underline is the
        // only block it can open and that requires the rest of the line to be
        // empty. '=' opens a wrapped formula's second line constantly, so
        // widening it would cost the detection this pass exists for.
        const string equalsRun = "Notation: $y\n= mc^2$ done.\n";
        const string equalsThree = "Notation: $y\n=== mc^2$ done.\n";

        var equalsResult = MarkdownMathHealthAnalyzer.Analyze(equalsRun);
        var equalsThreeResult = MarkdownMathHealthAnalyzer.Analyze(equalsThree);

        Assert.Equal(1, KnownCorrections(equalsResult));
        Assert.Equal(2, Assert.Single(equalsResult.Defects).JoinedLineCount);
        Assert.Equal(1, KnownCorrections(equalsThreeResult));
        Assert.Equal(2, Assert.Single(equalsThreeResult.Defects).JoinedLineCount);
    }

    [Theory]
    [InlineData("Notation: $y =\n*x$ done.\n")]
    [InlineData("Notation: $y =\n-x$ done.\n")]
    [InlineData("Notation: $y =\n_x$ done.\n")]
    [InlineData("Notation: $y =\n**x$ done.\n")]
    [InlineData("Notation: $y =\n--x$ done.\n")]
    [InlineData("Notation: $y =\n*-* x$ done.\n")]
    [InlineData("Notation: $y =\n= = =$ done.\n")]
    [InlineData("Notation: $y =\n***x$ done.\n")]
    [InlineData("Notation: $y =\n___x$ done.\n")]
    [InlineData("Notation: $y =\n-- x$ done.\n")]
    [InlineData("Notation: $y =\n** x$ done.\n")]
    public void TexThatBeginsWithABreakCharacterButOpensNoBlockStillFolds(string text)
    {
        // THE GUARD on the leaf half. A wrapped formula's second line may open
        // with the very characters a thematic break is made of, and Markdig parses
        // every line here as ordinary paragraph text: a run of two is short of the
        // three §4.1 needs, "*-*" is not a run of MATCHING characters, and
        // "= = =" is not the contiguous run §4.3 needs. Refusing these would drop
        // detection of mathematics that is genuinely wrapped.
        //
        // These rows used to assert the joined TEXT. Nothing produces that text
        // now, so the oracle is the fold's extent instead: the span closed, having
        // consumed exactly the two source lines.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(2, Assert.Single(result.Defects).JoinedLineCount);
    }

    [Theory]
    [InlineData("Text $a +\n**\nb$ tail\n")]
    [InlineData("Text $a +\n__\nb$ tail\n")]
    [InlineData("Text $a +\n= = =\nb$ tail\n")]
    public void AMarkerLineTooShortOrTooBrokenToBeABreakStillFolds(string text)
    {
        // The same guard where the whole line is nothing BUT markers, which is
        // the case the two exact forms decide and the one the shapes above never
        // reach. Markdig parses all three as a single paragraph: "**" and "__"
        // are one short of the three §4.1 needs, and "= = =" is not the CONTIGUOUS
        // run §4.3 needs — a setext underline is one sequence of '=', not several.
        // Each is one character away from a line that IS refused.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, ApplyAll(result));
        Assert.Equal(1, KnownCorrections(result));
        Assert.Equal(3, Assert.Single(result.Defects).JoinedLineCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void ALineWithNothingButIndentationOpensNoLeafBlock(string line)
    {
        // Pins the predicate directly rather than through Analyze, because the
        // fold breaks on a blank line BEFORE it asks — so no document can drive
        // this bounds check, and only a direct call can hold it. It is not
        // decoration: the scan indexes line[index] straight after, and
        // MarkdownIndentedCodeTracker.OpensLeafBlock is public, so a caller that
        // does not pre-filter blanks would index past the end without it. Answers
        // the same false as OpensBlock does for the same input.
        Assert.False(MarkdownIndentedCodeTracker.OpensLeafBlock(line));
        Assert.False(MarkdownIndentedCodeTracker.OpensBlock(line));
    }

    // ----------------------------------------------------------------------------
    // The per-defect edit contract.
    //
    // The guarantee these hold is NOT "the analyzer is careful". It is that no
    // sequence of calls to this Domain surface produces text in which two source
    // lines have been combined — because the only text-producing member takes a set
    // of line indices, scatters one line-local substitution across a Split('\n'),
    // and re-joins. A join is outside that function's range and cannot be brought
    // inside it by supplying more fixes, different fixes, or a different order.
    // ----------------------------------------------------------------------------

    [Fact]
    public void WrappedInlineMathNeverOffersADelimiterFix()
    {
        // Every shape that produces a WrappedInlineMath defect: closed and unclosed,
        // folded and refused, alone and beside a delimiter block. Not one may carry
        // an applicable edit — producing the text for one means combining two source
        // lines, which is the class this contract makes unreachable.
        string[] documents =
        {
            "Notation: $W_{ij} \\equiv\n\\lambda_{i}$ tail\n",
            "$a +\nb +\nc$ done\n",
            "$a +\nb plain\nc plain\n",
            "$a +\n\nb plain\n",
            "- Basic $20\n- Pro $30\n",
            "> Text $E =\n> mc^2$ more.\n",
            "Notation: $W =\n$$ E = mc^2 $$\nx$ tail\n",
            "\\[\na = b\n\\]\nNote $x +\ny$ tail\n",
        };

        foreach (var text in documents)
        {
            var result = MarkdownMathHealthAnalyzer.Analyze(text);

            // Not vacuous: each document really does produce the class.
            Assert.Contains(
                result.Defects,
                defect => defect.Kind == MarkdownMathDefectKind.WrappedInlineMath);
            Assert.All(
                result.Defects.Where(defect => defect.Kind == MarkdownMathDefectKind.WrappedInlineMath),
                defect => Assert.Empty(defect.DelimiterFixes));
        }
    }

    /// <summary>
    /// The exact document the two open fold records were MEASURED on, and the whole of
    /// what this Domain surface can be asked to do with it.
    ///
    /// <para>Line 3 <c>Basic $20 - Pro</c> / line 4 <c>$30</c> is the shape
    /// <c>2026-08-20-the-fold-fabricates-formulas-without-any-block-marker</c> names: the
    /// hyphen is MID-LINE, so rule G sees no opening marker to refuse, the fold reaches
    /// line 4 and accumulates <c>Basic $20 - Pro $30</c> — the fabricated span reading
    /// "20 minus Pro". Lines 6-7 <c>- Basic $20</c> / <c>- Pro $30</c> are the list-marker
    /// shape from
    /// <c>2026-08-20-health-analyzer-offers-repairs-that-gain-nothing-and-destroy-text</c>,
    /// which rule G DOES refuse — so the fold stops and each line reports on its own.
    /// Both shapes still emit the defect, and neither may carry an applicable edit.</para>
    ///
    /// <para>The two <c>LatexDisplayMath</c> blocks are not decoration. They are the
    /// positive control: this document really does mint fixes, so "the fold's lines come
    /// back unchanged" is a statement about the fold and not about an apply that did
    /// nothing.</para>
    /// </summary>
    private const string FoldFabricationDocument =
        "# Pricing\n"                        // 1
        + "\n"                               // 2
        + "Basic $20 - Pro\n"                // 3  folds into line 4 — no block marker
        + "$30\n"                            // 4
        + "\n"                               // 5
        + "- Basic $20\n"                    // 6  rule G refuses the join
        + "- Pro $30\n"                      // 7
        + "\n"                               // 8
        + "\\[OCR unreadable: fragment\\]\n" // 9  single-line, mints 1 fix
        + "\n"                               // 10
        + "\\[\n"                            // 11 multi-line, mints 2 fixes
        + "E = mc^2\n"                       // 12
        + "\\]\n";                           // 13

    private static string Inventory(MarkdownMathHealthResult result)
        => string.Join(
            " | ",
            result.Defects.Select(defect =>
                $"{defect.Kind}@{defect.LineNumber} joined={defect.JoinedLineCount} "
                + $"known={defect.HasKnownCorrection} fixes={defect.DelimiterFixes.Count}"));

    /// <summary>
    /// Mechanism 2 of the property those two records are held open by: there is NOTHING
    /// TO APPLY. Asserted by name over the records' own fixture, and then composed — a
    /// caller that gathers every fix the result minted, which is the most any caller may
    /// ask for, still gets the folded lines back byte-identical.
    ///
    /// <para>Distinct from <see cref="WrappedInlineMathNeverOffersADelimiterFix"/> above,
    /// which sweeps a different shape list and stops at the per-defect list. Neither the
    /// mid-line-hyphen fabrication shape nor the applied composition appears there.</para>
    /// </summary>
    [Fact]
    public void TheFoldFabricationShapeMintsNoFixAndSurvivesEveryMintedFixByteIdentical()
    {
        var result = MarkdownMathHealthAnalyzer.Analyze(FoldFabricationDocument);

        // NOT VACUOUS, and the whole inventory rather than a count: the fold really does
        // reach line 4 across no block marker and close the span there (joined = 2), rule
        // G really does refuse lines 6 and 7 (joined = 1, span left open), and both
        // LatexDisplayMath shapes are present — so this one document carries a live
        // counter-example for each clause of the surface's reportability rule.
        Assert.Equal(
            "WrappedInlineMath@3 joined=2 known=True fixes=0"
            + " | WrappedInlineMath@6 joined=1 known=False fixes=0"
            + " | WrappedInlineMath@7 joined=1 known=False fixes=0"
            + " | LatexDisplayMath@9 joined=1 known=True fixes=1"
            + " | LatexDisplayMath@11 joined=3 known=True fixes=2",
            Inventory(result));

        var wrapped = result.Defects
            .Where(defect => defect.Kind == MarkdownMathDefectKind.WrappedInlineMath)
            .ToList();

        // By KIND, not by count: no defect of this class carries an applicable edit.
        Assert.Equal(3, wrapped.Count);
        Assert.All(wrapped, defect => Assert.Empty(defect.DelimiterFixes));

        // The composition. ApplyAll asks for every fix in the result at once.
        var applied = ApplyAll(result).Split('\n');
        var source = FoldFabricationDocument.Split('\n');

        // A fabrication is a line JOIN, so the line count is itself an assertion.
        Assert.Equal(source.Length, applied.Length);

        foreach (var defect in wrapped)
        {
            for (var line = defect.LineNumber; line < defect.LineNumber + defect.JoinedLineCount; line++)
            {
                Assert.Equal(source[line - 1], applied[line - 1]);
            }
        }

        // Named individually as well, because the loop above would be satisfied by an
        // analyzer that stopped reporting the class: these are the four lines the records
        // measured being destroyed.
        Assert.Equal("Basic $20 - Pro", applied[2]);
        Assert.Equal("$30", applied[3]);
        Assert.Equal("- Basic $20", applied[5]);
        Assert.Equal("- Pro $30", applied[6]);

        // The positive control: the apply was not a no-op.
        Assert.Equal("$$OCR unreadable: fragment$$", applied[8]);
        Assert.Equal("$$", applied[10]);
        Assert.Equal("E = mc^2", applied[11]);
        Assert.Equal("$$", applied[12]);
    }

    // The document both all-selections sweeps below share: a multi-line block, a
    // wrapped-inline span that mints nothing, a single-line block, and a second
    // multi-line block — 3 fixable defects carrying 5 fixes between them.
    private const string ThreeFixableDefects =
        "\\[\na = b\n\\]\n\nprose $x +\ny$ tail\n\n\\[ E = mc^2 \\]\n\n\\[\nc = d\n\\]\n";

    /// <summary>
    /// Every ADMISSIBLE selection of a document, enumerated by DEFECT rather than by
    /// fix. Selection is per defect (see ApplyDelimiterFixesRefusesHalfOfADefect), so
    /// the per-fix powerset these sweeps used to walk is no longer a set of legal
    /// inputs: most of its members split a two-fix block and are now refused. Walking
    /// the defect powerset keeps the sweeps exhaustive over what a caller may actually
    /// ask for, which is what they were always for.
    /// </summary>
    private static IEnumerable<MarkdownDelimiterFix[]> AdmissibleSelections(
        MarkdownMathHealthResult result)
    {
        var fixable = result.Defects.Where(defect => defect.DelimiterFixes.Count > 0).ToArray();
        for (var mask = 0; mask < 1 << fixable.Length; mask++)
        {
            var bits = mask;
            yield return fixable
                .Where((_, index) => (bits & (1 << index)) != 0)
                .SelectMany(defect => defect.DelimiterFixes)
                .ToArray();
        }
    }

    [Fact]
    public void ApplyDelimiterFixesNeverChangesLineCount()
    {
        // Over EVERY admissible selection of a five-fix document, not a sampled few. A
        // line-count change here is the pass-2-reachability alarm.
        const string text = ThreeFixableDefects;

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var fixes = result.Defects.SelectMany(defect => defect.DelimiterFixes).ToArray();
        Assert.Equal(5, fixes.Length);

        var selections = AdmissibleSelections(result).ToArray();
        Assert.Equal(8, selections.Length);

        var expected = text.Split('\n').Length;
        foreach (var subset in selections)
        {
            Assert.Equal(
                expected,
                MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, subset).Split('\n').Length);
        }
    }

    [Fact]
    public void ApplyDelimiterFixesTouchesOnlyNamedLinesAndOnlyDelimiters()
    {
        const string text = ThreeFixableDefects;

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var source = text.Split('\n');

        foreach (var subset in AdmissibleSelections(result))
        {
            var named = subset.Select(fix => fix.LineIndex).ToHashSet();
            var applied = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, subset).Split('\n');

            for (var line = 0; line < source.Length; line++)
            {
                // A deliberately INDEPENDENT restatement of the substitution, not a
                // call back into the code under test.
                var expected = named.Contains(line)
                    ? source[line].Replace("\\[", "$$", StringComparison.Ordinal)
                        .Replace("\\]", "$$", StringComparison.Ordinal)
                    : source[line];

                Assert.Equal(expected, applied[line]);
            }
        }
    }

    [Fact]
    public void ApplyingNoFixesReturnsTheSourceByteForByte()
    {
        string[] samples =
        {
            string.Empty,
            "a",
            "a\n",
            "a\r\nb\r\n",
            "\n\n\n",
            "x\ny\rz\n",
            "mixed\r\nlf\nno trailing newline",
            "\\[\nx\n\\]\n",
        };

        foreach (var text in samples)
        {
            var result = MarkdownMathHealthAnalyzer.Analyze(text);

            Assert.Equal(
                text,
                MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                    result,
                    Array.Empty<MarkdownDelimiterFix>()));
        }
    }

    [Fact]
    public void ApplyDelimiterFixesIsOrderIndependentAndIdempotent()
    {
        const string text = "\\[\na = b\n\\]\n\n\\[ E = mc^2 \\]\n\n\\[\nc = d\n\\]\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var fixes = result.Defects.SelectMany(defect => defect.DelimiterFixes).ToList();
        Assert.Equal(5, fixes.Count);

        var forward = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, fixes);
        var reversed = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, Enumerable.Reverse(fixes));
        var shuffled = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
            result,
            new[] { fixes[3], fixes[0], fixes[4], fixes[2], fixes[1] });
        var duplicated = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, fixes.Concat(fixes));

        Assert.Equal(forward, reversed);
        Assert.Equal(forward, shuffled);
        Assert.Equal(forward, duplicated);
        Assert.Equal("$$\na = b\n$$\n\n$$ E = mc^2 $$\n\n$$\nc = d\n$$\n", forward);
    }

    [Fact]
    public void ApplyDelimiterFixesAppliesOnlyTheChosenDefects()
    {
        // Partial application is the entire purpose of this contract, and the guarantee
        // added beside it must not cost it: a validation that closed the half-a-block
        // hole by refusing ALL partial selection would be a worse defect than the hole.
        // So the unit of choice moved from the fix to the DEFECT — take this block and
        // decline the next — and that is what is asserted here on a two-block document.
        //
        // This test used to make the opposite claim on a ONE-block document: that
        // applying fixes[0] alone yields "prose\n$$\nx\n\\]\nprose\n". That string is
        // the measured corruption — an unmatched $$ the renderer reads as an opening
        // toggle, swallowing the rest of the document. It was asserted as correct
        // because "subset" was read as a subset of FIXES; it is a subset of DEFECTS.
        const string text = "a\n\\[\nx\n\\]\nb\n\\[\ny\n\\]\nc\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var blocks = result.Defects.Where(defect => defect.DelimiterFixes.Count > 0).ToArray();
        Assert.Equal(2, blocks.Length);
        Assert.All(blocks, block => Assert.Equal(2, block.DelimiterFixes.Count));

        // The first block alone: its two delimiter lines convert, the second block is
        // left entirely as written.
        Assert.Equal(
            "a\n$$\nx\n$$\nb\n\\[\ny\n\\]\nc\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, blocks[0].DelimiterFixes));

        // The second block alone.
        Assert.Equal(
            "a\n\\[\nx\n\\]\nb\n$$\ny\n$$\nc\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, blocks[1].DelimiterFixes));

        // Both.
        Assert.Equal(
            "a\n$$\nx\n$$\nb\n$$\ny\n$$\nc\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                result,
                blocks.SelectMany(block => block.DelimiterFixes)));

        // Neither.
        Assert.Equal(
            text,
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                result,
                Array.Empty<MarkdownDelimiterFix>()));
    }

    [Fact]
    public void ApplyDelimiterFixesRefusesHalfOfADefect()
    {
        // The defect this guarantee exists for, measured on the renderer: a multi-line
        // \[ … \] block is ONE defect carrying TWO fixes, and applying either one alone
        // leaves an unmatched $$. The five-block document below rendered as three
        // (opening line only) and four (closing line only) — the second heading and the
        // tail paragraph swallowed — where applying BOTH renders all five with the
        // formula as a math block.
        const string text = "# Title\n\nIntro.\n\n\\[\nE = mc^2\n\\]\n\n## Section\n\nTail.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var fixes = result.Defects.SelectMany(defect => defect.DelimiterFixes).ToArray();
        Assert.Equal(2, fixes.Length);

        foreach (var half in fixes)
        {
            var error = Assert.Throws<ArgumentException>(
                () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, new[] { half }));

            // Names WHICH defect was split, and states the rule.
            Assert.Contains("defect at line 5", error.Message, StringComparison.Ordinal);
            Assert.Contains("per defect, not per fix", error.Message, StringComparison.Ordinal);

            // Names the line that was left behind — the other half, not the chosen one.
            var abandoned = fixes.Single(other => other != half);
            Assert.Contains(
                "line index " + abandoned.LineIndex,
                error.Message,
                StringComparison.Ordinal);
        }

        // Refused before applying anything, and the whole-defect selection still works.
        Assert.Equal(text, result.SourceText);
        Assert.Equal("# Title\n\nIntro.\n\n$$\nE = mc^2\n$$\n\n## Section\n\nTail.\n", ApplyAll(result));
    }

    [Fact]
    public void ApplyDelimiterFixesRefusesAHalfSelectionSpanningTwoDefects()
    {
        // Whole-defect counting, not "an even number of fixes": one delimiter line from
        // each of two blocks is two fixes and still splits both defects.
        const string text = "a\n\\[\nx\n\\]\nb\n\\[\ny\n\\]\nc\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var blocks = result.Defects.Where(defect => defect.DelimiterFixes.Count > 0).ToArray();
        var cross = new[] { blocks[0].DelimiterFixes[0], blocks[1].DelimiterFixes[0] };

        var error = Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, cross));

        Assert.Contains("per defect, not per fix", error.Message, StringComparison.Ordinal);
        Assert.Equal(text, result.SourceText);
    }

    [Fact]
    public void ADuplicatedWholeDefectIsStillAWholeDefect()
    {
        // The completeness count is over DISTINCT fixes. Idempotence is asserted
        // separately; this holds that the new guard did not quietly break it by
        // counting a repeated fix twice — or, worse, by reading a defect as
        // over-selected.
        const string text = "prose\n\\[\nx\n\\]\nprose\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var fixes = result.Defects.SelectMany(defect => defect.DelimiterFixes).ToArray();

        Assert.Equal(
            "prose\n$$\nx\n$$\nprose\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, fixes.Concat(fixes).Concat(fixes)));
    }

    [Fact]
    public void ADefectOfferingNoFixesNeverBlocksASelection()
    {
        // WrappedInlineMath and an unterminated \[ both mint zero fixes. A guard that
        // asked "were all of this defect's fixes chosen" without excusing the empty
        // list would refuse every selection on a document containing one.
        const string text = "prose $x +\ny$ tail\n\n\\[\nunterminated\n\nafter\n\n\\[ E = mc^2 \\]\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var withoutFixes = result.Defects.Where(defect => defect.DelimiterFixes.Count == 0).ToArray();
        Assert.NotEmpty(withoutFixes);

        // Neither the empty selection nor the whole-document one is refused.
        Assert.Equal(
            text,
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                result,
                Array.Empty<MarkdownDelimiterFix>()));
        Assert.Equal(
            "prose $x +\ny$ tail\n\n\\[\nunterminated\n\nafter\n\n$$ E = mc^2 $$\n",
            ApplyAll(result));
    }

    [Fact]
    public void EachFixTokenIsMintedByExactlyOneDefect()
    {
        // Whole-defect selection rests on unique opaque repair tokens, not on line
        // identity: two independent repairs may legitimately share one source line.
        string[] samples =
        {
            "\\[\na = b\n\\]\n\nprose $x +\ny$ tail\n\n\\[ E = mc^2 \\]\n\n\\[\nc = d\n\\]\n",
            "\\[ a \\]\n\\[ b \\]\n\\[ c \\]\n",
            "\\[\nx\n\\]\n\\[\ny\n\\]\n",
            "\\[\nunterminated\n\n\\[ E = mc^2 \\]\n",
            "```\n\\[\nx\n\\]\n```\n\\[ y \\]\n",
        };

        foreach (var text in samples)
        {
            var result = MarkdownMathHealthAnalyzer.Analyze(text);
            var fixes = result.Defects
                .SelectMany(defect => defect.DelimiterFixes)
                .ToArray();

            Assert.Equal(
                fixes.Length,
                fixes.Distinct().Count());
        }
    }

    [Fact]
    public void ApplyDelimiterFixesRefusesAFixFromAnotherDocument()
    {
        // The attack a review executed against an earlier draft of this contract.
        // Document A is fenced, so pass 1 deliberately mints nothing for it; document
        // B is the same shape unfenced, so it mints [1, 3]. Binding the TEXT to the
        // result is not enough — B's fixes are legitimate instances, and without
        // membership validation they apply to A and land a substitution INSIDE the
        // fence. The staleness gate cannot see it: A is unchanged.
        const string fenced = "```\n\\[\nx\n\\]\n```\n";
        const string plain = "prose\n\\[\nx\n\\]\nprose\n";

        var a = MarkdownMathHealthAnalyzer.Analyze(fenced);
        var b = MarkdownMathHealthAnalyzer.Analyze(plain);

        Assert.All(a.Defects, defect => Assert.Empty(defect.DelimiterFixes));
        var foreign = b.Defects.SelectMany(defect => defect.DelimiterFixes).ToArray();
        Assert.Equal("1,3", string.Join(",", foreign.Select(fix => fix.LineIndex)));

        var error = Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(a, foreign));

        Assert.Contains("line index 1", error.Message, StringComparison.Ordinal);
        Assert.Equal(fenced, a.SourceText);
        Assert.Equal(fenced, ApplyAll(a));
    }

    [Fact]
    public void ApplyDelimiterFixesRefusesAnIndexThisResultDidNotMint()
    {
        // Aiming is trivial and this contract does not claim otherwise: a synthesized
        // document of k blank lines above a \[ block makes the analyzer mint a
        // legitimate fix at index k, for any k. An out-of-range index needs no
        // separate rule — it is refused by the same membership check.
        const string target = "prose\n\\[\nx\n\\]\nprose\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(target);
        var far = MarkdownMathHealthAnalyzer.Analyze(new string('\n', 99) + "\\[\nx\n\\]\n");
        var beyond = far.Defects
            .SelectMany(defect => defect.DelimiterFixes)
            .First(fix => fix.LineIndex == 99);

        var error = Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, new[] { beyond }));

        Assert.Contains("line index 99", error.Message, StringComparison.Ordinal);
        Assert.Equal(target, result.SourceText);
    }

    [Fact]
    public void ApplyDelimiterFixesRefusesBeforeApplyingAnything()
    {
        // Refusal is all-or-nothing: one bad fix in a set of good ones leaves the
        // source untouched rather than half-written.
        const string target = "prose\n\\[\nx\n\\]\nprose\n";
        const string other = "\\[ E = mc^2 \\]\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(target);
        var good = result.Defects.SelectMany(defect => defect.DelimiterFixes).ToArray();
        var foreign = MarkdownMathHealthAnalyzer.Analyze(other)
            .Defects.SelectMany(defect => defect.DelimiterFixes)
            .Single();

        Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, good.Append(foreign)));
        Assert.Equal(target, result.SourceText);
    }

    [Fact]
    public void ApplyDelimiterFixesThrowsOnNullArguments()
    {
        var result = MarkdownMathHealthAnalyzer.Analyze("\\[\nx\n\\]\n");

        Assert.Throws<ArgumentNullException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                null!,
                Array.Empty<MarkdownDelimiterFix>()));
        Assert.Throws<ArgumentNullException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, null!));
        Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                result,
                new MarkdownDelimiterFix[] { null! }));
    }

    [Fact]
    public void Pass2SeesTheDelimiterConvertedTextNotTheOriginal()
    {
        // The most dangerous line of this contract's implementation, and one that is
        // invisible in a diff. Pass 1's fixes are staged BEFORE pass 2 runs: the "\["
        // line becomes "$$", which pass 2 reads as a display toggle and skips. Run
        // pass 2 on the ORIGINAL text and it walks into the formula body counting '$'
        // — measured, this exact document then reports a WrappedInlineMath defect
        // spanning the closing delimiter and the prose after it.
        const string text = "prose\n\\[\n$x + y\n\\]\nprose\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.DoesNotContain(
            result.Defects,
            defect => defect.Kind == MarkdownMathDefectKind.WrappedInlineMath);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(2, defect.LineNumber);
    }

    [Fact]
    public void DefectsAreOrderedByLineAcrossBothPasses()
    {
        // The two passes each report ascending, but they report DIFFERENT lines, so a
        // plain concatenation is not ordered: pass 1 finds line 4, pass 2 finds lines
        // 1 and 8, and concatenating gives 4, 1, 8. The merge is what makes the
        // listing ascending, and it is declared rather than inherited — the previous
        // implementation used List.Sort, which is unstable.
        const string text =
            "Note $a +\n"     // 1  pass 2
            + "b$ tail\n"     // 2
            + "\n"            // 3
            + "\\[\n"         // 4  pass 1
            + "x = y\n"       // 5
            + "\\]\n"         // 6
            + "\n"            // 7
            + "More $c +\n"   // 8  pass 2
            + "d$ end\n";     // 9

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal("1,4,8", string.Join(",", result.Defects.Select(defect => defect.LineNumber)));
        Assert.Equal(
            "WrappedInlineMath,LatexDisplayMath,WrappedInlineMath",
            string.Join(",", result.Defects.Select(defect => defect.Kind)));
    }

    [Fact]
    public void AnalyzeReturnsTheCallersOwnStringInstance()
    {
        // The result's SourceText IS the caller's string, not a copy of it: the fixes
        // and the text they apply to are one value, and the scan on every document
        // open and tab switch allocates no document-sized string.
        var clean = Fresh("nothing to see here\n");
        var withFixes = Fresh("\\[\nx\n\\]\n");
        var withWrap = Fresh("$a +\nb$ tail\n");

        Assert.Same(clean, MarkdownMathHealthAnalyzer.Analyze(clean).SourceText);
        Assert.Same(withFixes, MarkdownMathHealthAnalyzer.Analyze(withFixes).SourceText);
        Assert.Same(withWrap, MarkdownMathHealthAnalyzer.Analyze(withWrap).SourceText);
    }

    [Fact]
    public void TheOnlyPublicMembersReturningTextAreSourceTextAndApplyDelimiterFixes()
    {
        // A surface LOCK, not a behavioural test. A free-text overload added BESIDE
        // the current signature is never executed by the behavioural guards above, so
        // they pass untouched — it is an addition, not a mutation, and only an
        // assertion over the SET of public members catches one.
        //
        // Widening the expected set is a DESIGN change, not a test edit. An
        // implementation that makes this green by adding a name has defeated it.
        string[] compilerGenerated = { "ToString", "PrintMembers", "Equals", "GetHashCode", "<Clone>$" };

        Type[] types =
        {
            typeof(MarkdownDelimiterFix),
            typeof(MarkdownMathDefect),
            typeof(MarkdownMathHealthResult),
            typeof(MarkdownMathHealthAnalyzer),
        };

        const BindingFlags flags =
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var returningText = types
            .SelectMany(type => type
                .GetMethods(flags)
                .Where(method => method.ReturnType == typeof(string))
                .Where(method => !compilerGenerated.Contains(method.Name, StringComparer.Ordinal))
                .Select(method => type.Name + "." + method.Name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            "MarkdownMathHealthAnalyzer.ApplyDelimiterFixes | MarkdownMathHealthResult.get_SourceText",
            string.Join(" | ", returningText));

        // A public string FIELD would return text without being a method.
        Assert.DoesNotContain(
            types.SelectMany(type => type.GetFields(flags)),
            field => field.FieldType == typeof(string));
    }

    [Fact]
    public void ADelimiterFixCannotBeConstructedFromOutsideTheAnalyzersAssembly()
    {
        // Narrower than "a caller cannot aim a fix", which is false and is not claimed
        // (see ApplyDelimiterFixesRefusesAnIndexThisResultDidNotMint). What this holds
        // is that no fix is invented from nothing: every one corresponds to a delimiter
        // line in some document the analyzer actually read.
        //
        // A record CLASS, not a struct: a struct always has an implicit public
        // parameterless constructor, so default(T) would be a caller-fabricated fix
        // aimed at line 0.
        Assert.Empty(typeof(MarkdownDelimiterFix).GetConstructors(
            BindingFlags.Public | BindingFlags.Instance));
        Assert.False(typeof(MarkdownDelimiterFix).IsValueType);
    }

    [Fact]
    public void MarkMelloDomainExposesInternalsToNoAssembly()
    {
        // The absent InternalsVisibleTo is a PROTECTED SURFACE. The guarantee above —
        // that only the analyzer mints a fix — rests on it, and an engineer who adds
        // one in order to unit-test the private applier core would reopen the boundary
        // without knowing it was one. Two such attributes exist in this tree for other
        // projects, so adding one here is a one-line, precedented change.
        var exposed = typeof(MarkdownMathHealthAnalyzer).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .ToArray();

        Assert.Empty(exposed);
    }

    [Fact]
    public void ReportedBareMathAndSectionTableCorruptionAreOneLineRangeRepairs()
    {
        var text =
            "Из (V=...) следует условие.\n"
            + "\n"
            + "| Раздел | Формула |\n"
            + "| --- | --- |\n"
            + "| 12 | (R = {\rm A) |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, result.Defects.Count);
        Assert.All(
            result.Defects,
            defect => Assert.Equal("BareParenthesizedInlineMath", defect.Kind.ToString()));
        Assert.Equal("1,5", string.Join(",", result.Defects.Select(defect => defect.LineNumber)));
        Assert.All(result.Defects, defect => Assert.Single(defect.DelimiterFixes));
        Assert.Equal(
            "Из $V=...$ следует условие.\n"
            + "\n"
            + "| Раздел | Формула |\n"
            + "| --- | --- |\n"
            + "| 12 | $R = {\\rm A$ |\n",
            ApplyAll(result));
        Assert.Equal(text.Count(c => c == '\n'), ApplyAll(result).Count(c => c == '\n'));
    }

    [Fact]
    public void ExactJsonEscapeControlSignaturesAreRepairedAndNearMissesAreNot()
    {
        var exact = "A \beta, B \varepsilon, C {\rm D\n";
        var exactResult = MarkdownMathHealthAnalyzer.Analyze(exact);

        Assert.Equal(3, exactResult.Defects.Count);
        Assert.All(
            exactResult.Defects,
            defect => Assert.Equal("CorruptedLatexCommandEscape", defect.Kind.ToString()));
        Assert.Equal("A \\beta, B \\varepsilon, C {\\rm D\n", ApplyAll(exactResult));

        var nearMisses = "\betx | \varepsilox | {\r\nm | {\rx\n";
        var nearMissResult = MarkdownMathHealthAnalyzer.Analyze(nearMisses);

        Assert.False(nearMissResult.HasDefects);
        Assert.Equal(nearMisses, ApplyAll(nearMissResult));
    }

    [Theory]
    [InlineData("(\\alpha)", "$\\alpha$")]
    [InlineData("(x_1)", "$x_1$")]
    [InlineData("(x^2)", "$x^2$")]
    [InlineData("({x})", "${x}$")]
    [InlineData("(x=y)", "$x=y$")]
    [InlineData("(x+y)", "$x+y$")]
    [InlineData("(x, y)", "$x, y$")]
    public void BareParenthesesRequireAnExplicitStrongMathWitness(string source, string expected)
    {
        var result = MarkdownMathHealthAnalyzer.Analyze(source);

        Assert.Equal("BareParenthesizedInlineMath", Assert.Single(result.Defects).Kind.ToString());
        Assert.Equal(expected, ApplyAll(result));
    }

    [Fact]
    public void ProtectedMarkdownAndAmbiguousParenthesesStayByteIdentical()
    {
        var text =
            "```text\n"
            + "(x=1) \beta\n"
            + "```\n"
            + "\n"
            + "    (y=2) \varepsilon\n"
            + "Use `(z=3)` and `[label](target_(u=4))` and ![alt](image_(v=5)).\n"
            + "[ref]: https://example.test/(w=6)\n"
            + "Visit <https://example.test/(q=7)> now.\n"
            + "Existing $f(x)=y$, \\(g(x)=z\\), and \\[h(x)=q\\].\n"
            + "Ambiguous (1), (j), (z), (f), and (ordinary prose) stay prose.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Same(text, result.SourceText);
        Assert.Equal(text, ApplyAll(result));
    }

    [Fact]
    public void SameLineRangeRepairsAreDistinctAndIndependentlySelectable()
    {
        const string text = "Left (x=1), right (y=2).\n";
        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var defects = result.Defects.ToArray();

        Assert.Equal(2, defects.Length);
        Assert.All(defects, defect => Assert.Equal(1, defect.LineNumber));
        var first = Assert.Single(defects[0].DelimiterFixes);
        var second = Assert.Single(defects[1].DelimiterFixes);
        Assert.NotEqual(first, second);

        Assert.Equal(
            "Left $x=1$, right (y=2).\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, new[] { first }));
        Assert.Equal(
            "Left (x=1), right $y=2$.\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, new[] { second }));
    }

    [Fact]
    public void SameLineForeignTokenWithDifferentRangeIdentityIsRefused()
    {
        var target = MarkdownMathHealthAnalyzer.Analyze("(x=1)\n");
        var other = MarkdownMathHealthAnalyzer.Analyze("\\[x\\]\n");
        var foreign = Assert.Single(Assert.Single(other.Defects).DelimiterFixes);

        var error = Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(target, new[] { foreign }));

        Assert.Contains("not minted by this result", error.Message, StringComparison.Ordinal);
        Assert.Equal("(x=1)\n", target.SourceText);
    }

    [Fact]
    public void DelimiterAndControlRepairsInOneLogicalSpanAreAtomic()
    {
        var text = "\\[\nA = \beta\n\\]\n";
        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var defect = Assert.Single(result.Defects);

        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(3, defect.DelimiterFixes.Count);
        Assert.Throws<ArgumentException>(
            () => MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(
                result,
                defect.DelimiterFixes.Where(fix => fix.LineIndex != 1)));
        Assert.Equal("$$\nA = \\beta\n$$\n", ApplyAll(result));
    }

    [Fact]
    public void RangeApplicationPreservesCrlfAndUnselectedCodeUnits()
    {
        const string text = "prefix (x=1) middle (y=2) suffix\r\nplain\r\n";
        var result = MarkdownMathHealthAnalyzer.Analyze(text);
        var second = result.Defects[1].DelimiterFixes;

        Assert.Equal(
            "prefix (x=1) middle $y=2$ suffix\r\nplain\r\n",
            MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(result, second));
        Assert.Same(text, result.SourceText);
    }

    [Fact]
    public void RepairedTextFeedsTheExistingWrappedInlinePassAndIsIdempotent()
    {
        var text = "\\[\n$x + y\n\\]\nThen (z=1).\n";
        var first = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.DoesNotContain(
            first.Defects,
            defect => defect.Kind == MarkdownMathDefectKind.WrappedInlineMath);
        var repaired = ApplyAll(first);
        var second = MarkdownMathHealthAnalyzer.Analyze(repaired);

        Assert.Equal("$$\n$x + y\n$$\nThen $z=1$.\n", repaired);
        Assert.False(second.HasDefects);
        Assert.Equal(repaired, ApplyAll(second));
    }

    [Fact]
    public void PublicSurfaceAddsOnlyTheTwoReviewedDefectKinds()
    {
        Assert.Equal(
            ExpectedDefectKinds,
            Enum.GetNames<MarkdownMathDefectKind>());

        Assert.Empty(typeof(MarkdownDelimiterFix).GetConstructors(
            BindingFlags.Public | BindingFlags.Instance));
    }
}
