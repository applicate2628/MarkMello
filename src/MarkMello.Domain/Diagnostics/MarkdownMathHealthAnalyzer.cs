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
    /// mangled text. DETECTION ONLY — a defect of this kind never carries a
    /// <see cref="MarkdownDelimiterFix"/>, so this surface offers no edit for it.
    /// </summary>
    WrappedInlineMath,

    /// <summary>
    /// A display formula written with LaTeX <c>\[ … \]</c> delimiters (the format
    /// ChatGPT emits) instead of the <c>$$ … $$</c> the renderer understands. The
    /// renderer's display-math splitter only recognizes <c>$$</c>, so a
    /// <c>\[ … \]</c> block falls through to plain text and renders as literal
    /// <c>\nabla \times …</c> source. Its repair substitutes <c>$$</c> for the
    /// bracket delimiters; exact supported control escapes inside the same logical
    /// display span are owned by that defect. Inline <c>\( … \)</c> is not a
    /// delimiter defect because the renderer already accepts it.
    /// </summary>
    LatexDisplayMath,

    /// <summary>
    /// A single-line parenthesized expression that has a strong mathematical witness
    /// but no inline-math delimiters.
    /// </summary>
    BareParenthesizedInlineMath,

    /// <summary>
    /// One exact JSON escape control sequence that replaced the leading backslash of
    /// a supported LaTeX command.
    /// </summary>
    CorruptedLatexCommandEscape,
}

/// <summary>
/// ONE analyzer-minted, line-local character-range repair.
///
/// <para>Minted only by <see cref="MarkdownMathHealthAnalyzer"/> (the constructor is
/// internal) and consumed only by
/// <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/>.</para>
///
/// <para>The full token binds original start, length, source slice, replacement, and
/// LF-based line identity. Record equality therefore distinguishes independent ranges
/// on the same line. <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/>
/// admits only complete defects from the same result and validates every selected
/// range before applying any of them.</para>
///
/// <para>A record CLASS, deliberately not a <c>readonly record struct</c>: a struct
/// always has an implicit public parameterless constructor, so <c>default</c> would be
/// a caller-fabricated fix aimed at line 0. Every property is get-only, so
/// <c>with</c> cannot re-aim one either.</para>
/// </summary>
public sealed record MarkdownDelimiterFix
{
    internal MarkdownDelimiterFix(
        int start,
        int length,
        string originalText,
        string replacement,
        int lineIndex)
    {
        Start = start;
        Length = length;
        OriginalText = originalText;
        Replacement = replacement;
        LineIndex = lineIndex;
    }

    internal int Start { get; }

    internal int Length { get; }

    internal string OriginalText { get; }

    internal string Replacement { get; }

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
/// <c>\[ … \]</c> block spans. The line-local repair kinds record 1. Nothing is
/// folded by an applicable repair; the name predates the split.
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
/// Detects markdown whose math will not render in MarkMello and offers only strict,
/// analyzer-minted line-local range repairs. Four defect classes are detected:
/// <list type="bullet">
/// <item><see cref="MarkdownMathDefectKind.LatexDisplayMath"/> — a display block
/// written with LaTeX <c>\[ … \]</c> delimiters (the ChatGPT format) the renderer
/// does not recognize. Its exact delimiter ranges carry a
/// <see cref="MarkdownDelimiterFix"/>, applicable through
/// <see cref="ApplyDelimiterFixes"/>.</item>
/// <item><see cref="MarkdownMathDefectKind.BareParenthesizedInlineMath"/> — a
/// single-line outer parenthesis pair with a strong mathematical witness. Its one
/// repair replaces the pair with <c>$</c> delimiters.</item>
/// <item><see cref="MarkdownMathDefectKind.CorruptedLatexCommandEscape"/> — one of
/// the three exact supported control signatures. No broader mapping is inferred.</item>
/// <item><see cref="MarkdownMathDefectKind.WrappedInlineMath"/> — an inline
/// <c>$…$</c> span hard-wrapped across a source-line break. Reported only; it carries
/// no fix and this type produces no text for it.</item>
/// </list>
///
/// <para>NOTHING HERE COMBINES TWO SOURCE LINES. <see cref="ApplyDelimiterFixes"/> is
/// the only member that returns document text, its only steerable input is a set of
/// opaque tokens, and it splices validated non-overlapping ranges against the original
/// source — so its output always has the same number of newlines as its input, and
/// every unselected code unit remains untouched. A join has no expression on this
/// surface. The one-click whole-document
/// repair that used to ship here was measured at roughly one correct repair in 230
/// over ~29,600 real documents; it is recorded in
/// <c>work-items/decisions/2026-08-20-document-health-repair-ownership.md</c> and is
/// not merely unused now but inexpressible.</para>
///
/// <para>Exact control signatures are staged first. Display and bare-parenthesis
/// repairs are then minted around their original ranges, and the complete repair set
/// is applied to a STAGED copy that the wrapped-inline scan reads. The staged copy is
/// never returned: <see cref="MarkdownMathHealthResult.SourceText"/> remains the exact
/// original instance. Every repair keeps LF count unchanged, so reported line numbers
/// refer to the caller's own text.</para>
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
/// every path through this type: selected repairs contain no LF and are spliced without
/// normalizing any unselected code unit, including CR characters. The analyzer is pure
/// and operates on a string; the host owns file I/O and encoding.</para>
/// </summary>
public static class MarkdownMathHealthAnalyzer
{
    public static MarkdownMathHealthResult Analyze(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return MarkdownMathHealthResult.Clean(text ?? string.Empty);
        }

        var protection = BuildProtectionMap(text);
        var controls = ScanCorruptedLatexCommands(text, protection.Literal, protection.LineStarts);

        // Pass 1: find LaTeX \[ … \] display blocks and mint their exact repairs.
        // A control repair inside the same logical display span belongs to that defect.
        var display = ScanLatexDisplayMath(text, controls, protection.LineStarts);
        var local = ScanBareParenthesizedMath(
            text,
            protection.Literal,
            protection.Math,
            protection.LineStarts,
            controls);

        // Pass 2 reads the text with pass 1's fixes ALREADY APPLIED, and that is
        // load-bearing rather than incidental: a \[ / \] line becomes "$$", which
        // pass 2 reads as a display-region toggle and skips. Given the ORIGINAL
        // text instead, pass 2 walks into formula bodies counting '$'. The staged
        // copy is never returned; only SourceText is.
        var stagedFixes = new List<MarkdownDelimiterFix>(display.Fixes.Count + local.Fixes.Count);
        stagedFixes.AddRange(display.Fixes);
        stagedFixes.AddRange(local.Fixes);
        var staged = stagedFixes.Count == 0
            ? text
            : ApplyRanges(text, stagedFixes);
        var inline = ScanWrappedInlineMath(staged);

        // Every pass preserves line count, so its 1-based line numbers refer to the
        // same original lines. Stable merges keep repair defects ahead of a wrapped
        // report at an equal line.
        var repairs = MergeByLine(display.Defects, local.Defects);
        return new MarkdownMathHealthResult(MergeByLine(repairs, inline), text);
    }

    /// <summary>
    /// Apply a CHOSEN SUBSET of <paramref name="result"/>'s own opaque range repairs to the
    /// exact text that produced them. Pure, order-independent and idempotent. The empty
    /// subset returns <c>result.SourceText</c> byte-for-byte.
    ///
    /// <para>THE SUBSET IS CHOSEN PER DEFECT, NOT PER FIX. A defect's
    /// <see cref="MarkdownMathDefect.DelimiterFixes"/> are applied all or none: a
    /// selection holding SOME BUT NOT ALL of one defect's fixes throws
    /// <see cref="ArgumentException"/> naming that defect's line. A multi-line
    /// <c>\[ … \]</c> block is one defect carrying at least two fixes, and applying only part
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
    /// Membership is by the full token value, so a foreign repair sharing only a line
    /// identity cannot select a different range or replacement.</para>
    ///
    /// <para>Refusal is loud. A fix outside that set throws
    /// <see cref="ArgumentException"/> naming the offending <c>LineIndex</c>; a null
    /// argument throws <see cref="ArgumentNullException"/>. Both are programmer errors —
    /// neither can arise from document content, user input or the environment — and
    /// throwing is this layer's established idiom for a violated contract. Silently
    /// skipping would leave the caller unable to tell "all applied" from "some dropped",
    /// which is the failure this contract exists to prevent. Bounds, LF-line identity,
    /// original source slice, uniqueness, overlap, and newline-free replacement are all
    /// checked before anything is applied.</para>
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
                if (!minted.Add(fix))
                {
                    throw new ArgumentException(
                        $"Repair token at line index {fix.LineIndex} is owned by more than one defect.",
                        nameof(result));
                }
            }
        }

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

            selected.Add(fix);
        }

        RequireWholeDefects(result, selected, nameof(chosen));
        ValidateRepairRanges(result.SourceText, selected, nameof(chosen));

        return selected.Count == 0
            ? result.SourceText
            : ApplyRanges(result.SourceText, selected);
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
    /// <para>Attribution is unambiguous because a full repair token is minted by exactly
    /// one defect. Independent tokens may share a line, but equality includes their
    /// original range and replacement as well as LF-based line identity.</para>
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
    /// The ONE substitution core. Repairs are applied against the original source in
    /// ascending range order; no repaired offset is ever used to locate a later range.
    /// </summary>
    private static string ApplyRanges(
        string text,
        IEnumerable<MarkdownDelimiterFix> repairs)
    {
        var ordered = new List<MarkdownDelimiterFix>(repairs);
        ordered.Sort(static (left, right) => left.Start.CompareTo(right.Start));

        var capacity = text.Length;
        foreach (var repair in ordered)
        {
            capacity += repair.Replacement.Length - repair.Length;
        }

        var builder = new StringBuilder(Math.Max(0, capacity));
        var cursor = 0;
        foreach (var repair in ordered)
        {
            builder.Append(text, cursor, repair.Start - cursor);
            builder.Append(repair.Replacement);
            cursor = repair.Start + repair.Length;
        }

        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    private static void ValidateRepairRanges(
        string text,
        HashSet<MarkdownDelimiterFix> repairs,
        string parameterName)
    {
        var ordered = new List<MarkdownDelimiterFix>(repairs);
        ordered.Sort(static (left, right) => left.Start.CompareTo(right.Start));

        var previousEnd = 0;
        foreach (var repair in ordered)
        {
            if (repair.Start < 0
                || repair.Length <= 0
                || repair.Start > text.Length - repair.Length
                || repair.OriginalText.Length != repair.Length
                || repair.OriginalText.Contains('\n', StringComparison.Ordinal)
                || repair.Replacement.Contains('\n', StringComparison.Ordinal)
                || !text.AsSpan(repair.Start, repair.Length).SequenceEqual(repair.OriginalText.AsSpan()))
            {
                throw new ArgumentException(
                    $"Repair token at line index {repair.LineIndex} is not a valid range in this result's source text.",
                    parameterName);
            }

            var actualLineIndex = 0;
            for (var i = 0; i < repair.Start; i++)
            {
                if (text[i] == '\n')
                {
                    actualLineIndex++;
                }
            }

            if (actualLineIndex != repair.LineIndex
                || (repair.Start > 0 && text[repair.Start - 1] == '\r' && text[repair.Start] == '\n')
                || repair.Start < previousEnd)
            {
                throw new ArgumentException(
                    $"Repair token at line index {repair.LineIndex} overlaps another repair or has the wrong LF line identity.",
                    parameterName);
            }

            previousEnd = repair.Start + repair.Length;
        }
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
    /// Pass 1 — find LaTeX <c>\[ … \]</c> display blocks (ChatGPT format) and mint
    /// exact delimiter ranges. A supported control repair inside that logical span is
    /// attached to the same defect so selection cannot split them. Fenced code,
    /// indented code and existing <c>$$ … $$</c> display regions are skipped.
    /// <para>The returned fixes are the exact set <see cref="Analyze"/> stages for the
    /// wrapped-inline pass.</para>
    /// </summary>
    private static (List<MarkdownMathDefect> Defects, List<MarkdownDelimiterFix> Fixes) ScanLatexDisplayMath(
        string text,
        List<PendingControlRepair> controls,
        List<int> lineStarts)
    {
        var lines = new List<string>(text.Split('\n'));

        // The OTHER kind of code block. A fenced one is skipped below; an INDENTED
        // one has to be for the same reason — measured, '    \[ x \]' inside an
        // indented block was rewritten to '    $$ x $$', silently editing code the
        // reader is meant to copy and run.
        var isIndentedCode = MarkIndentedCode(lines);

        var defects = new List<MarkdownMathDefect>();
        var allFixes = new List<MarkdownDelimiterFix>();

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
                var start = lineStarts[i] + FindTrimmedStart(line);
                var containedControls = ClaimControls(controls, start, start + trimmed.Length);
                var corrected = ApplyContainedRepairs(text, start, trimmed.Length, containedControls);
                var replacement = "$$" + corrected[2..^2] + "$$";
                var fix = CreateFix(text, start, trimmed.Length, replacement, i);
                defects.Add(new MarkdownMathDefect(
                    MarkdownMathDefectKind.LatexDisplayMath,
                    i + 1,
                    1,
                    HasKnownCorrection: true)
                {
                    DelimiterFixes = new[] { fix },
                });
                allFixes.Add(fix);
                i++;
                continue;
            }

            // Multi-line \[ open: find its matching \] close and keep delimiter plus
            // supported control repairs under one whole-defect selection.
            if (trimmed == @"\[")
            {
                var close = FindLatexDisplayClose(lines, i + 1);
                if (close is { } j)
                {
                    var openStart = lineStarts[i] + FindTrimmedStart(line);
                    var closeStart = lineStarts[j] + FindTrimmedStart(lines[j]);
                    var fixes = new List<MarkdownDelimiterFix>
                    {
                        CreateFix(text, openStart, 2, "$$", i),
                    };
                    fixes.AddRange(ClaimControls(controls, openStart, closeStart + 2));
                    fixes.Add(CreateFix(text, closeStart, 2, "$$", j));
                    fixes.Sort(static (left, right) => left.Start.CompareTo(right.Start));

                    defects.Add(new MarkdownMathDefect(
                        MarkdownMathDefectKind.LatexDisplayMath,
                        i + 1,
                        j - i + 1,
                        HasKnownCorrection: true)
                    {
                        DelimiterFixes = fixes,
                    });
                    allFixes.AddRange(fixes);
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

        return (defects, allFixes);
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

    private sealed class PendingControlRepair
    {
        internal PendingControlRepair(MarkdownDelimiterFix fix) => Fix = fix;

        internal MarkdownDelimiterFix Fix { get; }

        internal bool Claimed { get; set; }
    }

    private readonly record struct ProtectionMap(
        bool[] Literal,
        bool[] Math,
        List<int> LineStarts);

    private static ProtectionMap BuildProtectionMap(string text)
    {
        var lines = new List<string>(text.Split('\n'));
        var lineStarts = GetLineStarts(lines);
        var literal = new bool[text.Length];
        var indented = MarkIndentedCode(lines);
        var inFence = false;
        var fenceMarker = string.Empty;

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var start = lineStarts[lineIndex];
            var end = start + line.Length;
            var wasInFence = inFence;
            var isFenceMarker = TryToggleFence(line.Trim(), ref inFence, ref fenceMarker);
            if (wasInFence || isFenceMarker || inFence || indented[lineIndex])
            {
                MarkRange(literal, start, end);
                continue;
            }

            MarkReferenceDestination(line, start, literal);
            MarkInlineCode(line, start, literal);
            MarkLinkDestinations(line, start, literal);
            MarkAutolinks(line, start, literal);
        }

        var math = new bool[text.Length];
        MarkExistingMath(text, literal, math);
        return new ProtectionMap(literal, math, lineStarts);
    }

    private static List<int> GetLineStarts(List<string> lines)
    {
        var starts = new List<int>(lines.Count);
        var offset = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            starts.Add(offset);
            offset += lines[i].Length;
            if (i + 1 < lines.Count)
            {
                offset++;
            }
        }

        return starts;
    }

    private static void MarkReferenceDestination(string line, int lineStart, bool[] literal)
    {
        var i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
        {
            i++;
        }

        if (i > 3 || i >= line.Length || line[i] != '[')
        {
            return;
        }

        var close = line.IndexOf(']', i + 1);
        if (close < 0 || close + 1 >= line.Length || line[close + 1] != ':')
        {
            return;
        }

        var destination = close + 2;
        while (destination < line.Length && line[destination] is ' ' or '\t')
        {
            destination++;
        }

        MarkRange(literal, lineStart + destination, lineStart + line.Length);
    }

    private static void MarkInlineCode(string line, int lineStart, bool[] literal)
    {
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] != '`' || literal[lineStart + i])
            {
                i++;
                continue;
            }

            var runLength = 1;
            while (i + runLength < line.Length && line[i + runLength] == '`')
            {
                runLength++;
            }

            var marker = new string('`', runLength);
            var close = line.IndexOf(marker, i + runLength, StringComparison.Ordinal);
            var end = close < 0 ? line.Length : close + runLength;
            MarkRange(literal, lineStart + i, lineStart + end);
            i = end;
        }
    }

    private static void MarkLinkDestinations(string line, int lineStart, bool[] literal)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != ']' || literal[lineStart + i])
            {
                continue;
            }

            var open = i + 1;
            while (open < line.Length && line[open] is ' ' or '\t')
            {
                open++;
            }

            if (open >= line.Length || line[open] != '(')
            {
                continue;
            }

            var depth = 1;
            var close = open + 1;
            while (close < line.Length && depth > 0)
            {
                if (line[close] == '\\')
                {
                    close += 2;
                    continue;
                }

                if (line[close] == '(')
                {
                    depth++;
                }
                else if (line[close] == ')')
                {
                    depth--;
                }

                close++;
            }

            MarkRange(literal, lineStart + open, lineStart + Math.Min(close, line.Length));
            i = Math.Max(i, close - 1);
        }
    }

    private static void MarkAutolinks(string line, int lineStart, bool[] literal)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '<' || literal[lineStart + i])
            {
                continue;
            }

            var close = line.IndexOf('>', i + 1);
            if (close < 0)
            {
                return;
            }

            var body = line.AsSpan(i + 1, close - i - 1);
            if (!body.Contains(' ') && (body.Contains(':') || body.Contains('@')))
            {
                MarkRange(literal, lineStart + i, lineStart + close + 1);
                i = close;
            }
        }
    }

    private static void MarkExistingMath(string text, bool[] literal, bool[] math)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (literal[i])
            {
                i++;
                continue;
            }

            if (text[i] == '\\'
                && i + 1 < text.Length
                && text[i + 1] is '(' or '['
                && !IsEscaped(text, i))
            {
                var closing = text[i + 1] == '(' ? @"\)" : @"\]";
                var limit = text[i + 1] == '(' ? IndexOfLineFeed(text, i + 2) : text.Length;
                var close = FindUnprotected(text, closing, i + 2, limit, literal);
                var end = close < 0 ? limit : close + closing.Length;
                MarkRange(math, i, end);
                i = end;
                continue;
            }

            if (text[i] != '$' || IsEscaped(text, i))
            {
                i++;
                continue;
            }

            var marker = i + 1 < text.Length && text[i + 1] == '$' ? "$$" : "$";
            var searchStart = i + marker.Length;
            var limitIndex = marker.Length == 2 ? text.Length : IndexOfLineFeed(text, searchStart);
            var closeIndex = FindUnprotected(text, marker, searchStart, limitIndex, literal);
            var endIndex = closeIndex < 0 ? limitIndex : closeIndex + marker.Length;
            MarkRange(math, i, endIndex);
            i = endIndex;
        }
    }

    private static int IndexOfLineFeed(string text, int start)
    {
        var lineFeed = text.IndexOf('\n', start);
        return lineFeed < 0 ? text.Length : lineFeed;
    }

    private static int FindUnprotected(
        string text,
        string value,
        int start,
        int limit,
        bool[] literal)
    {
        for (var i = start; i <= limit - value.Length; i++)
        {
            if (!literal[i]
                && !IsEscaped(text, i)
                && text.AsSpan(i, value.Length).SequenceEqual(value.AsSpan()))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsEscaped(string text, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--)
        {
            backslashes++;
        }

        return (backslashes & 1) != 0;
    }

    private static void MarkRange(bool[] mask, int start, int end)
    {
        for (var i = Math.Max(0, start); i < Math.Min(mask.Length, end); i++)
        {
            mask[i] = true;
        }
    }

    private static List<PendingControlRepair> ScanCorruptedLatexCommands(
        string text,
        bool[] literal,
        List<int> lineStarts)
    {
        var repairs = new List<PendingControlRepair>();
        var i = 0;
        while (i < text.Length)
        {
            if (literal[i])
            {
                i++;
                continue;
            }

            var length = 0;
            string? replacement = null;
            if (Matches(text, i, "\u0008eta"))
            {
                length = 4;
                replacement = @"\beta";
            }
            else if (Matches(text, i, "\u000Barepsilon"))
            {
                length = 10;
                replacement = @"\varepsilon";
            }
            else if (Matches(text, i, "{\u000Dm"))
            {
                length = 3;
                replacement = @"{\rm";
            }

            if (replacement is null)
            {
                i++;
                continue;
            }

            var lineIndex = FindLineIndex(lineStarts, i);
            repairs.Add(new PendingControlRepair(
                CreateFix(text, i, length, replacement, lineIndex)));
            i += length;
        }

        return repairs;
    }

    private static bool Matches(string text, int start, string value)
        => start <= text.Length - value.Length
            && text.AsSpan(start, value.Length).SequenceEqual(value.AsSpan());

    private static (
        List<MarkdownMathDefect> Defects,
        List<MarkdownDelimiterFix> Fixes) ScanBareParenthesizedMath(
            string text,
            bool[] literal,
            bool[] math,
            List<int> lineStarts,
            List<PendingControlRepair> controls)
    {
        var lines = new List<string>(text.Split('\n'));
        var defects = new List<MarkdownMathDefect>();

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var lineStart = lineStarts[lineIndex];
            var lineEnd = lineStart + lines[lineIndex].Length;
            if (lineEnd > lineStart
                && text[lineEnd - 1] == '\r'
                && lineEnd < text.Length
                && text[lineEnd] == '\n')
            {
                lineEnd--;
            }

            var i = lineStart;
            while (i < lineEnd)
            {
                if (text[i] != '(' || literal[i] || math[i])
                {
                    i++;
                    continue;
                }

                var close = FindOuterParenthesisClose(text, i, lineEnd, literal, math, out var protectedContent);
                if (close < 0)
                {
                    i++;
                    continue;
                }

                var containedControls = GetUnclaimedControls(controls, i, close + 1);
                var corrected = ApplyContainedRepairs(text, i, close - i + 1, containedControls);
                if (!protectedContent && HasStrongMathWitness(corrected.AsSpan(1, corrected.Length - 2)))
                {
                    foreach (var control in controls)
                    {
                        if (containedControls.Contains(control.Fix))
                        {
                            control.Claimed = true;
                        }
                    }

                    var replacement = "$" + corrected[1..^1] + "$";
                    var fix = CreateFix(text, i, close - i + 1, replacement, lineIndex);
                    defects.Add(new MarkdownMathDefect(
                        MarkdownMathDefectKind.BareParenthesizedInlineMath,
                        lineIndex + 1,
                        1,
                        HasKnownCorrection: true)
                    {
                        DelimiterFixes = new[] { fix },
                    });
                }

                i = close + 1;
            }
        }

        foreach (var control in controls)
        {
            if (control.Claimed)
            {
                continue;
            }

            defects.Add(new MarkdownMathDefect(
                MarkdownMathDefectKind.CorruptedLatexCommandEscape,
                control.Fix.LineNumber,
                1,
                HasKnownCorrection: true)
            {
                DelimiterFixes = new[] { control.Fix },
            });
        }

        defects.Sort(static (left, right) =>
        {
            var byLine = left.LineNumber.CompareTo(right.LineNumber);
            if (byLine != 0)
            {
                return byLine;
            }

            return left.DelimiterFixes[0].Start.CompareTo(right.DelimiterFixes[0].Start);
        });

        var fixes = new List<MarkdownDelimiterFix>();
        foreach (var defect in defects)
        {
            fixes.AddRange(defect.DelimiterFixes);
        }

        return (defects, fixes);
    }

    private static int FindOuterParenthesisClose(
        string text,
        int open,
        int lineEnd,
        bool[] literal,
        bool[] math,
        out bool protectedContent)
    {
        protectedContent = false;
        var depth = 1;
        for (var i = open + 1; i < lineEnd; i++)
        {
            if (literal[i] || math[i])
            {
                protectedContent = true;
                continue;
            }

            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool HasStrongMathWitness(ReadOnlySpan<char> content)
    {
        content = Trim(content);
        if (content.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if ((c == '\\' && i + 1 < content.Length && char.IsLetter(content[i + 1]))
                || c is '_' or '^' or '{' or '}'
                || c is '=' or '<' or '>' or '≤' or '≥' or '≈' or '≠' or '∝')
            {
                return true;
            }

            if (c is '+' or '-' or '*' or '/' or '×' or '÷' or '±' or '·')
            {
                if (HasMathAtom(content[..i], fromEnd: true)
                    && HasMathAtom(content[(i + 1)..], fromEnd: false))
                {
                    return true;
                }
            }
        }

        var comma = content.IndexOf(',');
        if (comma < 0)
        {
            return false;
        }

        var partStart = 0;
        var partCount = 0;
        while (partStart <= content.Length)
        {
            var relativeComma = content[partStart..].IndexOf(',');
            var partEnd = relativeComma < 0 ? content.Length : partStart + relativeComma;
            if (!IsCommaMathAtom(Trim(content[partStart..partEnd])))
            {
                return false;
            }

            partCount++;
            if (relativeComma < 0)
            {
                break;
            }

            partStart = partEnd + 1;
        }

        return partCount >= 2;
    }

    private static bool HasMathAtom(ReadOnlySpan<char> side, bool fromEnd)
    {
        side = Trim(side);
        if (side.IsEmpty)
        {
            return false;
        }

        var count = 0;
        if (fromEnd)
        {
            for (var i = side.Length - 1; i >= 0 && char.IsLetterOrDigit(side[i]); i--)
            {
                count++;
            }
        }
        else
        {
            while (count < side.Length && char.IsLetterOrDigit(side[count]))
            {
                count++;
            }
        }

        return count == 1 || (count > 0 && AllDigits(fromEnd ? side[^count..] : side[..count]));
    }

    private static bool IsCommaMathAtom(ReadOnlySpan<char> atom)
        => atom.Length == 1 && char.IsLetterOrDigit(atom[0]);

    private static bool AllDigits(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (!char.IsDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static ReadOnlySpan<char> Trim(ReadOnlySpan<char> value)
    {
        var start = 0;
        while (start < value.Length && char.IsWhiteSpace(value[start]))
        {
            start++;
        }

        var end = value.Length;
        while (end > start && char.IsWhiteSpace(value[end - 1]))
        {
            end--;
        }

        return value[start..end];
    }

    private static List<MarkdownDelimiterFix> ClaimControls(
        List<PendingControlRepair> controls,
        int start,
        int end)
    {
        var claimed = GetUnclaimedControls(controls, start, end);
        foreach (var control in controls)
        {
            if (claimed.Contains(control.Fix))
            {
                control.Claimed = true;
            }
        }

        return claimed;
    }

    private static List<MarkdownDelimiterFix> GetUnclaimedControls(
        List<PendingControlRepair> controls,
        int start,
        int end)
    {
        var contained = new List<MarkdownDelimiterFix>();
        foreach (var control in controls)
        {
            var fix = control.Fix;
            if (!control.Claimed && fix.Start >= start && fix.Start + fix.Length <= end)
            {
                contained.Add(fix);
            }
        }

        return contained;
    }

    private static string ApplyContainedRepairs(
        string text,
        int start,
        int length,
        List<MarkdownDelimiterFix> repairs)
    {
        if (repairs.Count == 0)
        {
            return text.Substring(start, length);
        }

        repairs.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        var builder = new StringBuilder(length);
        var cursor = start;
        var end = start + length;
        foreach (var repair in repairs)
        {
            builder.Append(text, cursor, repair.Start - cursor);
            builder.Append(repair.Replacement);
            cursor = repair.Start + repair.Length;
        }

        builder.Append(text, cursor, end - cursor);
        return builder.ToString();
    }

    private static MarkdownDelimiterFix CreateFix(
        string text,
        int start,
        int length,
        string replacement,
        int lineIndex)
        => new(start, length, text.Substring(start, length), replacement, lineIndex);

    private static int FindLineIndex(List<int> lineStarts, int position)
    {
        var low = 0;
        var high = lineStarts.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (lineStarts[middle] <= position)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return Math.Max(0, high);
    }

    private static int FindTrimmedStart(string line)
    {
        var start = 0;
        while (start < line.Length && char.IsWhiteSpace(line[start]))
        {
            start++;
        }

        return start;
    }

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
