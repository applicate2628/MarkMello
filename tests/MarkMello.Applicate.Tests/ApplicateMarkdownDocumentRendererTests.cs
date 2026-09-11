using MarkMello.Applicate.Desktop.Math;
using MarkMello.Domain;
using Xunit;

namespace MarkMello.Applicate.Tests;

public sealed class ApplicateMarkdownDocumentRendererTests
{
    [Fact]
    public void RenderExtractsStandaloneDisplayMathBlocks()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            Before

            $$
            T_{zt}e_{t} + T_{zz}e_{z} = 0
            $$

            After
            """);

        Assert.Contains(document.Blocks, block => block is ApplicateMathBlock math
            && math.Tex.Contains("T_{zt}", StringComparison.Ordinal));
        Assert.Contains(document.Blocks, block => block is MarkdownParagraphBlock paragraph
            && paragraph.Inlines.OfType<MarkdownTextInline>().Any(text => text.Text.Contains("Before", StringComparison.Ordinal)));
        Assert.Contains(document.Blocks, block => block is MarkdownParagraphBlock paragraph
            && paragraph.Inlines.OfType<MarkdownTextInline>().Any(text => text.Text.Contains("After", StringComparison.Ordinal)));
    }

    [Fact]
    public void RenderDoesNotExtractDisplayMathInsideCodeFences()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            ```text
            $$
            raw
            $$
            ```
            """);

        Assert.DoesNotContain(document.Blocks, block => block is ApplicateMathBlock);
        Assert.Contains(document.Blocks, block => block is MarkdownCodeBlock code
            && code.Code.Contains("raw", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderTreatsStandaloneInlineMathLineAsDisplayMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            Before

            $T_{zt}e_{t} + T_{zz}e_{z} = 0$

            After
            """);

        Assert.Contains(document.Blocks, block => block is ApplicateMathBlock math
            && math.Tex.Contains("T_{zt}", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderPreservesInlineMathInsideParagraphs()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("Before $\\beta^{2}$ after.");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Contains(paragraph.Inlines, inline => inline is MarkdownMathInline math
            && math.Tex == "\\beta^{2}");
        Assert.DoesNotContain(paragraph.Inlines.OfType<MarkdownTextInline>(), text =>
            text.Text.Contains("APPLICATE_MATH", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderDoesNotTreatLineWithTwoInlineMathSpansAsDisplayMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("$\\mathbf r_{q}\\in\\Gamma_{p}$ нужно получить local coordinates $(u_{q},v_{q})$");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = paragraph.Inlines.OfType<MarkdownMathInline>().ToArray();
        Assert.Equal(2, math.Length);
        Assert.Equal("\\mathbf r_{q}\\in\\Gamma_{p}", math[0].Tex);
        Assert.Equal("(u_{q},v_{q})", math[1].Tex);
        Assert.Contains(paragraph.Inlines.OfType<MarkdownTextInline>(), text =>
            text.Text.Contains("нужно получить local coordinates", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderPreservesMathLikeTextInsideInlineCode()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("Keep `$x$` as code, but render $y$ as math.");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Contains(paragraph.Inlines, inline => inline is MarkdownCodeInline code
            && code.Code == "$x$");
        Assert.Contains(paragraph.Inlines, inline => inline is MarkdownMathInline math
            && math.Tex == "y");
        Assert.DoesNotContain(paragraph.Inlines.OfType<MarkdownCodeInline>(), code =>
            code.Code.Contains("APPLICATE_MATH", StringComparison.Ordinal));
    }

    [Fact]
    public void NormalizeTexForRendererHandlesCommonAliases()
    {
        var normalized = ApplicateMarkdownDocumentRenderer.NormalizeTexForRenderer(@"\tfrac{1}{2} + \dfrac{a}{b} + x^{\prime} + y^\prime");

        Assert.Equal(@"\frac{1}{2} + \frac{a}{b} + x' + y'", normalized);
    }

    [Fact]
    public void NormalizeTexForRendererStripsUnsupportedBraceAnnotations()
    {
        var normalized = ApplicateMarkdownDocumentRenderer.NormalizeTexForRenderer(
            @"\underbrace{\frac{1}{\mu_{r}} x}_{\text{curl-curl}} - \overbrace{k_{0}^{2} y}^{mass}");

        Assert.Equal(@"\frac{1}{\mu_{r}} x - k_{0}^{2} y", normalized);
    }

    [Fact]
    public void NormalizeTexForRendererStripsUnsupportedBoldsymbolFormatting()
    {
        var normalized = ApplicateMarkdownDocumentRenderer.NormalizeTexForRenderer(
            @"E_{h} = \sum_{j=1}^{N} x_{j}\boldsymbol\phi_{j} + \boldsymbol{\nabla \times \phi_{j}}");

        Assert.Equal(
            @"E_{h} = \sum_{j=1}^{N} x_{j}\phi_{j} + \nabla \times \phi_{j}",
            normalized);
    }

    [Fact]
    public void NormalizeTexForRendererStripsUnsupportedBoxedFormatting()
    {
        var normalized = ApplicateMarkdownDocumentRenderer.NormalizeTexForRenderer(
            @"\boxed{\text{в LHS мода задаёт admittance}} + \boxed{T_{zt}e_{t}}");

        Assert.Equal(@"\text{в LHS мода задаёт admittance} + T_{zt}e_{t}", normalized);
    }

    [Fact]
    public void RenderConvertsGithubMathFenceToDisplayMath()
    {
        // GitHub / ChatGPT emit display formulas as a ```math fenced block; it
        // must render as a formula, not literal monospace TeX.
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            Before

            ```math
            R_{dc} \approx \frac{h}{\sigma \cdot 2 \pi r t}
            ```

            After
            """);

        Assert.Contains(document.Blocks, block => block is ApplicateMathBlock math
            && math.Tex.Contains("R_{dc}", StringComparison.Ordinal));
        // The fence must NOT survive as a code block.
        Assert.DoesNotContain(document.Blocks, block => block is MarkdownCodeBlock);
        Assert.Contains(document.Blocks, block => block is MarkdownParagraphBlock paragraph
            && paragraph.Inlines.OfType<MarkdownTextInline>().Any(text => text.Text.Contains("After", StringComparison.Ordinal)));
    }

    [Fact]
    public void RenderLeavesNonMathCodeFenceUntouched()
    {
        // A plain / language-tagged code block must stay a code block — only the
        // exact `math` info string is treated as a formula, so a genuine TeX code
        // sample is never misread.
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            ```text
            R_{dc} \approx \frac{h}{x}
            ```
            """);

        Assert.DoesNotContain(document.Blocks, block => block is ApplicateMathBlock);
        Assert.Contains(document.Blocks, block => block is MarkdownCodeBlock code
            && code.Code.Contains("R_{dc}", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderMathFencePreservesSourceLinesLikeDollarDelimiters()
    {
        // The fence→$$ rewrite is line-count preserving: a task item after a
        // ```math block must land on the SAME source line as after an equivalent
        // $$…$$ block (a wrong line would make a reading-mode checkbox click
        // write the wrong file line).
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var fenced = renderer.Render("""
            ```math
            a = b
            ```

            - [ ] task after math
            """);
        var dollars = renderer.Render("""
            $$
            a = b
            $$

            - [ ] task after math
            """);

        var fencedTask = Assert.Single(fenced.Blocks.OfType<MarkdownListBlock>()).Items.Single().TaskSourceLine;
        var dollarTask = Assert.Single(dollars.Blocks.OfType<MarkdownListBlock>()).Items.Single().TaskSourceLine;
        Assert.NotNull(fencedTask);
        Assert.Equal(dollarTask, fencedTask);
    }
    // The inline-math pre-tokenizer scans only the segments BETWEEN inline-code
    // runs, so a `$…$` pair straddling one is left for Markdig. Markdig's math
    // extension claims it, and before the converter grew a MathInline case that
    // claim went nowhere: the whole span was dropped and the text vanished from
    // the rendered document.
    [Fact]
    public void RenderPreservesInlineMathStraddlingAnInlineCodeSpan()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("text before $a `code` b$ text after");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Contains(paragraph.Inlines, inline => inline is MarkdownMathInline math
            && math.Tex == "a `code` b");
        Assert.Contains(paragraph.Inlines.OfType<MarkdownTextInline>(), text =>
            text.Text.Contains("text before", StringComparison.Ordinal));
        Assert.Contains(paragraph.Inlines.OfType<MarkdownTextInline>(), text =>
            text.Text.Contains("text after", StringComparison.Ordinal));
    }

    // The span the pre-tokenizer DOES claim must come through the same single
    // model type, unchanged and TeX-normalized, so closing the Markdig hole did
    // not quietly reroute the path that already worked.
    [Fact]
    public void RenderKeepsPreTokenizerClaimedInlineMathUnchanged()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("before $\\tfrac{a}{b}$ after");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("\\frac{a}{b}", math.Tex);
        Assert.Equal(
            "before ",
            Assert.IsType<MarkdownTextInline>(paragraph.Inlines[0]).Text);
        Assert.Equal(
            " after",
            Assert.IsType<MarkdownTextInline>(paragraph.Inlines[^1]).Text);
    }

    // An inline type the converter has no case for must degrade to its literal
    // text, never to nothing. A CommonMark autolink is exactly such a type
    // (Markdig yields AutolinkInline, a LeafInline no case matched), and it was
    // being deleted outright — 25 DOI links vanished from a single corpus
    // document. The fallback is what turns a future gap into a rendering wart
    // instead of silent data loss.
    [Fact]
    public void RenderDegradesUnhandledInlineToTextInsteadOfDroppingIt()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("DOI: <https://doi.org/10.1109/8.558666> end");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var plain = string.Concat(paragraph.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        Assert.Contains("https://doi.org/10.1109/8.558666", plain, StringComparison.Ordinal);
        Assert.Contains("DOI:", plain, StringComparison.Ordinal);
        Assert.Contains("end", plain, StringComparison.Ordinal);
    }

    // The counterweight to the fallback above: a task-list marker is structural,
    // not content. The list item already renders it as a checkbox, so the
    // fallback must NOT resurrect a literal "[ ]" beside it. Markdig encodes the
    // difference by whether the inline overrides ToString(), and this pins that
    // the converter still honors it.
    [Fact]
    public void RenderDoesNotResurrectTaskListMarkerAsLiteralText()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("- [ ] a task item");

        var list = Assert.Single(document.Blocks.OfType<MarkdownListBlock>());
        var item = Assert.Single(list.Items);
        Assert.False(item.TaskChecked);
        var paragraph = Assert.Single(item.Blocks.OfType<MarkdownParagraphBlock>());
        var plain = string.Concat(paragraph.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        // Exact equality, not a substring probe: an unguarded fallback does not
        // re-emit the source marker "[ ]" -- it emits the inline's .NET type name
        // ("Markdig.Extensions.TaskLists.TaskList"), because that is what an
        // un-overridden ToString() returns. Only pinning the WHOLE text catches
        // both leaks.
        Assert.Equal("a task item", plain.Trim());
        Assert.DoesNotContain("Markdig", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("[ ]", plain, StringComparison.Ordinal);
    }

    // --- inline-math CONTENT rejector ---------------------------------------
    //
    // The delimiter regex pairs any two '$', so ordinary prices became formulas:
    // every one of the nine rows of a real price table rendered its last column as
    // mathematics ("Plus $20; больше лимитов в Pro $100/$200" read as the formula
    // "20; больше лимитов в Pro"). The fix decides on the span's CONTENT and leaves
    // the delimiter pattern byte-for-byte alone, because every delimiter-level rule
    // was measured against a 137 602-file corpus and destroys real formulas — see
    // the pattern comments on ApplicateMarkdownDocumentRenderer.
    //
    // Each test below names the mutation it is here to catch. A test that has not
    // been seen fail is not a test.

    // Catches: deleting the IsCurrencyRatherThanMath guard.
    // Catches (first three rows only): dropping 'А-ЯЁа-яё' from the letter class.
    // Those three reject only because a CYRILLIC letter follows the digits, so they
    // are also the runtime proof that this UTF-8-without-BOM source decodes as
    // UTF-8 — a mis-decoded character class would silently stop matching.
    [Theory]
    [InlineData("Plus $20; больше лимитов в Pro $100/$200")]
    [InlineData("Pro $20; повышенные лимиты в Max $100/$200")]
    [InlineData("SuperGrok $30; больше лимитов в Plus $100")]
    [InlineData("Qoder Pro $20; Pro+ $60; Ultra $200")]
    public void RenderDoesNotTurnAPriceCellIntoMath(string cell)
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(cell);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Empty(paragraph.Inlines.OfType<MarkdownMathInline>());
        // Whole text, not a substring probe: a declined span must come back as the
        // author's own bytes, '$' signs included, not as a stripped formula body.
        var plain = string.Concat(paragraph.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        Assert.Equal(cell, plain);
    }

    // Catches: dropping the em dash from the separator class '[→|—–]'.
    // This cell has no letter after its digits — "$19 — 256 …" — so the dash is the
    // ONLY clause that can reject it. Without it the cell renders as a formula
    // again while every other price cell keeps passing, which is exactly the kind
    // of partial fix that reads as done.
    [Fact]
    public void RenderDoesNotTurnADashSeparatedPriceCellIntoMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();
        const string cell = "Moderato $19 — 256 тыс. токенов; Allegro $99 — 1 млн";

        var document = renderer.Render(cell);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Empty(paragraph.Inlines.OfType<MarkdownMathInline>());
        var plain = string.Concat(paragraph.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        Assert.Equal(cell, plain);
    }

    // The other two members of the separator class, which the operator's document
    // happens not to exercise. Catches: narrowing '[→|—–]' to the em dash alone.
    [Theory]
    [InlineData("Pro $20 – 100 тыс; Max $200")]
    [InlineData("Pro $20 → Max $200")]
    public void RenderDoesNotTurnAnEnDashOrArrowPriceCellIntoMath(string cell)
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(cell);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Empty(paragraph.Inlines.OfType<MarkdownMathInline>());
    }

    // The shape actually reported: the cell lives in a table, and a table cell also
    // carries RawText for write-back. Catches: deleting the guard.
    [Fact]
    public void RenderDoesNotTurnAPriceCellInsideATableIntoMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            | Model | Pricing |
            | --- | --- |
            | Codex | Plus $20; больше лимитов в Pro $100/$200 |
            """);

        var table = Assert.Single(document.Blocks.OfType<MarkdownTableBlock>());
        var cell = Assert.Single(table.Rows)[^1];
        Assert.Empty(cell.Inlines.OfType<MarkdownMathInline>());
        var plain = string.Concat(cell.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        Assert.Equal("Plus $20; больше лимитов в Pro $100/$200", plain);
    }

    [Fact]
    public void RenderPreservesBothInlineMathDelimiterFormsInsideTableCells()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("""
            | Dollar | LaTeX |
            | --- | --- |
            | $x$ | \(x\) |
            """);

        var table = Assert.Single(document.Blocks.OfType<MarkdownTableBlock>());
        Assert.Equal(2, table.Header.Count);
        var row = Assert.Single(table.Rows);
        Assert.Equal(2, row.Count);
        Assert.Equal("x", Assert.IsType<MarkdownMathInline>(Assert.Single(row[0].Inlines)).Tex);
        Assert.Equal("x", Assert.IsType<MarkdownMathInline>(Assert.Single(row[1].Inlines)).Tex);
    }

    // The over-rejection guard: formulas the rejector must never claim. The first
    // six are the shapes a leading-digit or closing-digit DELIMITER clause was
    // measured to destroy (9 611 and 183 real formulas respectively), which is why
    // this rule lives on content instead.
    //
    // '$5$' is the specific case a leading-digit delimiter clause killed: the
    // content is digits and NOTHING follows them, so the reject pattern — which
    // requires a word or a separator after the digits — cannot match.
    //
    // Each shape appears twice, and the trailing-space variant is the one with
    // teeth. Markdig's math extension re-claims whatever the pre-tokenizer
    // declines, so a bare '$1/R$' would still render as math even if this rule
    // wrongly rejected it; Markdig refuses a span whose closing '$' is preceded by
    // whitespace, so '$1/R $' fails the moment the rule over-rejects. Measured, not
    // assumed: widening the separator class to '/' (the obvious way to close the
    // '100/' gap below) leaves 'value $1/R$ here' green and turns 'value $1/R $
    // here' and 'value $1/R$2 here' into plain text — and the second of those is
    // the '$\times$30' idiom shape the corpus measurement exists to protect.
    [Theory]
    [InlineData("value $5$ here", "5")]
    [InlineData("value $5 $ here", "5")]
    [InlineData("value $x$ here", "x")]
    [InlineData("value $x $ here", "x")]
    [InlineData("value $E = mc^2$ here", "E = mc^2")]
    [InlineData("value $E = mc^2 $ here", "E = mc^2")]
    [InlineData("value $10^{-6}$ here", "10^{-6}")]
    [InlineData("value $10^{-6} $ here", "10^{-6}")]
    [InlineData("value $1/R$ here", "1/R")]
    [InlineData("value $1/R $ here", "1/R")]
    [InlineData(@"value $31.8893\,\Omega$ here", @"31.8893\,\Omega")]
    [InlineData(@"value $31.8893\,\Omega $ here", @"31.8893\,\Omega")]
    public void RenderPreservesAGenuineInlineFormula(string markdown, string expectedTex)
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(markdown);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal(expectedTex, math.Tex);
    }

    // The formulas that WOULD match the currency shape, each held back by a
    // different clause of the reject pattern. Without these the rejector's own
    // safety clauses are unguarded, because none of the formulas above even
    // reaches them.
    //
    //   '$2 x^2 $'    the '[\^_{}]' TeX override. Digits, a space, a letter —
    //                 currency-shaped — but the '^' says mathematics.
    //   '$T = 300 K $' the '^' anchor. Unanchored, the "300 K" INSIDE the formula
    //                 matches and an ordinary physical quantity is destroyed.
    //   '$2x $'       the '\s+' before the letter. The space between number and
    //                 word is what separates a price from a coefficient.
    //
    // The trailing space inside each span is load-bearing FOR THE TEST, and was
    // arrived at by measurement, not by taste. Markdig's own math extension
    // re-claims every span the pre-tokenizer declines, so for a span Markdig
    // considers well formed ("$2 x^2$") the pre-tokenizer's verdict is invisible
    // here — all three clauses could be deleted and this test would still pass.
    // Markdig refuses a span whose closing '$' is preceded by whitespace, so with
    // the trailing space the pre-tokenizer is the ONLY thing that can claim the
    // formula and its verdict becomes observable. The no-space variants are kept
    // beside them to pin that safety net rather than leave it undocumented.
    [Theory]
    [InlineData("value $2 x^2$ here", "2 x^2")]
    [InlineData("value $2 x^2 $ here", "2 x^2")]
    [InlineData("value $T = 300 K$ here", "T = 300 K")]
    [InlineData("value $T = 300 K $ here", "T = 300 K")]
    [InlineData("value $2x$ here", "2x")]
    [InlineData("value $2x $ here", "2x")]
    public void RenderPreservesAFormulaTheCurrencyShapeAlmostClaims(string markdown, string expectedTex)
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(markdown);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal(expectedTex, math.Tex);
    }

    // The rejector is scoped to the '$…$' branch; a '\(…\)' span is never offered
    // to it. '$' is overloaded — currency, shell prompt, shell variable and math
    // all spell it the same way — and that overload is the entire defect. '\(' is
    // not overloaded: nobody writes a price as '\(20\)', so an author who typed it
    // stated the intent and a heuristic there can only be wrong. A judgement about
    // intent, not a corpus result — the corpus holds no '\(…\)' span the rejector
    // would have touched.
    //
    // It also has no safety net. Markdig re-claims a declined '$…$' span, but its
    // math extension does not read '\(…\)' at all, so before this scoping every
    // such span the rejector claimed was destroyed outright with nothing to catch
    // it — measured: 'value \(20 x\) here' rendered as plain text.
    //
    // Catches: applying the rejector to both branches again. Only the first case
    // discriminates; '20 000 рублей' is kept by the reject pattern regardless
    // (digits, space, then more DIGITS — no letter and no separator follows), and
    // is here because it is the shape a reader will assume is at risk.
    [Theory]
    [InlineData(@"value \(20 x\) here", "20 x")]
    [InlineData(@"value \(20 000 рублей\) here", "20 000 рублей")]
    public void RenderNeverAppliesTheCurrencyRejectorToALatexInlineSpan(string markdown, string expectedTex)
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(markdown);

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal(expectedTex, math.Tex);
    }

    // The other half of that contrast: the SAME content behind '$' delimiters is
    // still rejected. Written with the trailing space for the reason given on
    // RenderPreservesAFormulaTheCurrencyShapeAlmostClaims — a bare '$20 x$' is
    // re-claimed by Markdig, so only this form makes the rejector's verdict
    // observable.
    [Fact]
    public void RenderStillRejectsTheSameContentWrittenWithDollarDelimiters()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("value $20 x $ here");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        Assert.Empty(paragraph.Inlines.OfType<MarkdownMathInline>());
        var plain = string.Concat(paragraph.Inlines.OfType<MarkdownTextInline>().Select(text => text.Text));
        Assert.Equal("value $20 x $ here", plain);
    }

    // --- KNOWN GAPS, pinned deliberately ------------------------------------
    //
    // These two are NOT fixed by this rule, and both were measured, not assumed.
    // The rejector requires the span's content to START with a digit, so a span
    // whose content is a shell command, or digits followed by neither a word nor a
    // separator, is invisible to it. They are pinned so that the gap is a stated
    // fact rather than a surprise, and so that any future widening of the rule has
    // to change these tests on purpose.
    //
    // Do NOT close them by widening the separator class. Adding '/' does reject
    // '100/', and it also rejects '1/R' — measured: 'value $1/R $ here' and
    // 'value $1/R$2 here' stop being math, the latter being the '$\times$30' idiom
    // shape the corpus measurement exists to protect. Dropping the leading-digit
    // requirement (which is what a shell prompt would need) re-opens the
    // 9 611-formula hole the content rule exists to avoid.

    // The last surviving math node in the operator's price document (row 2,
    // "Реально — Max $100/$200; …"): the span content is "100/", whose digits are
    // followed by a slash — no word, no separator.
    [Fact]
    public void RenderStillTreatsADigitsThenSlashSpanAsMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("Реально — Max $100/$200; на Pro требует дополнительных кредитов");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("100/", math.Tex);
    }

    // A shell transcript: the content is " mkdir build ", which has no leading
    // digit at all, so the content rejector never applies to it.
    [Fact]
    public void RenderStillTreatsAShellPromptPairAsMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("$ mkdir build $ cd build");

        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("mkdir build", math.Tex);
    }

    // --- INDENTED code blocks: the other scanning boundary ---
    //
    // The pre-tokenizer has always copied a FENCED block verbatim. It had no
    // notion of an INDENTED one, so '    $ mkdir build $ cd build' was tokenized,
    // Markdig then parsed the line as a code block, and RestoreInlineMath — which
    // walks inline containers only — could never reach inside it. The reader was
    // shown '@@APPLICATE_MATH_0@@ cd build' and the command was unrecoverable.
    //
    // These fixtures deliberately build their markdown from explicit "\n" pieces
    // rather than a raw string literal: the whole subject is leading whitespace,
    // and a raw literal's closing-delimiter indentation rule would make the real
    // column count invisible at the call site.
    //
    // Every one of these strings is a NORMAL C# string, so '\n' is a newline and
    // the four leading spaces are four real spaces.
    //
    // Several fixtures below carry the span '$\sim$51' rather than a prettier
    // formula, and that choice is load-bearing. The tracker changes only whether a
    // span is TOKENIZED; it never changes how Markdig divides the text into
    // blocks. And for a span Markdig considers well formed ('$M_{x}=1$', even
    // '$ mkdir build $') Markdig's own math extension re-claims it, so declining
    // to tokenize is invisible in the tree — measured, not assumed. The ONLY spans
    // where the pre-tokenizer's verdict is decisive are the ones Markdig declines:
    // a closing '$' followed by a digit ('$\sim$51', '$\le$3', '$\times$30' — the
    // corpus idiom the delimiter rule exists to protect). Those spans are
    // therefore the only fixtures that can tell a correct boundary from a broken
    // one, and a test written with a well-formed span instead is green under a
    // mutation that eats list mathematics.

    [Fact]
    public void RenderKeepsAnIndentedCodeBlockLiteralInsteadOfMintingAMathToken()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "Then configure, compile, and install the deal.II library with:\n"
            + "\n"
            + "    $ mkdir build $ cd build\n"
            + "    $ cmake -DCMAKE_INSTALL_PREFIX=/path $ make install    (alternatively $ make -jN install) $ make test\n"
            + "\n"
            + "To build from the repository, execute the following commands first:\n"
            + "\n"
            + "    $ git clone https://github.com/dealii/dealii $ cd dealii\n");

        var codeBlocks = document.Blocks.OfType<MarkdownCodeBlock>().ToList();
        Assert.Equal(2, codeBlocks.Count);
        Assert.Contains("$ mkdir build $ cd build", codeBlocks[0].Code, StringComparison.Ordinal);
        Assert.Contains("$ cmake -DCMAKE_INSTALL_PREFIX=/path $ make install", codeBlocks[0].Code, StringComparison.Ordinal);
        Assert.Contains("$ git clone https://github.com/dealii/dealii $ cd dealii", codeBlocks[1].Code, StringComparison.Ordinal);

        // The point of the fix: the placeholder is never MINTED on these lines, so
        // there is nothing for a restore pass to have missed.
        Assert.All(codeBlocks, code => Assert.DoesNotContain("@@APPLICATE_MATH_", code.Code, StringComparison.Ordinal));
        Assert.Empty(document.Blocks.OfType<ApplicateMathBlock>());
    }

    // Regression guard on the behaviour that already worked: a FENCED block still
    // keeps its literal '$…$'. The indented-code tracker sits AFTER the fence
    // branch and must not disturb it.
    [Fact]
    public void RenderStillKeepsAFencedCodeBlockLiteral()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "Then run:\n"
            + "\n"
            + "```text\n"
            + "$ mkdir build $ cd build\n"
            + "```\n");

        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("$ mkdir build $ cd build", code.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("@@APPLICATE_MATH_", code.Code, StringComparison.Ordinal);
    }

    // THE test this fix exists not to break. A four-space-indented continuation
    // paragraph inside a list item is prose, not code — CommonMark: "if there is
    // any ambiguity between an interpretation of indentation as a code block and
    // as indicating that material belongs to a list item, the list item
    // interpretation takes precedence". The formula corpus is full of exactly this
    // shape (a bullet list, a blank line, then an indented formula line), so a
    // predicate that called this code would destroy real mathematics — a far worse
    // outcome than the leak it would close.
    [Fact]
    public void RenderStillTreatsFourSpaceIndentedMathInsideAListItemAsMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "- first $a$\n"
            + "- second\n"
            + "\n"
            + "    $\\sim$51 tail\n");

        var list = Assert.Single(document.Blocks.OfType<MarkdownListBlock>());
        Assert.Empty(list.Items.SelectMany(item => item.Blocks).OfType<MarkdownCodeBlock>());

        var continuation = list.Items[^1].Blocks.OfType<MarkdownParagraphBlock>().Last();
        var math = Assert.Single(continuation.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("\\sim", math.Tex);
    }

    // The rule chosen for an indented line with NO blank line before it: it is NOT
    // code. CommonMark — "an indented code block cannot interrupt a paragraph, so
    // there must be a blank line between a paragraph and a following indented code
    // block" — and Markdig agrees, folding the line into the paragraph as a lazy
    // continuation. So the span must stay tokenized and come back as mathematics;
    // treating it as code here would silently eat it.
    [Fact]
    public void RenderTreatsAnIndentedLineThatCannotInterruptAParagraphAsProse()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "Then run:\n"
            + "    $\\sim$51 tail\n");

        Assert.Empty(document.Blocks.OfType<MarkdownCodeBlock>());
        var paragraph = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(document.Blocks));
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("\\sim", math.Tex);
    }

    // CommonMark "Tabs": tabs are not expanded in the line, but "in contexts where
    // spaces help to define block structure, tabs behave as if they were replaced
    // by spaces with a tab stop of 4 characters". One leading tab is therefore four
    // columns and opens an indented code block.
    [Fact]
    public void RenderKeepsATabIndentedCodeBlockLiteral()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "Then run:\n"
            + "\n"
            + "\t$ mkdir build $ cd build\n");

        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("$ mkdir build $ cd build", code.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("@@APPLICATE_MATH_", code.Code, StringComparison.Ordinal);
    }

    // There is no preceding line at the start of the scanned text, so there is no
    // paragraph to interrupt and the block opens immediately. The trailing "After"
    // also pins the exit rule: "any non-blank line with fewer than four spaces of
    // indentation ends the code block immediately".
    [Fact]
    public void RenderDoesNotExtractDisplayMathFromTopLevelIndentedCode()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("    $$\n    E = mc^2\n    $$\n");

        Assert.Empty(document.Blocks.OfType<ApplicateMathBlock>());
        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("E = mc^2", code.Code, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderDoesNotExtractDisplayMathFromListNestedIndentedCode()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("- item\n\n      $$\n      E = mc^2\n      $$\n");

        Assert.Empty(document.Blocks.OfType<ApplicateMathBlock>());
        var list = Assert.Single(document.Blocks.OfType<MarkdownListBlock>());
        var code = Assert.Single(list.Items.SelectMany(item => item.Blocks).OfType<MarkdownCodeBlock>());
        Assert.Contains("E = mc^2", code.Code, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderStillExtractsDisplayMathFromListContentColumn()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("- item\n\n  $$\n  E = mc^2\n  $$\n");

        Assert.Single(document.Blocks.OfType<ApplicateMathBlock>());
    }

    [Fact]
    public void RenderKeepsOverIndentedMarkerLikeTextAsCode()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render("\n    - $x$\n");

        Assert.Empty(document.Blocks.OfType<ApplicateMathBlock>());
        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("- $x$", code.Code, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderKeepsAnIndentedCodeBlockAtTheStartOfTheDocumentLiteral()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "    $ mkdir build $ cd build\n"
            + "\n"
            + "After $\\sim$51\n");

        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("$ mkdir build $ cd build", code.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("@@APPLICATE_MATH_", code.Code, StringComparison.Ordinal);

        // The trailing line is what pins the EXIT rule: it is back at column 0, so
        // the block is over and its span must be tokenized again.
        var after = Assert.Single(document.Blocks.OfType<MarkdownParagraphBlock>());
        Assert.Contains(after.Inlines.OfType<MarkdownTextInline>(), text => text.Text.Contains("After", StringComparison.Ordinal));
        var afterMath = Assert.Single(after.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("\\sim", afterMath.Tex);
    }

    // The list latch has to CLEAR, or the fix would be dead in every document that
    // opens a list before its first indented block — which is most of them. After a
    // blank line, a column-0 line that is not a list marker can be neither list
    // content nor a lazy continuation, so the list is definitively over and
    // indented-code detection resumes.
    [Fact]
    public void RenderResumesIndentedCodeDetectionOnceTheListHasClosed()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "- item $a$\n"
            + "\n"
            + "Plain paragraph.\n"
            + "\n"
            + "    $ mkdir build $ cd build\n");

        var list = Assert.Single(document.Blocks.OfType<MarkdownListBlock>());
        var itemMath = Assert.Single(list.Items.Single().Blocks.OfType<MarkdownParagraphBlock>().Single().Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("a", itemMath.Tex);

        var code = Assert.Single(document.Blocks.OfType<MarkdownCodeBlock>());
        Assert.Contains("$ mkdir build $ cd build", code.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("@@APPLICATE_MATH_", code.Code, StringComparison.Ordinal);
    }

    // Three columns is below the threshold, so this is an ordinary paragraph and
    // its span is mathematics. Guards the four-column constant against being
    // loosened to "any indentation".
    [Fact]
    public void RenderStillTreatsAThreeSpaceIndentedSpanAsMath()
    {
        var renderer = new ApplicateMarkdownDocumentRenderer();

        var document = renderer.Render(
            "Then run:\n"
            + "\n"
            + "   $\\sim$51 tail\n");

        Assert.Empty(document.Blocks.OfType<MarkdownCodeBlock>());
        var paragraph = document.Blocks.OfType<MarkdownParagraphBlock>().Last();
        var math = Assert.Single(paragraph.Inlines.OfType<MarkdownMathInline>());
        Assert.Equal("\\sim", math.Tex);
    }
}
