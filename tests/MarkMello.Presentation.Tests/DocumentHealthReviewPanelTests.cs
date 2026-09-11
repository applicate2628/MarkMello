using System.Reflection;
using MarkMello.Application.Abstractions;
using MarkMello.Application.UseCases;
using MarkMello.Domain;
using MarkMello.Domain.Diagnostics;
using MarkMello.Infrastructure.Markdown;
using MarkMello.Presentation.Localization;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Tests;

/// <summary>
/// The delimiter review sheet: what it offers, what it refuses, and what it writes.
///
/// <para>The fixture below is MEASURED, not assumed. Run against the shipped analyzer it
/// yields exactly five defects — two reportable multi-line <c>\[</c> blocks at lines 5 and
/// 11 minting fixes [4,6] and [10,14], one single-line <c>\[ … \]</c> at 19, one
/// hard-wrapped inline span at 21, and one unterminated <c>\[</c> at 24 — so every clause
/// of the reportability rule has a live counter-example in one document, and a widening of
/// that rule turns these tests red rather than passing them differently.</para>
///
/// <para>Two properties carry most of this file. The FIRST is the one accessor: the pin,
/// the comparison and the write are all <c>EditorSession.SourceText</c>. Pinning
/// <c>Document.Content</c> instead would make the staleness gate compare the wrong string
/// while still passing, and route the write through <c>ApplyLoadedDocument</c>, whose
/// generation bump destroys the reader's undo history. The SECOND is atomicity: a row is a
/// defect, and the chosen set always contains both of an included row's fixes or neither.
/// Half a block leaves an unmatched <c>$$</c> that swallows the rest of the document.</para>
/// </summary>
public sealed class DocumentHealthReviewPanelTests
{
    private const string FixtureDocument =
        "# Title\n"
        + "\n"
        + "Intro paragraph.\n"
        + "\n"
        + "\\[\n"
        + "E = mc^2\n"
        + "\\]\n"
        + "\n"
        + "## Section two\n"
        + "\n"
        + "\\[\n"
        + "a = 1\n"
        + "b = 2\n"
        + "c = 3\n"
        + "\\]\n"
        + "\n"
        + "## Section three\n"
        + "\n"
        + "\\[OCR unreadable: fragment\\]\n"
        + "\n"
        + "Note $a =\n"
        + "b$ tail\n"
        + "\n"
        + "\\[\n"
        + "never closed\n"
        + "\n"
        + "End.\n";

    private const string RepairableRangeDocument =
        "Left (x=1), right (y=2).\n"
        + "| 12 | (R = {\rm A) |\n"
        + "A \beta, B \varepsilon, C {\rm D\n";

    // ---- What becomes a row -----------------------------------------------------------

    [Fact]
    public async Task ReviewPanelOffersOnlyMultiLineLatexBlocks()
    {
        var harness = await OpenFixtureAsync();

        // The control: the analyzer really does report all four shapes in this fixture, so
        // the two rows below are the SHEET's ruling and not the detector going quiet.
        var everyDefect = MarkdownMathHealthAnalyzer.Analyze(FixtureDocument).Defects;
        Assert.Equal(5, everyDefect.Count);
        Assert.Contains(everyDefect, d => d.Kind == MarkdownMathDefectKind.WrappedInlineMath);
        Assert.Contains(
            everyDefect,
            d => d.Kind == MarkdownMathDefectKind.LatexDisplayMath && d.JoinedLineCount == 1);

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);
        Assert.Equal([5, 11], harness.ViewModel.DocumentHealthReviewRows.Select(r => r.LineNumber));
    }

    [Fact]
    public async Task ADocumentWithNoReportableBlockRaisesNoBannerAndNoReachableSheet()
    {
        var harness = CreateHarness();
        var path = TempPath("health-review-unreportable.md");
        const string content = "Note $a =\nb$ tail\n\n\\[OCR unreadable: fragment\\]\n";
        harness.Loader.Sources[path] = new MarkdownSource(path, Path.GetFileName(path), content);

        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();

        Assert.False(harness.ViewModel.IsDocumentHealthBannerVisible);
        Assert.False(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));
    }

    [Fact]
    public void RepairableRangeKindsAreReportableOnlyWhenTheyCarryFixes()
    {
        var result = MarkdownMathHealthAnalyzer.Analyze("(x=1) and \beta\n");

        Assert.Collection(
            result.Defects,
            defect =>
            {
                Assert.Equal(MarkdownMathDefectKind.BareParenthesizedInlineMath, defect.Kind);
                Assert.True(IsReportable(defect));
            },
            defect =>
            {
                Assert.Equal(MarkdownMathDefectKind.CorruptedLatexCommandEscape, defect.Kind);
                Assert.True(IsReportable(defect));
            });

        foreach (var kind in new[]
        {
            MarkdownMathDefectKind.BareParenthesizedInlineMath,
            MarkdownMathDefectKind.CorruptedLatexCommandEscape,
        })
        {
            Assert.False(IsReportable(new MarkdownMathDefect(
                kind,
                LineNumber: 1,
                JoinedLineCount: 1,
                HasKnownCorrection: true)));
        }
    }

    [Fact]
    public async Task RowShowsBothDelimitersTheFirstBodyLineAndElidesTheRest()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var shortBlock = harness.ViewModel.DocumentHealthReviewRows[0];
        Assert.Equal("\\[", shortBlock.OpeningDelimiterSource);
        Assert.Equal("\\]", shortBlock.ClosingDelimiterSource);
        Assert.True(shortBlock.HasBodyLine);
        Assert.Equal("E = mc^2", shortBlock.FirstBodyLineSource);
        // Three lines (open, one body, close) show whole: nothing is hidden, so nothing
        // may claim to be.
        Assert.Equal(0, shortBlock.HiddenBodyLineCount);
        Assert.False(shortBlock.HasHiddenBodyLines);

        var longBlock = harness.ViewModel.DocumentHealthReviewRows[1];
        Assert.Equal("a = 1", longBlock.FirstBodyLineSource);
        Assert.Equal(2, longBlock.HiddenBodyLineCount);
        Assert.True(longBlock.HasHiddenBodyLines);
        Assert.Equal("+ 2 more lines, unchanged", longBlock.MoreLinesLabel);

        // The elision is provably lossless: the two lines a reportable defect names are
        // its first and its last, both of which the row shows verbatim.
        foreach (var row in harness.ViewModel.DocumentHealthReviewRows)
        {
            Assert.Equal(2, row.Fixes.Count);
            Assert.Equal(row.LineNumber, row.Fixes[0].LineNumber);
        }
    }

    [Fact]
    public async Task RowsPreviewEachExactRangeRepairAndEscapeRawControls()
    {
        var harness = await OpenRepairableRangesAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var rows = harness.ViewModel.DocumentHealthReviewRows;
        Assert.Equal(6, rows.Count);

        Assert.Equal(
            new PreviewProjection(1, "Left (x=1), right (y=2).", "Left $x=1$, right (y=2)."),
            Assert.Single(PreviewLines(rows[0])));
        Assert.Equal(
            new PreviewProjection(1, "Left (x=1), right (y=2).", "Left (x=1), right $y=2$."),
            Assert.Single(PreviewLines(rows[1])));
        Assert.Equal(
            new PreviewProjection(2, "| 12 | (R = {\\u000Dm A) |", "| 12 | $R = {\\rm A$ |"),
            Assert.Single(PreviewLines(rows[2])));

        const string allControls = "A \\u0008eta, B \\u000Barepsilon, C {\\u000Dm D";
        Assert.Equal(
            new PreviewProjection(3, allControls, "A \\beta, B \\u000Barepsilon, C {\\u000Dm D"),
            Assert.Single(PreviewLines(rows[3])));
        Assert.Equal(
            new PreviewProjection(3, allControls, "A \\u0008eta, B \\varepsilon, C {\\u000Dm D"),
            Assert.Single(PreviewLines(rows[4])));
        Assert.Equal(
            new PreviewProjection(3, allControls, "A \\u0008eta, B \\u000Barepsilon, C {\\rm D"),
            Assert.Single(PreviewLines(rows[5])));

        Assert.All(
            rows.SelectMany(PreviewLines),
            preview =>
            {
                Assert.DoesNotContain('\b', preview.BeforeText);
                Assert.DoesNotContain('\v', preview.BeforeText);
                Assert.DoesNotContain('\r', preview.BeforeText);
                Assert.DoesNotContain('\b', preview.AfterText);
                Assert.DoesNotContain('\v', preview.AfterText);
                Assert.DoesNotContain('\r', preview.AfterText);
            });
    }

    [Fact]
    public async Task SelectingOneSameLineRowChangesOnlyThatDefectsRangeWithoutSaving()
    {
        var harness = await OpenRepairableRangesAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        foreach (var row in harness.ViewModel.DocumentHealthReviewRows)
        {
            row.IsIncluded = false;
        }

        harness.ViewModel.DocumentHealthReviewRows[1].IsIncluded = true;
        var session = harness.ViewModel.EditorSession!;
        var generationBefore = DocumentGeneration(session);

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(
            "Left (x=1), right $y=2$.\n"
            + "| 12 | (R = {\rm A) |\n"
            + "A \beta, B \varepsilon, C {\rm D\n",
            session.SourceText);
        Assert.Equal(generationBefore, DocumentGeneration(session));
        Assert.Empty(harness.DocumentSaver.Saves);
    }

    [Fact]
    public async Task RepairableRangeReviewGoesStaleAndRecheckRebuildsFromTheCurrentBuffer()
    {
        var harness = await OpenRepairableRangesAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer("Only (z=3).\n");

        Assert.Equal(DocumentHealthReviewState.Stale, harness.ViewModel.DocumentHealthReviewState);
        Assert.Empty(harness.ViewModel.DocumentHealthReviewRows);

        harness.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);
        var row = Assert.Single(harness.ViewModel.DocumentHealthReviewRows);
        Assert.Equal(
            new PreviewProjection(1, "Only (z=3).", "Only $z=3$."),
            Assert.Single(PreviewLines(row)));
        Assert.Equal("Only (z=3).\n", harness.ViewModel.EditorSession.SourceText);
        Assert.Empty(harness.DocumentSaver.Saves);
    }

    // ---- Atomicity ---------------------------------------------------------------------

    [Fact]
    public void RowRejectsAReportableDefectThatOffersNoDelimiterFixes()
    {
        // IsReportable deliberately admits this shape by kind and joined-line span. The
        // production analyzer mints its two fixes today, but a review row cannot render
        // the named opening and closing lines when that producer contract is broken.
        var result = MarkdownMathHealthAnalyzer.Analyze("Note $a =\nb$ tail\n");
        var defect = Assert.Single(result.Defects);

        var exception = Assert.Throws<ArgumentException>(() => new DocumentHealthReviewRow(
            result,
            defect,
            new LocalizationService(AppLanguage.English),
            static () => { }));

        Assert.Equal("defect", exception.ParamName);
    }

    [Fact]
    public async Task ExcludingARowRemovesBothOfItsDelimiterFixes()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var kept = harness.ViewModel.DocumentHealthReviewRows[0];
        var excluded = harness.ViewModel.DocumentHealthReviewRows[1];
        excluded.IsIncluded = false;

        var chosen = ChosenFixes(harness.ViewModel);

        Assert.Equal(2, chosen.Count);
        Assert.Equal(0, chosen.Count % 2);
        foreach (var fix in kept.Fixes)
        {
            Assert.Contains(fix, chosen);
        }

        foreach (var fix in excluded.Fixes)
        {
            Assert.DoesNotContain(fix, chosen);
        }

        // And the Domain agrees the selection is admissible — the same call apply makes.
        var pin = Pin(harness.ViewModel);
        var updated = MarkdownMathHealthAnalyzer.ApplyDelimiterFixes(pin, chosen);
        Assert.Contains("$$\nE = mc^2\n$$", updated, StringComparison.Ordinal);
        Assert.Contains("\\[\na = 1", updated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplaceIsDisabledWhenEveryRowIsExcluded()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.True(harness.ViewModel.ApplyDocumentHealthReviewCommand.CanExecute(null));

        foreach (var row in harness.ViewModel.DocumentHealthReviewRows)
        {
            row.IsIncluded = false;
        }

        Assert.Equal(0, harness.ViewModel.DocumentHealthReviewIncludedCount);
        Assert.False(harness.ViewModel.ApplyDocumentHealthReviewCommand.CanExecute(null));
        Assert.True(harness.ViewModel.CancelDocumentHealthReviewCommand.CanExecute(null));

        // Executing it anyway must still write nothing: "apply nothing" and "cancel" are
        // the same document, and only one of them is offered.
        var before = harness.ViewModel.EditorSession!.SourceText;
        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);
        Assert.Equal(before, harness.ViewModel.EditorSession!.SourceText);
    }

    [Fact]
    public async Task ApplyLabelCarriesTheLiveCountAndItsDisabledNameStatesWhy()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        Assert.Equal("Replace (2)", harness.ViewModel.DocumentHealthReviewApplyLabel);
        Assert.Equal("Replace (2)", harness.ViewModel.DocumentHealthReviewApplyAutomationName);
        Assert.False(harness.ViewModel.ShowsDocumentHealthReviewResidue);

        harness.ViewModel.DocumentHealthReviewRows[1].IsIncluded = false;
        Assert.Equal("Replace (1)", harness.ViewModel.DocumentHealthReviewApplyLabel);
        // The residue sentence appears BEFORE the apply, so the banner re-appearing
        // afterwards is not read as a failure.
        Assert.True(harness.ViewModel.ShowsDocumentHealthReviewResidue);

        harness.ViewModel.DocumentHealthReviewRows[0].IsIncluded = false;
        Assert.Equal("Replace (0)", harness.ViewModel.DocumentHealthReviewApplyLabel);
        Assert.Equal(
            "Replace — no formulas selected.",
            harness.ViewModel.DocumentHealthReviewApplyAutomationName);
    }

    // ---- The one accessor --------------------------------------------------------------

    [Fact]
    public async Task ReviewPanelPinsTheEditSessionBufferNotTheDocumentContent()
    {
        var harness = await OpenFixtureAsync();

        // Materialize the session the way opening the sheet does, then move ONLY the
        // session buffer. Document.Content still holds the fixture, so the two now
        // disagree and a pin taken from the wrong one is visible.
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        harness.ViewModel.CancelDocumentHealthReviewCommand.Execute(null);

        const string sessionOnly = "One block only\n\n\\[\nx = 1\n\\]\n";
        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(sessionOnly);
        Assert.NotEqual(harness.ViewModel.Document!.Content, harness.ViewModel.EditorSession!.SourceText);

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var pin = Pin(harness.ViewModel);
        Assert.Equal(harness.ViewModel.EditorSession!.SourceText, pin.SourceText);
        Assert.NotEqual(harness.ViewModel.Document!.Content, pin.SourceText);
        // ...and the rows describe the session buffer, not the stale document.
        Assert.Equal([3], harness.ViewModel.DocumentHealthReviewRows.Select(r => r.LineNumber));
    }

    [Fact]
    public async Task ReviewPanelApplyDoesNotBumpDocumentGeneration()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var session = harness.ViewModel.EditorSession!;
        var before = DocumentGeneration(session);

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        // This is the 07934af guard, checkable with no UI at all: the generation counter is
        // the ONLY thing separating "the text under you was edited" from "the text under
        // you is a different document now", and EditWorkspaceView drops the reader's whole
        // undo stack on the second reading.
        Assert.Equal(before, DocumentGeneration(session));
        // Both reportable blocks converted; the single-line bracket span the sheet never
        // offered is still there, verbatim, which is the other half of the same property.
        Assert.Contains("$$\nE = mc^2\n$$", session.SourceText, StringComparison.Ordinal);
        Assert.Contains("$$\na = 1", session.SourceText, StringComparison.Ordinal);
        Assert.Contains("\\[OCR unreadable: fragment\\]", session.SourceText, StringComparison.Ordinal);
    }

    // ---- Staleness ---------------------------------------------------------------------

    /// <summary>
    /// Pressing Replace after the buffer moved writes nothing and says so.
    /// <para>
    /// What this test does NOT isolate, stated because a mutation run showed it: on a
    /// single UI thread the observer has already moved the sheet out of the reviewing
    /// state by the time Replace can be pressed, so the ordinal gate inside the apply
    /// path is not the mechanism that produces this outcome here — it guards the window
    /// between the press and the handler, which no synchronous test can open. That gate is
    /// pinned structurally instead, by
    /// <see cref="TheStalenessGateHasExactlyOneOwnerAndItComparesTheSessionBuffer"/>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReviewPanelRefusesApplyWhenBufferMovedAndWritesNothing()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        var pinned = Pin(harness.ViewModel).SourceText;

        // The reader types while the sheet is open. Reached through the same in-place
        // channel a task-checkbox flip uses, so this is a real buffer move.
        var readerEdit = pinned + "\nA paragraph the reader just typed.\n";
        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(readerEdit);

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Stale, harness.ViewModel.DocumentHealthReviewState);
        // The decisive assertion: ApplyDelimiterFixes derives its output from the PINNED
        // text, so a write here would not conflict with the reader's paragraph — it would
        // erase it.
        Assert.Equal(readerEdit, harness.ViewModel.EditorSession!.SourceText);
        Assert.Contains("A paragraph the reader just typed.", harness.ViewModel.EditorSession!.SourceText, StringComparison.Ordinal);
        Assert.Contains("\\[", harness.ViewModel.EditorSession!.SourceText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewPanelGoesStaleWithoutAnApplyWhenTheBufferMoves()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);

        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(FixtureDocument + "\ntail\n");

        // Event-driven, from the session's own PropertyChanged. No apply was attempted, no
        // timer ran, nothing was polled.
        Assert.Equal(DocumentHealthReviewState.Stale, harness.ViewModel.DocumentHealthReviewState);
        Assert.Empty(harness.ViewModel.DocumentHealthReviewRows);
        Assert.False(harness.ViewModel.ApplyDocumentHealthReviewCommand.CanExecute(null));
        Assert.True(harness.ViewModel.RecheckDocumentHealthReviewCommand.CanExecute(null));
    }

    [Fact]
    public async Task ABufferMoveBackToThePinnedTextIsNotStale()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        // Ordinal equality against the pin, not "a change happened": an edit that lands
        // back on the pinned text leaves the reviewed change describing this document
        // exactly, and refusing it would be theatre.
        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(FixtureDocument);

        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);
    }

    [Fact]
    public async Task RecheckRebuildsEveryRowIncludedAndDropsPriorExclusions()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        harness.ViewModel.DocumentHealthReviewRows[0].IsIncluded = false;

        // The reader's edit removes the SECOND block and leaves the first, so a rebased
        // exclusion would land on the wrong row rather than merely on a stale one.
        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(
            "# Title\n\n\\[\nE = mc^2\n\\]\n\nEnd.\n");
        Assert.Equal(DocumentHealthReviewState.Stale, harness.ViewModel.DocumentHealthReviewState);

        harness.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);
        var row = Assert.Single(harness.ViewModel.DocumentHealthReviewRows);
        Assert.Equal(3, row.LineNumber);
        Assert.True(row.IsIncluded);
        Assert.Equal(harness.ViewModel.EditorSession!.SourceText, Pin(harness.ViewModel).SourceText);
    }

    [Fact]
    public async Task RecheckWithNothingLeftShowsTheEmptyState()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        // The reader fixed it themselves while the sheet was open, which is the correct
        // outcome and must not read as a failure.
        harness.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
        harness.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Empty, harness.ViewModel.DocumentHealthReviewState);
        Assert.Empty(harness.ViewModel.DocumentHealthReviewRows);
        Assert.False(harness.ViewModel.ApplyDocumentHealthReviewCommand.CanExecute(null));
    }

    /// <summary>
    /// A document change closes the sheet, and the case that matters is the one where the
    /// SESSION SURVIVES it.
    /// <para>
    /// A reload from disk and an edit-mode tab switch both reach
    /// <c>EditorSessionViewModel.ApplyLoadedDocument</c> on the session that is already
    /// bound, so the session reference never changes and the only thing the sheet would
    /// otherwise see is a <c>SourceText</c> event — which its staleness observer reads as
    /// "the reader edited this document" and answers with S-STALE plus a <c>Re-check</c>
    /// button. Offering to re-check a document that is no longer on screen is the defect;
    /// the close in <c>AnalyzeCurrentDocumentHealth</c> is what prevents it.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ADocumentChangeClosesAnOpenReviewSheetEvenWhenTheSessionSurvivesIt()
    {
        var replacedSession = await OpenFixtureAsync();
        replacedSession.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.True(replacedSession.ViewModel.IsDocumentHealthReviewOpen);

        var other = TempPath("health-review-other.md");
        replacedSession.Loader.Sources[other] = new MarkdownSource(other, Path.GetFileName(other), "# Other\n");
        await replacedSession.ViewModel.OpenPathAsync(other);
        replacedSession.ViewModel.AnalyzeCurrentDocumentHealth();

        Assert.Equal(DocumentHealthReviewState.Closed, replacedSession.ViewModel.DocumentHealthReviewState);
        Assert.Empty(replacedSession.ViewModel.DocumentHealthReviewRows);

        var sameSession = await OpenFixtureAsync();
        sameSession.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        var session = sameSession.ViewModel.EditorSession!;

        // The in-place replacement: same session instance, different document.
        var reloaded = new MarkdownSource("reloaded.md", "reloaded.md", "# Reloaded\n\n\\[\nz = 9\n\\]\n");
        session.ApplyLoadedDocument(reloaded);
        sameSession.ViewModel.Document = reloaded;
        sameSession.ViewModel.AnalyzeCurrentDocumentHealth();

        Assert.Same(session, sameSession.ViewModel.EditorSession);
        Assert.Equal(DocumentHealthReviewState.Closed, sameSession.ViewModel.DocumentHealthReviewState);
        Assert.Empty(sameSession.ViewModel.DocumentHealthReviewRows);
        // Specifically NOT stale-with-a-Re-check: that would invite the reader to re-scan a
        // document they are no longer looking at.
        Assert.False(sameSession.ViewModel.RecheckDocumentHealthReviewCommand.CanExecute(null));
    }

    // ---- What the write does, and does not, do -----------------------------------------

    [Fact]
    public async Task ReviewPanelApplyPreservesLineCount()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        var before = harness.ViewModel.EditorSession!.SourceText.Split('\n').Length;

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        // A UI-level restatement of the Domain property, so a future change to the write
        // channel cannot break it unobserved. The whole line-joining class is what this
        // number would catch.
        Assert.Equal(before, harness.ViewModel.EditorSession!.SourceText.Split('\n').Length);
    }

    [Fact]
    public async Task ApplyingEveryRowClearsTheBannerAndApplyingSomeLeavesItReporting()
    {
        var all = await OpenFixtureAsync();
        all.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        all.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);
        all.ViewModel.AnalyzeCurrentDocumentHealth();

        Assert.Equal(DocumentHealthReviewState.Closed, all.ViewModel.DocumentHealthReviewState);
        Assert.Equal(0, all.ViewModel.DocumentMathDefectCount);
        Assert.False(all.ViewModel.IsDocumentHealthBannerVisible);

        var some = await OpenFixtureAsync();
        some.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        some.ViewModel.DocumentHealthReviewRows[1].IsIncluded = false;
        some.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);
        some.ViewModel.AnalyzeCurrentDocumentHealth();

        // The banner is CORRECTLY reporting the block the reader kept — which is exactly
        // why the residue sentence is shown before the apply and not explained after it.
        Assert.Equal(1, some.ViewModel.DocumentMathDefectCount);
        Assert.True(some.ViewModel.IsDocumentHealthBannerVisible);
        Assert.Contains("$$\nE = mc^2\n$$", some.ViewModel.EditorSession!.SourceText, StringComparison.Ordinal);
        Assert.Contains("\\[\na = 1", some.ViewModel.EditorSession!.SourceText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewPanelApplyLeavesFileBytesAndMtimeUnchangedAndMarksDirty()
    {
        var path = TempPath("health-review-ondisk.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, FixtureDocument);
        var bytesBefore = File.ReadAllBytes(path);
        var writtenBefore = File.GetLastWriteTimeUtc(path);

        var harness = CreateHarness();
        harness.Loader.Sources[path] = new MarkdownSource(path, Path.GetFileName(path), FixtureDocument);
        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.True(File.ReadAllBytes(path).SequenceEqual(bytesBefore));

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        Assert.True(File.ReadAllBytes(path).SequenceEqual(bytesBefore));
        Assert.Equal(writtenBefore, File.GetLastWriteTimeUtc(path));
        Assert.Empty(harness.DocumentSaver.Saves);
        // Ctrl+S owns the write, so the change has to be visible as unsaved.
        Assert.True(harness.ViewModel.IsDirty);
        Assert.True(harness.ViewModel.EditorSession!.IsDirty);
        // No .bak sidecar, either: that mechanism went with the automatic repair.
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public async Task CancelWritesNothingAndLeavesTheBufferByteForByte()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        var before = harness.ViewModel.EditorSession!.SourceText;
        harness.ViewModel.DocumentHealthReviewRows[0].IsIncluded = false;

        harness.ViewModel.CancelDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(DocumentHealthReviewState.Closed, harness.ViewModel.DocumentHealthReviewState);
        Assert.Same(before, harness.ViewModel.EditorSession!.SourceText);
        Assert.False(harness.ViewModel.IsDirty);
    }

    [Fact]
    public async Task OpeningTheSheetWritesNothingAndTheSessionItMaterialisesIsClean()
    {
        var harness = await OpenFixtureAsync();
        Assert.Null(harness.ViewModel.EditorSession);

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        Assert.NotNull(harness.ViewModel.EditorSession);
        Assert.Equal(FixtureDocument, harness.ViewModel.EditorSession!.SourceText);
        Assert.False(harness.ViewModel.EditorSession!.IsDirty);
        Assert.False(harness.ViewModel.IsDirty);
    }

    // ---- Mode ---------------------------------------------------------------------------

    [Fact]
    public async Task TheSheetOpensInEditModeAndWritesThroughTheSameChannel()
    {
        var harness = await OpenFixtureAsync();
        await harness.ViewModel.ToggleEditModeCommand.ExecuteAsync(null);
        Assert.True(harness.ViewModel.IsEditMode);

        var session = harness.ViewModel.EditorSession!;
        var generationBefore = DocumentGeneration(session);

        Assert.True(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        Assert.Equal(generationBefore, DocumentGeneration(session));
        Assert.DoesNotContain("\\[\nE", session.SourceText, StringComparison.Ordinal);
        Assert.Contains("$$\nE = mc^2\n$$", session.SourceText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNoSaveSentenceNamesTheRecoveryThatExistsInEachMode()
    {
        var harness = await OpenFixtureAsync();

        Assert.Equal(
            "Nothing is saved to disk. Close the document and choose Discard to undo it.",
            harness.ViewModel.DocumentHealthReviewNoSaveLabel);

        await harness.ViewModel.ToggleEditModeCommand.ExecuteAsync(null);

        Assert.Equal(
            "Nothing is saved to disk. Ctrl+Z undoes this.",
            harness.ViewModel.DocumentHealthReviewNoSaveLabel);
    }

    [Fact]
    public async Task ReadingModeApplyRepublishesTheDocumentSoTheSurfaceCanRebuild()
    {
        var harness = await OpenFixtureAsync();
        var documentBefore = harness.ViewModel.Document!;
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        // The viewer requests a render on REFERENCE identity, so a new instance is what
        // makes the formulas actually appear. Nothing else about the document moves.
        Assert.NotSame(documentBefore, harness.ViewModel.Document);
        Assert.Equal(documentBefore.Path, harness.ViewModel.Document!.Path);
        Assert.Equal(harness.ViewModel.EditorSession!.SourceText, harness.ViewModel.Document!.Content);
    }

    // ---- The airspace predicate ---------------------------------------------------------

    [Fact]
    public async Task OneModalPredicateCoversBothTheDirtyPromptAndTheReviewSheet()
    {
        var harness = await OpenFixtureAsync();
        var raised = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.False(harness.ViewModel.IsWebViewOccludingModalOpen);

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.True(harness.ViewModel.IsWebViewOccludingModalOpen);
        Assert.Contains(nameof(MainWindowViewModel.IsWebViewOccludingModalOpen), raised);

        harness.ViewModel.CancelDocumentHealthReviewCommand.Execute(null);
        Assert.False(harness.ViewModel.IsWebViewOccludingModalOpen);

        harness.ViewModel.IsDirtyPromptOpen = true;
        Assert.True(harness.ViewModel.IsWebViewOccludingModalOpen);
        harness.ViewModel.IsDirtyPromptOpen = false;
        Assert.False(harness.ViewModel.IsWebViewOccludingModalOpen);
    }

    [Fact]
    public async Task TheSheetIsNotOfferedBehindADirtyPromptOrAnOpenOverlay()
    {
        var harness = await OpenFixtureAsync();
        Assert.True(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));

        harness.ViewModel.IsDirtyPromptOpen = true;
        Assert.False(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));
        harness.ViewModel.IsDirtyPromptOpen = false;

        harness.ViewModel.ShellOverlay = ShellOverlayKind.AppMenu;
        Assert.True(harness.ViewModel.HasOpenOverlay);
        Assert.False(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));
        harness.ViewModel.ShellOverlay = ShellOverlayKind.None;

        harness.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
        Assert.False(harness.ViewModel.OpenDocumentHealthReviewCommand.CanExecute(null));
    }

    // ---- Localization --------------------------------------------------------------------

    [Theory]
    [InlineData(1, "+ ещё 1 строка, без изменений")]
    [InlineData(2, "+ ещё 2 строки, без изменений")]
    [InlineData(5, "+ ещё 5 строк, без изменений")]
    [InlineData(11, "+ ещё 11 строк, без изменений")]
    [InlineData(21, "+ ещё 21 строка, без изменений")]
    public async Task MoreLinesTakesTheRussianFormThatMatchesTheCount(int hidden, string expected)
    {
        // hidden = body lines beyond the first, so the block spans hidden + 3 lines.
        var body = string.Join("\n", Enumerable.Range(0, hidden + 1).Select(i => $"x_{i} = {i}"));
        var content = $"# Title\n\n\\[\n{body}\n\\]\n\nEnd.\n";

        var harness = CreateHarness(AppLanguage.Russian);
        var path = TempPath($"health-review-plural-{hidden}.md");
        harness.Loader.Sources[path] = new MarkdownSource(path, Path.GetFileName(path), content);
        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        var row = Assert.Single(harness.ViewModel.DocumentHealthReviewRows);
        Assert.Equal(hidden, row.HiddenBodyLineCount);
        Assert.Equal(expected, row.MoreLinesLabel);
    }

    [Fact]
    public void EnglishNeedsItsOwnPluralRuleAndDoesNotBorrowTheRussianOne()
    {
        // 21 is the case that decides it: the Slavic rule says "one" for any number ending
        // in 1, which in English would render "21 more line".
        Assert.Equal(PluralForm.One, LocalizedPluralForm.Select(AppLanguage.Russian, 21));
        Assert.Equal(PluralForm.Many, LocalizedPluralForm.Select(AppLanguage.English, 21));
        Assert.Equal(PluralForm.One, LocalizedPluralForm.Select(AppLanguage.English, 1));
        Assert.Equal(PluralForm.Few, LocalizedPluralForm.Select(AppLanguage.Russian, 3));
        Assert.Equal(PluralForm.Many, LocalizedPluralForm.Select(AppLanguage.Russian, 13));
        // System resolves to the English rule, matching LocalizationService's own fallback.
        Assert.Equal(PluralForm.Many, LocalizedPluralForm.Select(AppLanguage.System, 21));
    }

    [Fact]
    public async Task EveryRowLabelFollowsALanguageChangeWithoutRebuildingTheSheet()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        var row = harness.ViewModel.DocumentHealthReviewRows[1];
        Assert.Equal("Line 11", row.LineLabel);
        Assert.Equal("Replace (2)", harness.ViewModel.DocumentHealthReviewApplyLabel);

        harness.Localization.SetLanguage(AppLanguage.Russian);

        Assert.Equal("Строка 11", row.LineLabel);
        Assert.Equal("без изменений", row.UnchangedLabel);
        Assert.Equal("+ ещё 2 строки, без изменений", row.MoreLinesLabel);
        Assert.Equal("Заменить (2)", harness.ViewModel.DocumentHealthReviewApplyLabel);
        Assert.StartsWith("Строка 11.", row.AutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryRowCheckboxNameCarriesItsLineNumberAndWhatChanges()
    {
        var harness = await OpenFixtureAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);

        foreach (var row in harness.ViewModel.DocumentHealthReviewRows)
        {
            Assert.Contains(row.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), row.AutomationName, StringComparison.Ordinal);
            Assert.Contains("source replacement shown", row.AutomationName, StringComparison.Ordinal);
            foreach (var preview in row.ChangedLines)
            {
                Assert.Contains(preview.BeforeText, row.AutomationName, StringComparison.Ordinal);
                Assert.Contains(preview.AfterText, row.AutomationName, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("checkbox", row.AutomationName, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- The fold-fabrication class reaches neither surface ------------------------------
    //
    // Two bug records are held open by ONE property: whatever this preview applies must
    // never be able to reach a WrappedInlineMath defect. Two mechanisms hold it, and both
    // were STRUCTURAL arguments about the present shape of two call sites until these
    // tests — an arrangement one refactor away from being lost in silence, exactly like
    // the far-jump block-index fix that holds only while every live-block selector still
    // carries ":not(.is-rendered)".
    //
    //   1. IsReportable admits only "LatexDisplayMath && JoinedLineCount > 1", and
    //      BuildDocumentHealthReview REUSES that rule rather than restating it.
    //   2. ScanWrappedInlineMath mints no MarkdownDelimiterFix, so the sheet has nothing
    //      of this class to apply even if a row for one ever appeared.
    //
    // The fixture is the records' OWN measured input, not an invented one. Line 3
    // "Basic $20 - Pro" / line 4 "$30" is the shape
    // 2026-08-20-the-fold-fabricates-formulas-without-any-block-marker was measured on:
    // the hyphen is MID-LINE, so rule G sees no opening marker to refuse and the fold
    // accumulates "Basic $20 - Pro $30" — the fabricated span reading "20 minus Pro".
    // Lines 6-7 are the list-marker shape from the sibling record, which rule G refuses.
    //
    // Measured against the shipped analyzer, this one document yields:
    //   WrappedInlineMath@3  joined=2  fixes=0     <- the fabrication; joined > 1, so it
    //                                                 is admitted the moment the Kind
    //                                                 clause is dropped
    //   WrappedInlineMath@6  joined=1  fixes=0
    //   WrappedInlineMath@7  joined=1  fixes=0
    //   LatexDisplayMath@9   joined=1  fixes=1     <- admitted the moment the
    //                                                 JoinedLineCount clause is dropped
    //   LatexDisplayMath@11  joined=3  fixes=2     <- the ONE reportable defect
    // so each clause has a live counter-example here and neither can be widened quietly.

    private const string FoldFabricationDocument =
        "# Pricing\n"                        // 1
        + "\n"                               // 2
        + "Basic $20 - Pro\n"                // 3
        + "$30\n"                            // 4
        + "\n"                               // 5
        + "- Basic $20\n"                    // 6
        + "- Pro $30\n"                      // 7
        + "\n"                               // 8
        + "\\[OCR unreadable: fragment\\]\n" // 9
        + "\n"                               // 10
        + "\\[\n"                            // 11
        + "E = mc^2\n"                       // 12
        + "\\]\n";                           // 13

    [Fact]
    public async Task TheFoldFabricationClassRaisesNoBannerCountAndNoReviewRow()
    {
        var harness = await OpenFoldFabricationAsync();

        // The control, so nothing below can pass by the detector going quiet: the
        // analyzer really does report this class, and really does report one member of it
        // whose JoinedLineCount is greater than one.
        var defects = MarkdownMathHealthAnalyzer.Analyze(FoldFabricationDocument).Defects;
        var wrappedLines = defects
            .Where(d => d.Kind == MarkdownMathDefectKind.WrappedInlineMath)
            .Select(d => d.LineNumber)
            .ToArray();
        Assert.Equal([3, 6, 7], wrappedLines);
        Assert.Contains(
            defects,
            d => d.Kind == MarkdownMathDefectKind.WrappedInlineMath && d.JoinedLineCount > 1);
        Assert.Contains(
            defects,
            d => d.Kind == MarkdownMathDefectKind.LatexDisplayMath && d.JoinedLineCount == 1);

        // The BANNER first, because counting reportable defects builds no rows: a widening
        // of either reportability clause is answered here, before the sheet is involved.
        Assert.True(harness.ViewModel.IsDocumentHealthBannerVisible);
        Assert.Equal(1, harness.ViewModel.DocumentMathDefectCount);

        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.Equal(DocumentHealthReviewState.Reviewing, harness.ViewModel.DocumentHealthReviewState);

        var rows = harness.ViewModel.DocumentHealthReviewRows;

        // The positive control for the assertions after it: the sheet is populated, so
        // "no row of this class" is a ruling and not an empty sheet.
        Assert.NotEmpty(rows);
        Assert.Equal([11], rows.Select(r => r.LineNumber));

        // The class BY NAME rather than by count. "No row stands where the analyzer
        // reported a WrappedInlineMath defect" survives a renumbered fixture; "the count
        // is 1" would not, and would be satisfied by the wrong single row.
        Assert.NotEmpty(wrappedLines);
        Assert.DoesNotContain(rows, r => wrappedLines.Contains(r.LineNumber));

        // Mechanism 2 seen from the sheet: every row that exists carries fixes, so no row
        // can be one of the fix-less classes wearing a reportable line number.
        Assert.All(rows, r => Assert.NotEmpty(r.Fixes));
    }

    [Fact]
    public async Task ApplyingTheReviewSheetLeavesEveryFoldFabricationLineByteIdentical()
    {
        var harness = await OpenFoldFabricationAsync();
        harness.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        harness.ViewModel.ApplyDocumentHealthReviewCommand.Execute(null);

        var applied = harness.ViewModel.EditorSession!.SourceText.Split('\n');
        var source = FoldFabricationDocument.Split('\n');

        // The damage both records describe is a line JOIN, so the line count is itself an
        // assertion: nothing was combined.
        Assert.Equal(source.Length, applied.Length);

        // The four lines the records measured being destroyed, named one by one.
        Assert.Equal("Basic $20 - Pro", applied[2]);
        Assert.Equal("$30", applied[3]);
        Assert.Equal("- Basic $20", applied[5]);
        Assert.Equal("- Pro $30", applied[6]);

        // The single-line bracket span the sheet never offered, likewise untouched.
        Assert.Equal("\\[OCR unreadable: fragment\\]", applied[8]);

        // The positive control: this apply really did write something.
        Assert.Equal("$$", applied[10]);
        Assert.Equal("E = mc^2", applied[11]);
        Assert.Equal("$$", applied[12]);
    }

    /// <summary>
    /// Mechanism 1's second half, which no behavioural test can reach: the sheet must
    /// REUSE the banner's rule, not restate it. A restatement that is correct today
    /// passes every assertion above and is precisely the silent drift the two records
    /// name — one owner learning something the copy does not.
    /// </summary>
    [Fact]
    public void TheReviewSheetReusesTheBannersReportableRuleAndDoesNotRestateIt()
    {
        var source = ReadRepositorySource(
            "src", "MarkMello.Presentation", "ViewModels", "MainWindowViewModel.DocumentHealthReview.cs");

        Assert.Contains("if (IsReportable(defect))", source, StringComparison.Ordinal);

        // Neither clause of that rule may be re-typed here. Matched on the type name and
        // the property name rather than on a whole expression, so a reordered or
        // reformatted copy is caught as readily as a verbatim one.
        Assert.DoesNotContain("MarkdownMathDefectKind", source, StringComparison.Ordinal);
        Assert.DoesNotContain("JoinedLineCount", source, StringComparison.Ordinal);
    }

    // ---- Structural guards ----------------------------------------------------------------

    [Fact]
    public void ReviewPanelFlowIsSynchronousSoNoLoadingStateIsRepresentable()
    {
        var source = ReadRepositorySource(
            "src", "MarkMello.Presentation", "ViewModels", "MainWindowViewModel.DocumentHealthReview.cs");

        Assert.DoesNotContain("async ", source, StringComparison.Ordinal);
        Assert.DoesNotContain("await ", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Task<", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewPanelCarriesNoTimerNoDelayAndNoElapsedTimeConstruct()
    {
        foreach (var source in new[]
        {
            ReadRepositorySource("src", "MarkMello.Presentation", "ViewModels", "MainWindowViewModel.DocumentHealthReview.cs"),
            ReadRepositorySource("src", "MarkMello.Presentation", "ViewModels", "DocumentHealthReviewRow.cs"),
            ReadRepositorySource("src", "MarkMello.Presentation", "Views", "DocumentHealthReviewSheetView.axaml.cs"),
            ReadRepositorySource("src", "MarkMello.Presentation", "Views", "DocumentHealthReviewSheetView.axaml"),
        })
        {
            foreach (var banned in new[] { "DispatcherTimer", "Task.Delay", "new Timer", "Stopwatch", "TimeSpan.From", "Thread.Sleep" })
            {
                Assert.DoesNotContain(banned, source, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void TheStalenessGateHasExactlyOneOwnerAndItComparesTheSessionBuffer()
    {
        var source = ReadRepositorySource(
            "src", "MarkMello.Presentation", "ViewModels", "MainWindowViewModel.DocumentHealthReview.cs");

        // Two ordinal comparisons against the pin exist by design and they answer different
        // questions: the one inside ApplyDocumentHealthReview decides admissibility, the one
        // inside NoteDocumentHealthReviewBufferMoved decides what the sheet displays. What
        // must stay true is that BOTH read session.SourceText, and that no third comparison
        // reaches for Document.Content instead.
        var comparisons = System.Text.RegularExpressions.Regex.Matches(
            source,
            @"string\.Equals\(session\.SourceText, pin\.SourceText, StringComparison\.Ordinal\)");
        Assert.Equal(2, comparisons.Count);
        Assert.DoesNotContain("Document?.Content", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Document.Content", source, StringComparison.Ordinal);
        // The write channel, named: ApplyLoadedDocument is the one that bumps the counter.
        Assert.Contains("session.ApplyInPlaceEditToBuffer(updated)", source, StringComparison.Ordinal);
        // Matched as a CALL: the remarks name ApplyLoadedDocument as the channel to stay
        // off, so a bare substring would only find the sentence that says so.
        Assert.DoesNotContain(".ApplyLoadedDocument(", source, StringComparison.Ordinal);
        // And nothing here catches what the Domain throws for a fix it did not mint.
        Assert.DoesNotContain("catch (", source, StringComparison.Ordinal);
        Assert.DoesNotContain("catch {", source, StringComparison.Ordinal);
    }

    // ---- Harness ---------------------------------------------------------------------------

    private static async Task<TestHarness> OpenFixtureAsync()
    {
        var harness = CreateHarness();
        var path = TempPath("health-review-fixture.md");
        harness.Loader.Sources[path] = new MarkdownSource(path, Path.GetFileName(path), FixtureDocument);
        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();
        Assert.True(harness.ViewModel.IsDocumentHealthBannerVisible);
        return harness;
    }

    private static async Task<TestHarness> OpenFoldFabricationAsync()
    {
        var harness = CreateHarness();
        var path = TempPath("health-review-fold-fabrication.md");
        harness.Loader.Sources[path] = new MarkdownSource(path, Path.GetFileName(path), FoldFabricationDocument);
        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();
        return harness;
    }

    private static async Task<TestHarness> OpenRepairableRangesAsync()
    {
        var harness = CreateHarness();
        var path = TempPath("health-review-range-repairs.md");
        harness.Loader.Sources[path] = new MarkdownSource(
            path,
            Path.GetFileName(path),
            RepairableRangeDocument);
        await harness.ViewModel.OpenPathAsync(path);
        harness.ViewModel.AnalyzeCurrentDocumentHealth();
        Assert.True(harness.ViewModel.IsDocumentHealthBannerVisible);
        return harness;
    }

    private static string TempPath(string fileName)
        => Path.Combine(Path.GetTempPath(), "MarkMello.Tests", "health-review", fileName);

    private static List<MarkdownDelimiterFix> ChosenFixes(MainWindowViewModel viewModel)
    {
        var chosen = new List<MarkdownDelimiterFix>();
        foreach (var row in viewModel.DocumentHealthReviewRows)
        {
            if (row.IsIncluded)
            {
                chosen.AddRange(row.Fixes);
            }
        }

        return chosen;
    }

    private static MarkdownMathHealthResult Pin(MainWindowViewModel viewModel)
    {
        var field = typeof(MainWindowViewModel).GetField(
            "_documentHealthReviewPin",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The review sheet's pin field was not found.");
        return field.GetValue(viewModel) as MarkdownMathHealthResult
            ?? throw new InvalidOperationException("The review sheet holds no pin.");
    }

    private static bool IsReportable(MarkdownMathDefect defect)
    {
        var method = typeof(MainWindowViewModel).GetMethod(
            "IsReportable",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The document-health reportability owner was not found.");
        return (bool)method.Invoke(null, [defect])!;
    }

    private static int DocumentGeneration(EditorSessionViewModel session)
    {
        var property = typeof(EditorSessionViewModel).GetProperty(
            "DocumentGeneration",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("EditorSessionViewModel.DocumentGeneration was not found.");
        return (int)property.GetValue(session)!;
    }

    private static IReadOnlyList<PreviewProjection> PreviewLines(DocumentHealthReviewRow row)
        => row.ChangedLines
            .Select(line => new PreviewProjection(line.LineNumber, line.BeforeText, line.AfterText))
            .ToArray();

    private static string ReadRepositorySource(params string[] relativeParts)
    {
        var parts = new List<string> { AppContext.BaseDirectory, "..", "..", "..", "..", ".." };
        parts.AddRange(relativeParts);
        return File.ReadAllText(Path.Combine(parts.ToArray()));
    }

    private static TestHarness CreateHarness(AppLanguage language = AppLanguage.English)
    {
        var loader = new StubDocumentLoader();
        var saver = new RecordingDocumentSaver();
        var localization = new LocalizationService(language);
        var viewModel = new MainWindowViewModel(
            new OpenDocumentUseCase(loader),
            new SaveDocumentUseCase(saver),
            new StubFilePicker(),
            new StubCommandLineActivation(),
            localization,
            new InMemorySettingsStore(),
            new RecordingThemeService(),
            new RecordingStartupMetrics(),
            new RenderMarkdownDocumentUseCase(new TestMarkdownRenderer()),
            new StubUpdateService(),
            new MarkdigTableCellSourceEditor());

        return new TestHarness(loader, saver, localization, viewModel);
    }

    private sealed record TestHarness(
        StubDocumentLoader Loader,
        RecordingDocumentSaver DocumentSaver,
        LocalizationService Localization,
        MainWindowViewModel ViewModel);

    private sealed record PreviewProjection(int LineNumber, string BeforeText, string AfterText);
}
