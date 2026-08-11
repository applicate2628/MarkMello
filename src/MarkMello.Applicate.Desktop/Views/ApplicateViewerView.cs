using System;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkMello.Applicate.Desktop.Diagnostics;
using MarkMello.Applicate.Desktop.Rendering;
using MarkMello.Domain;
using MarkMello.Presentation.ViewModels;
using SysMath = System.Math;

namespace MarkMello.Applicate.Desktop.Views;

/// <summary>
/// Read-only viewer surface for the active document. WebView2 is the only
/// renderer; failure routes through <see cref="ApplicateRendererFailureView"/>.
///
/// Phase 4 collapses this control to a passive slot owner that delegates the
/// rendered surface to <see cref="IApplicateSharedWebViewHost"/>. The host
/// reparents the shared WebView into <c>_webSlot</c> when the viewer is
/// visible, owns the slot's <c>IsVisible</c> across SWITCHING ↔ COMMITTED
/// transitions, and surfaces runtime / per-document failures through
/// <see cref="IApplicateSharedWebViewHost.RendererFailed"/>.
/// </summary>
public sealed class ApplicateViewerView : UserControl, IDisposable
{
    private const double WheelStepMultiplier = 6.0;
    private const int HeavyDocumentResizeContentLengthThreshold = 256 * 1024;
    private static readonly TimeSpan HeavyDocumentResizeContentWidthDebounce = TimeSpan.FromMilliseconds(120);
    /// <summary>
    /// Backwards-compatible re-export of
    /// <see cref="ApplicateDocumentLayout.MinManualContentWidth"/>. The
    /// canonical owner is <see cref="ApplicateDocumentLayout"/>; this
    /// alias keeps existing test-surface and shared-document-view callers
    /// working without churning their references in this audit pass.
    /// </summary>
    internal const double MinManualContentWidth = ApplicateDocumentLayout.MinManualContentWidth;
    private const double ViewportHorizontalGutter = 32.0;

    // _webSlot owns the airspace the shared WebView lives in while the
    // viewer is the active consumer. The shared host flips _webSlot.IsVisible
    // between SWITCHING (false) and COMMITTED (true). The right margin
    // reserves room for the Avalonia ScrollBar overlay (mounted as a sibling
    // by the shared-host wiring above) so the WebView2 HWND does not paint
    // into the scrollbar strip via Win32 z-order. Width comes from
    // ApplicateDocumentLayout.GetWebSlotScrollBarGutter which reads the
    // canonical ScrollBarSize theme resource — same value that drives the
    // ScrollBar style's painted width, so reservation and bar agree.
    private readonly Panel _webSlot = new()
    {
        UseLayoutRounding = true,
        Margin = ApplicateDocumentLayout.GetWebSlotScrollBarGutter(),
    };
    private readonly ScrollViewer _scroll;
    private readonly Border _scrollContentFrame;
    private readonly Border _column;
    private readonly Grid _documentShell;
    private readonly Grid _documentLayer;
    private readonly IApplicateSharedWebViewHost? _sharedHost;
    private readonly ApplicateRendererFailureView _failureView;
    private readonly DispatcherTimer _resizeContentWidthTimer;
    private readonly ApplicateDeferredHeadingUpdater _headingUpdater = new();
    private bool _documentRenderedForCurrentRequest;
    private WebViewHostScrollBarOverlay? _scrollBarOverlay;
    private MainWindowViewModel? _viewModel;
    private bool _isDraggingWidth;
    private double _dragStartWidth;
    // The width the CURRENT gesture asked for, before ClampManualContentWidth
    // reduced it to what the live viewport can show. _manualContentWidth holds
    // the outcome; this holds the request. The pair is what
    // ShouldPersistWidthDrag needs at commit time to tell a width the user
    // chose from a width the viewport chose for him. Drag-scoped: seeded at
    // Start, rewritten on every Move/End.
    private double _widthDragRequestedContentWidth;
    private double? _manualContentWidth;
    private double _lastViewModelContentWidth;
    private double _lastReadingProgress;
    private double? _pendingScrollRestoreProgress;
    private Stopwatch? _widthDragPerfStopwatch;
    private int _widthDragMoveEvents;
    private int _widthDragApplyCalls;
    private double _widthDragMaxApplyMs;
    // F-04 fix: initialize to 0.0; SyncFromViewModel is the sole writer.
    // The previous 144.0 default was a phantom value mirroring the
    // edit-preview's hardcoded padding sum; it was always overwritten
    // before any render so the literal misled readers about the source
    // of truth (ReadingLayoutMetrics.GetDocumentHorizontalPadding).
    private double _documentHorizontalPadding;
    private double _webMinimapReservedWidth;
    private MarkdownSource? _lastDocumentSource;
    private bool _hostEventsWired;
    private bool _isAttachedToHost;
    private bool _hasValidBounds;
    private bool _pendingWebSlotLayoutMount;
    private double _pendingAvailableContentWidth = double.NaN;

    public ApplicateViewerView(
        IApplicateHtmlMarkdownRenderer? htmlRenderer = null,
        IApplicateShellAssetBundleFactory? shellAssetFactory = null,
        IApplicateSharedWebViewHost? sharedHost = null)
    {
        // htmlRenderer / shellAssetFactory parameters preserved for ctor
        // compatibility with the legacy IDataTemplate; the renderer is now
        // owned exclusively by the shared host. The parameters are silently
        // ignored — keeping them in the signature avoids breaking
        // ApplicateViewerTemplate's three-arg construction call.
        _ = htmlRenderer;
        _ = shellAssetFactory;
        _sharedHost = sharedHost;

        _failureView = new ApplicateRendererFailureView
        {
            IsVisible = false,
        };
        _resizeContentWidthTimer = new DispatcherTimer
        {
            Interval = HeavyDocumentResizeContentWidthDebounce,
        };
        _resizeContentWidthTimer.Tick += OnResizeContentWidthTimerTick;

        // documentLayer hosts the WebView slot and the optional failure
        // overlay. The Avalonia ScrollBar overlay (mounted once the host
        // attaches the View) is added directly into documentLayer too — see
        // EnsureSharedHostMounted.
        _documentLayer = new Grid { UseLayoutRounding = true };
        _documentLayer.Children.Add(_webSlot);
        _documentLayer.Children.Add(_failureView);

        _documentShell = new Grid { UseLayoutRounding = true };
        _documentShell.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        Grid.SetColumn(_documentLayer, 0);
        _documentShell.Children.Add(_documentLayer);

        _column = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            UseLayoutRounding = true,
            Child = _documentShell,
        };

        _scrollContentFrame = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            UseLayoutRounding = true,
            Child = _column,
        };

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            // WebView owns its internal scroll, so the outer Avalonia
            // ScrollViewer stays in disabled mode. Kept as a wrapper so the
            // outer host layout (welcome screen, error states) can still
            // place this control without measuring through the WebView2
            // HWND.
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            UseLayoutRounding = true,
            Content = new Grid
            {
                UseLayoutRounding = true,
                Children =
                {
                    _scrollContentFrame,
                },
            },
        };
        _scroll.ScrollChanged += OnScrollChanged;
        _scroll.AddHandler(InputElement.PointerWheelChangedEvent, OnPointerWheelChanged, RoutingStrategies.Tunnel);

        Content = new Grid
        {
            UseLayoutRounding = true,
            Children =
            {
                _scroll,
            },
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as MainWindowViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Subscribe to ancestor visibility flips so we only AttachTo when
        // the bridge-controlled outer slot actually shows the viewer to the
        // user. The bridge toggles viewerSlot/editSlot IsVisible — we hook
        // both this control's own IsVisible and walk up to find an ancestor
        // ContentControl/Panel that the bridge owns.
        AttachedToVisualTree += OnAnyAttachmentChange;
        DetachedFromVisualTree += OnAnyAttachmentChange;
        PropertyChanged += OnViewerPropertyChanged;
        AttachAncestorVisibilityListeners();
        OnEffectiveVisibilityChanged();
        SyncFromViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AttachedToVisualTree -= OnAnyAttachmentChange;
        DetachedFromVisualTree -= OnAnyAttachmentChange;
        PropertyChanged -= OnViewerPropertyChanged;
        DetachAncestorVisibilityListeners();
        ReleasePendingWebSlotLayoutMount();
        UnwireSharedHostEvents();
        _resizeContentWidthTimer.Stop();
        _pendingAvailableContentWidth = double.NaN;
        AttachViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    private readonly System.Collections.Generic.List<Avalonia.Visual> _ancestorListeners = new();

    private void OnAnyAttachmentChange(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachAncestorVisibilityListeners();
        AttachAncestorVisibilityListeners();
        OnEffectiveVisibilityChanged();
    }

    private void AttachAncestorVisibilityListeners()
    {
        for (Avalonia.Visual? v = this; v is not null; v = v.GetVisualParent())
        {
            v.PropertyChanged += OnAncestorPropertyChanged;
            _ancestorListeners.Add(v);
        }
    }

    private void DetachAncestorVisibilityListeners()
    {
        foreach (var v in _ancestorListeners)
        {
            v.PropertyChanged -= OnAncestorPropertyChanged;
        }
        _ancestorListeners.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            OnEffectiveVisibilityChanged();
        }
    }

    private void OnViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            OnEffectiveVisibilityChanged();
        }
    }

    private void OnEffectiveVisibilityChanged()
    {
        if (IsEffectivelyVisible)
        {
            SyncFromViewModel();
        }
        else
        {
            _isAttachedToHost = false;
            _documentRenderedForCurrentRequest = false;
            _headingUpdater.Invalidate();
            // F-05 fix: hand consumer ownership of the scrollbar overlay
            // back to the inactive state when this view stops being the
            // shared WebView's owner.
            if (_scrollBarOverlay is not null)
            {
                _scrollBarOverlay.IsAttachedToHost = false;
            }
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        if (!_hasValidBounds && Bounds.Width > 0 && Bounds.Height > 0)
        {
            // First measured layout rectangle — release the startup gate and
            // perform a single full sync with real geometry. This replaces the
            // 3 phantom-width renders that previously fired before the layout
            // pass completed.
            _hasValidBounds = true;
            SyncFromViewModel();
            return;
        }

        ApplyColumnWidth(deferWebContentWidth: ShouldDebounceLiveWebWidthUpdates());
    }

    private void AttachViewModel(MainWindowViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ScrollToHeadingRequested -= OnViewModelScrollToHeadingRequested;
            _viewModel.OpenFindBarRequested -= OnViewModelOpenFindBarRequested;
        }

        _viewModel = viewModel;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            // v0.3.2 TOC + magnifier — the shell raises these events when
            // the user clicks a TOC row or the magnifier toolbar button.
            // The viewer is the canonical "renderer surface owner" while
            // visible, so we route the IPC call through this view's
            // shared-host reference.
            _viewModel.ScrollToHeadingRequested += OnViewModelScrollToHeadingRequested;
            _viewModel.OpenFindBarRequested += OnViewModelOpenFindBarRequested;
        }

        SyncFromViewModel();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.Document)
            or nameof(MainWindowViewModel.DocumentColumnMaxWidth)
            or nameof(MainWindowViewModel.ReadingPreferences))
        {
            SyncFromViewModel();
        }
    }

    private void SyncFromViewModel()
    {
        if (_viewModel is null)
        {
            _lastDocumentSource = null;
            _manualContentWidth = null;
            _lastViewModelContentWidth = 0;
            _lastReadingProgress = 0;
            _pendingScrollRestoreProgress = null;
            _webMinimapReservedWidth = 0;
            _column.MaxWidth = double.PositiveInfinity;
            return;
        }

        var documentChanged = !ReferenceEquals(_lastDocumentSource, _viewModel.Document);
        if (documentChanged)
        {
            _lastDocumentSource = _viewModel.Document;
            _webMinimapReservedWidth = 0;
            _lastReadingProgress = NormalizeReadingProgress(_viewModel.ReadingProgress);
            // A document switch means any previously displayed failure view
            // is stale. Clear it so the failure overlay does not linger over
            // the new document's first paint.
            _failureView.IsVisible = false;
        }

        var viewModelContentWidth = _viewModel.ContentWidthSetting;
        _documentHorizontalPadding = SysMath.Max(0, _viewModel.DocumentColumnMaxWidth - viewModelContentWidth);
        if (_manualContentWidth is null
            || (!_isDraggingWidth && SysMath.Abs(viewModelContentWidth - _lastViewModelContentWidth) > double.Epsilon))
        {
            _manualContentWidth = viewModelContentWidth;
        }

        _lastViewModelContentWidth = viewModelContentWidth;

        ApplyColumnWidth();
        EnsureSharedHostMountedForRender();
        IssueRenderRequest();
    }

    private void EnsureSharedHostMountedForRender()
    {
        if (_sharedHost is null || !_hasValidBounds || !IsEffectivelyVisible)
        {
            return;
        }

        if (_webSlot.Bounds.Width <= 0 || _webSlot.Bounds.Height <= 0)
        {
            _documentShell.UpdateLayout();
        }

        if (_webSlot.Bounds.Width <= 0 || _webSlot.Bounds.Height <= 0)
        {
            QueueWebSlotLayoutMount();
            return;
        }

        ReleasePendingWebSlotLayoutMount();
        // Always re-AttachTo on visibility — the host's AttachTo is a no-op
        // when the target panel is already its current parent, and a reparent
        // when not. This handles the edit-preview→viewer mode toggle where
        // edit had stolen the WebView previously.
        EnsureSharedHostMounted(force: true);
    }

    private void QueueWebSlotLayoutMount()
    {
        if (_pendingWebSlotLayoutMount)
        {
            return;
        }

        _pendingWebSlotLayoutMount = true;
        _webSlot.LayoutUpdated += OnWebSlotLayoutUpdatedForMount;
    }

    private void OnWebSlotLayoutUpdatedForMount(object? sender, EventArgs e)
    {
        if (!_pendingWebSlotLayoutMount)
        {
            _webSlot.LayoutUpdated -= OnWebSlotLayoutUpdatedForMount;
            return;
        }

        if (_webSlot.Bounds.Width <= 0 || _webSlot.Bounds.Height <= 0)
        {
            return;
        }

        ReleasePendingWebSlotLayoutMount();
        SyncFromViewModel();
    }

    private void ReleasePendingWebSlotLayoutMount()
    {
        if (!_pendingWebSlotLayoutMount)
        {
            return;
        }

        _pendingWebSlotLayoutMount = false;
        _webSlot.LayoutUpdated -= OnWebSlotLayoutUpdatedForMount;
    }

    private void IssueRenderRequest()
    {
        if (_sharedHost is null || _viewModel is null)
        {
            return;
        }

        // Only own the WebView while we are actually visible. The
        // effective-visibility listener calls IssueRenderRequest when this
        // consumer becomes visible; calls outside that window are skipped
        // so we do not steal the WebView from edit-preview.
        if (!_isAttachedToHost || !IsEffectivelyVisible)
        {
            return;
        }

        // Startup gate (see _hasValidBounds field doc): refuse to push render
        // requests until the host's layout rectangle has been measured. Three
        // sync triggers fire before that point at startup; gating here folds
        // them into one render that uses the real width. OnSizeChanged
        // re-triggers SyncFromViewModel on the first valid measurement.
        if (!_hasValidBounds)
        {
            return;
        }

        // Single source of truth for reader policy (minimap mode, font, line
        // height, content width, etc.) is _viewModel.ReadingPreferences — the
        // shell-level value the user sees and edits in the menu. The host
        // gets this canonical record directly. No merge dance, no stripped
        // intermediate (_documentReadingPreferences). The previous indirection
        // through MainWindowViewModel.GetDocumentRenderingPreferences existed
        // to feed the now-removed Avalonia native renderer with a policy-free
        // payload; the WebView has always been the source-of-truth consumer.
        var request = new ApplicateWebRenderRequest(
            ReadingPreferences: _viewModel.ReadingPreferences,
            ImageSourceResolver: _viewModel.ImageSourceResolver,
            AvailableContentWidth: CalculateDocumentColumnWidthForWebSurface());

        var restoreProgress = NormalizeReadingProgress(_viewModel.ReadingProgress);
        var shouldRestoreScroll = restoreProgress > 0
            && !_sharedHost.View.HasLoadedDocumentForSource(_viewModel.Document);
        _pendingScrollRestoreProgress = shouldRestoreScroll ? restoreProgress : null;
        var transactionGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(_webSlot);
        _sharedHost.RequestRender(_viewModel.Document, request, transactionGeneration: transactionGeneration);

        // Consumer-owned debt pull (design work-items/active/2026-07-25-toc-
        // empty-on-open/design.md D1): this view's own DocumentHeadings
        // collection is the only thing that knows whether it lost state a
        // same-source no-op reload's UpdateInputs action=None/ApplyLivePreferences
        // would otherwise never refill -- e.g. ClearDocumentHeadings ran on a
        // prior Document=null transition (closing to the welcome screen), or
        // ANY other reachable trigger of the fast path, not just action=None
        // (gate finding F2, 98f99ab: a reopen carrying a changed
        // AvailableContentWidth resolves to ApplyLivePreferences and was still
        // losing the TOC). MUST run after RequestRender -- UpdateInputs may
        // issue a real render and clear _hasLoadedDocument, which the pull's
        // own guard ladder depends on (invariant I9).
        _sharedHost.View.TryRaiseRetainedHeadingsForConsumerDebt(
            _viewModel.Document,
            consumerHasHeadingDebt: ApplicateDeferredHeadingUpdater.HasHeadingDebt(
                hasViewModel: true,
                consumerHasHeadings: _viewModel.HasDocumentHeadings,
                failureViewVisible: _failureView.IsVisible));

        // Second Shape-B member (work-items/decisions/2026-07-26-noop-reload-
        // signal-reemit-ownership.md, option 1): _webMinimapReservedWidth was
        // zeroed by the document-identity transition above, and a same-source
        // reopen resolves to action=None -- no render, and the renderer's own
        // dedupe ledger suppresses the only replay that could refill it
        // (runtime-proven: minimap-state fired once per session, zero times
        // after reopen). The document column then computes as if the minimap
        // were absent while it is still drawn. Same invariant I9 as the pull
        // above: MUST run after RequestRender, whose UpdateInputs may clear
        // _hasLoadedDocument that the pull's guard ladder depends on.
        _sharedHost.View.TryRaiseRetainedMinimapStateForConsumerDebt(
            _viewModel.Document,
            consumerHasMinimapDebt: HasMinimapReservationDebt(_webMinimapReservedWidth));
    }

    private void EnsureSharedHostMounted(bool force = false)
    {
        if (_sharedHost is null)
        {
            return;
        }

        if (!force && _isAttachedToHost)
        {
            return;
        }

        var intent = new ApplicateWebMountIntent(
            ViewerChromeEnabled: true,
            DocumentScrollEnabled: true,
            WheelProxyEnabled: true);
        _sharedHost.AttachTo(_webSlot, intent);
        _isAttachedToHost = true;

        // Mount the Avalonia ScrollBar overlay against the shared WebView.
        // Sibling-mounted inside _documentLayer so the WebView2 HWND does
        // not occlude it via Win32 z-order. Disposed in Dispose().
        if (_scrollBarOverlay is null)
        {
            _scrollBarOverlay = new WebViewHostScrollBarOverlay(_sharedHost.View);
            _documentLayer.Children.Add(_scrollBarOverlay.Control);
        }
        // F-05 fix: signal consumer ownership now that the shared WebView
        // has been re-attached to this view's slot.
        _scrollBarOverlay.IsAttachedToHost = true;

        WireSharedHostEvents();
    }

    private void WireSharedHostEvents()
    {
        if (_sharedHost is null || _hostEventsWired)
        {
            return;
        }

        _sharedHost.View.DocumentRendered += OnHostDocumentRendered;
        _sharedHost.View.ScrollStateChanged += OnHostScrollStateChanged;
        _sharedHost.View.MinimapStateChanged += OnHostMinimapStateChanged;
        _sharedHost.View.WidthDragRequested += OnHostWidthDragRequested;
        _sharedHost.View.WheelRequested += OnHostWheelRequested;
        _sharedHost.View.ViewerInteractionRequested += OnHostViewerInteractionRequested;
        // v0.3.2 TOC — heading list and active-heading reports drive the
        // Avalonia-side Table of Contents panel. We forward to the VM only
        // when this view is the active consumer so edit-preview heading
        // events do not overwrite the viewer's TOC contents.
        _sharedHost.View.HeadingsChanged += OnHostHeadingsChanged;
        _sharedHost.View.ActiveHeadingChanged += OnHostActiveHeadingChanged;
        _sharedHost.RendererFailed += OnHostRendererFailed;
        _hostEventsWired = true;
    }

    private void UnwireSharedHostEvents()
    {
        if (_sharedHost is null || !_hostEventsWired)
        {
            return;
        }

        _sharedHost.View.DocumentRendered -= OnHostDocumentRendered;
        _sharedHost.View.ScrollStateChanged -= OnHostScrollStateChanged;
        _sharedHost.View.MinimapStateChanged -= OnHostMinimapStateChanged;
        _sharedHost.View.WidthDragRequested -= OnHostWidthDragRequested;
        _sharedHost.View.WheelRequested -= OnHostWheelRequested;
        _sharedHost.View.ViewerInteractionRequested -= OnHostViewerInteractionRequested;
        _sharedHost.View.HeadingsChanged -= OnHostHeadingsChanged;
        _sharedHost.View.ActiveHeadingChanged -= OnHostActiveHeadingChanged;
        _sharedHost.RendererFailed -= OnHostRendererFailed;
        _documentRenderedForCurrentRequest = false;
        _headingUpdater.Invalidate();
        _hostEventsWired = false;
    }

    private void OnHostHeadingsChanged(object? sender, System.Collections.Generic.IReadOnlyList<MarkMello.Presentation.ViewModels.DocumentHeading> headings)
    {
        // Consumer-side filter — only the active viewer's TOC reflects the
        // current document; edit-preview heading payloads are dropped so
        // the user's TOC list stays anchored on the reading-mode document.
        var viewModel = _viewModel;
        if (!_isAttachedToHost || viewModel is null)
        {
            return;
        }
        // vmNull hardcoded False: the guard above already proved viewModel
        // non-null here; re-testing "viewModel is null" un-narrows it for
        // the compiler's nullable-flow analysis (reproduced CS8604 on the
        // _headingUpdater.Apply(viewModel) call below — empirically
        // confirmed, not assumed).
        //
        // Gate finding F3 (2026-07-26): named hasLoadedAndPaintedDocument, NOT
        // hasLoadedDocumentForCurrentSource -- passing View.Source as the
        // argument to HasLoadedDocumentForSource(source) makes its own
        // Equals(Source, source) conjunct trivially true, so this reduces to
        // exactly _hasLoadedDocument && !_awaitingLayoutReady. It does NOT
        // check against this consumer's own _viewModel.Document.
        var hasLoadedAndPaintedDocument =
            _sharedHost is not null && _sharedHost.View.HasLoadedDocumentForSource(_sharedHost.View.Source);
        var deferLargeUntilExplicitFlush = ApplicateDeferredHeadingUpdater.ShouldDeferLargeTocHeadingUpdates(
            _documentRenderedForCurrentRequest,
            hasLoadedAndPaintedDocument);
        // Permanent (design §7): lets a future regression be distinguished
        // from a normal apply -- defer=true alongside a >=250 count with no
        // later flush is the parked-forever class Part D exists to close;
        // repeated applies of an unchanged count for the same surface is I3
        // churn.
        ApplicateTrace.DiagMs(
            "diag-gate",
            "headings-consumer-apply",
            $"surface=viewer count={headings.Count} defer={deferLargeUntilExplicitFlush} rendered={_documentRenderedForCurrentRequest} loadedForSource={hasLoadedAndPaintedDocument}");
        _headingUpdater.Apply(
            headings,
            viewModel,
            () => _isAttachedToHost && ReferenceEquals(_viewModel, viewModel),
            deferLargeUntilExplicitFlush: deferLargeUntilExplicitFlush);
    }

    private void OnHostActiveHeadingChanged(object? sender, string id)
    {
        if (!_isAttachedToHost || _viewModel is null)
        {
            return;
        }
        _viewModel.UpdateActiveHeadingFromRenderer(id);
    }

    private void OnViewModelScrollToHeadingRequested(object? sender, string id)
    {
        if (_sharedHost is null)
        {
            return;
        }
        _sharedHost.View.ScrollToHeading(id);
    }

    private void OnViewModelOpenFindBarRequested(object? sender, EventArgs e)
    {
        if (_sharedHost is null)
        {
            return;
        }
        _sharedHost.View.OpenFindBar();
    }

    private void OnHostDocumentRendered(object? sender, EventArgs e)
    {
        var restoreProgress = _pendingScrollRestoreProgress;
        _pendingScrollRestoreProgress = null;
        _viewModel?.MarkReadableDocumentRendered();
        // Any prior failure view dismissed on successful render — the host
        // committed the slot to IsVisible=true, and a stale failure overlay
        // beneath the now-visible WebView would block input.
        _failureView.IsVisible = false;
        _documentRenderedForCurrentRequest = true;
        _headingUpdater.FlushPending();

        if (restoreProgress.HasValue
            && _sharedHost is not null
            && _viewModel is not null
            && !_sharedHost.View.LastLayoutReadyWasCached)
        {
            _sharedHost.View.ScrollToProgress(restoreProgress.Value);
            _lastReadingProgress = restoreProgress.Value;
            _viewModel.ReadingProgress = restoreProgress.Value;
        }
    }

    private void OnHostRendererFailed(object? sender, ApplicateRendererFailureEvent e)
    {
        // Consumer-side filter: react only when this view is the active host
        // consumer. The host fires RendererFailed once per failure but both
        // consumers (viewer + edit-preview) are subscribed; without this
        // filter the inactive surface would also show the failure overlay.
        // The single source of truth for "active consumer" is _isAttachedToHost.
        if (!_isAttachedToHost)
        {
            _pendingScrollRestoreProgress = null;
            return;
        }

        _pendingScrollRestoreProgress = null;
        _failureView.ShowFailure(
            e,
            retry: e.Kind == ApplicateRendererFailureKind.DocumentRenderFailed ? RetryCurrentRender : null);
    }

    private void RetryCurrentRender()
    {
        // D8 (design work-items/active/2026-07-25-toc-empty-on-open/design.md
        // §9.3): a retry that resolves via the shared host's cache-hit fast
        // path commits the document with DocumentHeadings still empty from
        // E2's clear, and nothing else re-enters a pull call site for it --
        // so run the SAME consumer-owned debt pull IssueRenderRequest uses,
        // after RetryRender (invariant I9: the pull runs after a
        // RequestRender, and RetryRender's Commit() is the one for this
        // retry).
        _sharedHost?.RetryRender();

        if (_sharedHost is null || _viewModel is null)
        {
            return;
        }

        _sharedHost.View.TryRaiseRetainedHeadingsForConsumerDebt(
            _viewModel.Document,
            consumerHasHeadingDebt: ApplicateDeferredHeadingUpdater.HasHeadingDebt(
                hasViewModel: true,
                consumerHasHeadings: _viewModel.HasDocumentHeadings,
                failureViewVisible: _failureView.IsVisible));
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // The WebView owns scroll geometry now; OnHostScrollStateChanged
        // drives reading-progress. The outer Avalonia ScrollViewer is
        // disabled, so this handler is effectively a no-op kept for the
        // ScrollChanged subscription surface.
        if (_viewModel is null)
        {
            return;
        }

        var max = _scroll.ScrollBarMaximum.Y;
        var current = _scroll.Offset.Y;
        if (max > 0)
        {
            _lastReadingProgress = SysMath.Clamp(current / max * 100.0, 0, 100);
        }
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (SysMath.Abs(e.Delta.Y) <= double.Epsilon || SysMath.Abs(e.Delta.X) > SysMath.Abs(e.Delta.Y))
        {
            return;
        }

        var baseStep = _scroll.SmallChange.Height > 0 ? _scroll.SmallChange.Height : 16.0;
        if (ScrollByWheelDelta(-e.Delta.Y * baseStep * WheelStepMultiplier))
        {
            e.Handled = true;
        }
    }

    private bool ScrollByWheelDelta(double deltaY)
    {
        if (_sharedHost is null)
        {
            return false;
        }

        // Outer ScrollViewer is disabled — delegate the scroll-by request to
        // the shared WebView so the renderer's own scroll position responds.
        _sharedHost.View.ScrollDocumentBy(deltaY);
        return true;
    }

    internal static double NormalizeWebWheelDeltaForTesting(double deltaY, int deltaMode, double smallChangeHeight, double viewportHeight)
        => NormalizeWebWheelDelta(deltaY, deltaMode, smallChangeHeight, viewportHeight);

    private static double NormalizeWebWheelDelta(double deltaY, int deltaMode, double smallChangeHeight, double viewportHeight)
    {
        var baseStep = smallChangeHeight > 0 ? smallChangeHeight : 16.0;
        return deltaMode switch
        {
            1 => deltaY * baseStep * 3.0,
            2 => deltaY * SysMath.Max(baseStep, viewportHeight * 0.85),
            _ => deltaY,
        };
    }

    private void FinishWidthHandleDrag()
    {
        _isDraggingWidth = false;
        SetWebDocumentHitTestingForWidthDrag(true);

        // Persist the dragged width so the resizer position survives a restart.
        // Until now the final width lived only in the ephemeral _manualContentWidth
        // and was never written back to the VM, so it was lost on close. Commit it
        // to ContentWidthSetting (rounds to the step, clamps to the persistable
        // range, persists to ReadingPreferences); SyncFromViewModel then re-seeds
        // _manualContentWidth from the persisted value so the live column matches.
        //
        // ...unless the viewport, not the user, produced this width -- see
        // ShouldPersistWidthDrag (bug 2026-08-08, width drag overwrites the
        // configured content width with its clamped value).
        if (_viewModel is null || _manualContentWidth is not { } draggedWidth)
        {
            return;
        }

        if (ShouldPersistWidthDrag(
            requestedContentWidth: _widthDragRequestedContentWidth,
            appliedContentWidth: draggedWidth,
            persistedContentWidth: _viewModel.ContentWidthSetting))
        {
            _viewModel.ContentWidthSetting = draggedWidth;
            return;
        }

        // Suppressed: the stated preference stays on disk. Put it back as the
        // live working value too, so widening the window re-expands to it in
        // THIS session instead of stranding the column at the clamp ceiling
        // until the next restart (SyncFromViewModel cannot re-seed it here --
        // ContentWidthSetting did not change, so no PropertyChanged fires).
        //
        // No re-apply is needed and none is done: this branch is only reached
        // when the ceiling truncated the request AND the persisted width is
        // larger than the truncated result, so the result IS the ceiling and
        // ClampManualContentWidth maps both values to it. The column is already
        // at the width ApplyWidthDragDelta just laid out.
        _manualContentWidth = _viewModel.ContentWidthSetting;
    }

    /// <summary>
    /// Drag-commit policy: does the width this gesture produced represent a
    /// width the USER chose, or one the viewport chose for him?
    /// </summary>
    /// <param name="requestedContentWidth">
    /// What the gesture asked for, before <c>ClampManualContentWidth</c>.
    /// </param>
    /// <param name="appliedContentWidth">
    /// What the clamp allowed, i.e. the width actually laid out.
    /// </param>
    /// <param name="persistedContentWidth">
    /// The stated preference currently in <c>ReadingPreferences.ContentWidth</c>.
    /// </param>
    /// <remarks>
    /// The discriminator is "did the drag deliver LESS than it asked for", not
    /// "was the clamp active". The clamp has two ends and they mean opposite
    /// things:
    /// <list type="bullet">
    /// <item>Ceiling (<c>applied &lt; requested</c>): the user pulled toward or
    /// past the edge of the viewport and the column did not follow. The result
    /// is imposed and INVISIBLE as a choice -- committing it would silently
    /// replace a larger stated preference the drag has no way to express.</item>
    /// <item>Floor (<c>applied &gt; requested</c>): the user pulled past the
    /// narrow end and the column stopped at MinManualContentWidth. That result
    /// is visible, is as close to the request as the resizer can get, and IS the
    /// user's choice -- it commits, exactly as before.</item>
    /// </list>
    /// The second conjunct keeps the change only-forward: a ceiling-limited drag
    /// that would RAISE the stored width still commits, because nothing stated is
    /// lost. Only a lowering write is suppressed.
    /// <para>Written with <c>&gt;=</c> / <c>&lt;=</c> so the predicate is total
    /// over doubles: a non-finite width falls through to "do not persist", which
    /// is the fail-closed side -- the same choice, for the same reason, as
    /// <see cref="HasMinimapReservationDebt"/>.</para>
    /// </remarks>
    internal static bool ShouldPersistWidthDrag(
        double requestedContentWidth,
        double appliedContentWidth,
        double persistedContentWidth)
        => appliedContentWidth >= requestedContentWidth
            || persistedContentWidth <= appliedContentWidth;

    private void ApplyWidthDragDelta(double deltaX)
    {
        UpdateWidthDragManualContentWidth(deltaX);
        var applyStart = Stopwatch.GetTimestamp();
        ApplyColumnWidth();
        var applyMs = Stopwatch.GetElapsedTime(applyStart).TotalMilliseconds;
        _widthDragApplyCalls++;
        _widthDragMaxApplyMs = SysMath.Max(_widthDragMaxApplyMs, applyMs);
    }

    private void UpdateWidthDragManualContentWidth(double deltaX)
    {
        _widthDragRequestedContentWidth = CalculateWidthDragContentWidth(_dragStartWidth, deltaX);
        _manualContentWidth = ClampManualContentWidth(_widthDragRequestedContentWidth);
    }

    private void BeginWidthDragPerf()
    {
        _widthDragPerfStopwatch = Stopwatch.StartNew();
        _widthDragMoveEvents = 0;
        _widthDragApplyCalls = 0;
        _widthDragMaxApplyMs = 0;
        ApplicateTrace.DiagMs(
            "pane-seq",
            "host-width-drag-start",
            $"startWidth={_dragStartWidth:F0} contentLength={_viewModel?.Document?.Content.Length ?? 0}");
    }

    private void CompleteWidthDragPerf(double deltaX)
    {
        var durationMs = _widthDragPerfStopwatch?.Elapsed.TotalMilliseconds ?? 0;
        ApplicateTrace.DiagMs(
            "pane-seq",
            "host-width-drag-end",
            $"durationMs={durationMs:F1} moveEvents={_widthDragMoveEvents} applyCalls={_widthDragApplyCalls} maxApplyMs={_widthDragMaxApplyMs:F1} deltaX={deltaX:F1} finalWidth={_manualContentWidth:F0}");
        _widthDragPerfStopwatch = null;
    }

    private void SetWebDocumentHitTestingForWidthDrag(bool enabled)
    {
        if (_sharedHost is not null)
        {
            _sharedHost.View.IsHitTestVisible = enabled;
        }
    }

    private void ApplyColumnWidth(bool deferWebContentWidth = false)
    {
        if (_viewModel is null)
        {
            return;
        }

        // Skip column-width math against an unmeasured layout. The clamp
        // floor of 320 + phantom padding produces an apparent width of 464,
        // which is propagated to Chromium via _sharedHost.View.AvailableContentWidth.
        // OnSizeChanged retriggers a full SyncFromViewModel once bounds are
        // real, which calls ApplyColumnWidth again with the correct width.
        if (!_hasValidBounds)
        {
            return;
        }

        var desiredContentWidth = _manualContentWidth ?? _viewModel.ContentWidthSetting;
        var visibleContentWidth = ClampManualContentWidth(desiredContentWidth);
        var documentColumnWidth = visibleContentWidth + _documentHorizontalPadding;

        // Single-source consumer write: only the active consumer writes
        // to the shared ApplicateWebMarkdownDocumentView. Without this
        // guard the inactive viewer (with stale Bounds from its last
        // visible state) kept overwriting AvailableContentWidth on the
        // shared View whenever MainWindowViewModel PropertyChanged
        // events (Document, RenderedDocument, ReadingPreferences)
        // cascaded through OnViewModelPropertyChanged →
        // SyncFromViewModel → ApplyColumnWidth.
        if (_sharedHost is not null && _isAttachedToHost && IsEffectivelyVisible)
        {
            var availableContentWidth = CalculateDocumentColumnWidthForWebSurface();
            if (deferWebContentWidth)
            {
                ScheduleDeferredWebAvailableContentWidth(availableContentWidth);
            }
            else
            {
                ApplyWebAvailableContentWidth(availableContentWidth);
            }

            // Same guard, same pass, same already-clamped number: the reading
            // settings panel discloses the width it is actually getting
            // (bugs/2026-07-27-content-width-setting-silently-clamped-to-viewport.md).
            // visibleContentWidth is reused rather than recomputed — a third
            // evaluation of this policy is exactly the divergence the record
            // warns about, and the two clamp ends already differ between this
            // surface and edit-preview.
            //
            // NOT deferred with the web write above. That debounce exists to
            // spare Chromium on heavy documents; the Avalonia-side column
            // (_documentLayer/_column below) takes this width immediately, so
            // the panel would be describing a stale layout if it waited. The
            // write is a double compare that raises PropertyChanged only when
            // the disclosure's own step function moves, so there is no storm to
            // debounce and no timer is involved.
            _viewModel.DeliveredContentWidth = visibleContentWidth;
        }
        // View.MinHeight intentionally NOT set here. The View has
        // VerticalAlignment=Stretch (set in its ctor) and is parented
        // to _webSlot, so layout naturally arranges it at the slot's
        // allocated height. The previous Max(480, Bounds.Height)
        // assignment was a hardcoded floor that, when the viewer was
        // inactive but PropertyChanged fired through it, leaked viewer-
        // slot-sized MinHeight onto the shared View while edit-preview
        // owned it (edit-preview's slot is shorter by Row 0 toolbar),
        // causing View overflow → HWND paint over toolbar.

        var documentLayerWidth = CalculateDocumentLayerWidth(documentColumnWidth, Bounds.Width, useWebRenderer: true);
        var shellWidth = documentLayerWidth;

        _documentLayer.Width = documentLayerWidth;
        _column.Width = shellWidth;
        _column.MaxWidth = shellWidth;
    }

    private bool ShouldDebounceLiveWebWidthUpdates()
        => !_isDraggingWidth
            && _viewModel?.Document is { Content.Length: > HeavyDocumentResizeContentLengthThreshold }
            && _sharedHost is not null
            && _isAttachedToHost
            && IsEffectivelyVisible;

    private void ScheduleDeferredWebAvailableContentWidth(double availableContentWidth)
    {
        _pendingAvailableContentWidth = availableContentWidth;
        _resizeContentWidthTimer.Stop();
        _resizeContentWidthTimer.Start();
        ApplicateTrace.DiagMs(
            "pane-seq",
            "viewer-resize-width-deferred",
            $"width={availableContentWidth:F0} delayMs={HeavyDocumentResizeContentWidthDebounce.TotalMilliseconds:F0}");
    }

    private void OnResizeContentWidthTimerTick(object? sender, EventArgs e)
    {
        _resizeContentWidthTimer.Stop();
        if (_sharedHost is null
            || !_isAttachedToHost
            || !IsEffectivelyVisible
            || !double.IsFinite(_pendingAvailableContentWidth)
            || _pendingAvailableContentWidth <= 0)
        {
            _pendingAvailableContentWidth = double.NaN;
            return;
        }

        var availableContentWidth = _pendingAvailableContentWidth;
        _pendingAvailableContentWidth = double.NaN;
        _sharedHost.View.AvailableContentWidth = availableContentWidth;
        ApplicateTrace.DiagMs(
            "pane-seq",
            "viewer-resize-width-flushed",
            $"width={availableContentWidth:F0}");
    }

    private void ApplyWebAvailableContentWidth(double availableContentWidth)
    {
        _resizeContentWidthTimer.Stop();
        _pendingAvailableContentWidth = double.NaN;
        if (_sharedHost is not null)
        {
            _sharedHost.View.AvailableContentWidth = availableContentWidth;
        }
    }

    internal static double CalculateDocumentLayerWidth(double documentColumnWidth, double hostWidth, bool useWebRenderer)
        => useWebRenderer
            ? SysMath.Max(documentColumnWidth, hostWidth)
            : documentColumnWidth;

    internal static double CalculateWidthDragContentWidth(double dragStartWidth, double deltaX)
        => dragStartWidth + deltaX * 2.0;

    private double ClampManualContentWidth(double contentWidth)
    {
        var availableWidth = CalculateAvailableContentWidth(
            Bounds.Width,
            _webMinimapReservedWidth,
            _documentHorizontalPadding,
            useWebRenderer: true);
        return SysMath.Clamp(contentWidth, MinManualContentWidth, availableWidth);
    }

    private double CalculateDocumentColumnWidthForWebSurface()
    {
        if (_viewModel is null)
        {
            return double.NaN;
        }

        var desiredContentWidth = _manualContentWidth ?? _viewModel.ContentWidthSetting;
        return ClampManualContentWidth(desiredContentWidth) + _documentHorizontalPadding;
    }

    // Consumer-side debt predicate for the minimap-reservation Shape-B member
    // (work-items/decisions/2026-07-26-noop-reload-signal-reemit-ownership.md).
    // Owned here, next to the only field it reads and the only call site that
    // uses it: this view is the sole subscriber to MinimapStateChanged and the
    // sole owner of _webMinimapReservedWidth, so there is no second surface to
    // share a predicate with (unlike ApplicateDeferredHeadingUpdater.HasHeadingDebt,
    // which exists because viewer AND edit-preview both ask the heading question).
    // Pure and internal so its truth table is testable without a live host.
    //
    // Emptiness IS the whole debt expression here, and the decision's
    // "emptiness is necessary and NOT sufficient" obligation is discharged on the
    // HOST side rather than by adding a conjunct: the only writer that
    // deliberately zeroes this field is OnHostMinimapStateChanged on a
    // Visible=false report, which is the same message that updates the host's
    // retained snapshot -- so that case is rejected by the pull's own
    // retained-reservation guard. Full enumeration:
    // ApplicateWebMarkdownDocumentView.TryRaiseRetainedMinimapStateForConsumerDebt.
    //
    // Written as !(x > 0) rather than x <= 0 on purpose, so the predicate is
    // total over doubles: a NaN reservation would report NO debt under <= 0 and
    // strand the column width forever. NaN is unreachable today (TryReadMinimapState
    // rejects non-finite widths at ingress and both reset sites write literal 0),
    // so this is a fail-closed choice, not a live defect being handled.
    internal static bool HasMinimapReservationDebt(double consumerReservedWidth)
        => !(consumerReservedWidth > 0);

    internal static double CalculateAvailableContentWidth(
        double boundsWidth,
        double resizeReservedWidth,
        double documentHorizontalPadding,
        bool useWebRenderer)
    {
        _ = useWebRenderer;
        return SysMath.Max(
            MinManualContentWidth,
            boundsWidth
                - resizeReservedWidth
                - documentHorizontalPadding
                - ViewportHorizontalGutter);
    }

    private static double NormalizeReadingProgress(double progress)
        => double.IsFinite(progress) ? SysMath.Clamp(progress, 0, 100) : 0;

    private void OnHostScrollStateChanged(object? sender, ApplicateWebDocumentScrollEventArgs e)
    {
        if (_sharedHost is null)
        {
            return;
        }

        if (_viewModel is not null)
        {
            if (_pendingScrollRestoreProgress.HasValue && !_sharedHost.View.LastLayoutReadyWasCached)
            {
                return;
            }

            _lastReadingProgress = e.ProgressPercent;
            _viewModel.ReadingProgress = _lastReadingProgress;
        }
    }

    private void OnHostMinimapStateChanged(object? sender, ApplicateWebMinimapStateEventArgs e)
    {
        var nextReservedWidth = e.Visible ? e.ReservedWidth : 0;
        if (SysMath.Abs(_webMinimapReservedWidth - nextReservedWidth) < 0.5)
        {
            return;
        }

        _webMinimapReservedWidth = nextReservedWidth;
        ApplyColumnWidth();
    }

    private void OnHostWidthDragRequested(object? sender, ApplicateWebWidthDragEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (e.Phase == ApplicateWebWidthDragPhase.Start)
        {
            _isDraggingWidth = true;
            _dragStartWidth = _manualContentWidth ?? _viewModel.ContentWidthSetting;
            // Seed the gesture's request with its own zero-delta start so the
            // commit policy can never read a previous gesture's request. Every
            // Move/End overwrites it through UpdateWidthDragManualContentWidth.
            _widthDragRequestedContentWidth = _dragStartWidth;
            BeginWidthDragPerf();
            return;
        }

        if (!_isDraggingWidth)
        {
            return;
        }

        if (e.Phase == ApplicateWebWidthDragPhase.Move)
        {
            _widthDragMoveEvents++;
            UpdateWidthDragManualContentWidth(e.DeltaX);
            return;
        }

        ApplyWidthDragDelta(e.DeltaX);
        if (e.Phase == ApplicateWebWidthDragPhase.End)
        {
            FinishWidthHandleDrag();
            CompleteWidthDragPerf(e.DeltaX);
        }
    }

    private void OnHostWheelRequested(object? sender, ApplicateWebWheelEventArgs e)
    {
        var deltaY = NormalizeWebWheelDelta(
            e.DeltaY,
            e.DeltaMode,
            _scroll.SmallChange.Height,
            _scroll.Viewport.Height);
        ScrollByWheelDelta(deltaY);
    }

    private void OnHostViewerInteractionRequested(object? sender, EventArgs e)
    {
        if (_viewModel?.HasOpenOverlay == true)
        {
            _viewModel.CloseOverlayCommand.Execute(null);
        }
    }

    /// <summary>Test seam — exposes the shared-host slot.</summary>
    internal Panel WebSlotForTesting => _webSlot;

    /// <summary>Test seam — exposes the failure overlay visibility.</summary>
    internal bool IsFailureViewVisibleForTesting => _failureView.IsVisible;

    public void Dispose()
    {
        UnwireSharedHostEvents();
        _resizeContentWidthTimer.Stop();
        _resizeContentWidthTimer.Tick -= OnResizeContentWidthTimerTick;
        if (_scrollBarOverlay is not null)
        {
            _documentLayer.Children.Remove(_scrollBarOverlay.Control);
            _scrollBarOverlay.Dispose();
            _scrollBarOverlay = null;
        }
        GC.SuppressFinalize(this);
    }
}
