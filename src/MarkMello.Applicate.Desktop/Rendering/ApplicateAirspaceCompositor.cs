using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Threading;
using MarkMello.Applicate.Desktop.Diagnostics;
using MarkMello.Applicate.Desktop.Views;
using MarkMello.Domain;
using MarkMello.Presentation.Services;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Applicate.Desktop.Rendering;

/// <summary>
/// Single airspace-transition policy owner for Applicate's WebView-backed
/// surfaces. Stage A owns DOCUMENT, STARTUP, THEME, and MODE reveal sessions.
/// </summary>
internal sealed partial class ApplicateAirspaceCompositor : IDisposable
{
    private readonly Control _coverHost;
    private readonly IApplicateDocumentRevealState _documentState;
    private readonly Func<IApplicateAirspaceCoverPresenter> _coverFactory;
    private readonly IApplicateAirspacePaintGate _paintGate;
    private readonly IApplicateAirspaceScheduler _scheduler;
    private readonly List<IDisposable> _hostRevealSessions = [];
    private readonly List<IDisposable> _startupSessions = [];
    private readonly List<DocumentRevealSession> _documentSessions = [];
    private readonly List<IDisposable> _themeSessions = [];
    private readonly List<IApplicateModeRevealSession> _modeSessions = [];
    // Priority-boost WORKAROUND: one shared writer-owner for renderer process
    // priority across all host reveal sessions (post-hide bump / re-bump) and the
    // single mode reveal session (arm + terminal close). Injected from the
    // composition root; NoOp when the gate is off or the platform is unsupported.
    private readonly IApplicateModeTogglePriorityScope _priorityScope;
    private bool _disposed;

    internal static readonly TimeSpan HostRendererSettleFallbackTimeout = TimeSpan.FromMilliseconds(500);

    public ApplicateAirspaceCompositor(
        Control coverHost,
        MainWindowViewModel viewModel,
        IApplicateModeTogglePriorityScope? priorityScope = null)
        : this(
            coverHost,
            new MainWindowDocumentRevealState(viewModel),
            static () => new ModeRevealCoverPresenter(new ApplicateModeRevealCoverWindow()),
            new AvaloniaTwoFramePaintGate(),
            new DispatcherAirspaceScheduler(),
            priorityScope)
    {
    }

    internal ApplicateAirspaceCompositor(
        Control coverHost,
        IApplicateDocumentRevealState documentState,
        Func<IApplicateAirspaceCoverPresenter> coverFactory,
        IApplicateAirspacePaintGate paintGate,
        IApplicateAirspaceScheduler? scheduler = null,
        IApplicateModeTogglePriorityScope? priorityScope = null)
    {
        _coverHost = coverHost ?? throw new ArgumentNullException(nameof(coverHost));
        _documentState = documentState ?? throw new ArgumentNullException(nameof(documentState));
        _coverFactory = coverFactory ?? throw new ArgumentNullException(nameof(coverFactory));
        _paintGate = paintGate ?? throw new ArgumentNullException(nameof(paintGate));
        _scheduler = scheduler ?? new DispatcherAirspaceScheduler();
        _priorityScope = priorityScope ?? ApplicateModeToggleRendererPriorityScope.NoOp;
    }

    internal IDisposable RegisterStartupSession(
        IApplicateStartupRevealShell shell,
        IApplicateStartupRevealSignals? signals,
        IApplicateStartupRevealState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(state);

        if (signals is null)
        {
            shell.Opacity = 1;
            ApplicateTrace.DiagMs(
                "startup-applicate-window",
                "startup-window-reveal-released",
                "reason=no-viewer-host");
            return EmptyDisposable.Instance;
        }

        var session = new StartupRevealSession(
            shell,
            signals,
            state,
            _coverFactory(),
            _paintGate,
            _scheduler);
        _startupSessions.Add(session);
        return session;
    }

    internal IDisposable RegisterHostRevealSession(
        IApplicateHostRevealIntents hostRevealIntents,
        Func<int?>? browserProcessIdAccessor = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(hostRevealIntents);

        var session = new HostRevealSession(
            hostRevealIntents,
            _scheduler,
            _priorityScope,
            browserProcessIdAccessor);
        _hostRevealSessions.Add(session);
        return session;
    }

    internal IDisposable RegisterDocumentSession(
        IApplicateDocumentRevealSignals signals,
        ApplicateMode mode,
        Func<bool> isActiveSurface,
        bool clearHeadingsOnRendererFailure = true,
        bool skipInitialCoverSession = false,
        bool suppressSamePathReloadCover = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(isActiveSurface);

        var session = new DocumentRevealSession(
            _coverHost,
            signals,
            _documentState,
            _coverFactory(),
            _paintGate,
            mode,
            isActiveSurface,
            clearHeadingsOnRendererFailure,
            skipInitialCoverSession,
            suppressSamePathReloadCover);
        _documentSessions.Add(session);
        return session;
    }

    internal IDisposable RegisterThemeSession(
        IApplicateThemeRevealSignals signals,
        Func<bool> isActiveSurface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(isActiveSurface);

        var session = new ThemeRevealSession(
            _coverHost,
            signals,
            _documentState,
            _coverFactory(),
            _paintGate,
            _scheduler,
            isActiveSurface);
        _themeSessions.Add(session);
        return session;
    }

    internal IApplicateModeRevealSession RegisterModeSession(
        IApplicateHostRevealIntents hostRevealIntents,
        IApplicateModeTransitionSlotAdapter slotAdapter,
        Func<ReadingPreferences> getReadingPreferences)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(hostRevealIntents);
        ArgumentNullException.ThrowIfNull(slotAdapter);
        ArgumentNullException.ThrowIfNull(getReadingPreferences);

        var session = new ModeRevealSession(
            _coverHost,
            hostRevealIntents,
            slotAdapter,
            _coverFactory(),
            _scheduler,
            getReadingPreferences,
            _priorityScope);
        _modeSessions.Add(session);
        return session;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        foreach (var session in _hostRevealSessions)
        {
            session.Dispose();
        }
        _hostRevealSessions.Clear();

        foreach (var session in _startupSessions)
        {
            session.Dispose();
        }
        _startupSessions.Clear();

        foreach (var session in _documentSessions)
        {
            session.Dispose();
        }
        _documentSessions.Clear();

        foreach (var session in _themeSessions)
        {
            session.Dispose();
        }
        _themeSessions.Clear();

        foreach (var session in _modeSessions)
        {
            session.Dispose();
        }
        _modeSessions.Clear();

        // Dispose the shared priority writer-owner AFTER every mode session so the
        // mode session's terminal close/backstop runs first; the scope's Dispose
        // is an unconditional restore-and-close backstop for any leaked lease.
        _priorityScope.Dispose();
    }

    private sealed class HostRevealSession : IDisposable
    {
        private readonly IApplicateHostRevealIntents _hostRevealIntents;
        private readonly IApplicateAirspaceTimer _rendererSettleFallbackTimer;
        private readonly IApplicateModeTogglePriorityScope _priorityScope;
        private readonly Func<int?>? _browserProcessIdAccessor;
        private bool _reparentedThisCycle;
        private bool _rendererSettleArmed;
        private bool _documentRevealPending;
        private TimeSpan _pendingRevealDuration;
        private Panel? _pendingRevealParent;
        private Panel? _pendingRevealWarmupParent;
        private bool _disposed;

        public HostRevealSession(
            IApplicateHostRevealIntents hostRevealIntents,
            IApplicateAirspaceScheduler scheduler,
            IApplicateModeTogglePriorityScope priorityScope,
            Func<int?>? browserProcessIdAccessor)
        {
            _hostRevealIntents = hostRevealIntents;
            _priorityScope = priorityScope;
            _browserProcessIdAccessor = browserProcessIdAccessor;
            _rendererSettleFallbackTimer = scheduler.CreateTimer(
                hostRevealIntents.RendererSettleFallbackTimeout,
                OnRendererSettleFallbackTick);

            _hostRevealIntents.AttachStarting += OnAttachStarting;
            _hostRevealIntents.AttachCompleted += OnAttachCompleted;
            _hostRevealIntents.RenderStarting += OnRenderStarting;
            _hostRevealIntents.CommitPreparing += OnCommitPreparing;
            _hostRevealIntents.DocumentRenderVisualReady += OnDocumentRenderVisualReady;
            _hostRevealIntents.RendererRevealSettled += OnRendererRevealSettled;
        }

        private void OnAttachStarting(object? sender, ApplicateHostAttachStartingEventArgs e)
        {
            if (!e.IsTransactional)
            {
                PrepareTargetForReveal(e.Target);
            }

            ReleaseRendererSettleWait();
            _hostRevealIntents.ParkNativeWebViewForReparent();

            if (e.IsTransactional)
            {
                // Known transactional hide: re-bump if already elevated (no-op
                // before the initial post-final-hide begin). Event-driven only.
                _priorityScope.ReapplyAfterKnownHide("attach-starting", ResolveBrowserProcessId());
            }
        }

        private void OnAttachCompleted(object? sender, ApplicateHostAttachCompletedEventArgs e)
        {
            _reparentedThisCycle = true;
            if (!e.IsTransactional)
            {
                e.Target.IsVisible = e.HasEverCommitted;
                if (e.HasEverCommitted)
                {
                    _hostRevealIntents.SetNativeWebViewVisibility(false);
                }
                return;
            }

            _hostRevealIntents.SetNativeWebViewVisibility(false);
            _priorityScope.ReapplyAfterKnownHide("attach-completed", ResolveBrowserProcessId());
        }

        private void OnRenderStarting(object? sender, ApplicateHostRenderStartingEventArgs e)
        {
            if (ShouldPrepareDocumentReveal(
                    !Equals(e.CurrentSource, e.NextSource),
                    e.HasLoadedDocument,
                    e.NextSource,
                    e.CurrentSource))
            {
                _documentRevealPending = true;
                _hostRevealIntents.PrepareDocumentRendererReveal(TimeSpan.Zero);
            }
            else if (e.NextSource is null && _documentRevealPending)
            {
                _documentRevealPending = false;
                _hostRevealIntents.StartDocumentRendererReveal(TimeSpan.Zero);
            }

            if (!e.IsTransactional
                && !e.KeepColdParentVisibleForInactivePrime
                && !e.HasEverCommitted
                && e.CurrentParent is not null
                && !ReferenceEquals(e.CurrentParent, e.WarmupParent))
            {
                e.CurrentParent.IsVisible = false;
            }

            if (e.IsTransactional)
            {
                _hostRevealIntents.SetNativeWebViewVisibility(false);
                _priorityScope.ReapplyAfterKnownHide("render-starting", ResolveBrowserProcessId());
            }
        }

        private void OnCommitPreparing(object? sender, ApplicateHostCommitPreparingEventArgs e)
        {
            var armRevealGate = !e.IsTransactional && _reparentedThisCycle && e.HasEverCommitted;
            _reparentedThisCycle = false;

            if (e.CurrentParent is not null && !ReferenceEquals(e.CurrentParent, e.WarmupParent))
            {
                if (!e.IsTransactional)
                {
                    e.CurrentParent.IsVisible = true;
                }

                e.CurrentParent.UpdateLayout();

                if (e.IsTransactional || armRevealGate)
                {
                    _hostRevealIntents.SetNativeWebViewVisibility(false);
                }
            }

            if (e.IsTransactional)
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "host-commit-waiting-bridge-native-reveal",
                    $"transactionGeneration={e.TransactionGeneration}");
                // Priority-boost WORKAROUND initial bump: after the final
                // transactional false-visibility write, before the reveal-wait
                // returns. A later hide rewrites an existing bump to Idle, so this
                // is the earliest placement that holds through the wait.
                _priorityScope.BeginAfterFinalHide(e.TransactionGeneration, ResolveBrowserProcessId());
                return;
            }

            if (armRevealGate)
            {
                ApplicateTrace.DiagMs("pane-seq", "host-commit-armed-revealgate");
                _pendingRevealDuration = e.RevealDuration;
                _pendingRevealParent = e.CurrentParent;
                _pendingRevealWarmupParent = e.WarmupParent;
                _hostRevealIntents.PrepareModeRendererReveal(e.RevealDuration);
                _hostRevealIntents.PrepareNativeWebViewHiddenPaint();
                BeginRevealAfterSettle();
                return;
            }

            ApplicateTrace.DiagMs("pane-seq", "host-commit-immediate-hwnd-show");
            _hostRevealIntents.SetNativeWebViewVisibility(true);
            _hostRevealIntents.StartModeRendererReveal(TimeSpan.Zero);
            RevealCurrentParent(e.CurrentParent, e.WarmupParent, e.RevealDuration);
            ApplicateTrace.DiagMs("pane-seq", "host-hwnd-shown", "path=immediate");
        }

        private void OnDocumentRenderVisualReady(object? sender, EventArgs e)
        {
            if (!_documentRevealPending)
            {
                return;
            }

            _documentRevealPending = false;
            _hostRevealIntents.StartDocumentRendererReveal(TimeSpan.Zero);
        }

        private void BeginRevealAfterSettle()
        {
            ReleaseRendererSettleWait();
            _rendererSettleArmed = true;
            _rendererSettleFallbackTimer.Start();
            _hostRevealIntents.RequestRendererSettleProbe();
            ApplicateTrace.ModeToggle("SharedHost.RevealGate armed");
        }

        private void OnRendererRevealSettled(object? sender, EventArgs e)
        {
            if (!_rendererSettleArmed)
            {
                return;
            }

            ApplicateTrace.ModeToggle("SharedHost.RevealGate ack");
            ApplicateTrace.DiagMs("pane-seq", "host-revealgate-completed", "path=ipc-ack");
            CompleteReveal("deferred-after-settle");
        }

        private void OnRendererSettleFallbackTick(object? sender, EventArgs e)
        {
            if (!_rendererSettleArmed)
            {
                return;
            }

            ApplicateTrace.ModeToggle("SharedHost.RevealGate fallback");
            ApplicateTrace.DiagMs("pane-seq", "host-revealgate-completed", "path=fallback-timer");
            CompleteReveal("deferred-after-settle");
        }

        private void CompleteReveal(string path)
        {
            if (!_rendererSettleArmed)
            {
                return;
            }

            var duration = _pendingRevealDuration;
            _pendingRevealDuration = TimeSpan.Zero;
            ReleaseRendererSettleWait();
            _hostRevealIntents.CompleteNativeWebViewHiddenPaint();
            _hostRevealIntents.StartModeRendererReveal(duration);
            RevealCurrentParent(_pendingRevealParent, _pendingRevealWarmupParent, duration);
            _pendingRevealParent = null;
            _pendingRevealWarmupParent = null;
            ApplicateTrace.DiagMs("pane-seq", "host-hwnd-shown", $"path={path}");
        }

        private void ReleaseRendererSettleWait()
        {
            if (_rendererSettleArmed)
            {
                _rendererSettleFallbackTimer.Stop();
            }

            _rendererSettleArmed = false;
        }

        private int? ResolveBrowserProcessId()
        {
            try
            {
                return _browserProcessIdAccessor?.Invoke();
            }
            catch
            {
                // The browser-PID accessor is best-effort; any failure falls
                // through to the shipped unbumped reveal.
                return null;
            }
        }

        private static void PrepareTargetForReveal(Panel target)
        {
            target.Transitions = null;
            target.Opacity = 0.0;
        }

        private static void RevealCurrentParent(Panel? currentParent, Panel? warmupParent, TimeSpan duration)
        {
            if (currentParent is null || ReferenceEquals(currentParent, warmupParent))
            {
                return;
            }

            if (duration == TimeSpan.Zero)
            {
                currentParent.Transitions = null;
            }
            else
            {
                currentParent.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = Visual.OpacityProperty,
                        Duration = duration,
                        Easing = ApplicateMotion.Easing
                    }
                ];
            }

            currentParent.Opacity = 1.0;
        }

        private static bool ShouldPrepareDocumentReveal(
            bool sourceChanged,
            bool hasLoadedDocument,
            MarkdownSource? nextSource,
            MarkdownSource? currentSource)
            => sourceChanged
               && hasLoadedDocument
               && nextSource is not null
               && !IsSameDocumentContentUpdate(currentSource, nextSource);

        private static bool IsSameDocumentContentUpdate(MarkdownSource? current, MarkdownSource? next)
            => current is not null
               && next is not null
               && !string.IsNullOrEmpty(current.Path)
               && string.Equals(current.Path, next.Path, StringComparison.OrdinalIgnoreCase);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _hostRevealIntents.AttachStarting -= OnAttachStarting;
            _hostRevealIntents.AttachCompleted -= OnAttachCompleted;
            _hostRevealIntents.RenderStarting -= OnRenderStarting;
            _hostRevealIntents.CommitPreparing -= OnCommitPreparing;
            _hostRevealIntents.DocumentRenderVisualReady -= OnDocumentRenderVisualReady;
            _hostRevealIntents.RendererRevealSettled -= OnRendererRevealSettled;
            _rendererSettleFallbackTimer.Stop();
            _rendererSettleFallbackTimer.Dispose();
        }
    }

    private sealed class StartupRevealSession : IDisposable
    {
        private static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PaintReleaseFallbackTimeout = TimeSpan.FromMilliseconds(250);

        private readonly IApplicateStartupRevealShell _shell;
        private readonly IApplicateStartupRevealSignals _signals;
        private readonly IApplicateStartupRevealState _state;
        private readonly IApplicateAirspaceCoverPresenter _cover;
        private readonly IApplicateAirspacePaintGate _paintGate;
        private readonly IApplicateAirspaceScheduler _scheduler;
        private readonly IApplicateAirspaceTimer _fallbackTimer;
        private readonly IApplicateAirspaceTimer _rendererSettleFallbackTimer;

        private bool _released;
        private bool _startupWindowOpened;
        private bool _documentRevealReady;
        private bool _waitForHeadings;
        private bool _headingsReady;
        private bool _rendererSettleArmed;
        private bool _rendererSettleReady;
        private string _rendererSettleReleaseReason = string.Empty;
        private bool _disposed;

        public StartupRevealSession(
            IApplicateStartupRevealShell shell,
            IApplicateStartupRevealSignals signals,
            IApplicateStartupRevealState state,
            IApplicateAirspaceCoverPresenter cover,
            IApplicateAirspacePaintGate paintGate,
            IApplicateAirspaceScheduler scheduler)
        {
            _shell = shell;
            _signals = signals;
            _state = state;
            _cover = cover;
            _paintGate = paintGate;
            _scheduler = scheduler;
            _waitForHeadings = state.IsTocPreferredVisible;
            _headingsReady = !_waitForHeadings || state.HasDocumentHeadings;
            _fallbackTimer = scheduler.CreateTimer(FallbackTimeout, OnFallbackTick);
            _rendererSettleFallbackTimer = scheduler.CreateTimer(
                signals.RendererSettleFallbackTimeout,
                OnRendererSettleFallbackTick);

            _shell.Opened += OnStartupWindowOpened;
            _shell.SizeChanged += OnStartupWindowSizeChanged;
            _shell.Closed += OnClosed;
            _signals.DocumentRevealReady += OnDocumentRevealReady;
            _signals.HeadingsChanged += OnHeadingsChanged;
            _signals.RendererFailed += OnRendererFailed;
            _state.PropertyChanged += OnStatePropertyChanged;
            _fallbackTimer.Start();
        }

        private void OnStartupWindowOpened(object? sender, EventArgs e)
        {
            _startupWindowOpened = true;
            QueueStartupCover("opened");
            TryRelease("window-opened");
        }

        private void OnStartupWindowSizeChanged(object? sender, EventArgs e)
        {
            if (!_startupWindowOpened)
            {
                return;
            }

            QueueStartupCover("size-changed");
        }

        private void QueueStartupCover(string reason)
            => _scheduler.Post(
                () =>
                {
                    if (_released)
                    {
                        return;
                    }

                    var shown = _cover.ShowStartupSplash(_shell.CoverHost, _state.Document?.FileName);
                    ApplicateTrace.DiagMs(
                        "startup-applicate-window",
                        "startup-window-cover-shown",
                        $"reason={reason} shown={shown}");
                },
                DispatcherPriority.Render);

        private void OnDocumentRevealReady(object? sender, EventArgs e)
            => _scheduler.Post(
                () =>
                {
                    _documentRevealReady = true;
                    TryRelease("document-reveal-ready");
                },
                DispatcherPriority.Render);

        private void OnHeadingsChanged(object? sender, IReadOnlyList<DocumentHeading> headings)
            => _scheduler.Post(
                () =>
                {
                    _waitForHeadings = _state.IsTocPreferredVisible && headings.Count > 0;
                    _headingsReady = !_waitForHeadings || headings.Count > 0;
                    TryRelease("headings-reported");
                },
                DispatcherPriority.Background);

        private void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not nameof(MainWindowViewModel.DocumentHeadings)
                and not nameof(MainWindowViewModel.IsTocVisible)
                and not nameof(MainWindowViewModel.HasDocumentHeadings))
            {
                return;
            }

            if (!_waitForHeadings)
            {
                return;
            }

            _headingsReady = _state.HasDocumentHeadings || !_state.IsTocPreferredVisible;
            TryRelease("headings-applied");
        }

        private void OnRendererFailed(object? sender, ApplicateRendererFailureEvent e)
            => _scheduler.Post(
                () => Release("renderer-failed"),
                DispatcherPriority.Render);

        private void OnFallbackTick(object? sender, EventArgs e)
            => Release("fallback");

        private void TryRelease(string reason)
        {
            if (!_startupWindowOpened
                || !_documentRevealReady
                || (_waitForHeadings && !_headingsReady))
            {
                return;
            }

            if (ShouldWaitForRendererSettle())
            {
                ArmRendererSettle(reason);
                return;
            }

            ReleaseAfterPaint(reason);
        }

        private bool ShouldWaitForRendererSettle()
            => !_rendererSettleReady
               && _signals.ShouldSkipRendererFrameWait(
                   _state.Document,
                   transactionGeneration: 0);

        private void ArmRendererSettle(string reason)
        {
            if (_rendererSettleArmed)
            {
                return;
            }

            _rendererSettleArmed = true;
            _rendererSettleReleaseReason = reason;
            _signals.RendererSettled += OnRendererSettled;
            _rendererSettleFallbackTimer.Start();
            ApplicateTrace.DiagMs(
                "startup-applicate-window",
                "startup-window-renderer-settle-armed",
                $"reason={reason}");
            _signals.RequestRendererSettleProbe();
        }

        private void OnRendererSettled(object? sender, EventArgs e)
            => _scheduler.Post(
                () => CompleteRendererSettle("ipc-ack"),
                DispatcherPriority.Render);

        private void OnRendererSettleFallbackTick(object? sender, EventArgs e)
            => CompleteRendererSettle("fallback-timer");

        private void CompleteRendererSettle(string path)
        {
            if (_released || !_rendererSettleArmed)
            {
                return;
            }

            _rendererSettleReady = true;
            ReleaseRendererSettleWait();
            ApplicateTrace.DiagMs(
                "startup-applicate-window",
                "startup-window-renderer-settle-complete",
                $"path={path}");
            var reason = string.IsNullOrWhiteSpace(_rendererSettleReleaseReason)
                ? path
                : _rendererSettleReleaseReason + "-" + path;
            ReleaseAfterPaint(reason);
        }

        private void ReleaseRendererSettleWait()
        {
            if (_rendererSettleArmed)
            {
                _signals.RendererSettled -= OnRendererSettled;
            }

            _rendererSettleArmed = false;
            _rendererSettleFallbackTimer.Stop();
        }

        private void Release(string reason)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            Cleanup();
            _shell.Opacity = 1;
            _scheduler.Post(
                () => HideStartupCover(reason),
                DispatcherPriority.Render);
        }

        private void ReleaseAfterPaint(string reason)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            Cleanup();
            _shell.Opacity = 1;

            var hidden = false;
            IApplicateAirspaceTimer? fallbackTimer = null;
            void HideOnce(string releaseReason)
            {
                if (hidden)
                {
                    return;
                }

                hidden = true;
                fallbackTimer?.Stop();
                fallbackTimer?.Dispose();
                HideStartupCover(releaseReason);
            }

            void OnReleaseFallbackTick(object? sender, EventArgs e)
                => HideOnce(reason + "-fallback");

            fallbackTimer = _scheduler.CreateTimer(PaintReleaseFallbackTimeout, OnReleaseFallbackTick);
            fallbackTimer.Start();

            _paintGate.AfterTwoFrames(
                _shell.CoverHost,
                () => _scheduler.Post(
                    () => HideOnce(reason),
                    DispatcherPriority.Render));
        }

        private void HideStartupCover(string reason)
        {
            // Perf B1 (audit 2026-06-04): the startup cover is already paint-gated
            // (DocumentRevealReady + double-RAF before HideStartupCover fires), so
            // the fade-out is dead cosmetic time on every startup, not a mask over
            // unpainted first paint. Zero it for the startup reveal. Scoped to THIS
            // call site only - ApplicateMotion.ModeSwitchDuration still drives the
            // in-session mode-toggle and tab/document-switch covers.
            var duration = TimeSpan.Zero;
            _cover.Hide(duration);
            ApplicateTrace.DiagMs(
                "startup-applicate-window",
                "startup-window-reveal-released",
                $"reason={reason} durationMs={duration.TotalMilliseconds:F0}");
        }

        private void OnClosed(object? sender, EventArgs e)
            => Dispose();

        private void Cleanup()
        {
            _fallbackTimer.Stop();
            ReleaseRendererSettleWait();
            _rendererSettleFallbackTimer.Stop();
            _shell.Opened -= OnStartupWindowOpened;
            _shell.SizeChanged -= OnStartupWindowSizeChanged;
            _shell.Closed -= OnClosed;
            _signals.DocumentRevealReady -= OnDocumentRevealReady;
            _signals.HeadingsChanged -= OnHeadingsChanged;
            _signals.RendererFailed -= OnRendererFailed;
            _state.PropertyChanged -= OnStatePropertyChanged;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            Cleanup();
            _fallbackTimer.Dispose();
            _rendererSettleFallbackTimer.Dispose();
            _cover.Dispose();
        }
    }

    private sealed class DocumentRevealSession : IDisposable
    {
        // Safety net only. CommitCompleted / RendererFailed are the
        // authoritative hide signals; this floor guarantees the cover can never
        // get stuck if a commit is dropped. Comfortably longer than a heavy-
        // document cold render so it never reveals partial content on the
        // normal path.
        private static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(8);

        private readonly Control _coverHost;
        private readonly IApplicateDocumentRevealSignals _signals;
        private readonly IApplicateDocumentRevealState _documentState;
        private readonly IApplicateAirspaceCoverPresenter _cover;
        private readonly IApplicateAirspacePaintGate _paintGate;
        private readonly ApplicateMode _mode;
        private readonly Func<bool> _isActiveSurface;
        private readonly bool _clearHeadingsOnRendererFailure;
        // True for surfaces that update document content in place (the edit
        // surface: editor + live preview) instead of through a covered atomic
        // WebView reveal. On such a surface a same-path reload (F5 / Ctrl+S)
        // produces no re-render to resolve the cover, so the session must not
        // raise one for it.
        private readonly bool _suppressSamePathReloadCover;

        private MarkdownSource? _lastSource;
        private bool _covered;
        // Bumped per document-switch cover session and renderer epoch so a stale
        // reveal RAF chain cannot hide the cover for replacement content.
        private long _coverGeneration;
        private bool _pendingShowOnBounds;
        private bool _commitCompletedForCover;
        private bool _documentRevealReadyForCover;
        private bool _documentFirstPaintForCover;
        private bool _skipNextCoverSession;
        private bool _skipNextDocumentChangeCover;
        private DispatcherTimer? _fallbackTimer;
        private bool _disposed;

        public DocumentRevealSession(
            Control coverHost,
            IApplicateDocumentRevealSignals signals,
            IApplicateDocumentRevealState documentState,
            IApplicateAirspaceCoverPresenter cover,
            IApplicateAirspacePaintGate paintGate,
            ApplicateMode mode,
            Func<bool> isActiveSurface,
            bool clearHeadingsOnRendererFailure,
            bool skipInitialCoverSession,
            bool suppressSamePathReloadCover)
        {
            _coverHost = coverHost;
            _signals = signals;
            _documentState = documentState;
            _cover = cover;
            _paintGate = paintGate;
            _mode = mode;
            _isActiveSurface = isActiveSurface;
            _clearHeadingsOnRendererFailure = clearHeadingsOnRendererFailure;
            _suppressSamePathReloadCover = suppressSamePathReloadCover;
            _skipNextCoverSession = skipInitialCoverSession;

            _lastSource = documentState.Document;
            _documentState.PropertyChanged += OnDocumentStatePropertyChanged;
            _documentState.DocumentTransitionStarting += OnDocumentTransitionStarting;
            _documentState.SuppressNextDocumentReveal += OnSuppressNextDocumentReveal;
            _signals.CommitCompleted += OnCommitCompleted;
            _signals.RendererFailed += OnRendererFailed;
            _signals.DocumentRevealReady += OnDocumentRevealReady;
            _signals.DocumentFirstPaint += OnDocumentFirstPaint;
            _signals.DocumentRenderInvalidated += OnDocumentRenderInvalidated;
        }

        // Cover-first (atomic teardown). The VM raises this immediately BEFORE
        // it mutates Document, so the cover is up + painted before the
        // synchronous WebView document swap. The later PropertyChanged(Document)
        // handler then sees _covered == true and skips a redundant generation
        // bump / re-show.
        private void OnSuppressNextDocumentReveal(object? sender, EventArgs e)
        {
            // The next document change is a same-path content update (the
            // reading-mode discard's republish of the persisted baseline); reuse
            // the existing skip mechanism so neither the cover-first transition
            // nor the Document-change branch raises a cover.
            _skipNextCoverSession = true;
        }

        private void OnDocumentTransitionStarting(object? sender, EventArgs e)
        {
            if (_disposed || !_isActiveSurface())
            {
                return;
            }

            // In-place-update surface (edit): cover-first cannot tell a same-
            // path reload from a real switch (the new path is unknown until
            // Document is assigned). Defer the whole cover decision to the
            // path-aware Document-change branch below, which skips the same-
            // path case and still covers a real switch.
            if (_suppressSamePathReloadCover)
            {
                return;
            }

            if (_skipNextCoverSession)
            {
                _skipNextCoverSession = false;
                _skipNextDocumentChangeCover = true;
                ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-skipped", "reason=startup-full-cover");
                return;
            }

            BeginCoverSession();
            ShowCover();
        }

        private void OnDocumentStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            // Leaving the active reader surface while covered (entering edit
            // mode, or no longer Viewing) must drop the cover immediately: the
            // cover host spans the content area that edit mode reuses, and the
            // reader-mode commit that would normally hide it never fires for the
            // edit surface.
            if (e.PropertyName is nameof(MainWindowViewModel.IsEditMode)
                or nameof(MainWindowViewModel.IsViewer))
            {
                if (_covered && !_isActiveSurface())
                {
                    HideCover();
                }
                return;
            }

            if (e.PropertyName != nameof(MainWindowViewModel.Document))
            {
                return;
            }

            var next = _documentState.Document;
            if (ReferenceEquals(next, _lastSource))
            {
                return;
            }
            var previous = _lastSource;
            _lastSource = next;

            // No document (welcome / closed), or not on this session's active
            // surface — nothing to reveal under a cover here.
            if (next is null || !_isActiveSurface())
            {
                HideCover();
                return;
            }

            // Same-path reload on an in-place-update surface (edit). F5 reload
            // and Ctrl+S save re-assign a value-fresh, same-path MarkdownSource;
            // the editor + live preview update in place with NO covered WebView
            // re-render, so a cover would never get its commit + reveal-ready
            // pair and would sit on the full 8s fallback.
            if (_suppressSamePathReloadCover
                && previous is not null
                && string.Equals(next.Path, previous.Path, StringComparison.OrdinalIgnoreCase))
            {
                ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-skipped", "reason=same-path-edit-reload");
                return;
            }

            if (_skipNextCoverSession || _skipNextDocumentChangeCover)
            {
                _skipNextCoverSession = false;
                _skipNextDocumentChangeCover = false;
                ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-skipped", "reason=startup-full-cover");
                return;
            }

            // If DocumentTransitionStarting already raised the cover for this
            // switch, re-showing would hide+re-show the cover window and double-
            // bump the generation. Skip when already covered.
            if (_covered)
            {
                return;
            }
            BeginCoverSession();
            ShowCover();
        }

        private void BeginCoverSession()
        {
            _coverGeneration++;
            _commitCompletedForCover = false;
            _documentRevealReadyForCover = false;
            _documentFirstPaintForCover = false;
        }

        private void ShowCover()
        {
            if (_disposed)
            {
                return;
            }

            if (_cover.Show(_coverHost))
            {
                // No extra synchronous layout call here: the cover presenter
                // retains the existing cover-window layout behaviour.
                _covered = true;
                _pendingShowOnBounds = false;
                RestartFallback();
                ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-shown");
                TryHideCoverAfterCommitRevealReadyAndFirstPaint();
                return;
            }

            // Show fails before the host has measured bounds (cold startup: the
            // first document is set before contentGrid's first layout pass).
            // Defer until bounds arrive, then cover if the switch is still in
            // flight.
            if (!_pendingShowOnBounds)
            {
                _pendingShowOnBounds = true;
                _coverHost.LayoutUpdated += OnCoverHostLayoutUpdated;
                ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-deferred", "reason=no-bounds");
            }
        }

        private void OnCoverHostLayoutUpdated(object? sender, EventArgs e)
        {
            if (_disposed || !_pendingShowOnBounds)
            {
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
                return;
            }

            if (_coverHost.Bounds.Width <= 1 || _coverHost.Bounds.Height <= 1)
            {
                return;
            }

            _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            _pendingShowOnBounds = false;
            ShowCover();
        }

        private void OnCommitCompleted(object? sender, ApplicateCommitCompletedEventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            // Only this surface's non-transactional document-switch commit
            // resolves this cover. Exclude transactional commits and
            // non-matching modes.
            if (e.TransactionGeneration > 0 || e.Mode != _mode)
            {
                return;
            }

            _commitCompletedForCover = true;
            TryHideCoverAfterCommitRevealReadyAndFirstPaint();
        }

        private void OnDocumentRevealReady(object? sender, EventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            _documentRevealReadyForCover = true;
            TryHideCoverAfterCommitRevealReadyAndFirstPaint();
        }

        private void OnDocumentFirstPaint(object? sender, EventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            _documentFirstPaintForCover = true;
            TryHideCoverAfterCommitRevealReadyAndFirstPaint();
        }

        private void OnDocumentRenderInvalidated(object? sender, EventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            // Invalidate any two-frame callback already queued for the prior
            // renderer epoch before accepting readiness for the replacement.
            _coverGeneration++;
            _commitCompletedForCover = false;
            _documentRevealReadyForCover = false;
            _documentFirstPaintForCover = false;
        }

        private void TryHideCoverAfterCommitRevealReadyAndFirstPaint()
        {
            if (!_covered
                || !_commitCompletedForCover
                || !_documentRevealReadyForCover
                || !_documentFirstPaintForCover)
            {
                return;
            }

            // The active renderer epoch has committed, completed post-ready work,
            // and reported its double-rAF first-paint opportunity. Keep the two
            // Avalonia frames only as a final host-compositor stabilizer.
            HideCoverAfterPaint();
        }

        private void OnRendererFailed(object? sender, ApplicateRendererFailureEvent e)
        {
            // A failure routes to the failure view; do not keep the user behind
            // a blank cover.
            HideCover();

            if (!_clearHeadingsOnRendererFailure)
            {
                return;
            }

            // Reader surface only: clear stale headings beside the failure view
            // when the renderer fails mid-render without a Document/State change.
            _documentState.ClearDocumentHeadings();
        }

        private void HideCoverAfterPaint()
        {
            if (_disposed || !_covered)
            {
                return;
            }

            var generation = _coverGeneration;
            _paintGate.AfterTwoFrames(
                _coverHost,
                () => HideCoverForGeneration(generation));
        }

        private void HideCoverForGeneration(long generation)
        {
            if (_disposed || generation != _coverGeneration)
            {
                return;
            }
            HideCover(animated: true);
        }

        private void HideCover(bool animated = false)
        {
            ReleaseFallback();
            if (_pendingShowOnBounds)
            {
                _pendingShowOnBounds = false;
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            }
            if (!_covered)
            {
                return;
            }

            _covered = false;
            _commitCompletedForCover = false;
            _documentRevealReadyForCover = false;
            _documentFirstPaintForCover = false;
            var duration = animated
                ? ApplicateMotion.ModeSwitchDuration(_documentState.ReadingPreferences)
                : TimeSpan.Zero;
            _cover.Hide(duration);
            ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-hidden");
        }

        private void RestartFallback()
        {
            ReleaseFallback();
            _fallbackTimer = new DispatcherTimer { Interval = FallbackTimeout };
            _fallbackTimer.Tick += OnFallbackTick;
            _fallbackTimer.Start();
        }

        private void OnFallbackTick(object? sender, EventArgs e)
        {
            ApplicateTrace.DiagMs("pane-seq", "doc-switch-cover-fallback");
            HideCover();
        }

        private void ReleaseFallback()
        {
            if (_fallbackTimer is null)
            {
                return;
            }

            _fallbackTimer.Stop();
            _fallbackTimer.Tick -= OnFallbackTick;
            _fallbackTimer = null;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _documentState.PropertyChanged -= OnDocumentStatePropertyChanged;
            _documentState.DocumentTransitionStarting -= OnDocumentTransitionStarting;
            _documentState.SuppressNextDocumentReveal -= OnSuppressNextDocumentReveal;
            _signals.CommitCompleted -= OnCommitCompleted;
            _signals.RendererFailed -= OnRendererFailed;
            _signals.DocumentRevealReady -= OnDocumentRevealReady;
            _signals.DocumentFirstPaint -= OnDocumentFirstPaint;
            _signals.DocumentRenderInvalidated -= OnDocumentRenderInvalidated;
            if (_pendingShowOnBounds)
            {
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            }
            ReleaseFallback();
            _cover.Dispose();
        }
    }

    private sealed class ThemeRevealSession : IDisposable
    {
        private static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(2);

        private readonly Control _coverHost;
        private readonly IApplicateThemeRevealSignals _signals;
        private readonly IApplicateDocumentRevealState _documentState;
        private readonly IApplicateAirspaceCoverPresenter _cover;
        private readonly IApplicateAirspacePaintGate _paintGate;
        private readonly IApplicateAirspaceScheduler _scheduler;
        private readonly Func<bool> _isActiveSurface;

        private string? _targetTheme;
        private ThemeVariant? _targetThemeVariant;
        private long _targetRequestId;
        private long _coverGeneration;
        private bool _covered;
        private bool _pendingShowOnBounds;
        private IApplicateAirspaceTimer? _fallbackTimer;
        private bool _disposed;

        public ThemeRevealSession(
            Control coverHost,
            IApplicateThemeRevealSignals signals,
            IApplicateDocumentRevealState documentState,
            IApplicateAirspaceCoverPresenter cover,
            IApplicateAirspacePaintGate paintGate,
            IApplicateAirspaceScheduler scheduler,
            Func<bool> isActiveSurface)
        {
            _coverHost = coverHost;
            _signals = signals;
            _documentState = documentState;
            _cover = cover;
            _paintGate = paintGate;
            _scheduler = scheduler;
            _isActiveSurface = isActiveSurface;

            _documentState.PropertyChanged += OnDocumentStatePropertyChanged;
            _documentState.ThemeTransitionStarting += OnThemeTransitionStarting;
            _signals.RendererFailed += OnRendererFailed;
            _signals.ThemeChangeSent += OnThemeChangeSent;
            _signals.ThemeApplied += OnThemeApplied;
        }

        private void OnThemeTransitionStarting(object? sender, ThemeTransitionStartingEventArgs e)
        {
            if (_disposed
                || _documentState.Document is null
                || !_isActiveSurface()
                || !_signals.HasLoadedDocumentForSource(_documentState.Document))
            {
                return;
            }

            BeginCoverSession(ToRendererTheme(e.TargetEffectiveTheme), ToThemeVariant(e.TargetEffectiveTheme));
            ShowCover();
        }

        private void OnDocumentStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            if (!_isActiveSurface())
            {
                HideCover();
            }
        }

        private void OnThemeChangeSent(object? sender, ApplicateWebThemeChangeSentEventArgs e)
        {
            if ((_covered || _pendingShowOnBounds)
                && string.Equals(e.Theme, _targetTheme, StringComparison.Ordinal))
            {
                _targetRequestId = e.RequestId;
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "theme-cover-awaiting-renderer",
                    $"theme={e.Theme} requestId={e.RequestId}");
            }
        }

        private void OnThemeApplied(object? sender, ApplicateWebThemeAppliedEventArgs e)
        {
            if (!_covered && !_pendingShowOnBounds)
            {
                return;
            }

            if (e.RequestId != _targetRequestId
                || !string.Equals(e.Theme, _targetTheme, StringComparison.Ordinal))
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "theme-cover-stale-ack",
                    $"theme={e.Theme} requestId={e.RequestId} targetTheme={_targetTheme ?? "(null)"} targetRequestId={_targetRequestId}");
                return;
            }

            HideCoverAfterPaint();
        }

        private void OnRendererFailed(object? sender, ApplicateRendererFailureEvent e)
            => HideCover();

        private void BeginCoverSession(string targetTheme, ThemeVariant targetThemeVariant)
        {
            _coverGeneration++;
            _targetTheme = targetTheme;
            _targetThemeVariant = targetThemeVariant;
            _targetRequestId = 0;
        }

        private void ShowCover()
        {
            if (_disposed)
            {
                return;
            }

            if (_covered && _cover.UpdateBrush(_coverHost, _targetThemeVariant))
            {
                RestartFallback();
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "theme-cover-retargeted",
                    $"theme={_targetTheme ?? "(null)"}");
                return;
            }

            if (_cover.Show(_coverHost, _targetThemeVariant))
            {
                _covered = true;
                _pendingShowOnBounds = false;
                RestartFallback();
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "theme-cover-shown",
                    $"theme={_targetTheme ?? "(null)"}");
                return;
            }

            if (!_pendingShowOnBounds)
            {
                _pendingShowOnBounds = true;
                _coverHost.LayoutUpdated += OnCoverHostLayoutUpdated;
                ApplicateTrace.DiagMs("pane-seq", "theme-cover-deferred", "reason=no-bounds");
            }
        }

        private void OnCoverHostLayoutUpdated(object? sender, EventArgs e)
        {
            if (_disposed || !_pendingShowOnBounds)
            {
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
                return;
            }

            if (_coverHost.Bounds.Width <= 1 || _coverHost.Bounds.Height <= 1)
            {
                return;
            }

            _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            _pendingShowOnBounds = false;
            ShowCover();
        }

        private void HideCoverAfterPaint()
        {
            if (_disposed || !_covered)
            {
                return;
            }

            var generation = _coverGeneration;
            _paintGate.AfterTwoFrames(
                _coverHost,
                () => HideCoverForGeneration(generation));
        }

        private void HideCoverForGeneration(long generation)
        {
            if (_disposed || generation != _coverGeneration)
            {
                return;
            }

            HideCover(animated: true);
        }

        private void HideCover(bool animated = false)
        {
            ReleaseFallback();
            if (_pendingShowOnBounds)
            {
                _pendingShowOnBounds = false;
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            }
            if (!_covered)
            {
                return;
            }

            _covered = false;
            _targetTheme = null;
            _targetThemeVariant = null;
            _targetRequestId = 0;
            var duration = animated
                ? ApplicateMotion.ModeSwitchDuration(_documentState.ReadingPreferences)
                : TimeSpan.Zero;
            _cover.Hide(duration);
            ApplicateTrace.DiagMs("pane-seq", "theme-cover-hidden");
        }

        private void RestartFallback()
        {
            ReleaseFallback();
            _fallbackTimer = _scheduler.CreateTimer(FallbackTimeout, OnFallbackTick);
            _fallbackTimer.Start();
        }

        private void OnFallbackTick(object? sender, EventArgs e)
        {
            ApplicateTrace.DiagMs("pane-seq", "theme-cover-fallback");
            HideCover();
        }

        private void ReleaseFallback()
        {
            if (_fallbackTimer is null)
            {
                return;
            }

            _fallbackTimer.Stop();
            _fallbackTimer.Dispose();
            _fallbackTimer = null;
        }

        private static ThemeVariant ToThemeVariant(ThemeMode theme)
            => theme switch
            {
                ThemeMode.Dark => ThemeVariant.Dark,
                ThemeMode.ClassicWhite => AvaloniaThemeService.ClassicWhiteThemeVariant,
                _ => ThemeVariant.Light
            };

        private static string ToRendererTheme(ThemeMode theme)
            => theme switch
            {
                ThemeMode.Dark => "dark",
                ThemeMode.ClassicWhite => "classic-white",
                _ => "light"
            };

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _documentState.PropertyChanged -= OnDocumentStatePropertyChanged;
            _documentState.ThemeTransitionStarting -= OnThemeTransitionStarting;
            _signals.RendererFailed -= OnRendererFailed;
            _signals.ThemeChangeSent -= OnThemeChangeSent;
            _signals.ThemeApplied -= OnThemeApplied;
            if (_pendingShowOnBounds)
            {
                _coverHost.LayoutUpdated -= OnCoverHostLayoutUpdated;
            }
            ReleaseFallback();
            _cover.Dispose();
        }
    }

    private sealed class ModeRevealSession : IApplicateModeRevealSession
    {
        private readonly Control _coverHost;
        private readonly IApplicateHostRevealIntents _hostRevealIntents;
        private readonly IApplicateModeTransitionSlotAdapter _slotAdapter;
        private readonly IApplicateAirspaceCoverPresenter _cover;
        private readonly IApplicateAirspaceScheduler _scheduler;
        private readonly Func<ReadingPreferences> _getReadingPreferences;
        private readonly IApplicateModeTogglePriorityScope _priorityScope;
        private readonly ApplicateModeTransitionController _modeTransitionController = new(ApplicateMode.Viewer);
        private int _modeRevealCoverContinuationPending;
        private bool _modeRevealCoverArmed;
        private long _activeModeTransactionGeneration;
        private ApplicateMode? _activeModeTransactionTarget;
        private ApplicateMode? _suppressedOutgoingMode;
        private long _suppressedOutgoingModeTransactionGeneration;
        private long _pendingModeTransactionCommitGeneration;
        private ApplicateMode _pendingModeTransactionCommitMode;
        private int _modeTransactionCommitPending;
        private bool _modeTransactionRollbackInProgress;
        private bool _disposed;

        public ModeRevealSession(
            Control coverHost,
            IApplicateHostRevealIntents hostRevealIntents,
            IApplicateModeTransitionSlotAdapter slotAdapter,
            IApplicateAirspaceCoverPresenter cover,
            IApplicateAirspaceScheduler scheduler,
            Func<ReadingPreferences> getReadingPreferences,
            IApplicateModeTogglePriorityScope priorityScope)
        {
            _coverHost = coverHost;
            _hostRevealIntents = hostRevealIntents;
            _slotAdapter = slotAdapter;
            _cover = cover;
            _scheduler = scheduler;
            _getReadingPreferences = getReadingPreferences;
            _priorityScope = priorityScope;

            _hostRevealIntents.CommitCompleted += OnTransactionCommitCompleted;
            _hostRevealIntents.MinimapSettled += OnTransactionMinimapSettled;
            _hostRevealIntents.RendererSettled += OnTransactionRendererSettled;
            _hostRevealIntents.TransactionRendererSettleProbeReady += OnTransactionRendererSettleProbeReady;
            _hostRevealIntents.RendererFailed += OnTransactionRendererFailed;
        }

        public bool TryReconcile(ApplicateMode? requestedMode, bool modeSlotSwitch)
            => TryReconcileTransactionalModeSwitch(requestedMode, modeSlotSwitch);

        private bool TryReconcileTransactionalModeSwitch(ApplicateMode? requestedMode, bool modeSlotSwitch)
        {
            if (_disposed)
            {
                return false;
            }

            if (_modeTransactionRollbackInProgress)
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-transaction-rollback-in-progress-request-ignored",
                    $"requested={requestedMode?.ToString() ?? "(null)"} active={_activeModeTransactionGeneration}");
                return true;
            }

            if (_activeModeTransactionGeneration > 0)
            {
                if (requestedMode is null)
                {
                    CancelModeTransaction();
                    return false;
                }

                if (_activeModeTransactionTarget == requestedMode)
                {
                    TryApplyLayoutSettledForActiveTransaction();
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-reconcile-active-target",
                        $"generation={_activeModeTransactionGeneration} target={requestedMode.Value}");
                    return true;
                }

                if (_suppressedOutgoingMode == requestedMode)
                {
                    RollbackActiveModeTransaction(
                        reason: "rapid-toggle",
                        committedRollbackMode: requestedMode.Value,
                        applyOutgoingSlotState: true);
                    return true;
                }
            }

            var transactionActive = _modeTransitionController.Snapshot.IsSwitching
                || _activeModeTransactionGeneration > 0;
            if (!transactionActive && !modeSlotSwitch)
            {
                if (_modeRevealCoverArmed)
                {
                    _modeRevealCoverArmed = false;
                    HideModeRevealCover();
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-cover-cancelled",
                        $"requested={requestedMode?.ToString() ?? "(null)"}");
                }

                if (requestedMode is not null)
                {
                    _modeTransitionController.ResetDisplayedMode(requestedMode.Value);
                }

                return false;
            }

            if (!transactionActive
                && modeSlotSwitch
                && !_modeRevealCoverArmed
                && TryPrimeModeRevealCover())
            {
                _modeRevealCoverArmed = true;
                QueueModeRevealCoveredReconcile();
                return true;
            }

            if (requestedMode is null)
            {
                CancelModeTransaction();
                return false;
            }

            var outgoingMode = _modeTransitionController.Snapshot.DisplayedMode;
            var generation = _modeTransitionController.RequestMode(requestedMode.Value);
            if (generation > 0)
            {
                _activeModeTransactionGeneration = generation;
                _activeModeTransactionTarget = requestedMode.Value;
                _slotAdapter.ApplyTransactionGenerationContext(requestedMode.Value, generation);
                // Priority-boost WORKAROUND: record the positive generation before
                // outgoing suppression. A different existing generation is closed
                // first so two generations never own handles at once. No renderer
                // is elevated yet (the bump happens after the final hide).
                _priorityScope.Arm(generation, requestedMode.Value);
                SuppressOutgoingNativeRendererForActiveTransaction(
                    generation,
                    outgoingMode,
                    requestedMode.Value);
            }
            else
            {
                _activeModeTransactionGeneration = 0;
                _activeModeTransactionTarget = null;
                _suppressedOutgoingModeTransactionGeneration = 0;
                _suppressedOutgoingMode = null;
                _pendingModeTransactionCommitGeneration = 0;
                _modeRevealCoverArmed = false;
                _slotAdapter.ClearTransactionGenerationContext();
                HideModeRevealCover();
            }

            try
            {
                ApplyTransactionalSlotStates();
            }
            catch (Exception reconcileSlotEx)
            {
                // Same invariant on another return path (all-return-paths discipline):
                // when generation > 0 the outgoing native was just suppressed above; an
                // unguarded throw would strand it hidden. Roll back so the outgoing
                // native is visible, then return true so we do NOT fall through to the
                // legacy slot path, which would re-drive the same throwing adapter
                // outside the transaction (a rethrow that can take down the dispatcher).
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-transaction-reconcile-slot-failed",
                    $"generation={generation} target={requestedMode.Value} exceptionType={reconcileSlotEx.GetType().Name}");
                RollbackActiveModeTransaction(
                    reason: "reconcile-slot-failed",
                    committedRollbackMode: outgoingMode,
                    applyOutgoingSlotState: true);
                return true;
            }

            TryApplyLayoutSettledForActiveTransaction();
            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-transaction-reconcile",
                $"generation={generation} target={requestedMode.Value}");
            return true;
        }

        private void OnTransactionCommitCompleted(object? sender, ApplicateCommitCompletedEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            if (_modeTransitionController.ApplyCommitCompleted(e.TransactionGeneration, e.Mode))
            {
                QueueModeTransactionCommit(e.TransactionGeneration, e.Mode);
            }
        }

        private void OnTransactionMinimapSettled(object? sender, ApplicateMinimapSettledEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            var snapshot = _modeTransitionController.Snapshot;
            if (_modeTransitionController.ApplyMinimapSettled(e.TransactionGeneration))
            {
                QueueModeTransactionCommit(e.TransactionGeneration, snapshot.RequestedMode);
            }
        }

        private void OnTransactionRendererSettled(object? sender, ApplicateRendererSettledEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            var snapshot = _modeTransitionController.Snapshot;
            if (_modeTransitionController.ApplyRendererSettled(e.TransactionGeneration))
            {
                QueueModeTransactionCommit(e.TransactionGeneration, snapshot.RequestedMode);
            }
        }

        private void OnTransactionRendererSettleProbeReady(
            object? sender,
            ApplicateTransactionRendererSettleProbeEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            _hostRevealIntents.RequestTransactionRendererSettleProbe(
                e.TransactionGeneration,
                e.SkipFrameWait);
        }

        private void OnTransactionRendererFailed(object? sender, ApplicateRendererFailureEvent e)
        {
            if (_disposed || _activeModeTransactionGeneration <= 0)
            {
                return;
            }

            _modeTransitionController.ApplyRendererFailed(_activeModeTransactionGeneration);
            RollbackActiveModeTransaction(
                reason: "renderer-failure",
                committedRollbackMode: null,
                applyOutgoingSlotState: true);
            _slotAdapter.ReconcileModeTransition();
        }

        private void SuppressOutgoingNativeRendererForActiveTransaction(
            long generation,
            ApplicateMode outgoingMode,
            ApplicateMode requestedMode)
        {
            if (generation <= 0
                || outgoingMode == requestedMode
                || _suppressedOutgoingModeTransactionGeneration == generation)
            {
                return;
            }

            _hostRevealIntents.SuppressOutgoingNativeRenderer(outgoingMode);
            _suppressedOutgoingMode = outgoingMode;
            _suppressedOutgoingModeTransactionGeneration = generation;
            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-transaction-outgoing-native-suppressed",
                $"generation={generation} outgoing={outgoingMode} target={requestedMode}");
        }

        private void ClearSuppressedOutgoingNativeRendererForCompletedTransaction(
            long generation,
            ApplicateMode targetMode,
            string reason)
        {
            if (generation <= 0 || _suppressedOutgoingModeTransactionGeneration != generation)
            {
                return;
            }

            var outgoingMode = _suppressedOutgoingMode;
            _suppressedOutgoingMode = null;
            _suppressedOutgoingModeTransactionGeneration = 0;
            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-transaction-outgoing-native-suppression-cleared",
                $"generation={generation} outgoing={outgoingMode?.ToString() ?? "(null)"} target={targetMode} reason={reason}");
        }

        private void CancelModeTransaction()
        {
            if (_activeModeTransactionGeneration > 0)
            {
                _modeTransitionController.ApplyRendererFailed(_activeModeTransactionGeneration);
            }

            RollbackActiveModeTransaction(
                reason: "cancel",
                committedRollbackMode: _suppressedOutgoingMode,
                applyOutgoingSlotState: true);
        }

        private void RollbackActiveModeTransaction(
            string reason,
            ApplicateMode? committedRollbackMode,
            bool applyOutgoingSlotState)
        {
            if (_modeTransactionRollbackInProgress)
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-transaction-rollback-reentry-ignored",
                    $"reason={reason} active={_activeModeTransactionGeneration}");
                return;
            }

            var generation = _suppressedOutgoingModeTransactionGeneration > 0
                ? _suppressedOutgoingModeTransactionGeneration
                : _activeModeTransactionGeneration;
            var outgoingMode = _suppressedOutgoingMode;
            var targetMode = _activeModeTransactionTarget;
            var restoreSucceeded = false;
            var restoreFailed = false;
            _modeTransactionRollbackInProgress = true;

            try
            {
                _activeModeTransactionGeneration = 0;
                _activeModeTransactionTarget = null;
                _pendingModeTransactionCommitGeneration = 0;
                _modeRevealCoverArmed = false;
                _slotAdapter.ClearTransactionGenerationContext();
                _suppressedOutgoingMode = null;
                _suppressedOutgoingModeTransactionGeneration = 0;

                var rollbackMode = committedRollbackMode ?? outgoingMode;
                if (rollbackMode is not null)
                {
                    // Slot/displayed-mode rollback must never be able to skip the
                    // outgoing-native restore below: if either call threw, control
                    // would jump to the finally and hide the cover while the
                    // outgoing renderer is still suppressed (a stuck blank — the
                    // exact bug class this compositor exists to kill). The
                    // "restore outgoing native before cover hide" invariant holds on
                    // ALL paths, so a slot-rollback failure is logged loudly but is
                    // never allowed to block the native restore.
                    try
                    {
                        _modeTransitionController.ResetDisplayedMode(rollbackMode.Value);
                        _slotAdapter.ApplyCommittedModeState(rollbackMode.Value, applyOutgoingSlotState);
                    }
                    catch (Exception slotRollbackEx)
                    {
                        ApplicateTrace.DiagMs(
                            "pane-seq",
                            "bridge-transaction-rollback-slot-restore-failed",
                            $"generation={generation} outgoing={outgoingMode?.ToString() ?? "(null)"} target={targetMode?.ToString() ?? "(null)"} reason={reason} exceptionType={slotRollbackEx.GetType().Name}");
                    }
                }

                if (outgoingMode is null)
                {
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-outgoing-native-restore-skipped",
                        $"generation={generation} outgoing={outgoingMode?.ToString() ?? "(null)"} target={targetMode?.ToString() ?? "(null)"} reason={reason}");
                    return;
                }

                try
                {
                    _hostRevealIntents.RestoreOutgoingNativeRenderer(outgoingMode.Value);
                    restoreSucceeded = true;
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-outgoing-native-restored-before-cover-hide",
                        $"generation={generation} outgoing={outgoingMode.Value} target={targetMode?.ToString() ?? "(null)"} reason={reason}");
                }
                catch (Exception ex)
                {
                    restoreFailed = true;
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-outgoing-native-restore-failed",
                        $"generation={generation} outgoing={outgoingMode.Value} target={targetMode?.ToString() ?? "(null)"} reason={reason} exceptionType={ex.GetType().Name}");
                }
            }
            finally
            {
                _suppressedOutgoingMode = null;
                _suppressedOutgoingModeTransactionGeneration = 0;
                _modeTransactionRollbackInProgress = false;
                if (restoreFailed)
                {
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-outgoing-native-restore-failed-but-bookkeeping-cleared",
                        $"generation={generation} outgoing={outgoingMode?.ToString() ?? "(null)"} target={targetMode?.ToString() ?? "(null)"} reason={reason}");
                }
                else if (!restoreSucceeded)
                {
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-outgoing-native-bookkeeping-cleared-without-restore",
                        $"generation={generation} outgoing={outgoingMode?.ToString() ?? "(null)"} target={targetMode?.ToString() ?? "(null)"} reason={reason}");
                }

                // Priority-boost WORKAROUND terminal (rollback): restore every
                // surviving renderer to Normal and close handles in the outer
                // finally, before the cover hide, on every rollback route (rapid
                // toggle, cancel, renderer failure, reconcile/commit-slot failure,
                // rejected reveal, dispose). Never skips the outgoing-native
                // restore ordering above it.
                _priorityScope.Close(generation, "rollback:" + reason);
                HideModeRevealCover();
            }
        }

        private void ApplyTransactionalSlotStates()
        {
            var snapshot = _modeTransitionController.Snapshot;
            var viewer = _modeTransitionController.GetSlotState(ApplicateMode.Viewer);
            var edit = _modeTransitionController.GetSlotState(ApplicateMode.Edit);
            _slotAdapter.ApplyTransactionalModeState(snapshot.RequestedMode, viewer, edit);
        }

        public void TryApplyLayoutSettledForActiveTransaction()
        {
            if (_disposed)
            {
                return;
            }

            var snapshot = _modeTransitionController.Snapshot;
            if (!snapshot.IsSwitching)
            {
                return;
            }

            if (!_slotAdapter.IsModeSlotLayoutSettled(snapshot.RequestedMode))
            {
                return;
            }

            if (_modeTransitionController.ApplyLayoutSettled(snapshot.ActiveGeneration))
            {
                QueueModeTransactionCommit(snapshot.ActiveGeneration, snapshot.RequestedMode);
            }
        }

        private void QueueModeTransactionCommit(long generation, ApplicateMode mode)
        {
            if (generation <= 0)
            {
                return;
            }

            _pendingModeTransactionCommitGeneration = generation;
            _pendingModeTransactionCommitMode = mode;
            if (Interlocked.Exchange(ref _modeTransactionCommitPending, 1) != 0)
            {
                return;
            }

            _scheduler.Post(CommitQueuedModeTransaction, DispatcherPriority.Render);
        }

        private void CommitQueuedModeTransaction()
        {
            Interlocked.Exchange(ref _modeTransactionCommitPending, 0);
            if (_disposed)
            {
                return;
            }

            var generation = _pendingModeTransactionCommitGeneration;
            var mode = _pendingModeTransactionCommitMode;
            _pendingModeTransactionCommitGeneration = 0;
            if (generation <= 0
                || generation != _activeModeTransactionGeneration
                || _activeModeTransactionTarget != mode)
            {
                if (generation > 0)
                {
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "bridge-transaction-stale-commit-discarded",
                        $"generation={generation} active={_activeModeTransactionGeneration} target={_activeModeTransactionTarget?.ToString() ?? "(null)"} requested={mode}");
                }

                return;
            }

            try
            {
                ApplyCommittedModeSlotStates(mode);
            }
            catch (Exception commitSlotEx)
            {
                // Symmetric with the rollback-path hardening (219870f): this commit
                // slot write runs while the outgoing native is still suppressed and
                // before the cover hides. An unguarded throw would skip the reveal +
                // cover hide and leave a stuck blank with no fallback timer. Route to
                // the same rollback the rejected-reveal branch uses so a visible native
                // is restored before anything uncovers.
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-transaction-commit-slot-failed",
                    $"generation={generation} mode={mode} exceptionType={commitSlotEx.GetType().Name}");
                RollbackActiveModeTransaction(
                    reason: "commit-slot-failed",
                    committedRollbackMode: _suppressedOutgoingMode,
                    applyOutgoingSlotState: true);
                return;
            }

            if (!_hostRevealIntents.RevealNativeRendererForCommittedTransaction(generation))
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-transaction-native-reveal-rejected",
                    $"generation={generation} mode={mode}");
                RollbackActiveModeTransaction(
                    reason: "rejected-reveal",
                    committedRollbackMode: _suppressedOutgoingMode,
                    applyOutgoingSlotState: true);
                return;
            }

            ApplicateTrace.DiagMs(
                "pane-seq",
                "host-hwnd-shown",
                $"path=bridge-transaction transactionGeneration={generation}");
            // Priority-boost WORKAROUND terminal (success): restore every surviving
            // renderer to Normal and close handles before active state is cleared
            // and before the cover animation.
            _priorityScope.Close(generation, "success");
            _modeTransitionController.ResetDisplayedMode(mode);
            _activeModeTransactionGeneration = 0;
            _activeModeTransactionTarget = null;
            _modeRevealCoverArmed = false;
            _slotAdapter.ClearTransactionGenerationContext();
            ClearSuppressedOutgoingNativeRendererForCompletedTransaction(
                generation,
                mode,
                reason: "success");
            HideModeRevealCoverAnimated();
            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-transaction-committed",
                $"generation={generation} mode={mode}");
        }

        private void ApplyCommittedModeSlotStates(ApplicateMode mode)
            => _slotAdapter.ApplyCommittedModeState(mode, applySlotState: true);

        private bool TryPrimeModeRevealCover()
        {
            if (!_cover.Show(_coverHost))
            {
                return false;
            }

            _coverHost.UpdateLayout();
            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-cover-visible",
                $"surface=window hostBounds={_coverHost.Bounds.Width:F0}x{_coverHost.Bounds.Height:F0}");
            return true;
        }

        private void QueueModeRevealCoveredReconcile()
        {
            if (Interlocked.Exchange(ref _modeRevealCoverContinuationPending, 1) != 0)
            {
                return;
            }

            var topLevel = TopLevel.GetTopLevel(_coverHost);
            if (topLevel is null)
            {
                ApplicateTrace.DiagMs("pane-seq", "bridge-cover-wait-frame", "path=dispatcher-fallback");
                _scheduler.Post(ContinueModeRevealCoveredReconcile, DispatcherPriority.Background);
                return;
            }

            ApplicateTrace.DiagMs("pane-seq", "bridge-cover-wait-frame", "path=animation-frame");
            topLevel.RequestAnimationFrame(_ =>
            {
                if (_disposed)
                {
                    Interlocked.Exchange(ref _modeRevealCoverContinuationPending, 0);
                    return;
                }

                ApplicateTrace.DiagMs("pane-seq", "bridge-cover-frame", "step=1");
                topLevel.RequestAnimationFrame(_ =>
                {
                    ApplicateTrace.DiagMs("pane-seq", "bridge-cover-frame", "step=2");
                    ContinueModeRevealCoveredReconcile();
                });
            });
        }

        private void ContinueModeRevealCoveredReconcile()
        {
            Interlocked.Exchange(ref _modeRevealCoverContinuationPending, 0);
            if (_disposed)
            {
                return;
            }

            _slotAdapter.ReconcileModeTransition();
        }

        private void HideModeRevealCover()
        {
            HideModeRevealCover(TimeSpan.Zero);
        }

        private void HideModeRevealCoverAnimated()
        {
            HideModeRevealCover(ApplicateMotion.ModeSwitchDuration(_getReadingPreferences()));
        }

        private void HideModeRevealCover(TimeSpan duration)
        {
            _cover.Hide(duration);
            ApplicateTrace.DiagMs("pane-seq", "bridge-cover-hidden");
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            if (_suppressedOutgoingMode is not null || _activeModeTransactionGeneration > 0)
            {
                RollbackActiveModeTransaction(
                    reason: "dispose",
                    committedRollbackMode: null,
                    applyOutgoingSlotState: false);
            }

            // Priority-boost WORKAROUND: unconditional close backstop. The
            // rollback above already closed the scope for any active generation;
            // this covers a scope left armed/elevated without an active
            // transaction. The compositor disposes the scope itself afterwards.
            _priorityScope.CloseAny("mode-session-dispose");

            _disposed = true;
            _hostRevealIntents.CommitCompleted -= OnTransactionCommitCompleted;
            _hostRevealIntents.MinimapSettled -= OnTransactionMinimapSettled;
            _hostRevealIntents.RendererSettled -= OnTransactionRendererSettled;
            _hostRevealIntents.TransactionRendererSettleProbeReady -= OnTransactionRendererSettleProbeReady;
            _hostRevealIntents.RendererFailed -= OnTransactionRendererFailed;
            HideModeRevealCover();
            _cover.Dispose();
        }
    }

    private sealed class MainWindowDocumentRevealState(MainWindowViewModel viewModel) : IApplicateDocumentRevealState
    {
        private readonly MainWindowViewModel _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add => _viewModel.PropertyChanged += value;
            remove => _viewModel.PropertyChanged -= value;
        }

        public event EventHandler? DocumentTransitionStarting
        {
            add => _viewModel.DocumentTransitionStarting += value;
            remove => _viewModel.DocumentTransitionStarting -= value;
        }

        public event EventHandler? SuppressNextDocumentReveal
        {
            add => _viewModel.SuppressNextDocumentReveal += value;
            remove => _viewModel.SuppressNextDocumentReveal -= value;
        }

        public event EventHandler<ThemeTransitionStartingEventArgs>? ThemeTransitionStarting
        {
            add => _viewModel.ThemeTransitionStarting += value;
            remove => _viewModel.ThemeTransitionStarting -= value;
        }

        public MarkdownSource? Document => _viewModel.Document;

        public ReadingPreferences ReadingPreferences => _viewModel.ReadingPreferences;

        public void ClearDocumentHeadings()
            => _viewModel.UpdateDocumentHeadings(Array.Empty<DocumentHeading>());
    }

    private sealed class MainWindowStartupRevealState(MainWindowViewModel viewModel) : IApplicateStartupRevealState
    {
        private readonly MainWindowViewModel _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add => _viewModel.PropertyChanged += value;
            remove => _viewModel.PropertyChanged -= value;
        }

        public MarkdownSource? Document => _viewModel.Document;

        public bool IsTocPreferredVisible => _viewModel.IsTocPreferredVisible;

        public bool HasDocumentHeadings => _viewModel.HasDocumentHeadings;
    }

    private sealed class WindowStartupRevealShell(Window window) : IApplicateStartupRevealShell
    {
        private readonly Window _window = window ?? throw new ArgumentNullException(nameof(window));
        private readonly Dictionary<EventHandler, EventHandler<SizeChangedEventArgs>> _sizeChangedHandlers = [];

        public Control CoverHost => _window;

        public double Opacity
        {
            get => _window.Opacity;
            set => _window.Opacity = value;
        }

        public event EventHandler? Opened
        {
            add
            {
                if (value is not null)
                {
                    _window.Opened += value;
                }
            }
            remove
            {
                if (value is not null)
                {
                    _window.Opened -= value;
                }
            }
        }

        public event EventHandler? SizeChanged
        {
            add
            {
                if (value is null)
                {
                    return;
                }

                EventHandler<SizeChangedEventArgs> handler = (sender, _) => value(sender, EventArgs.Empty);
                _sizeChangedHandlers[value] = handler;
                _window.SizeChanged += handler;
            }
            remove
            {
                if (value is not null && _sizeChangedHandlers.Remove(value, out var handler))
                {
                    _window.SizeChanged -= handler;
                }
            }
        }

        public event EventHandler? Closed
        {
            add
            {
                if (value is not null)
                {
                    _window.Closed += value;
                }
            }
            remove
            {
                if (value is not null)
                {
                    _window.Closed -= value;
                }
            }
        }
    }

    private sealed class ModeRevealCoverPresenter(ApplicateModeRevealCoverWindow cover)
        : IApplicateAirspaceCoverPresenter
    {
        private readonly ApplicateModeRevealCoverWindow _cover = cover ?? throw new ArgumentNullException(nameof(cover));

        public bool Show(Control host)
            => _cover.Show(host);

        public bool Show(Control host, ThemeVariant? themeVariant)
            => _cover.Show(host, themeVariant);

        public bool ShowStartupSplash(Control host, string? documentName)
            => _cover.ShowStartupSplash(host, documentName);

        public bool UpdateBrush(Control host, ThemeVariant? themeVariant)
            => _cover.UpdateBrush(host, themeVariant);

        public void Hide()
            => _cover.Hide();

        public void Hide(TimeSpan duration)
            => _cover.Hide(duration);

        public void Dispose()
            => _cover.Dispose();
    }

    private sealed class AvaloniaTwoFramePaintGate : IApplicateAirspacePaintGate
    {
        public void AfterTwoFrames(Control anchor, Action action)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentNullException.ThrowIfNull(action);

            var topLevel = TopLevel.GetTopLevel(anchor);
            if (topLevel is null)
            {
                Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
                return;
            }

            topLevel.RequestAnimationFrame(_ =>
            {
                topLevel.RequestAnimationFrame(_ => action());
            });
        }
    }

    private sealed class DispatcherAirspaceScheduler : IApplicateAirspaceScheduler
    {
        public void Post(Action action, DispatcherPriority priority)
            => Dispatcher.UIThread.Post(action, priority);

        public IApplicateAirspaceTimer CreateTimer(TimeSpan interval, EventHandler tick)
            => new DispatcherAirspaceTimer(interval, tick);
    }

    private sealed class DispatcherAirspaceTimer : IApplicateAirspaceTimer
    {
        private readonly DispatcherTimer _timer;
        private readonly EventHandler _tick;
        private bool _disposed;

        public DispatcherAirspaceTimer(TimeSpan interval, EventHandler tick)
        {
            _tick = tick ?? throw new ArgumentNullException(nameof(tick));
            _timer = new DispatcherTimer { Interval = interval };
            _timer.Tick += _tick;
        }

        public void Start()
            => _timer.Start();

        public void Stop()
            => _timer.Stop();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _timer.Stop();
            _timer.Tick -= _tick;
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();

        private EmptyDisposable()
        {
        }

        public void Dispose()
        {
        }
    }
}

internal interface IApplicateDocumentRevealState : INotifyPropertyChanged
{
    event EventHandler? DocumentTransitionStarting;

    event EventHandler? SuppressNextDocumentReveal;

    event EventHandler<ThemeTransitionStartingEventArgs>? ThemeTransitionStarting;

    MarkdownSource? Document { get; }

    ReadingPreferences ReadingPreferences { get; }

    void ClearDocumentHeadings();
}

internal interface IApplicateDocumentRevealSignals
{
    event EventHandler<ApplicateCommitCompletedEventArgs>? CommitCompleted;

    event EventHandler<ApplicateRendererFailureEvent>? RendererFailed;

    event EventHandler? DocumentRevealReady;

    event EventHandler? DocumentFirstPaint;

    event EventHandler? DocumentRenderInvalidated;
}

internal interface IApplicateStartupRevealState : INotifyPropertyChanged
{
    MarkdownSource? Document { get; }

    bool IsTocPreferredVisible { get; }

    bool HasDocumentHeadings { get; }
}

internal interface IApplicateStartupRevealSignals
{
    TimeSpan RendererSettleFallbackTimeout { get; }

    event EventHandler? DocumentRevealReady;

    event EventHandler<IReadOnlyList<DocumentHeading>>? HeadingsChanged;

    event EventHandler<ApplicateRendererFailureEvent>? RendererFailed;

    event EventHandler? RendererSettled;

    bool ShouldSkipRendererFrameWait(MarkdownSource? source, long transactionGeneration);

    void RequestRendererSettleProbe();
}

internal interface IApplicateModeRevealSession : IDisposable
{
    bool TryReconcile(ApplicateMode? requestedMode, bool modeSlotSwitch);

    void TryApplyLayoutSettledForActiveTransaction();
}

internal interface IApplicateModeTransitionSlotAdapter
{
    void ApplyTransactionGenerationContext(ApplicateMode requestedMode, long generation);

    void ClearTransactionGenerationContext();

    void ApplyTransactionalModeState(
        ApplicateMode requestedMode,
        ApplicateModeSlotState viewer,
        ApplicateModeSlotState edit);

    void ApplyCommittedModeState(ApplicateMode mode, bool applySlotState);

    bool IsModeSlotLayoutSettled(ApplicateMode mode);

    void ReconcileModeTransition();
}

internal readonly record struct ApplicateModeSlotState(
    bool IsVisible,
    bool IsInteractive,
    double Opacity);

internal readonly record struct ApplicateModeTransitionSnapshot(
    ApplicateMode DisplayedMode,
    ApplicateMode RequestedMode,
    long ActiveGeneration,
    bool IsSwitching,
    bool IsReadyToCommit,
    bool IsAborted,
    bool LayoutSettled,
    bool CommitCompleted,
    bool MinimapSettled,
    bool RendererSettled);

internal sealed class ApplicateModeTransitionController
{
    private long _nextGeneration;
    private long _activeGeneration;
    private ApplicateMode _displayedMode;
    private ApplicateMode _requestedMode;
    private bool _layoutSettled;
    private bool _commitCompleted;
    private bool _minimapSettled;
    private bool _rendererSettled;
    private bool _isAborted;

    public ApplicateModeTransitionController(ApplicateMode displayedMode)
    {
        _displayedMode = displayedMode;
        _requestedMode = displayedMode;
    }

    public ApplicateModeTransitionSnapshot Snapshot => new(
        _displayedMode,
        _requestedMode,
        _activeGeneration,
        _activeGeneration > 0,
        _activeGeneration > 0 && _layoutSettled && _commitCompleted && _minimapSettled && _rendererSettled,
        _isAborted,
        _layoutSettled,
        _commitCompleted,
        _minimapSettled,
        _rendererSettled);

    public long RequestMode(ApplicateMode requestedMode)
    {
        if (_activeGeneration > 0 && requestedMode == _requestedMode)
        {
            return _activeGeneration;
        }

        _requestedMode = requestedMode;
        _isAborted = false;

        if (requestedMode == _displayedMode)
        {
            ClearActiveTransaction();
            return 0;
        }

        _activeGeneration = checked(++_nextGeneration);
        _layoutSettled = false;
        _commitCompleted = false;
        _minimapSettled = false;
        _rendererSettled = false;
        return _activeGeneration;
    }

    public void ResetDisplayedMode(ApplicateMode displayedMode)
    {
        _displayedMode = displayedMode;
        _requestedMode = displayedMode;
        _isAborted = false;
        ClearActiveTransaction();
    }

    public bool ApplyLayoutSettled(long generation)
    {
        if (!IsActiveGeneration(generation))
        {
            return false;
        }

        _layoutSettled = true;
        return TryCommit();
    }

    public bool ApplyCommitCompleted(long generation, ApplicateMode mode)
    {
        if (!IsActiveGeneration(generation) || mode != _requestedMode)
        {
            return false;
        }

        _commitCompleted = true;
        return TryCommit();
    }

    public bool ApplyMinimapSettled(long generation)
    {
        if (!IsActiveGeneration(generation))
        {
            return false;
        }

        _minimapSettled = true;
        return TryCommit();
    }

    public bool ApplyRendererSettled(long generation)
    {
        if (!IsActiveGeneration(generation))
        {
            return false;
        }

        _rendererSettled = true;
        return TryCommit();
    }

    public bool ApplyRendererFailed(long generation)
    {
        if (!IsActiveGeneration(generation))
        {
            return false;
        }

        _isAborted = true;
        ClearActiveTransaction();
        return true;
    }

    public ApplicateModeSlotState GetSlotState(ApplicateMode mode)
    {
        if (_activeGeneration > 0)
        {
            if (mode == _displayedMode)
            {
                return new ApplicateModeSlotState(
                    IsVisible: true,
                    IsInteractive: false,
                    Opacity: 1.0);
            }

            if (mode == _requestedMode)
            {
                return new ApplicateModeSlotState(
                    IsVisible: true,
                    IsInteractive: false,
                    Opacity: 0.0);
            }
        }
        else if (mode == _displayedMode)
        {
            return new ApplicateModeSlotState(
                IsVisible: true,
                IsInteractive: true,
                Opacity: 1.0);
        }

        return new ApplicateModeSlotState(
            IsVisible: false,
            IsInteractive: false,
            Opacity: 0.0);
    }

    private bool IsActiveGeneration(long generation)
        => generation > 0 && generation == _activeGeneration;

    private bool TryCommit()
    {
        if (_activeGeneration == 0
            || !_layoutSettled
            || !_commitCompleted
            || !_minimapSettled
            || !_rendererSettled)
        {
            return false;
        }

        _displayedMode = _requestedMode;
        _isAborted = false;
        ClearActiveTransaction();
        return true;
    }

    private void ClearActiveTransaction()
    {
        _activeGeneration = 0;
        _layoutSettled = false;
        _commitCompleted = false;
        _minimapSettled = false;
        _rendererSettled = false;
    }
}

internal interface IApplicateThemeRevealSignals
{
    event EventHandler<ApplicateRendererFailureEvent>? RendererFailed;

    event EventHandler<ApplicateWebThemeChangeSentEventArgs>? ThemeChangeSent;

    event EventHandler<ApplicateWebThemeAppliedEventArgs>? ThemeApplied;

    bool HasLoadedDocumentForSource(MarkdownSource? source);
}

internal interface IApplicateStartupRevealShell
{
    Control CoverHost { get; }

    double Opacity { get; set; }

    event EventHandler? Opened;

    event EventHandler? SizeChanged;

    event EventHandler? Closed;
}

internal interface IApplicateAirspaceCoverPresenter : IDisposable
{
    bool Show(Control host);

    bool Show(Control host, ThemeVariant? themeVariant);

    bool ShowStartupSplash(Control host, string? documentName);

    bool UpdateBrush(Control host, ThemeVariant? themeVariant);

    void Hide();

    void Hide(TimeSpan duration);
}

internal interface IApplicateAirspacePaintGate
{
    void AfterTwoFrames(Control anchor, Action action);
}

internal interface IApplicateAirspaceScheduler
{
    void Post(Action action, DispatcherPriority priority);

    IApplicateAirspaceTimer CreateTimer(TimeSpan interval, EventHandler tick);
}

internal interface IApplicateAirspaceTimer : IDisposable
{
    void Start();

    void Stop();
}
