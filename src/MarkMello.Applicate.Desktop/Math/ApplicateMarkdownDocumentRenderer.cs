using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MarkMello.Application.Abstractions;
using MarkMello.Domain;
using MarkMello.Infrastructure.Markdown;

namespace MarkMello.Applicate.Desktop.Math;

public sealed class ApplicateMarkdownDocumentRenderer : IMarkdownDocumentRenderer
{
    private static readonly Regex InlineMathPattern = new(
        @"(?<!\\)(\$(?!\$)(.+?)(?<!\\)\$|\\\((.+?)\\\))",
        RegexOptions.Compiled | RegexOptions.Singleline);

    // --- CONTENT rule, layered on top of the DELIMITER rule above ---
    //
    // The delimiter pattern pairs any two '$', so a price list ("Plus $20; больше
    // лимитов в Pro $100/$200") and a shell transcript ("$ mkdir build $ cd build")
    // become formulas. The two patterns below decide, from what is INSIDE an
    // already-matched span, whether it is currency prose rather than math.
    //
    // It is a content rule and not a stricter delimiter rule on purpose. Every
    // delimiter-level alternative was measured against a 137 602-file markdown
    // corpus and refuted: Pandoc's rule (opening '$' not before whitespace +
    // closing '$' not before a digit) destroys 192 real formulas in 39 scientific
    // documents; the closing-digit clause alone destroys 183 (the idiom '$\sim$51',
    // '$\le$3', '$\times$30'); the opening-digit clause alone destroys 9 611
    // (98.7% of leading-digit spans are genuine math: '$10^{-6}$', '$1/R$',
    // '$31.8893\,\Omega$'). Their victim sets are almost disjoint, so no union of
    // delimiter clauses works either. Handing the decision to Markdig instead was
    // measured too: it also rejects '$\sim$51', '$\le$3', '$\times$30', at ~48
    // genuine formulas. Do not re-derive a delimiter rule from these shapes.
    //
    // Keeping the delimiter pattern byte-for-byte is what makes this safe: the set
    // of spans SEEN is unchanged, only the verdict on a seen span differs.

    // TeX override: a span whose content carries superscript, subscript or a group
    // brace is mathematics whatever else it looks like. Measured: 0 of 124 currency
    // spans in the corpus contain one of these, so the override costs nothing and
    // it is what keeps '$5^2$'-shaped spans out of the rejector's reach.
    private static readonly Regex InlineMathTexOnlyContentPattern = new(
        @"[\^_{}]",
        RegexOptions.Compiled);

    // Currency prose: digits at the start of the span, then either a word or one of
    // the list/range separators. '$5$' does NOT match (nothing follows the digits),
    // which is the case a leading-digit DELIMITER clause killed. The em/en dash and
    // arrow in the separator class are load-bearing, not decoration: without them
    // the cell '$19 — 256 тыс. токенов; Allegro $' survives as a formula.
    // The class carries literal Cyrillic and literal dash/arrow characters. These
    // sources are UTF-8 WITHOUT a BOM, so that is only safe because the toolchain
    // is known to decode them as UTF-8 — asserted at runtime by the passing
    // Cyrillic-literal test in LocalizationServiceTests, and by the
    // Cyrillic-rejection test that accompanies this rule.
    private static readonly Regex InlineMathCurrencyContentPattern = new(
        @"^\s*\d[\d.,;:]*(\s+[A-Za-zА-ЯЁа-яё]|\s*[→|—–])",
        RegexOptions.Compiled);

    private static readonly Regex InlineMathTokenPattern = new(
        @"@@APPLICATE_MATH_(\d+)@@",
        RegexOptions.Compiled);

    private readonly IMarkdownDocumentRenderer _inner = new MarkdigMarkdownDocumentRenderer();
    private readonly Func<string, string> _normalizeTex;

    public ApplicateMarkdownDocumentRenderer()
        : this(NormalizeTexForRenderer)
    {
    }

    internal ApplicateMarkdownDocumentRenderer(Func<string, string> normalizeTex)
    {
        _normalizeTex = normalizeTex ?? throw new ArgumentNullException(nameof(normalizeTex));
    }

    public RenderedMarkdownDocument Render(string markdown) => Render(markdown, baseDirectory: null);

    public RenderedMarkdownDocument Render(string markdown, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return RenderedMarkdownDocument.Empty;
        }

        // BEFORE display-math splitting: rewrite GitHub `​```math` fenced blocks to
        // `$$ … $$` so SplitDisplayMath treats them as display math instead of
        // letting Markdig render them as literal monospace TeX source. Line-count
        // preserving, so SourceSpan / TaskSourceLine offsets below stay correct.
        markdown = ApplicateMathCodeFenceNormalizer.Normalize(markdown);

        var blocks = new List<MarkdownBlock>();
        foreach (var segment in SplitDisplayMath(markdown))
        {
            if (segment.IsMath)
            {
                blocks.Add(new ApplicateMathBlock(_normalizeTex(segment.Text))
                {
                    SourceSpan = new MarkdownSourceSpan(segment.StartLine, segment.EndLine)
                });
                continue;
            }

            var protectedText = ProtectInlineMath(segment.Text, _normalizeTex, out var inlineMath, out var inlineMathSource);
            // AFTER math tokenization (so no math text remains), BEFORE Markdig:
            // wrap bare space-containing link destinations in <…> so CommonMark
            // parses them. Line-count-preserving, so every line-indexed consumer
            // (SourceSpan offsets, TaskSourceLine) stays correct.
            protectedText = ApplicateLenientLinkNormalizer.Normalize(protectedText);
            var rendered = _inner.Render(protectedText, baseDirectory);
            var renderedBlocks = inlineMath.Count == 0
                ? rendered.Blocks
                : RestoreInlineMath(rendered.Blocks, inlineMath, inlineMathSource);
            blocks.AddRange(OffsetSourceSpans(renderedBlocks, segment.StartLine));
        }

        return new RenderedMarkdownDocument(blocks, baseDirectory);
    }

    private static IReadOnlyList<MarkdownBlock> OffsetSourceSpans(
        IReadOnlyList<MarkdownBlock> blocks,
        int lineOffset)
        => lineOffset == 0
            ? blocks
            : blocks.Select(block => OffsetSourceSpan(block, lineOffset)).ToList();

    private static MarkdownBlock OffsetSourceSpan(MarkdownBlock block, int lineOffset)
    {
        var sourceSpan = OffsetSourceSpan(block.SourceSpan, lineOffset);
        return block switch
        {
            MarkdownQuoteBlock quote => quote with
            {
                SourceSpan = sourceSpan,
                Blocks = OffsetSourceSpans(quote.Blocks, lineOffset)
            },
            MarkdownListBlock list => list with
            {
                SourceSpan = sourceSpan,
                Items = list.Items
                    .Select(item => item with
                    {
                        Blocks = OffsetSourceSpans(item.Blocks, lineOffset),
                        // TaskSourceLine is segment-relative (this renderer parses
                        // each $$-delimited segment separately), exactly like
                        // SourceSpan — offset it too, or a task-list checkbox after
                        // display math carries the wrong line and a click would
                        // toggle (and, in reading mode, WRITE) the wrong file line.
                        TaskSourceLine = item.TaskSourceLine is { } taskLine
                            ? taskLine + lineOffset
                            : item.TaskSourceLine
                    })
                    .ToList()
            },
            MarkdownTableBlock table => table with
            {
                SourceSpan = sourceSpan,
                // Each cell's Source.SourceLine is segment-relative for the same
                // reason as TaskSourceLine above; offset it so an editable table
                // after display math carries the DOCUMENT-absolute cell line that
                // the write-back's raw whole-document parse expects. CellIndex and
                // RawText are position-independent and stay verbatim.
                Header = OffsetTableCells(table.Header, lineOffset),
                Rows = table.Rows.Select(row => OffsetTableCells(row, lineOffset)).ToList()
            },
            _ => block with { SourceSpan = sourceSpan }
        };
    }

    private static IReadOnlyList<MarkdownTableCell> OffsetTableCells(
        IReadOnlyList<MarkdownTableCell> cells,
        int lineOffset)
        => cells
            .Select(cell => cell.Source is { } cellSource
                ? cell with { Source = cellSource with { SourceLine = cellSource.SourceLine + lineOffset } }
                : cell)
            .ToList();

    private static MarkdownSourceSpan? OffsetSourceSpan(MarkdownSourceSpan? sourceSpan, int lineOffset)
        => sourceSpan is { } span
            ? new MarkdownSourceSpan(span.StartLine + lineOffset, span.EndLine + lineOffset)
            : null;

    private static string ProtectInlineMath(
        string markdown,
        Func<string, string> normalizeTex,
        out IReadOnlyDictionary<int, string> inlineMath,
        out IReadOnlyDictionary<int, string> inlineMathSource)
    {
        var replacements = new Dictionary<int, string>();
        // Parallel map of the ORIGINAL matched bytes ('$x$', '\(x\)'). The tex map
        // above holds NORMALIZED tex, which cannot reconstruct the source, and a
        // table cell's captured RawText must be the true file bytes or its identity
        // key can never match the write-back key.
        var sources = new Dictionary<int, string>();
        var result = new StringBuilder(markdown.Length);
        var inFence = false;
        var fenceMarker = string.Empty;
        var indentedCode = new IndentedCodeTracker();

        foreach (var line in ReadLinesWithEndings(markdown))
        {
            var trimmed = line.Trim();
            if (TryToggleFence(trimmed, ref inFence, ref fenceMarker) || inFence)
            {
                result.Append(line);
                continue;
            }

            // The OTHER kind of code block. A fenced one is copied verbatim above;
            // an INDENTED one has to be copied verbatim for the same reason and was
            // not, so '    $ mkdir build $ cd build' minted a token that no restore
            // pass can ever reach. See IndentedCodeTracker for why the predicate is
            // deliberately narrower than CommonMark's.
            if (indentedCode.IsInsideCodeBlock(line))
            {
                result.Append(line);
                continue;
            }

            AppendLineWithProtectedInlineMath(result, line, replacements, sources, normalizeTex);
        }

        inlineMath = replacements;
        inlineMathSource = sources;
        return result.ToString();
    }

    private static void AppendLineWithProtectedInlineMath(
        StringBuilder result,
        string line,
        Dictionary<int, string> replacements,
        Dictionary<int, string> sources,
        Func<string, string> normalizeTex)
    {
        var cursor = 0;
        while (cursor < line.Length)
        {
            if (line[cursor] == '`')
            {
                var codeSpanEnd = FindCodeSpanEnd(line, cursor);
                if (codeSpanEnd is null)
                {
                    result.Append(line.AsSpan(cursor));
                    return;
                }

                result.Append(line.AsSpan(cursor, codeSpanEnd.Value - cursor));
                cursor = codeSpanEnd.Value;
                continue;
            }

            var nextCodeSpan = line.IndexOf('`', cursor);
            var segmentEnd = nextCodeSpan < 0 ? line.Length : nextCodeSpan;
            AppendProtectedInlineMathSegment(result, line[cursor..segmentEnd], replacements, sources, normalizeTex);
            cursor = segmentEnd;
        }
    }

    private static int? FindCodeSpanEnd(string line, int startIndex)
    {
        var runLength = 0;
        while (startIndex + runLength < line.Length && line[startIndex + runLength] == '`')
        {
            runLength++;
        }

        var marker = new string('`', runLength);
        var closingIndex = line.IndexOf(marker, startIndex + runLength, StringComparison.Ordinal);
        return closingIndex < 0 ? null : closingIndex + runLength;
    }

    private static void AppendProtectedInlineMathSegment(
        StringBuilder result,
        string text,
        Dictionary<int, string> replacements,
        Dictionary<int, string> sources,
        Func<string, string> normalizeTex)
    {
        result.Append(InlineMathPattern.Replace(text, match =>
        {
            // Group 2 is the '$…$' branch, group 3 the '\(…\)' branch. Which of the
            // two matched is what decides whether the currency rejector applies at
            // all — see IsCurrencyRatherThanMath.
            var isDollarSpan = match.Groups[2].Success;
            var tex = isDollarSpan ? match.Groups[2].Value : match.Groups[3].Value;
            if (string.IsNullOrWhiteSpace(tex))
            {
                return match.Value;
            }

            if (isDollarSpan && IsCurrencyRatherThanMath(tex))
            {
                return match.Value;
            }

            var index = replacements.Count;
            replacements.Add(index, normalizeTex(tex.Trim()));
            sources.Add(index, match.Value);
            return $"@@APPLICATE_MATH_{index}@@";
        }));
    }

    /// <summary>
    /// True when the content of an already-matched <c>$…$</c> span reads as
    /// currency prose rather than mathematics. See the pattern declarations at the
    /// top of this type for why the decision is taken on CONTENT and never by
    /// tightening the delimiter pattern.
    ///
    /// <para>ONLY the <c>$…$</c> branch reaches here; a <c>\(…\)</c> span is never
    /// offered to the rejector. '$' is overloaded — currency, shell prompt, shell
    /// variable and mathematics all spell it the same way — and that overload IS
    /// this defect. '\(' is not overloaded at all: nobody writes a price as
    /// '\(20\)'. An author who typed '\(' stated the intent unambiguously, so
    /// there is nothing for a heuristic to disambiguate and running one there can
    /// only ever be wrong. This is a judgement about authorial intent, NOT a corpus
    /// measurement: the corpus holds no <c>\(…\)</c> span the rejector would have
    /// touched, so measurement cannot settle it either way.</para>
    ///
    /// <para>Declining is not a new code path, and — since commit 64b5b57 — no
    /// longer a destructive one. The evaluator already returns <c>match.Value</c>
    /// unchanged for a blank span, which leaves the delimiters in place for Markdig
    /// to re-read, and Markdig's own math extension re-claims every span it
    /// considers well formed: '$2 x^2$' still renders as math after this rejector
    /// declines it. This verdict is decisive only where Markdig ALSO declines — a
    /// closing '$' preceded by whitespace, or followed by a digit. That safety net
    /// is what makes narrowing the pre-tokenizer safe at all: before 64b5b57 added
    /// the converter's <c>MathInline</c> case, an inline it had no case for was
    /// deleted outright, so a decline meant the author's text vanished from the
    /// document. If that fallback is ever removed, this rule becomes destructive
    /// again and the corpus evidence behind it no longer applies.</para>
    /// </summary>
    internal static bool IsCurrencyRatherThanMath(string content)
        => !InlineMathTexOnlyContentPattern.IsMatch(content)
            && InlineMathCurrencyContentPattern.IsMatch(content);

    private static IReadOnlyList<MarkdownBlock> RestoreInlineMath(
        IReadOnlyList<MarkdownBlock> blocks,
        IReadOnlyDictionary<int, string> inlineMath,
        IReadOnlyDictionary<int, string> inlineMathSource)
        => blocks.Select(block => RestoreInlineMath(block, inlineMath, inlineMathSource)).ToList();

    private static MarkdownBlock RestoreInlineMath(
        MarkdownBlock block,
        IReadOnlyDictionary<int, string> inlineMath,
        IReadOnlyDictionary<int, string> inlineMathSource)
        => block switch
        {
            MarkdownHeadingBlock heading => heading with { Inlines = RestoreInlineMath(heading.Inlines, inlineMath) },
            MarkdownParagraphBlock paragraph => paragraph with { Inlines = RestoreInlineMath(paragraph.Inlines, inlineMath) },
            MarkdownQuoteBlock quote => quote with { Blocks = RestoreInlineMath(quote.Blocks, inlineMath, inlineMathSource) },
            MarkdownListBlock list => list with
            {
                Items = list.Items.Select(item => item with
                {
                    Blocks = RestoreInlineMath(item.Blocks, inlineMath, inlineMathSource)
                }).ToList()
            },
            MarkdownTableBlock table => table with
            {
                Header = table.Header.Select(cell => RestoreTableCell(cell, inlineMath, inlineMathSource)).ToList(),
                Rows = table.Rows
                    .Select(row => row.Select(cell => RestoreTableCell(cell, inlineMath, inlineMathSource)).ToList())
                    .ToList()
            },
            _ => block
        };

    /// <summary>
    /// Restores a table cell's inlines AND its captured raw source. The cell's
    /// RawText was extracted from the math-PROTECTED text, so a cell holding a
    /// formula carries '@@APPLICATE_MATH_n@@' instead of the file's own bytes.
    /// Substituting the original matched text back makes RawText the true source
    /// again. Load-bearing twice over: it is what the identity key hashes (a key
    /// over placeholder bytes could never match the write-back key, which comes
    /// from a RAW parse of the real file, so every rich-cell edit would be
    /// refused), and it is what the renderer hands to the caret for editing.
    /// </summary>
    private static MarkdownTableCell RestoreTableCell(
        MarkdownTableCell cell,
        IReadOnlyDictionary<int, string> inlineMath,
        IReadOnlyDictionary<int, string> inlineMathSource)
    {
        var restored = cell with { Inlines = RestoreInlineMath(cell.Inlines, inlineMath) };
        if (cell.Source is not { } source
            || !source.RawText.Contains("@@APPLICATE_MATH_", StringComparison.Ordinal))
        {
            return restored;
        }

        var rawText = InlineMathTokenPattern.Replace(
            source.RawText,
            match => int.TryParse(
                    match.Groups[1].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var index)
                && inlineMathSource.TryGetValue(index, out var original)
                    ? original
                    : match.Value);

        return restored with { Source = source with { RawText = rawText } };
    }

    private static IReadOnlyList<MarkdownInline> RestoreInlineMath(
        IReadOnlyList<MarkdownInline> inlines,
        IReadOnlyDictionary<int, string> inlineMath)
    {
        var result = new List<MarkdownInline>();
        foreach (var inline in inlines)
        {
            AddRestoredInline(result, inline, inlineMath);
        }

        return result;
    }

    private static void AddRestoredInline(
        List<MarkdownInline> result,
        MarkdownInline inline,
        IReadOnlyDictionary<int, string> inlineMath)
    {
        switch (inline)
        {
            case MarkdownTextInline text:
                AddRestoredTextInline(result, text.Text, inlineMath);
                return;

            case MarkdownStrongInline strong:
                result.Add(strong with { Inlines = RestoreInlineMath(strong.Inlines, inlineMath) });
                return;

            case MarkdownEmphasisInline emphasis:
                result.Add(emphasis with { Inlines = RestoreInlineMath(emphasis.Inlines, inlineMath) });
                return;

            case MarkdownLinkInline link:
                result.Add(link with { Inlines = RestoreInlineMath(link.Inlines, inlineMath) });
                return;

            default:
                result.Add(inline);
                return;
        }
    }

    private static void AddRestoredTextInline(
        List<MarkdownInline> result,
        string text,
        IReadOnlyDictionary<int, string> inlineMath)
    {
        var cursor = 0;
        foreach (Match match in InlineMathTokenPattern.Matches(text))
        {
            if (match.Index > cursor)
            {
                result.Add(new MarkdownTextInline(text[cursor..match.Index]));
            }

            var index = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (inlineMath.TryGetValue(index, out var tex))
            {
                result.Add(new MarkdownMathInline(tex));
            }
            else
            {
                result.Add(new MarkdownTextInline(match.Value));
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            result.Add(new MarkdownTextInline(text[cursor..]));
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SubscriptSuperscriptCommandPattern = new(
        @"(_|\^)(\\[a-zA-Z]+)(?!\s*\{)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    // CSharpMath 0.5.1's tokenizer (Structures/Dictionary.cs SplitCommand) glues a
    // trailing '=' or "'" onto a control word, so clean "\omega=0" is looked up as
    // the command "\omega=" and rejected ("Invalid command \omega="). The defect
    // hits ANY "\command=" / "\command'" (runtime-confirmed: \omega=, \alpha=,
    // \varepsilon= all fail; "\omega =0" succeeds). Inserting a space after the
    // control word makes it tokenize alone; spaces after a control word are
    // TeX-insignificant. The "'" case also catches primes that the ^{\prime}
    // normalization above turns into "\command'". (We deliberately leave '*'
    // alone — separating it could break a legitimately-registered starred command.)
    private static readonly System.Text.RegularExpressions.Regex ControlWordGluedOperatorPattern = new(
        @"(\\[a-zA-Z]+)(?=['=])",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string NormalizeTexForRenderer(string tex)
    {
        ArgumentNullException.ThrowIfNull(tex);

        var normalized = tex
            .Replace(@"\tfrac", @"\frac", StringComparison.Ordinal)
            .Replace(@"\dfrac", @"\frac", StringComparison.Ordinal)
            .Replace(@"^{\prime}", "'", StringComparison.Ordinal)
            .Replace(@"^\prime", "'", StringComparison.Ordinal);

        // Wrap `_\command` / `^\command` into `_{\command}` / `^{\command}`
        // because CSharpMath rejects bare command tokens as subscript or
        // superscript content (it expects a single atom). The negative
        // lookahead `(?!\s*\{)` skips commands that already take an
        // explicit argument like `_\sqrt{x}` to avoid producing
        // `_{\sqrt}{x}` which would change the meaning.
        normalized = SubscriptSuperscriptCommandPattern.Replace(normalized, "$1{$2}");

        var stripped = StripUnsupportedFormattingCommands(StripUnsupportedBraceAnnotations(normalized));
        return ControlWordGluedOperatorPattern.Replace(stripped, "$1 ");
    }

    private static string StripUnsupportedFormattingCommands(string tex)
    {
        var result = new StringBuilder(tex.Length);
        var index = 0;

        while (index < tex.Length)
        {
            if (TryReadSingleArgumentFormattingCommand(tex, index, @"\boldsymbol", out var body, out var nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\boxed", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathrel", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathord", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathbin", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathop", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathpunct", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathopen", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathclose", out body, out nextIndex) ||
                TryReadSingleArgumentFormattingCommand(tex, index, @"\mathinner", out body, out nextIndex))
            {
                result.Append(StripUnsupportedFormattingCommands(body));
                index = nextIndex;
                continue;
            }

            result.Append(tex[index]);
            index++;
        }

        return result.ToString();
    }

    private static bool TryReadSingleArgumentFormattingCommand(
        string tex,
        int startIndex,
        string command,
        out string body,
        out int nextIndex)
    {
        body = string.Empty;
        nextIndex = startIndex;

        if (!tex.AsSpan(startIndex).StartsWith(command, StringComparison.Ordinal))
        {
            return false;
        }

        var cursor = startIndex + command.Length;
        if (cursor < tex.Length && char.IsLetter(tex[cursor]))
        {
            return false;
        }

        cursor = SkipWhitespace(tex, cursor);
        if (cursor >= tex.Length)
        {
            nextIndex = cursor;
            return true;
        }

        if (tex[cursor] == '{')
        {
            if (!TryReadBalancedGroup(tex, cursor, out body, out nextIndex))
            {
                return false;
            }

            return true;
        }

        if (tex[cursor] == '\\')
        {
            var commandEnd = cursor + 1;
            while (commandEnd < tex.Length && char.IsLetter(tex[commandEnd]))
            {
                commandEnd++;
            }

            body = tex[cursor..commandEnd];
            nextIndex = commandEnd;
            return true;
        }

        body = tex[cursor].ToString();
        nextIndex = cursor + 1;
        return true;
    }

    private static string StripUnsupportedBraceAnnotations(string tex)
    {
        var result = new StringBuilder(tex.Length);
        var index = 0;

        while (index < tex.Length)
        {
            if (TryReadBraceAnnotation(tex, index, @"\underbrace", out var body, out var nextIndex) ||
                TryReadBraceAnnotation(tex, index, @"\overbrace", out body, out nextIndex))
            {
                result.Append(StripUnsupportedBraceAnnotations(body));
                index = nextIndex;
                continue;
            }

            result.Append(tex[index]);
            index++;
        }

        return result.ToString();
    }

    private static bool TryReadBraceAnnotation(
        string tex,
        int startIndex,
        string command,
        out string body,
        out int nextIndex)
    {
        body = string.Empty;
        nextIndex = startIndex;

        if (!tex.AsSpan(startIndex).StartsWith(command, StringComparison.Ordinal))
        {
            return false;
        }

        var cursor = startIndex + command.Length;
        if (cursor < tex.Length && char.IsLetter(tex[cursor]))
        {
            return false;
        }

        cursor = SkipWhitespace(tex, cursor);
        if (cursor >= tex.Length || tex[cursor] != '{')
        {
            return false;
        }

        if (!TryReadBalancedGroup(tex, cursor, out body, out cursor))
        {
            return false;
        }

        nextIndex = ConsumeOptionalBraceAnnotationLabel(tex, cursor);
        return true;
    }

    private static int ConsumeOptionalBraceAnnotationLabel(string tex, int index)
    {
        var cursor = SkipWhitespace(tex, index);
        if (cursor >= tex.Length || (tex[cursor] != '_' && tex[cursor] != '^'))
        {
            return index;
        }

        cursor = SkipWhitespace(tex, cursor + 1);
        if (cursor >= tex.Length)
        {
            return cursor;
        }

        if (tex[cursor] == '{' && TryReadBalancedGroup(tex, cursor, out _, out var afterGroup))
        {
            return afterGroup;
        }

        return cursor + 1;
    }

    private static bool TryReadBalancedGroup(string tex, int openBraceIndex, out string body, out int nextIndex)
    {
        body = string.Empty;
        nextIndex = openBraceIndex;

        if (openBraceIndex >= tex.Length || tex[openBraceIndex] != '{')
        {
            return false;
        }

        var depth = 0;
        for (var index = openBraceIndex; index < tex.Length; index++)
        {
            var ch = tex[index];
            if (ch == '\\')
            {
                index++;
                continue;
            }

            if (ch == '{')
            {
                depth++;
                continue;
            }

            if (ch != '}')
            {
                continue;
            }

            depth--;
            if (depth == 0)
            {
                body = tex[(openBraceIndex + 1)..index];
                nextIndex = index + 1;
                return true;
            }
        }

        return false;
    }

    private static int SkipWhitespace(string tex, int index)
    {
        while (index < tex.Length && char.IsWhiteSpace(tex[index]))
        {
            index++;
        }

        return index;
    }

    private static IEnumerable<MarkdownSegment> SplitDisplayMath(string markdown)
    {
        var text = new StringBuilder();
        var math = new StringBuilder();
        var inMath = false;
        var inFence = false;
        var fenceMarker = string.Empty;
        int? textStartLine = null;
        var mathStartLine = 0;
        var currentLine = 0;

        foreach (var line in ReadLinesWithEndings(markdown))
        {
            var lineNumber = currentLine++;
            var trimmed = line.Trim();

            if (!inMath && TryToggleFence(trimmed, ref inFence, ref fenceMarker))
            {
                textStartLine ??= lineNumber;
                text.Append(line);
                continue;
            }

            if (!inFence && trimmed == "$$")
            {
                if (inMath)
                {
                    yield return new MarkdownSegment(
                        math.ToString().Trim(),
                        IsMath: true,
                        mathStartLine,
                        lineNumber);
                    math.Clear();
                    inMath = false;
                }
                else
                {
                    if (text.Length > 0 && textStartLine is { } startLine)
                    {
                        yield return new MarkdownSegment(
                            text.ToString(),
                            IsMath: false,
                            startLine,
                            System.Math.Max(startLine, lineNumber - 1));
                        text.Clear();
                        textStartLine = null;
                    }
                    inMath = true;
                    mathStartLine = lineNumber;
                }
                continue;
            }

            if (!inFence && TryReadSingleLineDisplayMath(trimmed, out var singleLineMath))
            {
                if (text.Length > 0 && textStartLine is { } startLine)
                {
                    yield return new MarkdownSegment(
                        text.ToString(),
                        IsMath: false,
                        startLine,
                        System.Math.Max(startLine, lineNumber - 1));
                    text.Clear();
                    textStartLine = null;
                }
                yield return new MarkdownSegment(singleLineMath, IsMath: true, lineNumber, lineNumber);
                continue;
            }

            if (!inFence && TryReadStandaloneInlineMath(trimmed, out var standaloneInlineMath))
            {
                if (text.Length > 0 && textStartLine is { } startLine)
                {
                    yield return new MarkdownSegment(
                        text.ToString(),
                        IsMath: false,
                        startLine,
                        System.Math.Max(startLine, lineNumber - 1));
                    text.Clear();
                    textStartLine = null;
                }
                yield return new MarkdownSegment(standaloneInlineMath, IsMath: true, lineNumber, lineNumber);
                continue;
            }

            if (inMath)
            {
                math.Append(line);
            }
            else
            {
                textStartLine ??= lineNumber;
                text.Append(line);
            }
        }

        if (inMath)
        {
            textStartLine ??= mathStartLine;
            text.AppendLine("$$");
            text.Append(math);
        }

        if (text.Length > 0 && textStartLine is { } finalStartLine)
        {
            yield return new MarkdownSegment(
                text.ToString(),
                IsMath: false,
                finalStartLine,
                System.Math.Max(finalStartLine, currentLine - 1));
        }
    }

    private static bool TryToggleFence(string trimmed, ref bool inFence, ref string fenceMarker)
    {
        if (trimmed.Length < 3)
        {
            return false;
        }

        var markerChar = trimmed[0];
        if (markerChar is not ('`' or '~'))
        {
            return false;
        }

        var markerLength = 0;
        while (markerLength < trimmed.Length && trimmed[markerLength] == markerChar)
        {
            markerLength++;
        }

        if (markerLength < 3)
        {
            return false;
        }

        var marker = new string(markerChar, markerLength);
        if (!inFence)
        {
            inFence = true;
            fenceMarker = marker;
            return true;
        }

        if (!trimmed.StartsWith(fenceMarker, StringComparison.Ordinal))
        {
            return false;
        }

        inFence = false;
        fenceMarker = string.Empty;
        return true;
    }

    /// <summary>
    /// Tracks, line by line, whether the scan is inside a CommonMark INDENTED code
    /// block, so <see cref="ProtectInlineMath"/> can copy such a line verbatim
    /// exactly as it already copies a FENCED one.
    ///
    /// <para>Why the boundary has to hold at the TOKENIZER and cannot be repaired
    /// afterwards: a '$…$' span tokenized on an indented line becomes
    /// '@@APPLICATE_MATH_n@@', Markdig then parses that line as a code block, and a
    /// code block's content is not an inline — so <c>RestoreInlineMath</c>, which
    /// walks inline containers only, never reaches it and the raw placeholder ships
    /// to the reader. That destroys the line outright: '$ mkdir build $ cd build'
    /// is unrecoverable from '@@APPLICATE_MATH_0@@ cd build', and copying the block
    /// yields the token. Teaching the restorer to walk code blocks would only hide
    /// a tokenizer scanning where it must not; the token must never be MINTED
    /// there.</para>
    ///
    /// <para>The predicate is deliberately a STRICT SUBSET of what CommonMark calls
    /// indented code, because the two error directions are not symmetric. Skipping
    /// FEWER lines than the spec leaves the leak on the lines not covered — the
    /// defect stays exactly as visible as it is today, and no further. Skipping
    /// MORE lines eats real mathematics: a four-space-indented continuation
    /// paragraph inside a list item is ordinary prose, and the formula corpus is
    /// full of it (a bullet list, a blank line, then
    /// '    $M_{\Gamma,p}[m,n]=\int_{\Gamma_{p}}…$ **(11)**'). Losing those is far
    /// worse than leaving a leak, so every line this cannot prove is code stays
    /// TOKENIZED.</para>
    ///
    /// <para>Handled, per CommonMark 0.31.2 "Indented code blocks" and "Tabs":
    /// four or more COLUMNS of indentation, with a tab advancing to the next
    /// 4-column tab stop rather than counting as one character; entry only after a
    /// blank line or at the very start of the scanned text, because "an indented
    /// code block cannot interrupt a paragraph, so there must be a blank line
    /// between a paragraph and a following indented code block" — which is also
    /// what keeps a lazy continuation line safe, since a lazy line by definition
    /// has no blank line before it; exit on the first non-blank line with fewer
    /// than four columns, because "any non-blank line with fewer than four spaces
    /// of indentation ends the code block immediately"; blank lines held inside an
    /// already-open block, since they carry nothing to tokenize either way.</para>
    ///
    /// <para>NOT handled, on purpose: indentation inside an open list item or block
    /// quote. The spec settles that ambiguity against reading it as code — "if
    /// there is any ambiguity between an interpretation of indentation as a code
    /// block and as indicating that material belongs to a list item, the list item
    /// interpretation takes precedence" — and honouring it exactly would mean
    /// re-deriving every open container's content column here, i.e. re-implementing
    /// CommonMark's container parser inside a pre-tokenizer. Instead a container
    /// marker latches this OFF until an unindented, non-marker line following a
    /// blank line proves the container closed (after a blank line, a column-0 line
    /// can be neither list content nor a lazy continuation, so the list is over).
    /// Cost: a genuine indented code block nested in a list still leaks. Benefit:
    /// list mathematics can never be swallowed.</para>
    ///
    /// <para>Also not handled: lines consumed by the fence branch in
    /// <see cref="ProtectInlineMath"/> are never offered here, so "the previous
    /// line" can be stale across a fenced block. That staleness only ever errs
    /// toward tokenizing — an indented line after a CLOSED fence is genuinely
    /// indented code (a fenced block is not a paragraph, so there is nothing to
    /// interrupt), and an unclosed fence swallows the rest of the text anyway.</para>
    ///
    /// <para>The scope is one SPLIT SEGMENT and not the whole document, which is
    /// correct rather than a limitation: <see cref="Render"/> hands each segment to
    /// Markdig on its own, so the block structure this has to predict is the block
    /// structure of the segment Markdig will actually see.</para>
    /// </summary>
    private struct IndentedCodeTracker
    {
        private const int CodeIndentColumns = 4;
        private const int TabStopColumns = 4;

        private bool _inCodeBlock;
        private bool _previousLineWasBlank;
        private bool _sawAnyLine;
        private bool _containerOpen;

        internal bool IsInsideCodeBlock(string line)
        {
            if (IsBlank(line))
            {
                _previousLineWasBlank = true;
                _sawAnyLine = true;
                return _inCodeBlock;
            }

            var indentColumns = MeasureIndentColumns(line);

            if (_inCodeBlock && indentColumns < CodeIndentColumns)
            {
                _inCodeBlock = false;
            }

            if (!_inCodeBlock)
            {
                var opensListItem = OpensListItem(line);

                if (_containerOpen && _previousLineWasBlank && indentColumns == 0 && !opensListItem)
                {
                    _containerOpen = false;
                }

                if (opensListItem || OpensBlockQuote(line))
                {
                    _containerOpen = true;
                }
                else if (indentColumns >= CodeIndentColumns
                    && !_containerOpen
                    && (_previousLineWasBlank || !_sawAnyLine))
                {
                    _inCodeBlock = true;
                }
            }

            _previousLineWasBlank = false;
            _sawAnyLine = true;
            return _inCodeBlock;
        }

        private static bool IsBlank(string line)
        {
            foreach (var character in line)
            {
                if (character is not (' ' or '\t' or '\r' or '\n'))
                {
                    return false;
                }
            }

            return true;
        }

        private static int MeasureIndentColumns(string line)
        {
            var columns = 0;
            foreach (var character in line)
            {
                if (character == ' ')
                {
                    columns++;
                }
                else if (character == '\t')
                {
                    columns += TabStopColumns - (columns % TabStopColumns);
                }
                else
                {
                    break;
                }

                if (columns >= CodeIndentColumns)
                {
                    break;
                }
            }

            return columns;
        }

        private static bool OpensBlockQuote(string line)
        {
            var index = SkipIndent(line);
            return index < line.Length && line[index] == '>';
        }

        /// <summary>
        /// True when the line could open a list item. Over-answering true is the
        /// safe direction — it only latches the tracker off, which leaves a line
        /// tokenized — so this checks the marker shape at ANY indentation and does
        /// not try to tell a bullet from a thematic break ('- - -') or from a
        /// marker nested deeper than any list actually open.
        /// </summary>
        private static bool OpensListItem(string line)
        {
            var index = SkipIndent(line);
            if (index >= line.Length)
            {
                return false;
            }

            if (line[index] is '-' or '+' or '*')
            {
                return IsMarkerFollower(line, index + 1);
            }

            var digits = 0;
            while (index + digits < line.Length && char.IsAsciiDigit(line[index + digits]))
            {
                digits++;
            }

            if (digits is 0 or > 9)
            {
                return false;
            }

            var delimiter = index + digits;
            return delimiter < line.Length
                && line[delimiter] is '.' or ')'
                && IsMarkerFollower(line, delimiter + 1);
        }

        private static bool IsMarkerFollower(string line, int index)
            => index >= line.Length || line[index] is ' ' or '\t' or '\r' or '\n';

        private static int SkipIndent(string line)
        {
            var index = 0;
            while (index < line.Length && line[index] is ' ' or '\t')
            {
                index++;
            }

            return index;
        }
    }

    private static bool TryReadSingleLineDisplayMath(string trimmed, out string tex)
    {
        tex = string.Empty;
        if (trimmed.Length <= 4 || !trimmed.StartsWith("$$", StringComparison.Ordinal) || !trimmed.EndsWith("$$", StringComparison.Ordinal))
        {
            return false;
        }

        tex = trimmed[2..^2].Trim();
        return tex.Length > 0;
    }

    private static bool TryReadStandaloneInlineMath(string trimmed, out string tex)
    {
        tex = string.Empty;
        if (trimmed.Length <= 2
            || !trimmed.StartsWith('$')
            || !trimmed.EndsWith('$')
            || trimmed.StartsWith("$$", StringComparison.Ordinal)
            || trimmed.EndsWith("$$", StringComparison.Ordinal)
            || IsEscaped(trimmed, trimmed.Length - 1))
        {
            return false;
        }

        tex = trimmed[1..^1].Trim();
        if (ContainsUnescapedDollar(tex))
        {
            tex = string.Empty;
            return false;
        }

        return tex.Length > 0;
    }

    private static bool ContainsUnescapedDollar(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '$' && !IsEscaped(text, index))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEscaped(string text, int index)
    {
        var slashCount = 0;
        for (var cursor = index - 1; cursor >= 0 && text[cursor] == '\\'; cursor--)
        {
            slashCount++;
        }

        return slashCount % 2 == 1;
    }

    private static IEnumerable<string> ReadLinesWithEndings(string text)
    {
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            yield return text[start..(index + 1)];
            start = index + 1;
        }

        if (start < text.Length)
        {
            yield return text[start..];
        }
    }

    private readonly record struct MarkdownSegment(string Text, bool IsMath, int StartLine, int EndLine);
}
