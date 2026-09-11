using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using MarkMello.Domain.Diagnostics;
using MarkMello.Presentation.Localization;

namespace MarkMello.Presentation.ViewModels;

/// <summary>
/// ONE row of the document-health review sheet, and one row is ONE DEFECT.
///
/// <para><see cref="Fixes"/> is the defect's whole minted repair list. The row offers no
/// way to take only part of it, so a delimiter pair and any control-byte repair inside the
/// same logical formula stay atomic.</para>
///
/// <para>Every line named by one of those opaque tokens is shown in
/// <see cref="ChangedLines"/> using the exact post-image returned by the Domain owner.
/// Only unchanged display-block body lines may be summarized.</para>
/// </summary>
public sealed partial class DocumentHealthReviewRow : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _onIncludedChanged;

    internal DocumentHealthReviewRow(
        MarkdownMathHealthResult pinnedResult,
        MarkdownMathDefect defect,
        ILocalizationService localization,
        Action onIncludedChanged)
    {
        ArgumentNullException.ThrowIfNull(pinnedResult);
        ArgumentNullException.ThrowIfNull(defect);
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _onIncludedChanged = onIncludedChanged ?? throw new ArgumentNullException(nameof(onIncludedChanged));

        if (defect.DelimiterFixes.Count == 0)
        {
            throw new ArgumentException(
                "A document-health review row requires the defect's delimiter fixes.",
                nameof(defect));
        }

        if (!pinnedResult.Defects.Any(candidate => ReferenceEquals(candidate, defect)))
        {
            throw new ArgumentException(
                "A document-health review row requires a defect owned by the pinned result.",
                nameof(defect));
        }

        LineNumber = defect.LineNumber;
        Fixes = defect.DelimiterFixes;

        var repairedSource = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(pinnedResult, Fixes);
        var pinnedLines = pinnedResult.SourceText.Split('\n');
        var repairedLines = repairedSource.Split('\n');
        if (pinnedLines.Length != repairedLines.Length)
        {
            throw new ArgumentException(
                "A document-health review repair must preserve the source line count.",
                nameof(defect));
        }

        var changedLineIndexes = Fixes
            .Select(fix => fix.LineIndex)
            .Distinct()
            .OrderBy(static index => index)
            .ToArray();
        var changedLines = new List<DocumentHealthReviewPreviewLine>(changedLineIndexes.Length);
        foreach (var lineIndex in changedLineIndexes)
        {
            var before = ReadLine(pinnedLines, lineIndex);
            var after = ReadLine(repairedLines, lineIndex);
            if (lineIndex < 0
                || lineIndex >= pinnedLines.Length
                || string.Equals(before, after, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "A document-health review repair must change its named source line.",
                    nameof(defect));
            }

            changedLines.Add(new DocumentHealthReviewPreviewLine(
                lineIndex + 1,
                EscapePreviewControls(before),
                EscapePreviewControls(after)));
        }

        ChangedLines = changedLines.ToArray();

        var openIndex = changedLineIndexes[0];
        var closeIndex = changedLineIndexes[^1];
        OpeningDelimiterSource = ReadLine(pinnedLines, openIndex);
        ClosingDelimiterSource = ReadLine(pinnedLines, closeIndex);

        var firstUnchangedBodyIndex = -1;
        var unchangedBodyLineCount = 0;
        for (var lineIndex = openIndex + 1; lineIndex < closeIndex; lineIndex++)
        {
            if (Array.BinarySearch(changedLineIndexes, lineIndex) >= 0)
            {
                continue;
            }

            if (firstUnchangedBodyIndex < 0)
            {
                firstUnchangedBodyIndex = lineIndex;
            }

            unchangedBodyLineCount++;
        }

        HasBodyLine = firstUnchangedBodyIndex >= 0;
        FirstBodyLineSource = HasBodyLine
            ? EscapePreviewControls(ReadLine(pinnedLines, firstUnchangedBodyIndex))
            : string.Empty;

        // "+ N more lines" counts what is NOT shown. The first body line is displayed, so
        // N is the remainder — which is also what keeps the three-line block (open, one
        // body, close) showing whole with no "+ 0 more lines" line under it.
        HiddenBodyLineCount = HasBodyLine ? unchangedBodyLineCount - 1 : 0;
    }

    /// <summary>1-based, the number the source editor's gutter shows.</summary>
    public int LineNumber { get; }

    /// <summary>
    /// The defect's WHOLE fix list. Included means all of these; excluded means none of
    /// them. There is deliberately no member that exposes one of them on its own.
    /// </summary>
    public IReadOnlyList<MarkdownDelimiterFix> Fixes { get; }

    /// <summary>
    /// Exact before/after source lines for every line this defect can change. Raw control
    /// characters are escaped for display; the pinned buffer and repair tokens stay raw.
    /// </summary>
    public IReadOnlyList<DocumentHealthReviewPreviewLine> ChangedLines { get; }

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
    /// and the exact before/after source. Role and checked-state come from the real
    /// <c>CheckBox</c>, so they are not restated here. The visual preview children are raw
    /// accessibility nodes, making this the single announced owner of their content.
    /// </summary>
    public string AutomationName
        => $"{LineLabel}. {_localization["DocumentHealthReviewRowAction"]} "
            + string.Join(
                "; ",
                ChangedLines.Select(line => $"{line.BeforeText} → {line.AfterText}"));

    internal void RaiseLocalizedBindings()
    {
        OnPropertyChanged(nameof(LineLabel));
        OnPropertyChanged(nameof(UnchangedLabel));
        OnPropertyChanged(nameof(MoreLinesLabel));
        OnPropertyChanged(nameof(AutomationName));
    }

    // Lines come from SourceText.Split('\n'), the same split the Domain line identities
    // use. One trailing CR is the CRLF terminator and is omitted from the line preview;
    // embedded CR bytes remain and are escaped below.
    private static string ReadLine(string[] lines, int index)
    {
        if (index < 0 || index >= lines.Length)
        {
            return string.Empty;
        }

        var line = lines[index];
        return line.EndsWith('\r') ? line[..^1] : line;
    }

    private static string EscapePreviewControls(string value)
        => value
            .Replace("\b", "\\u0008", StringComparison.Ordinal)
            .Replace("\v", "\\u000B", StringComparison.Ordinal)
            .Replace("\r", "\\u000D", StringComparison.Ordinal);
}

/// <summary>One exact source line before and after a single defect's repair.</summary>
public sealed record DocumentHealthReviewPreviewLine(
    int LineNumber,
    string BeforeText,
    string AfterText);
