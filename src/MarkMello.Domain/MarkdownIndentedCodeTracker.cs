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
/// <para>The tracker is a bounded CommonMark classifier, not a generic parser.
/// It records list-item content columns, applies the code threshold four columns
/// beyond the active content column, expands tabs at four-column stops, and
/// preserves blank lines in an active code block. A line may enter code only at
/// document start or after a blank line, so code never interrupts a paragraph.
/// Valid list markers establish frames only when their paragraph-interruption
/// rules permit it; malformed or over-indented marker-like text remains ordinary
/// payload until the code threshold classifies it.</para>
///
/// <para>The R45 structural-boundary set is intentionally limited to ATX
/// headings and block quotes. Other CommonMark leaf and container forms are not
/// a guarantee of this tracker.</para>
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

    private readonly List<ListFrame> _listFrames = [];

    private int? _activeCodeThreshold;
    private bool _previousLineWasBlank;
    private bool _sawAnyLine;
    private bool _paragraphOpen;

    /// <summary>
    /// Advances the tracker by one line and reports whether THAT line is inside
    /// an indented code block. Must be called exactly once per line, in source
    /// order — the answer depends on every line offered before it.
    /// </summary>
    public bool IsInsideCodeBlock(string line)
    {
        var prefix = AnalyzePrefix(line);
        if (prefix.IsBlank)
        {
            _previousLineWasBlank = true;
            _paragraphOpen = false;
            _sawAnyLine = true;
            return _activeCodeThreshold is not null;
        }

        if (_activeCodeThreshold is { } activeThreshold)
        {
            if (prefix.IndentColumns >= activeThreshold)
            {
                FinishNonBlankLine();
                return true;
            }

            _activeCodeThreshold = null;
        }

        if (TryFindStructuralBoundary(line, prefix, out var structuralBase))
        {
            RetireFramesDeeperThan(structuralBase);
            _paragraphOpen = false;
            FinishNonBlankLine();
            return false;
        }

        var hasCandidate = TryFindListCandidate(line, prefix, out var candidate);
        if (_paragraphOpen)
        {
            if (hasCandidate && candidate.CanInterruptParagraph)
            {
                CommitListCandidate(candidate);
            }

            FinishNonBlankLine();
            return false;
        }

        if (_previousLineWasBlank)
        {
            if (hasCandidate)
            {
                RetireFramesDeeperThan(candidate.BaseColumn);
            }
            else
            {
                RetireFramesForOutdent(prefix.IndentColumns);
            }
        }

        var codeThreshold = _listFrames.Count == 0
            ? CodeIndentColumns
            : _listFrames[^1].ContentColumn + CodeIndentColumns;
        if ((_previousLineWasBlank || !_sawAnyLine) && prefix.IndentColumns >= codeThreshold)
        {
            _activeCodeThreshold = codeThreshold;
            FinishNonBlankLine();
            return true;
        }

        if (hasCandidate)
        {
            CommitListCandidate(candidate);
        }
        else
        {
            _paragraphOpen = true;
        }

        FinishNonBlankLine();
        return false;
    }

    private void FinishNonBlankLine()
    {
        _previousLineWasBlank = false;
        _sawAnyLine = true;
    }

    private bool TryFindStructuralBoundary(string line, LinePrefix prefix, out int baseColumn)
    {
        if (prefix.FirstContentIndex < line.Length
            && line[prefix.FirstContentIndex] is ('#' or '>')
            && TrySelectCandidateBase(prefix.IndentColumns, out baseColumn))
        {
            return IsAtxHeading(line, prefix.FirstContentIndex) || IsBlockQuote(line, prefix.FirstContentIndex);
        }

        baseColumn = 0;
        return false;
    }

    private bool TryFindListCandidate(string line, LinePrefix prefix, out ListCandidate candidate)
    {
        if (prefix.FirstContentIndex < line.Length
            && (line[prefix.FirstContentIndex] is '-' or '+' or '*' || char.IsAsciiDigit(line[prefix.FirstContentIndex]))
            && TrySelectCandidateBase(prefix.IndentColumns, out var baseColumn))
        {
            return TryReadListMarker(line, prefix, baseColumn, out candidate);
        }

        candidate = default;
        return false;
    }

    private bool TrySelectCandidateBase(int indentColumns, out int baseColumn)
    {
        for (var i = _listFrames.Count - 1; i >= 0; i--)
        {
            var frameColumn = _listFrames[i].ContentColumn;
            if (indentColumns >= frameColumn && indentColumns - frameColumn < CodeIndentColumns)
            {
                baseColumn = frameColumn;
                return true;
            }
        }

        if (indentColumns < CodeIndentColumns)
        {
            baseColumn = 0;
            return true;
        }

        baseColumn = 0;
        return false;
    }

    private void RetireFramesForOutdent(int indentColumns)
    {
        while (_listFrames.Count > 0 && indentColumns < _listFrames[^1].ContentColumn)
        {
            _listFrames.RemoveAt(_listFrames.Count - 1);
        }
    }

    private void RetireFramesDeeperThan(int baseColumn)
    {
        while (_listFrames.Count > 0 && _listFrames[^1].ContentColumn > baseColumn)
        {
            _listFrames.RemoveAt(_listFrames.Count - 1);
        }
    }

    private void CommitListCandidate(ListCandidate candidate)
    {
        RetireFramesDeeperThan(candidate.BaseColumn);
        _listFrames.Add(new ListFrame(candidate.ContentColumn));
        _paragraphOpen = candidate.HasNonBlankContent;
    }

    private static bool TryReadListMarker(
        string line,
        LinePrefix prefix,
        int baseColumn,
        out ListCandidate candidate)
    {
        candidate = default;
        var markerIndex = prefix.FirstContentIndex;
        if (markerIndex >= line.Length)
        {
            return false;
        }

        var index = markerIndex;
        var ordered = false;
        var startNumber = 0;
        if (line[index] is '-' or '+' or '*')
        {
            index++;
        }
        else
        {
            var digits = 0;
            while (index + digits < line.Length && char.IsAsciiDigit(line[index + digits]))
            {
                digits++;
            }

            if (digits is 0 or > 9 || index + digits >= line.Length || line[index + digits] is not ('.' or ')'))
            {
                return false;
            }

            ordered = true;
            startNumber = int.Parse(line.AsSpan(index, digits), System.Globalization.CultureInfo.InvariantCulture);
            index += digits + 1;
        }

        if (index < line.Length && line[index] is not (' ' or '\t' or '\r' or '\n'))
        {
            return false;
        }

        var contentColumn = prefix.IndentColumns + (index - markerIndex);
        var paddingColumns = 0;
        while (index < line.Length && line[index] is ' ' or '\t')
        {
            paddingColumns += line[index] == '\t'
                ? TabStopColumns - ((contentColumn + paddingColumns) % TabStopColumns)
                : 1;
            index++;
        }

        if (paddingColumns > CodeIndentColumns)
        {
            return false;
        }

        var hasNonBlankContent = index < line.Length && line[index] is not ('\r' or '\n');
        candidate = new ListCandidate(
            baseColumn,
            contentColumn + (paddingColumns == 0 ? 1 : paddingColumns),
            ordered,
            startNumber,
            hasNonBlankContent);
        return true;
    }

    private static bool IsAtxHeading(string line, int markerIndex)
    {
        if (markerIndex >= line.Length || line[markerIndex] != '#')
        {
            return false;
        }

        var hashes = CountRun(line, markerIndex, '#');
        return hashes <= 6 && IsMarkerFollower(line, markerIndex + hashes);
    }

    private static bool IsBlockQuote(string line, int markerIndex)
        => markerIndex < line.Length && line[markerIndex] == '>';

    private readonly record struct ListFrame(int ContentColumn);

    private readonly record struct LinePrefix(bool IsBlank, int IndentColumns, int FirstContentIndex);

    private readonly record struct ListCandidate(
        int BaseColumn,
        int ContentColumn,
        bool IsOrdered,
        int StartNumber,
        bool HasNonBlankContent)
    {
        public bool CanInterruptParagraph => HasNonBlankContent && (!IsOrdered || StartNumber == 1);
    }

    /// <summary>
    /// True when <paramref name="line"/> has a list-item or block-quote opener.
    /// This stateless shape predicate is shared with the health analyzer's
    /// wrap-join rule; it is deliberately separate from this tracker's
    /// stateful, bounded CommonMark code classification.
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
    /// <para>The shape predicate remains deliberately conservative for its
    /// wrap-join consumer; the list-frame classifier does not use it.</para>
    /// </summary>
    public static bool OpensBlock(string line)
        => OpensListItem(line) || OpensBlockQuote(line);

    /// <summary>
    /// True when <paramref name="line"/> opens a LEAF block — an ATX heading, a
    /// setext heading underline, or a thematic break. Stateless.
    ///
    /// <para>SEPARATE FROM <see cref="OpensBlock"/> ON PURPOSE. The health
    /// analyzer's wrap-join needs to distinguish its container and leaf block
    /// shapes, while the bounded tracker owns only its R45 code decision.</para>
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

    private static LinePrefix AnalyzePrefix(string line)
    {
        var columns = 0;
        var index = 0;
        while (index < line.Length)
        {
            var character = line[index];
            if (character == ' ')
            {
                columns++;
            }
            else if (character == '\t')
            {
                columns += TabStopColumns - (columns % TabStopColumns);
            }
            else if (character is '\r' or '\n')
            {
                index++;
                continue;
            }
            else
            {
                return new LinePrefix(IsBlank: false, columns, index);
            }

            index++;
        }

        return new LinePrefix(IsBlank: true, columns, line.Length);
    }

    private static bool OpensBlockQuote(string line)
    {
        var index = SkipIndent(line);
        return index < line.Length && line[index] == '>';
    }

    /// <summary>
    /// True when the line has a list-item marker shape for
    /// <see cref="OpensBlock"/>'s conservative wrap-join predicate. The stateful
    /// R45 classifier uses <see cref="TryReadListMarker"/> instead, because it
    /// must also account for content columns and paragraph interruption.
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
