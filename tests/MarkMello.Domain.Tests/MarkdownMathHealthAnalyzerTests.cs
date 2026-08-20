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

    // --- INDENTED code blocks. The fenced block's twin, and blind in exactly the
    // same way until MarkdownIndentedCodeTracker was shared with this analyzer.
    // Measured before the fix: '    $ echo one' / '    $ echo two' produced
    // defects=1 repairable=1 and a "repair" that emitted
    // '    $ echo one $ echo two' — two shell commands merged into one line the
    // reader would then copy and run. Every assertion below is on the repaired
    // TEXT, not only on counts: a count can be right for the wrong reason. ---

    [Fact]
    public void IndentedCodeBlockWithTwoShellPromptsIsNotADefect()
    {
        const string text = "Run this:\n\n    $ echo one\n    $ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(0, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(text, result.RepairedText); // byte-identical
    }

    [Fact]
    public void IndentedCodePriceLinesAreNotFolded()
    {
        // The same shape carrying currency instead of a prompt: an odd '$' count
        // per line, which the per-line span scan necessarily reads as "still open".
        const string text = "Costs:\n\n    $20 and\n    $30 total\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void LatexDisplayInsideAnIndentedCodeBlockIsNotConverted()
    {
        // Pass 1 was blind the same way pass 2 was: measured before the fix, the
        // indented line came back as '    $$ x $$', silently editing code.
        const string text = "Run this:\n\n    \\[ x \\]\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void BareLatexOpenInsideAnIndentedCodeBlockIsNotConverted()
    {
        const string text = "Run this:\n\n    \\[\n    x\n    \\]\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void FourSpaceIndentedWrappedMathInsideAListItemIsStillRepaired()
    {
        // THE trade the predicate exists to protect. CommonMark 0.31.2: "if there
        // is any ambiguity between an interpretation of indentation as a code
        // block and as indicating that material belongs to a list item, the list
        // item interpretation takes precedence." The corpus is full of this shape,
        // and swallowing it would be far worse than leaving a leak.
        const string text =
            "- item\n"
            + "\n"
            + "    Notation: $W_{ij} \\equiv\n"
            + "    \\lambda_{i}$ **(11)**\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal(
            "- item\n\n    Notation: $W_{ij} \\equiv \\lambda_{i}$ **(11)**\n",
            result.RepairedText);
    }

    [Fact]
    public void IndentedContinuationOfAParagraphIsStillRepaired()
    {
        // CommonMark: "an indented code block cannot interrupt a paragraph, so
        // there must be a blank line between a paragraph and a following indented
        // code block." An author who indents the continuation of a hard-wrapped
        // formula is writing prose, and the join must still reach it.
        //
        // This is also the shape that would break first if the tracker ever
        // widened to open a block after a non-blank line: measured, under such a
        // widening the fold loop's indented-code arm turns THIS test red, and with
        // that arm removed the same widening merges the "code" line into the
        // formula with the whole suite still green. The arm is inert today and
        // load-bearing the moment the predicate moves.
        const string text = "Notation: $W_{ij} \\equiv\n    \\lambda_{i}$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal(0, result.UnrepairableDefectCount);
        Assert.Equal("Notation: $W_{ij} \\equiv \\lambda_{i}$ tail\n", result.RepairedText);
    }

    [Fact]
    public void ThreeSpaceIndentedWrappedMathIsStillRepaired()
    {
        // Three columns is one short of a code block, so this is mathematics.
        const string text = "Text.\n\n   $W_{ij} \\equiv\n   \\lambda_{i}$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal("Text.\n\n   $W_{ij} \\equiv \\lambda_{i}$ tail\n", result.RepairedText);
    }

    [Fact]
    public void TabIndentedCodeBlockIsNotADefect()
    {
        // CommonMark "Tabs": a tab advances to the next 4-column tab stop, so one
        // leading tab opens a code block exactly as four spaces do.
        const string text = "Run this:\n\n\t$ echo one\n\t$ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void IndentedCodeAtTheStartOfTheDocumentIsNotADefect()
    {
        // There is no blank line to enter on, so the start of the text has to
        // count as one — otherwise a document that opens with a transcript is
        // "repaired" on its first two lines.
        const string text = "    $ echo one\n    $ echo two\n\nDone.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.False(result.HasDefects);
        Assert.Equal(text, result.RepairedText);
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
        Assert.Equal(text, result.RepairedText);
    }

    [Fact]
    public void CodeBlockEndsAtTheFirstUnindentedLineSoAWrapBelowItStillRepairs()
    {
        // The exit rule: "any non-blank line with fewer than four spaces of
        // indentation ends the code block immediately." Without it the block runs
        // to the end of the document and the pass is dead below the first
        // transcript.
        const string text = "Run this:\n\n    $ echo one\n\nNotation: $a +\nb$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(1, result.RepairableDefectCount);
        Assert.Equal("Run this:\n\n    $ echo one\n\nNotation: $a + b$ tail\n", result.RepairedText);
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
        // NOT code, and that direction is safe only in the RENDERER, where not-code
        // costs at worst a leaked placeholder token. In THIS analyzer not-code
        // means the line IS scanned and the wrap-join may fold it — measured,
        // "Text." / fence / "    $ echo one" / "    $ echo two" is repaired to
        // "    $ echo one $ echo two", merging two shell commands into one line the
        // reader would copy and run. The freeze's not-code direction is the
        // DESTRUCTIVE one here. That path is filed as
        // work-items/bugs/2026-08-20-health-analyzer-repair-merges-indented-code-lines.md
        // and is not fixed by this change.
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
        Assert.Equal(text, result.RepairedText);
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
        // Asserted on the repaired TEXT, byte for byte, because the defect COUNT
        // never showed the damage — the destroyed version reported a tidy
        // "1 repairable defect" and read like a successful repair.
        const string text =
            "Notation: $W =\n"
            + "$$ E = mc^2 $$\n"
            + "x$ tail\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
    }

    [Fact]
    public void AListItemBelowAnOpenSpanIsNotAContinuationSoBothPricesSurvive()
    {
        // Rule G. The join strips WHITESPACE from the line it appends, and a list
        // marker is not whitespace, so it used to survive into the middle of the
        // joined line: these two items became "- Basic $20 - Pro $30", out of which
        // the renderer built a formula reading "20 - Pro" — fabricated entirely
        // from the second line's marker. A pricing document of list items carrying
        // prices is the exact shape this destroys.
        const string text = "- Basic $20\n- Pro $30\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
    }

    [Fact]
    public void AQuotedContinuationIsRefusedWhileALazyOneStillRepairs()
    {
        // THE discrimination rule G exists to make: same quote, same formula, and
        // the two differ only in whether line two carries the marker.
        //
        // Marked — line two opens a block of its own, so it is not the rest of line
        // one's inline content. Folding it put the marker INSIDE the span, which
        // then closed around "= >", a different formula than the author wrote.
        // Refuse instead: no repair offered, source untouched.
        const string marked = "> Text $E =\n> mc^2$ more.\n";

        var markedResult = MarkdownMathHealthAnalyzer.Analyze(marked);

        Assert.Equal(marked, markedResult.RepairedText);
        Assert.Equal(0, markedResult.RepairableDefectCount);

        // Lazy — line two carries no marker, so markdown reads it as a lazy
        // continuation of the quoted paragraph. It IS the rest of the span, and the
        // repair this pass exists for must still happen.
        const string lazy = "> Text $E =\nmc^2$ more.\n";

        var lazyResult = MarkdownMathHealthAnalyzer.Analyze(lazy);

        Assert.Equal("> Text $E = mc^2$ more.\n", lazyResult.RepairedText);
        Assert.Equal(1, lazyResult.RepairableDefectCount);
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

        Assert.Equal(deeper, deeperResult.RepairedText);
        Assert.Equal(0, deeperResult.RepairableDefectCount);
        Assert.Equal(nested, nestedResult.RepairedText);
        Assert.Equal(0, nestedResult.RepairableDefectCount);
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

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
    }

    [Fact]
    public void MathWrappedInsideAListItemStillRepairs()
    {
        // THE GUARD against an over-broad rule G. The continuation here is indented
        // under a list item and carries no marker of its own, so it is genuinely
        // the rest of the span. The formula corpus is full of this shape; refusing
        // it would break the repair this pass exists for.
        const string text = "- item\n\n    $E =\n    mc^2$ done.\n";

        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal("- item\n\n    $E = mc^2$ done.\n", result.RepairedText);
        Assert.Equal(1, result.RepairableDefectCount);
    }

    [Fact]
    public void AnUnmarkedContinuationFoldsEvenOnAListLineOrAcrossThreeLines()
    {
        // Second half of the guard: rule G keys on the CONTINUATION line opening a
        // block, never on the line being folded FROM. A wrap that starts on a list
        // item still repairs, and a multi-line wrap still folds all the way.
        const string onListLine = "- item $a +\n  b$ tail\n";
        const string threeLines = "Text $a +\nb +\nc$ tail\n";

        var onListLineResult = MarkdownMathHealthAnalyzer.Analyze(onListLine);
        var threeLinesResult = MarkdownMathHealthAnalyzer.Analyze(threeLines);

        Assert.Equal("- item $a + b$ tail\n", onListLineResult.RepairedText);
        Assert.Equal(1, onListLineResult.RepairableDefectCount);
        Assert.Equal("Text $a + b + c$ tail\n", threeLinesResult.RepairedText);
        Assert.Equal(1, threeLinesResult.RepairableDefectCount);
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
        // The join strips only whitespace, so folding it dragged the hashes into
        // mid-line: "Text $a + # Heading b$ here", one paragraph carrying a
        // formula the author never wrote, and the heading gone from a file the
        // banner then OVERWRITES ON DISK.
        //
        // The shapes here are the ones CommonMark 0.31.2 §4.2 admits: one to six
        // hashes followed by a space, a tab, or the end of line, at up to three
        // spaces of indentation.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
    }

    [Fact]
    public void AHashThatOpensNoHeadingStillRepairs()
    {
        // The other side of the ATX arm, and the reason it counts the run and
        // checks what follows it instead of testing the first character. Markdig
        // parses BOTH of these as one paragraph: "#tag" has no space after the
        // hash, and seven hashes exceed the six §4.2 allows. Refusing them would
        // withhold a repair the pass exists for on a line that opens nothing.
        const string noSpace = "Text $a +\n#tag b$ here\n";
        const string sevenHashes = "Text $a +\n####### Seven b$ here\n";

        var noSpaceResult = MarkdownMathHealthAnalyzer.Analyze(noSpace);
        var sevenResult = MarkdownMathHealthAnalyzer.Analyze(sevenHashes);

        Assert.Equal("Text $a + #tag b$ here\n", noSpaceResult.RepairedText);
        Assert.Equal(1, noSpaceResult.RepairableDefectCount);
        Assert.Equal("Text $a + ####### Seven b$ here\n", sevenResult.RepairedText);
        Assert.Equal(1, sevenResult.RepairableDefectCount);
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

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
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

        Assert.Equal(text, result.RepairedText);
        Assert.Equal(0, result.RepairableDefectCount);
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
        // vacuum" bias the list-bullet arm already ships. A repair withheld, not
        // a rewrite.
        const string starRun = "Text $a +\n*** b$ here\n";

        var starResult = MarkdownMathHealthAnalyzer.Analyze(starRun);

        Assert.Equal(starRun, starResult.RepairedText);
        Assert.Equal(0, starResult.RepairableDefectCount);

        // NOT WIDER: '=' gets no such bias, because a setext underline is the
        // only block it can open and that requires the rest of the line to be
        // empty. '=' opens a wrapped formula's second line constantly, so
        // widening it would cost the repair this pass exists for.
        const string equalsRun = "Notation: $y\n= mc^2$ done.\n";
        const string equalsThree = "Notation: $y\n=== mc^2$ done.\n";

        var equalsResult = MarkdownMathHealthAnalyzer.Analyze(equalsRun);
        var equalsThreeResult = MarkdownMathHealthAnalyzer.Analyze(equalsThree);

        Assert.Equal("Notation: $y = mc^2$ done.\n", equalsResult.RepairedText);
        Assert.Equal(1, equalsResult.RepairableDefectCount);
        Assert.Equal("Notation: $y === mc^2$ done.\n", equalsThreeResult.RepairedText);
        Assert.Equal(1, equalsThreeResult.RepairableDefectCount);
    }

    [Theory]
    [InlineData("Notation: $y =\n*x$ done.\n", "Notation: $y = *x$ done.\n")]
    [InlineData("Notation: $y =\n-x$ done.\n", "Notation: $y = -x$ done.\n")]
    [InlineData("Notation: $y =\n_x$ done.\n", "Notation: $y = _x$ done.\n")]
    [InlineData("Notation: $y =\n**x$ done.\n", "Notation: $y = **x$ done.\n")]
    [InlineData("Notation: $y =\n--x$ done.\n", "Notation: $y = --x$ done.\n")]
    [InlineData("Notation: $y =\n*-* x$ done.\n", "Notation: $y = *-* x$ done.\n")]
    [InlineData("Notation: $y =\n= = =$ done.\n", "Notation: $y = = = =$ done.\n")]
    [InlineData("Notation: $y =\n***x$ done.\n", "Notation: $y = ***x$ done.\n")]
    [InlineData("Notation: $y =\n___x$ done.\n", "Notation: $y = ___x$ done.\n")]
    [InlineData("Notation: $y =\n-- x$ done.\n", "Notation: $y = -- x$ done.\n")]
    [InlineData("Notation: $y =\n** x$ done.\n", "Notation: $y = ** x$ done.\n")]
    public void TexThatBeginsWithABreakCharacterButOpensNoBlockStillRepairs(string text, string expected)
    {
        // THE GUARD on the leaf half. A wrapped formula's second line may open
        // with the very characters a thematic break is made of, and Markdig parses
        // every line here as ordinary paragraph text: a run of two is short of the
        // three §4.1 needs, "*-*" is not a run of MATCHING characters, and
        // "= = =" is not the contiguous run §4.3 needs. Refusing these would eat
        // mathematics that repairs correctly today, which is the failure this
        // whole line of work exists to avoid.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(expected, result.RepairedText);
        Assert.Equal(1, result.RepairableDefectCount);
    }

    [Theory]
    [InlineData("Text $a +\n**\nb$ tail\n", "Text $a + ** b$ tail\n")]
    [InlineData("Text $a +\n__\nb$ tail\n", "Text $a + __ b$ tail\n")]
    [InlineData("Text $a +\n= = =\nb$ tail\n", "Text $a + = = = b$ tail\n")]
    public void AMarkerLineTooShortOrTooBrokenToBeABreakStillRepairs(string text, string expected)
    {
        // The same guard where the whole line is nothing BUT markers, which is
        // the case the two exact forms decide and the one the shapes above never
        // reach. Markdig parses all three as a single paragraph: "**" and "__"
        // are one short of the three §4.1 needs, and "= = =" is not the CONTIGUOUS
        // run §4.3 needs — a setext underline is one sequence of '=', not several.
        // Each is one character away from a line that IS refused, which is the
        // point of pinning them.
        var result = MarkdownMathHealthAnalyzer.Analyze(text);

        Assert.Equal(expected, result.RepairedText);
        Assert.Equal(1, result.RepairableDefectCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void ALineWithNothingButIndentationOpensNoLeafBlock(string line)
    {
        // Pins the predicate directly rather than through Analyze, because the
        // wrap-join breaks on a blank line BEFORE it asks — so no document can
        // drive this bounds check, and only a direct call can hold it. It is not
        // decoration: the scan indexes line[index] straight after, and
        // MarkdownIndentedCodeTracker.OpensLeafBlock is public, so a caller that
        // does not pre-filter blanks would index past the end without it. Answers
        // the same false as OpensBlock does for the same input.
        Assert.False(MarkdownIndentedCodeTracker.OpensLeafBlock(line));
        Assert.False(MarkdownIndentedCodeTracker.OpensBlock(line));
    }
}
