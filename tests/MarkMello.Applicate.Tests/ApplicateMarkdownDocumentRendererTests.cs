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
}
