using System;
using System.Collections.Generic;
using System.Text;

namespace MarkMello.Domain.Diagnostics;

/// <summary>
/// Kind of math-rendering defect found in a markdown document.
/// </summary>
public enum MarkdownMathDefectKind
{
    /// <summary>
    /// An inline <c>$…$</c> math span opens on one source line but is closed on
    /// a later line (the author hard-wrapped a long formula across a newline).
    /// The renderer protects inline math PER LINE, so a span that does not close
    /// on its own line is dropped and the document renders with raw <c>$</c> and
    /// mangled text. Repaired by joining the wrapped lines back into one.
    /// </summary>
    WrappedInlineMath,

    /// <summary>
    /// A display formula written with LaTeX <c>\[ … \]</c> delimiters (the format
    /// ChatGPT emits) instead of the <c>$$ … $$</c> the renderer understands. The
    /// renderer's display-math splitter only recognizes <c>$$</c>, so a
    /// <c>\[ … \]</c> block falls through to plain text and renders as literal
    /// <c>\nabla \times …</c> source. Repaired by converting the <c>\[</c> / <c>\]</c>
    /// delimiter lines to <c>$$</c> (the formula body is unchanged). Inline
    /// <c>\( … \)</c> is NOT a defect — the renderer already accepts it.
    /// </summary>
    LatexDisplayMath,
}

/// <summary>One detected (and, when repairable, repaired) math defect.</summary>
/// <param name="Kind">The defect class.</param>
/// <param name="LineNumber">1-based source line where the unclosed span starts.</param>
/// <param name="JoinedLineCount">Lines folded together to repair it (1 = none).</param>
/// <param name="Repaired">True when the analyzer produced a fix for this defect.</param>
/// <param name="Preview">Short preview of the formula (repaired when fixed), for the UI.</param>
public sealed record MarkdownMathDefect(
    MarkdownMathDefectKind Kind,
    int LineNumber,
    int JoinedLineCount,
    bool Repaired,
    string Preview);

/// <summary>Result of <see cref="MarkdownMathHealthAnalyzer.Analyze"/>.</summary>
public sealed record MarkdownMathHealthResult(
    IReadOnlyList<MarkdownMathDefect> Defects,
    string RepairedText,
    int RepairableDefectCount,
    int UnrepairableDefectCount)
{
    /// <summary>True when at least one defect was repaired in <see cref="RepairedText"/>.</summary>
    public bool HasRepairableDefects => RepairableDefectCount > 0;

    /// <summary>True when any defect (repaired or not) was found.</summary>
    public bool HasDefects => Defects.Count > 0;

    public static MarkdownMathHealthResult Clean(string text)
        => new(Array.Empty<MarkdownMathDefect>(), text, 0, 0);
}

/// <summary>
/// Detects — and repairs — markdown whose math will not render in MarkMello.
/// Two defect classes are handled:
/// <list type="bullet">
/// <item><see cref="MarkdownMathDefectKind.LatexDisplayMath"/> — a display block
/// written with LaTeX <c>\[ … \]</c> delimiters (the ChatGPT format) the renderer
/// does not recognize; converted to <c>$$ … $$</c>.</item>
/// <item><see cref="MarkdownMathDefectKind.WrappedInlineMath"/> — an inline
/// <c>$…$</c> span hard-wrapped across a source-line break; the wrapped lines are
/// joined back into one.</item>
/// </list>
/// The <c>\[ … \]</c> conversion runs first, then the wrapped-inline scan runs on
/// the converted text; both passes keep line counts (and therefore 1-based line
/// numbers) identical, so reported defect lines stay consistent. Inline
/// <c>\( … \)</c> is intentionally left untouched — the renderer already accepts it.
///
/// <para>The wrapped-inline pass MIRRORS the host renderer's per-line inline-math
/// protection
/// (<c>ApplicateMarkdownDocumentRenderer.ProtectInlineMath</c>): fenced code
/// blocks and inline code spans are skipped, <c>\$</c> is a literal dollar, a
/// line that is exactly <c>$$</c> toggles a (multi-line) display-math region,
/// and a whole-line <c>$$…$$</c> is display. Outside those, a single <c>$</c>
/// toggles an inline span; if a span is still open at end of line, the formula
/// was wrapped and the renderer drops it.</para>
///
/// <para>BOTH passes skip INDENTED code blocks as well as fenced ones, through
/// the shared <see cref="MarkdownIndentedCodeTracker"/> — the same predicate the
/// renderer's tokenizer uses, not a second copy of it. A <c>$</c> inside an
/// indented block is a shell prompt or a price, not a formula: measured,
/// <c>    $ echo one</c> above <c>    $ echo two</c> was reported as ONE unclosed
/// span and "repaired" into <c>    $ echo one $ echo two</c>, merging two shell
/// commands into one line, and <c>    \[ x \]</c> was rewritten to
/// <c>    $$ x $$</c>. The tracker is deliberately a strict subset of
/// CommonMark's rule, so mathematics indented inside a list item is still
/// seen.</para>
///
/// <para>The REPAIR adds one boundary the renderer has no need for: a markdown
/// table row is exactly one source line, so it is never folded and never reported
/// as a wrapped span. An odd <c>$</c> count on a price row is currency, not an
/// unclosed formula, and folding it would destroy the table. This is a repair-policy
/// rule only — it does not change the per-line span scan, so the mirror with the
/// renderer is unaffected.</para>
///
/// <para>The repair joins the wrapped lines back into one (whitespace inside
/// <c>$…$</c> is insignificant to LaTeX/KaTeX, so the math is unchanged). Source
/// line endings (CRLF/LF, possibly mixed) are preserved: only the newline INSIDE
/// the wrapped span is removed. The analyzer is pure and operates on a string;
/// the host owns file I/O and encoding.</para>
/// </summary>
public static class MarkdownMathHealthAnalyzer
{
    public static MarkdownMathHealthResult Analyze(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return MarkdownMathHealthResult.Clean(text ?? string.Empty);
        }

        // Pass 1: convert LaTeX \[ … \] display blocks to $$ … $$.
        var display = ConvertLatexDisplayMath(text);
        // Pass 2: join hard-wrapped inline $…$ spans on the converted text.
        var inline = ScanWrappedInlineMath(display.RepairedText);

        if (display.Defects.Count == 0)
        {
            return inline; // nothing converted — return the inline scan as-is.
        }

        // Both passes preserve line count, so their 1-based line numbers refer to
        // the same lines; merge and order by line for a stable UI listing.
        var merged = new List<MarkdownMathDefect>(display.Defects.Count + inline.Defects.Count);
        merged.AddRange(display.Defects);
        merged.AddRange(inline.Defects);
        merged.Sort((a, b) => a.LineNumber.CompareTo(b.LineNumber));

        return new MarkdownMathHealthResult(
            merged,
            inline.RepairedText,
            display.RepairableDefectCount + inline.RepairableDefectCount,
            display.UnrepairableDefectCount + inline.UnrepairableDefectCount);
    }

    /// <summary>
    /// Pass 1 — convert LaTeX <c>\[ … \]</c> display blocks (ChatGPT format) to the
    /// <c>$$ … $$</c> the renderer understands. Only the delimiter lines change; the
    /// formula body is copied verbatim. Fenced code and existing <c>$$ … $$</c>
    /// display regions are skipped. Inline <c>\( … \)</c> is left untouched (the
    /// renderer accepts it). Line count is preserved.
    /// </summary>
    private static MarkdownMathHealthResult ConvertLatexDisplayMath(string text)
    {
        var lines = new List<string>(text.Split('\n'));

        // The OTHER kind of code block. A fenced one is copied verbatim below; an
        // INDENTED one has to be for the same reason — measured, '    \[ x \]'
        // inside an indented block was rewritten to '    $$ x $$', silently
        // editing code the reader is meant to copy and run.
        var isIndentedCode = MarkIndentedCode(lines);

        var output = new List<string>(lines.Count);
        var defects = new List<MarkdownMathDefect>();
        var repairable = 0;
        var unrepairable = 0;

        var inFence = false;
        var fenceMarker = string.Empty;
        var inDisplay = false;

        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // Fenced code block: copy verbatim, never convert.
            if (!inDisplay && TryToggleFence(trimmed, ref inFence, ref fenceMarker))
            {
                output.Add(line);
                i++;
                continue;
            }
            if (inFence)
            {
                output.Add(line);
                i++;
                continue;
            }

            // Existing $$ … $$ display region: copy verbatim.
            if (trimmed == "$$")
            {
                inDisplay = !inDisplay;
                output.Add(line);
                i++;
                continue;
            }
            if (inDisplay)
            {
                output.Add(line);
                i++;
                continue;
            }

            // Indented code block: copy verbatim, never convert. Same family of
            // skips as the fence and display branches above.
            if (isIndentedCode[i])
            {
                output.Add(line);
                i++;
                continue;
            }

            // Single-line \[ … \] → $$ … $$.
            if (IsSingleLineLatexDisplay(trimmed))
            {
                output.Add(ConvertLatexDelimiters(line));
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.LatexDisplayMath,
                    i + 1,
                    1,
                    Repaired: true,
                    Preview: Preview(trimmed[2..^2])));
                repairable++;
                i++;
                continue;
            }

            // Multi-line \[ open: find its matching \] close, convert both
            // delimiter lines, copy the body verbatim.
            if (trimmed == @"\[")
            {
                var close = FindLatexDisplayClose(lines, i + 1);
                if (close is { } j)
                {
                    output.Add(line.Replace(@"\[", "$$", StringComparison.Ordinal));
                    for (var k = i + 1; k < j; k++)
                    {
                        output.Add(lines[k]);
                    }
                    output.Add(lines[j].Replace(@"\]", "$$", StringComparison.Ordinal));

                    var body = new StringBuilder();
                    for (var k = i + 1; k < j; k++)
                    {
                        if (body.Length > 0)
                        {
                            body.Append(' ');
                        }
                        body.Append(lines[k].Trim());
                    }

                    defects.Add(new MarkdownMathDefect(
                        MarkdownMathDefectKind.LatexDisplayMath,
                        i + 1,
                        j - i + 1,
                        Repaired: true,
                        Preview: Preview(body.ToString())));
                    repairable++;
                    i = j + 1;
                    continue;
                }

                // \[ with no matching \] before a boundary — report, do not guess.
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.LatexDisplayMath,
                    i + 1,
                    1,
                    Repaired: false,
                    Preview: Preview(trimmed)));
                unrepairable++;
                output.Add(line);
                i++;
                continue;
            }

            output.Add(line);
            i++;
        }

        return new MarkdownMathHealthResult(
            defects,
            string.Join("\n", output),
            repairable,
            unrepairable);
    }

    /// <summary>
    /// A whole line that is exactly <c>\[ … \]</c> (delimiters on the same line with
    /// a non-empty body), distinct from the bare <c>\[</c> that opens a multi-line
    /// block.
    /// </summary>
    private static bool IsSingleLineLatexDisplay(string trimmed)
        => trimmed.Length > 4
            && trimmed.StartsWith(@"\[", StringComparison.Ordinal)
            && trimmed.EndsWith(@"\]", StringComparison.Ordinal);

    /// <summary>Replace the <c>\[</c> and <c>\]</c> on a single line with <c>$$</c>.</summary>
    private static string ConvertLatexDelimiters(string line)
        => line
            .Replace(@"\[", "$$", StringComparison.Ordinal)
            .Replace(@"\]", "$$", StringComparison.Ordinal);

    /// <summary>
    /// Index of the line that closes a <c>\[</c> display block (a line that is
    /// exactly <c>\]</c>), starting at <paramref name="start"/>. Returns
    /// <c>null</c> if a boundary (a new <c>\[</c>, a <c>$$</c>, a fence marker, a
    /// blank line, or end of input) is reached first — a <c>\[ … \]</c> block never
    /// spans those, so an unterminated open is reported rather than guessed.
    /// </summary>
    private static int? FindLatexDisplayClose(List<string> lines, int start)
    {
        for (var j = start; j < lines.Count; j++)
        {
            var trimmed = lines[j].Trim();
            if (trimmed == @"\]")
            {
                return j;
            }
            if (trimmed.Length == 0
                || trimmed == @"\["
                || trimmed == "$$"
                || IsFenceMarkerLine(trimmed))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Pass 2 — join hard-wrapped inline <c>$…$</c> spans. Mirrors the host
    /// renderer's per-line inline-math protection (see the type remarks).
    /// </summary>
    private static MarkdownMathHealthResult ScanWrappedInlineMath(string text)
    {
        // Split on '\n' but KEEP each line's trailing '\r' (CRLF lines), so a
        // join with '\n' reconstructs the original byte-for-byte and only the
        // removed wrap-newline changes. New joined lines carry the trailing line's
        // ending.
        var lines = new List<string>(text.Split('\n'));

        // A markdown TABLE ROW is, by the format's own rules, exactly ONE source
        // line: the next line always starts a new row and is never a continuation
        // of the previous one. The wrap-join below — whose whole premise is "this
        // inline span continues on the next line" — therefore must never fold a
        // table row, whatever the '$' count on it says. This is a rule, not a
        // heuristic: currency in a price table ("Plus $20; Pro $100/$200") puts an
        // ODD number of '$' on a row, which the per-line span scan necessarily
        // reads as "still open", and without this boundary the join swallows the
        // following rows and silently destroys the table.
        var isTableRow = MarkTableRows(lines);

        // The OTHER kind of code block. A fenced one is copied verbatim below; an
        // INDENTED one has to be for the same reason — measured, '    $ echo one'
        // followed by '    $ echo two' was read as ONE unclosed formula and
        // "repaired" into '    $ echo one $ echo two', merging two shell commands
        // into a single line the reader would then copy and run.
        var isIndentedCode = MarkIndentedCode(lines);

        var output = new List<string>(lines.Count);
        var defects = new List<MarkdownMathDefect>();
        var repairable = 0;
        var unrepairable = 0;

        var inFence = false;
        var fenceMarker = string.Empty;
        var inDisplay = false;

        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // Fenced code block: copy verbatim, never scan for math.
            if (!inDisplay && TryToggleFence(trimmed, ref inFence, ref fenceMarker))
            {
                output.Add(line);
                i++;
                continue;
            }
            if (inFence)
            {
                output.Add(line);
                i++;
                continue;
            }

            // A line that is exactly "$$" toggles a multi-line display region.
            if (trimmed == "$$")
            {
                inDisplay = !inDisplay;
                output.Add(line);
                i++;
                continue;
            }
            if (inDisplay)
            {
                output.Add(line);
                i++;
                continue;
            }

            // Whole-line display math "$$ … $$" — not inline, skip the scan.
            if (IsWholeLineDisplayMath(trimmed))
            {
                output.Add(line);
                i++;
                continue;
            }

            // Table row — one line by definition, so it can never be a hard-wrapped
            // span. Belongs to the same family of skips as the fence and display
            // toggles above: the line is copied verbatim and never reported, because
            // an odd '$' count here is currency, not an unclosed formula.
            if (isTableRow[i])
            {
                output.Add(line);
                i++;
                continue;
            }

            // Indented code — the fenced block's twin, skipped for the same
            // reason: a '$' here opens a shell prompt or a price, never a span
            // that continues on the next line.
            if (isIndentedCode[i])
            {
                output.Add(line);
                i++;
                continue;
            }

            if (!LineEndsWithOpenInlineMath(line))
            {
                output.Add(line);
                i++;
                continue;
            }

            // Wrapped inline math: fold following lines until the span closes.
            //
            // The fold is the SECOND way this pass consumes lines, so its BREAK
            // set must mirror the skip set above member for member: a construct
            // the loop already knows to leave alone is a construct the fold must
            // not swallow. A hole in that mirror is not theoretical — the
            // whole-line "$$ … $$" member was missing, and measured,
            // "Notation: $W =" folded the display formula below it into the
            // paragraph and the rendered document went from three blocks to one.
            //
            // Two members carry their own reason beyond the mirror:
            //
            // Rule G — a line carrying a LIST or BLOCK-QUOTE marker is not
            // treated as a continuation. The reasoning is that a hard-wrapped
            // inline span continues inside the same block, so a line that starts
            // a new one cannot be the rest of the previous line's inline content.
            // Without this the join below (which strips only WHITESPACE from the
            // next line, and a block marker is not whitespace) drags the marker
            // into the middle of the joined line: "- Basic $20" + "- Pro $30"
            // became "- Basic $20 - Pro $30", which the renderer then read as a
            // formula "20 - Pro" fabricated out of the second line's list marker,
            // and "> Text $E =" + "> mc^2$ more." closed the span around "= >"
            // — a different formula than the author wrote.
            //
            // The rule asks BOTH tracker predicates because "opens a block" is
            // two concepts there: OpensBlock covers the CONTAINER shapes (list
            // item, block quote), OpensLeafBlock the leaf ones (ATX heading,
            // setext underline, thematic break). Only the container half may
            // latch the tracker's own code detection, which is why they are
            // separate and why a caller that means "starts a new block" calls
            // both.
            //
            // STATE WHAT SHIPS, NOT WHAT THE REASONING WOULD JUSTIFY. The two
            // predicates answer on marker SHAPE, not on what the line turns out
            // to be in this position, so the rule still over-answers:
            //
            //   a marker at ANY indentation counts, and an ordered marker counts
            //     whatever its number, where CommonMark lets one interrupt a
            //     paragraph only when it is 1. So "Text $a +" / "2. b$ tail" and
            //     "Notation: $x_1" / "    - x_2$" are true continuations that are
            //     refused. Measured, and deliberate: the fold cannot tell "after
            //     a paragraph" from "after a list item" without container
            //     tracking, and the counter-shape "1. Basic $20" / "2. Pro $30"
            //     was DESTROYED before this rule existed. Unbounded indentation
            //     is load-bearing for the leaf half too — measured,
            //     "- item a +" / "    # h b tail" really does open a heading
            //     inside the list item.
            //
            //   a leading run of three or more "-", "_" or "*" followed by a
            //     space counts even when content follows, where Markdig parses
            //     "Text $a +" / "*** b$ here" as ONE paragraph. Refused anyway,
            //     on the same shape bias.
            //
            // A refused repair costs a convenience; the alternative costs the
            // user's file. The over-answers are filed and are not regressions of
            // anything but a repair that used to be offered.
            //
            // Still joined, measured: a line that only LOOKS like a marker and
            // is not one — "#tag b$ here" (no space after the hash) and
            // "####### seven b$ x" (seven hashes) both stay repairable, which is
            // what Markdig parses them as.
            //
            // The indented-code arm is inert under the shipped predicate (a block
            // can only open after a blank line, and the line being folded from is
            // not blank). It stays anyway: a break set with a hole in it is
            // exactly the defect above, and the fold must not depend on a distant
            // invariant of another type to stay correct.
            var startLine = i + 1; // 1-based
            var startIndex = i;
            var acc = line;
            var joined = 0;
            while (LineEndsWithOpenInlineMath(acc) && i + 1 < lines.Count)
            {
                var next = lines[i + 1];
                var nextTrimmed = next.Trim();
                if (nextTrimmed.Length == 0
                    || nextTrimmed == "$$"
                    || IsWholeLineDisplayMath(nextTrimmed)
                    || IsFenceMarkerLine(nextTrimmed)
                    || MarkdownIndentedCodeTracker.OpensBlock(next)
                    || MarkdownIndentedCodeTracker.OpensLeafBlock(next)
                    || isTableRow[i + 1]
                    || isIndentedCode[i + 1])
                {
                    break;
                }

                acc = acc.TrimEnd() + " " + next.TrimStart();
                i++;
                joined++;
            }

            if (!LineEndsWithOpenInlineMath(acc))
            {
                // The fold closed the span (a bare open line with joined == 0 is
                // still open, so reaching here means joined > 0) — a real repair.
                // Emit the joined line.
                repairable++;
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.WrappedInlineMath,
                    startLine,
                    joined + 1,
                    Repaired: true,
                    Preview: Preview(acc)));
                output.Add(acc);
            }
            else
            {
                // Still open after folding (or nothing to fold): a genuinely
                // missing delimiter the join cannot close. Report it exactly ONCE
                // as unrepairable and leave the source lines byte-identical (like
                // the unterminated \[ case). Counting it repairable (the old bug)
                // let the banner offer a "fix" that rewrote the file by collapsing
                // the lines WITHOUT closing the math, then — because the inflated
                // repairable count drops to 0 on the re-scan of the joined text —
                // hid the still-broken document. Emitting the ORIGINAL lines keeps
                // the repair confined to spans it can actually close.
                unrepairable++;
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.WrappedInlineMath,
                    startLine,
                    joined + 1,
                    Repaired: false,
                    Preview: Preview(acc)));
                for (var k = startIndex; k <= i; k++)
                {
                    output.Add(lines[k]);
                }
            }

            i++;
        }

        var repairedText = string.Join("\n", output);
        return new MarkdownMathHealthResult(defects, repairedText, repairable, unrepairable);
    }

    /// <summary>
    /// True for a whole-line display formula <c>$$ … $$</c> — both delimiters on
    /// the one line with a body between them — as opposed to the bare <c>$$</c>
    /// that toggles a multi-line display region (handled before this).
    ///
    /// <para>ONE OWNER for the two mechanisms in <see cref="ScanWrappedInlineMath"/>
    /// that consume lines. The main loop SKIPS such a line because it is display
    /// math and not an inline span; the fold must BREAK on it for exactly the
    /// same reason. While this was written inline in the loop only, the fold had
    /// no such member and ate the construct the loop knew to leave alone —
    /// measured, "Notation: $W =" folded the whole-line formula below it into the
    /// paragraph and the rendered document went from three blocks to one.</para>
    /// </summary>
    private static bool IsWholeLineDisplayMath(string trimmed)
        => trimmed.Length >= 4
            && trimmed.StartsWith("$$", StringComparison.Ordinal)
            && trimmed.EndsWith("$$", StringComparison.Ordinal);

    /// <summary>
    /// True when, scanning <paramref name="content"/> as one source line, an
    /// inline <c>$…$</c> span is still open at the end. Mirrors the renderer:
    /// skips inline code spans, treats <c>\$</c> as literal, and treats <c>$$</c>
    /// as a non-inline (display) delimiter rather than two toggles.
    /// </summary>
    private static bool LineEndsWithOpenInlineMath(string content)
    {
        var inMath = false;
        var i = 0;
        while (i < content.Length)
        {
            var c = content[i];

            if (c == '\\')
            {
                // Escape: skip the backslash and the escaped char (\$, \\, …).
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var end = FindCodeSpanEnd(content, i);
                if (end is null)
                {
                    // Unterminated inline code: the rest of the line is code, so
                    // no further math delimiters apply.
                    break;
                }

                i = end.Value;
                continue;
            }

            if (c == '$')
            {
                if (i + 1 < content.Length && content[i + 1] == '$')
                {
                    // "$$" is display, not an inline toggle — skip both.
                    i += 2;
                    continue;
                }

                inMath = !inMath;
                i++;
                continue;
            }

            i++;
        }

        return inMath;
    }

    /// <summary>
    /// Flags every line that belongs to a CommonMark INDENTED code block, so both
    /// passes can treat such a line the way they already treat a fenced one:
    /// copied verbatim, never converted and never folded.
    ///
    /// <para>The predicate itself is <see cref="MarkdownIndentedCodeTracker"/> —
    /// the one owner of this concept, shared with the renderer's inline-math
    /// tokenizer rather than written a second time here. Two copies of a
    /// code-boundary rule drift, and the drift stays invisible until it destroys
    /// a document.</para>
    ///
    /// <para>Computed as a forward pre-pass (like <see cref="MarkTableRows"/>)
    /// rather than inline, because the scan below walks lines out of step — the
    /// wrap-join swallows the lines it folds — and a tracker that misses a line
    /// silently mis-answers every line after it. Lines inside a fenced block are
    /// not offered to the tracker at all, exactly as the renderer does not offer
    /// them. That staleness errs toward NOT code — and in THIS caller, unlike in
    /// the renderer, not-code is the destructive direction: the line is scanned
    /// and the wrap-join may fold it. Measured, "Text." / fence / "    $ echo
    /// one" / "    $ echo two" is still repaired to "    $ echo one $ echo two".
    /// Filed as
    /// work-items/bugs/2026-08-20-health-analyzer-repair-merges-indented-code-lines.md;
    /// not fixed here.</para>
    /// </summary>
    private static bool[] MarkIndentedCode(List<string> lines)
    {
        var isIndentedCode = new bool[lines.Count];
        var tracker = new MarkdownIndentedCodeTracker();
        var inFence = false;
        var fenceMarker = string.Empty;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (TryToggleFence(trimmed, ref inFence, ref fenceMarker) || inFence)
            {
                continue;
            }

            isIndentedCode[i] = tracker.IsInsideCodeBlock(lines[i]);
        }

        return isIndentedCode;
    }

    /// <summary>
    /// Flags every line that belongs to a markdown table block, so the wrap-join
    /// pass can treat a table row as a hard boundary.
    ///
    /// <para>A table is anchored on its DELIMITER row (<c>| --- | ---: |</c>) —
    /// the one unforgeable signal in the format. The line above it is the header
    /// and the lines below are body rows until the block ends at a blank line or a
    /// fence marker. Anchoring on the delimiter (rather than on "the line contains
    /// a pipe") is what keeps this a rule instead of a guess: it also covers tables
    /// written without leading pipes, and it never misfires on a genuinely wrapped
    /// formula that happens to contain <c>|</c> (such a line is not inside a table
    /// block), so the repair the pass exists for keeps working.</para>
    ///
    /// <para>Fence tracking is reused from <see cref="TryToggleFence"/> so a
    /// delimiter-shaped line inside a code block never invents a table.</para>
    /// </summary>
    private static bool[] MarkTableRows(List<string> lines)
    {
        var isTableRow = new bool[lines.Count];
        var inFence = false;
        var fenceMarker = string.Empty;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (TryToggleFence(trimmed, ref inFence, ref fenceMarker) || inFence)
            {
                continue;
            }

            if (i == 0 || !IsTableDelimiterRow(trimmed))
            {
                continue;
            }

            // The delimiter row only forms a table when a header row precedes it.
            var header = lines[i - 1].Trim();
            if (header.Length == 0 || !header.Contains('|', StringComparison.Ordinal))
            {
                continue;
            }

            isTableRow[i - 1] = true;
            isTableRow[i] = true;
            for (var j = i + 1; j < lines.Count; j++)
            {
                var body = lines[j].Trim();
                if (body.Length == 0 || IsFenceMarkerLine(body))
                {
                    break;
                }

                isTableRow[j] = true;
            }
        }

        return isTableRow;
    }

    /// <summary>
    /// True for a markdown table delimiter row: pipe-separated cells whose only
    /// content is <c>-</c> runs with optional leading/trailing <c>:</c> alignment
    /// markers. At least one <c>|</c> is required, which is what distinguishes a
    /// single-column delimiter from a <c>---</c> thematic break or setext heading
    /// underline.
    /// </summary>
    private static bool IsTableDelimiterRow(string trimmed)
    {
        if (!trimmed.Contains('|', StringComparison.Ordinal))
        {
            return false;
        }

        var i = 0;
        if (trimmed[0] == '|')
        {
            i++;
        }

        var sawCell = false;
        while (i < trimmed.Length)
        {
            while (i < trimmed.Length && trimmed[i] is ' ' or '\t')
            {
                i++;
            }

            if (i < trimmed.Length && trimmed[i] == ':')
            {
                i++;
            }

            var dashes = 0;
            while (i < trimmed.Length && trimmed[i] == '-')
            {
                i++;
                dashes++;
            }

            if (dashes == 0)
            {
                return false;
            }

            if (i < trimmed.Length && trimmed[i] == ':')
            {
                i++;
            }

            while (i < trimmed.Length && trimmed[i] is ' ' or '\t')
            {
                i++;
            }

            sawCell = true;
            if (i == trimmed.Length)
            {
                break; // last cell, no trailing pipe
            }

            if (trimmed[i] != '|')
            {
                return false;
            }

            i++;
        }

        return sawCell;
    }

    // --- helpers still mirrored from ApplicateMarkdownDocumentRenderer, kept in
    // sync by hand. The indented-code predicate that used to be duplicated the
    // same way now has a single owner in this layer, MarkdownIndentedCodeTracker;
    // these three have not been promoted. ---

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

    private static bool IsFenceMarkerLine(string trimmed)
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

        return markerLength >= 3;
    }

    private static string Preview(string content)
    {
        var trimmed = content.Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..117] + "…";
    }
}
