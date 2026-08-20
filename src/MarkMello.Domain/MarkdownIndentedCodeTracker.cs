namespace MarkMello.Domain;

/// <summary>
/// Tracks, line by line, whether a scan is inside a CommonMark INDENTED code
/// block, so a per-line markdown pass can treat such a line as verbatim code
/// exactly as it already treats a FENCED one.
///
/// <para>ONE OWNER, ON PURPOSE. Two per-line passes need this boundary and need
/// it to say the same thing. The renderer's inline-math tokenizer must never
/// MINT a '@@APPLICATE_MATH_n@@' placeholder on a code line: a '$…$' span
/// tokenized there becomes a placeholder, Markdig then parses that line as a
/// code block, and a code block's content is not an inline — so the restore
/// pass, which walks inline containers only, never reaches it and the raw token
/// ships to the reader. That destroys the line outright: '$ mkdir build $ cd
/// build' is unrecoverable from '@@APPLICATE_MATH_0@@ cd build'. The
/// document-health analyzer must never read '    $ echo one' as an unclosed
/// inline formula and "repair" it by folding the next line in, which merges two
/// shell commands into one line and destroys the block just as finally. Same
/// boundary, same reason, so there is exactly one of it — a second copy is how
/// the two passes drift apart, and this predicate was already written twice
/// once.</para>
///
/// <para>The predicate is deliberately a STRICT SUBSET of what CommonMark calls
/// indented code, because the two error directions are not symmetric. Covering
/// FEWER lines than the spec leaves the EXISTING defect standing on the lines
/// not covered — a leaked placeholder in the renderer, a destructive wrap-join
/// in the document-health analyzer — no better than today, but no worse.
/// Covering MORE lines eats real mathematics that renders correctly today: a
/// four-space-indented continuation paragraph inside a list item is ordinary
/// prose, and the formula corpus is full of it (a bullet list, a blank line,
/// then '    $M_{\Gamma,p}[m,n]=\int_{\Gamma_{p}}…$ **(11)**'). Introducing NEW
/// destruction is worse than leaving destruction that already happens, so every
/// line this cannot prove is code is reported as NOT code.</para>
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
/// already-open block, since they carry nothing to scan either way.</para>
///
/// <para>NOT handled, on purpose: indentation inside an open list item or block
/// quote. The spec settles that ambiguity against reading it as code — "if
/// there is any ambiguity between an interpretation of indentation as a code
/// block and as indicating that material belongs to a list item, the list item
/// interpretation takes precedence" — and honouring it exactly would mean
/// re-deriving every open container's content column here, i.e. re-implementing
/// CommonMark's container parser inside a line scanner. Instead a container
/// marker latches this OFF until an unindented, non-marker line following a
/// blank line proves the container closed (after a blank line, a column-0 line
/// can be neither list content nor a lazy continuation, so the list is over).
/// Cost: a genuine indented code block nested in a list still leaks. Benefit:
/// list mathematics can never be swallowed.</para>
///
/// <para>Also not handled: a caller that consumes FENCED lines itself never
/// offers them here, so "the previous line" can be stale across a fenced block.
/// That staleness only ever errs toward NOT code — an indented line after a
/// CLOSED fence is genuinely indented code (a fenced block is not a paragraph,
/// so there is nothing to interrupt; confirmed against Markdig, which parses it
/// as a separate CodeBlock), and an unclosed fence swallows the rest of the text
/// anyway. Do NOT read "errs toward NOT code" as "errs harmlessly": what
/// not-code costs is not the same for the two callers. In the renderer it means
/// at worst a leaked placeholder token. In the document-health analyzer it means
/// the line IS scanned and the wrap-join may FOLD it — measured, "Text." / fence
/// / '    $ echo one' / '    $ echo two' is repaired to '    $ echo one $ echo
/// two', merging two shell commands into one. There, not-code is the DESTRUCTIVE
/// direction; it is filed as
/// work-items/bugs/2026-08-20-health-analyzer-repair-merges-indented-code-lines.md.</para>
///
/// <para>The scope is whatever line sequence the caller feeds, in order, one
/// call per line: the block structure this predicts is the block structure of
/// the text the caller is actually about to process. A fresh instance starts at
/// "no line seen yet", which is the start-of-text entry condition above.</para>
/// </summary>
public sealed class MarkdownIndentedCodeTracker
{
    private const int CodeIndentColumns = 4;
    private const int TabStopColumns = 4;

    private bool _inCodeBlock;
    private bool _previousLineWasBlank;
    private bool _sawAnyLine;
    private bool _containerOpen;

    /// <summary>
    /// Advances the tracker by one line and reports whether THAT line is inside
    /// an indented code block. Must be called exactly once per line, in source
    /// order — the answer depends on every line offered before it.
    /// </summary>
    public bool IsInsideCodeBlock(string line)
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

    /// <summary>
    /// True when <paramref name="line"/> OPENS a block — a list item or a block
    /// quote. Stateless, and deliberately the same two predicates this type uses
    /// to latch itself off, exposed rather than copied: "does this line start a
    /// new block" is one concept and a second spelling of it is how two callers
    /// drift apart.
    ///
    /// <para>The wrap-join in the document-health analyzer needs it for a rule
    /// this tracker does not itself enforce: a hard-wrapped inline span continues
    /// INSIDE the same block, so a line that opens a new one is by definition not
    /// a continuation of the previous line's inline content and must never be
    /// folded into it. The join strips whitespace from the line it appends, and a
    /// block marker is not whitespace, so without that rule the marker lands in
    /// the middle of the joined line and the renderer reads the result as
    /// something the author never wrote.</para>
    ///
    /// <para>Inherits <see cref="OpensListItem"/>'s deliberate bias: a marker at
    /// ANY indentation answers true, where CommonMark allows at most three
    /// spaces. For both callers that bias only ever produces MORE refusals — a
    /// line left unscanned here, a repair not offered there — and never a
    /// rewrite.</para>
    /// </summary>
    public static bool OpensBlock(string line)
        => OpensListItem(line) || OpensBlockQuote(line);

    /// <summary>
    /// True when <paramref name="line"/> opens a LEAF block — an ATX heading, a
    /// setext heading underline, or a thematic break. Stateless.
    ///
    /// <para>SEPARATE FROM <see cref="OpensBlock"/> ON PURPOSE, not folded into
    /// it. A list item and a block quote open a CONTAINER that goes on to hold
    /// indented content, which is the whole reason this type latches its code
    /// detection off on them. None of the three shapes here opens a container: a
    /// heading, an underline and a break hold nothing. One predicate covering
    /// both would offer the container latch a set of lines that open no
    /// container. The two concepts coincide only for the shapes
    /// <see cref="OpensBlock"/> already covers, so a caller that means "does this
    /// line start a new block" asks BOTH.</para>
    ///
    /// <para>The wrap-join in the document-health analyzer is such a caller, for
    /// the reason it already calls <see cref="OpensBlock"/>: the join strips only
    /// WHITESPACE from the line it appends, so folding a line that starts a new
    /// block drags that line's markup into the middle of the joined line.
    /// Measured against Markdig 1.3.2, the parser this repository ships,
    /// "Text $a +" / "# Heading b$ here" parses as a paragraph followed by a
    /// level-1 heading, and the join produced one paragraph out of it.</para>
    ///
    /// <para>Two of the three shapes are exact against CommonMark 0.31.2 and
    /// against Markdig, checked shape by shape, but for the indentation bound
    /// the last paragraph gives up on purpose. ATX (§4.2): one to six '#'
    /// followed by a space, a tab, or the end of line — so "#tag" is not a
    /// heading and neither is a run of seven, which is what Markdig answers.
    /// Setext underline (§4.3): one contiguous run of '=' or '-' with nothing
    /// after it but spaces or tabs, at any length, so a lone '=' counts and
    /// "= b" does not.</para>
    ///
    /// <para>The thematic break (§4.1) is exact for a whole line of three or more
    /// matching '-', '_' or '*' separated by spaces or tabs, and DELIBERATELY
    /// WIDER when content follows: a leading run of three or more followed by a
    /// space or tab answers true, so "*** b$ here" is refused although Markdig
    /// parses that as a single paragraph. That is the same "could open a block in
    /// a vacuum" bias <see cref="OpensListItem"/> already ships — it answers on
    /// the marker shape, not on what the line turns out to be here — and it errs
    /// the same way, toward a repair withheld rather than a rewrite.</para>
    ///
    /// <para>Indentation is unbounded, where the spec allows at most three
    /// spaces, matching <see cref="OpensListItem"/> for a measured reason:
    /// "- item a +" / "    # h b tail" parses as a paragraph and a level-1
    /// HEADING inside the list item, so a three-column bound would answer false
    /// on a line that does open a heading. Unbounded costs a repair on a
    /// four-space-indented top-level line; that is the direction that cannot
    /// rewrite a file.</para>
    /// </summary>
    public static bool OpensLeafBlock(string line)
    {
        var index = SkipIndent(line);
        if (index >= line.Length)
        {
            return false;
        }

        var marker = line[index];

        if (marker == '#')
        {
            var hashes = CountRun(line, index, '#');
            return hashes <= 6 && IsMarkerFollower(line, index + hashes);
        }

        if (marker is not ('=' or '-' or '_' or '*'))
        {
            return false;
        }

        var run = CountRun(line, index, marker);
        var markers = run;
        var scan = index + run;
        while (scan < line.Length)
        {
            var character = line[scan];
            if (character == marker)
            {
                markers++;
            }
            else if (character is not (' ' or '\t' or '\r' or '\n'))
            {
                break;
            }

            scan++;
        }

        if (scan == line.Length)
        {
            // Nothing on the line but this one marker character and whitespace.
            if ((marker is '=' or '-') && markers == run)
            {
                return true;
            }

            return marker != '=' && markers >= 3;
        }

        // Content follows, so neither exact form applies and only the marker
        // shape is left to answer on.
        return marker != '=' && run >= 3 && IsMarkerFollower(line, index + run);
    }

    private static int CountRun(string line, int index, char value)
    {
        var run = 0;
        while (index + run < line.Length && line[index + run] == value)
        {
            run++;
        }

        return run;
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
    /// True when the line could open a list item. Checks the marker shape at ANY
    /// indentation (CommonMark allows at most three spaces) and does not try to
    /// tell a bullet from a thematic break ('- - -') or from a marker nested
    /// deeper than any list actually open, so it over-answers true by design.
    ///
    /// <para>What over-answering COSTS depends on the consumer, and only one of
    /// the two directions is unconditionally safe. Through
    /// <see cref="OpensBlock"/> it is: more lines refused as continuations, and a
    /// refusal only withholds a repair, never rewrites anything. Through the
    /// container latch it leaves a line reported as NOT code, which is benign in
    /// the renderer and DESTRUCTIVE in the document-health analyzer — see the
    /// type remarks. It is accepted there only because the opposite direction
    /// swallows real mathematics that renders correctly today.</para>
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
