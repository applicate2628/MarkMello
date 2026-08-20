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
}
