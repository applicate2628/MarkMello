using System;
using System.Collections.Generic;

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
    /// mangled text. DETECTION ONLY — a defect of this kind never carries a
    /// <see cref="MarkdownDelimiterFix"/>, so this surface offers no edit for it.
    /// </summary>
    WrappedInlineMath,

    /// <summary>
    /// A display formula written with LaTeX <c>\[ … \]</c> delimiters (the format
    /// ChatGPT emits) instead of the <c>$$ … $$</c> the renderer understands. The
    /// renderer's display-math splitter only recognizes <c>$$</c>, so a
    /// <c>\[ … \]</c> block falls through to plain text and renders as literal
    /// <c>\nabla \times …</c> source. This is the ONE class that carries an
    /// applicable edit: one <see cref="MarkdownDelimiterFix"/> per delimiter line,
    /// substituting <c>$$</c> for <c>\[</c> / <c>\]</c> on that line alone (the
    /// formula body is never touched). Inline <c>\( … \)</c> is NOT a defect — the
    /// renderer already accepts it.
    /// </summary>
    LatexDisplayMath,
}

/// <summary>
/// ONE applicable edit: convert the LaTeX display-math delimiters on ONE source
/// line to <c>$$</c>.
///
/// <para>The type carries a line index and NOTHING ELSE — no replacement text, no
/// range, no length. That is the contract, not an economy. Over any set of these,
/// <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/>'s range is exactly
/// "the same lines, with <c>\[</c> and <c>\]</c> replaced by <c>$$</c> on the named
/// ones". A line join, a deletion, an insertion and arbitrary content are outside
/// that range and cannot be brought inside it by supplying more fixes, different
/// fixes, or a different order.</para>
///
/// <para>Minted only by <see cref="MarkdownMathHealthAnalyzer"/> (the constructor is
/// internal) and consumed only by
/// <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/>.</para>
///
/// <para>The internal constructor does NOT make a fix un-aimable, and this type does
/// not claim it does: a caller can synthesise a document that makes the analyzer mint
/// a legitimate fix at any index it likes. Aiming is refused by
/// <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/>, which admits only
/// fixes the SAME result minted. The constructor's job is narrower and still worth
/// having: no caller can invent a fix out of nothing, so every fix in existence
/// corresponds to a delimiter line in some document the analyzer actually read.</para>
///
/// <para>A record CLASS, deliberately not a <c>readonly record struct</c>: a struct
/// always has an implicit public parameterless constructor, so <c>default</c> would be
/// a caller-fabricated fix aimed at line 0. The only property is get-only, so
/// <c>with</c> cannot re-aim one either.</para>
/// </summary>
public sealed record MarkdownDelimiterFix
{
    internal MarkdownDelimiterFix(int lineIndex) => LineIndex = lineIndex;

    /// <summary>
    /// 0-based index into <c>MarkdownMathHealthResult.SourceText.Split('\n')</c>.
    /// </summary>
    public int LineIndex { get; }

    /// <summary>1-based, matching <see cref="MarkdownMathDefect.LineNumber"/>.</summary>
    public int LineNumber => LineIndex + 1;
}

/// <summary>One detected math defect.</summary>
/// <param name="Kind">The defect class.</param>
/// <param name="LineNumber">1-based source line where the defect starts.</param>
/// <param name="JoinedLineCount">
/// For <see cref="MarkdownMathDefectKind.WrappedInlineMath"/>, the lines the fold
/// spans. For <see cref="MarkdownMathDefectKind.LatexDisplayMath"/>, the lines the
/// <c>\[ … \]</c> block spans — the multi-line branch records the span, the
/// single-line and unterminated branches record 1. Nothing is folded in either
/// LatexDisplayMath case; the name predates the split.
/// </param>
/// <param name="HasKnownCorrection">
/// True when the analyzer knows what the corrected text would be. NOT the same
/// question as "an edit is offered" — see <see cref="MarkdownMathDefect.DelimiterFixes"/>.
/// </param>
public sealed record MarkdownMathDefect(
    MarkdownMathDefectKind Kind,
    int LineNumber,
    int JoinedLineCount,
    bool HasKnownCorrection)
{
    /// <summary>
    /// The applicable edits this defect offers. EMPTY when it offers none — which is
    /// the default, and deliberately the safe value: a defect that says nothing about
    /// edits offers no edit.
    /// <para>NOT the same question as <see cref="HasKnownCorrection"/>. That says the
    /// analyzer knows what the corrected text WOULD be; this says an applicable,
    /// non-destructive edit is offered. The gap between them is exactly the
    /// wrapped-inline class, and naming the gap is better than hiding it: for
    /// <see cref="MarkdownMathDefectKind.WrappedInlineMath"/> this list is ALWAYS
    /// empty.</para>
    /// </summary>
    public IReadOnlyList<MarkdownDelimiterFix> DelimiterFixes { get; init; }
        = Array.Empty<MarkdownDelimiterFix>();
}

/// <summary>Result of <see cref="MarkdownMathHealthAnalyzer.Analyze"/>.</summary>
/// <param name="Defects">
/// Ascending by <see cref="MarkdownMathDefect.LineNumber"/>; at an equal line number,
/// a <see cref="MarkdownMathDefectKind.LatexDisplayMath"/> defect precedes a
/// <see cref="MarkdownMathDefectKind.WrappedInlineMath"/> one.
/// </param>
/// <param name="SourceText">
/// The exact string that was analyzed — the same instance the caller passed. Every
/// <see cref="MarkdownDelimiterFix"/> in <paramref name="Defects"/> indexes into
/// <c>SourceText.Split('\n')</c>, so the fixes and the text they apply to are ONE
/// value and cannot be carried apart.
/// </param>
public sealed record MarkdownMathHealthResult(
    IReadOnlyList<MarkdownMathDefect> Defects,
    string SourceText)
{
    /// <summary>True when any defect was found.</summary>
    public bool HasDefects => Defects.Count > 0;

    public static MarkdownMathHealthResult Clean(string text)
        => new(Array.Empty<MarkdownMathDefect>(), text);
}

/// <summary>
/// Detects markdown whose math will not render in MarkMello, and offers ONE class of
/// applicable edit. Two defect classes are detected:
/// <list type="bullet">
/// <item><see cref="MarkdownMathDefectKind.LatexDisplayMath"/> — a display block
/// written with LaTeX <c>\[ … \]</c> delimiters (the ChatGPT format) the renderer
/// does not recognize. Each of its delimiter LINES carries a
/// <see cref="MarkdownDelimiterFix"/>, applicable through
/// <see cref="ApplyDelimiterFixes"/>.</item>
/// <item><see cref="MarkdownMathDefectKind.WrappedInlineMath"/> — an inline
/// <c>$…$</c> span hard-wrapped across a source-line break. Reported only; it carries
/// no fix and this type produces no text for it.</item>
/// </list>
///
/// <para>NOTHING HERE COMBINES TWO SOURCE LINES. <see cref="ApplyDelimiterFixes"/> is
/// the only member that returns document text, its only steerable input is a set of
/// line indices, and it scatters one line-local substitution across a
/// <c>Split('\n')</c> it then re-joins — so its output always has the same number of
/// newlines as its input, and each output line is a function of its own input line
/// alone. A join has no expression on this surface. The one-click whole-document
/// repair that used to ship here was measured at roughly one correct repair in 230
/// over ~29,600 real documents; it is recorded in
/// <c>work-items/decisions/2026-08-20-document-health-repair-ownership.md</c> and is
/// not merely unused now but inexpressible.</para>
///
/// <para>The <c>\[ … \]</c> scan runs first and its fixes are applied to a STAGED copy
/// that the wrapped-inline scan then reads — pass 2 must see <c>$$</c> where the
/// author wrote <c>\[</c>, or it starts scanning formula bodies for <c>$</c>. Both
/// passes keep line counts (and therefore 1-based line numbers) identical, so reported
/// defect lines refer to the caller's own text. Inline <c>\( … \)</c> is intentionally
/// left untouched — the renderer already accepts it.</para>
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
/// <para>The wrapped-inline pass adds one boundary the renderer has no need for: a
/// markdown table row is exactly one source line, so the fold never crosses it and it
/// is never reported as a wrapped span. An odd <c>$</c> count on a price row is
/// currency, not an unclosed formula. This is a detection-policy rule only — it does
/// not change the per-line span scan, so the mirror with the renderer is
/// unaffected.</para>
///
/// <para>The wrapped-inline fold is a DECISION PROCEDURE, not an edit: it accumulates
/// the following lines only to answer "does this span ever close", and the accumulated
/// string is never returned. Source line endings (CRLF/LF, possibly mixed) survive
/// every path through this type, because the only text it produces comes from
/// <see cref="ApplyDelimiterFixes"/>, which splits on <c>'\n'</c> and re-joins on
/// <c>'\n'</c> without touching a line's trailing <c>'\r'</c>. The analyzer is pure and
/// operates on a string; the host owns file I/O and encoding.</para>
/// </summary>
public static class MarkdownMathHealthAnalyzer
{
    public static MarkdownMathHealthResult Analyze(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return MarkdownMathHealthResult.Clean(text ?? string.Empty);
        }

        // Pass 1: find LaTeX \[ … \] display blocks and mint their delimiter fixes.
        var display = ScanLatexDisplayMath(text);

        // Pass 2 reads the text with pass 1's fixes ALREADY APPLIED, and that is
        // load-bearing rather than incidental: a \[ / \] line becomes "$$", which
        // pass 2 reads as a display-region toggle and skips. Given the ORIGINAL
        // text instead, pass 2 walks into formula bodies counting '$'. The staged
        // copy is never returned; only SourceText is.
        var staged = display.FixLines.Count == 0
            ? text
            : ApplyLines(text, display.FixLines);
        var inline = ScanWrappedInlineMath(staged);

        // Both passes preserve line count, so their 1-based line numbers refer to
        // the same lines. Each pass emits ascending by line, so a two-way merge is
        // the whole ordering: ascending by LineNumber, pass 1 first at an equal line.
        return new MarkdownMathHealthResult(MergeByLine(display.Defects, inline), text);
    }

    /// <summary>
    /// Apply a CHOSEN SUBSET of <paramref name="result"/>'s own delimiter fixes to the
    /// exact text that produced them. Pure, order-independent and idempotent. The empty
    /// subset returns <c>result.SourceText</c> byte-for-byte.
    ///
    /// <para>THE SUBSET IS CHOSEN PER DEFECT, NOT PER FIX. A defect's
    /// <see cref="MarkdownMathDefect.DelimiterFixes"/> are applied all or none: a
    /// selection holding SOME BUT NOT ALL of one defect's fixes throws
    /// <see cref="ArgumentException"/> naming that defect's line. A multi-line
    /// <c>\[ … \]</c> block is one defect carrying two fixes, and applying one of them
    /// leaves an unmatched <c>$$</c> that the renderer reads as an opening toggle,
    /// swallowing the content after it — measured, a five-block document rendering as
    /// three. Choosing one whole block and declining another is untouched and is the
    /// point of the contract; only splitting a single defect is refused. See
    /// <see cref="RequireWholeDefects"/>.</para>
    ///
    /// <para>SUBSET IS ENFORCED, NOT ASSUMED. Every element of <paramref name="chosen"/>
    /// must be among the fixes <paramref name="result"/> itself minted — the union of
    /// <c>result.Defects[].DelimiterFixes</c>. A fix minted for a DIFFERENT document is
    /// a legitimate instance and would otherwise be accepted here; measured, that lands
    /// a substitution inside a fenced code block pass 1 deliberately protects.
    /// Membership is by VALUE, which is sufficient and is the point: a foreign fix
    /// naming an index this result also minted performs the identical substitution, so
    /// it is not a distinct outcome to defend against.</para>
    ///
    /// <para>Refusal is loud. A fix outside that set throws
    /// <see cref="ArgumentException"/> naming the offending <c>LineIndex</c>; a null
    /// argument throws <see cref="ArgumentNullException"/>. Both are programmer errors —
    /// neither can arise from document content, user input or the environment — and
    /// throwing is this layer's established idiom for a violated contract. Silently
    /// skipping would leave the caller unable to tell "all applied" from "some dropped",
    /// which is the failure this contract exists to prevent. An out-of-range index needs
    /// no separate rule: it can never have been minted. Nothing is applied unless every
    /// chosen fix passes.</para>
    /// </summary>
    public static string ApplyDelimiterFixes(
        MarkdownMathHealthResult result,
        IEnumerable<MarkdownDelimiterFix> chosen)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(chosen);

        var minted = new HashSet<MarkdownDelimiterFix>();
        foreach (var defect in result.Defects)
        {
            foreach (var fix in defect.DelimiterFixes)
            {
                minted.Add(fix);
            }
        }

        var indices = new List<int>();
        var selected = new HashSet<MarkdownDelimiterFix>();
        foreach (var fix in chosen)
        {
            if (fix is null)
            {
                throw new ArgumentException(
                    "A chosen delimiter fix is null. Only fixes minted by this result may be applied.",
                    nameof(chosen));
            }

            if (!minted.Contains(fix))
            {
                throw new ArgumentException(
                    $"Delimiter fix at line index {fix.LineIndex} was not minted by this result; "
                    + "only this result's own fixes may be applied.",
                    nameof(chosen));
            }

            indices.Add(fix.LineIndex);
            selected.Add(fix);
        }

        RequireWholeDefects(result, selected, nameof(chosen));

        return ApplyLines(result.SourceText, indices);
    }

    /// <summary>
    /// Refuse a selection that takes SOME BUT NOT ALL of one defect's fixes.
    ///
    /// <para>A multi-line <c>\[ … \]</c> block is ONE defect carrying TWO fixes — the
    /// opening delimiter line and the closing one. They are not independent edits that
    /// happen to arrive together: applying one converts its line to <c>$$</c> and leaves
    /// the other as raw LaTeX, so the document is left holding an UNMATCHED <c>$$</c>.
    /// Measured, the renderer then reads that lone <c>$$</c> as an opening display
    /// toggle and swallows everything after it — a five-block document rendered as
    /// three, with the following heading and tail paragraph gone. Half of this defect's
    /// edit is not a smaller repair; it is a corruption the whole-defect selection never
    /// produces.</para>
    ///
    /// <para>The rule is stated over the defect's own fix list rather than over "two",
    /// because the count is the scanner's business and not this guard's: a defect is
    /// atomic in its fixes whatever it mints. A defect offering NO fixes cannot be
    /// violated, and the empty selection takes none of every defect, so it still returns
    /// the source byte-for-byte.</para>
    ///
    /// <para>WHAT THIS DOES NOT FORBID, and must never forbid: choosing one whole block
    /// and not another. Partial application ACROSS defects is the entire purpose of this
    /// contract — a reviewer accepting one formula and declining the next — and it is
    /// untouched. Only partial application WITHIN one defect becomes inadmissible.</para>
    ///
    /// <para>Attribution is unambiguous because a line index is minted by exactly one
    /// defect: <see cref="ScanLatexDisplayMath"/> advances strictly past every line it
    /// mints (<c>i++</c> after a single-line block, <c>i = j + 1</c> after a multi-line
    /// one), so no line is a minting site twice and no fix VALUE — equality here is by
    /// <c>LineIndex</c>, this being a record — belongs to two defects at once.</para>
    ///
    /// <para>Like the membership check above, this is a programmer error rather than an
    /// environmental one: the caller chose the set. It throws for the same reason and in
    /// the same place — before anything is applied.</para>
    /// </summary>
    private static void RequireWholeDefects(
        MarkdownMathHealthResult result,
        HashSet<MarkdownDelimiterFix> selected,
        string parameterName)
    {
        foreach (var defect in result.Defects)
        {
            var fixes = defect.DelimiterFixes;
            if (fixes.Count == 0)
            {
                continue;
            }

            var taken = 0;
            foreach (var fix in fixes)
            {
                if (selected.Contains(fix))
                {
                    taken++;
                }
            }

            if (taken == 0 || taken == fixes.Count)
            {
                continue;
            }

            var unchosen = new List<int>();
            foreach (var fix in fixes)
            {
                if (!selected.Contains(fix))
                {
                    unchosen.Add(fix.LineIndex);
                }
            }

            throw new ArgumentException(
                $"The defect at line {defect.LineNumber} offers {fixes.Count} delimiter fixes "
                + $"and only {taken} of them were chosen; line index "
                + string.Join(", ", unchosen)
                + " was left unchosen. A defect's delimiter fixes are applied ALL or NONE: "
                + "selection is per defect, not per fix. Taking one delimiter line of a block "
                + "and not the other leaves an unmatched $$ that swallows the content after it.",
                parameterName);
        }
    }

    /// <summary>
    /// The ONE substitution core. For each named 0-based line index, replace that
    /// line's LaTeX display delimiters and nothing else, then re-join.
    ///
    /// <para>Every output element is a function of its OWN input element, and neither
    /// <c>\[</c> nor <c>\]</c> nor <c>$$</c> contains a <c>'\n'</c>, so the output
    /// carries exactly as many newlines as the input. Both callers pass indices that
    /// were minted against <paramref name="text"/>, so every index is in range.</para>
    /// </summary>
    private static string ApplyLines(string text, List<int> lineIndices)
    {
        var lines = text.Split('\n');
        foreach (var index in lineIndices)
        {
            lines[index] = ConvertLatexDelimiters(lines[index]);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Merge two per-pass defect lists, each already ascending by line, into one
    /// ascending list. At an equal line number the pass-1 (display) defect comes first.
    /// <para>Declared rather than inherited: the previous merge used
    /// <c>List.Sort</c>, which is unstable, so the order at an equal line number was
    /// unspecified by accident.</para>
    /// </summary>
    private static List<MarkdownMathDefect> MergeByLine(
        List<MarkdownMathDefect> display,
        List<MarkdownMathDefect> inline)
    {
        var merged = new List<MarkdownMathDefect>(display.Count + inline.Count);
        var d = 0;
        var n = 0;
        while (d < display.Count && n < inline.Count)
        {
            merged.Add(display[d].LineNumber <= inline[n].LineNumber
                ? display[d++]
                : inline[n++]);
        }

        while (d < display.Count)
        {
            merged.Add(display[d++]);
        }

        while (n < inline.Count)
        {
            merged.Add(inline[n++]);
        }

        return merged;
    }

    /// <summary>
    /// Pass 1 — find LaTeX <c>\[ … \]</c> display blocks (ChatGPT format) and mint one
    /// <see cref="MarkdownDelimiterFix"/> per delimiter LINE. Produces no text: the
    /// formula body is never named by a fix, so it cannot be altered. Fenced code,
    /// indented code and existing <c>$$ … $$</c> display regions are skipped and mint
    /// nothing. Inline <c>\( … \)</c> is left untouched (the renderer accepts it).
    /// <para>The returned <c>FixLines</c> is the union of every minted fix's index, in
    /// ascending order — the exact set <see cref="Analyze"/> stages for pass 2.</para>
    /// </summary>
    private static (List<MarkdownMathDefect> Defects, List<int> FixLines) ScanLatexDisplayMath(string text)
    {
        var lines = new List<string>(text.Split('\n'));

        // The OTHER kind of code block. A fenced one is skipped below; an INDENTED
        // one has to be for the same reason — measured, '    \[ x \]' inside an
        // indented block was rewritten to '    $$ x $$', silently editing code the
        // reader is meant to copy and run.
        var isIndentedCode = MarkIndentedCode(lines);

        var defects = new List<MarkdownMathDefect>();
        var fixLines = new List<int>();

        var inFence = false;
        var fenceMarker = string.Empty;
        var inDisplay = false;

        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // Fenced code block: skip, never mint.
            if (!inDisplay && TryToggleFence(trimmed, ref inFence, ref fenceMarker))
            {
                i++;
                continue;
            }
            if (inFence)
            {
                i++;
                continue;
            }

            // Existing $$ … $$ display region: skip.
            if (trimmed == "$$")
            {
                inDisplay = !inDisplay;
                i++;
                continue;
            }
            if (inDisplay)
            {
                i++;
                continue;
            }

            // Indented code block: skip, never mint. Same family of skips as the
            // fence and display branches above.
            if (isIndentedCode[i])
            {
                i++;
                continue;
            }

            // Single-line \[ … \]: one delimiter line, so one fix.
            if (IsSingleLineLatexDisplay(trimmed))
            {
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.LatexDisplayMath,
                    i + 1,
                    1,
                    HasKnownCorrection: true)
                {
                    DelimiterFixes = new[] { new MarkdownDelimiterFix(i) },
                });
                fixLines.Add(i);
                i++;
                continue;
            }

            // Multi-line \[ open: find its matching \] close and mint a fix for each
            // of the two delimiter lines. The body between them is named by neither.
            if (trimmed == @"\[")
            {
                var close = FindLatexDisplayClose(lines, i + 1);
                if (close is { } j)
                {
                    defects.Add(new MarkdownMathDefect(
                        MarkdownMathDefectKind.LatexDisplayMath,
                        i + 1,
                        j - i + 1,
                        HasKnownCorrection: true)
                    {
                        DelimiterFixes = new[]
                        {
                            new MarkdownDelimiterFix(i),
                            new MarkdownDelimiterFix(j),
                        },
                    });
                    fixLines.Add(i);
                    fixLines.Add(j);
                    i = j + 1;
                    continue;
                }

                // \[ with no matching \] before a boundary — report, do not guess.
                // No fix is minted, so this defect offers no edit.
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.LatexDisplayMath,
                    i + 1,
                    1,
                    HasKnownCorrection: false));
                i++;
                continue;
            }

            i++;
        }

        return (defects, fixLines);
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
    /// Pass 2 — DETECT hard-wrapped inline <c>$…$</c> spans. Mirrors the host
    /// renderer's per-line inline-math protection (see the type remarks).
    /// <para>Produces defects and nothing else. The fold below accumulates lines only
    /// to decide whether a span ever closes; that accumulation is never returned and no
    /// defect from this pass carries a <see cref="MarkdownDelimiterFix"/>.</para>
    /// </summary>
    private static List<MarkdownMathDefect> ScanWrappedInlineMath(string text)
    {
        // Split on '\n' but KEEP each line's trailing '\r' (CRLF lines), so line
        // indices and 1-based line numbers match the caller's own text exactly.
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

        // The OTHER kind of code block. A fenced one is skipped below; an INDENTED
        // one has to be for the same reason — measured, '    $ echo one' followed by
        // '    $ echo two' was read as ONE unclosed formula and "repaired" into
        // '    $ echo one $ echo two', merging two shell commands into a single line
        // the reader would then copy and run.
        var isIndentedCode = MarkIndentedCode(lines);

        var defects = new List<MarkdownMathDefect>();

        var inFence = false;
        var fenceMarker = string.Empty;
        var inDisplay = false;

        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // Fenced code block: skip, never scan for math.
            if (!inDisplay && TryToggleFence(trimmed, ref inFence, ref fenceMarker))
            {
                i++;
                continue;
            }
            if (inFence)
            {
                i++;
                continue;
            }

            // A line that is exactly "$$" toggles a multi-line display region.
            if (trimmed == "$$")
            {
                inDisplay = !inDisplay;
                i++;
                continue;
            }
            if (inDisplay)
            {
                i++;
                continue;
            }

            // Whole-line display math "$$ … $$" — not inline, skip the scan.
            if (IsWholeLineDisplayMath(trimmed))
            {
                i++;
                continue;
            }

            // Table row — one line by definition, so it can never be a hard-wrapped
            // span. Belongs to the same family of skips as the fence and display
            // toggles above: the line is never reported, because an odd '$' count
            // here is currency, not an unclosed formula.
            if (isTableRow[i])
            {
                i++;
                continue;
            }

            // Indented code — the fenced block's twin, skipped for the same
            // reason: a '$' here opens a shell prompt or a price, never a span
            // that continues on the next line.
            if (isIndentedCode[i])
            {
                i++;
                continue;
            }

            if (!LineEndsWithOpenInlineMath(line))
            {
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
            // A refused fold costs a report; the alternative reported a formula
            // the author never wrote, and — while this pass still produced text —
            // wrote it to the user's file. The over-answers are filed and are not
            // regressions of anything but a repair that used to be offered.
            //
            // Still folded, measured: a line that only LOOKS like a marker and
            // is not one — "#tag b$ here" (no space after the hash) and
            // "####### seven b$ x" (seven hashes) both still close their span and
            // record HasKnownCorrection, which is what Markdig parses them as.
            //
            // The indented-code arm is inert under the shipped predicate (a block
            // can only open after a blank line, and the line being folded from is
            // not blank). It stays anyway: a break set with a hole in it is
            // exactly the defect above, and the fold must not depend on a distant
            // invariant of another type to stay correct.
            var startLine = i + 1; // 1-based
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

            // The fold closed the span (a bare open line with joined == 0 is still
            // open, so a closed span means joined > 0): the analyzer knows what the
            // corrected text would be. It still offers no edit — DelimiterFixes is
            // left at its empty default, here and in the else branch, because
            // producing that text means combining source lines.
            //
            // The else branch is a genuinely missing delimiter the fold cannot close.
            // Reported exactly ONCE, which is why the two branches share one Add:
            // counting such a span as repairable (the old bug) let the banner offer a
            // "fix" that collapsed the lines WITHOUT closing the math, then hid the
            // still-broken document behind a re-scan.
            defects.Add(new MarkdownMathDefect(
                MarkdownMathDefectKind.WrappedInlineMath,
                startLine,
                joined + 1,
                HasKnownCorrection: !LineEndsWithOpenInlineMath(acc)));

            i++;
        }

        return defects;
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
}
