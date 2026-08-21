using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using CSharpMath.Avalonia;
using MarkMello.Applicate.Desktop;
using MarkMello.Applicate.Desktop.Views;
using MarkMello.Applicate.Tests.Fakes;
using MarkMello.Presentation.ViewModels;
using Xunit;

namespace MarkMello.Applicate.Tests;

public sealed class ApplicateViewerViewTests
{
    [Fact]
    public async Task ConstructsWithoutSharedHostAndExposesEmptyWebSlot()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var view = new ApplicateViewerView();

            Assert.NotNull(view.WebSlotForTesting);
            Assert.False(view.IsFailureViewVisibleForTesting);
        }, CancellationToken.None);
    }

    [Fact]
    public void WebDocumentLayerExpandsToHostViewport()
    {
        var actual = ApplicateViewerView.CalculateDocumentLayerWidth(
            documentColumnWidth: 900,
            hostWidth: 1500,
            useWebRenderer: true);

        Assert.Equal(1500, actual);
    }

    [Theory]
    [InlineData(640, 20, 680)]
    [InlineData(640, -20, 600)]
    public void WidthDragKeepsCenteredColumnScaling(double startWidth, double deltaX, double expected)
    {
        var actual = ApplicateViewerView.CalculateWidthDragContentWidth(startWidth, deltaX);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void WebAvailableContentWidthReservesReportedMinimapWidth()
    {
        var actual = ApplicateViewerView.CalculateAvailableContentWidth(
            boundsWidth: 1200,
            resizeReservedWidth: 168,
            documentHorizontalPadding: 144,
            useWebRenderer: true);

        Assert.Equal(856, actual);
    }

    [Theory]
    [InlineData(120, 0, 16, 800, 120)]
    [InlineData(3, 1, 20, 800, 180)]
    [InlineData(1, 2, 16, 1000, 850)]
    [InlineData(1, 2, 24, 0, 24)]
    public void WebWheelDeltaUsesRendererDeltaMode(
        double deltaY,
        int deltaMode,
        double smallChangeHeight,
        double viewportHeight,
        double expected)
    {
        Assert.Equal(expected, ApplicateViewerView.NormalizeWebWheelDeltaForTesting(
            deltaY,
            deltaMode,
            smallChangeHeight,
            viewportHeight));
    }

    [Fact]
    public void RenderedDocumentChangeDoesNotIssueDuplicateWebRender()
    {
        var codeBehind = ReadViewerCodeBehind();
        var handler = ExtractMethodBody(codeBehind, "private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)");

        Assert.Contains("nameof(MainWindowViewModel.Document)", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("nameof(MainWindowViewModel.RenderedDocument)", handler, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerRestoresReadingProgressAfterDocumentRender()
    {
        var codeBehind = ReadViewerCodeBehind();
        var issueRender = ExtractMethodBody(codeBehind, "private void IssueRenderRequest()");
        var scrollHandler = ExtractMethodBody(codeBehind, "private void OnHostScrollStateChanged(object? sender, ApplicateWebDocumentScrollEventArgs e)");
        var renderedHandler = ExtractMethodBody(codeBehind, "private void OnHostDocumentRendered(object? sender, EventArgs e)");

        Assert.Contains("_pendingScrollRestoreProgress", issueRender, StringComparison.Ordinal);
        Assert.Contains("_pendingScrollRestoreProgress.HasValue && !_sharedHost.View.LastLayoutReadyWasCached", scrollHandler, StringComparison.Ordinal);
        Assert.Contains("!_sharedHost.View.LastLayoutReadyWasCached", renderedHandler, StringComparison.Ordinal);
        Assert.Contains("_sharedHost.View.ScrollToProgress(restoreProgress.Value);", renderedHandler, StringComparison.Ordinal);
        Assert.Contains("_viewModel.ReadingProgress = restoreProgress.Value;", renderedHandler, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerVisibilityChainStillAttachesBeforeRender()
    {
        var codeBehind = ReadViewerCodeBehind();
        var handler = ExtractMethodBody(codeBehind, "private void OnEffectiveVisibilityChanged()");
        var sizeChanged = ExtractMethodBody(codeBehind, "protected override void OnSizeChanged(");
        var syncFromViewModel = ExtractMethodBody(codeBehind, "private void SyncFromViewModel()");
        var ensureMounted = ExtractMethodBody(codeBehind, "private void EnsureSharedHostMountedForRender()");
        var queueMount = ExtractMethodBody(codeBehind, "private void QueueWebSlotLayoutMount()");
        var layoutUpdated = ExtractMethodBody(codeBehind, "private void OnWebSlotLayoutUpdatedForMount(");
        var detached = ExtractMethodBody(codeBehind, "protected override void OnDetachedFromVisualTree(");

        Assert.Contains("SyncFromViewModel();", handler, StringComparison.Ordinal);
        Assert.True(
            syncFromViewModel.IndexOf("ApplyColumnWidth();", StringComparison.Ordinal)
            < syncFromViewModel.IndexOf("EnsureSharedHostMountedForRender();", StringComparison.Ordinal));
        Assert.True(
            syncFromViewModel.IndexOf("EnsureSharedHostMountedForRender();", StringComparison.Ordinal)
            < syncFromViewModel.IndexOf("IssueRenderRequest();", StringComparison.Ordinal));
        Assert.True(
            sizeChanged.IndexOf("_hasValidBounds = true;", StringComparison.Ordinal)
            < sizeChanged.IndexOf("SyncFromViewModel();", StringComparison.Ordinal));
        Assert.Contains("_webSlot.Bounds.Width <= 0 || _webSlot.Bounds.Height <= 0", ensureMounted, StringComparison.Ordinal);
        Assert.Contains("_documentShell.UpdateLayout();", ensureMounted, StringComparison.Ordinal);
        Assert.Contains("QueueWebSlotLayoutMount();", ensureMounted, StringComparison.Ordinal);
        Assert.Contains("EnsureSharedHostMounted(force: true);", ensureMounted, StringComparison.Ordinal);
        Assert.Contains("_webSlot.LayoutUpdated += OnWebSlotLayoutUpdatedForMount;", queueMount, StringComparison.Ordinal);
        Assert.Contains("SyncFromViewModel();", layoutUpdated, StringComparison.Ordinal);
        Assert.Contains("ReleasePendingWebSlotLayoutMount();", detached, StringComparison.Ordinal);
        Assert.DoesNotContain("Opacity", handler, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerPassesContextualTransactionGenerationToSharedHost()
    {
        var codeBehind = ReadViewerCodeBehind();
        var issueRender = ExtractMethodBody(codeBehind, "private void IssueRenderRequest()");

        Assert.Contains(
            "ApplicateModeTransactionContext.GetTransactionGeneration(_webSlot)",
            issueRender,
            StringComparison.Ordinal);
        Assert.Contains(
            "transactionGeneration:",
            issueRender,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerPullsRetainedHeadingsForConsumerDebtAfterRequestRender()
    {
        // TEXT PIN, not a behavioural guard (round-3 adversarial gate on
        // ca045b4, TASK 1, 2026-07-26): the real end-to-end coverage for this
        // pull (ApplicateSharedWebViewHostRealHostTests, e.g.
        // ReopenWithAChangedAvailableContentWidthAndAnEmptyTocRestoresTheHeadings)
        // drives ApplicateWebMarkdownDocumentView.TryRaiseRetainedHeadingsForConsumerDebt
        // directly through host.View -- it never calls IssueRenderRequest, so
        // deleting the production call below, or moving it before RequestRender,
        // left the whole 730-test Applicate suite green with no pin catching it.
        // This test catches removal, reordering, or a changed consumer-predicate
        // argument at the SOURCE-TEXT level only; it proves nothing about
        // runtime behaviour (that is the job of the real-host guards above and
        // HasHeadingDebtMatchesAllInputCombinations below).
        //
        // Argument text updated by R5 (design §9.4): the inline
        // !_viewModel.HasDocumentHeadings && !_failureView.IsVisible
        // expression moved to the single-owner ApplicateDeferredHeadingUpdater.
        // HasHeadingDebt predicate; this call site passes its own three inputs.
        var codeBehind = ReadViewerCodeBehind();
        var issueRender = ExtractMethodBody(codeBehind, "private void IssueRenderRequest()");

        Assert.Contains(
            "TryRaiseRetainedHeadingsForConsumerDebt(",
            issueRender,
            StringComparison.Ordinal);
        Assert.Contains(
            "consumerHasHeadingDebt: ApplicateDeferredHeadingUpdater.HasHeadingDebt(",
            issueRender,
            StringComparison.Ordinal);
        Assert.Contains("hasViewModel: true", issueRender, StringComparison.Ordinal);
        Assert.Contains("consumerHasHeadings: _viewModel.HasDocumentHeadings", issueRender, StringComparison.Ordinal);
        Assert.Contains("failureViewVisible: _failureView.IsVisible", issueRender, StringComparison.Ordinal);
        // F2 (round-5 gate finding, 2026-07-26): the ordering assertion below
        // passes vacuously if the left operand is deleted -- IndexOf returns
        // -1, and -1 < a positive index is still true. Pin the left
        // operand's existence as a precondition so deleting the RequestRender
        // call itself fails this test, instead of silently ceasing to prove
        // the ordering it claims to prove.
        Assert.Contains(
            "_sharedHost.RequestRender(_viewModel.Document, request, transactionGeneration: transactionGeneration);",
            issueRender,
            StringComparison.Ordinal);
        Assert.True(
            issueRender.IndexOf(
                "_sharedHost.RequestRender(_viewModel.Document, request, transactionGeneration: transactionGeneration);",
                StringComparison.Ordinal)
            < issueRender.IndexOf("TryRaiseRetainedHeadingsForConsumerDebt(", StringComparison.Ordinal),
            "The consumer-owned debt pull must run AFTER RequestRender (invariant I9, design D1.c) -- UpdateInputs may clear _hasLoadedDocument, which the pull's guard ladder depends on.");
    }

    [Fact]
    public void ViewerRetryCurrentRenderPullsRetainedHeadingsForConsumerDebtAfterRetryRender()
    {
        // TEXT PIN (design work-items/active/2026-07-25-toc-empty-on-open/
        // design.md §9.3/§9.5 D8): a retry that resolves via the shared
        // host's cache-hit fast path commits the document with
        // DocumentHeadings still empty from the renderer-failure clear, and
        // no other pull call site re-enters for it -- RetryCurrentRender must
        // run the SAME consumer-owned debt pull IssueRenderRequest uses,
        // after _sharedHost.RetryRender() (invariant I9: the pull runs after
        // a RequestRender, and RetryRender's Commit() is the render event
        // this pull settles for).
        var codeBehind = ReadViewerCodeBehind();
        var retryCurrentRender = ExtractMethodBody(codeBehind, "private void RetryCurrentRender()");

        Assert.Contains(
            "TryRaiseRetainedHeadingsForConsumerDebt(",
            retryCurrentRender,
            StringComparison.Ordinal);
        Assert.Contains(
            "consumerHasHeadingDebt: ApplicateDeferredHeadingUpdater.HasHeadingDebt(",
            retryCurrentRender,
            StringComparison.Ordinal);
        // F1 (round-5 gate finding, 2026-07-26): this call site was pinned
        // only by "TryRaiseRetainedHeadingsForConsumerDebt is invoked" and
        // ordering -- the three named arguments (mirroring the
        // IssueRenderRequest pin above) were not pinned, so
        // `failureViewVisible: _failureView.IsVisible` could silently become
        // `failureViewVisible: false` (or the other two arguments could
        // drift) with the full suite staying green.
        Assert.Contains("hasViewModel: true", retryCurrentRender, StringComparison.Ordinal);
        Assert.Contains("consumerHasHeadings: _viewModel.HasDocumentHeadings", retryCurrentRender, StringComparison.Ordinal);
        Assert.Contains("failureViewVisible: _failureView.IsVisible", retryCurrentRender, StringComparison.Ordinal);
        // F2 (round-5 gate finding, 2026-07-26): pin the left operand's
        // existence as a precondition -- otherwise deleting
        // `_sharedHost?.RetryRender();` makes IndexOf return -1, and
        // -1 < a positive index still satisfies the ordering assertion below.
        Assert.Contains("_sharedHost?.RetryRender();", retryCurrentRender, StringComparison.Ordinal);
        Assert.True(
            retryCurrentRender.IndexOf("_sharedHost?.RetryRender();", StringComparison.Ordinal)
            < retryCurrentRender.IndexOf("TryRaiseRetainedHeadingsForConsumerDebt(", StringComparison.Ordinal),
            "The consumer-owned debt pull must run AFTER RetryRender (invariant I9, design D8).");
    }

    [Fact]
    public void HeavyDocumentResizeDebouncesOnlyLiveWebWidthEcho()
    {
        var codeBehind = ReadViewerCodeBehind();
        var sizeChanged = ExtractMethodBody(codeBehind, "protected override void OnSizeChanged(");
        var syncFromViewModel = ExtractMethodBody(codeBehind, "private void SyncFromViewModel()");
        var widthDrag = ExtractMethodBody(codeBehind, "private void ApplyWidthDragDelta(");
        var hostWidthDrag = ExtractMethodBody(codeBehind, "private void OnHostWidthDragRequested(");
        var applyColumnWidth = ExtractMethodBody(codeBehind, "private void ApplyColumnWidth(");
        var debounceGate = ExtractMethodBody(codeBehind, "private bool ShouldDebounceLiveWebWidthUpdates()");

        Assert.Contains("ApplyColumnWidth(deferWebContentWidth: ShouldDebounceLiveWebWidthUpdates());", sizeChanged, StringComparison.Ordinal);
        Assert.Contains("ApplyColumnWidth();", syncFromViewModel, StringComparison.Ordinal);
        Assert.Contains("ApplyColumnWidth();", widthDrag, StringComparison.Ordinal);
        Assert.Contains("UpdateWidthDragManualContentWidth(e.DeltaX);", hostWidthDrag, StringComparison.Ordinal);
        Assert.Contains("return;", ExtractFromMarker(hostWidthDrag, "if (e.Phase == ApplicateWebWidthDragPhase.Move)"), StringComparison.Ordinal);
        Assert.Contains("ScheduleDeferredWebAvailableContentWidth(availableContentWidth);", applyColumnWidth, StringComparison.Ordinal);
        Assert.Contains("ApplyWebAvailableContentWidth(availableContentWidth);", applyColumnWidth, StringComparison.Ordinal);
        Assert.Contains("Content.Length: > HeavyDocumentResizeContentLengthThreshold", debounceGate, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerDefersLargeTocHeadingUpdatesBehindRendererReveal()
    {
        var codeBehind = ReadViewerCodeBehind();
        var handler = ExtractMethodBody(codeBehind, "private void OnHostHeadingsChanged(");
        var unwire = ExtractMethodBody(codeBehind, "private void UnwireSharedHostEvents()");
        var rendered = ExtractMethodBody(codeBehind, "private void OnHostDocumentRendered(object? sender, EventArgs e)");
        var updater = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateDeferredHeadingUpdater.cs"));

        Assert.Contains("_headingUpdater.Apply(", handler, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(_viewModel, viewModel)", handler, StringComparison.Ordinal);
        Assert.Contains("_headingUpdater.FlushPending();", rendered, StringComparison.Ordinal);
        Assert.Contains("_headingUpdater.Invalidate();", unwire, StringComparison.Ordinal);
        Assert.Contains("LargeHeadingUpdateThreshold = 250", updater, StringComparison.Ordinal);
        Assert.Contains("LargeHeadingFlushDelay = TimeSpan.FromMilliseconds(80)", updater, StringComparison.Ordinal);
        Assert.Contains("Task.Delay(LargeHeadingFlushDelay)", updater, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Background", updater, StringComparison.Ordinal);
        Assert.Contains("public void FlushPending()", updater, StringComparison.Ordinal);
        Assert.Contains("viewModel.UpdateDocumentHeadings(snapshot);", updater, StringComparison.Ordinal);
        Assert.Contains("bool deferLargeUntilExplicitFlush", updater, StringComparison.Ordinal);
        Assert.Contains("ScheduleApply(", updater, StringComparison.Ordinal);
        // Strengthened by Part D (design 2026-07-25-toc-empty-on-open §2/§9
        // H2): defer is no longer solely "!_documentRenderedForCurrentRequest"
        // -- a same-source no-op reload re-emits headings via the CONSUMER's
        // own TryRaiseRetainedHeadingsForConsumerDebt pull (design REVISION 3
        // D1, ca045b4; corrected 2026-07-26, round-3 gate finding B8 -- this
        // is NOT a host-side re-emit, that branch was deleted from
        // ApplicateSharedWebViewHost.RequestRender), with NO fresh
        // DocumentRendered to ever flip that flag, so a >=250-heading no-op
        // reopen would defer forever without the additional conjunct. See
        // ShouldDeferLargeTocHeadingUpdatesMatchesAllFourInputCombinations
        // below for the behavioural guard this source-text pin cannot give.
        Assert.Contains(
            "deferLargeUntilExplicitFlush: deferLargeUntilExplicitFlush",
            handler,
            StringComparison.Ordinal);
        Assert.Contains("ShouldDeferLargeTocHeadingUpdates(", handler, StringComparison.Ordinal);
        Assert.Contains("_documentRenderedForCurrentRequest = true;", rendered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void ShouldDeferLargeTocHeadingUpdatesMatchesAllFourInputCombinations(
        bool documentRenderedForCurrentRequest,
        bool hasLoadedAndPaintedDocument,
        bool expectedDefer)
    {
        // Behavioural guard for Part D (design 2026-07-25-toc-empty-on-open
        // §2/§9 H2): the source-text pin above can only prove the call site
        // wires this predicate in; it cannot prove the predicate's own
        // truth table. The (false, true) row is the one this design adds --
        // a same-source no-op reload never sets _documentRenderedForCurrentRequest
        // (no fresh DocumentRendered fires), but the document is already
        // loaded AND painted, so a >=250-heading reopen must NOT defer or
        // it parks forever.
        //
        // Gate finding F4 (2026-07-26): the predicate itself moved to
        // ApplicateDeferredHeadingUpdater (the policy owner) so both
        // consumer surfaces (viewer + edit-preview) share ONE implementation
        // instead of a byte-identical duplicate each. This single table
        // replaces the two that used to pin each surface's own copy --
        // collapsed per the gate's disposition, since both copies were
        // always identical and there is now only one owner to test.
        Assert.Equal(
            expectedDefer,
            ApplicateDeferredHeadingUpdater.ShouldDeferLargeTocHeadingUpdates(
                documentRenderedForCurrentRequest,
                hasLoadedAndPaintedDocument));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    public void HasHeadingDebtMatchesAllInputCombinations(
        bool hasViewModel,
        bool consumerHasHeadings,
        bool failureViewVisible,
        bool expectedDebt)
    {
        // P1 (design work-items/active/2026-07-25-toc-empty-on-open/
        // design.md §9.4/§9.5/§9.7 claim 8): replaces claim 1's probe, the
        // deleted G9 (ApplicateSharedWebViewHostRealHostTests), which never
        // constructed a failure view anywhere in its body and could not go
        // red on the failureViewVisible conjunct -- the same setup as G2,
        // exercising only the pull's own `if (!consumerHasHeadingDebt) return
        // false;` early return.
        //
        // Row (true, false, true) -> false is DEFECT-1: a stale TOC must NOT
        // refill beside a live failure view even though the consumer's own
        // collection is empty. Row (true, false, false) -> true is the only
        // row real debt exists. Dropping the consumerHasHeadings conjunct
        // turns row (true, true, false) red; dropping the failureViewVisible
        // conjunct turns row (true, false, true) red; dropping the
        // hasViewModel conjunct turns every all-false-input row red.
        Assert.Equal(
            expectedDebt,
            ApplicateDeferredHeadingUpdater.HasHeadingDebt(hasViewModel, consumerHasHeadings, failureViewVisible));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(0.4, false)]
    [InlineData(168, false)]
    [InlineData(double.NaN, true)]
    public void HasMinimapReservationDebtMatchesAllInputs(
        double consumerReservedWidth,
        bool expectedDebt)
    {
        // Behavioural guard for the consumer half of the minimap-reservation
        // Shape-B member (work-items/decisions/2026-07-26-noop-reload-signal-
        // reemit-ownership.md). The source-text pin below can only prove the
        // call site wires this predicate in; it cannot prove its truth table.
        //
        // Row 0 -> true is the runtime-proven defect: SyncFromViewModel zeroes
        // _webMinimapReservedWidth on the document-identity transition and a
        // same-source reopen replays nothing. Row 168 -> false is the ordinary
        // sync that must NOT churn the column width. Row NaN -> true is the
        // fail-closed choice the production comment documents (a `<= 0` spelling
        // would report NO debt there and strand the width); it is unreachable
        // today, and pinned so the spelling is not "simplified" back.
        Assert.Equal(
            expectedDebt,
            ApplicateViewerView.HasMinimapReservationDebt(consumerReservedWidth));
    }

    [Fact]
    public void ViewerPullsRetainedMinimapReservationForConsumerDebtAfterRequestRender()
    {
        // TEXT PIN, not a behavioural guard -- same standing as
        // ViewerPullsRetainedHeadingsForConsumerDebtAfterRequestRender above.
        // The end-to-end coverage lives in ApplicateSharedWebViewHostRealHostTests
        // (M1..M7), which drives ApplicateWebMarkdownDocumentView.
        // TryRaiseRetainedMinimapStateForConsumerDebt directly through host.View
        // and never calls IssueRenderRequest -- so deleting the production call
        // below, or moving it before RequestRender, would leave the whole suite
        // green with nothing catching it.
        //
        // The named argument is pinned too (round-5 gate finding F1 on the
        // heading member: an unpinned argument can silently become a literal
        // while every behavioural test stays green).
        var codeBehind = ReadViewerCodeBehind();
        var issueRender = ExtractMethodBody(codeBehind, "private void IssueRenderRequest()");

        Assert.Contains(
            "TryRaiseRetainedMinimapStateForConsumerDebt(",
            issueRender,
            StringComparison.Ordinal);
        Assert.Contains(
            "consumerHasMinimapDebt: HasMinimapReservationDebt(_webMinimapReservedWidth)",
            issueRender,
            StringComparison.Ordinal);
        // Pin the left operand's existence as a precondition, or the ordering
        // assertion below passes vacuously when it is deleted (IndexOf returns
        // -1, and -1 < a positive index is still true).
        Assert.Contains(
            "_sharedHost.RequestRender(_viewModel.Document, request, transactionGeneration: transactionGeneration);",
            issueRender,
            StringComparison.Ordinal);
        Assert.True(
            issueRender.IndexOf(
                "_sharedHost.RequestRender(_viewModel.Document, request, transactionGeneration: transactionGeneration);",
                StringComparison.Ordinal)
            < issueRender.IndexOf("TryRaiseRetainedMinimapStateForConsumerDebt(", StringComparison.Ordinal),
            "The consumer-owned minimap debt pull must run AFTER RequestRender (invariant I9) -- UpdateInputs may clear _hasLoadedDocument, which the pull's guard ladder depends on.");
    }

    [Fact]
    public void TocHeadingUpdaterDefersEmptyPayloadsToAvoidCollapseFlash()
    {
        var updater = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateDeferredHeadingUpdater.cs"));

        Assert.Contains("headings.Count == 0", updater, StringComparison.Ordinal);
        Assert.Contains("ShouldDefer(headings)", updater, StringComparison.Ordinal);
    }

    [Fact]
    public void TocPanelVirtualizesHeadingRows()
    {
        var tocPanel = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateTocPanel.cs"));

        Assert.Contains("ItemsControl _itemsControl", tocPanel, StringComparison.Ordinal);
        Assert.Contains("new VirtualizingStackPanel", tocPanel, StringComparison.Ordinal);
        Assert.Contains("_itemsControl.ItemsSource = headings;", tocPanel, StringComparison.Ordinal);
        Assert.Contains("_rowIndexById[heading.Id] = index;", tocPanel, StringComparison.Ordinal);
        Assert.Contains("_itemsControl.ScrollIntoView(index);", tocPanel, StringComparison.Ordinal);
        Assert.DoesNotContain("_itemsHost.Children.Add(row);", tocPanel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TocPanelVirtualizedRowFactoryToleratesNullRecycleItem()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var panel = new ApplicateTocPanel();
            var method = typeof(ApplicateTocPanel).GetMethod("BuildHeadingRow", BindingFlags.Instance | BindingFlags.NonPublic);

            var row = method?.Invoke(panel, [null]);

            Assert.NotNull(row);
        }, CancellationToken.None);
    }

    [Fact]
    public void TocPanelActiveHeadingRefreshClearsAllMaterializedRowsBeforeScrolling()
    {
        var tocPanel = ReadTocPanelCodeBehind();
        var refresh = ExtractMethodBody(tocPanel, "private void HighlightActiveHeading(string? activeId, bool allowVirtualizedScroll)");
        var requestScroll = ExtractMethodBody(tocPanel, "private void RequestActiveHeadingScroll(string? activeId, bool allowVirtualizedScroll)");
        var scrollRequestStart = refresh.IndexOf("RequestActiveHeadingScroll(activeId, allowVirtualizedScroll);", StringComparison.Ordinal);

        Assert.True(scrollRequestStart >= 0, "HighlightActiveHeading should request active-row scrolling after refreshing rows.");
        Assert.DoesNotContain("return;", refresh[..scrollRequestStart], StringComparison.Ordinal);
        Assert.Contains("if (allowVirtualizedScroll", requestScroll, StringComparison.Ordinal);
    }

    [Fact]
    public void TocPanelQueuesActiveHeadingScrollReplayUntilVisibleLayoutIsReady()
    {
        var tocPanel = ReadTocPanelCodeBehind();
        var propertyChanged = ExtractMethodBody(tocPanel, "private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)");
        var requestScroll = ExtractMethodBody(tocPanel, "private void RequestActiveHeadingScroll(string? activeId, bool allowVirtualizedScroll)");
        var armReplay = ExtractMethodBody(tocPanel, "private void ArmActiveHeadingScrollReplay(string activeId)");
        var clearReplay = ExtractMethodBody(tocPanel, "private void ClearActiveHeadingScrollReplay()");
        var detach = ExtractMethodBody(tocPanel, "private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)");

        Assert.Contains("nameof(MainWindowViewModel.IsTocVisible)", propertyChanged, StringComparison.Ordinal);
        Assert.Contains("RequestActiveHeadingScroll(_viewModel.ActiveHeadingId, allowVirtualizedScroll: true);", propertyChanged, StringComparison.Ordinal);
        Assert.Contains("!IsVisible", requestScroll, StringComparison.Ordinal);
        Assert.Contains("!_scroll.IsAttachedToVisualTree()", requestScroll, StringComparison.Ordinal);
        Assert.Contains("_scroll.Bounds.Height <= 0", requestScroll, StringComparison.Ordinal);
        Assert.Contains("!_rowIndexById.TryGetValue(activeId, out var index)", requestScroll, StringComparison.Ordinal);
        Assert.Contains("_scroll.LayoutUpdated += OnScrollLayoutUpdatedForActiveHeadingReplay;", armReplay, StringComparison.Ordinal);
        Assert.Contains("_scroll.LayoutUpdated -= OnScrollLayoutUpdatedForActiveHeadingReplay;", clearReplay, StringComparison.Ordinal);
        Assert.Contains("ClearActiveHeadingScrollReplay();", detach, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TocPanelClearsPreviouslyActiveMaterializedRowsAfterNewActiveRow()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var panel = new ApplicateTocPanel();
            var buildHeadingRow = typeof(ApplicateTocPanel).GetMethod(
                "BuildHeadingRow",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var highlightActiveHeading = typeof(ApplicateTocPanel).GetMethod(
                "HighlightActiveHeading",
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                [typeof(string), typeof(bool)],
                modifiers: null);

            var first = Assert.IsType<Button>(buildHeadingRow?.Invoke(panel, [
                new DocumentHeading("first", 1, "First", 0),
            ]));
            var second = Assert.IsType<Button>(buildHeadingRow?.Invoke(panel, [
                new DocumentHeading("second", 2, "Second", 10),
            ]));
            var third = Assert.IsType<Button>(buildHeadingRow?.Invoke(panel, [
                new DocumentHeading("third", 2, "Third", 20),
            ]));

            highlightActiveHeading?.Invoke(panel, ["third", false]);
            Assert.Same(Brushes.LightYellow, third.Background);

            highlightActiveHeading?.Invoke(panel, ["first", false]);

            Assert.Same(Brushes.LightYellow, first.Background);
            Assert.Same(Brushes.Transparent, second.Background);
            Assert.Same(Brushes.Transparent, third.Background);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TocPanelRendersMathHeadingSegmentsWithMathView()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var panel = new ApplicateTocPanel();
            var buildHeadingRow = typeof(ApplicateTocPanel).GetMethod(
                "BuildHeadingRow",
                BindingFlags.Instance | BindingFlags.NonPublic);

            var row = Assert.IsType<Button>(buildHeadingRow?.Invoke(panel, [
                new DocumentHeading(
                    "wave",
                    1,
                    "Wave Z_{0} ports",
                    0,
                    [
                        new DocumentHeadingInline(DocumentHeadingInlineKind.Text, "Wave "),
                        new DocumentHeadingInline(DocumentHeadingInlineKind.Math, "Z_{0}"),
                        new DocumentHeadingInline(DocumentHeadingInlineKind.Text, " ports"),
                    ]),
            ]));

            // BuildHeadingContent's only call site (ApplicateTocPanel.BuildHeadingRow)
            // adds this control to a Grid column and never casts it back to a
            // concrete type; every other assertion in this test reads only
            // Panel-base members (.Children). The contract here is "a Panel-
            // derived container for the text/math segments", not "specifically
            // a StackPanel" — Assert.IsType<Panel> was an exact-type check that
            // could never pass against the StackPanel BuildHeadingContent
            // actually returns (wrong from the same commit that added both,
            // 7bdaf75). Assert.IsAssignableFrom<Panel> asserts the real contract.
            var grid = Assert.IsType<Grid>(row.Content);
            var headingContent = Assert.IsAssignableFrom<Panel>(grid.Children[1]);
            Assert.Contains(headingContent.Children, child => child is TextBlock { Text: "Wave " });
            var mathView = Assert.Single(headingContent.Children.OfType<MathView>());
            // Assert.Equal("Z_{0}", ...) is wrong too, in the same never-reached
            // tail as the Panel-type assertion above: MathView.LaTeX is not a
            // passthrough of the string handed to the setter — CSharpMath parses
            // it into a MathList and re-serializes on read, and its canonical
            // writer drops braces around a SINGLE-atom subscript/superscript
            // group as redundant ("Z_{0}" -> "Z_0"). Verified in-target: a
            // multi-atom group round-trips WITH braces intact ("Z_{ab}" stays
            // "Z_{ab}"), so this is the library's documented-by-behavior
            // canonicalization of semantically-equivalent LaTeX, not data loss.
            // NormalizeTexForRenderer itself (MarkMello-owned) leaves "Z_{0}"
            // untouched — the divergence is entirely inside the third-party
            // control.
            Assert.Equal("Z_0", mathView.LaTeX);

            // row is now a Button (a TemplatedControl), not the old Border: its
            // "mm-toc-row" Template only resolves once the control is part of a
            // styled visual tree, so a bare Measure/Arrange on the unattached
            // control (which worked for Border, which draws its Child directly
            // with no template) leaves Content unlaid-out. Host it and force a
            // layout pass instead, same as ApplicateTocPanelKeyboardAccessibilityTests.
            var window = new Window { Content = row, Width = 300, Height = 40 };
            window.Show();
            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }

            try
            {
                Assert.True(mathView.Bounds.Width > 0);
                Assert.True(mathView.Bounds.Height > 0);
            }
            finally
            {
                window.Close();
            }
            Assert.Contains(headingContent.Children, child => child is TextBlock { Text: " ports" });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionGenerationContextInheritsToConsumerWebSlot()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var parent = new Avalonia.Controls.Grid();
            var child = new Avalonia.Controls.Panel();
            parent.Children.Add(child);

            ApplicateModeTransactionContext.SetTransactionGeneration(parent, 123);

            Assert.Equal(123, ApplicateModeTransactionContext.GetTransactionGeneration(child));
        }, CancellationToken.None);
    }

    // ---- Width-drag commit policy -------------------------------------------------
    // bugs/2026-08-08-a-width-drag-overwrites-the-configured-content-width-with-its-
    // clamped-value.md. ClampManualContentWidth had no covering tests at all, so
    // these two cases are the whole guard: the first pins that a viewport-imposed
    // width is NOT written over a larger stated preference, the second pins that a
    // width the viewport CAN honour still persists exactly as before.

    private const double WidthDragHostWidth = 900;
    private const double WidthDragHostHeight = 600;

    [Fact]
    public async Task WidthDragDoesNotLowerAConfiguredWidthTheViewportCannotHonour()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 4000;
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                // Precondition, not decoration: if the harness viewport were wide
                // enough to honour the configured width there would be no clamp,
                // and the assertion below would pass for the wrong reason.
                Assert.True(
                    availableContentWidth < ConfiguredContentWidth,
                    $"The harness viewport must be too narrow for {ConfiguredContentWidth} "
                    + $"(available={availableContentWidth}), or the clamp never engages.");

                // A one-pixel pull. The column cannot move — it is already pinned at
                // the clamp ceiling — so the viewport, not the user, decides the
                // outcome.
                RaiseWidthDrag(view, deltaX: -1);

                Assert.Equal(ConfiguredContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WidthDragPersistsAWidthTheViewportCanHonour()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 700;
            const double DeltaX = -40;
            const double ExpectedContentWidth = ConfiguredContentWidth + (DeltaX * 2);
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                Assert.True(
                    availableContentWidth > ConfiguredContentWidth,
                    $"The harness viewport must be able to honour {ConfiguredContentWidth} "
                    + $"(available={availableContentWidth}), or this is not the honoured case.");
                Assert.True(
                    ExpectedContentWidth > ApplicateViewerView.MinManualContentWidth,
                    "The dragged width must stay above the resizer floor, or the floor decides instead.");

                RaiseWidthDrag(view, deltaX: DeltaX);

                Assert.Equal(ExpectedContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SuppressedWidthDragLeavesTheConfiguredWidthLiveForAWiderViewport()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 4000;
            const double WideHostWidth = 5000;
            const double DeltaX = -50;
            const double ExpectedContentWidth = ConfiguredContentWidth + (DeltaX * 2);
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                Assert.True(
                    availableContentWidth < ConfiguredContentWidth,
                    "The first viewport must clamp, or the first drag is not the suppressed case.");

                RaiseWidthDrag(view, deltaX: -1);
                Assert.Equal(ConfiguredContentWidth, viewModel.ContentWidthSetting);

                // The window is widened past the configured width. The suppressed
                // drag must not have stranded the live column at the old clamp
                // ceiling: the next gesture has to start from the configured width
                // the setting still states, not from the width the narrow viewport
                // imposed.
                view.Measure(new Size(WideHostWidth, WidthDragHostHeight));
                view.Arrange(new Rect(0, 0, WideHostWidth, WidthDragHostHeight));
                Assert.True(
                    ApplicateViewerView.CalculateAvailableContentWidth(
                        view.Bounds.Width,
                        resizeReservedWidth: 0,
                        ReadingLayoutMetrics.DocumentHorizontalPadding,
                        useWebRenderer: true) >= ConfiguredContentWidth,
                    "The widened viewport must be able to honour the configured width.");

                RaiseWidthDrag(view, deltaX: DeltaX);

                Assert.Equal(ExpectedContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    // Signature is (requested, persisted, available) -- the ceiling is now an
    // INPUT to the decision rather than something inferred from the clamp's
    // output, so every row states the window it is judged in. 724 is the
    // harness ceiling (see the arithmetic below).
    [Theory]
    // Both conditions hold: the request fits the window AND the stated width
    // fits it, so the gesture's frame was honest. Persists.
    [InlineData(620, 700, 724, true)]
    [InlineData(620, 500, 724, true)]
    // SPLIT from the row above. The pre-2026-08-12 table carried
    // (requested 620, applied 620, persisted 700, true) and never pinned the
    // ceiling at all -- "applied == requested" was compatible with any window
    // wide enough. Pin it, and the same two widths give opposite verdicts:
    // at a ceiling of 650 the stated 700 is latched, the handle is drawn 25 px
    // in from where the gesture believes it is, and nothing produced there is
    // an expression of intent.
    [InlineData(620, 700, 650, false)]
    // The request is above the ceiling: a width the screen could not show, and
    // storing it would lower (first row) or raise (second) a stated preference
    // into a state the handle cannot drag back out of. Suppressed.
    [InlineData(3990, 4000, 724, false)]
    [InlineData(725, 4000, 724, false)]
    // FLIPPED 2026-08-12, and FORCED -- not a judgement call. Both rows used to
    // read `true` under the "only-forward raising" policy: a ceiling-limited
    // drag was allowed to commit whenever the write RAISED the stored width.
    // That policy stored a value derived from THIS window's ceiling, which is
    // exactly what AWideningDragAtAFractionalCeilingDoesNotManufactureAConstraint
    // forbids. The oracle and the old rows cannot both stand; the rows lose.
    [InlineData(3990, 500, 724, false)]
    [InlineData(3990, 724, 724, false)]
    // FLIPPED 2026-08-12, and this one is a FREE CHOICE -- no oracle forced it.
    // It used to read `true` because the floor is a domain constant and the
    // resulting number therefore looked like something a user could mean. That
    // was fitting the policy to the number. In the latched state (stated 4000,
    // ceiling 724) the dishonest thing is the FRAME, not one particular value:
    // the gesture starts at 4000, the handle is drawn at 724, and the dead zone
    // is (4000-724)/2 = 1638 px. No width produced through that frame expresses
    // an intention, and "except the floor" is not a principled exemption from
    // it. The capability is not lost -- see the (200, 500, 724, true) row, where
    // the frame is honest and the floor pull still commits -- and in the latched
    // state the floor is only reachable by leftward travel a single monitor
    // cannot supply anyway.
    [InlineData(100, 4000, 724, false)]
    // The floor pull WHERE IT IS REACHABLE. Stated 500 fits the 724 window, so
    // the handle is exactly where the gesture thinks it is; pulling past the
    // narrow end is then a real choice and persists.
    [InlineData(200, 500, 724, true)]
    // The kill that destroyed the previous design. Stated 500 is UNDER the
    // ceiling, so nothing is latched -- yet the raw deltaX reaches the host
    // unclamped, and +1107 px of travel asks for 2714 while the column sat at
    // 724 the whole time. Storing that would put the stated width above the
    // ceiling, and every subsequent gesture would be suppressed: the handle
    // dies permanently. The first conjunct is the only thing that stops it.
    [InlineData(2714, 500, 724, false)]
    // Boundary on P <= A: the stated width is exactly the ceiling. Nothing is
    // latched, the dead zone is zero, so the gesture is honest.
    [InlineData(700, 724, 724, true)]
    // Boundary on R <= A: the request is exactly the ceiling. The screen can
    // show it, so it is a width the user could have meant.
    [InlineData(724, 500, 724, true)]
    // Non-finite inputs fall to the fail-closed side. NEITHER of these two rows
    // guards double.IsFinite any more: NaN <= 724 is already false, so the
    // comparisons suppress on their own. Only the negative-infinity row below
    // does -- see its comment.
    [InlineData(double.NaN, 4000, 724, false)]
    [InlineData(3990, double.NaN, 724, false)]
    // THE ONLY ROW THAT GUARDS double.IsFinite. Negative infinity is the one
    // input where R <= A is TRUE and both conjuncts would therefore pass, so
    // without the finiteness check a non-finite delta would reach the setter
    // and silently store the persistable floor.
    [InlineData(double.NegativeInfinity, 500, 724, false)]
    public void ShouldPersistWidthDragSeparatesAChosenWidthFromAnImposedOne(
        double requestedContentWidth,
        double persistedContentWidth,
        double availableContentWidth,
        bool expectedPersist)
    {
        Assert.Equal(
            expectedPersist,
            ApplicateViewerView.ShouldPersistWidthDrag(
                requestedContentWidth,
                persistedContentWidth,
                availableContentWidth));
    }

    // ---- Width-drag commit policy: past the dead zone ------------------------------
    // bugs/2026-08-08-a-width-drag-overwrites-the-configured-content-width-with-its-
    // clamped-value.md, "## STILL LIVE AT HEAD". The three tests above only ever pull
    // ONE pixel at a clamped configuration, which is inside the dead zone the
    // unclamped drag origin creates. These two walk the gesture across the dead-zone
    // boundary -- the point where the OLD predicate's first disjunct turned true
    // again and let the destructive write through.
    //
    // Arithmetic at the harness constants (re-derived, not taken from the record):
    // available = max(320, 900 - 0 - 144 - 32) = 724; requested = 4000 + deltaX * 2.
    //   deltaX = -1600 -> requested 800 > 724 -> the request itself is a width this
    //                     window cannot show, so R <= A refuses it.
    //   deltaX = -1700 -> requested 600 <= 724, so R <= A is satisfied and the OLD
    //                     predicate committed 600 over 4000. P <= A is what refuses
    //                     it now: the stated 4000 is latched against a 724 ceiling,
    //                     so this gesture opened with a (4000-724)/2 = 1638 px dead
    //                     zone and its 100 px of further travel is not a statement
    //                     about width at all.
    // Both assert the same CORRECT behaviour: a gesture whose frame the viewport had
    // already falsified must not consume the stated preference, and crossing below
    // the ceiling does not make that frame retroactively honest.

    private const double WidthDragDeadZoneDeltaX = -1600;
    private const double WidthDragPastDeadZoneDeltaX = -1700;

    [Fact]
    public async Task WidthDragInsideTheDeadZoneLeavesTheConfiguredWidthIntact()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 4000;
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                var requested = ApplicateViewerView.CalculateWidthDragContentWidth(
                    ConfiguredContentWidth,
                    WidthDragDeadZoneDeltaX);

                // Precondition: this delta must still be INSIDE the dead zone, i.e.
                // the request must remain above what the viewport can give. If it
                // were not, this test would be the crossing case wearing the wrong
                // name.
                Assert.True(
                    requested > availableContentWidth,
                    $"requested={requested} must stay above available={availableContentWidth}, "
                    + "or this is no longer the dead-zone case.");

                RaiseWidthDrag(view, deltaX: WidthDragDeadZoneDeltaX);

                Assert.Equal(ConfiguredContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WidthDragPastTheDeadZoneMustNotDestroyTheConfiguredWidth()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 4000;
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                var requested = ApplicateViewerView.CalculateWidthDragContentWidth(
                    ConfiguredContentWidth,
                    WidthDragPastDeadZoneDeltaX);

                // Preconditions that make this the crossing case and nothing else:
                // the viewport still cannot honour the configured width (so the
                // handle was drawn at the ceiling and the gesture began 3276 px away
                // from where the user sees it), yet 100 px of further travel has
                // taken the request BELOW that ceiling.
                Assert.True(
                    availableContentWidth < ConfiguredContentWidth,
                    $"available={availableContentWidth} must be short of {ConfiguredContentWidth}, "
                    + "or there is no dead zone to cross.");
                Assert.True(
                    requested < availableContentWidth,
                    $"requested={requested} must have crossed below available="
                    + $"{availableContentWidth}, or the dead zone was never left.");
                Assert.True(
                    requested > ApplicateViewerView.MinManualContentWidth,
                    "The crossing width must stay above the resizer floor, or the floor "
                    + "decides the outcome instead of the ceiling policy.");

                RaiseWidthDrag(view, deltaX: WidthDragPastDeadZoneDeltaX);

                // The gesture asked for 600 while the column it started from was
                // pinned at 724 by a viewport too narrow for the stated 4000. The
                // user never expressed 600 as a replacement for 4000; he expressed
                // 100 px of travel past a boundary he cannot see. The stated
                // preference must survive it.
                Assert.Equal(ConfiguredContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    // ---- Width-drag commit policy: the UNLATCHED outward gesture --------------------
    // decisions/2026-08-11-the-width-preference-cannot-hold-two-quantities.md, design 4.
    // This is the quadrant nobody examined until the fifth design, and it is the ONLY
    // end-to-end guard on ShouldPersistWidthDrag's `R <= A` conjunct
    // (ApplicateViewerView.cs:938). Delete that conjunct and the code reverts to the
    // refuted design 4 -- which passes BOTH of the other two oracles
    // (WidthDragPastTheDeadZoneMustNotDestroyTheConfiguredWidth and
    // AWideningDragAtAFractionalCeilingDoesNotManufactureAConstraint), because in
    // design 4's failing case the stated width is UNDER the ceiling and the
    // ceiling-fossil oracle never fires. That coverage hole is exactly what let the
    // dead design through review, so this test is not optional decoration.
    //
    // The trap it pins: nothing is latched (stated 500 < ceiling 724), the handle's
    // PICTURE clamps at the viewport edge, but the raw deltaX reaches the host
    // unclamped. +1107 px of travel asks for 500 + 2214 = 2714 while the column sat at
    // 724 for the whole gesture. Store 2714 and the stated width is now ABOVE the
    // ceiling: the next gesture starts from 2714, its maximum leftward travel is
    // bounded by the physical screen, the request never falls back under 724, and
    // every subsequent gesture is suppressed. The handle is dead permanently.
    private const double WidthDragUnlatchedOutwardDeltaX = 1107;

    [Fact]
    public async Task AnOutwardWidthDragCannotStoreAWidthThisWindowCannotExpress()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 500;
            var (view, viewModel, availableContentWidth) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                var requested = ApplicateViewerView.CalculateWidthDragContentWidth(
                    ConfiguredContentWidth,
                    WidthDragUnlatchedOutwardDeltaX);

                // Preconditions, stated explicitly because they are what make this
                // quadrant distinct from every other test in this file. UNLATCHED:
                // the window can already express the stated width, so there is no
                // dead zone and the P <= A conjunct is satisfied -- it cannot be
                // what saves this case. OVERSHOOT: the gesture nevertheless asks for
                // a width the window cannot show.
                Assert.True(
                    ConfiguredContentWidth < availableContentWidth,
                    $"configured={ConfiguredContentWidth} must sit BELOW available="
                    + $"{availableContentWidth}, or this is the latched case and the second "
                    + "conjunct would decide it instead.");
                Assert.True(
                    requested > availableContentWidth,
                    $"requested={requested} must exceed available={availableContentWidth}, "
                    + "or the gesture never overshoots and there is nothing to refuse.");

                RaiseWidthDrag(view, deltaX: WidthDragUnlatchedOutwardDeltaX);

                Assert.Equal(ConfiguredContentWidth, viewModel.ContentWidthSetting);

                // The invariant, asserted as an invariant and not just as a number:
                // a drag cannot store a width this window cannot express. Stated
                // separately from the equality above because it is the property that
                // has to survive future changes to the commit value, and the equality
                // alone would go green on a fix that merely happened to pick 500.
                Assert.True(
                    viewModel.ContentWidthSetting <= availableContentWidth,
                    $"stored={viewModel.ContentWidthSetting} exceeds available="
                    + $"{availableContentWidth}. A drag cannot store a width this window "
                    + "cannot express: once it does, the handle starts every later gesture "
                    + "from a number off the screen and can never come back under the "
                    + "ceiling, so the resizer is dead for good.");
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    // ---- Width disclosure: a fractional ceiling round trip --------------------------
    // bugs/2026-08-11-the-width-disclosure-can-state-a-permanently-false-claim.md.
    // A configured width BELOW the live ceiling plus an outward drag used to commit
    // through the OLD predicate's second disjunct (the "only-forward raising" escape,
    // deleted 2026-08-12), and ContentWidthSetting rounded the fractional ceiling UP
    // to an int. The next layout could then only deliver the unrounded ceiling, which
    // is strictly less than the value just stored.
    //
    // ShouldPersistWidthDrag's R <= A refuses the request that USED to reach the store,
    // so the ceiling A itself no longer reaches the preference. It does NOT close the
    // round trip, and the wording that stood here until 2026-08-21 -- "no ceiling-derived
    // number ever reaches the preference" -- was read as saying that it did. Corrected
    // after the claim was refuted by measurement against the shipped code: the gate
    // compares doubles, but ContentWidthSetting stores
    // (int)Math.Round(value, MidpointRounding.AwayFromZero) AFTER the gate has passed,
    // so a request the gate admits can still be rounded past A on the way in. Measured
    // on this file's own geometry (bounds 900, reservation 168.2 -> A = 555.8):
    //
    //   P=500  R=554.6  gate=True  stored=555  delivered=555.0  CONSTRAINED=False
    //   P=500  R=555.6  gate=True  stored=556  delivered=555.8  CONSTRAINED=True
    //
    // The second row is the same permanently-false disclosure the record is about,
    // reached by a different route: the application rounds its own request up past a
    // width the window could have honoured, then reports the window is too narrow. The
    // admitting window is R in [555.5, 555.8]; it opens only where A's fractional part
    // exceeds 0.5, and is (frac(A) - 0.5) px wide -- about 0.15 px of pointer travel
    // here, since CalculateWidthDragContentWidth moves R by 2 px per px of travel.
    //
    // WHAT THE TEST BELOW DOES AND DOES NOT COVER. It covers the ceiling-derived commit
    // the record named. It does NOT reach that rounding: OutwardDeltaX is 1000, which
    // CalculateWidthDragContentWidth turns into R = 2500, far above A, so the gate
    // refuses long before any rounding happens. Nothing here is a regression guard for
    // the round-up. That defect is filed separately, and the assertion below is
    // deliberately left as it stands.
    //
    // The fractional ceiling comes from the minimap reservation, which is the one
    // input on this path that is a raw renderer-reported double: TryReadMinimapState
    // (ApplicateWebMarkdownDocumentView.cs) range-checks it -- finite, not negative,
    // and under MaxRendererReportedMinimapReservedWidth -- and does not round it. Host
    // bounds cannot supply the fraction here -- Avalonia layout rounding snaps
    // Bounds.Width to whole pixels at the headless scale of 1.
    private const double FractionalMinimapReservedWidth = 168.2;

    [Fact]
    public async Task AWideningDragAtAFractionalCeilingDoesNotManufactureAConstraint()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 500;
            const double OutwardDeltaX = 1000;
            var (view, viewModel, _) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                RaiseMinimapState(view, visible: true, reservedWidth: FractionalMinimapReservedWidth);

                var ceiling = ApplicateViewerView.CalculateAvailableContentWidth(
                    view.Bounds.Width,
                    FractionalMinimapReservedWidth,
                    ReadingLayoutMetrics.DocumentHorizontalPadding,
                    useWebRenderer: true);

                // Preconditions. Both are the record's own: the ceiling must carry a
                // fractional part that rounds UP, and the configured width must sit
                // BELOW it -- so nothing stated is at risk and the commit is the
                // deliberate only-forward one, not the destructive one.
                Assert.True(
                    ceiling - Math.Floor(ceiling) >= 0.5,
                    $"ceiling={ceiling} must round up, or the manufactured gap cannot appear.");
                Assert.True(
                    ConfiguredContentWidth < ceiling,
                    $"configured={ConfiguredContentWidth} must be below ceiling={ceiling}, "
                    + "or this is the truncating case rather than the widening one.");

                RaiseWidthDrag(view, deltaX: OutwardDeltaX);

                // What ApplyColumnWidth would publish on the next pass, taken from
                // the same private computation its own `visibleContentWidth` local
                // comes from (ApplyColumnWidth, ApplicateViewerView.cs:1009-1010).
                // The harness has no shared host, so the guarded write in the same
                // method (ApplicateViewerView.cs:1048) never runs and the value has
                // to be read from the producer rather than observed on the way past.
                var delivered = ReadClampedContentWidth(view, viewModel);

                // The claim under test is that the shortfall is STABLE, not a
                // one-pass rounding blip. A second layout pass at the same geometry
                // must therefore deliver the same number: the clamp is a pure
                // function of bounds, reservation and the stored width, and the
                // commit changed only the last of those -- upward.
                view.Measure(new Size(WidthDragHostWidth, WidthDragHostHeight));
                view.Arrange(new Rect(0, 0, WidthDragHostWidth, WidthDragHostHeight));
                Assert.Equal(delivered, ReadClampedContentWidth(view, viewModel));

                viewModel.DeliveredContentWidth = delivered;

                // WHY THIS ASSERTION AND NOT `Assert.False(IsContentWidthConstrained)`.
                //
                // This test asserted exactly that until 2026-08-11, and it was
                // INVERTED. `IsContentWidthConstrained == false` is algebraically
                // equivalent to "the stored width is at most the ceiling", so it
                // admitted only two implementations: keep a ceiling-derived value in
                // the preference -- which IS the defect -- or make the outward gesture
                // a no-op, which is backward (the column would snap back on release,
                // and it does not do that today). It also went GREEN on the workaround
                // of rounding the ceiling DOWN instead of up, while a viewport
                // measurement still sat in the preference slot. A test that passes the
                // workaround and fails the correct fix would have steered the next
                // implementer into the workaround.
                //
                // The defect is narrower than the hint text and is design-neutral: the
                // application stored a number it derived from THIS window's ceiling.
                // Widening the window is what exposes it -- a stated width survives the
                // widening, a fossil of the old viewport does not.
                const double WidenedHostWidth = WidthDragHostWidth * 8;
                view.Measure(new Size(WidenedHostWidth, WidthDragHostHeight));
                view.Arrange(new Rect(0, 0, WidenedHostWidth, WidthDragHostHeight));
                var deliveredAfterWidening = ReadClampedContentWidth(view, viewModel);

                Assert.False(
                    Math.Abs(deliveredAfterWidening - ceiling) < 1.0,
                    $"stored={viewModel.ContentWidthSetting} still delivers "
                    + $"{deliveredAfterWidening} at a window {WidenedHostWidth} wide, which is the "
                    + $"ceiling {ceiling} of the NARROW window it was dragged in. The application "
                    + "stored its own measurement of one window as the user's stated preference, so "
                    + "the preference is now a fossil of a viewport rather than an intention. Any "
                    + "correct fix stores either the width the gesture asked for or nothing at all; "
                    + "both survive this widening. Rounding the ceiling down instead of up does not.");
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    // Pins the COMMIT VALUE, which the tests above cannot: every one of them uses
    // whole-pixel arithmetic, where "commit the request" and any monotone rounding of
    // it produce the same integer. FinishWidthHandleDrag (ApplicateViewerView.cs:806)
    // hands ContentWidthSetting the raw request and nothing else -- the setter
    // (MainWindowViewModel.cs:557) owns the round-to-1px, and a second opinion about
    // rounding on the drag path would be a second place the stored number could
    // diverge from the one the gate approved.
    //
    // Arithmetic, all inside the honest frame so the gate is not what is under test:
    // ceiling = max(320, 900 - 168.2 - 144 - 32) = 555.8; stated 500 <= 555.8 and
    // requested = 500 + 27.3 * 2 = 554.6 <= 555.8, so ShouldPersistWidthDrag returns
    // true and the commit runs. The setter rounds 554.6 away from zero to 555.
    // Math.Floor on the drag path would store 554 instead, and that one-pixel loss is
    // the whole detectable difference.
    private const double WidthDragFractionalOutwardDeltaX = 27.3;

    [Fact]
    public async Task AWidthDragCommitsTheRequestItselfRatherThanARoundedDownCopy()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            const double ConfiguredContentWidth = 500;
            const double ExpectedStoredContentWidth = 555;
            var (view, viewModel, _) = CreateWidthDragHarness(ConfiguredContentWidth);
            try
            {
                RaiseMinimapState(view, visible: true, reservedWidth: FractionalMinimapReservedWidth);

                var ceiling = ApplicateViewerView.CalculateAvailableContentWidth(
                    view.Bounds.Width,
                    FractionalMinimapReservedWidth,
                    ReadingLayoutMetrics.DocumentHorizontalPadding,
                    useWebRenderer: true);
                var requested = ApplicateViewerView.CalculateWidthDragContentWidth(
                    ConfiguredContentWidth,
                    WidthDragFractionalOutwardDeltaX);

                // Preconditions. Both conjuncts of the gate must hold, so that what
                // this test measures is the commit VALUE and not the decision; and
                // the request must carry a fractional part that rounds UP, or
                // rounding and flooring are indistinguishable.
                Assert.True(
                    ConfiguredContentWidth <= ceiling && requested <= ceiling,
                    $"configured={ConfiguredContentWidth} and requested={requested} must both "
                    + $"fit ceiling={ceiling}, or the gate suppresses and nothing is committed.");
                Assert.True(
                    requested - Math.Floor(requested) >= 0.5,
                    $"requested={requested} must round UP, or Math.Floor on the commit path "
                    + "would be undetectable.");

                RaiseWidthDrag(view, deltaX: WidthDragFractionalOutwardDeltaX);

                Assert.Equal(ExpectedStoredContentWidth, viewModel.ContentWidthSetting);
            }
            finally
            {
                view.Dispose();
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Reproduces <c>ApplyColumnWidth</c>'s own
    /// <c>ClampManualContentWidth(_manualContentWidth ?? ContentWidthSetting)</c>
    /// (ApplyColumnWidth, ApplicateViewerView.cs:1009-1010) against the view's live
    /// state, so the delivered width under test is the producer's number and not a
    /// second copy of the clamp policy written in the test.
    /// </summary>
    private static double ReadClampedContentWidth(ApplicateViewerView view, MainWindowViewModel viewModel)
    {
        var manualField = typeof(ApplicateViewerView).GetField(
            "_manualContentWidth",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var clamp = typeof(ApplicateViewerView).GetMethod(
            "ClampManualContentWidth",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        var desired = (double?)manualField.GetValue(view) ?? viewModel.ContentWidthSetting;
        return (double)clamp.Invoke(view, [desired])!;
    }

    /// <summary>
    /// Delivers one renderer minimap-state report through the viewer's real
    /// handler, the same way <see cref="RaiseWidthDrag"/> delivers a gesture.
    /// </summary>
    private static void RaiseMinimapState(ApplicateViewerView view, bool visible, double reservedWidth)
    {
        var handler = typeof(ApplicateViewerView).GetMethod(
            "OnHostMinimapStateChanged",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        handler.Invoke(view, [null, new ApplicateWebMinimapStateEventArgs(visible, reservedWidth)]);
    }

    /// <summary>
    /// Builds a viewer bound to a real view model and laid out at a fixed size.
    /// No Window and no shared host: the drag-commit path reads only the view's
    /// own <c>Bounds</c> (through ClampManualContentWidth) and the view model, so
    /// an explicit Measure/Arrange gives a deterministic viewport without
    /// depending on a theme being present to template a Window.
    /// </summary>
    private static (ApplicateViewerView View, MainWindowViewModel ViewModel, double AvailableContentWidth)
        CreateWidthDragHarness(double configuredContentWidth)
    {
        var viewModel = MinimalMainWindowViewModelFactory.Create();
        viewModel.ContentWidthSetting = configuredContentWidth;
        Assert.Equal(configuredContentWidth, viewModel.ContentWidthSetting);

        var view = new ApplicateViewerView { DataContext = viewModel };
        view.Measure(new Size(WidthDragHostWidth, WidthDragHostHeight));
        view.Arrange(new Rect(0, 0, WidthDragHostWidth, WidthDragHostHeight));
        Assert.Equal(WidthDragHostWidth, view.Bounds.Width);

        // Mirrors ClampManualContentWidth's own inputs: no minimap reservation is
        // reported without a shared host, and the view's horizontal padding comes
        // from the same canonical metric the view model exposes.
        var availableContentWidth = ApplicateViewerView.CalculateAvailableContentWidth(
            view.Bounds.Width,
            resizeReservedWidth: 0,
            ReadingLayoutMetrics.DocumentHorizontalPadding,
            useWebRenderer: true);

        return (view, viewModel, availableContentWidth);
    }

    /// <summary>
    /// Replays one complete renderer-driven width gesture (Start / Move / End)
    /// through the viewer's real handler. <paramref name="deltaX"/> is cumulative
    /// from the gesture start, exactly as the renderer reports it.
    /// </summary>
    private static void RaiseWidthDrag(ApplicateViewerView view, double deltaX)
    {
        var handler = typeof(ApplicateViewerView).GetMethod(
            "OnHostWidthDragRequested",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        handler.Invoke(view, [null, new ApplicateWebWidthDragEventArgs(ApplicateWebWidthDragPhase.Start, 0)]);
        handler.Invoke(view, [null, new ApplicateWebWidthDragEventArgs(ApplicateWebWidthDragPhase.Move, deltaX)]);
        handler.Invoke(view, [null, new ApplicateWebWidthDragEventArgs(ApplicateWebWidthDragPhase.End, deltaX)]);
    }

    private static string ReadViewerCodeBehind()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateViewerView.cs"));

    private static string ReadTocPanelCodeBehind()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateTocPanel.cs"));

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} should exist.");

        var braceStart = source.IndexOf('{', start);
        Assert.True(braceStart >= 0, $"{signature} should have a body.");

        var depth = 0;
        for (var index = braceStart; index < source.Length; index++)
        {
            depth += source[index] switch
            {
                '{' => 1,
                '}' => -1,
                _ => 0,
            };

            if (depth == 0)
            {
                return source[braceStart..(index + 1)];
            }
        }

        throw new InvalidOperationException($"{signature} body was not closed.");
    }

    private static string ExtractFromMarker(string source, string marker)
    {
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{marker} should exist.");
        return source[start..];
    }
}
