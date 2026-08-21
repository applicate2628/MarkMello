using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarkMello.Domain;
using MarkMello.Domain.Diagnostics;

namespace MarkMello.Presentation.ViewModels;

/// <summary>
/// The delimiter review sheet — the reviewed editing path the report-only banner
/// deliberately does not have. The banner states that this document writes its display
/// formulas as <c>\[ … \]</c>; this surface lists each such block, lets the reader
/// exclude any of them, and replaces the delimiters of the ones that remain.
///
/// <para>THE ONE ACCESSOR. The pin, the comparison and the write are all
/// <c>EditorSession.SourceText</c>, and that is the load-bearing rule of this file. The
/// banner's own scan is computed from <see cref="Document"/><c>.Content</c> and is an
/// INVALID pin here: routing a write through <c>ApplyLoadedDocument</c> bumps
/// <c>EditorSessionViewModel.DocumentGeneration</c>, which is the exact discriminator
/// <c>EditWorkspaceView</c> reads to swap the whole <c>TextDocument</c> and DISCARD the
/// reader's undo history (the defect fixed in <c>07934af</c>). Pin one string and write
/// another and the staleness gate below passes while comparing the wrong string — a gate
/// that cannot fail is worse than no gate, because it is believed. So this surface runs
/// its OWN <c>Analyze</c> over the session buffer at open, compares against that same
/// buffer at apply, and writes through
/// <c>EditorSessionViewModel.ApplyInPlaceEditToBuffer</c>, which does not touch the
/// generation counter.</para>
///
/// <para>NOTHING HERE SAVES. The change lands as an unsaved buffer edit; Ctrl+S owns the
/// write to disk, exactly as the reading-mode task-checkbox channel already works. A
/// "replace and save" action would resurrect the whole disk-I/O failure class — read-only
/// files, locked files, permission denied — that <c>4af7ca5</c> removed from this surface.</para>
///
/// <para>NO TIMER. Every transition is a discrete user action or a discrete
/// <c>PropertyChanged</c> event.</para>
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>
    /// The exact text this sheet's rows were computed from, held as the analyzer's own
    /// result so the fixes and the text they index into cannot be carried apart.
    /// <c>MarkdownMathHealthResult.SourceText</c> is the caller's own string, so the
    /// comparison at apply time is ordinal string equality — exact, where a hash would
    /// admit collisions on a gate whose failure mode is erasing the reader's work.
    /// </summary>
    private MarkdownMathHealthResult? _documentHealthReviewPin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDocumentHealthReviewOpen))]
    [NotifyPropertyChangedFor(nameof(IsDocumentHealthReviewReviewing))]
    [NotifyPropertyChangedFor(nameof(IsDocumentHealthReviewStale))]
    [NotifyPropertyChangedFor(nameof(IsDocumentHealthReviewEmpty))]
    [NotifyPropertyChangedFor(nameof(IsWebViewOccludingModalOpen))]
    private DocumentHealthReviewState _documentHealthReviewState = DocumentHealthReviewState.Closed;

    /// <summary>
    /// One row per reportable defect, in ascending line order — the order
    /// <c>MarkdownMathHealthResult.Defects</c> guarantees, which is also the focus order
    /// the sheet needs.
    /// </summary>
    public ObservableCollection<DocumentHealthReviewRow> DocumentHealthReviewRows { get; } = new();

    public bool IsDocumentHealthReviewOpen
        => DocumentHealthReviewState != DocumentHealthReviewState.Closed;

    public bool IsDocumentHealthReviewReviewing
        => DocumentHealthReviewState == DocumentHealthReviewState.Reviewing;

    public bool IsDocumentHealthReviewStale
        => DocumentHealthReviewState == DocumentHealthReviewState.Stale;

    public bool IsDocumentHealthReviewEmpty
        => DocumentHealthReviewState == DocumentHealthReviewState.Empty;

    /// <summary>
    /// "A modal that must be seen THROUGH the WebView2's airspace is open." The single
    /// property <c>ApplicateWebMarkdownDocumentView.SyncWebViewAirspaceVisibility</c>
    /// reads to decide whether to park the native child window. The dirty prompt and this
    /// sheet are the two such modals; a second tracker beside that one would be a second
    /// half-owner of the same airspace rule.
    /// </summary>
    public bool IsWebViewOccludingModalOpen => IsDirtyPromptOpen || IsDocumentHealthReviewOpen;

    public int DocumentHealthReviewIncludedCount
    {
        get
        {
            var count = 0;
            foreach (var row in DocumentHealthReviewRows)
            {
                if (row.IsIncluded)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>
    /// True while at least one row is excluded, so the sheet can say the excluded blocks
    /// will remain BEFORE the reader applies. Said before rather than explained after: a
    /// reader who excludes four of twelve and then sees the banner re-appear would
    /// reasonably conclude the operation failed, when it is correctly reporting the four
    /// they kept.
    /// </summary>
    public bool ShowsDocumentHealthReviewResidue
        => IsDocumentHealthReviewReviewing
            && DocumentHealthReviewIncludedCount < DocumentHealthReviewRows.Count;

    public string DocumentHealthReviewLabel => _localization["DocumentHealthReview"];

    public string DocumentHealthReviewTitle => _localization["DocumentHealthReviewTitle"];

    public string DocumentHealthReviewLede => _localization["DocumentHealthReviewLede"];

    public string DocumentHealthReviewResidueLabel => _localization["DocumentHealthReviewResidue"];

    public string DocumentHealthReviewCancelLabel => _localization["DocumentHealthReviewCancel"];

    public string DocumentHealthReviewCloseLabel => _localization["DocumentHealthReviewClose"];

    public string DocumentHealthReviewStaleLabel => _localization["DocumentHealthReviewStale"];

    public string DocumentHealthReviewRecheckLabel => _localization["DocumentHealthReviewRecheck"];

    public string DocumentHealthReviewEmptyLabel => _localization["DocumentHealthReviewEmpty"];

    /// <summary>
    /// The verb, then the live count as a parenthesised numeral OUTSIDE the localized
    /// string. A numeral after a fixed verb is not grammatical agreement in either
    /// language, which is what lets this surface carry a count at all.
    /// </summary>
    public string DocumentHealthReviewApplyLabel
        => $"{_localization["DocumentHealthReviewApply"]} ({DocumentHealthReviewIncludedCount})";

    /// <summary>
    /// A disabled control with no stated reason is a dead end for a screen-reader user,
    /// so at zero the accessible name says why rather than repeating "Replace (0)".
    /// </summary>
    public string DocumentHealthReviewApplyAutomationName
        => DocumentHealthReviewIncludedCount == 0
            ? _localization["DocumentHealthReviewApplyNoneSelected"]
            : DocumentHealthReviewApplyLabel;

    /// <summary>
    /// The recovery path, which genuinely differs by mode and must be stated rather than
    /// left for the reader to discover. Edit mode puts the change on the editor's own
    /// undo stack as one Ctrl+Z (the surgical-delta branch of
    /// <c>EditWorkspaceView.ApplySourceTextToEditor</c>). Reading mode has no per-change
    /// undo — its realtime history needs a directed DOM patch and there is no patch shape
    /// for "plain text becomes a rendered formula" — so recovery there is to close the
    /// document without saving, which restores the persisted baseline.
    /// </summary>
    public string DocumentHealthReviewNoSaveLabel
        => _localization[IsEditMode
            ? "DocumentHealthReviewNoSaveEdit"
            : "DocumentHealthReviewNoSaveReading"];

    /// <summary>
    /// Open the sheet over the CURRENT session buffer. Available in reading mode and in
    /// edit mode alike: forcing a mode switch on a reader who opened a document to read
    /// it, in order to accept a change whose only purpose is to make the document
    /// readable, is not a trade worth making.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenDocumentHealthReview))]
    private void OpenDocumentHealthReview()
    {
        if (_document is not { } current)
        {
            return;
        }

        // Materialize the buffer owner FIRST, so the accessor the pin comes from is the
        // accessor the write goes to. The lazy, preview-deferred session is the same one
        // the reading-mode task-checkbox channel uses, seeded from the current in-memory
        // content so the edit that may follow reads as dirty.
        EnsureInPlaceEditorSession(current);
        if (EditorSession is not { } session)
        {
            return;
        }

        BuildDocumentHealthReview(session.SourceText);
    }

    private bool CanOpenDocumentHealthReview()
        => IsDocumentHealthBannerVisible
            && !IsDirtyPromptOpen
            && !HasOpenOverlay
            && DocumentHealthReviewState == DocumentHealthReviewState.Closed;

    /// <summary>Dismiss without writing anything, from every open state.</summary>
    [RelayCommand]
    private void CancelDocumentHealthReview() => CloseDocumentHealthReviewCore();

    /// <summary>
    /// Re-run the scan against the current buffer and rebuild the rows, all included.
    /// Exclusions do NOT survive: the rows are different rows now, and carrying a
    /// checkbox across a re-scan would be the rebase this surface refuses, wearing a
    /// checkbox.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRecheckDocumentHealthReview))]
    private void RecheckDocumentHealthReview()
    {
        if (DocumentHealthReviewState != DocumentHealthReviewState.Stale
            || EditorSession is not { } session)
        {
            return;
        }

        BuildDocumentHealthReview(session.SourceText);
    }

    private bool CanRecheckDocumentHealthReview()
        => DocumentHealthReviewState == DocumentHealthReviewState.Stale && EditorSession is not null;

    /// <summary>
    /// Replace the delimiters of every included block, or refuse and say so.
    ///
    /// <para>The ordinal comparison below is the SINGLE owner of admissibility: it is the
    /// only thing here that can refuse a write, and it compares the accessor the pin came
    /// from against the accessor the write goes to. It is not a nicety about diffs.
    /// <c>ApplyDelimiterFixes</c> derives its output from the PINNED text, so writing that
    /// output over a buffer that moved does not conflict with the reader's intervening
    /// edits — it erases them wholesale, silently.</para>
    ///
    /// <para>Measured, and worth stating rather than leaving to be rediscovered: on a
    /// single UI thread this comparison is not reached by any sequence a test can
    /// construct. Every buffer move raises <c>SourceText</c>, so
    /// <see cref="NoteDocumentHealthReviewBufferMoved"/> has already taken the sheet out of
    /// the reviewing state before the reader can press anything. What it guards is the
    /// window between the press and this method running, and the case where a future
    /// change breaks or removes that observer — which is exactly why admissibility lives
    /// here, at the boundary that owns the write, and not in the code that owns the
    /// display.</para>
    ///
    /// <para>No <c>catch</c>. <c>ApplyDelimiterFixes</c> throws exactly one thing — an
    /// <see cref="ArgumentException"/> for a fix the pinned result did not mint — and the
    /// rows' only source of fixes IS that result, so it is unreachable here. Wrapping it
    /// would convert a loud programming error into a silent one.</para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanApplyDocumentHealthReview))]
    private void ApplyDocumentHealthReview()
    {
        if (DocumentHealthReviewState != DocumentHealthReviewState.Reviewing
            || _documentHealthReviewPin is not { } pin
            || EditorSession is not { } session)
        {
            return;
        }

        if (!string.Equals(session.SourceText, pin.SourceText, StringComparison.Ordinal))
        {
            EnterDocumentHealthReviewStale();
            return;
        }

        var chosen = new List<MarkdownDelimiterFix>();
        foreach (var row in DocumentHealthReviewRows)
        {
            if (!row.IsIncluded)
            {
                continue;
            }

            // The WHOLE fix list, never part of it. Half a block leaves an unmatched $$
            // that swallows the content after it.
            foreach (var fix in row.Fixes)
            {
                chosen.Add(fix);
            }
        }

        if (chosen.Count == 0)
        {
            return;
        }

        var updated = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(pin, chosen);
        var wasReadingMode = !IsEditMode;

        // Close BEFORE the write. The write moves the buffer off the pin, and the
        // staleness observer would otherwise see its own apply as a document that moved
        // underneath it and flash S-STALE on a sheet that is about to close anyway.
        CloseDocumentHealthReviewCore();

        session.ApplyInPlaceEditToBuffer(updated);

        if (wasReadingMode && _document is { } current)
        {
            // Reading mode has to REBUILD the rendered surface — the whole point of the
            // change is that this text now renders as formulas, and unlike the
            // task-checkbox channel the DOM does not already show the new state. So this
            // publishes through the Document setter and accepts its cost: a full cold
            // re-render, and with it the scroll reset. Edit mode does not come through
            // here — the editor takes the surgical-delta branch off the SourceText event
            // above, which preserves the caret, the scroll offset and the undo stack, and
            // moving the reader would be a regression on the mode that got it right.
            Document = new MarkdownSource(current.Path, current.FileName, updated);
        }
    }

    private bool CanApplyDocumentHealthReview()
        => DocumentHealthReviewState == DocumentHealthReviewState.Reviewing
            && DocumentHealthReviewIncludedCount > 0;

    /// <summary>
    /// The sheet must not display a lie while it waits for the gate. Called from the
    /// single existing subscription to the session's <c>PropertyChanged</c>, so this adds
    /// no second observer and no second lifetime to get wrong.
    /// <para>
    /// This is NOT a second gate and not defence in depth. It cannot admit anything — it
    /// has no path to the write — and removing it would change what the reader sees,
    /// never what gets written.
    /// </para>
    /// </summary>
    private void NoteDocumentHealthReviewBufferMoved()
    {
        if (DocumentHealthReviewState != DocumentHealthReviewState.Reviewing
            || _documentHealthReviewPin is not { } pin
            || EditorSession is not { } session
            || string.Equals(session.SourceText, pin.SourceText, StringComparison.Ordinal))
        {
            return;
        }

        EnterDocumentHealthReviewStale();
    }

    /// <summary>
    /// A different session owns the buffer now, so the pin describes a document this
    /// surface is no longer looking at. Nothing was written.
    /// </summary>
    private void NoteDocumentHealthReviewSessionReplaced() => CloseDocumentHealthReviewCore();

    private void BuildDocumentHealthReview(string sourceText)
    {
        var result = MarkdownMathHealthAnalyzer.Analyze(sourceText);
        var lines = sourceText.Split('\n');

        _documentHealthReviewPin = result;
        DocumentHealthReviewRows.Clear();
        foreach (var defect in result.Defects)
        {
            // IsReportable is the banner's rule, reused rather than restated: the sheet
            // offers precisely the set the banner reports, so there is no second opinion
            // about what is worth showing. Every member of that set carries two fixes.
            if (IsReportable(defect))
            {
                DocumentHealthReviewRows.Add(new DocumentHealthReviewRow(
                    defect,
                    lines,
                    _localization,
                    OnDocumentHealthReviewRowIncludedChanged));
            }
        }

        DocumentHealthReviewState = DocumentHealthReviewRows.Count == 0
            ? DocumentHealthReviewState.Empty
            : DocumentHealthReviewState.Reviewing;
        RaiseDocumentHealthReviewBindings();
    }

    private void EnterDocumentHealthReviewStale()
    {
        DocumentHealthReviewRows.Clear();
        DocumentHealthReviewState = DocumentHealthReviewState.Stale;
        RaiseDocumentHealthReviewBindings();
    }

    private void CloseDocumentHealthReviewCore()
    {
        if (DocumentHealthReviewState == DocumentHealthReviewState.Closed
            && DocumentHealthReviewRows.Count == 0
            && _documentHealthReviewPin is null)
        {
            return;
        }

        _documentHealthReviewPin = null;
        DocumentHealthReviewRows.Clear();
        DocumentHealthReviewState = DocumentHealthReviewState.Closed;
        RaiseDocumentHealthReviewBindings();
    }

    private void OnDocumentHealthReviewRowIncludedChanged() => RaiseDocumentHealthReviewBindings();

    private void RaiseDocumentHealthReviewBindings()
    {
        OnPropertyChanged(nameof(DocumentHealthReviewIncludedCount));
        OnPropertyChanged(nameof(ShowsDocumentHealthReviewResidue));
        OnPropertyChanged(nameof(DocumentHealthReviewApplyLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewApplyAutomationName));
        OpenDocumentHealthReviewCommand.NotifyCanExecuteChanged();
        ApplyDocumentHealthReviewCommand.NotifyCanExecuteChanged();
        RecheckDocumentHealthReviewCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Language-dependent only; a document scan cannot change these, so the
    /// language-change refresh in MainWindowViewModel.Localization.cs is their single
    /// owner. The rows carry their own localized text and are refreshed with them.
    /// </summary>
    private void RefreshDocumentHealthReviewTexts()
    {
        OnPropertyChanged(nameof(DocumentHealthReviewLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewTitle));
        OnPropertyChanged(nameof(DocumentHealthReviewLede));
        OnPropertyChanged(nameof(DocumentHealthReviewResidueLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewCancelLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewCloseLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewStaleLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewRecheckLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewEmptyLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewNoSaveLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewApplyLabel));
        OnPropertyChanged(nameof(DocumentHealthReviewApplyAutomationName));

        foreach (var row in DocumentHealthReviewRows)
        {
            row.RaiseLocalizedBindings();
        }
    }
}
