using MarkMello.Domain.Diagnostics;

namespace MarkMello.Domain.Tests;

public sealed class MarkdownMathHealthAnalyzerTests
{
    [Fact]
    public void CleanDocumentHasNoDefects()
    {
        const string text = "Intro $a + b = c$ done.\n\nNext $x^2$ line.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, result.RepairableDefectCount);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void WrappedInlineMathIsDetectedAndJoined()
    {
        // A single $…$ span hard-wrapped across two source lines.
        const string text = "Notation: $W_{ij} \\equiv\n\\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.True(result.HasRepairableDefects);
        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.Equal(1, defect.LineNumber);
        Assert.True(defect.Repaired);
        Assert.Equal(
            "Notation: $W_{ij} \\equiv \\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n",
            result.RepairedText);
    }

    [Fact]
    public void RepairedTextIsCleanIdempotent()
    {
        const string text = "$W_{ij} \\equiv\n\\lambda_{i}$ tail\nplain line\n$a =\nb$ end\n";

        var first = MarkdownMathHealthAnalyzer.Analyze(text);
        Assert.True(first.HasRepairableDefects);

        var second = MarkdownMathHealthAnalyzer.Analyze(first.RepairedText);
        Assert.False(second.HasDefects);
        Assert.Equal(first.RepairedText, second.RepairedText);
    }

    [Fact]
    public void CrlfLineEndingsArePreservedOnUnchangedAndJoinedLines()
    {
        const string text = "plain\r\n$a +\r\nb$ tail\r\nmore\r\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        // unchanged lines keep CRLF; the join collapses the wrap-newline to a space
        Assert.Equal("plain\r\n$a + b$ tail\r\nmore\r\n", result.RepairedText);
    }

    [Fact]
    public void DollarInsideInlineCodeIsIgnored()
    {
        const string text = "Use `price = $5` here and `$x$` literal.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void DollarInsideFencedCodeBlockIsIgnored()
    {
        const string text = "```bash\necho $HOME\nx=$((1+2))\n```\n$a + b$ ok\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void EscapedDollarIsLiteralNotADelimiter()
    {
        const string text = "Costs \\$5 and \\$10 today.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void DisplayMathBlockIsNotTreatedAsInline()
    {
        const string text = "before\n$$\na + b = c\n$$\nafter $x$ ok\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void WholeLineDisplayMathIsNotTreatedAsInline()
    {
        const string text = "intro\n$$a + b = c$$\noutro\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void JoinDoesNotCrossBlankLineLeavesResidueUnrepairable()
    {
        // Open span, then a blank line before any close → genuine missing $.
        const string text = "$a +\n\nb plain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasRepairableDefects);
        Assert.Equal(1, result.UnrepairableDefectCount);
        // text is unchanged (no safe join possible)
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void JoinedButStillOpenSpanIsUnrepairableAndLeavesSourceUnchanged()
    {
        // A missing closing $ whose span crosses NON-blank lines: the fold joins
        // them but the span is STILL open afterward. It must be reported as
        // unrepairable ONCE (never ALSO counted repairable), and the source left
        // byte-unchanged — otherwise the banner offers a "fix" that rewrites the
        // file (collapsing the lines) WITHOUT closing the math, and after the
        // write repairable flips to 0 so the banner hides the still-broken doc.
        const string text = "$a +\nb plain\nc plain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasRepairableDefects);
        Assert.Equal(0, result.RepairableDefectCount);
        Assert.Equal(1, result.UnrepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.False(defect.Repaired);
        Assert.Equal(text, result.RepairedText); // unchanged — no unsafe rewrite
    }

    [Fact]
    public void MultiLineWrapJoinsAllSegments()
    {
        const string text = "$a +\nb +\nc$ done\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(3, result.Defects[0].JoinedLineCount);
        Assert.Equal("$a + b + c$ done\n", result.RepairedText);
    }

    [Fact]
    public void TwoSeparateWrapsBothRepaired()
    {
        const string text = "$a =\nb$ first\nplain middle\n$c =\nd$ second\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal("$a = b$ first\nplain middle\n$c = d$ second\n", result.RepairedText);
    }

    [Fact]
    public void BridgingLineClosesOneSpanAndOpensNextFoldsToOneLine()
    {
        // The middle source line closes the first span AND opens the second, so
        // both interior newlines are inside a span and must both be removed —
        // the minimal fix folds all three lines into one (one fold session).
        const string text = "$a =\nb$ mid text $c =\nd$ end\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal("$a = b$ mid text $c = d$ end\n", result.RepairedText);
    }

    [Fact]
    public void NullOrEmptyIsClean()
    {
        Assert.False(MarkdownMathHealthAnalyzer.Analyze("").HasDefects);
        Assert.False(MarkdownMathHealthAnalyzer.Analyze(null!).HasDefects);
    }

    [Fact]
    public void MultiLineLatexDisplayIsConvertedToDollarDisplay()
    {
        const string text = "Maxwell:\n\n\\[\n\\nabla \\times \\mathbf E = -j\\omega \\mathbf B,\n\\]\n\ntail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.True(result.HasRepairableDefects);
        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(3, defect.LineNumber); // 1-based line of the "\[" open
        Assert.Equal(3, defect.JoinedLineCount); // \[ + body + \]
        Assert.True(defect.Repaired);
        Assert.Equal(
            "Maxwell:\n\n$$\n\\nabla \\times \\mathbf E = -j\\omega \\mathbf B,\n$$\n\ntail\n",
            result.RepairedText);
    }

    [Fact]
    public void SingleLineLatexDisplayIsConvertedToDollarDisplay()
    {
        const string text = "before\n\\[ E = mc^2 \\]\nafter\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.Equal(1, defect.JoinedLineCount);
        Assert.Equal("before\n$$ E = mc^2 $$\nafter\n", result.RepairedText);
    }

    [Fact]
    public void InlineLatexDelimitersAreLeftUntouched()
    {
        // The renderer already accepts \( … \); it is not a defect.
        const string text = "With \\(e^{j\\omega t}\\) and \\(j^2=-1\\) inline.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void LatexDisplayConversionPreservesCrlf()
    {
        const string text = "a\r\n\\[\r\nx = y\r\n\\]\r\nb\r\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal("a\r\n$$\r\nx = y\r\n$$\r\nb\r\n", result.RepairedText);
    }

    [Fact]
    public void LatexDisplayInsideFencedCodeBlockIsIgnored()
    {
        const string text = "```text\n\\[\nnot math\n\\]\n```\nplain\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void MultipleLatexDisplayBlocksAreAllConverted()
    {
        const string text = "\\[\na = b\n\\]\n\n\\[\nc = d\n\\]\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, result.RepairableDefectCount);
        Assert.Equal("$$\na = b\n$$\n\n$$\nc = d\n$$\n", result.RepairedText);
    }

    [Fact]
    public void UnterminatedLatexDisplayOpenIsReportedUnrepairable()
    {
        // "\[" with no matching "\]" before the blank-line boundary.
        const string text = "\\[\na = b\n\nplain paragraph\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasRepairableDefects);
        Assert.Equal(1, result.UnrepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, defect.Kind);
        Assert.False(defect.Repaired);
        Assert.Equal(text, result.RepairedText); // unchanged — no guess
    }

    [Fact]
    public void LatexDisplayAndWrappedInlineAreBothDetectedAndOrdered()
    {
        // A \[ … \] display block followed by a hard-wrapped $…$ inline span.
        const string text = "\\[\na = b\n\\]\nNote $x +\ny$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(2, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(MarkdownMathDefectKind.LatexDisplayMath, result.Defects[0].Kind);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, result.Defects[1].Kind);
        Assert.True(result.Defects[0].LineNumber < result.Defects[1].LineNumber);
        Assert.Equal("$$\na = b\n$$\nNote $x + y$ tail\n", result.RepairedText);
    }

    [Fact]
    public void LatexDisplayRepairIsIdempotent()
    {
        const string text = "\\[\n\\nabla \\cdot \\mathbf D = \\rho\n\\]\n";

        var first = MarkdownMathHealthAnalyzer.Analyze(text);
        Assert.True(first.HasRepairableDefects);

        var second = MarkdownMathHealthAnalyzer.Analyze(first.RepairedText);
        Assert.False(second.HasDefects);
        Assert.Equal(first.RepairedText, second.RepairedText);
    }

    [Fact]
    public void TableRowWithOddCurrencyDollarsIsNotADefect()
    {
        // A price row carries an ODD number of currency '$'. The per-line span scan
        // necessarily reads that as "an inline span is still open", but a table row
        // is exactly one line by the format's rules — this is currency, not a
        // hard-wrapped formula, and there is nothing to repair.
        const string text =
            "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | Plus $20; more in Pro $100/$200 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(text, result.RepairedText); // byte-identical
    }

    [Fact]
    public void MultiRowCurrencyTableSurvivesIntact()
    {
        // The operator's shape: several rows each carrying an odd '$' count. Before
        // the table-row boundary the join folded rows 1-3 into a single line and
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
        Assert.Equal(text, result.RepairedText);
        // 7 source lines + the empty tail after the trailing newline: no row eaten.
        Assert.Equal(8, result.RepairedText.Split('\n').Length);
    }

    [Fact]
    public void HardWrappedInlineMathIsStillRepairedWhenATableIsPresent()
    {
        // The boundary must not disable the pass: a genuine hard-wrapped span next
        // to a currency table is still detected and joined.
        const string text =
            "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | Plus $20; Max $100/$200 |\n"
            + "\n"
            + "Notation: $W_{ij} \\equiv\n"
            + "\\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        var defect = Assert.Single(result.Defects);
        Assert.Equal(MarkdownMathDefectKind.WrappedInlineMath, defect.Kind);
        Assert.Equal(5, defect.LineNumber);
        Assert.True(defect.Repaired);
        Assert.Equal(
            "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | Plus $20; Max $100/$200 |\n"
            + "\n"
            + "Notation: $W_{ij} \\equiv \\lambda_{i} - \\lambda_{j}$ (the Whitney edge)\n",
            result.RepairedText);
    }

    [Fact]
    public void WrapJoinNeverSwallowsATableRow()
    {
        // A genuinely unclosed span sitting directly above a table: the fold must
        // stop at the table's header row rather than eat it. Reported unrepairable
        // (the span really is unclosed) with the source left byte-identical.
        //
        // The counts here are chosen so the test DISCRIMINATES: the prose line has
        // one '$' and the last row three, so without the table boundary the fold
        // reaches an even count on that row, "closes", and collapses all four lines
        // into one — destroying the table while reporting a successful repair.
        const string text =
            "Note $a +\n"
            + "| Plan | Price |\n"
            + "| --- | --- |\n"
            + "| Pro | $20; Max $100/$200 |\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasRepairableDefects);
        Assert.Equal(1, result.UnrepairableDefectCount);
        Assert.Equal(text, result.RepairedText); // table intact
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
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(text, result.RepairedText);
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
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void PipelessDashRunIsNotATableDelimiterSoWrappedMathStillRepairs()
    {
        // "---" with no pipe is a setext underline / thematic break, never a table
        // delimiter. Accepting it as one would start a phantom table and suppress
        // the real repair on the lines below.
        const string text = "a | b\n---\n$x +\ny$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal("a | b\n---\n$x + y$ tail\n", result.RepairedText);
    }

    [Fact]
    public void DelimiterShapedLineInsideFencedCodeDoesNotStartATable()
    {
        // A fenced block holding table-looking text must not mark the lines that
        // follow the fence as table rows, or a real wrap below it stops repairing.
        const string text =
            "```text\n"
            + "Plan | Price\n"
            + "--- | ---\n"
            + "```\n"
            + "Notation: $a +\n"
            + "b$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(
            "```text\nPlan | Price\n--- | ---\n```\nNotation: $a + b$ tail\n",
            result.RepairedText);
    }
}
