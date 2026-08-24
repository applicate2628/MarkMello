using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using MarkMello.Domain.Diagnostics;
using MarkMello.Presentation.Localization;

namespace MarkMello.Presentation.ViewModels;

/// <summary>
/// ONE row of the delimiter review sheet, and one row is ONE DEFECT — a whole
/// <c>\[ … \]</c> block — never one delimiter line.
///
/// <para>The atomicity is measured, not preferred. A reportable defect mints exactly two
/// fixes, its opening and its closing delimiter line, and applying one of them leaves the
/// document holding an unmatched <c>$$</c>: measured on a synthetic two-block document,
/// eight rendered blocks became four, with a formula, two headings and a paragraph
/// swallowed into one code block and the rendered order no longer matching the source.
/// <see cref="MarkdownMathHealthAnalyzer.ApplyDelimiterFixes"/> now refuses such a
/// selection outright — this row model exists so the selection is never CONSTRUCTED in
/// the first place. <see cref="Fixes"/> is therefore the defect's whole fix list and this
/// type offers no way to take part of it.</para>
///
/// <para>What the row must make visible is that the BODY is untouched, and it is made
/// visible structurally rather than by a reassuring sentence: the changed lines are
/// exactly the first and the last, always, because those are the only two lines a
/// reportable defect names. That is what makes the elided middle provably lossless — the
/// summary can never hide a changed line.</para>
/// </summary>
public sealed partial class DocumentHealthReviewRow : ObservableObject
{
    /// <summary>
    /// What the delimiter lines become. A constant, and true for this defect shape by
    /// construction: the multi-line branch of the scanner only mints a defect when the
    /// opening line trims to exactly <c>\[</c> and the closing line to exactly <c>\]</c>,
    /// so replacing the delimiter leaves the line's own indentation and nothing else.
    /// </summary>
    public const string ReplacementDelimiter = "$$";

    private readonly ILocalizationService _localization;
    private readonly Action _onIncludedChanged;

    internal DocumentHealthReviewRow(
        MarkdownMathDefect defect,
        IReadOnlyList<string> pinnedLines,
        ILocalizationService localization,
        Action onIncludedChanged)
    {
        ArgumentNullException.ThrowIfNull(defect);
        ArgumentNullException.ThrowIfNull(pinnedLines);
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _onIncludedChanged = onIncludedChanged ?? throw new ArgumentNullException(nameof(onIncludedChanged));

        if (defect.DelimiterFixes.Count == 0)
        {
            throw new ArgumentException(
                "A document-health review row requires the defect's delimiter fixes.",
                nameof(defect));
        }

        LineNumber = defect.LineNumber;
        Fixes = defect.DelimiterFixes;

        // The extent comes from the fixes themselves, not from JoinedLineCount: the two
        // indices ARE the delimiter lines, so the body is exactly what lies between them
        // and needs no second derivation to disagree with.
        var openIndex = Fixes[0].LineIndex;
        var closeIndex = Fixes[Fixes.Count - 1].LineIndex;
        OpeningDelimiterSource = ReadLine(pinnedLines, openIndex);
        ClosingDelimiterSource = ReadLine(pinnedLines, closeIndex);

        var bodyLineCount = closeIndex - openIndex - 1;
        HasBodyLine = bodyLineCount > 0;
        FirstBodyLineSource = HasBodyLine ? ReadLine(pinnedLines, openIndex + 1) : string.Empty;

        // "+ N more lines" counts what is NOT shown. The first body line is displayed, so
        // N is the remainder — which is also what keeps the three-line block (open, one
        // body, close) showing whole with no "+ 0 more lines" line under it.
        HiddenBodyLineCount = HasBodyLine ? bodyLineCount - 1 : 0;
    }

    /// <summary>1-based, the number the source editor's gutter shows.</summary>
    public int LineNumber { get; }

    /// <summary>
    /// The defect's WHOLE fix list. Included means all of these; excluded means none of
    /// them. There is deliberately no member that exposes one of them on its own.
    /// </summary>
    public IReadOnlyList<MarkdownDelimiterFix> Fixes { get; }

    /// <summary>The opening delimiter line, verbatim, with its original indentation.</summary>
    public string OpeningDelimiterSource { get; }

    /// <summary>The closing delimiter line, verbatim.</summary>
    public string ClosingDelimiterSource { get; }

    /// <summary>The first body line, verbatim, or empty when the block has no body.</summary>
    public string FirstBodyLineSource { get; }

    public bool HasBodyLine { get; }

    /// <summary>Body lines beyond the first — the ones the row elides.</summary>
    public int HiddenBodyLineCount { get; }

    public bool HasHiddenBodyLines => HiddenBodyLineCount > 0;

    [ObservableProperty]
    private bool _isIncluded = true;

    partial void OnIsIncludedChanged(bool value) => _onIncludedChanged();

    /// <summary>
    /// "Line" and the numeral as two pieces rather than one <c>{0}</c> string. The count
    /// never enters a localized sentence on this surface — the rule the shipped banner
    /// established and the reason it carries no count at all.
    /// </summary>
    public string LineLabel => $"{_localization["DocumentHealthReviewRowLine"]} {LineNumber}";

    public string UnchangedLabel => _localization["DocumentHealthReviewUnchanged"];

    /// <summary>
    /// The elided-body line, and the ONE string on this surface that takes a count — so
    /// the one that needs the three Russian forms a single substitution string cannot
    /// express. <see cref="LocalizedPluralForm"/> owns the choice between them.
    /// </summary>
    public string MoreLinesLabel
        => _localization.Format(
            LocalizedPluralForm.Select(_localization.EffectiveLanguage, HiddenBodyLineCount) switch
            {
                PluralForm.One => "DocumentHealthReviewMoreLinesOne",
                PluralForm.Few => "DocumentHealthReviewMoreLinesFew",
                _ => "DocumentHealthReviewMoreLinesMany",
            },
            HiddenBodyLineCount);

    /// <summary>
    /// The whole row as one sentence for assistive technology: which line, what changes,
    /// and that the formula does not. Role and checked-state come from the real
    /// <c>CheckBox</c>, so they are not restated here.
    /// </summary>
    public string AutomationName
        => $"{LineLabel}. {_localization["DocumentHealthReviewRowAction"]}";

    internal void RaiseLocalizedBindings()
    {
        OnPropertyChanged(nameof(LineLabel));
        OnPropertyChanged(nameof(UnchangedLabel));
        OnPropertyChanged(nameof(MoreLinesLabel));
        OnPropertyChanged(nameof(AutomationName));
    }

    // Lines come from SourceText.Split('\n'), the same split ApplyDelimiterFixes indexes
    // into, so a CRLF document leaves a trailing '\r' on every line. It is stripped for
    // DISPLAY only; nothing here feeds the write, which works from the pinned text.
    private static string ReadLine(IReadOnlyList<string> lines, int index)
        => index >= 0 && index < lines.Count ? lines[index].TrimEnd('\r') : string.Empty;
}
