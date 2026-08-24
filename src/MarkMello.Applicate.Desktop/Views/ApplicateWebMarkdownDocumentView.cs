using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MarkMello.Application.Abstractions;
using MarkMello.Applicate.Desktop.Diagnostics;
using MarkMello.Applicate.Desktop.Rendering;
using MarkMello.Applicate.Desktop.Views.Minimap;
using MarkMello.Domain;
using MarkMello.Presentation;
using MarkMello.Presentation.Services;
using MarkMello.Presentation.ViewModels;
using MarkMello.Presentation.Views.Markdown;
using Microsoft.Extensions.DependencyInjection;
using SysMath = System.Math;

namespace MarkMello.Applicate.Desktop.Views;

public sealed class ApplicateWebThemeChangeSentEventArgs(string theme, long requestId) : EventArgs
{
    public string Theme { get; } = theme;

    public long RequestId { get; } = requestId;
}

public sealed class ApplicateWebThemeAppliedEventArgs(string theme, long requestId) : EventArgs
{
    public string Theme { get; } = theme;

    public long RequestId { get; } = requestId;
}

internal enum ApplicateFullRenderStatus
{
    Completed,
    RendererFailed,
    ProcessFailed,
    Cancelled,
    Disposed,
}

internal readonly record struct ApplicateFullRenderResult(
    ApplicateFullRenderStatus Status,
    int MermaidErrorCount = 0,
    string? Reason = null);

internal readonly record struct ApplicateRenderedHtmlCaptureResult(
    ExportStatus Status,
    string? Html = null,
    string? FailureId = null,
    string? Reason = null);

// InvokeRaw mirrors NativeWebView.InvokeScript's own Task<string?>, and the
// result is load-bearing rather than decorative: a null RESULT is the installed
// Avalonia.Controls.WebView 12.0.1 adapter's signal that it had no browser
// object to deliver to (WebView2BaseAdapter.InvokeScript returns
// Task.FromResult<string>(null) -- already completed, NOT faulted -- when
// TryGetWebView2() is null). Typing this as a bare Task erased that signal and
// made "there was no deliverer" indistinguishable from "delivered".
internal sealed record ApplicateFullRenderDeliveryHooks(
    Func<object, string> Serialize,
    Func<string, bool> TryPostNative,
    Func<string, Task<string?>> InvokeRaw,
    Action<Exception?>? DeliveryObserved = null);

internal enum ApplicateWebViewUserDataFolderOutcome
{
    /// <summary>The preferred folder validated; identical to the pre-2026-08-04 behaviour.</summary>
    Primary,

    /// <summary>The preferred folder was unusable and the alternate validated.</summary>
    Alternate,

    /// <summary>
    /// Neither candidate validated. The PRIMARY is handed back regardless, so
    /// this case assigns exactly what the pre-2026-08-04 code assigned and
    /// lets the existing behaviour play out — the only difference is that the
    /// reason is now on the record.
    /// </summary>
    NoUsableCandidate,
}

/// <param name="Folder">The folder to assign to <c>UserDataFolder</c>. Never null or empty.</param>
/// <param name="Outcome">Which candidate won, or that neither did.</param>
/// <param name="Detail">
/// Exception type + HRESULT of each rejected candidate, for the trace. Never
/// carries the folder PATH: these markers reach stderr and from there into bug
/// reports, and the primary path embeds the operator's user name.
/// </param>
internal sealed record ApplicateWebViewUserDataFolderDecision(
    string Folder,
    ApplicateWebViewUserDataFolderOutcome Outcome,
    string Detail);

public sealed class ApplicateWebMarkdownDocumentView : UserControl, IDisposable
{
    private const double MaxRendererReportedMinimapReservedWidth = 2000;
    private const int NativeOffscreenMargin = 512;
    private const int IUnknownVtableSlotCount = 3;
    private const int ProgressiveViewerBodyHtmlLengthThreshold = 1024 * 1024;
    private const int ProgressiveViewerInitialTopLevelBlockCount = 96;
    private const int ProgressiveViewerMinimumAppendHtmlLength = 128 * 1024;
    private const int ProgressiveAppendChunkTargetHtmlLength = 64 * 1024;
    private static readonly string[] RendererCaptureFailureIds =
    [
        "HTMLX-NOT-READ-MODE",
        "HTMLX-DOCUMENT-CHANGED",
        "HTMLX-CLEANUP-CONTRACT",
        "HTMLX-RESOURCE-NOT-DATA-URI",
        "HTMLX-SERIALIZATION",
    ];
    private static readonly TimeSpan DuplicateThemePostWindow = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ProgressiveAppendChunkDelay = TimeSpan.FromMilliseconds(16);
    private const string CoreWebView2InteropTypeName = "Avalonia.Controls.Win.WebView2.Interop.ICoreWebView2";
    private static readonly int CoreWebView2PostWebMessageAsJsonVtableSlot =
        ResolveCoreWebView2PostWebMessageAsJsonVtableSlot();
    private static int s_shellDocumentSequence;

    public static readonly StyledProperty<MarkdownSource?> SourceProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, MarkdownSource?>(nameof(Source));

    public static readonly StyledProperty<ReadingPreferences> ReadingPreferencesProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, ReadingPreferences>(
            nameof(ReadingPreferences),
            ReadingPreferences.Default);

    public static readonly StyledProperty<IImageSourceResolver?> ImageSourceResolverProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, IImageSourceResolver?>(nameof(ImageSourceResolver));

    public static readonly StyledProperty<double> AvailableContentWidthProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, double>(nameof(AvailableContentWidth), double.NaN);

    public static readonly StyledProperty<bool> ViewerChromeEnabledProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, bool>(nameof(ViewerChromeEnabled), true);

    public static readonly StyledProperty<bool> DocumentScrollEnabledProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, bool>(nameof(DocumentScrollEnabled), true);

    public static readonly StyledProperty<bool> WheelProxyEnabledProperty =
        AvaloniaProperty.Register<ApplicateWebMarkdownDocumentView, bool>(nameof(WheelProxyEnabled), false);

    private readonly IApplicateHtmlMarkdownRenderer _renderer;
    private readonly ApplicateRenderedBodyCache _renderedBodyCache;
    private readonly NativeWebView _webView;
    private CancellationTokenSource? _renderCancellation;
    private string? _currentGeneratedDocumentPath;
    private readonly int _shellDocumentId = Interlocked.Increment(ref s_shellDocumentSequence);
    private bool _isLoadingGeneratedDocument;
    private bool _hasLoadedDocument;
    private bool _awaitingLayoutReady;
    // Retained at ingress (HandleHeadingsUpdatedMessage, single writer) so a
    // consumer carrying state debt can pull the last-known heading list
    // without asking the renderer again — see TryRaiseRetainedHeadingsForConsumerDebt.
    private IReadOnlyList<DocumentHeading> _lastHeadings = [];
    private MarkdownSource? _lastHeadingsSource;
    // Gate finding F1 (2026-07-26 architecture-reviewer, bf9d3be), refined by
    // design REVISION 3 (2026-07-26, work-items/active/2026-07-25-toc-empty-on-
    // open/design.md §2/§4 F1): _lastHeadingsSource alone is a RECEIVER-state
    // stamp (Source's CURRENT value at arrival), so a payload that arrives while
    // a superseded page's document is still nominally "current" gets mislabeled
    // with whatever Source now is. This field is a DEFENSIVE BACKSTOP against
    // exactly that: it CATCHES an EARLY-captured payload from a superseded
    // render generation for the same Source (_activeRevealRenderId bumps on
    // every QueueRender, including a same-Source page recreation such as a
    // WebView2 crash+retry, or every render in legacy
    // MARKMELLO_RENDERER_SHELL_MODE=0). It does NOT catch a LATE arrival: a
    // payload that lands after UpdateInputs/QueueRender have already assigned
    // the new Source and generation in the same synchronous call is stamped
    // with the NEW generation and passes -- host-side stamping structurally
    // cannot detect a late arrival, because both stamps are read from receiver
    // state, not from the wire message. The guarantee against a late arrival is
    // INV-ORDER, not this field: applyLoadDocument posts headings-updated
    // synchronously BEFORE layout-ready, and _hasLoadedDocument is set only by
    // the layout-ready handler, so whenever HasLoadedDocumentForSource(source)
    // is true this generation's own headings have already arrived.
    //
    // INV-ORDER's delivery leg is a DOCUMENTED WebView2 guarantee, and its scope
    // is exactly why this field is kept. CoreWebView2.WebMessageReceived
    // (webview2-dotnet-1.0.4022.49): "If the same page calls postMessage multiple
    // times, the corresponding WebMessageReceived events are guaranteed to be
    // fired in the same order. However, if multiple frames call postMessage,
    // there is no guaranteed order." So post order is platform-guaranteed WITHIN
    // one page lifetime -- and NOT across a page recreation, where a dying page's
    // already-queued payload can still land.
    //
    // CORRECTION (2026-07-26, gate finding A3 -- an earlier version of this
    // comment claimed this field covers that cross-page case; it does NOT, and
    // the claim contradicted the paragraph directly above it). The cross-page
    // hazard the documentation implies is a LATE ARRIVAL, and a late arrival is
    // exactly what this field cannot catch: it is stamped at ingress with the
    // CURRENT generation, so a dying page's payload landing after the new
    // generation is assigned is stamped with the NEW generation and passes both
    // this check and the Source check. This field catches only the EARLY case
    // (captured at generation N, read at N+1).
    //
    // So the honest statement is: nothing on the retained path closes the
    // cross-page late-arrival window. What bounds the damage is incidental, not
    // structural -- a recreated page for the SAME Source re-renders the same
    // document, so the stale payload is usually content-identical. That is a
    // coincidence of content, not a guarantee, and it is recorded as an open
    // residual rather than papered over.
    //
    // Host-local; no wire-contract change (the wire gap on headings-updated
    // itself stays open, see design §14 ADJ-2).
    private long _lastHeadingsCaptureGeneration;
    private bool _hasLayoutReady;
    private bool _hasMinimapState;
    // Retained at ingress (HandleMinimapStateMessage, single writer) so a
    // consumer carrying reservation debt can pull the last-known minimap state
    // without asking the renderer again -- see
    // TryRaiseRetainedMinimapStateForConsumerDebt. Second Shape-B member
    // (work-items/decisions/2026-07-26-noop-reload-signal-reemit-ownership.md,
    // option 1 "retain at ingress"), mirroring _lastHeadings / _lastHeadingsSource
    // / _lastHeadingsCaptureGeneration above.
    //
    // Retaining BEFORE the MinimapStateChanged raise is deliberate and
    // load-bearing for the same reason it is on the heading path: the only
    // consumer (ApplicateViewerView) subscribes and unsubscribes with its own
    // host attachment (WireSharedHostEvents / UnwireSharedHostEvents), so a
    // state posted while edit-preview owns the host is dropped by live delivery
    // and would otherwise be lost entirely.
    //
    // Why option 2 ("make the producer replayable") is NOT used: the renderer's
    // postMinimapState drops an identical state against its lastPostedMinimapState
    // ledger, which is a DEDUPLICATION mechanism, not a recovery surface --
    // removing it is a behavioural change with its own owner and its own gate.
    // Runtime-proven consequence (probe 2026-07-27, five valid repeats):
    // minimap-state fires exactly once per session and zero times after a
    // close-all-tabs + reopen, so nothing but a retained snapshot can settle it.
    private ApplicateWebMinimapStateEventArgs? _lastMinimapState;
    private MarkdownSource? _lastMinimapStateSource;
    // Same defensive-backstop semantics as _lastHeadingsCaptureGeneration (see
    // its comment for what host-side stamping does and does NOT catch): it
    // catches an EARLY-captured payload from a superseded render generation for
    // the same Source, and cannot catch a LATE arrival.
    //
    // It carries MORE weight here than it does for headings, because this member
    // has NO analogue of INV-ORDER to fall back on. ShouldCompleteRender
    // deliberately does NOT require _hasMinimapState (dropped from the gate
    // 2026-05-19, see that method's comment), so HasLoadedDocumentForSource being
    // true does NOT imply this generation's minimap-state has arrived. This field
    // is therefore the load-bearing currency check on this path, not a backstop:
    // when the current generation has posted no minimap-state, the retained
    // payload's generation cannot match and the pull is inert (fail-closed --
    // exactly the behaviour that exists today, never worse).
    private long _lastMinimapStateCaptureGeneration;
    private bool _lastLayoutReadyWasCached;
    private bool _requiresPostReadyEnhancements;
    private bool _postReadyEnhancementsComplete = true;
    private bool _documentRenderedRaised;
    private bool _documentRevealReadyRaised;
    private bool _documentFirstPaintReceived;
    private bool _documentFirstPaintRaised;
    private bool _progressiveAppendPending;
    private long _activeRevealRenderId;
    private bool _disposed;
    private double _scrollTop;
    private double _scrollHeight;
    private double _clientHeight;
    private RetainedReadingProgress? _lastReadingProgress;
    private bool _isUpdatingInputs;
    private int _intentionalReparentDepth;
    private MarkMello.Presentation.ViewModels.MainWindowViewModel? _mainWindowViewModel;
    private readonly bool _shellMode;
    private readonly IApplicateShellAssetBundleFactory? _shellAssetFactory;
    private bool _shellNavigated;
    private bool _shellDocumentReadyConsumed;
    private TaskCompletionSource<bool>? _shellReady;
    // PE r2 item F: tracks the theme name most recently inlined into the
    // generated HTML via ApplyInitialTheme. Used at OnWebMessageReceived's
    // user-document document-ready branch to suppress redundant SendTheme()
    // when the inlined theme already matches GetThemeName(). UI-thread-only
    // (every ApplyInitialTheme call site runs on the Avalonia UI thread:
    // QueueRenderShellAsync and RenderAsync are both queued via QueueRender
    // on the UI thread). Null until first ApplyInitialTheme runs; the
    // suppression guard treats null as "do not suppress" (safe fallback).
    private string? _inlinedTheme;
    private string? _lastPostedTheme;
    private long _lastPostedThemeTimestamp;
    private long _themeRequestSequence;
    private Microsoft.Web.WebView2.Core.CoreWebView2? _nativeUiCore;
    private bool _isWebWidthDragging;
    private long _renderSequence;
    private NativeWindowPlacement? _pendingNativeHiddenPaintPlacement;
    private readonly HashSet<string> _postedRendererDocumentCacheKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<long, object> _pendingRendererCacheFallbackLoads = new();
    private readonly object _fullRenderRequestGate = new();
    private readonly Dictionary<string, TaskCompletionSource<ApplicateFullRenderResult>> _pendingFullRenderRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FullRenderDeliverySupervision> _fullRenderDeliverySupervisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRenderedHtmlCaptureRequest> _pendingRenderedHtmlCaptureRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RenderedHtmlCaptureDeliverySupervision> _renderedHtmlCaptureDeliverySupervisions = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<object?> _fullRenderDisposalCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<object, string> _serializeFullRenderMessage;
    private readonly Func<string, bool> _tryPostFullRenderMessageNative;
    private readonly Func<string, Task<string?>> _invokeFullRenderMessageRaw;
    private readonly Action<Exception?>? _fullRenderDeliveryObserved;

    static ApplicateWebMarkdownDocumentView()
    {
        SourceProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnRenderInputChanged());
        ImageSourceResolverProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnRenderInputChanged());
        ReadingPreferencesProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnLiveInputChanged());
        AvailableContentWidthProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnLiveInputChanged());
        ViewerChromeEnabledProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnLiveInputChanged());
        DocumentScrollEnabledProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnLiveInputChanged());
        WheelProxyEnabledProperty.Changed.AddClassHandler<ApplicateWebMarkdownDocumentView>((view, _) => view.OnLiveInputChanged());
    }

    public ApplicateWebMarkdownDocumentView(IApplicateHtmlMarkdownRenderer renderer)
        : this(renderer, shellAssetFactory: null)
    {
    }

    public ApplicateWebMarkdownDocumentView(
        IApplicateHtmlMarkdownRenderer renderer,
        IApplicateShellAssetBundleFactory? shellAssetFactory)
        : this(renderer, shellAssetFactory, new ApplicateRenderedBodyCache())
    {
    }

    internal ApplicateWebMarkdownDocumentView(
        IApplicateHtmlMarkdownRenderer renderer,
        IApplicateShellAssetBundleFactory? shellAssetFactory,
        ApplicateRenderedBodyCache renderedBodyCache)
        : this(renderer, shellAssetFactory, renderedBodyCache, fullRenderDeliveryHooks: null)
    {
    }

    internal ApplicateWebMarkdownDocumentView(
        IApplicateHtmlMarkdownRenderer renderer,
        IApplicateShellAssetBundleFactory? shellAssetFactory,
        ApplicateRenderedBodyCache renderedBodyCache,
        ApplicateFullRenderDeliveryHooks? fullRenderDeliveryHooks)
    {
        TraceDiagMs("startup-webview", "webview-view-ctor-start");
        _renderer = renderer;
        _renderedBodyCache = renderedBodyCache;
        _shellAssetFactory = shellAssetFactory;
        // Shell mode requires both the env-var flag AND the factory injection.
        // Missing either falls back to legacy per-document Navigate.
        _shellMode = ApplicateRendererShellMode.IsEnabled && shellAssetFactory is not null;
        TraceDiagMs("startup-webview", "native-webview-ctor-start");
        _webView = new ApplicateNativeWebView
        {
            ClipToBounds = true,
            ContextFlyout = null,
            ContextMenu = null,
            Focusable = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        var webView = _webView;
        _serializeFullRenderMessage = fullRenderDeliveryHooks?.Serialize
            ?? (static message => JsonSerializer.Serialize(message));
        _tryPostFullRenderMessageNative = fullRenderDeliveryHooks?.TryPostNative
            ?? TryPostRendererMessageNative;
        _invokeFullRenderMessageRaw = fullRenderDeliveryHooks?.InvokeRaw
            ?? (script => webView.InvokeScript(script));
        _fullRenderDeliveryObserved = fullRenderDeliveryHooks?.DeliveryObserved;
        TraceDiagMs("startup-webview", "native-webview-ctor-end");

        _webView.EnvironmentRequested += OnEnvironmentRequested;
        _webView.AdapterCreated += OnAdapterCreated;
        _webView.NavigationStarted += OnNavigationStarted;
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.NewWindowRequested += OnNewWindowRequested;
        _webView.WebMessageReceived += OnWebMessageReceived;

        Content = _webView;
        UseLayoutRounding = true;
        ClipToBounds = true;
        ActualThemeVariantChanged += OnThemeChanged;
        AddHandler(KeyDownEvent, OnWebViewKeyDown, handledEventsToo: true);
        TraceDiagMs("startup-webview", "webview-view-ctor-end");
    }

    /// <summary>
    /// Sole <see cref="ApplicateTrace.DiagMs"/> entry point for this view, so
    /// every marker it emits identifies WHICH host emitted it.
    ///
    /// The process runs two <c>ApplicateSharedWebViewHost</c> instances (viewer
    /// and off-screen edit-preview). <see cref="ApplicateTrace.DiagMs"/> is a
    /// static emitter with no host concept, and <c>renderId</c> is a
    /// per-instance counter, so both hosts stamp the SAME ids into one shared
    /// stderr stream. Attributing a marker to a host by adjacency in that
    /// stream produced two wrong conclusions during the 2026-07-27 tab-switch
    /// investigation; <see cref="_shellDocumentId"/> is process-unique
    /// (<c>Interlocked.Increment</c>) and makes the attribution a field read
    /// instead of an inference.
    ///
    /// The tag is appended at the TAIL of <paramref name="extraFields"/>: the
    /// log extractors match a marker by its leading <c>ms=</c>/<c>detail=</c>
    /// prefix, so a tail field is additive to them and a mid-string one is not.
    /// </summary>
    private void TraceDiagMs(string group, string evt, string extraFields = "")
        => ApplicateTrace.DiagMs(
            group,
            evt,
            extraFields.Length > 0
                ? $"{extraFields} shellDocumentId={_shellDocumentId}"
                : $"shellDocumentId={_shellDocumentId}");

    public MarkdownSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public ReadingPreferences ReadingPreferences
    {
        get => GetValue(ReadingPreferencesProperty);
        set => SetValue(ReadingPreferencesProperty, value);
    }

    public IImageSourceResolver? ImageSourceResolver
    {
        get => GetValue(ImageSourceResolverProperty);
        set => SetValue(ImageSourceResolverProperty, value);
    }

    public double AvailableContentWidth
    {
        get => GetValue(AvailableContentWidthProperty);
        set => SetValue(AvailableContentWidthProperty, value);
    }

    public bool ViewerChromeEnabled
    {
        get => GetValue(ViewerChromeEnabledProperty);
        set => SetValue(ViewerChromeEnabledProperty, value);
    }

    public bool DocumentScrollEnabled
    {
        get => GetValue(DocumentScrollEnabledProperty);
        set => SetValue(DocumentScrollEnabledProperty, value);
    }

    public bool WheelProxyEnabled
    {
        get => GetValue(WheelProxyEnabledProperty);
        set => SetValue(WheelProxyEnabledProperty, value);
    }

    public event EventHandler? DocumentRendered;

    internal event EventHandler? DocumentRenderVisualReady;

    public event EventHandler? DocumentRevealReady;

    public event EventHandler? DocumentFirstPaint;

    public event EventHandler? ProgressiveAppendCompleted;

    public bool HasPendingProgressiveAppend => _progressiveAppendPending;

    public event EventHandler<ApplicateWebThemeChangeSentEventArgs>? ThemeChangeSent;

    public event EventHandler<ApplicateWebThemeAppliedEventArgs>? ThemeApplied;

    public event EventHandler? DocumentRenderInvalidated;

    public event EventHandler<ApplicateWebDocumentScrollEventArgs>? ScrollStateChanged;

    public event EventHandler<ApplicateWebMinimapStateEventArgs>? MinimapStateChanged;

    public event EventHandler<ApplicateWebMinimapSettledEventArgs>? MinimapSettled;

    public event EventHandler<ApplicateWebModeToggleSettledEventArgs>? ModeToggleTransactionSettled;

    public event EventHandler<ApplicateWebWidthDragEventArgs>? WidthDragRequested;

    /// <summary>Raised when a task-list checkbox is toggled (source line + new checked state).</summary>
    public event EventHandler<ApplicateWebTaskToggleEventArgs>? TaskToggleRequested;

    /// <summary>Raised when an editable plain table cell requests a source commit.</summary>
    public event EventHandler<ApplicateWebTableCellEditEventArgs>? TableCellEditRequested;

    public event EventHandler<ApplicateWebWheelEventArgs>? WheelRequested;

    public event EventHandler? ViewerInteractionRequested;

    public event EventHandler<ApplicateWebPreviewSourceLineEventArgs>? PreviewSourceLineChanged;

    public event EventHandler? FallbackRequested;

    /// <summary>
    /// Fires when the renderer reports the current document's heading list
    /// after a chrome rebuild (initial render + each load-document swap).
    /// Drives the Avalonia-side Table of Contents panel.
    /// </summary>
    public event EventHandler<IReadOnlyList<MarkMello.Presentation.ViewModels.DocumentHeading>>? HeadingsChanged;

    /// <summary>
    /// Fires when the renderer's IntersectionObserver picks a new top-visible
    /// heading as the user scrolls. The payload is the heading's stable slug
    /// id; consumers highlight the matching TOC row.
    /// </summary>
    public event EventHandler<string>? ActiveHeadingChanged;

    /// <summary>
    /// Fires when the renderer acks a <c>mode-settle-probe</c> after two
    /// requestAnimationFrame ticks elapse — i.e. once CSS reflow on the new
    /// slot bounds has propagated and one paint has happened. The shared host
    /// uses this to defer <see cref="SetNativeWebViewVisibility"/> on the
    /// Commit fast-path (Ctrl+E same-document reparent), so the user never
    /// sees the HWND repaint at the old document width before the renderer
    /// catches up. One-shot semantics: the host subscribes for one toggle,
    /// unsubscribes on either signal or timeout fallback, and re-arms on the
    /// next toggle.
    /// </summary>
    public event EventHandler? ModeToggleSettled;

    internal bool HasLoadedDocumentForSource(MarkdownSource? source)
        => _hasLoadedDocument && !_awaitingLayoutReady && Equals(Source, source);

    internal bool TryRaiseRetainedReadingProgressForConsumerDebt(
        MarkdownSource? source,
        bool consumerHasReadingProgressDebt)
    {
        if (!consumerHasReadingProgressDebt
            || !HasLoadedDocumentForSource(source)
            || _lastReadingProgress is not { Progress: > 0 } retained
            || retained.RenderId != _activeRevealRenderId
            || !Equals(retained.Source, source))
        {
            return false;
        }

        ScrollStateChanged?.Invoke(
            this,
            new ApplicateWebDocumentScrollEventArgs(
                retained.Progress,
                retained.ScrollTop,
                retained.ScrollHeight,
                retained.ClientHeight,
                retained.TopBlockIndex));
        return true;
    }

    // Re-emit DocumentRevealReady for a same-source no-op reload where the
    // document is already fully loaded AND painted (HasLoadedDocumentForSource is
    // true). A value-equal reload yields UpdateInputs action=None -> no QueueRender
    // -> no fresh reveal-ready, so the document-switch reveal cover would otherwise
    // wait out its 8s idle fallback. Raises the event DIRECTLY (does NOT go through
    // CompleteDocumentRevealReady, does NOT touch _documentRevealReadyRaised /
    // _hasLayoutReady / _postReadyEnhancementsComplete), so the real-render reveal
    // gate is untouched. Garbage-free by construction: the guard is false for the
    // whole duration of any real render (QueueRender clears _hasLoadedDocument), so
    // this can only fire when the content is already on screen.
    internal void RaiseDocumentRevealReadyForLoadedSource(MarkdownSource? source)
    {
        if (!HasLoadedDocumentForSource(source))
        {
            return;
        }

        TraceDiagMs(
            "diag-gate",
            "document-reveal-ready-reemit-noop",
            $"path={source?.Path ?? "(null)"}");
        DocumentRevealReady?.Invoke(this, EventArgs.Empty);
        DocumentFirstPaint?.Invoke(this, EventArgs.Empty);
    }

    // Consumer-owned debt pull (design REVISION 4, work-items/active/2026-07-25-
    // toc-empty-on-open/design.md D4/D6). Folds in the prior
    // RaiseDocumentHeadingsForLoadedSource -- one method, one entry point.
    //
    // Gate finding F2 (98f99ab) showed the HOST cannot pick the right trigger:
    // discriminating on inputUpdateAction (None vs ApplyLivePreferences) is a
    // host-observable proxy for a fact only the CONSUMER can name directly --
    // "do I have heading debt". So the trigger lives here: the CALLER
    // (ApplicateViewerView.IssueRenderRequest, ApplicateEditPreviewView.
    // ApplyWebPreviewSource, both AFTER RequestRender -- invariant I9) answers
    // "do I have debt" directly via consumerHasHeadingDebt -- own collection
    // empty AND not currently showing its own renderer-failure view, so a
    // deliberate clear beside a failure view (E2, a non-fatal render failure)
    // is never mistaken for real debt (E1, Document went null) and pulled
    // back beside it (design D4, DEFECT-1). This method answers the OTHER
    // question, "do I hold a payload valid for this source", via the guard
    // ladder below. Two questions, two owners, no layering.
    //
    // Returns false immediately unless consumerHasHeadingDebt is true. There
    // is no transaction-generation conjunct here (design D6, DEFECT-2): a
    // mode transaction that cancels existing debt (the 80ms defer window
    // invalidated mid-toggle) and then drives only a no-op RequestRender is
    // exactly the case this pull must SETTLE, not skip -- the debt predicate
    // above already forbids firing on a populated collection, so a
    // transaction-generation conjunct here guarded nothing but blocked the
    // only settlement opportunity. Shape A's OWN transactionGeneration == 0
    // gate (ApplicateSharedWebViewHost.cs) is unaffected by this and remains
    // the sole guard against re-emitting reveal-ready mid-transaction. Once
    // past the debt check, this falls through to the EXISTING guard ladder
    // that used to gate RaiseDocumentHeadingsForLoadedSource: loaded-and-
    // painted for this source, source match, capture-generation match
    // (defensive backstop against an early-captured superseded-generation
    // payload -- see _lastHeadingsCaptureGeneration's doc comment for what this
    // does NOT catch), and a non-empty retained payload. Re-emits the payload
    // retained at ingress (_lastHeadings / _lastHeadingsSource, written in
    // HandleHeadingsUpdatedMessage) instead of asking the renderer again:
    // synchronous, so it cannot arrive late relative to this call, and the
    // renderer already holds nothing new to say for this document. Each skip
    // reason is a permanent diag-gate marker (design §7), fire-only (logging a
    // negative would flood -- this runs on every render request).
    internal bool TryRaiseRetainedHeadingsForConsumerDebt(
        MarkdownSource? source,
        bool consumerHasHeadingDebt)
    {
        if (!consumerHasHeadingDebt)
        {
            return false;
        }

        if (!HasLoadedDocumentForSource(source))
        {
            TraceDiagMs(
                "diag-gate",
                "headings-reemit-skipped-not-loaded",
                $"path={source?.Path ?? "(null)"}");
            return false;
        }

        if (!Equals(_lastHeadingsSource, source))
        {
            TraceDiagMs(
                "diag-gate",
                "headings-reemit-skipped-source-mismatch",
                $"path={source?.Path ?? "(null)"} retainedPath={_lastHeadingsSource?.Path ?? "(null)"}");
            return false;
        }

        if (_lastHeadingsCaptureGeneration != _activeRevealRenderId)
        {
            TraceDiagMs(
                "diag-gate",
                "headings-reemit-skipped-capture-generation-superseded",
                $"path={source?.Path ?? "(null)"} retainedGeneration={_lastHeadingsCaptureGeneration} activeGeneration={_activeRevealRenderId}");
            return false;
        }

        if (_lastHeadings.Count == 0)
        {
            TraceDiagMs(
                "diag-gate",
                "headings-reemit-skipped-no-retained-payload",
                $"path={source?.Path ?? "(null)"}");
            return false;
        }

        TraceDiagMs(
            "diag-gate",
            "headings-reemit",
            $"path={source?.Path ?? "(null)"} count={_lastHeadings.Count}");
        HeadingsChanged?.Invoke(this, _lastHeadings);
        return true;
    }

    // Second Shape-B member (work-items/decisions/2026-07-26-noop-reload-signal-
    // reemit-ownership.md). Same split of questions as the heading pull above:
    // the CALLER answers "do I have debt" (ApplicateViewerView.
    // HasMinimapReservationDebt over its own _webMinimapReservedWidth -- the host
    // cannot observe that field), and this method answers "do I hold a payload
    // valid for this source".
    //
    // WRITER ENUMERATION (the decision's obligation on every Shape-B member).
    // The consumer field _webMinimapReservedWidth has exactly three writers and
    // no others:
    //   W1 ApplicateViewerView.SyncFromViewModel, _viewModel is null -> 0. Cannot
    //      reach a pull: that branch returns before IssueRenderRequest, which
    //      itself returns early on a null ViewModel.
    //   W2 ApplicateViewerView.SyncFromViewModel, document-identity transition
    //      -> 0. REAL DEBT when the renderer still holds the same document with
    //      the minimap drawn (close all tabs, reopen from Recents: action=None,
    //      no render, no replay). Guards 2-4 below reject the other case (a
    //      genuinely different document), where a real render follows and the
    //      renderer will report afresh.
    //   W3 ApplicateViewerView.OnHostMinimapStateChanged with Visible=false -> 0.
    //      A DELIBERATE clear (the minimap was hidden), and the E2-analogue this
    //      member must never undo.
    // W3 needs no separate consumer-observable discriminator -- and this is where
    // the heading analogy legitimately CHANGES SHAPE rather than being copied.
    // Headings' E2 comes from a different owner (the airspace compositor) than
    // the retained payload, so the retained list stays non-empty across it and a
    // consumer-side discriminator (_failureView.IsVisible) is required. Here the
    // ONLY writer that deliberately empties the consumer is the very message that
    // writes this retention, so retention and consumer move together: after W3
    // the retained payload is itself Visible=false, and guard 5 below rejects it.
    // The discriminator is the retained payload. A consumer-side flag would be a
    // second place that knows how to recover this state -- exactly what the
    // decision's one-owner rule forbids.
    //
    // CURRENCY. There is no INV-ORDER analogue for this payload: ShouldCompleteRender
    // does not require _hasMinimapState, so HasLoadedDocumentForSource(source)
    // does NOT imply this generation posted a minimap-state. Guard 4 (capture
    // generation) is therefore the load-bearing check, not a backstop, and it
    // fails closed: no minimap-state for the current generation means no pull.
    // The residual it cannot close is the same LATE-arrival window the heading
    // path carries (a payload stamped at ingress with the new generation) --
    // bounded here by the fact that the value re-raised is the last thing the
    // renderer said about THIS document under THIS generation, and by the next
    // live minimap-state overwriting it.
    //
    // Synchronous by construction, so it cannot arrive late relative to its own
    // call.
    //
    // GUARD ORDER is chosen for diagnostic signal, not for correctness -- every
    // guard is a pure read and all of them must pass, so the order is free. The
    // two high-frequency negatives return SILENTLY and everything past them
    // logs, because past them the host genuinely holds a positive reservation
    // while a consumer reports debt: a rare and interesting window worth a
    // permanent marker. This is the same reasoning the heading pull applies to
    // its own high-frequency negative ("logging a negative would flood -- this
    // runs on every render request"), but the frequencies fall differently:
    // there the populated-collection case short-circuits, here a consumer with
    // the minimap OFF reports debt on EVERY sync, so the retained-payload check
    // is the one that must stay quiet.
    internal bool TryRaiseRetainedMinimapStateForConsumerDebt(
        MarkdownSource? source,
        bool consumerHasMinimapDebt)
    {
        if (!consumerHasMinimapDebt)
        {
            return false;
        }

        // The minimap analogue of the heading pull's empty-payload guard, and
        // W3's discriminator: a retained "minimap hidden" state reserves nothing,
        // so re-raising it could only ever confirm the zero the consumer already
        // holds -- while wrongly reporting that a debt was settled. Deliberately
        // FIRST and deliberately SILENT: with the minimap off, the consumer
        // holds 0 legitimately and so reports debt on every sync, and a diag
        // line here would be one stderr write per render request forever.
        if (_lastMinimapState is not { Visible: true, ReservedWidth: > 0 } retained)
        {
            return false;
        }

        if (!HasLoadedDocumentForSource(source))
        {
            TraceDiagMs(
                "diag-gate",
                "minimap-state-reemit-skipped-not-loaded",
                $"path={source?.Path ?? "(null)"}");
            return false;
        }

        if (!Equals(_lastMinimapStateSource, source))
        {
            TraceDiagMs(
                "diag-gate",
                "minimap-state-reemit-skipped-source-mismatch",
                $"path={source?.Path ?? "(null)"} retainedPath={_lastMinimapStateSource?.Path ?? "(null)"}");
            return false;
        }

        if (_lastMinimapStateCaptureGeneration != _activeRevealRenderId)
        {
            TraceDiagMs(
                "diag-gate",
                "minimap-state-reemit-skipped-capture-generation-superseded",
                $"path={source?.Path ?? "(null)"} retainedGeneration={_lastMinimapStateCaptureGeneration} activeGeneration={_activeRevealRenderId}");
            return false;
        }

        TraceDiagMs(
            "diag-gate",
            "minimap-state-reemit",
            $"path={source?.Path ?? "(null)"} reservedWidth={retained.ReservedWidth:F2}");
        MinimapStateChanged?.Invoke(this, retained);
        return true;
    }

    internal bool LastLayoutReadyWasCached => _lastLayoutReadyWasCached;

    internal bool HasLoadedDocumentForReveal => _hasLoadedDocument;

    internal ApplicateWebInputUpdateAction UpdateInputs(
        MarkdownSource? source,
        ReadingPreferences readingPreferences,
        IImageSourceResolver? imageSourceResolver,
        double availableContentWidth,
        bool viewerChromeEnabled,
        bool documentScrollEnabled = true,
        bool wheelProxyEnabled = false,
        bool deferLivePreferencesUntilModeSettleProbe = false,
        bool skipFrameWaitUntilRenderReady = false)
    {
        var sourceChanged = !Equals(Source, source);
        var action = DetermineInputUpdateAction(
            sourceChanged: sourceChanged,
            imageSourceResolverChanged: !ReferenceEquals(ImageSourceResolver, imageSourceResolver),
            hasLoadedDocument: _hasLoadedDocument,
            readingPreferencesChanged: ReadingPreferences != readingPreferences,
            availableContentWidthChanged: !AreEqual(AvailableContentWidth, availableContentWidth),
            viewerChromeEnabledChanged: ViewerChromeEnabled != viewerChromeEnabled,
            documentScrollEnabledChanged: DocumentScrollEnabled != documentScrollEnabled,
            wheelProxyEnabledChanged: WheelProxyEnabled != wheelProxyEnabled);

        ApplicateTrace.ModeToggle(
            $"Web.UpdateInputs action={action} oldPath={Source?.Path ?? "(null)"} newPath={source?.Path ?? "(null)"} hasLoaded={_hasLoadedDocument} awaiting={_awaitingLayoutReady} theme={GetThemeName()} chrome={viewerChromeEnabled}");

        _isUpdatingInputs = true;
        try
        {
            ReadingPreferences = readingPreferences;
            ImageSourceResolver = imageSourceResolver;
            AvailableContentWidth = availableContentWidth;
            ViewerChromeEnabled = viewerChromeEnabled;
            DocumentScrollEnabled = documentScrollEnabled;
            WheelProxyEnabled = wheelProxyEnabled;
            Source = source;
        }
        finally
        {
            _isUpdatingInputs = false;
        }

        if (action == ApplicateWebInputUpdateAction.Render)
        {
            QueueRender(skipFrameWaitUntilRenderReady);
            return action;
        }

        if (action == ApplicateWebInputUpdateAction.ApplyLivePreferences
            && !deferLivePreferencesUntilModeSettleProbe)
        {
            ApplyReadingPreferences();
        }

        return action;
    }

    /// <summary>
    /// Scroll the document by a delta from the host. Used when the host owns
    /// wheel routing (WheelProxyEnabled = true) and needs to translate a
    /// wheel event back into a document scroll.
    /// </summary>
    internal void ScrollDocumentBy(double deltaY)
    {
        if (!_hasLoadedDocument)
        {
            return;
        }

        PostRendererMessage(new { type = "scroll-by", deltaY });
    }

    /// <summary>
    /// Scroll the renderer to the block carrying the given
    /// <c>data-mm-block-index</c> attribute. No-op when the document has not
    /// loaded yet or no matching element exists.
    /// </summary>
    internal void ScrollToBlock(int blockIndex)
    {
        if (!_hasLoadedDocument || blockIndex < 0)
        {
            return;
        }

        PostRendererMessage(new { type = "scroll-to-block", blockIndex });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Bind the declared-geometry source to whichever slot this view was
        // just parented into. A shared-host reparent detaches and re-attaches,
        // so the binding follows the view across consumers without either
        // consumer knowing about it.
        AttachDeclaredGeometryListeners();

        // The WebView2 child HWND occludes any Avalonia overlay that draws in
        // its rectangle (Windows airspace). The in-tree modals live in BodyPanel
        // as sibling overlays and would otherwise be partially covered: the
        // upstream "Unsaved changes" prompt and the delimiter review sheet. Hide
        // the HWND while either is open so the modal renders cleanly. Which
        // modals those are is the view model's call, not this view's -- it reads
        // the one predicate MainWindowViewModel.IsWebViewOccludingModalOpen.
        // Other upstream popups (settings, app menu) are intentionally
        // non-overlay top-level windows so they already sit above the WebView and
        // do not need this treatment.
        _mainWindowViewModel =
            TopLevel.GetTopLevel(this)?.DataContext as MarkMello.Presentation.ViewModels.MainWindowViewModel;
        if (_mainWindowViewModel is not null)
        {
            _mainWindowViewModel.PropertyChanged += OnMainWindowViewModelPropertyChanged;

            // SyncWebViewAirspaceVisibility tracks _hiddenForModal internally
            // and only writes IsVisible on modal-state transitions, so it is
            // safe to call here even though OnAttachedToVisualTree fires
            // asynchronously (during Measure / ContentPresenter template
            // application, after any BeginIntentionalReparent using-block has
            // already disposed). See the SyncWebViewAirspaceVisibility body
            // for the full WHY.
            SyncWebViewAirspaceVisibility();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachDeclaredGeometryListeners();

        if (_mainWindowViewModel is not null)
        {
            _mainWindowViewModel.PropertyChanged -= OnMainWindowViewModelPropertyChanged;
            _mainWindowViewModel = null;

            // On intentional reparent (shared-host AttachTo), the host owns
            // _webView.IsVisible — specifically it parks the native HWND
            // BEFORE the reparent as anti-airspace-leak (see
            // ApplicateSharedWebViewHost.AttachTo: ParkNativeWebViewForReparent()).
            // Restoring to true here unconditionally would undo that hide and
            // expose the HWND at previous bounds during the layout-pass gap.
            // The same `_intentionalReparentDepth == 0` guard governs
            // CancelRender below — gating this restoration the same way
            // keeps the two policies aligned.
            if (_intentionalReparentDepth == 0)
            {
                _webView.IsVisible = true;
            }
        }

        // Skip cancelling the in-flight render when the detach is part of an
        // intentional shared-host reparent: the WebView2 instance is kept alive
        // by NativeWebView.BeginReparenting and we want navigation to continue
        // straight into the new parent without restart. Real detaches (control
        // disposed, window closed) still cancel as before.
        if (_intentionalReparentDepth == 0)
        {
            CancelRender();
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnMainWindowViewModelPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName
            == nameof(MarkMello.Presentation.ViewModels.MainWindowViewModel.IsWebViewOccludingModalOpen))
        {
            SyncWebViewAirspaceVisibility();
        }
    }

    // Tracks whether THIS method previously hid _webView for an in-tree modal —
    // enables coexistence with the shared-host anti-airspace-leak path
    // (which also writes _webView.IsVisible=false before intentional reparents).
    // Without this tracker, SyncWebViewAirspaceVisibility would unconditionally
    // restore IsVisible=true on every OnAttachedToVisualTree firing — and
    // OnAttachedToVisualTree fires asynchronously during the Measure pass,
    // AFTER any BeginIntentionalReparent using-block has already disposed —
    // so the host's pre-reparent hide would be silently undone, leaving the
    // HWND visible at OLD bounds for the layout-pass gap on every reparent.
    private bool _hiddenForModal;

    /// <summary>
    /// The SINGLE owner of "park the native child window so an in-tree modal can be
    /// seen". Which modals qualify is decided once, in
    /// <c>MainWindowViewModel.IsWebViewOccludingModalOpen</c>; a second tracker beside
    /// this one, keyed to a second modal, would be a second half-owner of one airspace
    /// rule — the failure the notice-popup owner's own remarks already name.
    /// </summary>
    private void SyncWebViewAirspaceVisibility()
    {
        var shouldHideForModal = _mainWindowViewModel?.IsWebViewOccludingModalOpen == true;
        if (shouldHideForModal && !_hiddenForModal)
        {
            // A modal just opened (or first attach while one is open) — hide HWND
            // so the Avalonia overlay isn't occluded by Win32 airspace.
            _hiddenForModal = true;
            _webView.IsVisible = false;
        }
        else if (!shouldHideForModal && _hiddenForModal)
        {
            // The last modal just closed — restore the visibility WE took away.
            _hiddenForModal = false;
            _webView.IsVisible = true;
        }
        // else: no transition we own. Critical: do NOT write _webView.IsVisible
        // here when no modal is open and we never hid it — that would
        // override the shared-host's anti-airspace-leak hide set just before
        // an intentional reparent.
    }

    /// <summary>
    /// Begin an intentional reparent that keeps the native WebView adapter and
    /// in-flight render alive across the detach + re-attach pair. Used by the
    /// shared-host service when moving the view between viewer and edit-mode
    /// preview panels. Disposing the returned scope ends the reparent.
    /// </summary>
    internal IDisposable BeginIntentionalReparent()
    {
        _intentionalReparentDepth++;
        var inner = _webView.BeginReparenting(false);
        return new ReparentScope(this, inner);
    }

    /// <summary>
    /// Hide or show the underlying native HWND. Used by the shared-host
    /// service to suppress the WebView's backing store during the brief
    /// window between reparenting into a new slot and Avalonia's next
    /// layout pass propagating the new bounds to the HWND — without this,
    /// the HWND repaints at its previous (warmup) position and size for a
    /// single frame and visibly leaks over the tab strip and chrome area.
    /// </summary>
    internal void SetNativeWebViewVisibility(bool isVisible)
    {
        ApplicateTrace.ModeToggle($"SetNativeWebViewVisibility({isVisible}) viewId={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this):X8} wrapper.Bounds={_webView.Bounds}");
        SetNativeWebViewWindowVisibility(isVisible);
    }

    internal void ParkNativeWebViewForReparent()
    {
        ApplicateTrace.ModeToggle($"ParkNativeWebViewForReparent viewId={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this):X8} wrapper.Bounds={_webView.Bounds}");

        if (!OperatingSystem.IsWindows())
        {
            SetNativeWebViewVisibility(false);
            return;
        }

        var handle = _webView.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        if (!TryCaptureNativeWebViewPlacement(handle, out var placement))
        {
            SetNativeWebViewWindowVisibility(false);
            return;
        }

        _pendingNativeHiddenPaintPlacement = null;
        var offscreenX = CalculateNativeOffscreenX(handle, placement.Width);
        var flags = NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpNoOwnerZOrder
            | NativeMethods.SwpNoCopyBits;
        SetNativeWebViewTreeVisibility(handle, isVisible: false);
        var moved = NativeMethods.SetWindowPos(
            handle,
            IntPtr.Zero,
            offscreenX,
            placement.Y,
            placement.Width,
            placement.Height,
            flags);
        ApplicateTrace.ModeToggle(
            $"ParkNativeWebViewForReparent moved={moved} saved={placement.X},{placement.Y},{placement.Width}x{placement.Height} offscreenX={offscreenX}");
    }

    private void SetNativeWebViewWindowVisibility(bool isVisible)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = _webView.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            if (isVisible)
            {
                SyncNativeWebViewWindowSize(handle);
            }
            else
            {
                _pendingNativeHiddenPaintPlacement = null;
                ReleaseNativeWebViewFocusBeforeHide(handle);
            }

            SetNativeWebViewTreeVisibility(handle, isVisible);
            return;
        }

        // Non-Windows fallback: preserve the old control-level visibility path
        // where there is no HWND airspace race to hide directly.
        _webView.IsVisible = isVisible;
    }

    private void ReleaseNativeWebViewFocusBeforeHide(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var focused = NativeMethods.GetFocus();
        var focusSource = "thread";
        if (!IsNativeFocusInsideWebView(handle, focused))
        {
            if (!TryGetForegroundFocusedWindow(out var foregroundFocused)
                || !IsNativeFocusInsideWebView(handle, foregroundFocused))
            {
                return;
            }

            focused = foregroundFocused;
            focusSource = "foreground";
        }

        var focusTarget = TopLevel.GetTopLevel(_webView)?.TryGetPlatformHandle()?.Handle
            ?? NativeMethods.GetParent(handle);
        if (focusTarget == IntPtr.Zero
            || focusTarget == handle
            || IsNativeFocusInsideWebView(handle, focusTarget))
        {
            return;
        }

        var previous = NativeMethods.SetFocus(focusTarget);
        var setFocusError = previous == IntPtr.Zero
            ? Marshal.GetLastWin32Error()
            : 0;
        var focusedAfter = NativeMethods.GetFocus();
        if (IsNativeFocusInsideWebView(handle, focusedAfter))
        {
            TraceDiagMs(
                "pane-seq",
                "native-focus-release-failed",
                $"source={focusSource} focus=0x{focused.ToInt64():X} target=0x{focusTarget.ToInt64():X} previous=0x{previous.ToInt64():X} after=0x{focusedAfter.ToInt64():X} error={setFocusError}");
            return;
        }

        ApplicateTrace.ModeToggle(
            $"ReleaseNativeWebViewFocusBeforeHide source={focusSource} focus=0x{focused.ToInt64():X} target=0x{focusTarget.ToInt64():X} previous=0x{previous.ToInt64():X} after=0x{focusedAfter.ToInt64():X} error={setFocusError}");
    }

    private static bool IsNativeFocusInsideWebView(IntPtr root, IntPtr focused)
        => root != IntPtr.Zero
           && focused != IntPtr.Zero
           && (focused == root || NativeMethods.IsChild(root, focused));

    private static bool TryGetForegroundFocusedWindow(out IntPtr focused)
    {
        var info = new NativeGuiThreadInfo
        {
            CbSize = Marshal.SizeOf<NativeGuiThreadInfo>(),
        };
        if (!NativeMethods.GetGUIThreadInfo(0, ref info))
        {
            focused = IntPtr.Zero;
            return false;
        }

        focused = info.FocusWindow;
        return focused != IntPtr.Zero;
    }

    internal void PrepareNativeWebViewForHiddenPaint()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var handle = _webView.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        SyncNativeWebViewWindowSize(handle);
        if (!TryCaptureNativeWebViewPlacement(handle, out var placement))
        {
            return;
        }

        _pendingNativeHiddenPaintPlacement = placement;
        var offscreenX = CalculateNativeOffscreenX(handle, placement.Width);
        var flags = NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpNoOwnerZOrder
            | NativeMethods.SwpNoCopyBits;
        SyncNativeWebViewChildTree(handle);
        var moved = NativeMethods.SetWindowPos(
            handle,
            IntPtr.Zero,
            offscreenX,
            placement.Y,
            placement.Width,
            placement.Height,
            flags);
        SetNativeWebViewTreeVisibility(handle, isVisible: true);
        ApplicateTrace.ModeToggle(
            $"PrepareNativeWebViewForHiddenPaint moved={moved} saved={placement.X},{placement.Y},{placement.Width}x{placement.Height} offscreenX={offscreenX}");
    }

    internal void CompleteNativeWebViewHiddenPaint()
    {
        if (!OperatingSystem.IsWindows())
        {
            SetNativeWebViewVisibility(true);
            return;
        }

        var handle = _webView.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            SetNativeWebViewVisibility(true);
            return;
        }

        var placementSource = "pending";
        if (_pendingNativeHiddenPaintPlacement is not { } placement)
        {
            SyncNativeWebViewWindowSize(handle);
            if (!TryCaptureNativeWebViewPlacement(handle, out placement))
            {
                SetNativeWebViewVisibility(true);
                return;
            }

            placementSource = "current";
        }

        _pendingNativeHiddenPaintPlacement = null;
        SetNativeWebViewTreeVisibility(handle, isVisible: false);
        // Do not copy the offscreen backing store into the visible slot. The
        // 2026-05-24 frame capture showed WebView2 can expose one fragmented
        // text frame when Windows preserves those bits during the move back.
        // Force a normal repaint at the settled bounds instead. Transactional
        // mode switches intentionally use the current hidden placement here:
        // moving the HWND offscreen before the renderer's rAF-settle ACK can
        // stall that ACK, so the no-copy repaint belongs at reveal time.
        var flags = NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpNoOwnerZOrder
            | NativeMethods.SwpNoCopyBits;
        var restored = NativeMethods.SetWindowPos(
            handle,
            IntPtr.Zero,
            placement.X,
            placement.Y,
            placement.Width,
            placement.Height,
            flags);
        SyncNativeWebViewChildTree(handle);
        SetNativeWebViewTreeVisibility(handle, isVisible: true);
        ApplicateTrace.ModeToggle(
            $"CompleteNativeWebViewHiddenPaint restored={restored} source={placementSource} saved={placement.X},{placement.Y},{placement.Width}x{placement.Height}");
    }

    private void SyncNativeWebViewWindowSize(IntPtr handle)
    {
        const int NativeWindowPlacementTolerance = 1;

        var bounds = _webView.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var scaling = TopLevel.GetTopLevel(_webView)?.RenderScaling ?? 1.0;
        var (width, height) = ToNativeViewportPixels(bounds.Size, scaling);
        var flags = NativeMethods.SwpNoMove
            | NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpNoOwnerZOrder
            | NativeMethods.SwpNoCopyBits;
        var hasMatchingPlacement = TryCaptureNativeWebViewPlacement(handle, out var currentPlacement)
            && SysMath.Abs(currentPlacement.X) <= NativeWindowPlacementTolerance
            && SysMath.Abs(currentPlacement.Y) <= NativeWindowPlacementTolerance
            && SysMath.Abs(currentPlacement.Width - width) <= NativeWindowPlacementTolerance
            && SysMath.Abs(currentPlacement.Height - height) <= NativeWindowPlacementTolerance;
        var ok = hasMatchingPlacement
            || NativeMethods.SetWindowPos(handle, IntPtr.Zero, 0, 0, width, height, flags);
        SyncNativeWebViewChildTree(handle);
        var parent = NativeMethods.GetParent(handle);
        _ = NativeMethods.GetWindowRect(handle, out var rect);
        ApplicateTrace.ModeToggle(
            $"SyncNativeWebViewWindowSize ok={ok} dips={bounds.Width:F1}x{bounds.Height:F1} scale={scaling:F2} px={width}x{height} parent=0x{parent.ToInt64():X} rect={rect.Left},{rect.Top},{rect.Right},{rect.Bottom}");
    }

    /// <summary>
    /// Single owner of the dips -> native-pixel conversion for the WebView
    /// viewport. Both the arranged-bounds path
    /// (<see cref="SyncNativeWebViewWindowSize"/>) and the declared-geometry
    /// path (<see cref="ApplyDeclaredNativeViewportGeometry"/>) round the same
    /// way, so a declaration made while the slot is invisible and the sync made
    /// after it is arranged cannot disagree by a rounding step.
    /// </summary>
    private static (int Width, int Height) ToNativeViewportPixels(Size dips, double scaling)
        => (SysMath.Max(1, (int)SysMath.Round(dips.Width * scaling, MidpointRounding.AwayFromZero)),
            SysMath.Max(1, (int)SysMath.Round(dips.Height * scaling, MidpointRounding.AwayFromZero)));

    // ── Declared target viewport geometry (decision 2026-08-10, component C2) ──
    //
    // The host used to open WebView2 having never set its geometry for the
    // document build. The consumer slot is IsVisible=false for the whole build
    // (ApplicateAirspaceCompositor.OnAttachCompleted / OnRenderStarting), and
    // Avalonia does not arrange an invisible subtree — decompiled
    // Avalonia.Controls 12.1.0 NativeControlHost.TryUpdateNativeControlPosition
    // reads `IsEffectivelyVisible && bounds.HasValue ? ShowInBounds : HideWithSize`.
    // So _webView.Bounds is unavailable exactly during the period it is needed,
    // Chromium composited the entire document at the 1024x768 warm-up size, and
    // the frame the user saw first was that stale surface — at least 55 ms older
    // than its own presentation
    // (work-items/bugs/2026-08-09-startup-presents-a-stale-composited-frame.md).
    //
    // The fix declares the geometry the slot WILL be arranged at and carries it
    // to Chromium for the whole build, so the build geometry equals the reveal
    // geometry and the stale frame differs from the new one by margins rather
    // than by line wrapping.
    //
    // Source of truth is the slot's CONTAINER minus the slot's own Margin. The
    // container keeps arranging while the slot is invisible (it carries an
    // explicit Width and stretches vertically, so neither axis depends on the
    // invisible child's zero DesiredSize) — measured 2026-08-10: container
    // 1177.6 x 1126.4 against the arranged wrapper's 1165.6 x 1126.4, height
    // exact and width differing by exactly the slot's 12.0 dip scrollbar gutter
    // (ApplicateDocumentLayout.GetWebSlotScrollBarGutter). Reading the container
    // raw would size the viewport 12 dips too wide on every reveal.
    //
    // It FOLLOWS that container rather than sampling it once: whether the TOC
    // opens inside the invisible window is a race, and the container was
    // observed re-arranging 1658.4 -> 1177.6 with the slot still invisible. A
    // one-shot read at commit is not equivalent to continuous declaration.
    // Event-driven throughout — no timers.
    private Visual? _declaredGeometryContainer;
    private Layoutable? _declaredGeometryContainerLayout;
    private Layoutable? _declaredGeometrySlot;
    private (int Width, int Height)? _declaredNativeViewportPixels;

    /// <summary>
    /// The geometry the slot will be revealed at: its container's arrangement
    /// less the slot's own <see cref="Layoutable.Margin"/>. Pure so the rule can
    /// be tested without a native window.
    /// </summary>
    internal static bool TryCalculateDeclaredViewportDips(
        Rect containerBounds,
        Thickness slotMargin,
        out Size dips)
    {
        var width = containerBounds.Width - slotMargin.Left - slotMargin.Right;
        var height = containerBounds.Height - slotMargin.Top - slotMargin.Bottom;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            dips = default;
            return false;
        }

        dips = new Size(width, height);
        return true;
    }

    private void AttachDeclaredGeometryListeners()
    {
        DetachDeclaredGeometryListeners();

        if (this.GetVisualParent() is not Layoutable slot
            || slot.GetVisualParent() is not Visual container)
        {
            ApplicateTrace.ModeToggle("DeclaredGeometry bind skipped=no-slot-or-container");
            return;
        }

        _declaredGeometrySlot = slot;
        _declaredGeometryContainer = container;
        slot.PropertyChanged += OnDeclaredGeometrySourceChanged;
        container.PropertyChanged += OnDeclaredGeometrySourceChanged;
        if (container is Layoutable layoutableContainer)
        {
            // Runtime-proven necessary, 2026-08-10 F2:
            //   DeclaredGeometry skipped=slot-visibility cause=no-native-handle
            // At the instant the host hides the slot the WebView's platform
            // handle does not exist yet (Avalonia re-establishes the native
            // attachment after the reparent), so the FIRST and most valuable
            // declaration — the one that precedes the document build — was
            // being dropped, leaving the fix dependent on the container
            // happening to resize later. On a startup where the table of
            // contents is already open that never happens and nothing is
            // declared at all.
            //
            // LayoutUpdated is the retry edge: the container is visible and
            // laying out throughout the build, so this re-attempts on the very
            // next layout pass after the handle appears. It is an EVENT, not a
            // duration — no timer. Every attempt is idempotent: a failed write
            // leaves _declaredNativeViewportPixels unset so the next pass
            // retries, and a successful one dedupes every pass after it.
            _declaredGeometryContainerLayout = layoutableContainer;
            layoutableContainer.LayoutUpdated += OnDeclaredGeometryContainerLayoutUpdated;
        }
        ApplicateTrace.ModeToggle(
            $"DeclaredGeometry bound slot={slot.GetType().Name} slotVisible={slot.IsVisible} "
            + $"container={container.GetType().Name} containerBounds={container.Bounds}");
        ApplyDeclaredNativeViewportGeometry("attach");
    }

    private void DetachDeclaredGeometryListeners()
    {
        if (_declaredGeometrySlot is not null)
        {
            _declaredGeometrySlot.PropertyChanged -= OnDeclaredGeometrySourceChanged;
            _declaredGeometrySlot = null;
        }

        if (_declaredGeometryContainer is not null)
        {
            _declaredGeometryContainer.PropertyChanged -= OnDeclaredGeometrySourceChanged;
            _declaredGeometryContainer = null;
        }

        if (_declaredGeometryContainerLayout is not null)
        {
            _declaredGeometryContainerLayout.LayoutUpdated -= OnDeclaredGeometryContainerLayoutUpdated;
            _declaredGeometryContainerLayout = null;
        }

        _declaredNativeViewportPixels = null;
    }

    private void OnDeclaredGeometryContainerLayoutUpdated(object? sender, EventArgs e)
        // traceSkips:false -- this edge fires on every layout pass, so its
        // skips are noise; the semantic edges above still report theirs.
        => ApplyDeclaredNativeViewportGeometry("container-layout", traceSkips: false);

    private void OnDeclaredGeometrySourceChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // Bounds: the container re-arranged (the TOC opened, the window
        // resized) — follow it. IsVisible: the slot just entered or left the
        // period Avalonia refuses to arrange — arm or disarm.
        if (e.Property == Visual.BoundsProperty)
        {
            ApplyDeclaredNativeViewportGeometry("container-bounds");
        }
        else if (e.Property == Visual.IsVisibleProperty)
        {
            ApplyDeclaredNativeViewportGeometry("slot-visibility");
        }
    }

    private void ApplyDeclaredNativeViewportGeometry(string reason, bool traceSkips = true)
    {
        if (!OperatingSystem.IsWindows() || !ApplicateNativeViewportDeclarationMode.IsEnabled)
        {
            return;
        }

        // Avalonia owns the native geometry whenever it is willing to arrange
        // this subtree. The declaration owns it ONLY in the window Avalonia
        // abdicates. Never both — and clearing the cache here is what makes the
        // NEXT invisible window re-declare from scratch instead of trusting a
        // value some other writer has since overwritten.
        if (_webView.IsEffectivelyVisible)
        {
            _declaredNativeViewportPixels = null;
            return;
        }

        // The offscreen hidden-paint transaction (Prepare/Complete
        // NativeWebViewHiddenPaint, the Ctrl+E mode toggle) owns the HWND rect
        // while it is in flight. Do not write across it.
        if (_pendingNativeHiddenPaintPlacement is not null)
        {
            return;
        }

        // Past the visibility gate the declaration is ARMED: this is the window
        // it owns, so every remaining bail-out is a silent no-fix and is named
        // in the trace rather than left to be inferred.
        if (_declaredGeometryContainer is null || _declaredGeometrySlot is null)
        {
            if (traceSkips)
            {
                ApplicateTrace.ModeToggle($"DeclaredGeometry skipped={reason} cause=unbound");
            }

            return;
        }

        if (!TryCalculateDeclaredViewportDips(
                _declaredGeometryContainer.Bounds,
                _declaredGeometrySlot.Margin,
                out var dips))
        {
            if (traceSkips)
            {
                ApplicateTrace.ModeToggle(
                    $"DeclaredGeometry skipped={reason} cause=degenerate-container bounds={_declaredGeometryContainer.Bounds}");
            }

            return;
        }

        // No TopLevel means no trustworthy RenderScaling, and declaring at the
        // wrong scale would size the viewport worse than leaving it alone.
        // Every bail-out on this path leaves the shipped reveal behaviour
        // untouched: the declaration failing to arrive costs the stale frame,
        // never the document.
        var scaling = TopLevel.GetTopLevel(_webView)?.RenderScaling ?? 0.0;
        if (!double.IsFinite(scaling) || scaling <= 0)
        {
            if (traceSkips)
            {
                ApplicateTrace.ModeToggle($"DeclaredGeometry skipped={reason} cause=no-toplevel-scaling");
            }

            return;
        }

        var pixels = ToNativeViewportPixels(dips, scaling);
        if (_declaredNativeViewportPixels == pixels)
        {
            return;
        }

        var handle = _webView.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            if (traceSkips)
            {
                ApplicateTrace.ModeToggle(
                    $"DeclaredGeometry skipped={reason} cause=no-native-handle px={pixels.Width}x{pixels.Height}");
            }

            return;
        }

        // Resize only. The adapter HWND's POSITION is owned by Avalonia's
        // NativeControlHost and, mid-reparent, by ParkNativeWebViewForReparent's
        // offscreen park; SwpNoMove keeps both intact.
        var flags = NativeMethods.SwpNoMove
            | NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpNoOwnerZOrder
            | NativeMethods.SwpNoCopyBits;
        if (!NativeMethods.SetWindowPos(handle, IntPtr.Zero, 0, 0, pixels.Width, pixels.Height, flags))
        {
            if (traceSkips)
            {
                ApplicateTrace.ModeToggle(
                    $"DeclaredGeometry skipped={reason} cause=setwindowpos-failed px={pixels.Width}x{pixels.Height}");
            }

            return;
        }

        _declaredNativeViewportPixels = pixels;

        // The child tree is the channel Chromium's viewport actually tracks.
        // Sizing the adapter HWND alone is not enough: WebView2 does not observe
        // its parent window's size (the Win32 tutorial calls put_Bounds by hand,
        // and NotifyParentWindowPositionChanged exists precisely because parent
        // window messages are not observed), and Avalonia's WebView2 path never
        // calls put_Bounds at all.
        SyncNativeWebViewChildTree(handle);
        ApplicateTrace.DiagMs(
            "pane-seq",
            "native-viewport-declared",
            $"reason={reason} dips={dips.Width:F1}x{dips.Height:F1} scale={scaling:F2} px={pixels.Width}x{pixels.Height}");
    }

    private static void SetNativeWebViewTreeVisibility(IntPtr root, bool isVisible)
    {
        if (root == IntPtr.Zero)
        {
            return;
        }

        var windows = EnumerateNativeDescendants(root);
        if (isVisible)
        {
            _ = NativeMethods.ShowWindow(root, NativeMethods.SwShow);
            foreach (var child in windows)
            {
                _ = NativeMethods.ShowWindow(child, NativeMethods.SwShow);
            }
            return;
        }

        for (var index = windows.Count - 1; index >= 0; index--)
        {
            _ = NativeMethods.ShowWindow(windows[index], NativeMethods.SwHide);
        }
        _ = NativeMethods.ShowWindow(root, NativeMethods.SwHide);
    }

    private static void SyncNativeWebViewChildTree(IntPtr root)
    {
        if (root == IntPtr.Zero)
        {
            return;
        }

        var syncedCount = SyncNativeWebViewDirectChildren(root);
        if (syncedCount > 0)
        {
            ApplicateTrace.ModeToggle($"SyncNativeWebViewChildTree synced={syncedCount}");
        }
    }

    private static int SyncNativeWebViewDirectChildren(IntPtr parent)
    {
        var syncedCount = 0;
        foreach (var child in EnumerateDirectNativeChildren(parent))
        {
            if (NativeMethods.GetClientRect(parent, out var parentClient))
            {
                var width = SysMath.Max(1, parentClient.Right - parentClient.Left);
                var height = SysMath.Max(1, parentClient.Bottom - parentClient.Top);
                var flags = NativeMethods.SwpNoZOrder
                    | NativeMethods.SwpNoActivate
                    | NativeMethods.SwpNoOwnerZOrder
                    | NativeMethods.SwpNoCopyBits;
                if (NativeMethods.SetWindowPos(child, IntPtr.Zero, 0, 0, width, height, flags))
                {
                    syncedCount++;
                }
            }

            syncedCount += SyncNativeWebViewDirectChildren(child);
        }

        return syncedCount;
    }

    private static List<IntPtr> EnumerateNativeDescendants(IntPtr root)
    {
        var descendants = new List<IntPtr>();
        NativeMethods.EnumChildWindows(
            root,
            (windowHandle, _) =>
            {
                descendants.Add(windowHandle);
                return true;
            },
            IntPtr.Zero);
        return descendants;
    }

    private static List<IntPtr> EnumerateDirectNativeChildren(IntPtr parent)
    {
        var children = new List<IntPtr>();
        NativeMethods.EnumChildWindows(
            parent,
            (windowHandle, _) =>
            {
                if (NativeMethods.GetParent(windowHandle) == parent)
                {
                    children.Add(windowHandle);
                }
                return true;
            },
            IntPtr.Zero);
        return children;
    }

    private static bool TryCaptureNativeWebViewPlacement(IntPtr handle, out NativeWindowPlacement placement)
    {
        placement = default;
        var parent = NativeMethods.GetParent(handle);
        if (parent == IntPtr.Zero || !NativeMethods.GetWindowRect(handle, out var rect))
        {
            return false;
        }

        var topLeft = new NativePoint(rect.Left, rect.Top);
        if (!NativeMethods.ScreenToClient(parent, ref topLeft))
        {
            return false;
        }

        var width = SysMath.Max(1, rect.Right - rect.Left);
        var height = SysMath.Max(1, rect.Bottom - rect.Top);
        placement = new NativeWindowPlacement(topLeft.X, topLeft.Y, width, height);
        return true;
    }

    private static int CalculateNativeOffscreenX(IntPtr handle, int width)
    {
        var virtualLeft = NativeMethods.GetSystemMetrics(NativeMethods.SmXVirtualScreen);
        var parent = NativeMethods.GetParent(handle);
        if (parent == IntPtr.Zero || !NativeMethods.GetWindowRect(parent, out var parentRect))
        {
            return virtualLeft - width - NativeOffscreenMargin;
        }

        return virtualLeft - parentRect.Left - width - NativeOffscreenMargin;
    }

    internal string RendererThemeName => GetThemeName();

    internal void PostRendererRevealMessage(object message)
        => PostRendererMessage(message);

    private sealed class ReparentScope : IDisposable
    {
        private readonly ApplicateWebMarkdownDocumentView _owner;
        private IDisposable? _inner;

        public ReparentScope(ApplicateWebMarkdownDocumentView owner, IDisposable inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public void Dispose()
        {
            if (_inner is null)
            {
                return;
            }

            try
            {
                _inner.Dispose();
            }
            finally
            {
                _inner = null;
                _owner._intentionalReparentDepth--;
            }
        }
    }

    private void OnRenderInputChanged()
    {
        if (_isUpdatingInputs)
        {
            return;
        }

        QueueRender();
    }

    private void OnLiveInputChanged()
    {
        if (_isUpdatingInputs)
        {
            return;
        }

        ApplyReadingPreferences();
    }

    internal static ApplicateWebInputUpdateAction DetermineInputUpdateAction(
        bool sourceChanged,
        bool imageSourceResolverChanged,
        bool hasLoadedDocument,
        bool readingPreferencesChanged,
        bool availableContentWidthChanged,
        bool viewerChromeEnabledChanged,
        bool documentScrollEnabledChanged = false,
        bool wheelProxyEnabledChanged = false)
    {
        if (sourceChanged || imageSourceResolverChanged || !hasLoadedDocument)
        {
            return ApplicateWebInputUpdateAction.Render;
        }

        return readingPreferencesChanged
               || availableContentWidthChanged
               || viewerChromeEnabledChanged
               || documentScrollEnabledChanged
               || wheelProxyEnabledChanged
            ? ApplicateWebInputUpdateAction.ApplyLivePreferences
            : ApplicateWebInputUpdateAction.None;
    }

    internal static bool ShouldPrepareDocumentRevealForTesting(
        bool sourceChanged,
        bool hasLoadedDocument,
        MarkdownSource? nextSource,
        MarkdownSource? currentSource = null)
        => ShouldPrepareDocumentReveal(sourceChanged, hasLoadedDocument, nextSource, currentSource);

    private static bool ShouldPrepareDocumentReveal(
        bool sourceChanged,
        bool hasLoadedDocument,
        MarkdownSource? nextSource,
        MarkdownSource? currentSource)
        => sourceChanged
           && hasLoadedDocument
           && nextSource is not null
           // Skip the reveal cover for a same-document content update: a live
           // edit in the split editor changes only the body, not the document,
           // so the cover otherwise flashed a "disappear/reappear" on every
           // edit-render. A real document switch (different path) still covers;
           // reload is covered separately by the airspace compositor.
           && !IsSameDocumentContentUpdate(currentSource, nextSource);

    private static bool IsSameDocumentContentUpdate(MarkdownSource? current, MarkdownSource? next)
        => current is not null
           && next is not null
           && !string.IsNullOrEmpty(current.Path)
           && string.Equals(current.Path, next.Path, StringComparison.OrdinalIgnoreCase);

    private static bool AreEqual(double left, double right)
        => double.IsNaN(left) && double.IsNaN(right) || SysMath.Abs(left - right) <= double.Epsilon;

    private void QueueRender(bool skipFrameWaitUntilRenderReady = false)
    {
        if (_disposed)
        {
            return;
        }

        DocumentRenderInvalidated?.Invoke(this, EventArgs.Empty);
        var renderId = ++_renderSequence;
        _hasLoadedDocument = false;
        _awaitingLayoutReady = false;
        _hasLayoutReady = false;
        _hasMinimapState = false;
        _lastLayoutReadyWasCached = false;
        _activeRevealRenderId = renderId;
        _requiresPostReadyEnhancements = false;
        _postReadyEnhancementsComplete = true;
        _documentRenderedRaised = false;
        _documentRevealReadyRaised = false;
        _documentFirstPaintReceived = false;
        _documentFirstPaintRaised = false;
        _scrollTop = 0;
        _scrollHeight = 0;
        _clientHeight = 0;
        CancelRender();

        // Free cache-fallback entries left by superseded renders: a new render
        // supersedes all prior ones (renderId is monotonic), so their
        // load-cached-document entries -- each pinning a full BodyHtml -- are dead
        // weight; sweep them deterministically here rather than relying on a stale
        // layout-ready arriving to trigger the per-message cleanup.
        if (_pendingRendererCacheFallbackLoads.Count > 0)
        {
            List<long>? supersededFallbacks = null;
            foreach (var pendingKey in _pendingRendererCacheFallbackLoads.Keys)
            {
                if (pendingKey < renderId)
                {
                    (supersededFallbacks ??= new List<long>()).Add(pendingKey);
                }
            }
            if (supersededFallbacks is not null)
            {
                foreach (var staleKey in supersededFallbacks)
                {
                    _pendingRendererCacheFallbackLoads.Remove(staleKey);
                }
            }
        }

        var source = Source;
        ApplicateTrace.ModeToggle(
            $"Web.QueueRender id={renderId} source={source?.Path ?? "(null)"} shell={_shellMode} theme={GetThemeName()}");
        if (_shellMode)
        {
            _renderCancellation = new CancellationTokenSource();
            _ = QueueRenderShellAsync(source, renderId, skipFrameWaitUntilRenderReady, _renderCancellation.Token);
            return;
        }

        if (source is null)
        {
            DeleteCurrentGeneratedDocument();
            _webView.Navigate(new Uri("about:blank"));
            return;
        }

        _renderCancellation = new CancellationTokenSource();
        _ = RenderAsync(source, _renderCancellation.Token);
    }

    private async Task QueueRenderShellAsync(
        MarkdownSource? source,
        long renderId,
        bool skipFrameWaitUntilRenderReady,
        CancellationToken cancellationToken)
    {
        try
        {
            ApplicateTrace.ModeToggle($"Web.RenderShell start id={renderId} source={source?.Path ?? "(null)"}");
            if (!_shellNavigated)
            {
                // PE r2 item A — race-safe shell-init latch. _shellReady MUST be
                // initialized before NavigateToShellAsync (Sonnet MUST-FIX 1: the
                // document-ready IPC at OnWebMessageReceived calls TrySetResult
                // and silently drops if the TCS is null; combined with the
                // _shellDocumentReadyConsumed latch it would hang any subsequent
                // wait on _shellReady.Task). _shellNavigated MUST be set BEFORE
                // the await on NavigateToShellAsync so any parallel caller
                // (pre-warm vs lazy, or rapid back-to-back RequestRenders) sees
                // the in-flight navigation and falls through to wait on the same
                // TCS instead of issuing a duplicate Navigate. On exception we
                // roll back both so the next render attempt can retry.
                _shellReady ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _shellNavigated = true;
                ApplicateTrace.ModeToggle($"Web.RenderShell navigate-shell id={renderId}");
                try
                {
                    await NavigateToShellAsync(cancellationToken).ConfigureAwait(true);
                }
                catch
                {
                    _shellNavigated = false;
                    throw;
                }
            }

            // Wait for shell's first document-ready before posting load-document.
            // Without this gate, PostRendererMessage races with the renderer-shell
            // page load — the renderer's message listener doesn't exist yet.
            if (_shellReady is not null)
            {
                ApplicateTrace.ModeToggle($"Web.RenderShell wait-shell-ready id={renderId}");
                await _shellReady.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
                ApplicateTrace.ModeToggle($"Web.RenderShell shell-ready id={renderId}");
            }

            if (source is null)
            {
                ApplicateTrace.ModeToggle($"Web.RenderShell post-clear id={renderId}");
                PostRendererMessage(new { type = "clear-document" });
                return;
            }

            var readingPreferences = ReadingPreferences;
            var imageSourceResolver = ImageSourceResolver;
            var renderedFromMarkdown = false;
            var body = await _renderedBodyCache
                .GetOrRenderAsync(
                    source,
                    readingPreferences,
                    imageSourceResolver,
                    async ct =>
                    {
                        renderedFromMarkdown = true;
                        ApplicateTrace.ModeToggle($"Web.RenderShell render-body-start id={renderId} source={source.Path}");
                        var renderedBody = await _renderer
                            .RenderBodyAsync(source, readingPreferences, imageSourceResolver, ct)
                            .ConfigureAwait(true);
                        ApplicateTrace.ModeToggle(
                            $"Web.RenderShell render-body-end id={renderId} source={source.Path} htmlLength={renderedBody.BodyHtml.Length} theme={GetThemeName()}");
                        return renderedBody;
                    },
                    cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();

            // The rendered-body cache's outcome ON THE ACTIVATION PATH, on the
            // always-on timed channel. The ModeToggle line below says the same
            // thing, but ApplicateTrace.ModeToggle is [Conditional("DEBUG")] —
            // the compiler removes it from the Release build the perf harness
            // actually measures, which is why a warm tab switch could only be
            // INFERRED from a host-segment separation rather than read directly.
            //
            // Emitted HERE rather than inside ApplicateRenderedBodyCache on
            // purpose: the cache has three callers (startup prime, background
            // prefetch, this activation), and only a call-site marker can say
            // WHICH one a hit belongs to without widening GetOrRenderAsync's
            // signature. The other two already mark their own outcomes
            // (`perf-doc body-prime-*`, `perf-tab-prefetch candidate-*`); this
            // was the one that did not. Together they give
            // ApplicateRenderedBodyCache's capacity a measured hit rate to be
            // sized against instead of a guess.
            TraceDiagMs(
                "perf-body-cache",
                renderedFromMarkdown ? "activation-miss" : "activation-hit",
                $"id={renderId} path={source.Path} htmlLength={body.BodyHtml.Length}");

            if (!renderedFromMarkdown)
            {
                ApplicateTrace.ModeToggle(
                    $"Web.RenderShell render-body-cache-hit id={renderId} source={source.Path} htmlLength={body.BodyHtml.Length} theme={GetThemeName()}");
            }

            ConfigureDocumentRevealGate(
                renderId,
                requiresPostReadyEnhancements: body.HasMermaidBlock || body.HasCodeBlockWithSyntax);
            var theme = GetThemeName();
            var rendererCacheKey = body.RendererCacheKeySuffix is { Length: > 0 } suffix
                ? ApplicateRendererDocumentCacheKeys.Create(theme, source.Path, suffix)
                : null;
            object fullLoadDocumentMessage = new
            {
                type = "load-document",
                html = body.BodyHtml,
                documentName = source.FileName,
                theme,
                hasMermaid = body.HasMermaidBlock,
                hasHljs = body.HasCodeBlockWithSyntax,
                renderId,
                skipFrameWait = skipFrameWaitUntilRenderReady,
                cacheKey = rendererCacheKey
            };
            object rendererMessage = fullLoadDocumentMessage;

            if (rendererCacheKey is not null && _postedRendererDocumentCacheKeys.Contains(rendererCacheKey))
            {
                rendererMessage = new
                {
                    type = "load-cached-document",
                    cacheKey = rendererCacheKey,
                    documentName = source.FileName,
                    theme,
                    hasMermaid = body.HasMermaidBlock,
                    hasHljs = body.HasCodeBlockWithSyntax,
                    renderId,
                    skipFrameWait = skipFrameWaitUntilRenderReady
                };
                _pendingRendererCacheFallbackLoads[renderId] = fullLoadDocumentMessage;
                ApplicateTrace.ModeToggle($"Web.RenderShell post-cached-load id={renderId} source={source.Path} cacheKey={rendererCacheKey}");
            }
            else if (TryCreateProgressiveRenderBody(body, out var initialHtml, out var appendChunks))
            {
                if (rendererCacheKey is not null)
                {
                    // Bound the dedup set: this view is a process-lifetime singleton, so
                    // without a cap the set grows for every distinct (theme, doc,
                    // body-hash) forever. A dropped key only costs one redundant full
                    // re-post (the renderer treats a cache miss as a full load), so
                    // clearing at the cap is safe -- it is an optimization, not state.
                    if (_postedRendererDocumentCacheKeys.Count >= 512)
                    {
                        _postedRendererDocumentCacheKeys.Clear();
                    }

                    _postedRendererDocumentCacheKeys.Add(rendererCacheKey);
                }

                rendererMessage = new
                {
                    type = "load-document",
                    html = initialHtml,
                    documentName = source.FileName,
                    theme,
                    hasMermaid = body.HasMermaidBlock,
                    hasHljs = body.HasCodeBlockWithSyntax,
                    renderId,
                    skipFrameWait = skipFrameWaitUntilRenderReady,
                    cacheKey = (string?)null
                };
                QueueProgressiveAppendAfterReveal(
                    renderId,
                    appendChunks,
                    body.HasMermaidBlock,
                    body.HasCodeBlockWithSyntax,
                    rendererCacheKey,
                    cancellationToken);
                _pendingRendererCacheFallbackLoads.Remove(renderId);
                ApplicateTrace.ModeToggle(
                    $"Web.RenderShell progressive-body-split id={renderId} source={source.Path} initialLength={initialHtml.Length} appendLength={appendChunks.Sum(static chunk => chunk.Length)} appendChunks={appendChunks.Count}");
            }
            else
            {
                if (rendererCacheKey is not null)
                {
                    // Bound the dedup set: this view is a process-lifetime singleton, so
                    // without a cap the set grows for every distinct (theme, doc,
                    // body-hash) forever. A dropped key only costs one redundant full
                    // re-post (the renderer treats a cache miss as a full load), so
                    // clearing at the cap is safe -- it is an optimization, not state.
                    if (_postedRendererDocumentCacheKeys.Count >= 512)
                    {
                        _postedRendererDocumentCacheKeys.Clear();
                    }

                    _postedRendererDocumentCacheKeys.Add(rendererCacheKey);
                }

                _pendingRendererCacheFallbackLoads.Remove(renderId);
            }

            PostRendererMessage(rendererMessage);
            ApplicateTrace.ModeToggle($"Web.RenderShell post-load id={renderId} source={source.Path}");
        }
        catch (OperationCanceledException)
        {
            ApplicateTrace.ModeToggle($"Web.RenderShell canceled id={renderId}");
            // Superseded render; later QueueRender owns state.
        }
        catch
        {
            FallbackRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool TryCreateProgressiveRenderBody(
        ApplicateRenderedBody body,
        out string initialHtml,
        out IReadOnlyList<string> appendChunks)
    {
        initialHtml = string.Empty;
        appendChunks = Array.Empty<string>();

        if (body.BodyHtml.Length < ProgressiveViewerBodyHtmlLengthThreshold
            || body.TopLevelBlockEndOffsets.Count <= ProgressiveViewerInitialTopLevelBlockCount)
        {
            return false;
        }

        var splitOffset = body.TopLevelBlockEndOffsets[ProgressiveViewerInitialTopLevelBlockCount - 1];
        if (splitOffset <= 0
            || splitOffset >= body.BodyHtml.Length
            || body.BodyHtml.Length - splitOffset < ProgressiveViewerMinimumAppendHtmlLength)
        {
            return false;
        }

        initialHtml = body.BodyHtml[..splitOffset];
        appendChunks = CreateProgressiveAppendChunks(body, splitOffset);
        if (appendChunks.Count == 0)
        {
            initialHtml = string.Empty;
            appendChunks = Array.Empty<string>();
            return false;
        }

        return true;
    }

    private static IReadOnlyList<string> CreateProgressiveAppendChunks(ApplicateRenderedBody body, int splitOffset)
    {
        var chunks = new List<string>();
        var previousOffset = splitOffset;
        var offsetIndex = ProgressiveViewerInitialTopLevelBlockCount;
        while (previousOffset < body.BodyHtml.Length)
        {
            var chunkEnd = body.BodyHtml.Length;
            while (offsetIndex < body.TopLevelBlockEndOffsets.Count)
            {
                var candidate = body.TopLevelBlockEndOffsets[offsetIndex++];
                if (candidate <= previousOffset)
                {
                    continue;
                }

                chunkEnd = candidate;
                if (chunkEnd - previousOffset >= ProgressiveAppendChunkTargetHtmlLength)
                {
                    break;
                }
            }

            if (chunkEnd <= previousOffset)
            {
                chunkEnd = body.BodyHtml.Length;
            }

            chunks.Add(body.BodyHtml[previousOffset..chunkEnd]);
            previousOffset = chunkEnd;
        }

        return chunks;
    }

    private void QueueProgressiveAppendAfterReveal(
        long renderId,
        IReadOnlyList<string> appendChunks,
        bool hasMermaidBlock,
        bool hasCodeBlockWithSyntax,
        string? rendererCacheKey,
        CancellationToken cancellationToken)
    {
        _progressiveAppendPending = true;

        void OnProgressiveDocumentRevealReady(object? sender, EventArgs e)
        {
            DocumentRevealReady -= OnProgressiveDocumentRevealReady;
            if (_activeRevealRenderId != renderId)
            {
                return;
            }

            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => _ = PostProgressiveAppendChunksAsync(
                    renderId,
                    appendChunks,
                    hasMermaidBlock,
                    hasCodeBlockWithSyntax,
                    rendererCacheKey,
                    cancellationToken),
                Avalonia.Threading.DispatcherPriority.Background);
        }

        DocumentRevealReady += OnProgressiveDocumentRevealReady;
    }

    private async Task PostProgressiveAppendChunksAsync(
        long renderId,
        IReadOnlyList<string> appendChunks,
        bool hasMermaidBlock,
        bool hasCodeBlockWithSyntax,
        string? rendererCacheKey,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var index = 0; index < appendChunks.Count; index++)
            {
                if (_disposed || _activeRevealRenderId != renderId)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var isFinal = index == appendChunks.Count - 1;
                PostRendererMessage(new
                {
                    type = "append-document",
                    html = appendChunks[index],
                    renderId,
                    hasMermaid = hasMermaidBlock,
                    hasHljs = hasCodeBlockWithSyntax,
                    isFinal,
                    cacheKey = isFinal ? rendererCacheKey : null
                });
                ApplicateTrace.ModeToggle(
                    $"Web.RenderShell progressive-append-post id={renderId} chunk={index + 1}/{appendChunks.Count} length={appendChunks[index].Length} final={isFinal}");

                if (!isFinal)
                {
                    await Task.Delay(ProgressiveAppendChunkDelay, cancellationToken).ConfigureAwait(true);
                    continue;
                }

                CompleteProgressiveAppend(renderId);
            }
        }
        catch (OperationCanceledException)
        {
            if (_activeRevealRenderId == renderId)
            {
                _progressiveAppendPending = false;
            }

            ApplicateTrace.ModeToggle($"Web.RenderShell progressive-append-canceled id={renderId}");
        }
    }

    private void CompleteProgressiveAppend(long renderId)
    {
        if (_activeRevealRenderId != renderId || !_progressiveAppendPending)
        {
            return;
        }

        _progressiveAppendPending = false;
        ApplicateTrace.ModeToggle($"Web.RenderShell progressive-append-complete id={renderId}");
        ProgressiveAppendCompleted?.Invoke(this, EventArgs.Empty);
    }

    private async Task NavigateToShellAsync(CancellationToken cancellationToken)
    {
        if (_shellAssetFactory is null)
        {
            throw new InvalidOperationException("Shell mode requires IApplicateShellAssetBundleFactory.");
        }

        var bundle = await _shellAssetFactory.GetAsync(cancellationToken).ConfigureAwait(true);
        var html = ApplicateHtmlDocumentTemplate.BuildShell(
            ReadingPreferences,
            bundle.Base,
            bundle.Mermaid,
            bundle.Highlight);
        // PE r2 item F: capture the theme name inlined into the shell HTML so
        // the user-document document-ready branch in OnWebMessageReceived can
        // suppress redundant SendTheme() when the renderer's first message
        // arrives with the same theme already applied.
        var shellTheme = GetThemeName();
        _inlinedTheme = shellTheme;
        html = ApplyInitialTheme(html, shellTheme);

        var folder = GetGeneratedDocumentFolder();
        Directory.CreateDirectory(folder);
        var shellPath = Path.Combine(folder, $"renderer-shell-{_shellDocumentId}.html");
        await File.WriteAllTextAsync(shellPath, html, Encoding.UTF8, cancellationToken).ConfigureAwait(true);

        _currentGeneratedDocumentPath = shellPath;
        _isLoadingGeneratedDocument = true;
        _webView.Navigate(new Uri(shellPath));
    }

    /// <summary>
    /// Pre-warm the renderer shell so the first user <c>RequestRender</c> does
    /// not pay the ~502 ms <c>navigate-shell → shell-ready</c> gap on the
    /// user-visible critical path. Idempotent: re-entrant calls after the
    /// shell has already navigated return immediately. No-op when shell mode
    /// is disabled (the legacy per-document <c>Navigate</c> path has no shell
    /// to pre-warm).
    ///
    /// <para><b>TCS init order is load-bearing</b> (PE r2 item A, Sonnet
    /// MUST-FIX 1). <c>_shellReady</c> MUST be created BEFORE
    /// <see cref="NavigateToShellAsync"/> runs. Otherwise the shell's
    /// <c>document-ready</c> IPC fires at <c>OnWebMessageReceived</c> while
    /// <c>_shellReady</c> is still <c>null</c>, <c>_shellReady?.TrySetResult</c>
    /// is silently dropped, AND <c>_shellDocumentReadyConsumed = true</c>
    /// prevents the gate from re-firing — the user's later
    /// <see cref="QueueRenderShellAsync"/> awaits <c>_shellReady.Task</c>
    /// forever → startup hang.</para>
    /// </summary>
    /// <param name="cancellationToken">Cancellation for the pre-warm I/O.
    /// Cancelling does NOT throw past the caller's await; on failure or
    /// cancellation the lazy <see cref="QueueRenderShellAsync"/> path
    /// regains ownership at the next user render.</param>
    internal async Task EnsureShellReadyAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        // Idempotency guard. When navigation is already in flight, converge on
        // the same shell-ready TCS instead of treating "Navigate() was issued"
        // as "document-ready IPC has arrived".
        if (_shellNavigated)
        {
            if (_shellReady is not null)
            {
                await _shellReady.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
            }

            return;
        }

        // Legacy mode has no shell to pre-warm; the path silently no-ops so
        // the host can call EnsureShellReadyAsync unconditionally at app boot
        // without needing to inspect shell-mode state itself.
        if (!_shellMode || _shellAssetFactory is null)
        {
            return;
        }

        try
        {
            // Step 1 (TCS init): MUST happen before NavigateToShellAsync.
            // See XML doc above for the silent-drop hang this prevents.
            _shellReady ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Step 2 (idempotency latch — race-safe ordering): set BEFORE
            // the await so any parallel lazy QueueRenderShellAsync (driven
            // by the user's first RequestRender that fires while pre-warm
            // is still awaiting bundle.GetAsync inside NavigateToShellAsync)
            // sees the in-flight navigation and falls through to wait on
            // the same _shellReady TCS instead of issuing a duplicate
            // Navigate. The roll-back in the catch block restores the
            // false latch so the lazy path can retry.
            _shellNavigated = true;

            try
            {
                // Step 3 (navigate): drives the asset-bundle load, HTML write,
                // and _webView.Navigate(shellPath). The Navigate must run on
                // the Avalonia UI thread; callers are responsible for posting
                // the pre-warm entry through Dispatcher.UIThread when needed.
                await NavigateToShellAsync(cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                _shellNavigated = false;
                throw;
            }

            // Step 4 (await IPC): the shell page must finish parsing and post
            // document-ready before the user's first load-document IPC can be
            // processed. Wait on the same TCS the lazy QueueRenderShellAsync
            // path waits on, so by the time this method returns the user
            // critical path is unblocked end-to-end (PE r2 §5 acceptance gate:
            // shell-prewarm-ready must mean fully-ready, not just navigated).
            if (_shellReady is not null)
            {
                await _shellReady.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // Pre-warm cancelled (window closed, dispose race). Leave
            // _shellNavigated == false so the lazy path takes over on the
            // next user render; QueueRenderShellAsync will retry the shell
            // navigation. _shellReady's TCS remains pending so a cancelled
            // pre-warm does not poison later lazy render attempts.
            throw;
        }
        catch
        {
            // Asset-bundle load failed, file write failed, or Navigate
            // threw. Leave _shellNavigated == false so the lazy path retries
            // at the next user render. The lazy path's catch routes through
            // FallbackRequested if its own attempt also fails.
            throw;
        }
    }

    private async Task RenderAsync(MarkdownSource source, CancellationToken cancellationToken)
    {
        try
        {
            var document = await _renderer
                .RenderAsync(source, ReadingPreferences, ImageSourceResolver, cancellationToken)
                .ConfigureAwait(true);

            string? generatedDocumentPath = null;
            try
            {
                // PE r2 item F: capture the theme inlined into the user-doc
                // HTML so the document-ready branch can suppress redundant
                // SendTheme() when the renderer's message arrives with the
                // matching theme. Always overwrites the prior shell-theme
                // value so the suppression compares against what's actually
                // sitting in the user-visible document.
                var docTheme = GetThemeName();
                _inlinedTheme = docTheme;
                var html = ApplyInitialTheme(document.Html, docTheme);
                generatedDocumentPath = await WriteGeneratedDocumentAsync(html, cancellationToken)
                    .ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();

                var previousGeneratedDocumentPath = _currentGeneratedDocumentPath;
                _currentGeneratedDocumentPath = generatedDocumentPath;
                generatedDocumentPath = null;
                DeleteGeneratedDocument(previousGeneratedDocumentPath);

                _isLoadingGeneratedDocument = true;
                _webView.Navigate(new Uri(_currentGeneratedDocumentPath));
            }
            finally
            {
                DeleteGeneratedDocument(generatedDocumentPath);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded render. The next source/preference change owns the state.
        }
        catch
        {
            _isLoadingGeneratedDocument = false;
            FallbackRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CancelRender()
    {
        _renderCancellation?.Cancel();
        _renderCancellation?.Dispose();
        _renderCancellation = null;
    }

    // Raised SYNCHRONOUSLY from inside Avalonia's WebViewAdapter.CreateFactory.
    // The moment this handler returns, the options are frozen and control
    // passes into the opaque region that ends either in an adapter or in
    // nothing at all — so this method must never throw. It is an event handler
    // on the startup path; an exception raised from here would turn a
    // sometimes-working launch into an always-failing one.
    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        TraceDiagMs("startup-webview", "environment-requested");
        e.EnableDevTools = false;
        if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
        {
            var decision = WebViewUserDataFolderDecision.Value;
            TraceDiagMs(
                "startup-webview",
                "webview-user-data-folder",
                decision.Detail.Length > 0
                    ? $"outcome={decision.Outcome} {decision.Detail}"
                    : $"outcome={decision.Outcome}");
            windows.UserDataFolder = decision.Folder;

            // Routes controller creation through ICoreWebView2Environment10
            // .CreateCoreWebView2ControllerOptions rather than the plain
            // CreateCoreWebView2Controller entry point. Keep it set: a probe
            // that omits it exercises a different COM path than the app does.
            windows.IsInPrivateModeEnabled = true;
        }

        // The missing pair for "environment-requested", and the reason this
        // change needs no timer. Logging on ENTERING the wait rather than on
        // failing to leave it moves the decision out of the process: "started,
        // never completed" becomes a question a human can answer afterwards
        // from the log with unlimited time, instead of one the program has to
        // answer from inside with a bounded budget it cannot justify.
        //
        // Pairs with "adapter-created" (OnAdapterCreated). Pair by COUNT, not
        // by adjacency — this handler legitimately fires more than once per
        // launch: once per host (the process runs two), again on reparent, and
        // again with WebView1 args if the WebView2 runtime is not found. The
        // kind= field names which of those a given marker is.
        TraceDiagMs("startup-webview", "adapter-wait-entered", $"kind={e.GetType().Name}");
    }

    // The arrival half of the pair. Avalonia consumes the adapter task inside
    // NativeWebView.OnAttached (an async void that awaits CreateFactory), so
    // our code cannot observe that task — but NativeWebView.AdapterCreated is
    // a public event raised once the adapter exists and is wired, which is the
    // same state transition observed from the supported seam. No fork needed.
    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
        => TraceDiagMs("startup-webview", "adapter-created");

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        var request = e.Request?.ToString();
        var allowed = _isLoadingGeneratedDocument
            ? ApplicateWebResourcePolicy.IsAllowedInitialDocumentNavigation(request, GetGeneratedDocumentFolder())
            : ApplicateWebResourcePolicy.IsAllowedNavigation(request);

        if (!allowed)
        {
            e.Cancel = true;
            return;
        }

        CompleteAllPendingFullRenderRequests(new ApplicateFullRenderResult(
            ApplicateFullRenderStatus.RendererFailed,
            Reason: "renderer navigation started"));
        CompleteAllPendingRenderedHtmlCaptures(new ApplicateRenderedHtmlCaptureResult(
            ExportStatus.CaptureFailed,
            FailureId: "HTMLX-DOCUMENT-CHANGED",
            Reason: "HTMLX-DOCUMENT-CHANGED"));
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        _isLoadingGeneratedDocument = false;
        // Ready the native-UI (context menu / print dialog) theme once WebView2
        // has navigated — the CoreWebView2 pointer is available by now.
        TryApplyNativeUiColorScheme();

        // Bug #7: a shell navigation that FAILS at the navigation level
        // (IsSuccess=false — the shell HTML never loads: disk/lock error, a
        // corrupt WebView2 profile, or a resource-policy cancel) throws no
        // exception, fires no ProcessFailed, and never posts document-ready, so
        // _shellReady stays pending forever and every shell-ready awaiter hangs
        // on a permanently blank surface (runtime-reproduced 2026-07-18).
        //
        // The 2026-05-19 removal of a *blanket* IsSuccess=false failure branch
        // was correct: in the LEGACY per-document Navigate path, rapid tab
        // switches supersede the in-flight navigate and surface IsSuccess=false
        // en masse (false failure-view fires). The narrow branch below cannot
        // re-introduce that regression because it fires ONLY while _shellReady is
        // still pending. In shell mode the shell navigates exactly once (guarded
        // by _shellNavigated) and is never superseded — documents load via the
        // load-document IPC, not Navigate — so within the pending window the only
        // navigation that can report failure IS the shell. In legacy mode
        // _shellReady is never created (null gate → no fire), and once the shell
        // posts document-ready the latch is completed (completed gate → no fire),
        // so superseded per-document navigations never trip it. The pending-latch
        // state, not WebErrorStatus, is the reliable superseded-navigate
        // discriminator (a genuine miss reports WebErrorStatus.Unknown, which no
        // status allow-list separates cleanly from a cancel).
        //
        // Mirror H7 (OnCoreProcessFailed): fault the latch so the awaiters unblock,
        // and raise FallbackRequested so the failure view owns recovery (replacing
        // the blank surface). Both sites route through TryInvalidateShellReady,
        // which DROPS the latch after completing it, so the recovery render's
        // "wait for first document-ready" gate re-arms and genuinely waits instead
        // of clearing instantly against a dead shell's completed latch.
        var shellReady = _shellReady;
        if (shellReady is not null
            && ShouldFaultShellReadyOnNavigationFailure(e.IsSuccess, shellReadyPending: !shellReady.Task.IsCompleted))
        {
            TryFaultPendingShellReady();
        }
    }

    // Single owner for failures before the shell's first
    // document-ready. A completed or absent latch means the message is stale or
    // irrelevant, so it must not request fallback after the shell is alive.
    private bool TryFaultPendingShellReady()
    {
        if (!TryInvalidateShellReady())
        {
            return false;
        }

        FallbackRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // Single owner for "the shell that is currently navigated is dead": unblock
    // every awaiter with false, then DROP the latch so the next shell navigation
    // re-arms a fresh one through the ??= creations in QueueRenderShellAsync /
    // EnsureShellReadyAsync.
    //
    // Dropping is the load-bearing part. The latch describes ONE shell page, so
    // a recovery render that inherits the completed latch clears its "wait for
    // the shell's first document-ready" gate INSTANTLY and posts load-document
    // into a page that is still navigating. The document is then lost with no
    // FallbackRequested to surface it (the latch is no longer pending, so the
    // nav-fail branch cannot re-fault) and the retry has already dismissed the
    // failure view -- a blank surface with no retry affordance left.
    // Runtime-reproduced 2026-07-21: the recovery render's gate released in 1 ms
    // against a 1631 ms healthy baseline, and the viewer stayed empty.
    //
    // Ordering is load-bearing: TrySetResult BEFORE the null-out, so an awaiter
    // that already captured the old TCS still observes completion rather than
    // hanging on an orphaned latch. Callers that must also surface the failure
    // raise FallbackRequested themselves -- this method owns latch state only.
    //
    // _shellDocumentReadyConsumed is deliberately NOT reset here. Resetting the
    // latch is only safe while that flag is false, and in every fault path THIS
    // method owns it is: the navigation failed (the page never loaded), the
    // process crashed before ready (it cannot post), or renderer.ts posted
    // shell-init-failed, which its DOMContentLoaded handler only does while
    // shellReadyPosted is false and whose synchronous body cannot be interleaved
    // with an async error handler. So the fresh shell's first document-ready
    // still resolves the new latch.
    //
    // The post-READY crash path is the one exception and does NOT come through
    // here (the completed-latch guard below returns false for it). It owns its
    // own flag reset in InvalidateShellForDeadPage -- see the hang described
    // there.
    private bool TryInvalidateShellReady()
    {
        var shellReady = _shellReady;
        if (shellReady is null || shellReady.Task.IsCompleted)
        {
            return false;
        }

        _shellNavigated = false;
        if (!shellReady.TrySetResult(false))
        {
            return false;
        }

        _shellReady = null;
        return true;
    }

    // Single owner for "the shell page this view is bound to is DEAD". This is a
    // different operation from TryInvalidateShellReady, which owns "fault a latch
    // that is still PENDING" and by design no-ops once the latch has completed.
    // A crash AFTER the shell went ready is exactly the mirror case: nothing is
    // pending, yet _shellNavigated / _shellReady / _hasLoadedDocument all still
    // describe the page that just died. QueueRenderShellAsync then skips the
    // re-navigation (the _shellNavigated guard), clears its "wait for the shell's
    // first document-ready" gate instantly against the dead page's completed
    // latch, and posts load-document into a corpse.
    //
    // Runtime-reproduced 2026-07-21 by killing the viewer's msedgewebview2
    // renderer child after ready (ProcessFailed kind=RenderProcessExited): the
    // next render logged "Web.RenderShell start" -> "wait-shell-ready" ->
    // "shell-ready" in the SAME millisecond with NO "navigate-shell" in between,
    // the renderer answered nothing (no mm-doc-loaded, no document-first-paint),
    // and the document-switch reveal cover gave up 8 s later on its idle
    // fallback. Healthy baselines that same run: 2451 ms and 7849 ms of genuine
    // navigate-and-wait.
    //
    // _shellDocumentReadyConsumed MUST be reset here, unlike in
    // TryInvalidateShellReady. It is TRUE by definition after a post-ready crash
    // (the dead shell posted and consumed its document-ready). Left set, the
    // fresh shell's first document-ready falls through the
    // "!_shellDocumentReadyConsumed" branch in OnWebMessageReceived, so it never
    // calls _shellReady.TrySetResult(true) and instead mis-files the empty shell
    // page as a user document -- turning "posts into a dead view" into "hangs on
    // wait-shell-ready forever". Verified by mutation: dropping this one line
    // reproduces exactly that hang.
    private void InvalidateShellForDeadPage()
    {
        // Pending-latch case: complete-then-drop so awaiters unblock rather than
        // hang on an orphan. No-ops when the latch already completed.
        TryInvalidateShellReady();

        // Post-ready case: the state above is untouched by that call, so clear it
        // unconditionally. The next render re-navigates and genuinely waits.
        _shellNavigated = false;
        _shellReady = null;
        _shellDocumentReadyConsumed = false;
        _hasLoadedDocument = false;
    }

    // Decision seam for InvalidateShellForDeadPage (unit-tested via
    // ShouldInvalidateShellForProcessFailureForTesting). Only the two kinds that
    // actually kill the main frame invalidate the shell state; per the WebView2
    // contract the rest either recover automatically or never touched the main
    // document, so resetting on them would force a needless full re-navigation of
    // a perfectly live shell.
    //
    //   BrowserProcessExited    - "The WebView automatically moves to the Closed
    //                             state. The app has to recreate a new WebView."
    //                             Re-navigating cannot succeed, but the state is
    //                             still stale, and the attempt fails loudly
    //                             through QueueRenderShellAsync's catch ->
    //                             FallbackRequested rather than silently posting
    //                             into a corpse.
    //   RenderProcessExited     - "A new render process is created automatically
    //                             and navigated to an error page. You can use the
    //                             Reload method to try to recover." The
    //                             CoreWebView2 stays valid, so a fresh shell
    //                             navigation is a supported recovery. This is the
    //                             kind the 2026-07-21 repro produced.
    //   RenderProcessUnresponsive - not an exit at all; raised every few seconds
    //                             while a script runs long or the machine is
    //                             busy. The page is alive.
    //   FrameRenderProcessExited  - subframe only; "does not affect the top-level
    //                             document".
    //   Gpu/Utility/SandboxHelper/PpapiPlugin/PpapiBroker - documented
    //                             auto-recovering; "your application does not
    //                             need to handle recovery".
    //   UnknownProcessExited    - unspecified kind; left alone so an unknown
    //                             failure cannot tear down a healthy shell.
    //
    // Source: CoreWebView2ProcessFailedKind reference,
    // learn.microsoft.com/dotnet/api/microsoft.web.webview2.core.corewebview2processfailedkind
    // (webview2-dotnet-1.0.4022.49), read 2026-07-21.
    private static bool ShouldInvalidateShellForProcessFailure(
        Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind kind)
        => kind is Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.BrowserProcessExited
                or Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessExited;

    // Test seam. The test project deliberately cannot reference the WebView2 SDK
    // (the Desktop csproj pins it PrivateAssets="all" to keep the metapackage's
    // WPF/WinForms flavor DLLs out of consumers), so the kind crosses the
    // boundary as its enum NAME -- the same string-based idiom the existing
    // WebView2 contract tests in this suite already use. Pairs with
    // IsKnownProcessFailureKindForTesting so a misspelled name in a test cannot
    // silently pass as "not fatal".
    internal static bool ShouldInvalidateShellForProcessFailureForTesting(string kindName)
        => Enum.TryParse<Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind>(
               kindName,
               out var kind)
           && ShouldInvalidateShellForProcessFailure(kind);

    internal static bool IsKnownProcessFailureKindForTesting(string kindName)
        => Enum.TryParse<Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind>(kindName, out _);

    // Bug #7 decision seam (unit-tested via ShouldFaultShellReadyOnNavigationFailureForTesting):
    // fault the shell-ready latch on a navigation that FAILED (IsSuccess=false)
    // only while the latch is still pending. The pending state is the
    // superseded-navigate discriminator — the shell navigates once and is never
    // superseded, so a failure during the pending window is a genuine dead shell;
    // a completed or absent latch (legacy mode, or after document-ready posted)
    // never faults. See OnNavigationCompleted for the full rationale.
    private static bool ShouldFaultShellReadyOnNavigationFailure(bool navigationSucceeded, bool shellReadyPending)
        => !navigationSucceeded && shellReadyPending;

    internal static bool ShouldFaultShellReadyOnNavigationFailureForTesting(bool navigationSucceeded, bool shellReadyPending)
        => ShouldFaultShellReadyOnNavigationFailure(navigationSucceeded, shellReadyPending);

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        // The browser context menu "Open link in new window" raises this
        // event with the requested URL. Route it through the same logic as
        // a left-click on a link in renderer.js: local markdown files open
        // as new tabs, external URLs launch via the system default browser.
        var requestUri = e.Request?.ToString();
        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return;
        }
        _ = HandleNewWindowAsync(requestUri);
    }

    private async System.Threading.Tasks.Task HandleNewWindowAsync(string href)
    {
        if (TryResolveLocalLink(href, out var localTarget))
        {
            await HandleLocalLinkAsync(localTarget).ConfigureAwait(true);
            return;
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            return;
        }

        var launcher = TopLevel.GetTopLevel(this)?.Launcher;
        if (launcher is not null)
        {
            await launcher.LaunchUriAsync(uri).ConfigureAwait(true);
        }
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
        => HandleWebMessageBody(e.Body);

    // Internal seam for IpcContractTests. WebMessageReceivedEventArgs is a
    // WebView2 type headless tests cannot synthesize, so the raw body-string
    // dispatch is factored here and can be fed a synthesized renderer->host JSON
    // fixture directly. Production behavior is unchanged: OnWebMessageReceived
    // forwards e.Body verbatim.
    internal void HandleWebMessageBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            // A valid-JSON-but-non-object payload ([], null, "x", 0) parses fine,
            // but TryGetProperty below throws InvalidOperationException on a
            // non-object root (the narrow JsonException catch would not catch it).
            // A renderer message is always an object; anything else is malformed.
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!document.RootElement.TryGetProperty("type", out var typeProperty))
            {
                return;
            }

            var type = SafeGetString(typeProperty);
            if (type == "document-first-paint")
            {
                HandleDocumentFirstPaintMessage(document.RootElement);
                return;
            }

            if (type == "shell-init-failed")
            {
                TryFaultPendingShellReady();
                return;
            }

            if (type == "full-render-complete")
            {
                HandleFullRenderCompleteMessage(document.RootElement);
                return;
            }

            if (type == "full-render-failed")
            {
                HandleFullRenderFailedMessage(document.RootElement);
                return;
            }

            if (type == "rendered-html-captured")
            {
                HandleRenderedHtmlCapturedMessage(document.RootElement);
                return;
            }

            if (type == "rendered-html-failed")
            {
                HandleRenderedHtmlFailedMessage(document.RootElement);
                return;
            }

            if (type == "document-ready")
            {
                if (_shellMode && !_shellDocumentReadyConsumed)
                {
                    // First document-ready in shell mode = empty shell page loaded.
                    // Not a user document yet — do NOT fire DocumentRendered.
                    // SendReadingPreferences below triggers the renderer's
                    // applyReadingPreferences path; the actual user-document
                    // document-ready arrives later via load-document's
                    // scheduleLayoutReady wrapper.
                    _shellDocumentReadyConsumed = true;
                    _shellReady?.TrySetResult(true);
                    SendTheme();
                    SendMinimapPolicy();
                    SendReadingPreferences();
                    return;
                }
                _hasLoadedDocument = true;
                BeginAwaitingLayoutReady();
                // PE r2 item F: skip SendTheme() when the theme already
                // inlined into the document HTML via ApplyInitialTheme
                // matches the current GetThemeName(). The renderer's HTML
                // already carries data-theme=<inlined>, so a SendTheme()
                // here would be a no-op IPC round-trip costing ~10-30 ms on
                // the post-load critical path. _inlinedTheme is null only
                // on cold paths where ApplyInitialTheme never ran (e.g.
                // legacy non-shell mode racing this handler); in that case
                // fall through to SendTheme() as the safe baseline.
                // Shell-empty document-ready (line above, _shellMode &&
                // !_shellDocumentReadyConsumed branch) is OUT OF SCOPE per
                // PE r2 §6 - the shell pre-warm pays no user-visible cost.
                // Theme changes after document load still propagate via
                // OnThemeChanged -> SendTheme(), which is independent of
                // this guard.
                var currentTheme = GetThemeName();
                if (_inlinedTheme is not null
                    && string.Equals(_inlinedTheme, currentTheme, StringComparison.Ordinal))
                {
                    ApplicateTrace.Diag("perf-msg", "send-theme suppressed=true",
                        $"inlined={_inlinedTheme} current={currentTheme}");
                }
                else
                {
                    ApplicateTrace.Diag("perf-msg", "send-theme suppressed=false",
                        $"inlined={_inlinedTheme ?? "(null)"} current={currentTheme}");
                    SendTheme();
                }
                SendMinimapPolicy();
                SendReadingPreferences();
                return;
            }

            if (IsLayoutReadyMessage(document.RootElement))
            {
                // Drop a stale in-flight layout-ready: a superseded render can still
                // deliver a queued layout-ready whose renderId no longer matches the
                // active reveal gate; promoting it would fire DocumentRendered/reveal
                // for the WRONG document with the old doc's scroll. Mirrors the
                // renderId gate the post-ready-enhancements + cache-miss handlers
                // already apply. An absent/null renderId skips the gate (backward-
                // compatible with an un-stamped message).
                if (document.RootElement.TryGetProperty("renderId", out var layoutReadyRenderIdProperty)
                    && layoutReadyRenderIdProperty.ValueKind == JsonValueKind.Number
                    && layoutReadyRenderIdProperty.TryGetInt64(out var layoutReadyRenderId)
                    && layoutReadyRenderId != _activeRevealRenderId)
                {
                    TraceDiagMs("diag-gate", "layout-ready-dropped-stale",
                        $"msgRenderId={layoutReadyRenderId} active={_activeRevealRenderId}");
                    return;
                }

                TraceDiagMs("diag-gate", "ipc-layout-ready",
                    $"awaiting={_awaitingLayoutReady} hasLoaded={_hasLoadedDocument} hasLayoutBefore={_hasLayoutReady} cached={ReadBoolean(document.RootElement, "cached")}");
                if (!_hasLoadedDocument && _activeRevealRenderId > 0)
                {
                    _hasLoadedDocument = true;
                    BeginAwaitingLayoutReady();
                    TraceDiagMs(
                        "diag-gate",
                        "layout-ready-promoted-loaded",
                        $"renderId={_activeRevealRenderId}");
                }

                _lastLayoutReadyWasCached = ReadBoolean(document.RootElement, "cached");
                HandleScrollMessage(document.RootElement);
                _hasLayoutReady = true;
                CompleteLayoutReady();
                return;
            }

            if (IsPostReadyEnhancementsCompleteMessage(document.RootElement))
            {
                HandlePostReadyEnhancementsComplete(document.RootElement);
                return;
            }

            if (type == "scroll")
            {
                HandleScrollMessage(document.RootElement);
                return;
            }

            if (type == "debug-log")
            {
                if (document.RootElement.TryGetProperty("text", out var textProp))
                {
                    var text = SafeGetString(textProp);
                    if (text is null)
                    {
                        return;
                    }
                    System.Console.Error.WriteLine($"[renderer-debug] {text}");
                }
                return;
            }

            if (type == "theme-applied")
            {
                HandleThemeAppliedMessage(document.RootElement);
                return;
            }

            if (type == "perf-mark")
            {
                // Round-2 perf-engineer plan item C, [renderer-perf] group.
                // The renderer signals a milestone; the host stamps elapsed-ms
                // against its own process-anchored Stopwatch (avoids clock-skew
                // between renderer performance.now() and host wall clock) and
                // forwards as `[renderer-perf] <name> ms=<elapsed>`.
                if (document.RootElement.TryGetProperty("name", out var nameProp))
                {
                    var name = SafeGetString(nameProp);
                    if (!string.IsNullOrEmpty(name))
                    {
                        string extras = string.Empty;
                        if (document.RootElement.TryGetProperty("detail", out var detailProp)
                            && detailProp.ValueKind == JsonValueKind.String)
                        {
                            var detailText = detailProp.GetString();
                            if (!string.IsNullOrEmpty(detailText))
                            {
                                extras = $"detail={detailText}";
                            }
                        }
                        TraceDiagMs("renderer-perf", name, extras);
                    }
                }
                return;
            }

            if (type == "document-cache-miss")
            {
                HandleDocumentCacheMissMessage(document.RootElement);
                return;
            }

            if (type == "minimap-state")
            {
                HandleMinimapStateMessage(document.RootElement);
                return;
            }

            if (type == "width-drag")
            {
                HandleWidthDragMessage(document.RootElement);
                return;
            }

            if (type == "wheel")
            {
                HandleWheelMessage(document.RootElement);
                return;
            }

            if (IsViewerInteractionMessage(document.RootElement))
            {
                ViewerInteractionRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (type == "csp-violation")
            {
                var blocked = document.RootElement.TryGetProperty("blockedURI", out var b) ? SafeGetString(b) ?? "" : "";
                var directive = document.RootElement.TryGetProperty("violatedDirective", out var d) ? SafeGetString(d) ?? "" : "";
                var sourceFile = document.RootElement.TryGetProperty("sourceFile", out var s) ? SafeGetString(s) ?? "" : "";
                var line = document.RootElement.TryGetProperty("lineNumber", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var lineVal) ? lineVal : 0;
                Console.Error.WriteLine($"[CSP] {directive} blocked {blocked} at {sourceFile}:{line}");
                return;
            }

            if (type == "link-clicked")
            {
                _ = HandleLinkClickedAsync(document.RootElement);
                return;
            }

            if (type == "task-toggle")
            {
                if (document.RootElement.TryGetProperty("line", out var taskLineProp) && taskLineProp.ValueKind == JsonValueKind.Number && taskLineProp.TryGetInt32(out var taskLine)
                    && document.RootElement.TryGetProperty("checked", out var taskCheckedProp) && taskCheckedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    var taskKey = document.RootElement.TryGetProperty("key", out var taskKeyProp)
                        && taskKeyProp.ValueKind == System.Text.Json.JsonValueKind.String
                        ? taskKeyProp.GetString()
                        : null;
                    // Currency gate (cross-document write guard, precedes every VM
                    // write gate): a delayed checkbox message can carry a line/key
                    // pair that collides with the document this host now reveals.
                    // A numeric renderId from an older reveal is therefore dropped;
                    // null/absent preserves compatibility with unstamped renderers.
                    if (document.RootElement.TryGetProperty("renderId", out var taskRenderIdProperty)
                        && taskRenderIdProperty.ValueKind == JsonValueKind.Number
                        && taskRenderIdProperty.TryGetInt64(out var taskRenderId)
                        && taskRenderId != _activeRevealRenderId)
                    {
                        return;
                    }

                    TaskToggleRequested?.Invoke(this, new ApplicateWebTaskToggleEventArgs(taskLine, taskCheckedProp.GetBoolean(), taskKey));
                }

                return;
            }

            if (type == "table-cell-edit")
            {
                if (document.RootElement.TryGetProperty("line", out var cellLineProperty)
                    && cellLineProperty.ValueKind == JsonValueKind.Number
                    && cellLineProperty.TryGetInt32(out var cellLine)
                    && document.RootElement.TryGetProperty("cellIndex", out var cellIndexProperty)
                    && cellIndexProperty.ValueKind == JsonValueKind.Number
                    && cellIndexProperty.TryGetInt32(out var cellIndex)
                    && document.RootElement.TryGetProperty("text", out var cellTextProperty)
                    && cellTextProperty.ValueKind == JsonValueKind.String
                    && document.RootElement.TryGetProperty("key", out var cellKeyProperty)
                    && cellKeyProperty.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                {
                    // Currency gate (cross-document write guard, precedes every VM
                    // write gate): the renderer stamps the render generation it
                    // currently holds. If this host has since revealed a different
                    // document (a newer reveal render id), a delayed edit's
                    // (line, index, key) can collide with an unrelated cell in the
                    // now-active document, so drop it before the write path. A
                    // null/absent renderId carries no currency information; the
                    // disk/key/round-trip gates downstream still apply.
                    if (document.RootElement.TryGetProperty("renderId", out var cellRenderIdProperty)
                        && cellRenderIdProperty.ValueKind == JsonValueKind.Number
                        && cellRenderIdProperty.TryGetInt64(out var cellRenderId)
                        && cellRenderId != _activeRevealRenderId)
                    {
                        return;
                    }

                    // The renderer declares which surface it edited: a rich cell
                    // hands back markdown ("raw"), a plain cell literal text. The
                    // flag only selects the write-back escaping/validation policy —
                    // both policies are independently fail-closed, so a wrong or
                    // absent flag can never corrupt the document.
                    var cellRaw = document.RootElement.TryGetProperty("raw", out var cellRawProperty)
                        && cellRawProperty.ValueKind == JsonValueKind.True;

                    TableCellEditRequested?.Invoke(
                        this,
                        new ApplicateWebTableCellEditEventArgs(
                            cellLine,
                            cellIndex,
                            cellTextProperty.GetString() ?? string.Empty,
                            cellKeyProperty.ValueKind == JsonValueKind.String ? cellKeyProperty.GetString() : null,
                            cellRaw));
                }

                return;
            }

            if (type == "drag-hover")
            {
                HandleDragHoverMessage(document.RootElement);
                return;
            }

            if (type == "drop-file")
            {
                _ = HandleDropFileMessageAsync(document.RootElement);
                return;
            }

            if (type == "host-shortcut")
            {
                if (document.RootElement.TryGetProperty("combo", out var comboElement))
                {
                    var combo = SafeGetString(comboElement);
                    if (!string.IsNullOrEmpty(combo))
                    {
                        HostShortcutHandler?.Invoke(combo);
                    }
                }
                return;
            }

            if (type == "headings-updated")
            {
                HandleHeadingsUpdatedMessage(document.RootElement);
                return;
            }

            if (type == "active-heading-changed")
            {
                if (document.RootElement.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String)
                {
                    var id = idElement.GetString();
                    if (!string.IsNullOrEmpty(id))
                    {
                        ActiveHeadingChanged?.Invoke(this, id);
                    }
                }
                return;
            }

            if (type == "preview-source-line")
            {
                HandlePreviewSourceLineMessage(document.RootElement);
                return;
            }

            if (type == "mode-toggle-settled")
            {
                HandleModeToggleSettledMessage(document.RootElement);
                return;
            }

            if (type == "minimap-settled")
            {
                HandleMinimapSettledMessage(document.RootElement);
                return;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed renderer messages; the WebView cannot drive shell state through them.
        }
    }

    internal Task<ApplicateFullRenderResult> PrepareForExportAsync(
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new ApplicateFullRenderResult(ApplicateFullRenderStatus.Cancelled));
        }

        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<ApplicateFullRenderResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var message = BuildPrepareForExportMessage(requestId);
        FullRenderDeliverySupervision supervision;
        lock (_fullRenderRequestGate)
        {
            if (_disposed)
            {
                return Task.FromResult(new ApplicateFullRenderResult(ApplicateFullRenderStatus.Disposed));
            }
            _pendingFullRenderRequests.Add(requestId, completion);
            supervision = new FullRenderDeliverySupervision(this, requestId, message, completion.Task);
            _fullRenderDeliverySupervisions.Add(requestId, supervision);
        }

        // Unwind the RENDERER before settling the host side. 14fefe1 wired this
        // registration and gave the user a cancel button, but nothing crossed the
        // boundary, so the renderer stayed parked on a barrier whose abandoned
        // Mermaid promise then poisoned every later export and every later diagram
        // in this WebView -- for all documents, until the app was restarted.
        var cancellationRegistration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() =>
            {
                PostCancelFullRender(requestId);
                CompleteFullRenderRequest(
                    requestId,
                    new ApplicateFullRenderResult(ApplicateFullRenderStatus.Cancelled));
            })
            : default;

        supervision.Start();

        return AwaitFullRenderRequestAsync(completion.Task, cancellationRegistration);
    }

    internal Task<ApplicateRenderedHtmlCaptureResult> CaptureRenderedHtmlAsync(
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new ApplicateRenderedHtmlCaptureResult(
                ExportStatus.Cancelled,
                FailureId: "HTMLX-CANCELLED",
                Reason: "HTMLX-CANCELLED"));
        }

        var requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingRenderedHtmlCaptureRequest();
        var message = BuildCaptureRenderedHtmlMessage(requestId);
        RenderedHtmlCaptureDeliverySupervision supervision;
        lock (_fullRenderRequestGate)
        {
            if (_disposed)
            {
                return Task.FromResult(new ApplicateRenderedHtmlCaptureResult(
                    ExportStatus.Faulted,
                    FailureId: "HTMLX-DISPOSED",
                    Reason: "HTMLX-DISPOSED"));
            }

            _pendingRenderedHtmlCaptureRequests.Add(requestId, pending);
            supervision = new RenderedHtmlCaptureDeliverySupervision(
                this,
                requestId,
                message,
                pending.Task);
            _renderedHtmlCaptureDeliverySupervisions.Add(requestId, supervision);
        }

        var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() => CompleteRenderedHtmlCaptureRequest(
                requestId,
                new ApplicateRenderedHtmlCaptureResult(
                    ExportStatus.Cancelled,
                    FailureId: "HTMLX-CANCELLED",
                    Reason: "HTMLX-CANCELLED")))
            : default;
        pending.SetCancellationRegistration(registration, cancellationToken.CanBeCanceled);
        supervision.Start();
        return pending.Task;
    }

    internal Task<ExportResult> ExportPdfAsync(
        string destinationPath,
        CancellationToken cancellationToken = default)
        => ExportPdfCoreAsync(
            destinationPath,
            PrepareForExportAsync,
            PrintToPdfNativeAsync,
            cancellationToken);

    internal Task<ExportResult> ShowPrintDialogAsync(CancellationToken cancellationToken = default)
        => ShowPrintDialogCoreAsync(
            PrepareForExportAsync,
            ShowNativePrintUI,
            cancellationToken);

    internal static async Task<ExportResult> ExportPdfCoreAsync(
        string destinationPath,
        Func<CancellationToken, Task<ApplicateFullRenderResult>> prepareForExportAsync,
        Func<string, CancellationToken, Task<bool>> printToPdfAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            var barrier = await prepareForExportAsync(cancellationToken).ConfigureAwait(true);
            var barrierFailure = MapFullRenderFailure(barrier);
            if (barrierFailure is not null)
            {
                return barrierFailure;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var printed = await printToPdfAsync(destinationPath, cancellationToken).ConfigureAwait(true);
            return printed
                ? new ExportResult(ExportStatus.Success)
                // CoreWebView2.PrintToPdfAsync returning false is a GENERIC failure
                // signal: per the official API contract it covers both "another
                // PrintToPdf is already in progress" AND "the path is not valid /
                // could not be written", with no way to tell which. The previous
                // detail asserted the first as fact and sent a real investigation
                // chasing a phantom stuck-print state when the true cause was a
                // destination PDF locked open in a reader. State only what the API
                // reports; the user-facing what-to-do lives in the notice's
                // localized guidance line, which offers both causes to check.
                : new ExportResult(
                    ExportStatus.PrintReturnedFalse,
                    "PDF-PRINT-REJECTED: PrintToPdfAsync returned false; WebView2 does not report which condition caused it.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ExportResult(ExportStatus.Cancelled);
        }
        catch (Exception ex)
        {
            return new ExportResult(ExportStatus.Faulted, ex.Message, ex);
        }
    }

    internal static async Task<ExportResult> ShowPrintDialogCoreAsync(
        Func<CancellationToken, Task<ApplicateFullRenderResult>> prepareForExportAsync,
        Action showPrintUi,
        CancellationToken cancellationToken)
    {
        try
        {
            var barrier = await prepareForExportAsync(cancellationToken).ConfigureAwait(true);
            var barrierFailure = MapFullRenderFailure(barrier);
            if (barrierFailure is not null)
            {
                return barrierFailure;
            }

            cancellationToken.ThrowIfCancellationRequested();
            showPrintUi();
            return new ExportResult(ExportStatus.Success);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ExportResult(ExportStatus.Cancelled);
        }
        catch (Exception ex)
        {
            return new ExportResult(ExportStatus.Faulted, ex.Message, ex);
        }
    }

    private async Task<bool> PrintToPdfNativeAsync(
        string destinationPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var core = _nativeUiCore
            ?? throw new InvalidOperationException("The viewer WebView2 core is not available.");
        var settings = _nativeUiCore.Environment.CreatePrintSettings();
        settings.ShouldPrintBackgrounds = true;
        settings.ShouldPrintHeaderAndFooter = false;
        settings.Orientation = Microsoft.Web.WebView2.Core.CoreWebView2PrintOrientation.Portrait;
        settings.ScaleFactor = 1.0;
        settings.MarginTop = 0.4;
        settings.MarginBottom = 0.4;
        settings.MarginLeft = 0.4;
        settings.MarginRight = 0.4;

        // PDF scale-to-fit: before printing, ask the renderer to scale any block
        // wider than the printable page (display math / wide tables / code) down to
        // fit. Programmatic PrintToPdf does NOT fire the beforeprint event, so this
        // host hook is required (renderer.ts wirePrintScaleToFit). The width is the
        // exact printable content width from these settings; the renderer falls back
        // to its A4 default if the value is non-positive. Cleared on every exit path.
        var pageContentWidthCssPx =
            (settings.PageWidth - settings.MarginLeft - settings.MarginRight) * 96.0;
        var widthArg = pageContentWidthCssPx.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            // Apply is INSIDE the try so the finally always clears it — even if apply
            // itself partially mutates the DOM and then throws.
            await core.ExecuteScriptAsync(
                $"window.__mmApplyPrintFit&&window.__mmApplyPrintFit({widthArg})").ConfigureAwait(true);
            return await core.PrintToPdfAsync(Path.GetFullPath(destinationPath), settings).ConfigureAwait(true);
        }
        finally
        {
            // Best-effort cleanup: the print-fit markers are @media-print only and inert
            // on screen, so a cleanup failure must NEVER replace the real PrintToPdf
            // result/exception (a throw here would mask the primary print outcome).
            try
            {
                await core.ExecuteScriptAsync("window.__mmClearPrintFit&&window.__mmClearPrintFit()").ConfigureAwait(true);
            }
            catch
            {
                // ignore — markers are inert on screen; surfacing the real print outcome wins.
            }
        }
    }

    private void ShowNativePrintUI()
    {
        var core = _nativeUiCore
            ?? throw new InvalidOperationException("The viewer WebView2 core is not available.");
        core.ShowPrintUI();
    }

    private static ExportResult? MapFullRenderFailure(ApplicateFullRenderResult result)
        => result.Status switch
        {
            ApplicateFullRenderStatus.Completed when result.MermaidErrorCount == 0 => null,
            ApplicateFullRenderStatus.Completed => new ExportResult(
                ExportStatus.RenderIncomplete,
                result.Reason ?? $"{result.MermaidErrorCount} Mermaid diagram(s) failed to render."),
            ApplicateFullRenderStatus.RendererFailed => new ExportResult(
                ExportStatus.RenderIncomplete,
                result.Reason),
            ApplicateFullRenderStatus.ProcessFailed => new ExportResult(
                ExportStatus.ProcessCrashed,
                result.Reason),
            ApplicateFullRenderStatus.Cancelled => new ExportResult(
                ExportStatus.Cancelled,
                result.Reason),
            ApplicateFullRenderStatus.Disposed => new ExportResult(
                ExportStatus.Faulted,
                result.Reason ?? "The viewer was disposed before export completed."),
            _ => new ExportResult(
                ExportStatus.Faulted,
                result.Reason ?? "The export render barrier returned an unknown status."),
        };

    internal int PendingFullRenderRequestCountForTesting
    {
        get
        {
            lock (_fullRenderRequestGate)
            {
                return _pendingFullRenderRequests.Count;
            }
        }
    }

    internal int FullRenderDeliverySupervisorCountForTesting
    {
        get
        {
            lock (_fullRenderRequestGate)
            {
                return _fullRenderDeliverySupervisions.Count;
            }
        }
    }

    internal static object BuildPrepareForExportMessage(string requestId)
        => new { type = "prepare-for-export", requestId };

    internal static object BuildCancelFullRenderMessage(string requestId)
        => new { type = "cancel-full-render", requestId };

    internal static object BuildCaptureRenderedHtmlMessage(string requestId)
        => new { type = "capture-rendered-html", requestId };

    internal int RenderedHtmlCaptureDeliverySupervisorCountForTesting
    {
        get
        {
            lock (_fullRenderRequestGate)
            {
                return _renderedHtmlCaptureDeliverySupervisions.Count;
            }
        }
    }

    internal int RenderedHtmlCaptureCancellationRegistrationCountForTesting
    {
        get
        {
            lock (_fullRenderRequestGate)
            {
                return _pendingRenderedHtmlCaptureRequests.Values.Count(
                    static request => request.HasLiveCancellationRegistration);
            }
        }
    }

    private static async Task<ApplicateFullRenderResult> AwaitFullRenderRequestAsync(
        Task<ApplicateFullRenderResult> completion,
        CancellationTokenRegistration cancellationRegistration)
    {
        try
        {
            return await completion.ConfigureAwait(false);
        }
        finally
        {
            cancellationRegistration.Dispose();
        }
    }

    private void HandleFullRenderCompleteMessage(JsonElement root)
    {
        if (!TryGetFullRenderRequestId(root, out var requestId)
            || !root.TryGetProperty("mermaidErrorCount", out var errorCountElement)
            || errorCountElement.ValueKind != JsonValueKind.Number
            || !errorCountElement.TryGetInt32(out var mermaidErrorCount)
            || mermaidErrorCount < 0)
        {
            return;
        }

        CompleteFullRenderRequest(
            requestId,
            new ApplicateFullRenderResult(
                ApplicateFullRenderStatus.Completed,
                mermaidErrorCount));
    }

    private void HandleFullRenderFailedMessage(JsonElement root)
    {
        if (!TryGetFullRenderRequestId(root, out var requestId)
            || !root.TryGetProperty("reason", out var reasonElement)
            || reasonElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        CompleteFullRenderRequest(
            requestId,
            new ApplicateFullRenderResult(
                ApplicateFullRenderStatus.RendererFailed,
                Reason: reasonElement.GetString()));
    }

    private static bool TryGetFullRenderRequestId(JsonElement root, out string requestId)
    {
        requestId = string.Empty;
        if (!root.TryGetProperty("requestId", out var requestIdElement)
            || requestIdElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        requestId = requestIdElement.GetString() ?? string.Empty;
        return requestId.Length > 0;
    }

    private void CompleteFullRenderRequest(
        string requestId,
        ApplicateFullRenderResult result)
    {
        TaskCompletionSource<ApplicateFullRenderResult>? completion;
        lock (_fullRenderRequestGate)
        {
            if (!_pendingFullRenderRequests.Remove(requestId, out completion))
            {
                return;
            }
        }

        completion.TrySetResult(result);
    }

    // Returns true when at least one request was actually pending and has now
    // been failed. OnCoreProcessFailed uses that to decide whether the failure
    // broke anything the caller was waiting on.
    private bool CompleteAllPendingFullRenderRequests(ApplicateFullRenderResult result)
    {
        TaskCompletionSource<ApplicateFullRenderResult>[] completions;
        lock (_fullRenderRequestGate)
        {
            completions = _pendingFullRenderRequests.Values.ToArray();
            _pendingFullRenderRequests.Clear();
        }

        foreach (var completion in completions)
        {
            completion.TrySetResult(result);
        }

        return completions.Length > 0;
    }

    // Returns true when this failure actually aborted in-flight render work.
    private bool FailPendingFullRenderRequestsForProcessFailure(string reason)
    {
        var failedFullRenders = CompleteAllPendingFullRenderRequests(new ApplicateFullRenderResult(
            ApplicateFullRenderStatus.ProcessFailed,
            Reason: reason));
        var failedCaptures = CompleteAllPendingRenderedHtmlCaptures(new ApplicateRenderedHtmlCaptureResult(
            ExportStatus.ProcessCrashed,
            FailureId: "HTMLX-PROCESS-FAILED",
            Reason: "HTMLX-PROCESS-FAILED"));

        // Both sides run unconditionally: || would short-circuit the capture
        // completion and strand its awaiters.
        return failedFullRenders || failedCaptures;
    }

    private bool IsFullRenderRequestPending(string requestId)
    {
        lock (_fullRenderRequestGate)
        {
            return _pendingFullRenderRequests.ContainsKey(requestId);
        }
    }

    private async Task SuperviseFullRenderDeliveryAsync(
        string requestId,
        object message,
        Task<ApplicateFullRenderResult> requestTerminal)
    {
        try
        {
            if (!IsFullRenderRequestPending(requestId))
            {
                return;
            }

            var payload = _serializeFullRenderMessage(message);
            if (_tryPostFullRenderMessageNative(payload))
            {
                _fullRenderDeliveryObserved?.Invoke(null);
                return;
            }

            var rawDelivery = _invokeFullRenderMessageRaw($"window.postMessage({payload},'*');");
            ObserveLateFullRenderDeliveryFault(rawDelivery);
            var completed = await Task.WhenAny(
                rawDelivery,
                requestTerminal,
                _fullRenderDisposalCompletion.Task).ConfigureAwait(false);
            if (ReferenceEquals(completed, rawDelivery))
            {
                // A null RESULT means the adapter had no browser object to
                // deliver to; the message was never posted, so the renderer will
                // never send a terminal and nothing else would ever complete this
                // request -- a silent export hang. Fail it here instead.
                //
                // This does NOT swallow a success: per the WebView2 contract a
                // delivered script always resolves to a JSON string, at minimum
                // the four-character "null" literal for a script with no return
                // value, which is a non-null reference. Only the no-deliverer
                // branch produces a null reference.
                if (await rawDelivery.ConfigureAwait(false) is null)
                {
                    CompleteFullRenderRequest(
                        requestId,
                        new ApplicateFullRenderResult(
                            ApplicateFullRenderStatus.RendererFailed,
                            Reason: "prepare-for-export delivery failed:no-renderer"));
                }
                else
                {
                    _fullRenderDeliveryObserved?.Invoke(null);
                }
            }
        }
        catch (Exception ex)
        {
            _fullRenderDeliveryObserved?.Invoke(ex);
            CompleteFullRenderRequest(
                requestId,
                new ApplicateFullRenderResult(
                    ApplicateFullRenderStatus.RendererFailed,
                    Reason: $"prepare-for-export delivery failed:{ex.GetType().Name}"));
        }
        finally
        {
            lock (_fullRenderRequestGate)
            {
                _fullRenderDeliverySupervisions.Remove(requestId);
            }
        }
    }

    // Fire-and-forget on the same delivery seam prepare-for-export uses, because
    // the cancel has no reply to correlate: the renderer's own full-render-failed
    // lands after CompleteFullRenderRequest has already removed the request, and
    // is dropped there. Sending is best-effort BY DESIGN, not by neglect -- this
    // runs inside a CancellationTokenRegistration callback, so an escaping
    // exception would surface out of CancelExportCommand and break the very
    // affordance 14fefe1 added. A delivery fault is reported on the class's
    // existing diagnostic channel rather than swallowed.
    private void PostCancelFullRender(string requestId)
    {
        if (!IsFullRenderRequestPending(requestId))
        {
            return;
        }

        try
        {
            var payload = _serializeFullRenderMessage(BuildCancelFullRenderMessage(requestId));
            if (_tryPostFullRenderMessageNative(payload))
            {
                return;
            }

            ObserveLateFullRenderDeliveryFault(
                _invokeFullRenderMessageRaw($"window.postMessage({payload},'*');"));
        }
        catch (Exception ex)
        {
            _fullRenderDeliveryObserved?.Invoke(ex);
        }
    }

    private static void ObserveLateFullRenderDeliveryFault(Task delivery)
        => _ = delivery.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private sealed class FullRenderDeliverySupervision(
        ApplicateWebMarkdownDocumentView owner,
        string requestId,
        object message,
        Task<ApplicateFullRenderResult> requestTerminal)
    {
        public void Start()
            => _ = owner.SuperviseFullRenderDeliveryAsync(requestId, message, requestTerminal);
    }

    private void HandleRenderedHtmlCapturedMessage(JsonElement root)
    {
        if (!TryGetFullRenderRequestId(root, out var requestId))
        {
            return;
        }

        if (!HasExactProperties(root, "type", "requestId", "html")
            || !root.TryGetProperty("html", out var htmlElement)
            || htmlElement.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(htmlElement.GetString()))
        {
            CompleteMalformedRenderedHtmlCapture(requestId);
            return;
        }

        CompleteRenderedHtmlCaptureRequest(
            requestId,
            new ApplicateRenderedHtmlCaptureResult(
                ExportStatus.Success,
                Html: htmlElement.GetString()));
    }

    private void HandleRenderedHtmlFailedMessage(JsonElement root)
    {
        if (!TryGetFullRenderRequestId(root, out var requestId))
        {
            return;
        }

        if (!HasExactProperties(root, "type", "requestId", "reason")
            || !root.TryGetProperty("reason", out var reasonElement)
            || reasonElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(reasonElement.GetString())
            || !TryClassifyRendererCaptureFailure(reasonElement.GetString()!, out var failureId))
        {
            CompleteMalformedRenderedHtmlCapture(requestId);
            return;
        }

        var reason = reasonElement.GetString()!;
        CompleteRenderedHtmlCaptureRequest(
            requestId,
            new ApplicateRenderedHtmlCaptureResult(
                ExportStatus.CaptureFailed,
                FailureId: failureId,
                Reason: reason));
    }

    private void CompleteMalformedRenderedHtmlCapture(string requestId)
        => CompleteRenderedHtmlCaptureRequest(
            requestId,
            new ApplicateRenderedHtmlCaptureResult(
                ExportStatus.CaptureFailed,
                FailureId: "HTMLX-IPC-SHAPE",
                Reason: "Malformed rendered HTML capture terminal."));

    private static bool HasExactProperties(JsonElement root, params string[] expected)
    {
        var count = 0;
        foreach (var property in root.EnumerateObject())
        {
            count++;
            if (!expected.Contains(property.Name, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return count == expected.Length;
    }

    private static bool TryClassifyRendererCaptureFailure(string reason, out string failureId)
    {
        foreach (var candidate in RendererCaptureFailureIds)
        {
            if (reason.Equals(candidate, StringComparison.Ordinal)
                || reason.StartsWith(candidate + ":", StringComparison.Ordinal))
            {
                failureId = candidate;
                return true;
            }
        }

        failureId = string.Empty;
        return false;
    }

    private bool CompleteRenderedHtmlCaptureRequest(
        string requestId,
        ApplicateRenderedHtmlCaptureResult result)
    {
        PendingRenderedHtmlCaptureRequest? pending;
        lock (_fullRenderRequestGate)
        {
            if (!_pendingRenderedHtmlCaptureRequests.Remove(requestId, out pending))
            {
                pending = null;
            }
            else
            {
                _renderedHtmlCaptureDeliverySupervisions.Remove(requestId);
            }
        }

        if (pending is null)
        {
            ApplicateTrace.Diag(
                "html-export",
                "HTMLX-LATE-TERMINAL",
                $"requestId={requestId}");
            return false;
        }

        pending.Complete(result);
        ApplicateTrace.Diag(
            "html-export",
            "HtmlExportCaptureSettled",
            $"requestId={requestId} status={result.Status} failureId={result.FailureId ?? "none"}");
        return true;
    }

    // Returns true when at least one capture was actually pending. See
    // CompleteAllPendingFullRenderRequests for why the caller needs this.
    private bool CompleteAllPendingRenderedHtmlCaptures(ApplicateRenderedHtmlCaptureResult result)
    {
        string[] requestIds;
        lock (_fullRenderRequestGate)
        {
            requestIds = _pendingRenderedHtmlCaptureRequests.Keys.ToArray();
        }

        foreach (var requestId in requestIds)
        {
            CompleteRenderedHtmlCaptureRequest(requestId, result);
        }

        return requestIds.Length > 0;
    }

    private bool IsRenderedHtmlCapturePending(string requestId)
    {
        lock (_fullRenderRequestGate)
        {
            return _pendingRenderedHtmlCaptureRequests.ContainsKey(requestId);
        }
    }

    private async Task SuperviseRenderedHtmlCaptureDeliveryAsync(
        string requestId,
        object message,
        Task<ApplicateRenderedHtmlCaptureResult> requestTerminal)
    {
        try
        {
            if (!IsRenderedHtmlCapturePending(requestId))
            {
                return;
            }

            var payload = _serializeFullRenderMessage(message);
            if (_tryPostFullRenderMessageNative(payload))
            {
                _fullRenderDeliveryObserved?.Invoke(null);
                return;
            }

            var rawDelivery = _invokeFullRenderMessageRaw($"window.postMessage({payload},'*');");
            ObserveLateFullRenderDeliveryFault(rawDelivery);
            var completed = await Task.WhenAny(
                rawDelivery,
                requestTerminal,
                _fullRenderDisposalCompletion.Task).ConfigureAwait(false);
            if (ReferenceEquals(completed, rawDelivery))
            {
                // Identical no-deliverer discrimination to
                // SuperviseFullRenderDeliveryAsync; see the rationale there.
                if (await rawDelivery.ConfigureAwait(false) is null)
                {
                    CompleteRenderedHtmlCaptureRequest(
                        requestId,
                        new ApplicateRenderedHtmlCaptureResult(
                            ExportStatus.CaptureFailed,
                            FailureId: "HTMLX-CAPTURE-DELIVERY",
                            Reason: "HTMLX-CAPTURE-DELIVERY:no-renderer"));
                }
                else
                {
                    _fullRenderDeliveryObserved?.Invoke(null);
                }
            }
        }
        catch (Exception ex)
        {
            _fullRenderDeliveryObserved?.Invoke(ex);
            CompleteRenderedHtmlCaptureRequest(
                requestId,
                new ApplicateRenderedHtmlCaptureResult(
                    ExportStatus.CaptureFailed,
                    FailureId: "HTMLX-CAPTURE-DELIVERY",
                    Reason: $"HTMLX-CAPTURE-DELIVERY:{ex.GetType().Name}"));
        }
        finally
        {
            lock (_fullRenderRequestGate)
            {
                _renderedHtmlCaptureDeliverySupervisions.Remove(requestId);
            }
        }
    }

    private sealed class RenderedHtmlCaptureDeliverySupervision(
        ApplicateWebMarkdownDocumentView owner,
        string requestId,
        object message,
        Task<ApplicateRenderedHtmlCaptureResult> requestTerminal)
    {
        public void Start()
            => _ = owner.SuperviseRenderedHtmlCaptureDeliveryAsync(requestId, message, requestTerminal);
    }

    private sealed class PendingRenderedHtmlCaptureRequest
    {
        private readonly TaskCompletionSource<ApplicateRenderedHtmlCaptureResult> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _cancellationRegistration;
        private int _cancellationRegistrationAssigned;
        private int _settled;

        public Task<ApplicateRenderedHtmlCaptureResult> Task => _completion.Task;

        public bool HasLiveCancellationRegistration =>
            Volatile.Read(ref _cancellationRegistrationAssigned) == 1
            && Volatile.Read(ref _settled) == 0;

        public void SetCancellationRegistration(
            CancellationTokenRegistration registration,
            bool hasRegistration)
        {
            if (!hasRegistration)
            {
                return;
            }

            _cancellationRegistration = registration;
            Volatile.Write(ref _cancellationRegistrationAssigned, 1);
            if (Volatile.Read(ref _settled) != 0
                && Interlocked.Exchange(ref _cancellationRegistrationAssigned, 0) == 1)
            {
                _cancellationRegistration.Dispose();
            }
        }

        public void Complete(ApplicateRenderedHtmlCaptureResult result)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _cancellationRegistrationAssigned, 0) == 1)
            {
                _cancellationRegistration.Dispose();
            }

            _completion.TrySetResult(result);
        }
    }

    // Window-level KeyBindings (Ctrl+E, Ctrl+O, etc.) declared in
    // MainWindow.axaml stop firing when keyboard focus lives inside the
    // WebView2 native HWND. The renderer's wireHostShortcuts captures the
    // host's accelerator combos in JS and posts them via the host-shortcut
    // message. This static delegate is set by ApplicateMainWindow at
    // construction and forwards combos to MainWindowViewModel commands.
    // Static because the routing is window-level and the wiring should be
    // identical for both the viewer's WebView and the shared edit-preview
    // WebView; one delegate covers both.
    internal static Action<string>? HostShortcutHandler;

    private void HandleDragHoverMessage(JsonElement root)
    {
        if (!root.TryGetProperty("hovering", out var prop) || prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return;
        }

        var hovering = prop.GetBoolean();
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.DataContext is MarkMello.Presentation.ViewModels.MainWindowViewModel vm)
        {
            vm.IsDragHovering = hovering;
        }
    }

    private async Task HandleDropFileMessageAsync(JsonElement root)
    {
        if (!root.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var name = SafeGetString(nameProp);
        var text = SafeGetString(textProp);
        if (string.IsNullOrWhiteSpace(name) || text is null)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.DataContext is not MarkMello.Presentation.ViewModels.MainWindowViewModel vm)
        {
            return;
        }

        // Stamp dropped content into the user's temp folder under the
        // original filename so the tab tab title matches the source file
        // and re-dropping the same file dedupes through the existing
        // OpenDocumentsService FilePath check (which mirrors VM.Document).
        // When two different files share a name, we add a short content
        // hash suffix to keep them distinct.
        var tempDir = Path.Combine(Path.GetTempPath(), "MarkMello", "Dropped");
        Directory.CreateDirectory(tempDir);
        var safeName = MakeSafeFileName(name);
        var tempPath = Path.Combine(tempDir, safeName);

        try
        {
            if (File.Exists(tempPath))
            {
                var existingContent = await File.ReadAllTextAsync(tempPath, Encoding.UTF8).ConfigureAwait(true);
                if (!string.Equals(existingContent, text, StringComparison.Ordinal))
                {
                    var nameWithoutExt = Path.GetFileNameWithoutExtension(safeName);
                    var ext = Path.GetExtension(safeName);
                    var hash = ShortContentHash(text);
                    tempPath = Path.Combine(tempDir, $"{nameWithoutExt}-{hash}{ext}");
                    if (!File.Exists(tempPath))
                    {
                        await File.WriteAllTextAsync(tempPath, text, Encoding.UTF8).ConfigureAwait(true);
                    }
                }
            }
            else
            {
                await File.WriteAllTextAsync(tempPath, text, Encoding.UTF8).ConfigureAwait(true);
            }

            await vm.OpenDroppedFileAsync(tempPath).ConfigureAwait(true);
        }
        catch
        {
            // VM surfaces load errors through its own state; nothing to add here.
        }
    }

    // Single owner of "safely read a string field from an untrusted renderer
    // message": JsonElement.GetString() throws InvalidOperationException when the
    // field is present but is NOT a JSON string, which would crash the UI thread.
    // Returning null on a non-string kind degrades a malformed field to the same
    // handled case as a JSON null, WITHOUT broadening the message-loop catch
    // (which would also swallow genuine handler exceptions).
    private static string? SafeGetString(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static string MakeSafeFileName(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        // `input` is a wire-supplied file name whose length is not otherwise
        // bounded; a very long name would overflow the stack (an uncatchable
        // crash), so only small names stay on the stack.
        const int MaxStackFileNameChars = 256;
        char[]? heapBuffer = input.Length > MaxStackFileNameChars ? new char[input.Length] : null;
        Span<char> buffer = heapBuffer ?? stackalloc char[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            buffer[i] = Array.IndexOf(invalid, c) >= 0 ? '_' : c;
        }
        return new string(buffer);
    }

    private static string ShortContentHash(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash[..4]).ToLowerInvariant();
    }

    private void HandleScrollMessage(JsonElement root)
    {
        if (!_hasLoadedDocument
            || _awaitingLayoutReady
            || _activeRevealRenderId <= 0
            || !root.TryGetProperty("renderId", out var renderIdProperty)
            || renderIdProperty.ValueKind != JsonValueKind.Number
            || !renderIdProperty.TryGetInt64(out var renderId)
            || renderId != _activeRevealRenderId)
        {
            return;
        }

        var scrollTop = ReadDouble(root, "scrollTop");
        var scrollHeight = ReadDouble(root, "scrollHeight");
        var clientHeight = ReadDouble(root, "clientHeight");
        _scrollTop = scrollTop;
        _scrollHeight = scrollHeight;
        _clientHeight = clientHeight;
        if (scrollHeight <= 0 || clientHeight <= 0)
        {
            return;
        }

        var maximum = SysMath.Max(0, scrollHeight - clientHeight);
        var progress = maximum > 0
            ? SysMath.Clamp(scrollTop / maximum * 100.0, 0, 100)
            : 0;

        int? topBlockIndex = null;
        if (root.TryGetProperty("topBlockIndex", out var topBlockProperty)
            && topBlockProperty.ValueKind == JsonValueKind.Number
            && topBlockProperty.TryGetInt32(out var parsedTopBlock)
            && parsedTopBlock >= 0)
        {
            topBlockIndex = parsedTopBlock;
        }

        if (progress > 0)
        {
            _lastReadingProgress = new RetainedReadingProgress(
                renderId,
                Source,
                progress,
                scrollTop,
                scrollHeight,
                clientHeight,
                topBlockIndex);
        }
        else
        {
            _lastReadingProgress = null;
        }

        ScrollStateChanged?.Invoke(
            this,
            new ApplicateWebDocumentScrollEventArgs(progress, scrollTop, scrollHeight, clientHeight, topBlockIndex));
    }

    private sealed record RetainedReadingProgress(
        long RenderId,
        MarkdownSource? Source,
        double Progress,
        double ScrollTop,
        double ScrollHeight,
        double ClientHeight,
        int? TopBlockIndex);

    private void HandleHeadingsUpdatedMessage(JsonElement root)
    {
        if (!root.TryGetProperty("headings", out var headingsArray)
            || headingsArray.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var headings = new List<DocumentHeading>(headingsArray.GetArrayLength());
        foreach (var entry in headingsArray.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (!entry.TryGetProperty("id", out var idProp)
                || idProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            var id = idProp.GetString();
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }
            int level = 1;
            if (entry.TryGetProperty("level", out var levelProp)
                && levelProp.ValueKind == JsonValueKind.Number
                && levelProp.TryGetInt32(out var parsedLevel))
            {
                level = SysMath.Clamp(parsedLevel, 1, 6);
            }
            var text = entry.TryGetProperty("text", out var textProp)
                       && textProp.ValueKind == JsonValueKind.String
                ? SafeGetString(textProp) ?? string.Empty
                : string.Empty;
            // Indent is pre-computed here so the host-side TOC row can bind
            // to a primitive double without a value converter — keeps the
            // XAML/code-built TOC layout simple.
            var indent = (level - 1) * 12.0;
            headings.Add(TryReadHeadingInlines(entry, out var inlines)
                ? new DocumentHeading(id, level, text, indent, inlines)
                : new DocumentHeading(id, level, text, indent));
        }

        // Retain at ingress, BEFORE the consumer gate below (deliberate and
        // load-bearing: the payload must survive even when live delivery is
        // dropped by a consumer's !_isAttachedToHost guard). Single writer.
        // _lastHeadingsCaptureGeneration stamps the CURRENT render generation
        // (gate finding F1) alongside Source -- both are receiver-side state,
        // but unlike Source, the render id also changes on a same-Source page
        // recreation, so it distinguishes a superseded page's payload where
        // Source-equality alone cannot.
        _lastHeadings = headings;
        _lastHeadingsSource = Source;
        _lastHeadingsCaptureGeneration = _activeRevealRenderId;
        HeadingsChanged?.Invoke(this, headings);
    }

    private static bool TryReadHeadingInlines(JsonElement entry, out IReadOnlyList<DocumentHeadingInline> inlines)
    {
        inlines = [];
        if (!entry.TryGetProperty("segments", out var segmentsArray)
            || segmentsArray.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsed = new List<DocumentHeadingInline>(segmentsArray.GetArrayLength());
        foreach (var segment in segmentsArray.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (!segment.TryGetProperty("kind", out var kindProp)
                || kindProp.ValueKind != JsonValueKind.String
                || !segment.TryGetProperty("text", out var textProp)
                || textProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = SafeGetString(textProp);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var kind = kindProp.GetString() switch
            {
                "math" => DocumentHeadingInlineKind.Math,
                "text" => DocumentHeadingInlineKind.Text,
                _ => (DocumentHeadingInlineKind?)null,
            };
            if (kind is null)
            {
                continue;
            }

            parsed.Add(new DocumentHeadingInline(kind.Value, text));
        }

        inlines = parsed;
        return parsed.Count > 0;
    }

    private void HandlePreviewSourceLineMessage(JsonElement root)
    {
        if (!root.TryGetProperty("sourceLine", out var lineProperty)
            || lineProperty.ValueKind != JsonValueKind.Number
            || !lineProperty.TryGetInt32(out var sourceLine)
            || sourceLine < 0)
        {
            return;
        }

        PreviewSourceLineChanged?.Invoke(this, new ApplicateWebPreviewSourceLineEventArgs(sourceLine));
    }

    /// <summary>
    /// Send a <c>scroll-to-heading</c> IPC message to the renderer. The
    /// renderer looks up the element by id and smoothly scrolls it into view.
    /// Used by the Avalonia-side Table of Contents panel when the user clicks
    /// a TOC entry.
    /// </summary>
    public void ScrollToHeading(string headingId)
    {
        if (string.IsNullOrEmpty(headingId))
        {
            return;
        }

        PostRendererMessage(new { type = "scroll-to-heading", id = headingId });
    }

    public void ScrollToSourceLine(int sourceLine)
    {
        if (sourceLine < 0)
        {
            return;
        }

        PostRendererMessage(new { type = "scroll-to-source-line", sourceLine });
    }

    /// <summary>
    /// Send an <c>open-find-bar</c> IPC message to the renderer. The
    /// renderer toggles the in-document find bar (same controller as the
    /// Ctrl+F keystroke). Used by the magnifier toolbar button so the user
    /// can open Search without focusing the WebView first.
    /// </summary>
    public void OpenFindBar()
    {
        PostRendererMessage(new { type = "open-find-bar" });
    }

    private void HandleMinimapStateMessage(JsonElement root)
    {
        if (!TryReadMinimapState(root, out var state) || state is null)
        {
            return;
        }

        // Retain at ingress, BEFORE the raise below (see the fields' comment):
        // the payload must survive even when live delivery is dropped because
        // the viewer is not the currently wired consumer. Single writer.
        _lastMinimapState = state;
        _lastMinimapStateSource = Source;
        _lastMinimapStateCaptureGeneration = _activeRevealRenderId;
        MinimapStateChanged?.Invoke(this, state);
        _hasMinimapState = true;
        CompleteLayoutReady();
    }

    private void HandleMinimapSettledMessage(JsonElement root)
    {
        if (!TryReadMinimapSettledState(root, out var settled) || settled is null)
        {
            return;
        }

        MinimapSettled?.Invoke(this, settled);
    }

    private void HandleModeToggleSettledMessage(JsonElement root)
    {
        if (!TryReadModeToggleSettledState(root, out var settled) || settled is null)
        {
            return;
        }

        // Renderer ack to the host-sent mode-settle-probe. Two rAFs have
        // elapsed in the renderer, so CSS reflow on any new slot bounds has
        // propagated and one paint has happened.
        if (settled.IsTransactional)
        {
            ModeToggleTransactionSettled?.Invoke(this, settled);
            return;
        }

        ModeToggleSettled?.Invoke(this, EventArgs.Empty);
    }

    internal static bool TryReadMinimapState(JsonElement root, out ApplicateWebMinimapStateEventArgs? state)
    {
        state = null;
        if (!root.TryGetProperty("visible", out var visibleProperty)
            || visibleProperty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        var visible = visibleProperty.GetBoolean();
        if (!visible)
        {
            state = new ApplicateWebMinimapStateEventArgs(visible: false, reservedWidth: 0);
            return true;
        }

        if (!root.TryGetProperty("reservedWidth", out var reservedWidthProperty)
            || reservedWidthProperty.ValueKind != JsonValueKind.Number
            || !reservedWidthProperty.TryGetDouble(out var reservedWidth)
            || !double.IsFinite(reservedWidth)
            || reservedWidth < 0
            || reservedWidth > MaxRendererReportedMinimapReservedWidth)
        {
            return false;
        }

        state = new ApplicateWebMinimapStateEventArgs(visible: true, reservedWidth);
        return true;
    }

    internal static bool TryReadMinimapSettledState(JsonElement root, out ApplicateWebMinimapSettledEventArgs? settled)
    {
        settled = null;
        if (!root.TryGetProperty("type", out var typeProperty)
            || typeProperty.ValueKind != JsonValueKind.String
            || !string.Equals(SafeGetString(typeProperty), "minimap-settled", StringComparison.Ordinal)
            || !root.TryGetProperty("transactionGeneration", out var generationProperty)
            || generationProperty.ValueKind != JsonValueKind.Number
            || !generationProperty.TryGetInt64(out var transactionGeneration)
            || transactionGeneration <= 0
            || !TryReadMinimapState(root, out var state)
            || state is null)
        {
            return false;
        }

        settled = new ApplicateWebMinimapSettledEventArgs(transactionGeneration, state);
        return true;
    }

    internal static bool TryReadModeToggleSettledState(
        JsonElement root,
        out ApplicateWebModeToggleSettledEventArgs? settled)
    {
        settled = null;
        if (!root.TryGetProperty("type", out var typeProperty)
            || typeProperty.ValueKind != JsonValueKind.String
            || !string.Equals(SafeGetString(typeProperty), "mode-toggle-settled", StringComparison.Ordinal))
        {
            return false;
        }

        if (!root.TryGetProperty("transactionGeneration", out var generationProperty))
        {
            settled = new ApplicateWebModeToggleSettledEventArgs(0);
            return true;
        }

        if (generationProperty.ValueKind != JsonValueKind.Number
            || !generationProperty.TryGetInt64(out var transactionGeneration)
            || transactionGeneration <= 0)
        {
            return false;
        }

        settled = new ApplicateWebModeToggleSettledEventArgs(transactionGeneration);
        return true;
    }

    internal static bool IsViewerInteractionMessage(JsonElement root)
        => root.TryGetProperty("type", out var typeProperty)
           && typeProperty.ValueKind == JsonValueKind.String
           && string.Equals(SafeGetString(typeProperty), "viewer-interaction", StringComparison.Ordinal);

    internal static bool IsLayoutReadyMessage(JsonElement root)
        => root.TryGetProperty("type", out var typeProperty)
           && typeProperty.ValueKind == JsonValueKind.String
           && string.Equals(SafeGetString(typeProperty), "layout-ready", StringComparison.Ordinal);

    internal static bool IsPostReadyEnhancementsCompleteMessage(JsonElement root)
        => root.TryGetProperty("type", out var typeProperty)
           && typeProperty.ValueKind == JsonValueKind.String
           && string.Equals(SafeGetString(typeProperty), "post-ready-enhancements-complete", StringComparison.Ordinal);

    private void ConfigureDocumentRevealGate(long renderId, bool requiresPostReadyEnhancements)
    {
        _activeRevealRenderId = renderId;
        _requiresPostReadyEnhancements = requiresPostReadyEnhancements;
        _postReadyEnhancementsComplete = !requiresPostReadyEnhancements;
        _documentRenderedRaised = false;
        _documentRevealReadyRaised = false;
        _documentFirstPaintReceived = false;
        _documentFirstPaintRaised = false;
        _progressiveAppendPending = false;
        TraceDiagMs(
            "diag-gate",
            "document-reveal-gate-configured",
            $"renderId={renderId} requiresPostReady={requiresPostReadyEnhancements}");
    }

    private void HandleDocumentFirstPaintMessage(JsonElement root)
    {
        if (!root.TryGetProperty("renderId", out var renderIdProperty)
            || renderIdProperty.ValueKind != JsonValueKind.Number
            || !renderIdProperty.TryGetInt64(out var renderId)
            || renderId <= 0
            || renderId != _activeRevealRenderId)
        {
            return;
        }

        _documentFirstPaintReceived = true;
        CompleteDocumentFirstPaint();
    }

    private void HandlePostReadyEnhancementsComplete(JsonElement root)
    {
        if (!root.TryGetProperty("renderId", out var renderIdProperty)
            || renderIdProperty.ValueKind != JsonValueKind.Number
            || !renderIdProperty.TryGetInt64(out var renderId)
            || renderId <= 0)
        {
            return;
        }

        if (renderId != _activeRevealRenderId)
        {
            TraceDiagMs(
                "diag-gate",
                "post-ready-enhancements-stale",
                $"renderId={renderId} active={_activeRevealRenderId}");
            return;
        }

        _postReadyEnhancementsComplete = true;
        TraceDiagMs(
            "diag-gate",
            "post-ready-enhancements-complete",
            $"renderId={renderId} requiresPostReady={_requiresPostReadyEnhancements}");
        CompleteDocumentRevealReady();
    }

    private void HandleThemeAppliedMessage(JsonElement root)
    {
        if (!root.TryGetProperty("theme", out var themeProperty)
            || themeProperty.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(themeProperty.GetString())
            || !root.TryGetProperty("requestId", out var requestIdProperty)
            || requestIdProperty.ValueKind != JsonValueKind.Number
            || !requestIdProperty.TryGetInt64(out var requestId)
            || requestId <= 0)
        {
            return;
        }

        var theme = NormalizeRendererThemeName(themeProperty.GetString()!);
        TraceDiagMs(
            "renderer-perf",
            "theme-applied-ack",
            $"theme={theme} requestId={requestId}");
        ThemeApplied?.Invoke(this, new ApplicateWebThemeAppliedEventArgs(theme, requestId));
    }

    private void HandleDocumentCacheMissMessage(JsonElement root)
    {
        if (!root.TryGetProperty("renderId", out var renderIdProperty)
            || renderIdProperty.ValueKind != JsonValueKind.Number
            || !renderIdProperty.TryGetInt64(out var renderId)
            || renderId <= 0)
        {
            return;
        }

        if (renderId != _activeRevealRenderId)
        {
            _pendingRendererCacheFallbackLoads.Remove(renderId);
            ApplicateTrace.ModeToggle($"Web.RenderShell cached-load-miss-stale id={renderId} active={_activeRevealRenderId}");
            return;
        }

        if (!_pendingRendererCacheFallbackLoads.Remove(renderId, out var fallbackLoad))
        {
            ApplicateTrace.ModeToggle($"Web.RenderShell cached-load-miss-no-fallback id={renderId}");
            return;
        }

        ApplicateTrace.ModeToggle($"Web.RenderShell cached-load-miss-fallback id={renderId}");
        PostRendererMessage(fallbackLoad);
    }

    private void CompleteLayoutReady()
    {
        TraceDiagMs("diag-gate", "complete-layout-ready-enter",
            $"hasLoaded={_hasLoadedDocument} hasLayout={_hasLayoutReady} awaiting={_awaitingLayoutReady} minimap={_hasMinimapState} willFire={ShouldCompleteRender(_hasLoadedDocument, _hasLayoutReady, _hasMinimapState) && _awaitingLayoutReady}");
        if (!ShouldCompleteRender(_hasLoadedDocument, _hasLayoutReady, _hasMinimapState)
            || !_awaitingLayoutReady)
        {
            return;
        }

        _awaitingLayoutReady = false;
        CompleteDocumentRevealReady();
    }

    private void CompleteDocumentRenderVisualReady()
    {
        if (_documentRenderedRaised
            || !_hasLoadedDocument
            || !_hasLayoutReady
            || !_postReadyEnhancementsComplete)
        {
            return;
        }

        _documentRenderedRaised = true;
        DocumentRenderVisualReady?.Invoke(this, EventArgs.Empty);
        DocumentRendered?.Invoke(this, EventArgs.Empty);
    }

    private void CompleteDocumentRevealReady()
    {
        if (_documentRevealReadyRaised
            || !_hasLoadedDocument
            || !_hasLayoutReady
            || !_postReadyEnhancementsComplete)
        {
            return;
        }

        CompleteDocumentRenderVisualReady();
        _documentRevealReadyRaised = true;
        _pendingRendererCacheFallbackLoads.Remove(_activeRevealRenderId);
        TraceDiagMs(
            "diag-gate",
            "document-reveal-ready",
            $"renderId={_activeRevealRenderId} requiresPostReady={_requiresPostReadyEnhancements}");
        DocumentRevealReady?.Invoke(this, EventArgs.Empty);
        CompleteDocumentFirstPaint();
    }

    private void CompleteDocumentFirstPaint()
    {
        if (_documentFirstPaintRaised
            || !_documentRevealReadyRaised
            || !_documentFirstPaintReceived)
        {
            return;
        }

        _documentFirstPaintRaised = true;
        TraceDiagMs(
            "diag-gate",
            "document-first-paint",
            $"renderId={_activeRevealRenderId}");
        DocumentFirstPaint?.Invoke(this, EventArgs.Empty);
    }

    internal static bool ShouldCompleteRenderForTesting(
        bool hasLoadedDocument,
        bool hasLayoutReady,
        bool hasMinimapState)
        => ShouldCompleteRender(hasLoadedDocument, hasLayoutReady, hasMinimapState);

    private static bool ShouldCompleteRender(
        bool hasLoadedDocument,
        bool hasLayoutReady,
        bool hasMinimapState)
        // hasMinimapState dropped from the gate 2026-05-19: in shell-mode the
        // renderer's minimap path is policy-gated (F-07), refresh-content-gated,
        // and reading-preferences-gated; the minimap-state message can post much
        // later than layout-ready (or never when conditions deny minimap show).
        // Holding DocumentRendered on it leaves slot.IsVisible=false forever —
        // exact regression observed 2026-05-19 06:32. Slot commits at layout-ready;
        // minimap reservation flows separately via MinimapStateChanged.
        => hasLoadedDocument && hasLayoutReady;

    private void HandleWidthDragMessage(JsonElement root)
    {
        if (!root.TryGetProperty("phase", out var phaseProperty)
            || !TryReadWidthDragPhase(SafeGetString(phaseProperty), out var phase))
        {
            return;
        }

        var deltaX = ReadDouble(root, "deltaX");
        if (!double.IsFinite(deltaX) || SysMath.Abs(deltaX) > 5000)
        {
            return;
        }

        // Gate host→renderer reading-preferences echo while a web-side width
        // drag is in flight. Renderer owns the visual preview locally; an echo
        // at ~60Hz per move costs an Avalonia layout + InvokeScript IPC + JSON
        // parse on every frame, observable as drag lag on heavy formula docs.
        // Phase End triggers one fresh SendReadingPreferences with the final
        // host-clamped maxWidth so the renderer reconciles.
        if (phase == ApplicateWebWidthDragPhase.Start)
        {
            _isWebWidthDragging = true;
        }
        else if (phase == ApplicateWebWidthDragPhase.End)
        {
            _isWebWidthDragging = false;
        }

        WidthDragRequested?.Invoke(this, new ApplicateWebWidthDragEventArgs(phase, deltaX));

        if (phase == ApplicateWebWidthDragPhase.End && _hasLoadedDocument)
        {
            SendReadingPreferences();
        }
    }

    private void HandleWheelMessage(JsonElement root)
    {
        if (TryReadWheelMessage(root, out var wheel) && wheel is not null)
        {
            WheelRequested?.Invoke(this, wheel);
        }
    }

    internal static bool TryReadWheelMessage(JsonElement root, out ApplicateWebWheelEventArgs? wheel)
    {
        wheel = null;
        if (!root.TryGetProperty("deltaY", out var deltaYProperty)
            || deltaYProperty.ValueKind != JsonValueKind.Number
            || !deltaYProperty.TryGetDouble(out var deltaY)
            || !double.IsFinite(deltaY)
            || SysMath.Abs(deltaY) > 10000)
        {
            return false;
        }

        var deltaMode = 0;
        if (root.TryGetProperty("deltaMode", out var deltaModeProperty)
            && (deltaModeProperty.ValueKind != JsonValueKind.Number
                || !deltaModeProperty.TryGetInt32(out deltaMode)
                || deltaMode is < 0 or > 2))
        {
            return false;
        }

        wheel = new ApplicateWebWheelEventArgs(deltaY, deltaMode);
        return true;
    }

    private async Task HandleLinkClickedAsync(JsonElement root)
    {
        if (!root.TryGetProperty("href", out var hrefProperty))
        {
            return;
        }

        var href = SafeGetString(hrefProperty);
        if (string.IsNullOrWhiteSpace(href))
        {
            return;
        }

        if (TryGetAnchor(href, out var anchor))
        {
            SendScrollTo(anchor);
            return;
        }

        // Relative-path links to local markdown/text files open as app tabs;
        // other existing local files are handed to the OS default app.
        if (TryResolveLocalLink(href, out var localTarget))
        {
            await HandleLocalLinkAsync(localTarget).ConfigureAwait(true);
            return;
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            return;
        }

        var launcher = TopLevel.GetTopLevel(this)?.Launcher;
        if (launcher is not null)
        {
            await launcher.LaunchUriAsync(uri).ConfigureAwait(true);
        }
    }

    internal static bool TryResolveLocalMarkdownLinkForTesting(
        string href,
        string? sourcePath,
        out string resolvedPath)
        => TryResolveLocalLinkForTesting(
            href,
            sourcePath,
            MarkdownLocalLinkKind.MarkdownDocument,
            out resolvedPath);

    internal static bool TryResolveLocalFileLinkForTesting(
        string href,
        string? sourcePath,
        out string resolvedPath)
        => TryResolveLocalLinkForTesting(
            href,
            sourcePath,
            MarkdownLocalLinkKind.ExternalFile,
            out resolvedPath);

    private bool TryResolveLocalLink(string href, out MarkdownLocalLinkTarget target)
        => MarkdownLocalLinkResolver.TryResolve(href, Source?.Path, File.Exists, out target);

    private static bool TryResolveLocalLinkForTesting(
        string href,
        string? sourcePath,
        MarkdownLocalLinkKind expectedKind,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!MarkdownLocalLinkResolver.TryResolve(href, sourcePath, File.Exists, out var target)
            || target.Kind != expectedKind)
        {
            return false;
        }

        resolvedPath = target.Path;
        return true;
    }

    private async Task HandleLocalLinkAsync(MarkdownLocalLinkTarget target)
    {
        if (target.Kind == MarkdownLocalLinkKind.MarkdownDocument)
        {
            var openDocs = App.Services?.GetService<Editing.IOpenDocumentsService>();
            if (openDocs is not null)
            {
                try
                {
                    await openDocs.OpenAsync(target.Path).ConfigureAwait(true);
                }
                catch (System.IO.IOException)
                {
                    // File moved or unreadable; surface nothing — user sees
                    // the click had no effect and can investigate manually.
                }
            }

            return;
        }

        await LaunchLocalFileAsync(target.Path).ConfigureAwait(true);
    }

    private async Task LaunchLocalFileAsync(string path)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        var file = await topLevel.StorageProvider.TryGetFileFromPathAsync(path).ConfigureAwait(true);
        if (file is null)
        {
            return;
        }

        await topLevel.Launcher.LaunchFileAsync(file).ConfigureAwait(true);
    }

    private void ApplyReadingPreferences()
    {
        // While a web-side width drag is active, the renderer owns the visual
        // preview locally (see widthHandleDragging guard at renderer.ts:856).
        // Echoing reading-preferences per drag move costs ~60Hz of host work
        // (Avalonia layout + InvokeScript + JSON parse). The End message
        // triggers a fresh SendReadingPreferences in HandleWidthDragMessage.
        if (_isWebWidthDragging && _hasLoadedDocument)
        {
            return;
        }
        if (!_hasLoadedDocument)
        {
            // Render not finished yet. Two cases:
            // - No render in flight: a live-preference change after an
            //   earlier source has been cleared. Kick a fresh render off.
            // - Render IS in flight: do not cancel it. The in-flight render
            //   will send the up-to-date AvailableContentWidth to the
            //   renderer in SendReadingPreferences on document-ready, so the
            //   user still sees content at the correct width. Cancelling
            //   would only thrash the layout pipeline without changing the
            //   final committed state.
            if (_renderCancellation is not null)
            {
                return;
            }
            if (Source is not null)
            {
                QueueRender();
            }

            return;
        }

        SendReadingPreferences();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_hasLoadedDocument)
        {
            SendThemeFromThemeVariantChange();
        }

        // Also theme the WebView2 NATIVE UI (context menu, print dialog) to
        // match the app theme; independent of the document theme above.
        TryApplyNativeUiColorScheme();
    }

    // Best-effort, read-only browser-process id for the mode-toggle
    // priority-boost WORKAROUND (ApplicateModeToggleRendererPriorityScope).
    // The scope resolves the browser process to its --type=renderer children and
    // bumps their OS priority for the bounded reveal-wait window. Root cause
    // (unfixed): Chromium's Idle-demotion of the hidden renderer under load; see
    // work-items/bugs/2026-07-21-mode-toggle-circular-hidden-renderer-wait.md.
    //
    // Null / unavailable COM state / disposal / access exceptions produce
    // "unavailable" and NEVER escape into the reveal transaction — an
    // unavailable id falls through to the shipped unbumped reveal.
    public int? WebViewBrowserProcessId
    {
        get
        {
            try
            {
                var core = _nativeUiCore;
                if (core is null)
                {
                    if (_webView.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle platformHandle
                        || platformHandle.CoreWebView2 == IntPtr.Zero)
                    {
                        return null;
                    }

                    core = Microsoft.Web.WebView2.Core.CoreWebView2.CreateFromComICoreWebView2(platformHandle.CoreWebView2);
                }

                var browserProcessId = core.BrowserProcessId;
                return browserProcessId == 0 ? null : (int)browserProcessId;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // Themes the WebView2 native UI surfaces (context menu, print dialog) via
    // the official managed SDK: wrap the native ICoreWebView2 pointer Avalonia
    // exposes as a raw nint (CreateFromComICoreWebView2) and set
    // Profile.PreferredColorScheme. Best-effort polish; the document theming
    // is separate and unaffected if this fails (e.g. an old WebView2 runtime
    // without Profile support).
    private void TryApplyNativeUiColorScheme()
    {
        try
        {
            if (_webView.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle platformHandle
                || platformHandle.CoreWebView2 == IntPtr.Zero)
            {
                return;
            }

            if (_nativeUiCore is null)
            {
                _nativeUiCore = Microsoft.Web.WebView2.Core.CoreWebView2.CreateFromComICoreWebView2(platformHandle.CoreWebView2);
                // H7: a WebView2 renderer/browser process crash mid-load would
                // otherwise leave the shell-ready TCS unresolved forever (a
                // permanent blank surface). ProcessFailed fires only on a real
                // crash, never on a healthy path, so it cannot false-fire.
                _nativeUiCore.ProcessFailed += OnCoreProcessFailed;
            }
            _nativeUiCore.Profile.PreferredColorScheme = GetThemeName() == "dark"
                ? Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Dark
                : Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Light;
        }
        catch (Exception ex)
        {
            TraceDiagMs("startup-webview", "native-ui-color-scheme-failed", $"reason={ex.GetType().Name}");
        }
    }

    // H7: recover from a WebView2 process crash instead of hanging blank. A
    // crash means the shell page can never post document-ready, so the
    // shell-ready TCS would stay pending forever and every awaiter would wait
    // indefinitely. Fault it so awaiters unblock + a later render re-navigates
    // (rather than re-awaiting a poisoned TCS), and surface the failure view.
    private void OnCoreProcessFailed(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedEventArgs e)
    {
        TraceDiagMs("pane-seq", "core-process-failed", $"kind={e.ProcessFailedKind}");
        // Same failure class as the nav-fail site, so it must use the same latch
        // idiom -- including the drop that lets the next navigation re-arm.
        //
        // The latch idiom alone is NOT enough after the shell has gone ready: the
        // latch is completed by then, so TryInvalidateShellReady no-ops and the
        // stale shell state survives the page. InvalidateShellForDeadPage owns
        // that case; it is gated on the kinds that actually kill the main frame
        // so a healthy shell is never torn down by an auto-recovering GPU or
        // utility process exit.
        var shellInvalidatedForDeadPage = false;
        var pendingShellReadyFaulted = false;
        if (ShouldInvalidateShellForProcessFailure(e.ProcessFailedKind))
        {
            TraceDiagMs(
                "pane-seq",
                "shell-invalidated-for-dead-page",
                $"kind={e.ProcessFailedKind}");
            InvalidateShellForDeadPage();
            shellInvalidatedForDeadPage = true;
        }
        else
        {
            // True only when a latch was still PENDING and has now been faulted,
            // i.e. somebody was waiting on a shell that will never go ready.
            pendingShellReadyFaulted = TryInvalidateShellReady();
        }

        var pendingRenderWorkFailed =
            FailPendingFullRenderRequestsForProcessFailure(e.ProcessFailedKind.ToString());

        if (ShouldRaiseFallbackForProcessFailure(
                shellInvalidatedForDeadPage,
                pendingShellReadyFaulted,
                pendingRenderWorkFailed))
        {
            FallbackRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            TraceDiagMs(
                "pane-seq",
                "core-process-failed-no-fallback",
                $"kind={e.ProcessFailedKind}");
        }
    }

    // Single owner of "does this process failure need the failure view?".
    //
    // The predicate is the OUTCOME of the failure, not the kind. That is the
    // idiom the other three FallbackRequested raise sites already use: the two
    // catch blocks raise because a render actually threw, and
    // TryFaultPendingShellReady raises only when TryInvalidateShellReady
    // reported that it really faulted a pending latch. This site was the only
    // one raising on the bare event, so a kind that broke nothing -- an
    // auto-recovering GPU/utility/sandbox/PPAPI exit, a subframe-only
    // FrameRenderProcessExited, or RenderProcessUnresponsive, which is not an
    // exit at all and repeats every few seconds on a merely busy machine --
    // surfaced a full failure view over a document that never stopped working.
    //
    // Kind-gating this directly would have been the wrong fix: it would have
    // swallowed a genuine pre-ready failure whose kind happens to be
    // auto-recovering but which nonetheless faulted a pending shell-ready latch
    // or aborted an in-flight export. Each term below names something that
    // measurably broke, so nothing currently surfaced is lost:
    //
    //   shellInvalidatedForDeadPage - the main frame died; the page is a corpse
    //                                 and the shell state was just torn down.
    //   pendingShellReadyFaulted    - awaiters were unblocked with false; the
    //                                 shell they waited for will never arrive.
    //   pendingRenderWorkFailed     - in-flight full-render / HTML-capture
    //                                 requests were completed as failed.
    //
    // All three false means the event changed nothing observable: the page is
    // alive, nobody was waiting, no work was aborted. Staying silent there is
    // the fix.
    private static bool ShouldRaiseFallbackForProcessFailure(
        bool shellInvalidatedForDeadPage,
        bool pendingShellReadyFaulted,
        bool pendingRenderWorkFailed)
        => shellInvalidatedForDeadPage || pendingShellReadyFaulted || pendingRenderWorkFailed;

    // Test seam mirroring OnCoreProcessFailed's composition across the WebView2
    // SDK boundary (the test project cannot reference the SDK, so the kind
    // crosses as its enum NAME). shellReadyLatchPending models whether
    // TryInvalidateShellReady would find a pending latch to fault; the fatal
    // branch does not consult it because InvalidateShellForDeadPage runs
    // instead. Pairs with IsKnownProcessFailureKindForTesting so a misspelled
    // name cannot silently pass as "no fallback".
    internal static bool ShouldRaiseFallbackForProcessFailureForTesting(
        string kindName,
        bool shellReadyLatchPending,
        bool pendingRenderWorkFailed)
    {
        if (!Enum.TryParse<Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind>(
                kindName,
                out var kind))
        {
            return false;
        }

        var fatal = ShouldInvalidateShellForProcessFailure(kind);
        return ShouldRaiseFallbackForProcessFailure(
            shellInvalidatedForDeadPage: fatal,
            pendingShellReadyFaulted: !fatal && shellReadyLatchPending,
            pendingRenderWorkFailed: pendingRenderWorkFailed);
    }

    private void SendThemeFromThemeVariantChange()
    {
        var theme = GetThemeName();
        var now = Stopwatch.GetTimestamp();
        if (IsDuplicateThemePostWithinWindow(
                theme,
                _lastPostedTheme,
                _lastPostedThemeTimestamp > 0
                    ? Stopwatch.GetElapsedTime(_lastPostedThemeTimestamp, now)
                    : TimeSpan.MaxValue,
                DuplicateThemePostWindow))
        {
            ApplicateTrace.Diag(
                "perf-msg",
                "send-theme suppressed=true",
                $"reason=duplicate-theme-burst theme={theme}");
            return;
        }

        SendTheme(theme, now);
    }

    private void SendTheme()
    {
        SendTheme(GetThemeName(), Stopwatch.GetTimestamp());
    }

    private void SendTheme(string theme, long timestamp)
    {
        var requestId = ++_themeRequestSequence;
        _lastPostedTheme = theme;
        _lastPostedThemeTimestamp = timestamp;
        ThemeChangeSent?.Invoke(this, new ApplicateWebThemeChangeSentEventArgs(theme, requestId));
        PostRendererMessage(new { type = "theme", theme, requestId });
    }

    internal static bool IsDuplicateThemePostWithinWindow(
        string theme,
        string? lastTheme,
        TimeSpan elapsedSinceLastPost,
        TimeSpan duplicateWindow)
        => theme.Equals(lastTheme, StringComparison.Ordinal)
           && elapsedSinceLastPost >= TimeSpan.Zero
           && elapsedSinceLastPost <= duplicateWindow;

    private string GetThemeName()
    {
        // Empirically verified 2026-05-19 via DIAG-THEME trace:
        // `ActualThemeVariant` becomes NULL whenever the View is briefly
        // orphaned from the visual tree — specifically during the
        // BeginIntentionalReparent block in ApplicateSharedWebViewHost.
        // AttachTo where Children.Remove + Children.Add transit the View
        // out of and back into a parented state. Each such transient
        // null fires ActualThemeVariantChanged → OnThemeChanged →
        // SendTheme. Without this fallback, the null-variant arm hits
        // the "light" branch below, which is then written by the
        // renderer as `documentElement.dataset.theme = "light"`. The
        // renderer's `renderer.css` intentionally maps `:root` defaults
        // to the cream Light palette (`--mm-document-background:
        // #fcfaf6`) — there is no `[data-theme="light"]` override,
        // because "light" IS root. Result: a classic-white user sees a
        // cream flash on every edit/reading toggle. Fix: when this
        // View's inherited ActualThemeVariant is unresolved (null
        // during reparent transit), fall back to the application-level
        // ActualThemeVariant, which the trace confirmed remains stable
        // at `ClassicWhite` throughout the reparent window.
        var variant = ActualThemeVariant
            ?? Avalonia.Application.Current?.ActualThemeVariant;
        return variant == ThemeVariant.Dark
            ? "dark"
            : ReadingPreferences.LightPalette == LightPaletteMode.White
                || Equals(variant?.Key, AvaloniaThemeService.ClassicWhiteThemeVariantKey)
                ? "classic-white"
                : "light";
    }

    internal static string ApplyInitialThemeForTesting(string html, string theme)
        => ApplyInitialTheme(html, theme);

    private static string ApplyInitialTheme(string html, string theme)
    {
        var normalizedTheme = NormalizeRendererThemeName(theme);
        if (html.Contains("data-theme=", StringComparison.Ordinal))
        {
            return html;
        }

        const string htmlTag = "<html";
        var htmlTagIndex = html.IndexOf(htmlTag, StringComparison.Ordinal);
        if (htmlTagIndex < 0)
        {
            return html;
        }

        return html.Insert(htmlTagIndex + htmlTag.Length, $" data-theme=\"{normalizedTheme}\"");
    }

    private static string NormalizeRendererThemeName(string theme)
        => theme.Equals("dark", StringComparison.OrdinalIgnoreCase)
            ? "dark"
            : theme.Equals("classic-white", StringComparison.OrdinalIgnoreCase)
                ? "classic-white"
                : "light";

    private void SendReadingPreferences()
    {
        // Note: do NOT reset _hasLayoutReady / _hasMinimapState here. Callers that
        // need to await a fresh renderer ack (initial document-ready handler at
        // line 357) call BeginAwaitingLayoutReady() explicitly. Live preference
        // updates (font size, width drag, chrome toggle) must not invalidate
        // readiness — otherwise the renderer is forced to re-emit layout-ready
        // and minimap-state on every drag delta, causing visible lag.
        PostRendererMessage(BuildReadingPreferencesMessage());
    }

    // DRIFT-1 (design H2): reading-preferences carries preference fields ONLY.
    // The renderer self-measures the viewport (window.innerWidth/innerHeight) and
    // the TS `reading-preferences` type never declared viewportWidth/Height, so
    // they were dead payload on this message. The host-measured viewport belongs
    // solely to mode-settle-probe (its viewport-ready gate consumes it) — see
    // BuildModeSettleProbeMessage. Do NOT re-add viewport here.
    internal object BuildReadingPreferencesMessage()
    {
        var maxWidth = double.IsFinite(AvailableContentWidth) && AvailableContentWidth > 0
            ? AvailableContentWidth
            : ReadingPreferences.ContentWidth;
        return new
        {
            type = "reading-preferences",
            fontFamily = ReadingPreferences.FontFamily.ToString().ToLowerInvariant(),
            fontSize = ReadingPreferences.FontSize,
            lineHeight = ReadingPreferences.LineHeight,
            maxWidth,
            // F-06 fix: host's clamp floor sourced from the canonical
            // owner (ApplicateDocumentLayout). Renderer uses this to limit
            // drag preview so it doesn't go below where host will clamp on
            // echo; without it, drag visually pulls to renderer-local min
            // (200) but host re-clamps, snapping the document wider on
            // release. Previous reference (ApplicateViewerView.MinManualContentWidth)
            // inverted the dependency direction: a shared lower layer was
            // reading a constant from one specific consumer slot.
            minMaxWidth = ApplicateDocumentLayout.MinManualContentWidth,
            minimapMode = ReadingPreferences.DocumentMinimapMode.ToString().ToLowerInvariant(),
            viewerChromeEnabled = ViewerChromeEnabled,
            documentScrollEnabled = DocumentScrollEnabled,
            wheelProxyEnabled = WheelProxyEnabled,
            widthResizerVisibility = ToRendererWidthResizerVisibility(ReadingPreferences.WidthResizerVisibility)
        };
    }

    // Mode-settle probe = reading preferences + host-measured viewport. This is
    // the SINGLE owner of "the probe carries the viewport": the renderer's
    // viewport-ready gate (isModeSettleViewportReady) fails OPEN when viewport is
    // absent, so this message MUST keep viewportWidth/Height or the one-frame-
    // wrong-width reveal flash returns. When transactional (generation > 0) it
    // additionally carries the generation and the frame-wait skip. Both variants
    // keep the viewport payload byte-identical to the pre-split shared builder.
    internal object BuildModeSettleProbeMessage(long transactionGeneration = 0, bool skipFrameWait = false)
    {
        var maxWidth = double.IsFinite(AvailableContentWidth) && AvailableContentWidth > 0
            ? AvailableContentWidth
            : ReadingPreferences.ContentWidth;
        if (transactionGeneration <= 0)
        {
            return new
            {
                type = "mode-settle-probe",
                fontFamily = ReadingPreferences.FontFamily.ToString().ToLowerInvariant(),
                fontSize = ReadingPreferences.FontSize,
                lineHeight = ReadingPreferences.LineHeight,
                maxWidth,
                minMaxWidth = ApplicateDocumentLayout.MinManualContentWidth,
                minimapMode = ReadingPreferences.DocumentMinimapMode.ToString().ToLowerInvariant(),
                viewerChromeEnabled = ViewerChromeEnabled,
                documentScrollEnabled = DocumentScrollEnabled,
                wheelProxyEnabled = WheelProxyEnabled,
                widthResizerVisibility = ToRendererWidthResizerVisibility(ReadingPreferences.WidthResizerVisibility),
                viewportWidth = _webView.Bounds.Width,
                viewportHeight = _webView.Bounds.Height
            };
        }

        return new
        {
            type = "mode-settle-probe",
            fontFamily = ReadingPreferences.FontFamily.ToString().ToLowerInvariant(),
            fontSize = ReadingPreferences.FontSize,
            lineHeight = ReadingPreferences.LineHeight,
            maxWidth,
            minMaxWidth = ApplicateDocumentLayout.MinManualContentWidth,
            minimapMode = ReadingPreferences.DocumentMinimapMode.ToString().ToLowerInvariant(),
            viewerChromeEnabled = ViewerChromeEnabled,
            documentScrollEnabled = DocumentScrollEnabled,
            wheelProxyEnabled = WheelProxyEnabled,
            widthResizerVisibility = ToRendererWidthResizerVisibility(ReadingPreferences.WidthResizerVisibility),
            viewportWidth = _webView.Bounds.Width,
            viewportHeight = _webView.Bounds.Height,
            transactionGeneration,
            skipFrameWait
        };
    }

    private void BeginAwaitingLayoutReady()
    {
        _awaitingLayoutReady = true;
        _hasLayoutReady = false;
        _hasMinimapState = false;
    }

    internal static string ToRendererWidthResizerVisibility(WidthResizerVisibility visibility)
        => visibility == WidthResizerVisibility.Always ? "always" : "on-hover";

    private void SendMinimapPolicy() => PostRendererMessage(BuildMinimapPolicyMessage());

    // Extracted so the nested minimapPolicy{} wire shape is independently
    // serializable by IpcContractTests' recursive descriptor walk (terra
    // revision 1 — a stray key inside minimapPolicy must go RED). Identical
    // anonymous object as before.
    internal object BuildMinimapPolicyMessage()
        => new
        {
            type = "minimap-policy",
            minimapPolicy = new
            {
                minHostWidth = ApplicateDocumentMinimapBuildPolicy.MinHostWidth,
                minScrollableViewportRatio = ApplicateDocumentMinimapBuildPolicy.MinScrollableViewportRatio,
                maxDetailedDocumentHeight = ApplicateDocumentMinimapBuildPolicy.MaxDetailedDocumentHeight
            }
        };

    private void SendScrollTo(string anchor)
    {
        PostRendererMessage(new { type = "scroll-to", anchor });
    }

    public void SetHostScrollbarMode(bool active)
    {
        PostRendererMessage(new { type = "host-scrollbar", active });
    }

    /// <summary>
    /// Send a one-shot <c>mode-settle-probe</c> to the renderer. The renderer
    /// schedules two requestAnimationFrame ticks (so CSS reflow on any new
    /// slot bounds has propagated and one paint has happened) and posts back
    /// <c>mode-toggle-settled</c>, which surfaces here as the
    /// <see cref="ModeToggleSettled"/> event. The shared host pairs this with
    /// a short timeout fallback so a dropped ack never hangs the toggle.
    /// Safe to call before any user document is loaded — the renderer still
    /// honours the probe and returns after the two rAFs.
    /// </summary>
    internal void RequestModeToggleSettleProbe()
    {
        TraceDiagMs("pane-seq", "host-revealgate-probe-sent");
        // Carry the same preference payload as a live preference update. C#
        // posts host messages through asynchronous WebView2 script calls, so
        // the settle probe must be self-contained: even if the prior
        // reading-preferences message is still crossing that boundary, the
        // renderer applies these values synchronously before ACKing reveal.
        PostRendererMessage(BuildModeSettleProbeMessage());
    }

    internal void RequestModeToggleSettleProbe(long transactionGeneration, bool skipFrameWait = false)
    {
        if (transactionGeneration <= 0)
        {
            RequestModeToggleSettleProbe();
            return;
        }

        TraceDiagMs(
            "pane-seq",
            "host-transaction-settle-probe-sent",
            $"transactionGeneration={transactionGeneration} skipFrameWait={skipFrameWait}");
        PostRendererMessage(BuildModeSettleProbeMessage(transactionGeneration, skipFrameWait));
    }

    internal void RequestMinimapSettleProbe(long transactionGeneration)
    {
        if (transactionGeneration <= 0)
        {
            return;
        }

        PostRendererMessage(new { type = "minimap-settle-probe", transactionGeneration });
    }

    public void ScrollToProgress(double progressPercent)
    {
        var progress = double.IsFinite(progressPercent)
            ? SysMath.Clamp(progressPercent, 0, 100)
            : 0;
        PostRendererMessage(new { type = "scroll-to-progress", progressPercent = progress });
    }

    internal void ResetHostShortcutsForModeSwitch()
        => PostRendererMessage(new { type = "host-shortcuts-reset" });

    /// <summary>
    /// In-place update channel (task-toggle commit): silently move Source to
    /// the committed content WITHOUT queuing a render — the rendered DOM
    /// already shows this state and UpdateInputs dedups by value, so a normal
    /// property publish would cold-re-render + reset scroll for nothing. Two
    /// legs share this entry: a reading-mode commit carries the just-written
    /// DISK content; an edit-mode commit carries the just-flipped BUFFER
    /// content (unsaved — the user still owns the save). Also
    /// invalidates the renderer's processed-document cache key so a later
    /// tab-away cannot store the optimistically-flipped DOM under the OLD
    /// content-hash key (cache poisoning) — the next tab-return does a full
    /// truthful render instead.
    /// </summary>
    internal void CommitInPlaceSourceSwap(MarkdownSource source)
    {
        if (!_hasLoadedDocument
            || _awaitingLayoutReady
            || Source is null
            || !string.Equals(Source.Path, source.Path, StringComparison.OrdinalIgnoreCase))
        {
            // Render in flight or a different document: skip; the next real
            // render self-heals from disk.
            return;
        }

        _isUpdatingInputs = true;
        try
        {
            Source = source;
        }
        finally
        {
            _isUpdatingInputs = false;
        }

        PostRendererMessage(new { type = "invalidate-document-cache-key" });
    }

    /// <summary>
    /// Re-render a loaded document from a replacement in-memory source without
    /// changing document identity. Unlike <see cref="CommitInPlaceSourceSwap"/>,
    /// this is used when discard restores the persisted baseline and the DOM was
    /// never patched to that content; assigning <see cref="Source"/> therefore
    /// intentionally queues a full renderer update.
    /// </summary>
    internal void RefreshInPlaceSource(MarkdownSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_hasLoadedDocument
            || Source is null
            || !string.Equals(Source.Path, source.Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Source = source;
    }

    private long? ActiveRendererPatchRenderId
        => _activeRevealRenderId > 0 ? _activeRevealRenderId : null;

    /// <summary>
    /// Surgical single-checkbox revert (task-toggle refusal with unchanged
    /// disk): set the addressed checkbox back without any render or scroll
    /// motion. A programmatic .checked assignment fires no change event, so
    /// this cannot loop back into task-toggle.
    /// </summary>
    internal void SetTaskCheckboxState(int line, bool isChecked, string expectedPath)
    {
        // Document-identity guard, symmetric with CommitInPlaceSourceSwap: a
        // revert message that was posted for one document must not flip a line
        // on a since-switched document sharing this host. An empty expectedPath
        // (untitled/draft) matches only an untitled Source.
        if (!_hasLoadedDocument
            || !string.Equals(Source?.Path ?? string.Empty, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PostRendererMessage(BuildTaskCheckboxStateMessage(line, isChecked, ActiveRendererPatchRenderId));
    }

    internal static object BuildTaskCheckboxStateMessage(int line, bool isChecked, long? renderId = null)
        => renderId is > 0
            ? new { type = "set-task-checkbox", line, @checked = isChecked, renderId = renderId.Value }
            : new { type = "set-task-checkbox", line, @checked = isChecked };

    internal void SetTableCellText(int line, int cellIndex, string text, string key, bool raw = false)
        => SetTableCellText(line, cellIndex, text, key, Source?.Path ?? string.Empty, raw);

    internal void SetTableCellText(int line, int cellIndex, string text, string key, string expectedPath, bool raw = false)
    {
        if (!_hasLoadedDocument
            || _awaitingLayoutReady
            || line < 0
            || cellIndex < 0
            || text is null
            || string.IsNullOrEmpty(key)
            || !string.Equals(Source?.Path ?? string.Empty, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!raw)
        {
            PostRendererMessage(BuildTableCellUpdatedSuccessMessage(
                line,
                cellIndex,
                text,
                key,
                renderId: ActiveRendererPatchRenderId));
            return;
        }

        // RAW settle: `text` is the cell's markdown, and the renderer owns no
        // markdown parser, so writing it as text would leave `$x^2$` on screen.
        // Render the fragment here — the single HTML owner — and acknowledge with
        // it so the cell lands RE-RENDERED without a cold document re-render.
        _ = SetRawTableCellAsync(line, cellIndex, text, key, expectedPath, ActiveRendererPatchRenderId);
    }

    private async Task SetRawTableCellAsync(
        int line,
        int cellIndex,
        string rawCellMarkdown,
        string key,
        string expectedPath,
        long? renderId)
    {
        string? html = null;
        try
        {
            html = await _renderer
                .RenderTableCellHtmlAsync(rawCellMarkdown, ImageSourceResolver, CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Fragment render failed: still ACKNOWLEDGE, without html. The commit is
            // already settled in the buffer, so swallowing the reply would strand the
            // renderer's submit latch; a text-only settle degrades to visible markdown
            // and self-heals on the next full render.
            ApplicateTrace.ModeToggle(
                $"Web.SetRawTableCell fragment-render-failed line={line} cell={cellIndex} ex={exception.GetType().Name}");
        }

        // The document may have changed while the fragment rendered.
        if (!_hasLoadedDocument
            || _awaitingLayoutReady
            || !string.Equals(Source?.Path ?? string.Empty, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PostRendererMessage(BuildTableCellUpdatedSuccessMessage(
            line,
            cellIndex,
            rawCellMarkdown,
            key,
            html,
            renderId));
    }

    internal void RejectTableCellEdit(int line, int cellIndex, string expectedPath, bool busy = false)
    {
        if (!_hasLoadedDocument
            || _awaitingLayoutReady
            || line < 0
            || cellIndex < 0
            || !string.Equals(Source?.Path ?? string.Empty, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PostRendererMessage(BuildTableCellUpdatedFailureMessage(
            line,
            cellIndex,
            busy,
            ActiveRendererPatchRenderId));
    }

    // `html` is present ONLY for a raw (rich-cell) settle, where `text` is the
    // cell's markdown and the renderer needs the rendered fragment to display.
    // A literal settle keeps the original two shapes byte-for-byte.
    internal static object BuildTableCellUpdatedSuccessMessage(
        int line,
        int cellIndex,
        string text,
        string key,
        string? html = null,
        long? renderId = null)
    {
        if (html is null)
        {
            return renderId is > 0
                ? new
                {
                    type = "table-cell-updated",
                    line,
                    cellIndex,
                    ok = true,
                    text,
                    key,
                    renderId = renderId.Value,
                }
                : new
                {
                    type = "table-cell-updated",
                    line,
                    cellIndex,
                    ok = true,
                    text,
                    key,
                };
        }

        return renderId is > 0
            ? new
            {
                type = "table-cell-updated",
                line,
                cellIndex,
                ok = true,
                text,
                key,
                html,
                renderId = renderId.Value,
            }
            : new
            {
                type = "table-cell-updated",
                line,
                cellIndex,
                ok = true,
                text,
                key,
                html,
            };
    }

    internal static object BuildTableCellUpdatedFailureMessage(
        int line,
        int cellIndex,
        bool busy = false,
        long? renderId = null)
    {
        if (busy)
        {
            return renderId is > 0
                ? new
                {
                    type = "table-cell-updated",
                    line,
                    cellIndex,
                    ok = false,
                    // BUSY (serializer mid-commit): tells the renderer to KEEP the
                    // user's typed text so a re-blur retries, instead of restoring
                    // the pre-edit stash (which would silently drop the edit).
                    reason = "busy",
                    renderId = renderId.Value,
                }
                : new
                {
                    type = "table-cell-updated",
                    line,
                    cellIndex,
                    ok = false,
                    reason = "busy",
                };
        }

        return renderId is > 0
            ? new
            {
                type = "table-cell-updated",
                line,
                cellIndex,
                ok = false,
                renderId = renderId.Value,
            }
            : new
            {
                type = "table-cell-updated",
                line,
                cellIndex,
                ok = false,
            };
    }

    private void PostRendererMessage(object message)
    {
        var payload = JsonSerializer.Serialize(message);
        var isModeSettleProbe = payload.Contains("\"type\":\"mode-settle-probe\"", StringComparison.Ordinal);
        var postStart = isModeSettleProbe ? Stopwatch.GetTimestamp() : 0;
        if (TryPostRendererMessageNative(payload))
        {
            if (isModeSettleProbe)
            {
                TraceDiagMs(
                    "pane-seq",
                    "host-renderer-message-native-post-end",
                    $"elapsedMs={Stopwatch.GetElapsedTime(postStart).TotalMilliseconds:F2}");
            }

            return;
        }

        if (isModeSettleProbe)
        {
            TraceDiagMs(
                "pane-seq",
                "host-renderer-message-fallback-invoke",
                $"elapsedMs={Stopwatch.GetElapsedTime(postStart).TotalMilliseconds:F2}");
        }

        _ = InvokeRendererAsync($"window.postMessage({payload},'*');");
    }

    private bool TryPostRendererMessageNative(string payload)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (_webView.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle platformHandle
            || platformHandle.CoreWebView2 == IntPtr.Zero)
        {
            return false;
        }

        var isModeSettleProbe = payload.Contains("\"type\":\"mode-settle-probe\"", StringComparison.Ordinal);
        try
        {
            InvokeCoreWebView2PostWebMessageAsJson(platformHandle.CoreWebView2, payload);
            return true;
        }
        catch (Exception ex)
        {
            if (isModeSettleProbe)
            {
                TraceDiagMs(
                    "pane-seq",
                    "host-renderer-message-native-post-failed",
                    $"reason={ex.GetType().Name}");
            }

            return false;
        }
    }

    private static int ResolveCoreWebView2PostWebMessageAsJsonVtableSlot()
    {
        var interopType = typeof(NativeWebView).Assembly.GetType(CoreWebView2InteropTypeName);
        if (interopType is null)
        {
            return -1;
        }

        var memberIndex = ResolveCoreWebView2PostWebMessageAsJsonMemberIndex(interopType);
        return memberIndex < 0 ? -1 : IUnknownVtableSlotCount + memberIndex;
    }

    private static int ResolveCoreWebView2PostWebMessageAsJsonMemberIndex(Type interopType)
    {
        var methods = interopType.GetMethods();
        Array.Sort(methods, static (left, right) => left.MetadataToken.CompareTo(right.MetadataToken));
        for (var index = 0; index < methods.Length; index++)
        {
            if (methods[index].Name.Equals("PostWebMessageAsJson", StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static void InvokeCoreWebView2PostWebMessageAsJson(IntPtr coreWebView2, string payload)
    {
        if (CoreWebView2PostWebMessageAsJsonVtableSlot < IUnknownVtableSlotCount)
        {
            throw new InvalidOperationException("CoreWebView2 PostWebMessageAsJson vtable slot was not resolved.");
        }

        var vtable = Marshal.ReadIntPtr(coreWebView2);
        var entry = Marshal.ReadIntPtr(
            vtable,
            CoreWebView2PostWebMessageAsJsonVtableSlot * IntPtr.Size);
        if (entry == IntPtr.Zero)
        {
            throw new InvalidOperationException("CoreWebView2 PostWebMessageAsJson vtable entry is null.");
        }

        var postWebMessageAsJson = Marshal.GetDelegateForFunctionPointer<CoreWebView2PostWebMessageAsJsonDelegate>(entry);
        var hresult = postWebMessageAsJson(coreWebView2, payload);
        if (hresult < 0)
        {
            Marshal.ThrowExceptionForHR(hresult);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CoreWebView2PostWebMessageAsJsonDelegate(
        IntPtr coreWebView2,
        [MarshalAs(UnmanagedType.LPWStr)] string webMessageAsJson);

    private async Task InvokeRendererAsync(string script)
    {
        try
        {
            await _webView.InvokeScript(script).ConfigureAwait(true);
        }
        catch
        {
            // Script invocation is best-effort; a failed message should not tear down the native shell.
        }
    }

    private static bool TryGetAnchor(string href, out string anchor)
    {
        if (MarkdownHeadingAnchorSlugger.TryNormalizeFragment(href, out anchor))
        {
            return true;
        }

        if (Uri.TryCreate(href, UriKind.Absolute, out var uri)
            && uri.Fragment.Length > 1
            && uri.Scheme.Equals("applicate-renderer", StringComparison.OrdinalIgnoreCase))
        {
            return MarkdownHeadingAnchorSlugger.TryNormalizeFragment(uri.Fragment, out anchor);
        }

        anchor = string.Empty;
        return false;
    }

    private static double ReadDouble(JsonElement root, string name)
        => root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : 0;

    private static bool ReadBoolean(JsonElement root, string name)
        => root.TryGetProperty(name, out var property)
           && property.ValueKind is JsonValueKind.True or JsonValueKind.False
           && property.GetBoolean();

    private static bool TryReadWidthDragPhase(string? phase, out ApplicateWebWidthDragPhase result)
    {
        result = phase switch
        {
            "start" => ApplicateWebWidthDragPhase.Start,
            "move" => ApplicateWebWidthDragPhase.Move,
            "end" => ApplicateWebWidthDragPhase.End,
            _ => default
        };
        return phase is "start" or "move" or "end";
    }

    internal static string GetWebViewUserDataFolder()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrWhiteSpace(localAppData) ? Path.GetTempPath() : localAppData;
        return Path.Combine(root, "MarkMello", "Applicate", "WebView2");
    }

    // The one alternate. Deliberately rooted at the temp path and given a
    // DISTINCT leaf so it can never collide with the primary — including in
    // the branch above where LocalApplicationData is empty and the primary is
    // ALREADY temp-rooted. A colliding alternate would be worse than none:
    // Avalonia's environment cache is keyed on the folder (see the comment on
    // WebViewUserDataFolderDecision), so re-offering the same folder is a
    // guaranteed no-op that would still read as a working fallback.
    internal static string GetAlternateWebViewUserDataFolder()
        => Path.Combine(Path.GetTempPath(), "MarkMello", "Applicate", "WebView2Alternate");

    /// <summary>
    /// Picks the WebView2 user-data folder, resolved ONCE per process.
    ///
    /// Once, not per call, because the folder is already a process-global
    /// decision whether we treat it as one or not: Avalonia's
    /// <c>CoreWebView2Environment.s_environments</c> is a process-wide
    /// dictionary keyed by an options tuple whose equality includes
    /// <c>UserDataFolder</c> (verified against Avalonia.Controls.WebView
    /// 12.0.1). This process stands up TWO <c>ApplicateSharedWebViewHost</c>
    /// instances and <c>OnEnvironmentRequested</c> fires once per host — and
    /// again on reparent, and again for the WebView1 fallback args. Resolving
    /// per call would let one transient probe failure hand the two hosts
    /// DIFFERENT folders, which is not a degraded startup but a second browser
    /// environment. One immutable decision keeps both hosts together.
    ///
    /// Immutable and computed once, so this is not process-global mutable
    /// state; it is the composition-root-owned resolution of an input that is
    /// constant for the process lifetime.
    /// </summary>
    private static readonly Lazy<ApplicateWebViewUserDataFolderDecision> WebViewUserDataFolderDecision =
        new(
            static () => ResolveWebViewUserDataFolder(
                GetWebViewUserDataFolder(),
                GetAlternateWebViewUserDataFolder()),
            LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Validates the user-data folder BEFORE it is assigned, and falls back to
    /// one alternate rather than reporting a failure.
    ///
    /// WHY PREVENTION AND NOT DETECTION. Three confirmed stimuli make
    /// CoreWebView2 environment creation fail when the folder is assigned
    /// blind: the path already exists AS A FILE, its PARENT exists as a file,
    /// or the drive does not exist. Those failures do not share a shape. One
    /// faults loudly in about 150 ms; the other hangs — the browser host
    /// process starts, fails to register its COM class object and never exits,
    /// so the environment's completion handler is never invoked and startup
    /// stalls with no exception, no event and no record on any channel.
    /// Validating removes the stimulus instead of observing the consequence,
    /// which is what makes it immune to that nondeterminism: it does not have
    /// to guess which shape the failure will take. A detector would have to
    /// decide from inside the process whether a signal that DOES sometimes
    /// arrive is never going to — and a signal that sometimes arrives is a
    /// race, not a decidable question (work-items/decisions/
    /// 2026-08-04-no-timers-law-arrival-impossibility-criterion.md).
    ///
    /// Measured 2026-08-04 on Windows 11: <c>Directory.CreateDirectory</c> plus
    /// a trial write turns every stimulus into a SYNCHRONOUS typed exception in
    /// under 7 ms — path-is-a-file and parent-is-a-file give
    /// <c>IOException</c> 0x800700B7, a missing drive gives
    /// <c>DirectoryNotFoundException</c> 0x80070003, and a denied folder gives
    /// <c>UnauthorizedAccessException</c> 0x80070005 (that fourth one faults
    /// loudly rather than hanging, and is covered here as a free side effect).
    ///
    /// ONLY FORWARD. This cannot add a way for startup to fail. If neither
    /// candidate validates it returns the PRIMARY — exactly what the previous
    /// code assigned unconditionally — so every path either improves on the old
    /// behaviour or reproduces it. Nothing here throws.
    /// </summary>
    internal static ApplicateWebViewUserDataFolderDecision ResolveWebViewUserDataFolder(
        string primaryFolder,
        string alternateFolder)
    {
        if (TryPrepareWebViewUserDataFolder(primaryFolder, out var primaryFailure))
        {
            return new ApplicateWebViewUserDataFolderDecision(
                primaryFolder,
                ApplicateWebViewUserDataFolderOutcome.Primary,
                Detail: string.Empty);
        }

        if (TryPrepareWebViewUserDataFolder(alternateFolder, out var alternateFailure))
        {
            return new ApplicateWebViewUserDataFolderDecision(
                alternateFolder,
                ApplicateWebViewUserDataFolderOutcome.Alternate,
                Detail: $"primary={primaryFailure}");
        }

        return new ApplicateWebViewUserDataFolderDecision(
            primaryFolder,
            ApplicateWebViewUserDataFolderOutcome.NoUsableCandidate,
            Detail: $"primary={primaryFailure} alternate={alternateFailure}");
    }

    /// <summary>
    /// True when WebView2 can be expected to stand a profile up in
    /// <paramref name="folder"/>. Never throws.
    /// </summary>
    internal static bool TryPrepareWebViewUserDataFolder(string folder, out string failure)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                failure = "EmptyPath";
                return false;
            }

            Directory.CreateDirectory(folder);

            // CreateDirectory succeeding is NOT sufficient. It establishes that
            // the path resolves to a directory, not that a profile can be
            // written into it; the trial write is what covers a denied or
            // read-only location. It is also the WEAKER of the two demands —
            // anything that fails this one-byte write would certainly fail for
            // the browser host, so this cannot reject a folder WebView2 would
            // have accepted for permission reasons.
            //
            // The probe name carries the process id, not a fixed literal: two
            // app processes starting together would otherwise collide on one
            // path, and the loser's sharing violation would send it to the
            // alternate folder for no real reason. Keying on the pid keeps the
            // name set bounded (a crashed startup leaves at most one stale
            // one-byte file, overwritten on the next run with that pid) rather
            // than accumulating one per launch as a GUID would.
            var probe = Path.Combine(folder, $".applicate-write-probe-{Environment.ProcessId}");
            File.WriteAllBytes(probe, [0]);
            File.Delete(probe);

            failure = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            // Deliberately broad, and that is the point rather than a shortcut.
            // The measured shapes are IOException, DirectoryNotFoundException
            // and UnauthorizedAccessException, but the CALLER's contract is
            // "never throw on the startup path" (see OnEnvironmentRequested),
            // so no exception type may be load-bearing here — a type this list
            // missed would propagate out of an event handler and convert a
            // sometimes-working launch into an always-failing one. The type is
            // reported instead of caught by name.
            failure = $"{ex.GetType().Name}:0x{ex.HResult:X8}";
            return false;
        }
    }

    private static async Task<string> WriteGeneratedDocumentAsync(string html, CancellationToken cancellationToken)
    {
        var folder = GetGeneratedDocumentFolder();
        Directory.CreateDirectory(folder);
        CleanupOldGeneratedDocuments(folder);

        var path = Path.Combine(folder, $"document-{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(path, html, Encoding.UTF8, cancellationToken).ConfigureAwait(true);
        return path;
    }

    private static string GetGeneratedDocumentFolder()
        => Path.Combine(Path.GetTempPath(), "MarkMello", "Applicate", "GeneratedWebDocuments");

    private static void CleanupOldGeneratedDocuments(string folder)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var path in Directory.EnumerateFiles(folder, "document-*.html"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    DeleteGeneratedDocument(path);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void DeleteCurrentGeneratedDocument()
    {
        DeleteGeneratedDocument(_currentGeneratedDocumentPath);
        _currentGeneratedDocumentPath = null;
    }

    private static void DeleteGeneratedDocument(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void OnWebViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.F5
            || (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is Key.R or Key.L)
            || e.Key == Key.BrowserBack
            || e.Key == Key.BrowserForward)
        {
            e.Handled = true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CompleteAllPendingFullRenderRequests(new ApplicateFullRenderResult(ApplicateFullRenderStatus.Disposed));
        CompleteAllPendingRenderedHtmlCaptures(new ApplicateRenderedHtmlCaptureResult(
            ExportStatus.Faulted,
            FailureId: "HTMLX-DISPOSED",
            Reason: "HTMLX-DISPOSED"));
        _fullRenderDisposalCompletion.TrySetResult(null);
        if (_nativeUiCore is not null)
        {
            _nativeUiCore.ProcessFailed -= OnCoreProcessFailed;
            _nativeUiCore = null;
        }
        CancelRender();
        DeleteCurrentGeneratedDocument();
        _webView.EnvironmentRequested -= OnEnvironmentRequested;
        _webView.AdapterCreated -= OnAdapterCreated;
        _webView.NavigationStarted -= OnNavigationStarted;
        _webView.NavigationCompleted -= OnNavigationCompleted;
        _webView.NewWindowRequested -= OnNewWindowRequested;
        _webView.WebMessageReceived -= OnWebMessageReceived;
        ActualThemeVariantChanged -= OnThemeChanged;
        RemoveHandler(KeyDownEvent, OnWebViewKeyDown);
        GC.SuppressFinalize(this);
    }

    private static class NativeMethods
    {
        public const int SwHide = 0;
        public const int SwShow = 5;
        public const int SmXVirtualScreen = 76;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpNoCopyBits = 0x0100;
        public const uint SwpNoOwnerZOrder = 0x0200;

        public delegate bool EnumWindowProc(IntPtr windowHandle, IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr windowHandle, int commandShow);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr windowHandle,
            IntPtr insertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetParent(IntPtr windowHandle);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect rect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetClientRect(IntPtr windowHandle, out NativeRect rect);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetFocus();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetFocus(IntPtr windowHandle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsChild(IntPtr parentHandle, IntPtr windowHandle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetGUIThreadInfo(uint threadId, ref NativeGuiThreadInfo info);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ScreenToClient(IntPtr windowHandle, ref NativePoint point);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumChildWindows(
            IntPtr parentHandle,
            EnumWindowProc callback,
            IntPtr parameter);
    }

    private readonly record struct NativeWindowPlacement(int X, int Y, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGuiThreadInfo
    {
        public int CbSize;
        public uint Flags;
        public IntPtr ActiveWindow;
        public IntPtr FocusWindow;
        public IntPtr CaptureWindow;
        public IntPtr MenuOwnerWindow;
        public IntPtr MoveSizeWindow;
        public IntPtr CaretWindow;
        public NativeRect CaretRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeRect
    {
        public readonly int Left;
        public readonly int Top;
        public readonly int Right;
        public readonly int Bottom;
    }
}

public sealed class ApplicateWebDocumentScrollEventArgs(
    double progressPercent,
    double scrollTop,
    double scrollHeight,
    double clientHeight,
    int? topBlockIndex = null) : EventArgs
{
    public double ProgressPercent { get; } = progressPercent;

    public double ScrollTop { get; } = scrollTop;

    public double ScrollHeight { get; } = scrollHeight;

    public double ClientHeight { get; } = clientHeight;

    /// <summary>
    /// Block index of the topmost element with <c>data-mm-block-index</c> that
    /// is at or below the viewport top. Null when the renderer has not yet
    /// emitted block metadata or no annotated block exists.
    /// </summary>
    public int? TopBlockIndex { get; } = topBlockIndex;
}

public sealed class ApplicateWebMinimapStateEventArgs(
    bool visible,
    double reservedWidth) : EventArgs
{
    public bool Visible { get; } = visible;

    public double ReservedWidth { get; } = reservedWidth;
}

public sealed class ApplicateWebMinimapSettledEventArgs(
    long transactionGeneration,
    ApplicateWebMinimapStateEventArgs state) : EventArgs
{
    public long TransactionGeneration { get; } = transactionGeneration;

    public ApplicateWebMinimapStateEventArgs State { get; } = state;
}

public sealed class ApplicateWebModeToggleSettledEventArgs(long transactionGeneration) : EventArgs
{
    public long TransactionGeneration { get; } = transactionGeneration;

    public bool IsTransactional => TransactionGeneration > 0;
}

public sealed class ApplicateWebPreviewSourceLineEventArgs(int sourceLine) : EventArgs
{
    public int SourceLine { get; } = sourceLine;
}

public enum ApplicateWebWidthDragPhase
{
    Start,
    Move,
    End
}

public sealed class ApplicateWebWidthDragEventArgs(
    ApplicateWebWidthDragPhase phase,
    double deltaX) : EventArgs
{
    public ApplicateWebWidthDragPhase Phase { get; } = phase;

    public double DeltaX { get; } = deltaX;
}

public sealed class ApplicateWebWheelEventArgs(
    double deltaY,
    int deltaMode) : EventArgs
{
    public double DeltaY { get; } = deltaY;

    public int DeltaMode { get; } = deltaMode;
}

internal enum ApplicateWebInputUpdateAction
{
    None,
    ApplyLivePreferences,
    Render
}
