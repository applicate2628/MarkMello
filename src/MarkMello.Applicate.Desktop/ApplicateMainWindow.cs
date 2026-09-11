using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkMello.Application.Abstractions;
using MarkMello.Applicate.Desktop.Accessibility;
using MarkMello.Applicate.Desktop.Activation;
using MarkMello.Applicate.Desktop.Diagnostics;
using MarkMello.Applicate.Desktop.Editing;
using MarkMello.Applicate.Desktop.Rendering;
using MarkMello.Applicate.Desktop.Views;
using MarkMello.Domain;
using MarkMello.Presentation;
using MarkMello.Presentation.Accessibility;
using MarkMello.Presentation.ViewModels;
using MarkMello.Presentation.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MarkMello.Applicate.Desktop;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "_siblingMountBridge is disposed via the Window.Closed event handler — Avalonia Windows have a deterministic close lifecycle and IDisposable on Window is not the appropriate pattern.")]
public sealed class ApplicateMainWindow : MainWindow
{
    // Real bounds so WebView2 initialises correctly; Margin pushes the HWND
    // far enough offscreen that no part of it intersects the visible window
    // even on multi-monitor setups. HorizontalAlignment.Left +
    // VerticalAlignment.Top stop the panel from stretching to fill BodyPanel.
    // Evidence: scratch smoke at .scratch/webview-smoke/run.out.txt verified
    // the MarkMello renderer reaches all readiness gates with viewport
    // 640x360 while parked at Margin=-5000 with these settings.
    private const double WarmupPanelWidth = 1024;
    private const double WarmupPanelHeight = 768;
    private static readonly Thickness WarmupPanelMargin = new(-5000, 0, 0, 0);

    // TOC column resize bounds. While the TOC is visible the column carries
    // these as MinWidth/MaxWidth so Avalonia's GridSplitter clamps the drag to
    // [min, max] live — verified against Avalonia 12 GridSplitter
    // .GetDeltaConstraints, which derives its delta limits from each
    // definition's UserMinSize/UserMaxSize. MinWidth is dropped to 0 when the
    // TOC is hidden because it is a hard floor that would otherwise keep the
    // column 160px wide even with Width=0.
    private const double TocColumnMinWidth = 160;
    private const double TocColumnMaxWidth = 480;
    private const double TocColumnDefaultWidth = 240;

    // The inactive edit-preview prime warms Ctrl+E by rendering the active
    // document on the edit WebView before the user switches modes. Small docs
    // can prime immediately; heavy docs wait until the viewer has committed
    // and had one short post-reveal quiet period, so startup/tab reveal is not
    // taxed but the first edit transition is warmed without a visible pause.
    // Perf (tab-switch reveal stability): 0 = NO document primes the off-screen
    // edit-preview SYNCHRONOUSLY inside the reveal window. Every doc now routes
    // through the delayed ScheduleDelayedHeavyPrime path (~300ms after reveal-ready),
    // so the prime's second full render no longer contends with the viewer reveal on
    // the shared UI/GPU thread -- this trims the cross-switch latency variance. The
    // first Ctrl+E after a switch warms ~300ms later, the already-accepted heavy-doc
    // tradeoff, now applied to all sizes. Edit-mode correctness is unchanged.
    private const int InactiveEditPrimeImmediateMaxDocumentContentLength = 0;
    private const int InactiveEditPrimeVeryHeavyDocumentContentLength = 1024 * 1024;
    private static readonly TimeSpan InactiveEditPrimeHeavyDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan InactiveEditPrimeVeryHeavyDelay = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan SecondaryWebViewPreWarmDelay = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan SecondaryWebViewPreWarmFallbackDelay = TimeSpan.FromSeconds(4);

    private Panel? _tabsContentPanel;
    private ApplicateSiblingMountBridge? _siblingMountBridge;
    private ApplicateModeTransactionHostRouter? _modeTransactionHostRouter;
    private ApplicateAirspaceCompositor? _airspaceCompositor;
    private DocumentHealthAccessibilityComposition? _documentHealthAccessibilityComposition;
    private DocumentHealthBannerLiveRegion? _documentHealthBannerLiveRegion;
    private MarkMello.Presentation.Views.EditWorkspaceView? _editWorkspaceView;
    private readonly ApplicateMountPoints _mountPoints;
    private bool _editModeHotkeyDown;

    public ApplicateMainWindow(
        MainWindowViewModel viewModel,
        StartupSmokeTestOptions startupSmokeTestOptions,
        ISettingsStore settings,
        ApplicateSingleInstanceService? singleInstance = null)
        : base(viewModel, startupSmokeTestOptions, settings)
    {
        ApplicateTrace.DiagMs("startup-applicate-window", "applicate-ctor-start");
        _mountPoints = ApplicateMountPoints.Resolve(this);
        var holdStartupDocumentReveal = ShouldHoldStartupDocumentReveal();
        if (holdStartupDocumentReveal)
        {
            ApplicateTrace.DiagMs("startup-applicate-window", "startup-window-reveal-gated");
        }
        var viewerTemplate = new ApplicateViewerTemplate();
        DataTemplates.Insert(0, viewerTemplate);
        InstallViewerHostTemplate(viewerTemplate);
        ApplicateTrace.DiagMs("startup-applicate-window", "install-warmup-panel-start");
        InstallSharedWebViewWarmupPanel();
        ApplicateTrace.DiagMs("startup-applicate-window", "install-warmup-panel-end");
        // PE r2 item A: trigger pre-warm IMMEDIATELY after the warmup panel is
        // populated so the shell asset-bundle load, file write, Navigate, and
        // document-ready IPC can overlap with the remaining ctor work (install-
        // tabs, install-sibling-views, WebView2 controller init) and the base
        // class's Window-Opened firing, instead of racing the user's first
        // RequestRender out of the Opened-event reveal at ms~1300.
        InstallSharedWebViewPreWarm();
        ApplicateTrace.DiagMs("startup-applicate-window", "install-tabs-start");
        InstallTabsAndWelcome();
        ApplicateTrace.DiagMs("startup-applicate-window", "install-tabs-end");
        ApplicateTrace.DiagMs("startup-applicate-window", "install-sibling-views-start");
        InstallSiblingMountedViews(
            viewModel,
            skipInitialViewerDocumentSwitchCover: holdStartupDocumentReveal);
        ApplicateTrace.DiagMs("startup-applicate-window", "install-sibling-views-end");
        if (holdStartupDocumentReveal)
        {
            InstallStartupDocumentRevealGate(viewModel);
        }
        MarkStartupDocumentPublishReady();
        InstallHostShortcutBridge(viewModel);
        InstallActiveDocumentBridge(viewModel);
        InstallSingleInstanceActivationBridge(viewModel, singleInstance);
        InstallPopupZOrderFollow(viewModel);
        InstallNoticePopupActivationFollow();
        InstallPopupFadeIn();
        InstallUnifiedScrollBarStyle();
        InstallEditModeDragSuppression(viewModel);
        InstallApplicateRendererPolicy(viewModel);
        RemoveInheritedEditModeKeyBindings();
        InstallEditModeHotkeyRepeatGate(viewModel);
        InstallTabHotkeys();
        InstallDocumentHealthBannerEscape(viewModel);
        InstallDocumentHealthReviewEnter(viewModel);
        Opened += OnApplicateAccessibilityOpened;
        Opened += (_, _) => Title = $"{Title} [Applicate overlay]";
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
            InstallStatusHintAboveWebView,
            Avalonia.Threading.DispatcherPriority.Loaded);
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => InstallDocumentHealthBannerOverlay(viewModel),
            Avalonia.Threading.DispatcherPriority.Loaded);
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => InstallExportFailureNoticeOverlay(viewModel),
            Avalonia.Threading.DispatcherPriority.Loaded);
        // Start the recurring background update check once the window is shown
        // (the one-shot startup check already runs from InitializeAsync). The VM
        // owns the timer; the matching StopPeriodicUpdateChecks() is in
        // OnApplicateMainWindowClosed so the timer is torn down on close.
        Opened += (_, _) => viewModel.StartPeriodicUpdateChecks();
        ApplicateTrace.DiagMs("startup-applicate-window", "applicate-ctor-end");
    }

    private static void MarkStartupDocumentPublishReady()
    {
        App.Services?
            .GetService<ApplicateRendererReadinessService>()?
            .MarkStartupDocumentPublishReady();
        ApplicateTrace.DiagMs("startup-applicate-window", "startup-document-publish-ready");
    }

    internal static DocumentHealthAccessibilityComposition? CreateDocumentHealthAccessibilityComposition(
        Visual root,
        IAccessibilityAnnouncementSink announcementSink,
        Action<AccessibilityAnnouncementFailure>? failureObserver = null)
    {
        var composition = new DocumentHealthAccessibilityComposition(
            announcementSink,
            failureObserver);
        if (composition.TryAttachSheet(root))
        {
            return composition;
        }

        composition.Dispose();
        return null;
    }

    private void OnApplicateAccessibilityOpened(object? sender, EventArgs e)
    {
        Opened -= OnApplicateAccessibilityOpened;
        var hwnd = IsVisible
            ? TryGetPlatformHandle()?.Handle ?? IntPtr.Zero
            : IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            ApplicateTrace.Diag(
                "accessibility-notification",
                "composition-skipped",
                "reason=root-hwnd-unavailable");
            return;
        }

        var sink = new WindowsAccessibilityNotificationSink(hwnd);
        _documentHealthAccessibilityComposition = CreateDocumentHealthAccessibilityComposition(
            this,
            sink,
            ReportAccessibilityAnnouncementFailure);
        if (_documentHealthAccessibilityComposition is null)
        {
            ApplicateTrace.Diag(
                "accessibility-notification",
                "composition-skipped",
                "reason=review-sheet-not-singleton");
        }
    }

    private static void ReportAccessibilityAnnouncementFailure(
        AccessibilityAnnouncementFailure failure)
        => ApplicateTrace.Diag(
            "accessibility-notification",
            "raise-failed",
            $"failure={failure.FailureId} severity={failure.Severity} activity={failure.ActivityId} exception={failure.Cause?.GetType().Name ?? "none"}");


    // THE window-side observation of the persisted session, and the single owner of every window-side
    // read of it. Before this field the hold decision below and the posted bridge restore each read the
    // store independently and nothing reconciled them: when the first read succeeded and the second
    // failed, the reveal gate was installed while nothing restored, so the covered window waited on the
    // compositor's 15s fallback for a document that never arrived
    // (work-items/bugs/2026-07-26-reveal-gate-held-for-a-document-that-never-arrives.md).
    //
    // Three states, all load-bearing -- which is why this is a memoized Task and not a nullable
    // ApplicateSession? field, a shape that can only express two:
    //   field null       NOT ATTEMPTED. Command-line activation returns from the hold decision before
    //                    any read, so the bridge legitimately performs the first one.
    //   task -> null     ATTEMPTED but NOT OBSERVED (d13). Never re-attempted: a retry IS the second,
    //                    contradicting read this owner exists to remove.
    //   task -> session  OBSERVED.
    // Collapsing "not attempted" into "unobserved" would give command-line startup a synchronous
    // session read it does not need; collapsing it the other way would let an unobserved read be
    // retried and disagree with itself.
    //
    // UI-thread-only by construction (the constructor and one dispatcher post), so the memoization
    // needs no lock.
    private Task<ApplicateSession?>? _startupSessionObservation;

    private Task<ApplicateSession?> ObserveStartupSessionOnce()
        => _startupSessionObservation ??= LoadStartupSessionOnceAsync();

    /// <summary>
    /// The one physical window-side session read. Every way it can fail -- no service provider, no
    /// registration, a throwing store -- normalises to <c>null</c> HERE and only here, so "could not
    /// observe" has a single owner and a single spelling. It must never coalesce to
    /// <see cref="ApplicateSession.Empty"/>: d13 keeps observed-empty distinct from could-not-observe,
    /// and the bridge's refusal to persist over an unobserved baseline is derived from this result.
    /// <c>ConfigureAwait(false)</c> is load-bearing -- the hold decision below blocks on this task on
    /// the UI thread, so the continuation must not be posted back to the dispatcher.
    /// </summary>
    private static async Task<ApplicateSession?> LoadStartupSessionOnceAsync()
    {
        try
        {
            var sessionStore = App.Services?.GetService<IApplicateSessionStore>();
            if (sessionStore is null)
            {
                return null;
            }

            return await sessionStore.LoadAsync().ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private bool ShouldHoldStartupDocumentReveal()
    {
        var startupPath = App.Services?.GetService<ICommandLineActivation>()?.GetActivationFilePath();
        if (!string.IsNullOrWhiteSpace(startupPath))
        {
            // Returns BEFORE ObserveStartupSessionOnce below, deliberately: command-line activation
            // already knows its document, so this path must not gain a synchronous session read.
            // The observation stays NOT ATTEMPTED and the bridge performs the first and only one.
            return true;
        }

        var session = ObserveStartupSessionOnce().GetAwaiter().GetResult();
        if (session is null)
        {
            // d13: the persisted state could not be observed, so there is no startup document to
            // hold the reveal for. Explicit rather than `?.` -- it keeps the fail-closed decision
            // greppable instead of hiding it in operator semantics. Every failure that used to be
            // caught here (absent registration, throwing store) now arrives as this same null,
            // normalised by the owner above; a second catch at this height would be a second
            // owner for one invariant. The two calls that remain below are documented not to
            // throw -- ApplicateSession.GetStartupDocumentPath is a pure scan of its own list, and
            // File.Exists returns false rather than raising (the same documented behaviour
            // JsonApplicateSessionStore.cs:33-40 relies on).
            return false;
        }

        var restoredStartupPath = session.GetStartupDocumentPath();
        return !string.IsNullOrWhiteSpace(restoredStartupPath)
               && System.IO.File.Exists(restoredStartupPath);
    }

    private void InstallStartupDocumentRevealGate(MainWindowViewModel viewModel)
    {
        var hostProvider = App.Services?.GetService<IApplicateSharedWebViewHostProvider>();
        var viewerHost = hostProvider?.ViewerHost ?? App.Services?.GetService<IApplicateSharedWebViewHost>();
        if (_airspaceCompositor is null)
        {
            Opacity = 1;
            ApplicateTrace.DiagMs(
                "startup-applicate-window",
                "startup-window-reveal-released",
                "reason=no-viewer-host");
            return;
        }

        _airspaceCompositor.RegisterStartupSession(this, viewerHost, viewModel);
    }

    // Status-hint Border (Ctrl+O / Ctrl+E / Ctrl+, hotkeys at bottom-right
    // in MainWindow.axaml line 416-500) lives in MainWindow's own visual
    // tree, so the native WebView2 child HWND covers it via Win32 airspace
    // — invisible to the user in both reader and edit mode. Fix: after the
    // window is opened (visual tree fully realized), reparent the Border
    // into a Popup with ShouldUseOverlayLayer="False". Avalonia renders
    // such a popup as a separate transient top-level window on Win32, and
    // top-level windows always stack above their owner's child HWNDs.
    private Avalonia.Controls.Primitives.Popup? _statusHintPopup;
    private Avalonia.Controls.Primitives.Popup? _healthBannerPopup;
    private Avalonia.Controls.Primitives.Popup? _exportFailureNoticePopup;

    // Ctrl+1..9 activates the open document at that 1-based ordinal index.
    // Browser convention: Ctrl+9 jumps to the LAST tab rather than the 9th
    // (so users with many tabs always have a "go to end" shortcut). The
    // handler is bubble-routed so child controls (TextBox, WebView2 HWND)
    // can still see and own the keystroke if they are focused and want it;
    // we only act when no descendant has handled the event yet.
    private void InstallTabHotkeys()
    {
        AddHandler(KeyDownEvent, OnTabHotkey, RoutingStrategies.Bubble, handledEventsToo: false);
    }

    private void OnTabHotkey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }

        var ordinal = e.Key switch
        {
            Key.D1 => 1,
            Key.D2 => 2,
            Key.D3 => 3,
            Key.D4 => 4,
            Key.D5 => 5,
            Key.D6 => 6,
            Key.D7 => 7,
            Key.D8 => 8,
            Key.D9 => 9,
            _ => 0,
        };
        if (ordinal == 0)
        {
            return;
        }

        if (TryActivateTabOrdinal(ordinal))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// <c>Escape</c> dismisses the document-health banner. It lives at WINDOW level,
    /// not inside the banner, because the banner is a status message that must never
    /// take keyboard focus (WCAG 2.2 AA, 4.1.3): its popup is a non-focusable separate
    /// top-level, so <c>Tab</c> does not reach the dismiss button and a key handler
    /// attached inside it would never fire.
    /// <para>
    /// It YIELDS to every higher-priority <c>Escape</c> consumer rather than racing
    /// them, in the order a reader would expect: a modal dirty prompt, then the banner's
    /// own review sheet, then an open overlay panel (settings / app menu / export /
    /// recent / about / updates), then edit mode — where <c>Escape</c> belongs to the
    /// editor. Bubble-routed with <c>handledEventsToo: false</c>, so a focused descendant
    /// that already consumed the key (a selection in the native document view, a text
    /// box) keeps it — which is how the review sheet, whose focus trap makes it that
    /// descendant, gets the key first and cancels itself instead of dismissing the
    /// banner underneath.
    /// </para>
    /// <para>
    /// Known limitation, stated rather than hidden: keystrokes delivered to the
    /// WebView2 HWND never enter Avalonia's routed-event tree, so this fires only
    /// while managed chrome holds focus. The labelled Dismiss button remains the
    /// pointer path in every case.
    /// </para>
    /// </summary>
    private void InstallDocumentHealthBannerEscape(MainWindowViewModel viewModel)
    {
        AddHandler(
            KeyDownEvent,
            (_, e) =>
            {
                if (e.Key != Key.Escape
                    || !viewModel.IsDocumentHealthBannerVisible
                    || viewModel.IsDirtyPromptOpen
                    || viewModel.IsDocumentHealthReviewOpen
                    || viewModel.HasOpenOverlay
                    || viewModel.IsEditMode)
                {
                    return;
                }

                if (viewModel.DismissDocumentHealthBannerCommand.CanExecute(null))
                {
                    viewModel.DismissDocumentHealthBannerCommand.Execute(null);
                    e.Handled = true;
                }
            },
            RoutingStrategies.Bubble,
            handledEventsToo: false);
    }

    /// <summary>
    /// Window-level <c>Enter</c> opens the review sheet while the banner is visible.
    ///
    /// <para>Installed here rather than on the banner's own button for the same reason
    /// its <c>Escape</c> is: the banner lives in a non-focusable Popup, so its buttons
    /// are not in the window's tab order and a keyboard user has no path to them at all.
    /// Adding a second button behind that gap without a keyboard path would be a NEW
    /// WCAG 2.1.1 failure introduced here, not an inherited one.</para>
    ///
    /// <para>The guard clauses mirror the dismiss handler's clause for clause, and the
    /// pair then reads as what it is: <c>Enter</c> acts on the notice, <c>Escape</c>
    /// dismisses it. <c>IsEditMode</c> is excluded because there <c>Enter</c> is typing;
    /// edit-mode entry to the sheet is pointer-only, which is a real residual rather than
    /// something this handler papers over.</para>
    /// </summary>
    private void InstallDocumentHealthReviewEnter(MainWindowViewModel viewModel)
    {
        AddHandler(
            KeyDownEvent,
            (_, e) =>
            {
                if (e.Key != Key.Enter
                    || !viewModel.IsDocumentHealthBannerVisible
                    || viewModel.IsDirtyPromptOpen
                    || viewModel.IsDocumentHealthReviewOpen
                    || viewModel.HasOpenOverlay
                    || viewModel.IsEditMode)
                {
                    return;
                }

                if (viewModel.OpenDocumentHealthReviewCommand.CanExecute(null))
                {
                    viewModel.OpenDocumentHealthReviewCommand.Execute(null);
                    e.Handled = true;
                }
            },
            RoutingStrategies.Bubble,
            handledEventsToo: false);
    }

    private static bool TryActivateTabOrdinal(int ordinal)
    {
        if (ordinal <= 0 || ordinal > 9)
        {
            return false;
        }

        var openDocs = App.Services?.GetService<IOpenDocumentsService>();
        if (openDocs is null || openDocs.OpenDocuments.Count == 0)
        {
            return false;
        }

        var docs = openDocs.OpenDocuments;
        var index = ordinal == 9
            ? docs.Count - 1
            : System.Math.Min(ordinal - 1, docs.Count - 1);

        var target = docs[index];
        if (!ReferenceEquals(target, openDocs.ActiveDocument))
        {
            openDocs.Activate(target);
        }

        return true;
    }

    private static int? TryReadHostShortcutTabOrdinal(string combo)
    {
        const string prefix = "ctrl+";
        if (!combo.StartsWith(prefix, System.StringComparison.Ordinal)
            || combo.Length != prefix.Length + 1)
        {
            return null;
        }

        var digit = combo[prefix.Length];
        return digit is >= '1' and <= '9'
            ? digit - '0'
            : null;
    }

    private void InstallEditModeHotkeyRepeatGate(MainWindowViewModel viewModel)
    {
        AddHandler(
            KeyDownEvent,
            (_, e) => OnEditModeHotkeyKeyDown(viewModel, e),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            KeyUpEvent,
            OnEditModeHotkeyKeyUp,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    private void RemoveInheritedEditModeKeyBindings()
    {
        for (var index = KeyBindings.Count - 1; index >= 0; index--)
        {
            if (KeyBindings[index].Gesture is { Key: Key.E } gesture
                && HasEditModeHotkeyModifier(gesture.KeyModifiers)
                && !gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)
                && !gesture.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                KeyBindings.RemoveAt(index);
            }
        }
    }

    private void OnEditModeHotkeyKeyDown(MainWindowViewModel viewModel, KeyEventArgs e)
    {
        if (!IsEditModeHotkey(e))
        {
            return;
        }

        e.Handled = true;
        if (_editModeHotkeyDown)
        {
            return;
        }

        _editModeHotkeyDown = true;
        if (viewModel.ToggleEditModeCommand.CanExecute(null))
        {
            viewModel.ToggleEditModeCommand.Execute(null);
        }
    }

    private void OnEditModeHotkeyKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.E or Key.LeftCtrl or Key.RightCtrl or Key.LWin or Key.RWin
            || !HasEditModeHotkeyModifier(e.KeyModifiers))
        {
            _editModeHotkeyDown = false;
        }
    }

    private static bool IsEditModeHotkey(KeyEventArgs e)
        => e.Key == Key.E
           && HasEditModeHotkeyModifier(e.KeyModifiers)
           && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
           && !e.KeyModifiers.HasFlag(KeyModifiers.Shift);

    private static bool HasEditModeHotkeyModifier(KeyModifiers modifiers)
        => modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta);

    private void InstallStatusHintAboveWebView()
    {
        if (_statusHintPopup is not null)
        {
            return;
        }

        var bodyPanel = _mountPoints.BodyPanel;
        if (bodyPanel is null)
        {
            return;
        }

        var statusBorder = bodyPanel.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("mm-status"));
        if (statusBorder is null)
        {
            return;
        }

        // RETIRE upstream's in-tree instance — never MOVE it. Upstream places it as a
        // sibling overlay over BodyPanel with ZIndex=300, which is ineffective against
        // WebView2's Win32 airspace; leaving it in place would also double-draw the hint
        // wherever the WebView does not cover the body. Removing it only DETACHES it, and
        // a detached control is inert to this window's layout: Avalonia's
        // LayoutManager.InvalidateArrange guards on IsAttachedToVisualTree and skips a
        // detached control silently. It is never re-hosted anywhere.
        //
        // WHY IT IS NOT RE-HOSTED — this is the whole point of the shape below.
        // Re-parenting this subtree while it was still ATTACHED is what crashed the app
        // at startup with 0xC000041D (STATUS_FATAL_USER_CALLBACK_EXCEPTION). The chain is
        // settled by five byte-identical crash dumps; see
        // work-items/bugs/2026-08-01-app-crashes-on-session-with-nine-documents.md:
        //
        //   The 24 nodes of this subtree get queued into the SHELL's LayoutManager
        //   `_toArrange` while rooted in the shell. `IsOpen = true` below opens the Popup;
        //   its PopupRoot positions itself through WindowImpl.set_Position → SetWindowPos,
        //   and that kernel call re-enters the SHELL's window procedure, which runs the
        //   shell's arrange pass synchronously. Arrange() now walks up into an unmeasured
        //   PopupRoot and returns AncestorMeasureInvalid for all 24, so they defer into
        //   `_toArrangeAfterMeasure`; the drain then calls InvalidateArrange on a control
        //   whose layout root is no longer that manager's owner, and the ArgumentException
        //   escapes the window procedure.
        //
        // A LIVE control whose layout root changed is the only thing that produces that
        // throw — so the hint's content is BUILT FRESH below and has never been in the
        // shell's tree. That is the same shape InstallDocumentHealthBannerOverlay and
        // InstallExportFailureNoticeOverlay already use, and the reason neither of them
        // has ever raised this. Do not "optimise" this back into moving the upstream
        // Border: the crash returns, and it returns only under startup load.
        if (statusBorder.Parent is Panel currentParent)
        {
            currentParent.Children.Remove(statusBorder);
        }

        _statusHintPopup = new Avalonia.Controls.Primitives.Popup
        {
            PlacementTarget = bodyPanel,
            Placement = Avalonia.Controls.PlacementMode.AnchorAndGravity,
            PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.BottomRight,
            PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.TopLeft,
            // Keep the bottom-right status hint pinned to the BOTTOM. The default
            // positioner flips it to the TOP when the window's bottom is off-screen,
            // and the flipped position lands on the tab strip. Allow horizontal flip
            // + sliding to stay on-screen, but drop FlipY so it never jumps up onto
            // the tabs — it slides to the visible bottom edge instead.
            PlacementConstraintAdjustment =
                Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.FlipX
                | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideX
                | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideY,
            ShouldUseOverlayLayer = false,
            IsLightDismissEnabled = false,
            OverlayDismissEventPassThrough = true,
            Topmost = false,
            Focusable = false,
            Child = BuildStatusHint(),
        };

        // Append the Popup itself as a child of bodyPanel so Avalonia keeps
        // it in the logical tree (DataContext inheritance for bindings on
        // the inner Border still works through PlacementTarget anchor).
        bodyPanel.Children.Add(_statusHintPopup);
        _statusHintPopup.IsOpen = true;
    }

    private void InstallDocumentHealthBannerOverlay(MainWindowViewModel viewModel)
    {
        if (_healthBannerPopup is not null)
        {
            return;
        }

        var bodyPanel = _mountPoints.BodyPanel;
        if (bodyPanel is null)
        {
            return;
        }

        // Anchored at the BOTTOM of the body; the export-failure notice takes the
        // right edge mid-height, so the two never overlap.
        _documentHealthBannerLiveRegion = BuildDocumentHealthBanner(
            viewModel,
            _documentHealthAccessibilityComposition);
        _healthBannerPopup = CreateBodyNoticePopup(
            bodyPanel,
            Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.Bottom,
            Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.Top,
            _documentHealthBannerLiveRegion.Owner);
        bodyPanel.Children.Add(_healthBannerPopup);
        _documentHealthBannerLiveRegion.AttachPopup(_healthBannerPopup, this);
    }

    /// <summary>
    /// Export-failure notice: a failed export must report itself WITHOUT
    /// replacing the document view (setting ViewState.LoadError did exactly that
    /// and cost the user their reading position for a locked destination file).
    /// Anchored to the middle of BodyPanel's RIGHT edge and, being a Popup, it
    /// neither resizes nor shifts the document underneath it.
    /// </summary>
    private void InstallExportFailureNoticeOverlay(MainWindowViewModel viewModel)
    {
        if (_exportFailureNoticePopup is not null)
        {
            return;
        }

        var bodyPanel = _mountPoints.BodyPanel;
        if (bodyPanel is null)
        {
            return;
        }

        // BodyPanel — NOT ViewerContentSlot, which an earlier revision targeted to
        // clear the tab strip. That slot carries IsVisible="{Binding IsViewer}"
        // (MainWindow.axaml), and this notice deliberately OUTLIVES viewer mode:
        // IsExportFailureNoticeVisible stays true for as long as the failure's
        // document is active, so switching to edit mode after a failed export would
        // leave the popup anchored to a zero-bounds, invisible control. A notice
        // whose lifetime is document-scoped must not hang off a mode-scoped anchor.
        // BodyPanel is also the anchor the status hint and the health banner already
        // use, so all three notices share one placement owner.
        //
        // CENTRED on the body. The earlier right-edge anchor was chosen only to dodge
        // the tab strip without measuring its height at runtime, and it read as a stray
        // card parked in a corner rather than as an alert ("почему оно не в центре
        // появляется а где-то сбоку"). Centring satisfies the original constraint by
        // construction — the centre of the body cannot reach the tab strip at its top —
        // and it still clears the status hint (BottomRight) and health banner (Bottom),
        // because the card is far shorter than the body it is centred in.
        var noticeCard = BuildExportFailureNotice();
        _exportFailureNoticePopup = CreateBodyNoticePopup(
            bodyPanel,
            Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.Right,
            Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.Left,
            noticeCard,
            Avalonia.Controls.PlacementMode.Center);
        _exportFailureNoticePopup.Opened += (_, _) => PlayNoticeEntry(noticeCard);
        bodyPanel.Children.Add(_exportFailureNoticePopup);

        BindNoticeVisibility(
            _exportFailureNoticePopup,
            viewModel,
            nameof(MainWindowViewModel.IsExportFailureNoticeVisible),
            () => viewModel.IsExportFailureNoticeVisible);
    }

    /// <summary>
    /// Single owner of "float a view-model-driven transient notice above the
    /// WebView". A Popup (Win32 transient top-level via
    /// <c>ShouldUseOverlayLayer=false</c>) is the only managed surface that stacks
    /// ABOVE the WebView2 child HWND — an in-tree Avalonia visual loses that
    /// airspace fight and is simply invisible — AND it never participates in
    /// layout, so showing or hiding one does not resize or shift the document (an
    /// in-layout row jumped the text on toggle). Every notice of this class goes
    /// through here; a second copy of this configuration would be a second
    /// half-owner of the same airspace rule.
    /// </summary>
    private Avalonia.Controls.Primitives.Popup CreateBodyNoticePopup(
        Control placementTarget,
        Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor anchor,
        Avalonia.Controls.Primitives.PopupPositioning.PopupGravity gravity,
        Control child,
        Avalonia.Controls.PlacementMode placement = Avalonia.Controls.PlacementMode.AnchorAndGravity)
    {
        var popup = new Avalonia.Controls.Primitives.Popup
        {
            PlacementTarget = placementTarget,
            Placement = placement,
            PlacementAnchor = anchor,
            PlacementGravity = gravity,
            PlacementConstraintAdjustment =
                Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideX
                | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideY,
            ShouldUseOverlayLayer = false,
            IsLightDismissEnabled = false,
            OverlayDismissEventPassThrough = true,
            // Runtime-proven necessary: with Topmost=false the notice's PopupRoot renders
            // correctly (verified by PrintWindow capture of the window itself) and is
            // reported visible by the OS, but it falls BEHIND the main window, so the user
            // never sees it. Nothing else in this window keeps a popup above the main
            // window — InstallPopupZOrderFollow only CLOSES popups on Deactivated despite
            // its name, and InstallPopupFadeIn covers only the five named XAML popups.
            //
            // Topmost is WS_EX_TOPMOST — global, i.e. above OTHER applications too, which
            // is not what a notice owned by this window should do. So it is not a constant:
            // InstallNoticePopupActivationFollow below drives it from this window's own
            // activation, leaving it true only while MarkMello is the active app.
            //
            // It still STARTS true — the runtime-proven value. A notice only opens in
            // response to work the user just did in this window, so the app is active at
            // that moment; seeding from IsActive instead would risk latching false if the
            // flag is not yet set during the Loaded-priority install, and no Activated
            // event would follow to correct it for an already-active window.
            Topmost = true,
            Focusable = false,
            Child = child,
        };

        _noticePopups.Add(popup);
        return popup;
    }

    // Every notice popup created above, so one activation handler governs them all.
    // A second copy of this rule would be a second half-owner of the same airspace.
    private readonly List<Avalonia.Controls.Primitives.Popup> _noticePopups = new();

    /// <summary>
    /// Keep notice popups above this window's WebView2 while MarkMello is in front,
    /// and below every other application once the user switches away. Avalonia's
    /// <c>Popup.Topmost</c> is pushed to a LIVE popup host from its property-changed
    /// handler (Avalonia 12.0.2, <c>Popup.cs</c>: <c>_openState.PopupHost.Topmost =
    /// change.GetNewValue&lt;bool&gt;()</c>), so toggling it takes effect without
    /// reopening the popup and without disturbing its open/closed state — which stays
    /// owned by the view-model predicate in <see cref="BindNoticeVisibility"/>.
    ///
    /// Event-driven by construction: window activation is the trigger, never elapsed
    /// time. This does not collide with <see cref="InstallPopupZOrderFollow"/>, which
    /// closes the view-model's OVERLAY panels on deactivate and never touches these.
    /// </summary>
    private void InstallNoticePopupActivationFollow()
    {
        void SyncTopmost(bool active)
        {
            foreach (var popup in _noticePopups)
            {
                popup.Topmost = active;
            }
        }

        Activated += (_, _) => SyncTopmost(true);
        Deactivated += (_, _) => SyncTopmost(false);
    }

    /// <summary>
    /// Drive a notice popup's open state from one view-model predicate. The
    /// view-model owns WHEN a notice shows and what retires it; the view only
    /// mirrors that flag, so no dismissal rule leaks into the host.
    /// </summary>
    private static void BindNoticeVisibility(
        Avalonia.Controls.Primitives.Popup popup,
        MainWindowViewModel viewModel,
        string visibilityPropertyName,
        Func<bool> isVisible)
    {
        void SyncOpen() => popup.IsOpen = isVisible();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == visibilityPropertyName)
            {
                SyncOpen();
            }
        };
        SyncOpen();
    }

    // ===========================================================
    // InstallApplicateRendererPolicy — Applicate-side renderer-backend
    // policy. WebView is the only renderer Applicate supports; the native
    // Avalonia markdown renderer (MarkdownDocumentView + CSharpMath) was
    // removed from the Applicate-side delivery pipeline. This policy
    // enforces the WebView-only invariant at the in-memory view-model
    // boundary by coercing every assignment of
    // MainWindowViewModel.SelectedRendererBackend == Native back to
    // WebView. The disk-side coercion of any pre-fork persisted
    // "RendererBackend": "Native" value lives in
    // ApplicateRendererCoercingSettingsStore (registered in Program.cs);
    // together they make the WebView-only invariant true at every
    // observable layer.
    //
    // Permanent policy. The upstream MarkdownRendererBackend.Native enum
    // member stays for upstream MarkMello.Desktop (non-Applicate) builds,
    // but Applicate never lets it reach a renderer.
    //
    // Upstream ReadingSettingsPanelView.axaml already wraps the renderer
    // toggle row in <StackPanel IsVisible="False"> so the segmented
    // control is hidden from the user; this method only needs to defend
    // against programmatic assignment (e.g. settings restore racing the
    // disk-side coercer, future code paths assigning the value).
    // ===========================================================
    private void InstallApplicateRendererPolicy(MainWindowViewModel viewModel)
    {
        // Force WebView whenever Native gets selected (via prefs restore or
        // user click). Setting SelectedRendererBackend = WebView triggers
        // the upstream pipeline; the property setter no-ops if already
        // WebView, so this is also safe on startup.
        if (viewModel.SelectedRendererBackend == MarkdownRendererBackend.Native)
        {
            viewModel.SelectedRendererBackend = MarkdownRendererBackend.WebView;
        }
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainWindowViewModel.SelectedRendererBackend)
                && e.PropertyName != nameof(MainWindowViewModel.IsNativeRendererSelected))
            {
                return;
            }
            if (viewModel.SelectedRendererBackend == MarkdownRendererBackend.Native)
            {
                viewModel.SelectedRendererBackend = MarkdownRendererBackend.WebView;
            }
        };

        // Upstream ReadingSettingsPanelView.axaml line 249 already wraps
        // the renderer row in <StackPanel IsVisible="False"> (see comment
        // at axaml lines 242-248), so the row is hidden at upstream level.
        // The previous fork-side DisableNativeToggleInSettings runtime
        // mutation became a hazard after upstream added a Fonts segmented
        // control above Renderer — the "first 2 mm-segmented-item toggles"
        // heuristic ended up hijacking the Fonts row instead, replacing
        // the font picker with a "WebView (расширенный рендер)" note.
        // Removed entirely; force-WebView above is sufficient.
    }

    private static void InstallEditModeDragSuppression(MainWindowViewModel viewModel)
    {
        // Upstream renders a full-window drop overlay bound to
        // IsDragHovering (MainWindow.axaml:502, the orange-tinted Border).
        // In edit mode the overlay covers the preview pane too, which is
        // misleading because the drop is scoped to the editor textbox.
        // Suppress IsDragHovering whenever we are in edit mode. The
        // textbox keeps its own native drop cursor and our OnEditorDrop
        // still inserts at caret; only the window-wide visual is hidden.
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainWindowViewModel.IsDragHovering)
                && e.PropertyName != nameof(MainWindowViewModel.IsEditMode))
            {
                return;
            }
            if (viewModel.IsEditMode && viewModel.IsDragHovering)
            {
                viewModel.IsDragHovering = false;
            }
        };
    }

    private void InstallUnifiedScrollBarStyle()
    {
        // Single source of truth for ScrollBar styling across the whole app
        // (source-pane TextBox in edit mode, preview overlay, native preview,
        // popup ScrollViewers, future surfaces) lives in
        // Themes/ApplicateScrollBars.axaml. Loaded into Application.Styles
        // so the styles propagate everywhere — Window.Styles can miss inner
        // ScrollBars when Fluent's ControlTheme intermediates win, but the
        // application-level scope keeps the rules above ControlTheme defaults.
        //
        // XAML rather than C# Style fluent API because Avalonia's template-
        // part selector resolution (`/template/ Thumb#thumb` and template-
        // replacement Setters on Thumb.Template) is most reliable from the
        // XAML parser.
        //
        // Fork-overlay-safe: the .axaml lives under MarkMello.Applicate
        // .Desktop's avares root; no upstream Themes/Controls.axaml edit.
        var uri = new Uri("avares://MarkMello.Applicate/Themes/ApplicateScrollBars.axaml");
        Avalonia.Application.Current?.Styles.Add(new StyleInclude(uri)
        {
            Source = uri
        });
    }

    private void InstallPopupFadeIn()
    {
        // Smooth open transition for the named popup overlays. Avalonia's
        // Popup pops a PopupRoot window instantly, so we instead animate
        // the popup's Child opacity from 0 to 1 on each Opened event. The
        // Transitions collection is installed once per popup; the fade is
        // triggered by setting Opacity = 1 on a dispatch-back-to-UI tick
        // so Avalonia detects a property change to animate over.
        string[] popupNames = ["AppMenuPanel", "AppSettingsPanel", "AppAboutPanel", "AppUpdatesPanel", "SettingsPanel"];
        foreach (var name in popupNames)
        {
            var popup = this.FindControl<Avalonia.Controls.Primitives.Popup>(name);
            if (popup is null)
            {
                continue;
            }
            popup.Opened += OnTrackedPopupOpened;
        }
    }

    private static async void OnTrackedPopupOpened(object? sender, System.EventArgs e)
    {
        if (sender is not Avalonia.Controls.Primitives.Popup popup || popup.Child is not { } child)
        {
            return;
        }

        // Use Animation.RunAsync to guarantee the fade-in plays even when
        // the popup's Child is freshly attached to the visual tree. A
        // simpler Transitions+Opacity approach fights the popup lifecycle:
        // the Child is attached at the moment Opened fires, and any
        // property change in the same dispatcher tick races against the
        // first layout pass that paints the popup at its final opacity.
        var animation = new Avalonia.Animation.Animation
        {
            Duration = System.TimeSpan.FromMilliseconds(140),
            Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
            FillMode = Avalonia.Animation.FillMode.Forward,
            Children =
            {
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(0d),
                    Setters = { new Avalonia.Styling.Setter(Avalonia.Visual.OpacityProperty, 0d) }
                },
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(1d),
                    Setters = { new Avalonia.Styling.Setter(Avalonia.Visual.OpacityProperty, 1d) }
                }
            }
        };

        try
        {
            await animation.RunAsync(child).ConfigureAwait(true);
        }
        catch (System.Exception)
        {
            // Animation failure is non-fatal — popup is visible at final
            // opacity regardless. Swallow so the popup never disappears.
            child.Opacity = 1;
        }
    }

    private void InstallPopupZOrderFollow(MainWindowViewModel viewModel)
    {
        // Defensive: upstream MainWindow.OnWindowDeactivated already calls
        // CloseOverlayCommand on Deactivated. We add a fork-side handler so
        // that any edge case where the upstream handler is suppressed (e.g.
        // by event-handling order, exception in another handler, or a future
        // upstream refactor) still closes the popups when the window loses
        // focus. CloseOverlayCommand is idempotent: a second call with no
        // overlay open is a no-op.
        Deactivated += (_, _) =>
        {
            if (viewModel.IsDirtyPromptOpen || !viewModel.HasOpenOverlay)
            {
                return;
            }
            if (viewModel.CloseOverlayCommand.CanExecute(null))
            {
                viewModel.CloseOverlayCommand.Execute(null);
            }
        };
    }

    private void InstallViewerHostTemplate(IDataTemplate viewerTemplate)
    {
        var viewerHost = _mountPoints.ViewerContentSlot;
        if (viewerHost is null)
        {
            return;
        }

        viewerHost.ContentTemplate = viewerTemplate;
    }

    private void InstallTabsAndWelcome()
    {
        var bodyPanel = _mountPoints.BodyPanel;
        var openDocs = App.Services?.GetService<IOpenDocumentsService>();
        if (bodyPanel is null || openDocs is null)
        {
            return;
        }

        // Capture all upstream children and clear so we can wrap them inside
        // a new Grid that has a tabs row above. Preserving each child as-is
        // keeps their existing Avalonia bindings to the upstream VM.
        var existing = new System.Collections.Generic.List<Control>();
        foreach (var child in bodyPanel.Children)
        {
            if (child is Control control)
            {
                existing.Add(control);
            }
        }
        bodyPanel.Children.Clear();

        var contentPanel = new Panel();
        _tabsContentPanel = contentPanel;
        foreach (var control in existing)
        {
            contentPanel.Children.Add(control);
        }

        // Upstream MainWindow already renders its own WelcomeView with logo,
        // Create MD, Open file, and shortcut hints. We only inject the tabs
        // strip above the content; no fork-side welcome panel needed.
        var tabsView = new ApplicateTabsView(openDocs);

        // v0.3.2 — Table of Contents column lives to the left of the
        // document content, spans the full content-area height, and has
        // its own ScrollViewer so mouse-wheel input scrolls the TOC
        // independently of the document. Visibility is composite-bound
        // (IsTocVisible = IsViewer AND user-pref AND has
        // headings). The GridSplitter binds two-way to TocColumnWidth on
        // the VM so the user's resize survives layout passes. When the
        // TOC is hidden the entire toc-column collapses to zero width via
        // the visibility binding, letting the document body take the
        // full row.
        var tocPanel = new ApplicateTocPanel
        {
            // Skip implicit DataContext inheritance — the panel will
            // inherit MainWindow's DataContext (= MainWindowViewModel) by
            // ancestry and its DataContextChanged handler will pick it up.
        };
        var tocColumn = new ColumnDefinition(new GridLength(TocColumnDefaultWidth, GridUnitType.Pixel))
        {
            // Real bounds are applied per-visibility in ApplyFromViewModel; the
            // column starts collapsible (MinWidth 0) until the TOC is shown.
            MinWidth = 0,
            MaxWidth = TocColumnMaxWidth,
        };
        var splitterColumn = new ColumnDefinition(new GridLength(1, GridUnitType.Pixel))
        {
            MinWidth = 0,
            MaxWidth = 9,
        };
        var contentColumn = new ColumnDefinition(new GridLength(1, GridUnitType.Star));

        var tocSplitter = new GridSplitter
        {
            Classes = { "mm-editor-splitter" },
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };
        AttachSplitterDraggingHighlight(tocSplitter);

        // Persist the TOC column width once at drag-end (mirrors the
        // content-width resizer): the live two-way binding writes
        // VM.TocColumnWidth continuously during the drag without touching
        // disk; only the final value is saved here. CommitTocColumnWidth
        // early-returns when nothing changed, so a no-op drag persists nothing.
        tocSplitter.DragCompleted += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.CommitTocColumnWidth();
            }
        };

        var contentGrid = new Grid
        {
            UseLayoutRounding = true,
        };
        contentGrid.ColumnDefinitions.Add(tocColumn);
        contentGrid.ColumnDefinitions.Add(splitterColumn);
        contentGrid.ColumnDefinitions.Add(contentColumn);
        Grid.SetColumn(tocPanel, 0);
        Grid.SetColumn(tocSplitter, 1);
        Grid.SetColumn(contentPanel, 2);
        contentGrid.Children.Add(tocPanel);
        contentGrid.Children.Add(tocSplitter);
        contentGrid.Children.Add(contentPanel);
        // Document-switch cover is mounted later on the document/editor slot,
        // not on contentGrid: the TOC column must stay visible and only replace
        // its row contents when the renderer reports new headings.

        // Visibility wiring: bind TOC panel + splitter to MainWindowViewModel.
        // IsTocVisible composite predicate. The columns themselves stay in
        // the Grid (resizable behaviour requires fixed column slots) but
        // collapse to zero width when the TOC is hidden via a property
        // listener installed below.
        tocPanel.Bind(
            Visual.IsVisibleProperty,
            new Avalonia.Data.Binding(nameof(MainWindowViewModel.IsTocVisible)));
        tocSplitter.Bind(
            Visual.IsVisibleProperty,
            new Avalonia.Data.Binding(nameof(MainWindowViewModel.IsTocVisible)));

        // Bind TocColumn width <-> VM.TocColumnWidth so the user's drag is
        // persisted across mode toggles. We listen to ColumnDefinition.Width
        // changes (set by GridSplitter as the user drags) and write the new
        // value back to the VM; we also listen to VM.TocColumnWidth changes
        // (initial value, future "restore default" paths) and write to
        // ColumnDefinition.Width. Avalonia ColumnDefinition.Width is a
        // GridLength (struct) so we go through manual two-way wiring rather
        // than a Binding (Binding cannot translate double <-> GridLength
        // without a converter).
        InstallTocColumnTwoWayBinding(tocColumn, splitterColumn);

        // Persistent TOC chevron — lives in the tabs row, always visible
        // regardless of IsTocVisible state. Glyph flips between «‹» (TOC
        // open → click to collapse) and «›» (TOC hidden → click to expand)
        // via InstallChevronGlyphTracking. Living in the tabs row keeps it
        // out of the WebView2 NativeControlHost area (where managed visuals
        // can be hidden by the Win32 child window's Z-order) and gives the
        // collapse-then-reopen flow a single anchored affordance.
        var chevronPath = new Avalonia.Controls.Shapes.Path
        {
            Width = 8,
            Height = 10,
            Stretch = Avalonia.Media.Stretch.None,
            StrokeThickness = 1.4,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
            Data = Avalonia.Media.Geometry.Parse("M 6,0 L 0,5 L 6,10"),
        };
        chevronPath.Bind(
            Avalonia.Controls.Shapes.Shape.StrokeProperty,
            chevronPath.GetResourceObservable("MmTextFaintBrush"));
        var chevronButton = new Button
        {
            Width = 26,
            Height = 26,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
            Padding = new Thickness(0),
            Background = Avalonia.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Content = chevronPath,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(
            chevronButton,
            MarkMello.Applicate.Desktop.Localization.ApplicateLocalizedText.Resolve(
                "TocToggleHide",
                "Hide table of contents (Ctrl+T)"));
        chevronButton.Bind(
            Button.CommandProperty,
            new Avalonia.Data.Binding(nameof(MainWindowViewModel.ToggleTocCommand)));

        // Tabs row = [chevron column (Auto), tabsView column (*)]. The
        // chevron sits at the absolute left of the document area, always
        // visible, so collapsing the TOC does not strand the user without
        // a re-open trigger.
        var tabsRow = new Grid
        {
            UseLayoutRounding = true,
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
        };
        Grid.SetColumn(chevronButton, 0);
        Grid.SetColumn(tabsView, 1);
        tabsRow.Children.Add(chevronButton);
        tabsRow.Children.Add(tabsView);

        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*")
        };
        Grid.SetRow(tabsRow, 0);
        Grid.SetRow(contentGrid, 1);
        grid.Children.Add(tabsRow);
        grid.Children.Add(contentGrid);

        bodyPanel.Children.Add(grid);

        InstallChevronGlyphTracking(chevronPath, chevronButton);
    }

    /// <summary>
    /// Bottom status hint content — word count / read time on the left, the three
    /// keyboard shortcuts on the right — built FRESH for the Popup that floats it above
    /// the WebView.
    ///
    /// <para><b>Fresh, not moved.</b> This mirrors the layout of the
    /// <c>Border.mm-status</c> subtree in MainWindow.axaml:595-679, which stays the
    /// definition for upstream (non-Applicate) builds of this window. Applicate builds a
    /// second instance instead of relocating upstream's, because relocating an ATTACHED
    /// subtree between layout roots is the 0xC000041D startup crash documented at the
    /// removal site in <see cref="InstallStatusHintAboveWebView"/>. This is the shape the
    /// other two notice installers already use.</para>
    ///
    /// <para><b>What is single-owned and therefore NOT duplicated.</b> Every string is a
    /// localized view-model property (no literal copy of any label lives here); the
    /// visual treatment of the key caps and of the faint labels comes from the shared
    /// <c>Border.kbd</c> style (Themes/Controls.axaml:263-275) and the
    /// <c>MmTextFaintBrush</c> / <c>MmDocumentMonoFontFamily</c> resources; and the
    /// hint's reveal-on-hover behaviour comes from the <c>Border.mm-status</c> /
    /// <c>Window:pointerover Border.mm-status</c> styles (MainWindow.axaml:88-98), which
    /// this Border picks up through the same <c>Classes</c> and the same logical position
    /// under BodyPanel. Only the arrangement (spacing, sizes, alignment) is re-expressed.
    /// </para>
    ///
    /// <para>Two upstream attributes are deliberately not carried over, both provably
    /// inert here: <c>ZIndex="300"</c>, which only ordered the Border against its former
    /// BodyPanel siblings and has no meaning as a PopupRoot's only child; and the
    /// per-TextBlock <c>IsVisible="{Binding ShowsReadingStatus}"</c> repeats, which can
    /// never differ from the binding already on their parent StackPanel.</para>
    ///
    /// <para>Unlike the health banner and the export-failure notice this one does NOT go
    /// through <see cref="CreateBodyNoticePopup"/>: the status hint deliberately keeps
    /// <c>Topmost=false</c> and a FlipX-but-not-FlipY constraint adjustment, both
    /// explained at its Popup construction. Folding it into the shared factory would
    /// change that behaviour, which is not what this fix is for.</para>
    /// </summary>
    private static Control BuildStatusHint()
    {
        static Avalonia.Data.Binding B(string path) => new(path);

        // FontSize 11 + MmTextFaintBrush is the hint's label treatment.
        static TextBlock Label(Avalonia.Data.Binding text)
        {
            var label = new TextBlock { FontSize = 11 };
            label.Bind(TextBlock.TextProperty, text);
            label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("MmTextFaintBrush"));
            return label;
        }

        // FontSize 10 + mono is the key-cap glyph treatment; Border.kbd supplies the
        // surface, border, radius, padding and min-height.
        static Border KeyCap(string glyph)
        {
            var text = new TextBlock { Text = glyph, FontSize = 10 };
            text.Bind(TextBlock.FontFamilyProperty, text.GetResourceObservable("MmDocumentMonoFontFamily"));
            return new Border { Classes = { "kbd" }, Child = text };
        }

        static StackPanel Shortcut(string modifier, string key, Avalonia.Data.Binding caption)
        {
            var label = Label(caption);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(2, 0, 0, 0);

            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            group.Children.Add(KeyCap(modifier));
            group.Children.Add(KeyCap(key));
            group.Children.Add(label);
            return group;
        }

        var reading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        reading.Bind(Visual.IsVisibleProperty, B(nameof(MainWindowViewModel.ShowsReadingStatus)));
        reading.Children.Add(Label(B(nameof(MainWindowViewModel.WordCountStatusLabel))));
        reading.Children.Add(Label(B(nameof(MainWindowViewModel.ReadTimeStatusLabel))));

        var shortcuts = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        shortcuts.Children.Add(Shortcut("Ctrl", "O", B(nameof(MainWindowViewModel.StatusOpen))));
        shortcuts.Children.Add(Shortcut("Ctrl", "E", B(nameof(MainWindowViewModel.EditShortcutLabel))));
        shortcuts.Children.Add(Shortcut("Ctrl", ",", B(nameof(MainWindowViewModel.StatusPrefs))));

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(reading, 0);
        Grid.SetColumn(shortcuts, 1);
        row.Children.Add(reading);
        row.Children.Add(shortcuts);

        return new Border
        {
            Classes = { "mm-status" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(20, 0, 20, 14),
            IsHitTestVisible = false,
            Child = row,
        };
    }

    /// <summary>
    /// Document-health banner content: one sentence stating the format mismatch, and
    /// dismiss. Hosted in a body-anchored notice Popup (see
    /// <see cref="CreateBodyNoticePopup"/>) rather than a layout row, so toggling it
    /// never shifts the document text.
    /// <para>
    /// REPORT ONLY — there is no action here that writes. The "fix &amp; save" button
    /// this strip carried until <c>a1a1f29</c> overwrote the reader's file on a check
    /// measured at roughly one correct repair in 230; see
    /// <c>work-items/decisions/2026-08-20-document-health-repair-ownership.md</c>.
    /// </para>
    /// <para>
    /// Accessibility: this is a STATUS MESSAGE, not a dialog (WCAG 2.2 AA, 4.1.3). It
    /// appears because the reader opened a document, not because they asked for it,
    /// so it must never take focus — <c>Focusable = false</c> on the popup is load
    /// bearing, and dismissal is reachable from the window via <c>Escape</c>
    /// (<see cref="InstallDocumentHealthBannerEscape"/>) rather than from inside the
    /// popup. The container carries the sentence as its accessible name and asks to
    /// be announced as a polite live region; the <c>⚠</c> glyph stays unnamed inside
    /// that named container so it is not announced separately, and meaning never
    /// rests on the glyph or the accent colour alone (WCAG 1.3.1).
    /// </para>
    /// </summary>
    private static DocumentHealthBannerLiveRegion BuildDocumentHealthBanner(
        MainWindowViewModel viewModel,
        DocumentHealthAccessibilityComposition? accessibilityComposition)
    {
        static Avalonia.Data.Binding B(string path) => new(path);

        var warnIcon = new TextBlock
        {
            Text = "⚠",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        warnIcon.Bind(TextBlock.ForegroundProperty, warnIcon.GetResourceObservable("MmAccentBrush"));

        var summaryText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            FontSize = 12,
        };
        summaryText.Bind(TextBlock.TextProperty, B(nameof(MainWindowViewModel.DocumentHealthBannerText)));
        summaryText.Bind(TextBlock.ForegroundProperty, summaryText.GetResourceObservable("MmTextBrush"));

        // A labelled button, not a 14px "×": the one action the banner offers should
        // be legible and reachable, and the label is already localized — the same
        // ruling the export-failure notice made for the same glyph.
        var dismissButton = new Button
        {
            Classes = { "ghost" },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 12,
        };
        dismissButton.Bind(
            ContentControl.ContentProperty,
            B(nameof(MainWindowViewModel.DocumentHealthDismissLabel)));
        dismissButton.Bind(
            Button.CommandProperty,
            B(nameof(MainWindowViewModel.DismissDocumentHealthBannerCommand)));
        dismissButton.Bind(
            Avalonia.Automation.AutomationProperties.NameProperty,
            B(nameof(MainWindowViewModel.DocumentHealthDismissLabel)));

        // The banner's second and last action: open the review sheet. The banner itself
        // still writes nothing — this button opens a surface where the reader decides,
        // which is the whole difference from the "Fix & save" button a1a1f29 removed.
        var reviewButton = new Button
        {
            Classes = { "ghost" },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 12,
        };
        reviewButton.Bind(
            ContentControl.ContentProperty,
            B(nameof(MainWindowViewModel.DocumentHealthReviewLabel)));
        reviewButton.Bind(
            Button.CommandProperty,
            B(nameof(MainWindowViewModel.OpenDocumentHealthReviewCommand)));
        reviewButton.Bind(
            Avalonia.Automation.AutomationProperties.NameProperty,
            B(nameof(MainWindowViewModel.DocumentHealthReviewLabel)));

        var summaryRight = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        summaryRight.Children.Add(reviewButton);
        summaryRight.Children.Add(dismissButton);
        DockPanel.SetDock(warnIcon, Dock.Left);
        DockPanel.SetDock(summaryRight, Dock.Right);
        var summaryRow = new DockPanel { LastChildFill = true };
        summaryRow.Children.Add(warnIcon);
        summaryRow.Children.Add(summaryRight);
        summaryRow.Children.Add(summaryText);

        var border = new Border
        {
            Padding = new Thickness(12, 6),
            Margin = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = summaryRow,
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("MmElevatedBackgroundBrush"));
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("MmAccentSoftBrush"));
        // The strip trims with an ellipsis, so the consequence and the remedy live in
        // the tooltip rather than on the always-visible line. Supplementary only: the
        // finding itself is in the strip text, which is also the accessible name, so
        // nothing required is reachable by pointer alone.
        border.Bind(ToolTip.TipProperty, B(nameof(MainWindowViewModel.DocumentHealthBannerTooltip)));
        return accessibilityComposition?.CreateBanner(border, viewModel)
            ?? new DocumentHealthBannerLiveRegion(border, viewModel);
    }

    // Export-failure notice content: title, the verbatim typed status + detail,
    // and a dismiss button. The detail is a SelectableTextBlock because those
    // failure ids (HTMLX-*, PrintReturnedFalse, WriteFailed, ...) are the only
    // diagnosis the user can report back, so they must be copyable. Every string
    // is bound to the localized view-model property — no literal text here.
    /// <summary>
    /// The export-failure alert. Three deliberate layers, in the order the user
    /// reads them: a danger-weighted header that says SOMETHING FAILED, a plain
    /// sentence saying what to do about it, and — demoted to the bottom — the raw
    /// machine diagnostic, kept selectable because it is the only thing worth
    /// quoting in a bug report.
    ///
    /// The previous treatment inverted that: the diagnostic WAS the message
    /// ("Export status: PrintReturnedFalse. WebView2 rejected the PDF request…"),
    /// in English, in a 444x81 card on the window's right edge, styled in the same
    /// accent every passive hint uses. It read as a stray note, so it was missed
    /// outright and then judged a fiasco once seen. Weight, colour, size, position
    /// and copy all carried the same defect: nothing said "error".
    ///
    /// Every string is bound to a localized view-model property — no literal text
    /// here — except the glyph, which is typographic, not linguistic.
    /// </summary>
    private static Control BuildExportFailureNotice()
    {
        static Avalonia.Data.Binding B(string path) => new(path);

        // ---- Header: danger wash + filled badge. This is the "look here" layer.
        var badgeGlyph = new TextBlock
        {
            Text = "!",
            FontSize = 18,
            FontWeight = Avalonia.Media.FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The badge fill is MmDangerBrush in every theme and MmElevatedBackgroundBrush
        // is that theme's lightest surface, so the glyph always lands on the far side
        // of the fill's luminance: near-white on dark red (light/classic-white),
        // near-black on the lifted red used for dark.
        badgeGlyph.Bind(
            TextBlock.ForegroundProperty,
            badgeGlyph.GetResourceObservable("MmElevatedBackgroundBrush"));

        var badge = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            Child = badgeGlyph,
        };
        badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("MmDangerBrush"));

        var titleText = new TextBlock
        {
            FontSize = 16,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleText.Bind(TextBlock.TextProperty, B(nameof(MainWindowViewModel.ExportFailureNoticeTitle)));
        titleText.Bind(TextBlock.ForegroundProperty, titleText.GetResourceObservable("MmTextBrush"));

        DockPanel.SetDock(badge, Dock.Left);
        var headerRow = new DockPanel { LastChildFill = true };
        headerRow.Children.Add(badge);
        headerRow.Children.Add(titleText);

        var header = new Border
        {
            Padding = new Thickness(20, 16),
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            Child = headerRow,
        };
        header.Bind(Border.BackgroundProperty, header.GetResourceObservable("MmDangerSoftBrush"));

        // ---- Guidance: the sentence the user is actually meant to act on.
        var guidanceText = new TextBlock
        {
            FontSize = 14,
            LineHeight = 21,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        guidanceText.Bind(
            TextBlock.TextProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeGuidance)));
        guidanceText.Bind(TextBlock.ForegroundProperty, guidanceText.GetResourceObservable("MmTextBrush"));
        guidanceText.Bind(
            TextBlock.FontFamilyProperty,
            guidanceText.GetResourceObservable("MmDocumentSansFontFamily"));

        // ---- Diagnostic: demoted, but selectable and copyable. Small monospace in
        // a recessed code well, under a quiet label that says what it is FOR.
        var diagnosticLabel = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(0, 18, 0, 6),
        };
        diagnosticLabel.Bind(
            TextBlock.TextProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeDiagnosticLabel)));
        diagnosticLabel.Bind(
            TextBlock.ForegroundProperty,
            diagnosticLabel.GetResourceObservable("MmTextFaintBrush"));

        var detailText = new SelectableTextBlock
        {
            FontSize = 11,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        detailText.Bind(
            SelectableTextBlock.TextProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeDetails)));
        detailText.Bind(TextBlock.ForegroundProperty, detailText.GetResourceObservable("MmTextSoftBrush"));
        detailText.Bind(
            TextBlock.FontFamilyProperty,
            detailText.GetResourceObservable("MmDocumentMonoFontFamily"));

        var diagnosticWell = new Border
        {
            Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = detailText,
        };
        diagnosticWell.Bind(
            Border.BackgroundProperty,
            diagnosticWell.GetResourceObservable("MmCodeBackgroundBrush"));
        diagnosticWell.Bind(
            Border.BorderBrushProperty,
            diagnosticWell.GetResourceObservable("MmCodeBorderBrush"));

        // ---- Dismiss. A labelled button, not a 14px "×": the one action the alert
        // offers should be legible and reachable, and the label is already localized.
        var dismissButton = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(18, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
            FontSize = 13,
        };
        dismissButton.Bind(
            ContentControl.ContentProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeDismissLabel)));
        dismissButton.Bind(
            Button.CommandProperty,
            B(nameof(MainWindowViewModel.DismissExportFailureNoticeCommand)));
        dismissButton.Bind(
            ToolTip.TipProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeDismissLabel)));
        dismissButton.Bind(
            Avalonia.Automation.AutomationProperties.NameProperty,
            B(nameof(MainWindowViewModel.ExportFailureNoticeDismissLabel)));

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        body.Children.Add(guidanceText);
        body.Children.Add(diagnosticLabel);
        body.Children.Add(diagnosticWell);
        body.Children.Add(dismissButton);

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(body);

        var card = new Border
        {
            MinWidth = 460,
            MaxWidth = 560,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            // Elevation is what separates an alert LAYER from a card that happens to
            // be drawn on top. Two stacked shadows — a wide soft one for the lift and
            // a tight one for the contact edge. Shadow tone is deliberately neutral
            // black-alpha rather than a palette token: it is depth, not colour, and it
            // reads correctly on both the warm-paper and dark grounds.
            BoxShadow = Avalonia.Media.BoxShadows.Parse("0 24 60 -12 #59000000, 0 4 12 -4 #40000000"),
            Child = stack,
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("MmElevatedBackgroundBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("MmBorderBrush"));

        // Entry motion: a short fade so the alert ARRIVES rather than blinking into
        // place. Purely decorative — PlayNoticeEntry always ends at Opacity = 1, so a
        // transition that never runs still yields a fully visible card. Nothing here
        // is time-gated logic; the open/close state stays owned by the view-model.
        card.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition
            {
                Property = OpacityProperty,
                Duration = System.TimeSpan.FromMilliseconds(140),
            },
        };

        return card;
    }

    /// <summary>
    /// Replay the notice's fade each time its popup opens. Driven by the popup's
    /// Opened event — not by elapsed time — and the final state is set
    /// unconditionally so the card is fully visible even if the transition is
    /// skipped.
    /// </summary>
    private static void PlayNoticeEntry(Control card)
    {
        card.Opacity = 0;
        Dispatcher.UIThread.Post(() => card.Opacity = 1, DispatcherPriority.Render);
    }

    private static void AttachSplitterDraggingHighlight(GridSplitter splitter)
    {
        splitter.DragStarted += OnSplitterDragStarted;
        splitter.DragCompleted += OnSplitterDragCompleted;
        splitter.PointerCaptureLost += OnSplitterPointerCaptureLost;
    }

    private static void OnSplitterDragStarted(object? sender, VectorEventArgs e)
        => SetSplitterDraggingState(sender, isDragging: true);

    private static void OnSplitterDragCompleted(object? sender, VectorEventArgs e)
        => SetSplitterDraggingState(sender, isDragging: false);

    private static void OnSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        SetSplitterDraggingState(sender, isDragging: false);
    }

    private static void SetSplitterDraggingState(object? sender, bool isDragging)
    {
        if (sender is Control control)
        {
            control.Classes.Set("dragging", isDragging);
        }
    }

    /// <summary>
    /// Tracks <see cref="MainWindowViewModel.IsTocVisible"/> and flips the
    /// chevron glyph + tooltip so the same affordance reads as "collapse to
    /// the left" when TOC is open («‹») and "expand to the right" when TOC
    /// is collapsed («›»). DataContext may attach asynchronously during
    /// Window construction, so the wiring uses the same defer-on-attach
    /// pattern as <see cref="InstallTocColumnTwoWayBinding"/>.
    /// </summary>
    private void InstallChevronGlyphTracking(
        Avalonia.Controls.Shapes.Path chevronPath,
        Button chevronButton)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            DataContextChanged += DeferredAttach;
            return;
        }

        AttachWiring(vm);

        void DeferredAttach(object? sender, System.EventArgs e)
        {
            if (DataContext is not MainWindowViewModel attachedVm)
            {
                return;
            }
            DataContextChanged -= DeferredAttach;
            AttachWiring(attachedVm);
        }

        void AttachWiring(MainWindowViewModel viewModel)
        {
            Apply(viewModel.IsTocVisible);
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.IsTocVisible))
                {
                    Apply(viewModel.IsTocVisible);
                }
            };
        }

        void Apply(bool isTocVisible)
        {
            // «‹» points left (collapse) when open; «›» points right (expand)
            // when collapsed. Both glyphs are 6-px wide, 10-px tall paths
            // drawn into the same 8x10 Path control — only Data swaps.
            chevronPath.Data = Avalonia.Media.Geometry.Parse(
                isTocVisible
                    ? "M 6,0 L 0,5 L 6,10"
                    : "M 0,0 L 6,5 L 0,10");
            ToolTip.SetTip(
                chevronButton,
                isTocVisible
                    ? MarkMello.Applicate.Desktop.Localization.ApplicateLocalizedText.Resolve(
                        "TocToggleHide",
                        "Hide table of contents (Ctrl+T)")
                    : MarkMello.Applicate.Desktop.Localization.ApplicateLocalizedText.Resolve(
                        "TocToggleShow",
                        "Show table of contents (Ctrl+T)"));
        }
    }

    /// <summary>
    /// Two-way wiring between <see cref="MainWindowViewModel.TocColumnWidth"/>
    /// and the TOC <see cref="ColumnDefinition.Width"/>. Avalonia's
    /// <see cref="ColumnDefinition.Width"/> is a <see cref="GridLength"/>
    /// struct and cannot be bound to a primitive <c>double</c> without a
    /// converter; this helper translates both directions explicitly. Also
    /// collapses the TOC and splitter columns to zero width when the TOC
    /// is hidden so the document body claims the full row.
    /// </summary>
    private void InstallTocColumnTwoWayBinding(ColumnDefinition tocColumn, ColumnDefinition splitterColumn)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            // DataContext may attach asynchronously during Window
            // construction; defer the binding until it lands.
            DataContextChanged += DeferredAttach;
            return;
        }

        AttachWiring(vm);

        void DeferredAttach(object? sender, System.EventArgs e)
        {
            if (DataContext is not MainWindowViewModel attachedVm)
            {
                return;
            }
            DataContextChanged -= DeferredAttach;
            AttachWiring(attachedVm);
        }

        void AttachWiring(MainWindowViewModel viewModel)
        {
            bool suppress = false;

            void ApplyFromViewModel()
            {
                if (suppress)
                {
                    return;
                }
                suppress = true;
                try
                {
                    if (viewModel.IsTocVisible)
                    {
                        // Apply the resize bounds so the GridSplitter clamps the
                        // drag to [min, max]; MinWidth must be set before Width.
                        tocColumn.MinWidth = TocColumnMinWidth;
                        tocColumn.MaxWidth = TocColumnMaxWidth;
                        tocColumn.Width = new GridLength(
                            System.Math.Clamp(viewModel.TocColumnWidth, TocColumnMinWidth, TocColumnMaxWidth),
                            GridUnitType.Pixel);
                        splitterColumn.Width = new GridLength(1, GridUnitType.Pixel);
                    }
                    else
                    {
                        // Drop the hard MinWidth floor first so the column can
                        // actually collapse to zero when the TOC is hidden.
                        tocColumn.MinWidth = 0;
                        tocColumn.Width = new GridLength(0, GridUnitType.Pixel);
                        splitterColumn.Width = new GridLength(0, GridUnitType.Pixel);
                    }
                }
                finally
                {
                    suppress = false;
                }
            }

            void ApplyFromColumn()
            {
                if (suppress)
                {
                    return;
                }
                if (!viewModel.IsTocVisible)
                {
                    return;
                }
                if (tocColumn.Width.GridUnitType != GridUnitType.Pixel)
                {
                    return;
                }
                suppress = true;
                try
                {
                    var clamped = System.Math.Clamp(tocColumn.Width.Value, TocColumnMinWidth, TocColumnMaxWidth);
                    viewModel.TocColumnWidth = clamped;
                }
                finally
                {
                    suppress = false;
                }
            }

            ApplyFromViewModel();
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.TocColumnWidth)
                    || e.PropertyName == nameof(MainWindowViewModel.IsTocVisible))
                {
                    ApplyFromViewModel();
                }
            };

            tocColumn.GetObservable(ColumnDefinition.WidthProperty)
                .Subscribe(new Avalonia.Reactive.AnonymousObserver<GridLength>(_ => ApplyFromColumn()));
        }
    }

    private void InstallSiblingMountedViews(
        MainWindowViewModel viewModel,
        bool skipInitialViewerDocumentSwitchCover = false)
    {
        var contentPanel = _tabsContentPanel;
        if (contentPanel is null)
        {
            return;
        }

        var viewerHost = _mountPoints.ViewerContentSlot;
        if (viewerHost is null)
        {
            return;
        }

        // Viewer slot: Content set once at install to viewModel; resolves to
        // ViewerView via the global ApplicateViewerTemplate registered above.
        // Bridge never changes this — it only flips visibility/enabled/etc.
        var viewerSlot = new ContentControl();

        // Edit slot is a Panel (NOT ContentControl) so its Children are added
        // to the visual tree eagerly at app startup, regardless of the slot's
        // IsVisible state. ContentControl uses ContentPresenter which DELAYS
        // realization of Content visuals until the first measure pass with
        // IsVisible=true — meaning EditPreview.OnAttachedToVisualTree (and
        // therefore the one-time SharedHost.AttachTo reparent) would fire at
        // the moment the user presses Ctrl+E, NOT at app startup. That left
        // the 154ms HWND geometry-lag visible on the first toggle even with
        // permanent mount. Panel.Children.Add realizes the visual subtree
        // immediately, so the reparent runs while editSlot.IsVisible=false
        // (reader is initial state) — HWND geometry lag is invisible.
        var editSlot = new Panel
        {
            IsVisible = false,
            IsHitTestVisible = false,
            UseLayoutRounding = true
        };

        var siblingPanel = new Panel { UseLayoutRounding = true };
        siblingPanel.Children.Add(viewerSlot);
        siblingPanel.Children.Add(editSlot);

        var slotIndex = contentPanel.Children.IndexOf(viewerHost);
        contentPanel.Children.Remove(viewerHost);
        contentPanel.Children.Insert(slotIndex, siblingPanel);

        // Pre-build the EditWorkspaceView + ApplicateEditPreviewView pair ONCE
        // at app startup, with DataContext=null (dormant state). The bridge
        // updates the editWorkspace's DataContext on session changes — no
        // per-toggle template materialization, no reparent.
        var hostProvider = App.Services?.GetService<IApplicateSharedWebViewHostProvider>();
        var viewerHostForMode = hostProvider?.ViewerHost ?? App.Services?.GetService<IApplicateSharedWebViewHost>();
        var editHost = hostProvider?.EditPreviewHost ?? viewerHostForMode;

        // Atomic reveal for DOCUMENT/THEME/MODE/HOST switches: the airspace
        // compositor holds the solid cover and owns native-HWND reveal intent.
        // Register host reveal sessions before the bridge constructs viewer
        // and edit-preview visuals, because those constructors can synchronously
        // attach the shared WebView host.
        _airspaceCompositor?.Dispose();
        // Mode-toggle priority-boost WORKAROUND (opt-out; default enabled). The
        // composition root resolves the gate + platform once and injects the
        // resolved writer-owner; disabled or non-Windows composition uses the
        // inert NoOp scope (zero native calls). Root cause (unfixed): Chromium's
        // Idle-demotion of the hidden renderer under load — see
        // work-items/bugs/2026-07-21-mode-toggle-circular-hidden-renderer-wait.md.
        IApplicateModeTogglePriorityScope priorityScope =
            ApplicateModeTogglePriorityBoostMode.IsEnabled && OperatingSystem.IsWindows()
                ? new ApplicateModeToggleRendererPriorityScope(new WindowsWebViewRendererPriorityNative())
                : ApplicateModeToggleRendererPriorityScope.NoOp;
        var airspaceCompositor = new ApplicateAirspaceCompositor(siblingPanel, viewModel, priorityScope);
        _airspaceCompositor = airspaceCompositor;
        if (viewerHostForMode is not null)
        {
            airspaceCompositor.RegisterHostRevealSession(
                new SharedWebViewHostRevealIntents(viewerHostForMode),
                () => viewerHostForMode.View.WebViewBrowserProcessId);
        }
        if (editHost is not null && !ReferenceEquals(editHost, viewerHostForMode))
        {
            airspaceCompositor.RegisterHostRevealSession(
                new SharedWebViewHostRevealIntents(editHost),
                () => editHost.View.WebViewBrowserProcessId);
        }

        // GFM task-list checkbox clicks: the renderer posts task-toggle, the view
        // re-raises it, and the VM flips [ ]/[x] on the source line. Each host
        // stamps its own surface as the toggle's origin — the VM selects the
        // channel leg by the surface that was CLICKED, never by the mode at
        // dispatch time (a message crossing a Ctrl+E boundary in flight must
        // still run its own surface's leg, or the silent-swap premise breaks).
        // Hosts are app-lifetime singletons, so no explicit unsubscribe is needed.
        if (viewerHostForMode is not null)
        {
            viewerHostForMode.View.TaskToggleRequested += (_, e)
                => _ = viewModel.ToggleTaskLineAsync(e.Line, e.Checked, e.Key, TaskToggleOrigin.Viewer);
        }
        if (editHost is not null && !ReferenceEquals(editHost, viewerHostForMode))
        {
            editHost.View.TaskToggleRequested += (_, e)
                => _ = viewModel.ToggleTaskLineAsync(e.Line, e.Checked, e.Key, TaskToggleOrigin.EditPreview);
        }

        // Editable table cells use a parallel channel. Stamp the origin from
        // the WebView that actually received the edit; current mode is not a
        // safe discriminator while Ctrl+E transitions are in flight.
        if (viewerHostForMode is not null)
        {
            viewerHostForMode.View.TableCellEditRequested += (_, e)
                => _ = viewModel.SetTableCellAsync(e.Line, e.CellIndex, e.Text, e.Key, TableCellEditOrigin.Viewer, e.Raw);
        }
        if (editHost is not null && !ReferenceEquals(editHost, viewerHostForMode))
        {
            editHost.View.TableCellEditRequested += (_, e)
                => _ = viewModel.SetTableCellAsync(e.Line, e.CellIndex, e.Text, e.Key, TableCellEditOrigin.EditPreview, e.Raw);
        }

        ApplicateTrace.DiagMs("startup-synthetic-mount", "construct-edit-preview-start");
        var editPreview = new ApplicateEditPreviewView(editHost);
        ApplicateTrace.DiagMs("startup-synthetic-mount", "construct-edit-preview-end");
        ApplicateTrace.DiagMs("startup-synthetic-mount", "construct-edit-workspace-start");
        var editWorkspace = new EditWorkspaceView
        {
            DataContext = null
        };
        _editWorkspaceView = editWorkspace;
        ApplicateTrace.DiagMs("startup-synthetic-mount", "construct-edit-workspace-end");
        ApplicateTrace.DiagMs("startup-synthetic-mount", "replace-preview-start");
        var editPreviewMountPoints = _mountPoints.ResolveEditPreviewMountPoints(editWorkspace, editPreview);
        editWorkspace.UseResolvedPreviewSourceLineSync(editPreviewMountPoints.PreviewSourceLineSync);
        if (editPreviewMountPoints.PreviewDocumentFrame is { } parentBorder)
        {
            if (editPreviewMountPoints.UsedPreviewDocumentFrameFallback)
            {
                // The fallback Border holds the readable-column cap for the
                // native MarkdownDocumentView path. For the WebView path,
                // renderer.js owns the readable column via AvailableContentWidth.
                Avalonia.Data.BindingOperations
                    .GetBindingExpressionBase(parentBorder, Border.MaxWidthProperty)
                    ?.Dispose();
                parentBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
                parentBorder.MaxWidth = double.PositiveInfinity;
                parentBorder.Transitions = null;
            }

            parentBorder.Child = editPreview;
        }
        ApplicateTrace.DiagMs("startup-synthetic-mount", "replace-preview-end");

        // Add the pre-built workspace to editSlot.Children NOW. Panel.Children
        // is eager for LogicalChildren but UserControl-templated descendants
        // (EditWorkspaceView wraps its content via XAML template) only realize
        // their full visual subtree on first MEASURE pass — which Avalonia
        // skips for IsVisible=false ancestors. The probe at 16:31:35.018
        // showed EditPreview.OnAttachedToVisualTree firing 100ms AFTER first
        // editSlot.IsVisible=true, confirming this lazy-realize behaviour.
        //
        // Workaround: temporarily flip editSlot.IsVisible=true, force a
        // measure+arrange pass synchronously to realize the templated
        // hierarchy AND fire OnAttachedToVisualTree on EditPreview (which
        // triggers the one-time SharedHost.AttachTo reparent), then flip
        // back to IsVisible=false. The brief visible window during this
        // synchronous code path does not produce a render frame (Avalonia
        // batches invalidations until next dispatcher tick), so the user
        // never sees edit-mode chrome flashing at startup.
        editSlot.Children.Add(editWorkspace);
        // Synthetic mount: realize templated visual tree NOW. Fires
        // OnAttachedToVisualTree on EditPreview, which triggers the one-time
        // SharedHost.AttachTo reparent so the WebView lives under editSlot
        // before the user ever toggles into edit mode. Bounds here are
        // intrinsic-content (Window has not been measured yet); real
        // window-derived bounds settle on first user toggle when parent
        // grid arranges editSlot for the editor+preview split.
        editSlot.IsVisible = true;
        ApplicateTrace.DiagMs("startup-synthetic-mount", "apply-template-start");
        editSlot.ApplyTemplate();
        editWorkspace.ApplyTemplate();
        editPreview.ApplyTemplate();
        ApplicateTrace.DiagMs("startup-synthetic-mount", "apply-template-end");
        ApplicateTrace.DiagMs("startup-synthetic-mount", "measure-arrange-start");
        editSlot.Measure(new Avalonia.Size(double.PositiveInfinity, double.PositiveInfinity));
        editSlot.Arrange(new Avalonia.Rect(0, 0, editSlot.DesiredSize.Width, editSlot.DesiredSize.Height));
        ApplicateTrace.DiagMs("startup-synthetic-mount", "measure-arrange-end");
        editSlot.IsVisible = false;
        ApplicateTrace.DiagMs("startup-synthetic-mount", "hide-edit-slot-end");

        _modeTransactionHostRouter?.Dispose();
        _modeTransactionHostRouter = viewerHostForMode is not null && editHost is not null
            ? new ApplicateModeTransactionHostRouter(viewerHostForMode, editHost)
            : null;
        var hostRevealIntents = _modeTransactionHostRouter is null
            ? null
            : new SharedWebViewHostRevealIntents(_modeTransactionHostRouter);

        _siblingMountBridge = new ApplicateSiblingMountBridge(
            viewModel,
            viewerSlot,
            editSlot,
            editWorkspace,
            () => viewModel.IsViewer,
            () => viewModel.IsEditMode,
            () => viewModel.EditorSession,
            () => viewModel.Document,
            () => viewModel.ReadingPreferences,
            viewerContent: viewModel,
            modeRevealSessionFactory: hostRevealIntents is null
                ? null
                : adapter => airspaceCompositor.RegisterModeSession(
                    hostRevealIntents,
                    adapter,
                    () => viewModel.ReadingPreferences));
        if (viewerHostForMode is not null)
        {
            airspaceCompositor.RegisterDocumentSession(
                viewerHostForMode,
                ApplicateMode.Viewer,
                // Reader surface only: IsViewer is `State == Viewing`, which is
                // also true in edit mode (edit is a sub-mode of Viewing).
                () => viewModel.IsViewer && !viewModel.IsEditMode,
                skipInitialCoverSession: skipInitialViewerDocumentSwitchCover);
            airspaceCompositor.RegisterThemeSession(
                viewerHostForMode,
                () => viewModel.IsViewer && !viewModel.IsEditMode);
        }
        if (editHost is not null)
        {
            airspaceCompositor.RegisterDocumentSession(
                editHost,
                ApplicateMode.Edit,
                () => viewModel.IsViewer && viewModel.IsEditMode,
                clearHeadingsOnRendererFailure: false,
                // The edit surface updates content in place (editor + live
                // preview), so a same-path reload (F5 / Ctrl+S) has no covered
                // WebView reveal to resolve a doc-switch cover — skip it instead
                // of stalling on the 8s fallback. A real switch still covers.
                suppressSamePathReloadCover: true);
            airspaceCompositor.RegisterThemeSession(
                editHost,
                () => viewModel.IsViewer && viewModel.IsEditMode);
        }

        InstallInactiveEditPreviewPrime(
            viewModel,
            contentPanel,
            viewerSlot,
            editSlot,
            editPreview,
            viewerHostForMode,
            editHost);

        Closed += OnApplicateMainWindowClosed;
    }

    /// <summary>
    /// Session edit-intent admission for the inactive edit-preview prime: should
    /// the prime be deferred because this session has not entered edit mode yet?
    /// </summary>
    /// <remarks>
    /// <para>The prime keeps a second full copy of the active document resident on
    /// the edit WebView. That buys ~0.5s on the first Ctrl+E, once, and the saving
    /// does not scale with document weight while the resident memory does. So the
    /// copy is deferred until the session demonstrates it wants edit mode.</para>
    /// <para>Total over all three booleans on purpose. Deferral is meaningful only
    /// in the reading-with-a-document case, so it is defined false everywhere else
    /// rather than left to the caller's ordering — the caller's own gates may be
    /// reordered without silently arming this rule outside its domain, and the
    /// table test can pin all eight combinations.</para>
    /// </remarks>
    internal static bool ShouldDeferInactiveEditPrimeUntilEditIntent(
        bool isEditMode,
        bool hasDocument,
        bool editIntentEstablished)
        => !isEditMode && hasDocument && !editIntentEstablished;

    private void InstallInactiveEditPreviewPrime(
        MainWindowViewModel viewModel,
        Panel contentPanel,
        Control viewerSlot,
        Panel editSlot,
        ApplicateEditPreviewView editPreview,
        IApplicateSharedWebViewHost? viewerCommitHost,
        IApplicateSharedWebViewHost? editPreviewHost)
    {
        const double inactivePrimeOffscreenX = -100000.0;
        var inactivePrimeTimeout = TimeSpan.FromSeconds(15);
        MarkdownSource? primedDocument = null;
        ReadingPreferences? primedPreferences = null;
        Size primedViewportSize = default;
        MarkdownSource? pendingDocument = null;
        ReadingPreferences? pendingPreferences = null;
        Size pendingViewportSize = default;
        MarkdownSource? revealReadyDocument = null;
        ReadingPreferences? revealReadyPreferences = null;
        bool primeQueued = false;
        bool primeInProgress = false;

        // Session edit-intent admission. The inactive prime keeps a SECOND full
        // copy of the active document resident on the edit WebView so the first
        // Ctrl+E is instant. Measured, that buys ~0.5s exactly once and does not
        // scale with document weight, while the resident memory does -- 357.7 MB
        // continuously on the operator's heavy document, ~7x the memory for ~10%
        // more benefit. So the copy is not paid for until the session proves it
        // wants edit mode: the prime stays deferred until edit mode is entered
        // once, after which every later switch is primed exactly as before.
        //
        // The window is a DI singleton (Program.cs), so this closure's lifetime
        // IS the process lifetime -- "session" needs no separate lifetime object,
        // and the flag never has to be reset.
        bool editIntentEstablished = false;
        bool delayedHeavyPrimeReady = false;
        MarkdownSource? delayedHeavyPrimeDocument = null;
        ReadingPreferences? delayedHeavyPrimePreferences = null;
        Size delayedHeavyPrimeViewportSize = default;
        (
            bool IsVisible,
            bool IsEnabled,
            bool IsHitTestVisible,
            double Opacity,
            double Width,
            double Height,
            Thickness Margin,
            HorizontalAlignment HorizontalAlignment,
            VerticalAlignment VerticalAlignment
        )? activePrimeRestore = null;
        Avalonia.Threading.DispatcherTimer? primeTimeoutTimer = null;
        Avalonia.Threading.DispatcherTimer? delayedHeavyPrimeTimer = null;

        Opened += OnPrimeSurfaceReady;
        contentPanel.PropertyChanged += OnPrimeSurfaceChanged;
        viewerSlot.PropertyChanged += OnPrimeSurfaceChanged;
        viewModel.PropertyChanged += OnPrimeViewModelChanged;
        editPreview.InactivePrimeRendered += OnInactivePrimeRendered;
        if (viewerCommitHost is not null)
        {
            viewerCommitHost.CommitCompleted += OnViewerHostCommitCompleted;
            viewerCommitHost.View.DocumentRevealReady += OnViewerDocumentRevealReady;
            viewerCommitHost.View.ProgressiveAppendCompleted += OnViewerProgressiveAppendCompleted;
        }

        Closed += OnPrimeClosed;

        QueuePrime();

        void OnPrimeSurfaceReady(object? sender, EventArgs e)
            => QueuePrime();

        void OnPrimeSurfaceChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.BoundsProperty || e.Property == Visual.IsVisibleProperty)
            {
                QueuePrime();
            }
        }

        void OnPrimeViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsEditMode)
                && viewModel.IsEditMode)
            {
                // Entering edit mode IS the session's edit intent -- the one and
                // only writer of the flag. No new subscription, event or timer:
                // this branch already ran on exactly this transition.
                editIntentEstablished = true;

                if (primeInProgress)
                {
                    CompletePrime(success: false, preserveCurrentVisibility: true);
                }
            }

            if (e.PropertyName is nameof(MainWindowViewModel.Document)
                or nameof(MainWindowViewModel.ReadingPreferences))
            {
                // Invalidate the cached reveal-ready marker for the new doc/prefs, but
                // do NOT QueuePrime here: the viewer has not loaded the new document
                // yet, so a prime would only dead-end at the viewer-loaded gate inside
                // the reveal window. The viewer's DocumentRevealReady / commit re-queues
                // the prime once the doc is actually loaded + revealed.
                revealReadyDocument = null;
                revealReadyPreferences = null;
            }
            else if (e.PropertyName is nameof(MainWindowViewModel.IsTocVisible)
                or nameof(MainWindowViewModel.TocColumnWidth)
                or nameof(MainWindowViewModel.IsEditMode))
            {
                // TOC width / edit-state changes do not reload the document (no fresh
                // reveal-ready fires), so they still re-queue the prime directly.
                QueuePrime();
            }
        }

        void OnPrimeClosed(object? sender, EventArgs e)
        {
            CompletePrime(success: false, preserveCurrentVisibility: false);
            CancelDelayedHeavyPrime();
            Opened -= OnPrimeSurfaceReady;
            contentPanel.PropertyChanged -= OnPrimeSurfaceChanged;
            viewerSlot.PropertyChanged -= OnPrimeSurfaceChanged;
            viewModel.PropertyChanged -= OnPrimeViewModelChanged;
            editPreview.InactivePrimeRendered -= OnInactivePrimeRendered;
            if (viewerCommitHost is not null)
            {
                viewerCommitHost.CommitCompleted -= OnViewerHostCommitCompleted;
                viewerCommitHost.View.DocumentRevealReady -= OnViewerDocumentRevealReady;
                viewerCommitHost.View.ProgressiveAppendCompleted -= OnViewerProgressiveAppendCompleted;
            }

            Closed -= OnPrimeClosed;
        }

        void OnInactivePrimeRendered(object? sender, EventArgs e)
            => CompletePrime(success: true, preserveCurrentVisibility: false);

        void OnViewerHostCommitCompleted(object? sender, ApplicateCommitCompletedEventArgs e)
        {
            if (e.TransactionGeneration != 0 || e.Mode != ApplicateMode.Viewer)
            {
                return;
            }

            QueuePrime();
        }

        void OnViewerDocumentRevealReady(object? sender, EventArgs e)
        {
            if (viewerCommitHost is null
                || viewModel.Document is not { } document
                || !viewerCommitHost.View.HasLoadedDocumentForSource(document)
                || !Equals(viewerCommitHost.View.ReadingPreferences, viewModel.ReadingPreferences))
            {
                return;
            }

            revealReadyDocument = document;
            revealReadyPreferences = viewModel.ReadingPreferences;
            QueuePrime();
        }

        void OnViewerProgressiveAppendCompleted(object? sender, EventArgs e)
            => QueuePrime();

        void QueuePrime()
        {
            if (primeQueued)
            {
                return;
            }

            primeQueued = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () =>
                {
                    primeQueued = false;
                    TryPrime();
                },
                Avalonia.Threading.DispatcherPriority.Background);
        }

        void TryPrime()
        {
            if (viewModel.IsEditMode || viewModel.Document is not { } document)
            {
                CancelDelayedHeavyPrime();
                return;
            }

            // Session edit-intent admission. Deliberately ahead of
            // TrySkipViewportOnlyPrime, which WRITES primedDocument /
            // primedPreferences -- letting a pre-intent call reach it would record
            // a prime that never happened. No CancelDelayedHeavyPrime() here: the
            // sole ScheduleDelayedHeavyPrime call site sits below this guard, so
            // pre-intent no delayed timer can exist and cancelling would be a
            // guard with no reachable precondition.
            //
            // The arguments re-read live state the gate above has already settled;
            // that is not a second check but the argument list of the rule's single
            // owner, which is total over all three booleans so the table test can
            // pin every combination. Do not "tidy" them into literals.
            if (ShouldDeferInactiveEditPrimeUntilEditIntent(
                    viewModel.IsEditMode,
                    hasDocument: viewModel.Document is not null,
                    editIntentEstablished))
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "editpreview-inactive-prime-deferred-no-edit-intent",
                    $"source={document.Path} contentLength={document.Content.Length}");
                return;
            }

            var editWorkspaceSize = ResolveInactiveEditPrimeSize(contentPanel, viewerSlot);
            var viewportSize = ResolveInactiveEditPreviewViewportSize(editWorkspaceSize);
            if (viewportSize.Width <= 0 || viewportSize.Height <= 0)
            {
                return;
            }

            var preferences = viewModel.ReadingPreferences;
            if (ReferenceEquals(primedDocument, document)
                && Equals(primedPreferences, preferences)
                && AreClose(primedViewportSize.Width, viewportSize.Width)
                && AreClose(primedViewportSize.Height, viewportSize.Height))
            {
                CancelDelayedHeavyPrime();
                return;
            }

            if (viewerCommitHost is not null)
            {
                var viewerLoaded = viewerCommitHost.View.HasLoadedDocumentForSource(document);
                var preferencesMatch = Equals(viewerCommitHost.View.ReadingPreferences, preferences);
                if (!viewerLoaded || !preferencesMatch)
                {
                    ApplicateTrace.DiagMs(
                        "pane-seq",
                        "editpreview-inactive-prime-gated",
                        $"source={document.Path} viewerLoaded={viewerLoaded} preferencesMatch={preferencesMatch}");
                    return;
                }
            }

            if (viewerCommitHost is not null
                && ReferenceEquals(viewerCommitHost, editPreviewHost)
                && viewModel.IsViewer)
            {
                // Fallback DI can map reader and edit-preview to the same
                // host. In that shape an inactive prime would reparent the
                // visible reader WebView out of its slot and blank the body.
                // Normal production DI provides a separate edit-preview host,
                // so that path can prime offscreen without stealing reader
                // ownership.
                CancelDelayedHeavyPrime();
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "editpreview-inactive-prime-skipped-active-viewer",
                    $"source={document.Path} sharedHost=True");
                return;
            }

            if (TrySkipViewportOnlyPrime(document, preferences, viewportSize))
            {
                return;
            }

            var isHeavyDocument = document.Content.Length > InactiveEditPrimeImmediateMaxDocumentContentLength;
            if (isHeavyDocument && !IsViewerRevealReadyForPrime(document, preferences))
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "editpreview-inactive-prime-gated-reveal",
                    $"source={document.Path} contentLength={document.Content.Length}");
                return;
            }

            if (isHeavyDocument && IsViewerProgressiveAppendPendingForPrime(document))
            {
                return;
            }

            if (isHeavyDocument
                && !IsDelayedHeavyPrimeReady(document, preferences, viewportSize))
            {
                ScheduleDelayedHeavyPrime(document, preferences, viewportSize);
                return;
            }

            CancelDelayedHeavyPrime();

            if (primeInProgress
                && ReferenceEquals(pendingDocument, document)
                && Equals(pendingPreferences, preferences)
                && AreClose(pendingViewportSize.Width, viewportSize.Width)
                && AreClose(pendingViewportSize.Height, viewportSize.Height))
            {
                return;
            }

            if (primeInProgress)
            {
                CompletePrime(success: false, preserveCurrentVisibility: false);
            }

            var restore = BeginPrimeLayout(editWorkspaceSize);
            if (restore is null)
            {
                return;
            }

            activePrimeRestore = restore;
            primeInProgress = true;
            pendingDocument = document;
            pendingPreferences = preferences;
            pendingViewportSize = viewportSize;
            RestartPrimeTimeout();

            ApplicateTrace.DiagMs(
                "pane-seq",
                "editpreview-inactive-prime-layout",
                $"editWorkspaceSize={editWorkspaceSize.Width:F0}x{editWorkspaceSize.Height:F0} viewport={viewportSize.Width:F0}x{viewportSize.Height:F0} editSlotBounds={editSlot.Bounds.Width:F0}x{editSlot.Bounds.Height:F0}");

            if (!editPreview.PrimeInactiveWebPreview(
                document,
                preferences,
                viewModel.ImageSourceResolver,
                viewportSize))
            {
                CompletePrime(success: false, preserveCurrentVisibility: false);
            }
        }

        bool TrySkipViewportOnlyPrime(MarkdownSource document, ReadingPreferences preferences, Size viewportSize)
        {
            if (editPreviewHost is null
                || ReferenceEquals(viewerCommitHost, editPreviewHost))
            {
                return false;
            }

            var previewPreferences = ApplicateEditPreviewView.CreateWebPreviewPreferences(preferences);
            var previewLoaded = editPreviewHost.View.HasLoadedDocumentForSource(document);
            var preferencesMatch = Equals(editPreviewHost.View.ReadingPreferences, previewPreferences);
            if (!previewLoaded || !preferencesMatch)
            {
                return false;
            }

            var previousViewportSize = primedViewportSize;
            primedDocument = document;
            primedPreferences = preferences;
            primedViewportSize = viewportSize;
            CancelDelayedHeavyPrime();
            ApplicateTrace.DiagMs(
                "pane-seq",
                "editpreview-inactive-prime-skipped-size-only",
                $"source={document.Path} previousViewport={previousViewportSize.Width:F0}x{previousViewportSize.Height:F0} newViewport={viewportSize.Width:F0}x{viewportSize.Height:F0}");
            return true;
        }

        bool IsDelayedHeavyPrimeReady(MarkdownSource document, ReadingPreferences preferences, Size viewportSize)
            => delayedHeavyPrimeReady
                && ReferenceEquals(delayedHeavyPrimeDocument, document)
                && Equals(delayedHeavyPrimePreferences, preferences)
                && AreClose(delayedHeavyPrimeViewportSize.Width, viewportSize.Width)
                && AreClose(delayedHeavyPrimeViewportSize.Height, viewportSize.Height);

        bool IsViewerRevealReadyForPrime(MarkdownSource document, ReadingPreferences preferences)
            => ReferenceEquals(revealReadyDocument, document)
                && Equals(revealReadyPreferences, preferences);

        bool IsViewerProgressiveAppendPendingForPrime(MarkdownSource document)
        {
            if (viewerCommitHost?.View.HasPendingProgressiveAppend != true)
            {
                return false;
            }

            ApplicateTrace.DiagMs(
                "pane-seq",
                "editpreview-inactive-prime-gated-progressive",
                $"source={document.Path}");
            return true;
        }

        void ScheduleDelayedHeavyPrime(MarkdownSource document, ReadingPreferences preferences, Size viewportSize)
        {
            if (ReferenceEquals(delayedHeavyPrimeDocument, document)
                && Equals(delayedHeavyPrimePreferences, preferences)
                && AreClose(delayedHeavyPrimeViewportSize.Width, viewportSize.Width)
                && AreClose(delayedHeavyPrimeViewportSize.Height, viewportSize.Height)
                && delayedHeavyPrimeTimer?.IsEnabled == true)
            {
                return;
            }

            delayedHeavyPrimeDocument = document;
            delayedHeavyPrimePreferences = preferences;
            delayedHeavyPrimeViewportSize = viewportSize;
            delayedHeavyPrimeReady = false;

            var delay = ResolveInactiveEditPrimeDelay(document.Content.Length);
            delayedHeavyPrimeTimer ??= new Avalonia.Threading.DispatcherTimer();
            delayedHeavyPrimeTimer.Interval = delay;
            delayedHeavyPrimeTimer.Tick -= OnDelayedHeavyPrimeTimerTick;
            delayedHeavyPrimeTimer.Tick += OnDelayedHeavyPrimeTimerTick;
            delayedHeavyPrimeTimer.Stop();
            delayedHeavyPrimeTimer.Start();

            ApplicateTrace.DiagMs(
                "pane-seq",
                "editpreview-inactive-prime-delayed-heavy",
                $"source={document.Path} contentLength={document.Content.Length} threshold={InactiveEditPrimeImmediateMaxDocumentContentLength} veryHeavyThreshold={InactiveEditPrimeVeryHeavyDocumentContentLength} delayMs={delay.TotalMilliseconds:F0} viewport={viewportSize.Width:F0}x{viewportSize.Height:F0}");
        }

        TimeSpan ResolveInactiveEditPrimeDelay(int contentLength)
            => contentLength > InactiveEditPrimeVeryHeavyDocumentContentLength
                ? InactiveEditPrimeVeryHeavyDelay
                : InactiveEditPrimeHeavyDelay;

        void OnDelayedHeavyPrimeTimerTick(object? sender, EventArgs e)
        {
            delayedHeavyPrimeTimer?.Stop();
            delayedHeavyPrimeReady = true;
            QueuePrime();
        }

        void CancelDelayedHeavyPrime()
        {
            if (delayedHeavyPrimeTimer is not null)
            {
                delayedHeavyPrimeTimer.Stop();
                delayedHeavyPrimeTimer.Tick -= OnDelayedHeavyPrimeTimerTick;
            }

            delayedHeavyPrimeReady = false;
            delayedHeavyPrimeDocument = null;
            delayedHeavyPrimePreferences = null;
            delayedHeavyPrimeViewportSize = default;
        }

        (
            bool IsVisible,
            bool IsEnabled,
            bool IsHitTestVisible,
            double Opacity,
            double Width,
            double Height,
            Thickness Margin,
            HorizontalAlignment HorizontalAlignment,
            VerticalAlignment VerticalAlignment
        )? BeginPrimeLayout(Size editWorkspaceSize)
        {
            if (editWorkspaceSize.Width <= 0 || editWorkspaceSize.Height <= 0)
            {
                return null;
            }

            var restore = (
                editSlot.IsVisible,
                editSlot.IsEnabled,
                editSlot.IsHitTestVisible,
                editSlot.Opacity,
                editSlot.Width,
                editSlot.Height,
                editSlot.Margin,
                editSlot.HorizontalAlignment,
                editSlot.VerticalAlignment);

            editPreview.BeginInactivePrimeVisibility();
            editSlot.Margin = new Thickness(inactivePrimeOffscreenX, 0, 0, 0);
            editSlot.HorizontalAlignment = HorizontalAlignment.Left;
            editSlot.VerticalAlignment = VerticalAlignment.Top;
            editSlot.Width = editWorkspaceSize.Width;
            editSlot.Height = editWorkspaceSize.Height;
            editSlot.IsEnabled = false;
            editSlot.IsHitTestVisible = false;
            editSlot.Opacity = 1.0;
            editSlot.IsVisible = true;
            editSlot.Measure(editWorkspaceSize);
            editSlot.Arrange(new Rect(inactivePrimeOffscreenX, 0, editWorkspaceSize.Width, editWorkspaceSize.Height));
            editSlot.UpdateLayout();
            editPreview.UpdateLayout();
            return restore;
        }

        void RestartPrimeTimeout()
        {
            ReleasePrimeTimeout();
            primeTimeoutTimer = new Avalonia.Threading.DispatcherTimer
            {
                Interval = inactivePrimeTimeout
            };
            primeTimeoutTimer.Tick += OnPrimeTimeout;
            primeTimeoutTimer.Start();
        }

        void OnPrimeTimeout(object? sender, EventArgs e)
        {
            ApplicateTrace.DiagMs(
                "pane-seq",
                "editpreview-inactive-prime-timeout",
                $"pendingSource={pendingDocument?.Path ?? "(null)"} viewport={pendingViewportSize.Width:F0}x{pendingViewportSize.Height:F0}");
            CompletePrime(success: false, preserveCurrentVisibility: viewModel.IsEditMode);
        }

        void ReleasePrimeTimeout()
        {
            if (primeTimeoutTimer is null)
            {
                return;
            }

            primeTimeoutTimer.Stop();
            primeTimeoutTimer.Tick -= OnPrimeTimeout;
            primeTimeoutTimer = null;
        }

        void CompletePrime(bool success, bool preserveCurrentVisibility)
        {
            if (!primeInProgress && activePrimeRestore is null)
            {
                return;
            }

            ReleasePrimeTimeout();

            if (activePrimeRestore is { } restore)
            {
                editSlot.Margin = restore.Margin;
                editSlot.HorizontalAlignment = restore.HorizontalAlignment;
                editSlot.VerticalAlignment = restore.VerticalAlignment;
                editSlot.Width = restore.Width;
                editSlot.Height = restore.Height;
                editSlot.Opacity = restore.Opacity;
                if (!preserveCurrentVisibility)
                {
                    editSlot.IsVisible = restore.IsVisible;
                    editSlot.IsEnabled = restore.IsEnabled;
                    editSlot.IsHitTestVisible = restore.IsHitTestVisible;
                }

                activePrimeRestore = null;
            }

            editPreview.EndInactivePrimeVisibility();
            if (success && pendingDocument is not null)
            {
                primedDocument = pendingDocument;
                primedPreferences = pendingPreferences;
                primedViewportSize = pendingViewportSize;
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "editpreview-inactive-prime-complete",
                    $"source={pendingDocument.Path} viewport={pendingViewportSize.Width:F0}x{pendingViewportSize.Height:F0}");
            }

            primeInProgress = false;
            pendingDocument = null;
            pendingPreferences = null;
            pendingViewportSize = default;
        }
    }

    private static Size ResolveInactiveEditPrimeSize(Panel contentPanel, Control viewerSlot)
    {
        _ = contentPanel;
        var width = double.IsFinite(viewerSlot.Bounds.Width) && viewerSlot.Bounds.Width > 0
            ? viewerSlot.Bounds.Width
            : 0;
        var height = double.IsFinite(viewerSlot.Bounds.Height) && viewerSlot.Bounds.Height > 0
            ? viewerSlot.Bounds.Height
            : 0;
        return new Size(width, height);
    }

    private static Size ResolveInactiveEditPreviewViewportSize(Size editWorkspaceSize)
    {
        const double editSplitterWidth = 1.0;
        const double previewToolbarHeight = 34.0;
        var gutter = ApplicateDocumentLayout.GetWebSlotScrollBarGutter();
        var previewColumnWidth = System.Math.Max(1, (editWorkspaceSize.Width - editSplitterWidth) * 0.5);
        var viewportWidth = System.Math.Max(1, previewColumnWidth - gutter.Left - gutter.Right);
        var viewportHeight = System.Math.Max(1, editWorkspaceSize.Height - previewToolbarHeight);
        return new Size(viewportWidth, viewportHeight);
    }

    private static bool AreClose(double left, double right)
        => System.Math.Abs(left - right) < 0.5;

    private void OnApplicateMainWindowClosed(object? sender, EventArgs e)
    {
        _airspaceCompositor?.Dispose();
        _airspaceCompositor = null;
        _siblingMountBridge?.Dispose();
        _siblingMountBridge = null;
        _modeTransactionHostRouter?.Dispose();
        _modeTransactionHostRouter = null;
        _documentHealthBannerLiveRegion?.Dispose();
        _documentHealthBannerLiveRegion = null;
        _documentHealthAccessibilityComposition?.Dispose();
        _documentHealthAccessibilityComposition = null;
        Opened -= OnApplicateAccessibilityOpened;
        ApplicateWebMarkdownDocumentView.HostShortcutHandler = null;
        (DataContext as MainWindowViewModel)?.StopPeriodicUpdateChecks();
        Closed -= OnApplicateMainWindowClosed;
    }

    // Bridge JS keyhandler ↔ MainWindowViewModel commands. WebView2 captures
    // keyboard focus when the user clicks inside the rendered document, which
    // blocks window-level KeyBindings declared in MainWindow.axaml. The
    // renderer's wireHostShortcuts posts a host-shortcut message; this maps
    // the combo string to the matching command on MainWindowViewModel.
    private void InstallHostShortcutBridge(MainWindowViewModel viewModel)
    {
        ApplicateWebMarkdownDocumentView.HostShortcutHandler = combo =>
        {
            var tabOrdinal = TryReadHostShortcutTabOrdinal(combo);
            if (tabOrdinal.HasValue)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    TryActivateTabOrdinal(tabOrdinal.Value);
                });
                return;
            }

            if (viewModel.IsEditMode && combo is "ctrl+z" or "ctrl+y")
            {
                // Edit mode: the preview WebView holds keyboard focus, so
                // AvaloniaEdit's own Ctrl+Z/Y never fires and the source editor's
                // undo stack is otherwise unreachable. Route the forwarded shortcut
                // to the editor so undo/redo works from the preview half too (the
                // text half still undoes natively, and does not forward here). No-op
                // when the editor has nothing to undo/redo.
                var undoEdit = combo == "ctrl+z";
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (undoEdit)
                    {
                        _editWorkspaceView?.TryUndo();
                    }
                    else
                    {
                        _editWorkspaceView?.TryRedo();
                    }
                });
                return;
            }

            var command = combo switch
            {
                "ctrl+e" => viewModel.ToggleEditModeCommand,
                "ctrl+z" when !viewModel.IsEditMode => viewModel.UndoRealtimeInDocumentEditCommand,
                "ctrl+y" when !viewModel.IsEditMode => viewModel.RedoRealtimeInDocumentEditCommand,
                "ctrl+o" => viewModel.OpenFileCommand,
                "ctrl+s" => viewModel.SaveCommand,
                "ctrl+shift+s" => viewModel.SaveAsCommand,
                "ctrl+n" => viewModel.CreateNewDocumentCommand,
                "ctrl+r" => viewModel.ReloadCommand,
                "f5" => viewModel.ReloadCommand,
                "escape" => viewModel.ClearErrorCommand,
                "ctrl+t" => viewModel.ToggleTocCommand,
                _ => null
            };
            if (command is not null && command.CanExecute(null))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (command.CanExecute(null))
                    {
                        command.Execute(null);
                    }
                });
            }
        };

    }

    private void InstallSingleInstanceActivationBridge(
        MainWindowViewModel viewModel,
        ApplicateSingleInstanceService? singleInstance)
    {
        if (singleInstance is null)
        {
            return;
        }

        singleInstance.ActivationRequested += (_, args) =>
        {
            ApplicateDispatch.PostGuarded(async () =>
            {
                ApplicateForegroundWindowActivator.ActivateExternalRequest(this);

                if (args.ShutdownRequested)
                {
                    Close();
                    return;
                }

                if (args.FilePaths.Count == 0)
                {
                    return;
                }

                var openDocs = App.Services?.GetService<IOpenDocumentsService>();
                if (openDocs is not null)
                {
                    foreach (var path in args.FilePaths)
                    {
                        try
                        {
                            await openDocs.OpenAsync(path).ConfigureAwait(true);
                        }
                        catch (System.IO.IOException)
                        {
                            // File disappeared between secondary-process probe and primary open.
                        }
                        catch (UnauthorizedAccessException)
                        {
                            // Keep the existing window alive; the activation just fails closed.
                        }
                    }
                    ApplicateForegroundWindowActivator.ActivateExternalRequest(this);
                    return;
                }

                var lastPath = args.FilePaths[^1];
                try
                {
                    await viewModel.OpenPathAsync(lastPath).ConfigureAwait(true);
                    ApplicateForegroundWindowActivator.ActivateExternalRequest(this);
                }
                catch (System.IO.IOException)
                {
                    // Same failure mode as normal open; no extra surface in the activation path.
                }
            }, "single-instance-activation");
        };
    }

    private static OpenDocument? FindOpenDocumentByPath(IOpenDocumentsService openDocs, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var doc in openDocs.OpenDocuments)
        {
            if (string.Equals(doc.FilePath, path, System.StringComparison.OrdinalIgnoreCase))
            {
                return doc;
            }
        }

        return null;
    }

    /// <summary>
    /// Drop one entry from the recent-files list (case-insensitive, matching
    /// <see cref="ApplicateSession.BuildRecentPaths"/>'s dedup contract), then mirror the
    /// mutated list to the VM and persist -- in that fixed order, always exactly once each,
    /// even when <paramref name="path"/> matches nothing. <paramref name="recentPaths"/>
    /// stays the single writer-owner: this mutates it in place rather than replacing it.
    /// </summary>
    internal static void RemoveRecentPathAndCommit(
        List<string> recentPaths,
        string? path,
        Action<IReadOnlyList<string>> mirror,
        Action persist)
    {
        recentPaths.RemoveAll(p => string.Equals(p, path, System.StringComparison.OrdinalIgnoreCase));
        mirror(recentPaths);
        persist();
    }

    /// <summary>Forget every recent entry. Same mirror-then-persist contract as <see cref="RemoveRecentPathAndCommit"/>.</summary>
    internal static void ClearRecentPathsAndCommit(
        List<string> recentPaths,
        Action<IReadOnlyList<string>> mirror,
        Action persist)
    {
        recentPaths.Clear();
        mirror(recentPaths);
        persist();
    }

    /// <summary>
    /// D12 (decision <c>2026-07-26-d12-restore-fold-precedence</c>) clause 1: fold the WHOLE restore set
    /// into the recent list UP FRONT, before the first mirror push, so the first list the user sees is
    /// already the final one. Seeds from the persisted recent history (already most-recent-first), then
    /// folds every saved OPEN path and finally <paramref name="argvPath"/> through the pure
    /// <see cref="ApplicateSession.BuildRecentPaths"/> (move-to-front, case-insensitive dedup, cap).
    /// <para>
    /// The saved open set is folded LEAST-RECENT-FIRST by the persisted MRU's own ranking, so
    /// move-to-front leaves the open block in genuine activation-recency order rather than in reverse
    /// tab order. An open path the persisted MRU does not rank folds first, in <paramref name="savedOpen"/>
    /// order, so it lands behind the ranked ones -- the same two populations and the same tie-break
    /// <see cref="Rendering.ApplicateBackgroundTabPrefetcher.OrderCandidates"/> applies downstream.
    /// </para>
    /// <para>
    /// Returns nothing and publishes nothing: there is deliberately NO ledger of what it folded. d12
    /// clause 3 forbids PREDICTING the replay's adds -- a prediction outlives an add that never arrives
    /// and pre-claims an add the user may make first.
    /// </para>
    /// <para>
    /// Mutates <paramref name="recentPaths"/> IN PLACE so the host's single writer-owner list instance is
    /// never swapped underneath a reference already handed to the ViewModel mirror.
    /// </para>
    /// <para>
    /// Pure list arithmetic -- performs NO I/O. A saved open path that no longer exists on disk is folded
    /// anyway (declared delta 2); it is display-pruned while missing, per d11 clause 6. Adding an
    /// existence filter here would silently re-hide that delta and defeat the whole hoist.
    /// </para>
    /// <para>
    /// POSTCONDITION: the result never exceeds <see cref="ApplicateSession.MaxRecentPaths"/>, whether or
    /// not anything was folded. The persisted list is read as UNTRUSTED on this point -- every writer
    /// caps it, but nothing enforced that on read.
    /// </para>
    /// </summary>
    internal static void SeedRecentPathsForRestore(
        List<string> recentPaths,
        IReadOnlyList<string> savedRecent,
        IReadOnlyList<string> savedOpen,
        string? argvPath)
    {
        recentPaths.Clear();
        foreach (var recent in savedRecent)
        {
            if (!string.IsNullOrWhiteSpace(recent)
                && !recentPaths.Exists(p => string.Equals(p, recent, System.StringComparison.OrdinalIgnoreCase)))
            {
                recentPaths.Add(recent);
            }
        }

        void Fold(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var updated = ApplicateSession.BuildRecentPaths(recentPaths, path);
            recentPaths.Clear();
            recentPaths.AddRange(updated);
        }

        // The fold SEQUENCE for the saved open set. Move-to-front means the LAST fold ends at the
        // HEAD, so folding least-recent-first leaves the open block in persisted-recency order. The
        // ranks are read from `recentPaths` as it stands right now -- exactly the deduped persisted
        // MRU -- and MUST be captured before the first Fold, which mutates that list.
        //
        // Folding the open set in TAB order instead (what this did before) left the seed at exactly
        // REVERSE TAB ORDER and overwrote the genuine cross-session recency for precisely the
        // documents that are open. That recency is real, persisted data, not an inference: the MRU
        // records ACTIVATION as well as opening (d11's amended clause 3), the ActiveDocumentChanged
        // handler folds it and calls SaveSession in the same pass, and the store round-trips
        // RecentPaths. F1 of
        // work-items/bugs/2026-08-02-tab-prefetch-warms-the-wrong-three-documents.md.
        //
        // d12 clause 1 is preserved, not amended around: the WHOLE saved open set is still folded,
        // still up front, still before the first mirror push, still through the one pure
        // BuildRecentPaths owner, and still with no ledger of what was folded. Only the order within
        // the block changes, and only where the persisted MRU actually ranks a path -- an open path
        // it does not rank folds first, in savedOpen order, byte-identically to before, which is why
        // declared deltas 1, 2 and 3 (guards B4, B8, B9) are unchanged.
        var rank = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < recentPaths.Count; index++)
        {
            rank[recentPaths[index]] = index;
        }

        var unrankedOpen = new List<string>();
        var rankedOpen = new List<(string Path, int Rank)>();
        var rankedSeen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var open in savedOpen)
        {
            if (string.IsNullOrWhiteSpace(open))
            {
                continue;
            }

            if (!rank.TryGetValue(open, out var openRank))
            {
                // Unranked entries are deliberately NOT deduplicated: a repeated saved open path must
                // keep folding move-to-front, which is declared delta 3.
                unrankedOpen.Add(open);
            }
            else if (rankedSeen.Add(open))
            {
                rankedOpen.Add((open, openRank));
            }
        }

        // Distinct paths always carry distinct ranks (the seed above is deduplicated), so this
        // comparison is total and List.Sort's instability cannot reach the result.
        rankedOpen.Sort(static (left, right) => right.Rank.CompareTo(left.Rank));

        foreach (var open in unrankedOpen)
        {
            Fold(open);
        }

        foreach (var open in rankedOpen)
        {
            Fold(open.Path);
        }

        Fold(argvPath);

        // The cap is this seed's POSTCONDITION, never a side effect of a fold having happened to run.
        // Every WRITER already respects MaxRecentPaths; the READER did not. A persisted list that is
        // already over the cap -- hand-edited, merged, or written by an older build -- was copied in
        // whole above and handed straight back to the convergence SaveSession, and the store swallows
        // save failures (d11's accepted limitation), so the growth would be silent. The folds are the
        // only other enforcement point on this path, and a restore with an empty saved open set and no
        // argv document runs none of them.
        //
        // Only-forward: a restore that folds at all is byte-identical, because BuildRecentPaths already
        // returns at most MaxRecentPaths entries and nothing after a fold grows the list -- so this
        // RemoveRange is provably a no-op there. Trimming BEFORE the ranking above would NOT have been:
        // two saved open paths both sitting past the cap would lose their persisted recency relative to
        // each other and fall back to tab order, which is the very regression B12 fixed.
        if (recentPaths.Count > ApplicateSession.MaxRecentPaths)
        {
            recentPaths.RemoveRange(
                ApplicateSession.MaxRecentPaths,
                recentPaths.Count - ApplicateSession.MaxRecentPaths);
        }
    }

    /// <summary>
    /// D12 clause 2: the automatic MRU writer's own precondition. Folds <paramref name="path"/>
    /// move-to-front and mirrors -- EXCEPT when it is the one path the restore replay's
    /// <c>ReplayOpenAsync</c> bracket currently names (<paramref name="replayFoldInFlight"/>), which is
    /// DECLINED: no fold, no mirror. That is what stops a restore-driven add from resurrecting an entry
    /// the user removed or cleared during the restore window, which the post-restore convergence save
    /// would then persist.
    /// <para>
    /// The discriminator is the IDENTITY of the path, never a clock. d12 clause 4 forbids an
    /// <c>isRestoring</c>-style time window here: a genuine user open DOES reach the collection during
    /// restore (the VM-to-service bridge's Document branch is closed only by <c>inServiceLoad</c>), so a
    /// time gate would silently discard it.
    /// </para>
    /// <para>
    /// The parameter is ONE nullable path, never a set -- d12 clause 3. The check is ORIGIN-BLIND by
    /// construction: it compares path identity and cannot tell whose add it is looking at. See d12's
    /// accepted residual for the one bounded case where that costs a user's own add.
    /// </para>
    /// </summary>
    internal static void NoteRecentDocumentCore(
        List<string> recentPaths,
        string? replayFoldInFlight,
        string? path,
        Action<IReadOnlyList<string>> mirror)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (string.Equals(path, replayFoldInFlight, System.StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var updated = ApplicateSession.BuildRecentPaths(recentPaths, path);
        recentPaths.Clear();
        recentPaths.AddRange(updated);
        mirror(recentPaths);
    }

    /// <summary>
    /// The open-documents <c>CollectionChanged</c> body, extracted so its ONE fold predicate is
    /// reachable from a test driving a real <see cref="OpenDocumentsService"/>.
    /// <para>
    /// This is ONE of the MRU's two triggers; the other is
    /// <see cref="HandleActiveDocumentChangedForRecent"/>. Both call the same single writer, so the
    /// enumeration below settles only which COLLECTION changes count as a use -- an activation
    /// arrives on the other event entirely and is not among the actions listed here.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// The predicate is the ACTION, never the shape of the args. <c>_openDocuments</c> is private to
    /// <see cref="OpenDocumentsService"/> and surfaced only as a read-only wrapper, so that class's four
    /// mutation sites are the whole reachable action set:
    /// </para>
    /// <list type="bullet">
    /// <item><c>Add</c> — <c>OpenAsync</c> / <c>OpenStubAsync</c>. A document is being OPENED, which is
    /// exactly what d11 clause 3 makes the automatic writer's trigger. FOLD.</item>
    /// <item><c>Remove</c> — <c>Close</c>. Not an open, and closing a tab must not evict its recent
    /// entry. NO fold; it carries no <c>NewItems</c>, so the old predicate already excluded it.</item>
    /// <item><c>Move</c> — the tab-strip drag reorder. <c>ObservableCollection.Move</c> populates BOTH
    /// <c>OldItems</c> and <c>NewItems</c>, so a <c>NewItems is not null</c> predicate folded the dragged
    /// tab to the head of the recent list and the <paramref name="save"/> below persisted it. A layout
    /// gesture is not a USE. NO fold — this is the defect this predicate fixes.</item>
    /// <item><c>Replace</c> — UNREACHABLE today: its only source is <c>ObservableCollection.SetItem</c>,
    /// i.e. an assignment through the indexer, and nothing assigns to <c>_openDocuments[i]</c>. It also
    /// populates both lists, which is why narrowing to "not <c>Move</c>" would have been the wrong
    /// shape.</item>
    /// <item><c>Reset</c> — UNREACHABLE today: its only source is <c>ObservableCollection.ClearItems</c>,
    /// i.e. <c>Clear()</c>, which is never called. It carries neither list.</item>
    /// </list>
    /// <para>
    /// Testing the ACTION is what makes the two unreachable cases safe to leave unreachable: a future
    /// <c>Replace</c> or <c>Reset</c> mutation site is excluded by construction, so this enumeration does
    /// not have to be re-derived to stay correct.
    /// </para>
    /// <para>
    /// <paramref name="save"/> runs on EVERY change, the reorder included — tab ORDER is persisted as
    /// <c>ApplicateSession.OpenPaths</c>, so a reorder must still reach the session store. Only the MRU
    /// fold is withheld.
    /// </para>
    /// </remarks>
    internal static void HandleOpenDocumentsChanged(
        NotifyCollectionChangedEventArgs e,
        Action<string?> noteRecent,
        Action save)
    {
        // The semantic test is the ACTION. The null test after it is only the nullable-reference
        // obligation on IList? -- an Add always carries its new items -- never a second predicate.
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
        {
            foreach (var added in e.NewItems.OfType<OpenDocument>())
            {
                noteRecent(added.FilePath);
            }
        }

        save();
    }

    /// <summary>
    /// The <c>ActiveDocumentChanged</c> body's recent-files half: the MRU records a USE, and
    /// activating a document IS the use. Extracted so this trigger's ONE precondition is reachable
    /// from a test driving a real <see cref="OpenDocumentsService"/>, exactly as
    /// <see cref="HandleOpenDocumentsChanged"/> is for the collection trigger.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Filed defect <c>work-items/bugs/2026-08-02-mru-records-openings-not-activations.md</c>: the
    /// collection trigger alone fires only on <c>Add</c>, and <c>OpenAsync</c> deduplicates an
    /// already-open path and returns after <c>SetActive</c> WITHOUT an <c>Add</c>. So the list
    /// recorded first-OPENINGS and no tab switch ever reached it. This is the missing trigger, added
    /// beside the existing one rather than by teaching <c>OpenAsync</c>'s dedupe path to <c>Add</c> —
    /// a synthetic <c>Add</c> would change what EVERY observer of that collection sees (the tabs
    /// strip's rebuild, the session snapshot's open set) to buy an MRU bump.
    /// </para>
    /// <para>
    /// Both triggers funnel into the SAME <paramref name="noteRecent"/> writer, so d11 clause 3 still
    /// has exactly one automatic writer mutating exactly one list — what changes is the set of events
    /// that reach it, never the number of owners. d12 clause 2's replay decline therefore covers this
    /// trigger for free: it lives inside <see cref="NoteRecentDocumentCore"/>, and this handler adds
    /// no second precondition on top of it.
    /// </para>
    /// <para>
    /// The head check is this trigger's OWN precondition, and it is an identity test, never a clock.
    /// A fresh <c>OpenAsync</c> raises <c>Add</c> AND <c>SetActive</c>, so without it every open would
    /// fold twice and mirror twice — and each mirror re-runs the view model's per-entry
    /// <c>File.Exists</c> prune and rebuilds its <c>ObservableCollection</c>. Declining when the path
    /// is already most-recent is exact, not approximate:
    /// <see cref="ApplicateSession.BuildRecentPaths"/> is move-to-front, so folding a path already at
    /// index 0 reproduces the identical list. Nothing is skipped, only a no-op write.
    /// </para>
    /// <para>
    /// Persistence cadence is UNCHANGED by this: the subscription that owns this trigger already
    /// called <c>SaveSession</c> on every activation to keep <c>ActivePath</c> current, so no
    /// activation writes to disk that did not already write. The fold runs BEFORE that save so the
    /// snapshot carries the updated order rather than the previous one.
    /// </para>
    /// </remarks>
    internal static void HandleActiveDocumentChangedForRecent(
        IReadOnlyList<string> recentPaths,
        string? activePath,
        Action<string?> noteRecent)
    {
        // ClearActive raises this event with a null document -- a session-only untitled document owns
        // the window and no file is active. Nothing to record.
        if (string.IsNullOrWhiteSpace(activePath))
        {
            return;
        }

        if (recentPaths.Count > 0
            && string.Equals(recentPaths[0], activePath, System.StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        noteRecent(activePath);
    }

    /// <summary>
    /// The ONE definition of "this persisted path is unusable -- drop the entry and keep restoring the
    /// rest", shared by BOTH restore-loop catch sites (per-path and argv) so the two cannot drift apart.
    /// <para>
    /// SUBTYPE-INCLUSIVE for <see cref="System.IO.IOException"/>: FileNotFound, DirectoryNotFound,
    /// DriveNotFound and PathTooLong are the normal shapes of a stale saved path, so inclusion is
    /// mandatory rather than incidental. It EXCLUDES the programming and platform faults that happen to
    /// derive from the admitted argument types.
    /// </para>
    /// <para>
    /// Those exclusions are load-bearing, not cosmetic. <c>ObservableCollection.Add</c> raises
    /// CollectionChanged SYNCHRONOUSLY, so this design's own MRU handler runs INSIDE these catch blocks;
    /// a naive four-branch type test would silently swallow an <see cref="ArgumentNullException"/> thrown
    /// from the very code this change introduces. Everything not admitted here still propagates.
    /// </para>
    /// </summary>
    internal static bool IsUnusablePersistedPath(System.Exception ex)
    {
        return ex switch
        {
            // Excluded FIRST: each of these derives from an admitted type below, and a type test is
            // necessarily subtype-inclusive. None is reachable from a corrupt persisted path -- the loop
            // skips blank entries and both service entry points re-check IsNullOrWhiteSpace and throw a
            // PLAIN ArgumentException before reaching Path.GetFullPath -- so excluding them drops no
            // legitimate case and keeps real faults loud.
            System.ArgumentNullException => false,
            System.ArgumentOutOfRangeException => false,
            System.PlatformNotSupportedException => false,
            System.IO.IOException => true,
            System.UnauthorizedAccessException => true,
            System.ArgumentException => true,
            System.NotSupportedException => true,
            _ => false,
        };
    }

    /// <summary>
    /// Compose the session snapshot to persist, or decide that this process must persist NOTHING.
    /// <para>
    /// d13 clause 4: the composition root -- not the store -- owns what to do about an unobservable
    /// read. Returns <c>null</c> when <paramref name="observedSession"/> is <c>null</c>, i.e. when the
    /// store reported that the persisted state could not be OBSERVED and the user's real tab set and
    /// recent-files history may still be sitting on disk intact. Writing a live snapshot over that
    /// baseline destroys both, silently, from one transient read failure.
    /// </para>
    /// <para>
    /// The refusal lives HERE, in a returned value, rather than in a caller-side <c>if</c>, because
    /// the caller cannot proceed without the value: <c>SaveAsync</c> takes a NON-nullable session, so
    /// every way of defanging the refusal that leaves this value on the write path is CS8604 -- a
    /// build error under <c>Nullable=enable</c> + <c>TreatWarningsAsErrors</c>. A <c>bool</c>
    /// predicate would not have worked; its verdict can be discarded as a bare expression statement.
    /// </para>
    /// <para>
    /// Pure by construction -- no store, no DI, no dispatcher, no <c>Window</c> state, no I/O -- which
    /// is what makes the policy directly testable with no fake for <c>IApplicateSessionStore</c>.
    /// </para>
    /// </summary>
    internal static ApplicateSession? ComposeSessionSnapshot(
        ApplicateSession? observedSession,
        List<string> openPaths,
        string? activeDocumentPath,
        string? lastActivePath,
        List<string> recentPaths)
    {
        if (observedSession is null)
        {
            return null;
        }

        // ActivePath must ALWAYS be an OPEN path (or null). Guard BOTH inputs:
        //  - ActiveDocument may briefly still point at a just-removed file
        //    (Close removes the doc from OpenDocuments — firing this
        //    CollectionChanged save — BEFORE it re-points ActiveDocument);
        //  - the last-active-file fallback restores the last-viewed file after a
        //    session-only untitled owns the window (Ctrl+N leaves the file tabs
        //    open), but must not resurrect a file that was closed.
        // A dangling ActivePath with empty OpenPaths would make the next startup
        // hold the reveal gate for a doc that never restores (15s fallback).
        // The OrdinalIgnoreCase comparer is load-bearing, not decorative: Windows paths differing
        // only in case are the SAME file, and dropping it silently rejects a correct ActivePath.
        string? PathIfStillOpen(string? path)
            => path is not null && openPaths.Contains(path, System.StringComparer.OrdinalIgnoreCase)
                ? path
                : null;
        return new ApplicateSession
        {
            OpenPaths = openPaths,
            ActivePath = PathIfStillOpen(activeDocumentPath)
                ?? PathIfStillOpen(lastActivePath),
            RecentPaths = recentPaths,
        };
    }

    private void InstallActiveDocumentBridge(MainWindowViewModel viewModel)
    {
        var openDocs = App.Services?.GetService<IOpenDocumentsService>();
        if (openDocs is null)
        {
            return;
        }

        // In-place update channel (task-toggle). Commit: a VERIFIED flip moves
        // every snapshot silently — shared hosts (Source swap, no render) and
        // the open-docs mirror — so nothing repaints and the scroll never
        // moves. Revert: a refusal with unchanged disk sets the ONE checkbox
        // back surgically (a value-equal reload would no-op and leave the DOM
        // lying). Hosts are app-lifetime singletons: no unsubscribe needed.
        var channelHostProvider = App.Services?.GetService<IApplicateSharedWebViewHostProvider>();
        var channelViewerHost = channelHostProvider?.ViewerHost
            ?? App.Services?.GetService<IApplicateSharedWebViewHost>();
        var channelEditHost = channelHostProvider?.EditPreviewHost;

        void MirrorReadingInPlaceEdit(
            MarkdownSource source,
            Action<IApplicateSharedWebViewHost> patchHost,
            bool applyViewerDomPatch)
        {
            if (applyViewerDomPatch && channelViewerHost is not null)
            {
                patchHost(channelViewerHost);
            }

            if (channelEditHost is not null && !ReferenceEquals(channelEditHost, channelViewerHost))
            {
                patchHost(channelEditHost);
            }

            channelViewerHost?.CommitInPlaceSourceSwap(source);
            if (channelEditHost is not null && !ReferenceEquals(channelEditHost, channelViewerHost))
            {
                channelEditHost.CommitInPlaceSourceSwap(source);
            }

            var mirrored = FindOpenDocumentByPath(openDocs, source.Path);
            if (mirrored is not null
                && !string.Equals(mirrored.SourceText, source.Content, System.StringComparison.Ordinal))
            {
                // Reading-mode realtime content is unsaved. The session remains
                // the dirty owner, so this mirror must not clear its tab marker.
                openDocs.UpdateSourceText(mirrored, source.Content, preserveModified: true);
            }
        }

        void ApplyHistoryDomPatch(
            IApplicateSharedWebViewHost host,
            InPlaceEditHistoryTransition transition)
        {
            switch (transition.DomPatch.Kind)
            {
                case RealtimeInDocumentEditDomPatchKind.TaskCheckbox:
                    host.View.SetTaskCheckboxState(
                        transition.DomPatch.Line,
                        transition.DomPatch.Checked,
                        transition.Source.Path);
                    return;
                case RealtimeInDocumentEditDomPatchKind.TableCell
                    when transition.DomPatch.Text is { } text && transition.DomPatch.Key is { } key:
                    host.View.SetTableCellText(
                        transition.DomPatch.Line,
                        transition.DomPatch.CellIndex,
                        text,
                        key,
                        transition.Source.Path,
                        transition.DomPatch.Raw);
                    return;
                case RealtimeInDocumentEditDomPatchKind.TableCell:
                    throw new InvalidOperationException("Realtime table-cell history patch requires canonical text and key.");
                default:
                    throw new InvalidOperationException($"Unsupported realtime history patch kind '{transition.DomPatch.Kind}'.");
            }
        }

        viewModel.TaskToggleCommitted += (_, commit) =>
        {
            // Viewer surface: its DOM received the user's click, so the silent
            // swap's premise already holds.
            MirrorReadingInPlaceEdit(
                commit.Source,
                host => host.View.SetTaskCheckboxState(commit.Line, commit.Checked, commit.Source.Path),
                applyViewerDomPatch: false);
        };
        viewModel.TaskToggleDomRevertRequested += (_, revert) =>
            channelViewerHost?.View.SetTaskCheckboxState(revert.Line, revert.Checked, revert.Path);

        // Edit-originated toggle: the edit-preview DOM received the click, so
        // the silent swap's premise already holds there. The flip is an
        // UNSAVED buffer edit — the viewer snapshot and the open-docs mirror
        // stay at disk content (the dirty/save flow owns them).
        viewModel.EditPreviewTaskToggleCommitted += (_, commit) =>
        {
            // Fail closed: only advance the edit-preview Source once the directed
            // edit actually reached the source editor. If it did not (missing
            // editor / invalid span), the buffer is unchanged, so swapping Source
            // would leave the preview ahead of the buffer and silently drop the
            // edit on the next save — revert the optimistic DOM flip instead.
            if (_editWorkspaceView?.ApplyEditModeSourceEdit(commit.Start, commit.Length, commit.Replacement) == true)
            {
                channelEditHost?.CommitInPlaceSourceSwap(commit.Source);
            }
            else
            {
                channelEditHost?.View.SetTaskCheckboxState(commit.Line, !commit.Checked, commit.Source.Path);
            }
        };
        viewModel.EditPreviewTaskToggleRevertRequested += (_, revert) =>
            channelEditHost?.View.SetTaskCheckboxState(revert.Line, revert.Checked, revert.Path);

        // Table-cell channel. Successful acknowledgements always carry the
        // canonical decoded text/key. Patch every involved DOM before its
        // silent source swap. Whether the distinct edit host is primed at all is
        // now conditional -- it stays unprimed until the session enters edit mode
        // once. These patches keep a PRIMED host's fast path valid (it never saw
        // the viewer's edit and would otherwise claim source it did not render)
        // and are inert on an unprimed one, where every edit-host leg
        // early-returns on !_hasLoadedDocument.
        viewModel.TableCellCommitted += (_, commit) =>
        {
            MirrorReadingInPlaceEdit(
                commit.Source,
                host => host.View.SetTableCellText(commit.Line, commit.CellIndex, commit.Text, commit.Key, commit.Source.Path, commit.Raw),
                applyViewerDomPatch: true);
        };
        viewModel.TableCellEditRefused += (_, refusal) =>
            channelViewerHost?.View.RejectTableCellEdit(refusal.Line, refusal.CellIndex, refusal.Path, refusal.Busy);

        viewModel.EditPreviewTableCellCommitted += (_, commit) =>
        {
            // Fail closed (mirror of the checkbox channel): only patch + swap the
            // edit-preview when the directed edit reached the source editor.
            if (_editWorkspaceView?.ApplyEditModeSourceEdit(commit.Start, commit.Length, commit.Replacement) == true)
            {
                channelEditHost?.View.SetTableCellText(commit.Line, commit.CellIndex, commit.Text, commit.Key, commit.Source.Path, commit.Raw);
                channelEditHost?.CommitInPlaceSourceSwap(commit.Source);
            }
            else
            {
                channelEditHost?.View.RejectTableCellEdit(commit.Line, commit.CellIndex, commit.Source.Path);
            }
        };
        viewModel.EditPreviewTableCellEditRefused += (_, refusal) =>
            channelEditHost?.View.RejectTableCellEdit(refusal.Line, refusal.CellIndex, refusal.Path, refusal.Busy);

        viewModel.InPlaceEditHistoryTransitioned += (_, transition) =>
            MirrorReadingInPlaceEdit(
                transition.Source,
                host => ApplyHistoryDomPatch(host, transition),
                applyViewerDomPatch: true);

        viewModel.InPlaceEditDiscarded += (_, source) =>
        {
            if (channelEditHost is not null && !ReferenceEquals(channelEditHost, channelViewerHost))
            {
                // Reading-mode commits patch then silently swap the distinct
                // primed edit host. Discard has no one-element inverse patch,
                // so re-render that non-origin host from the persisted source.
                channelEditHost.View.RefreshInPlaceSource(source);
            }
        };

        // Bidirectional sync between IOpenDocumentsService (tabs strip source
        // of truth) and the upstream `MainWindowViewModel.Document` value
        // (what actually renders). Flags prevent the two paths from ping-
        // ponging when an open or close cascades through both sides.
        //
        // Every VM mutation happens on the Avalonia UI thread because
        // ObservableProperty writes touch AvaloniaObject styled properties
        // (which assert thread affinity). Service events may originate on
        // a thread-pool continuation of File.ReadAllTextAsync, so we hop
        // back through Dispatcher.UIThread.Post before invoking the VM.
        var inServiceLoad = false;
        var inVmMirror = false;
        // Non-null while a dirty-prompted tab switch is awaiting Save / Discard /
        // Cancel. The Document-mirror must not re-Activate any OTHER document in
        // that window (a Save resolution publishes the OLD doc via
        // ApplySavedDocument before the queued switch runs, which would flip the
        // tab strip back and leave tabs/editor split-brained).
        OpenDocument? pendingDirtySwitchTarget = null;

        // Last non-null active FILE path — preserved so a session save while a
        // session-only untitled owns the window (ActiveDocument cleared to null)
        // still records the last real file to restore, not the first tab.
        string? lastActivePath = null;

        // A session-only untitled document (created by Ctrl+N) owns the window:
        // VM.Document is null (no file rendered) AND the editor session is the
        // untitled one (CurrentPath is null — set to a real path only on load/
        // save). In this state no OPEN FILE is active, so the null-mirror must not
        // treat the Document clear as a tab close, and no file tab may stay
        // highlighted.
        bool UntitledSessionOwnsWindow()
            => viewModel.Document is null && viewModel.EditorSession is { CurrentPath: null };

        static double NormalizeScrollProgress(double progress)
            => double.IsFinite(progress) ? System.Math.Clamp(progress, 0, 100) : 0;

        void ApplyOpenedDocumentInPlaceWithScroll(OpenDocument activeDocument)
        {
            var progress = NormalizeScrollProgress(activeDocument.ScrollProgressPercent);
            var nextSource = new MarkdownSource(
                activeDocument.FilePath,
                activeDocument.DisplayName,
                activeDocument.SourceText);

            viewModel.ReadingProgress = progress;
            viewModel.ApplyOpenedDocumentInPlace(nextSource);
            viewModel.ReadingProgress = progress;
        }

        openDocs.ActiveDocumentChanged += (_, args) =>
        {
            if (inVmMirror)
            {
                return;
            }

            ApplicateDispatch.PostGuarded(async () =>
            {
                if (args.ActiveDocument is null)
                {
                    // A session-only untitled document owns the window: clearing
                    // the active FILE tab is NOT a close — do not run CloseFile
                    // (which would destroy the untitled draft). Just let the tabs
                    // strip show no highlighted file tab.
                    if (UntitledSessionOwnsWindow())
                    {
                        return;
                    }
                    if (viewModel.CloseFileCommand.CanExecute(null))
                    {
                        viewModel.CloseFileCommand.Execute(null);
                    }
                    return;
                }

                // A tab click while the unsaved-changes prompt is already open:
                // RunWithDirtyCheckAsync would drop the action anyway (early
                // return on IsDirtyPromptOpen), but the service has already
                // committed the click — snap the tab strip back to the document
                // the editor still holds so the highlight stays truthful while
                // the user resolves the prompt. (The prompt scrim does NOT cover
                // the tab strip, so this is an ordinary click, not a rare race.)
                if (viewModel.IsDirtyPromptOpen)
                {
                    var editorDoc = FindOpenDocumentByPath(
                        openDocs,
                        viewModel.EditorSession?.CurrentPath ?? viewModel.Document?.Path);
                    if (editorDoc is not null
                        && !ReferenceEquals(openDocs.ActiveDocument, editorDoc))
                    {
                        inVmMirror = true;
                        try
                        {
                            openDocs.Activate(editorDoc);
                        }
                        finally
                        {
                            inVmMirror = false;
                        }
                    }
                    else if (editorDoc is null
                        && UntitledSessionOwnsWindow()
                        && openDocs.ActiveDocument is not null)
                    {
                        // Same click, but the editor holds a session-only untitled
                        // (no path -> editorDoc null): there is no file tab to snap
                        // back to, so clear the active file instead. Otherwise the
                        // tab the user just clicked stays highlighted over the
                        // untitled for the whole time the prompt is open. Same
                        // inVmMirror latch as the snap-back above.
                        inVmMirror = true;
                        try
                        {
                            openDocs.ClearActive();
                        }
                        finally
                        {
                            inVmMirror = false;
                        }
                    }

                    return;
                }

                var newPath = args.ActiveDocument.FilePath;
                var currentPath = viewModel.Document?.Path;
                if (string.Equals(currentPath, newPath, System.StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Multi-tab startup-scaling polish: if the activated tab
                // is a lazy STUB (created by OpenStubAsync during session-
                // restore, contents not yet read), fill its SourceText
                // from EarlyDocumentCache or disk before anything reads
                // it. Without this, the edit-mode branch below would
                // publish an empty MarkdownSource into the editor and
                // the reader branch would set VM.Document from the cache
                // but leave the OpenDocument.SourceText stale for any
                // later cross-source dedup checks.
                if (!args.ActiveDocument.IsLoaded)
                {
                    try
                    {
                        await openDocs.EnsureLoadedAsync(args.ActiveDocument)
                            .ConfigureAwait(true);
                    }
                    catch (System.IO.IOException)
                    {
                        // File became unreadable since the session
                        // recorded it. Fall through; the reader-mode
                        // OpenPathAsync below will surface the typed
                        // error and either way the welcome state is
                        // reached.
                    }
                    catch (System.UnauthorizedAccessException)
                    {
                        // Same fallthrough as IOException.
                    }
                }

                // Edit mode path: do NOT call OpenPathAsync because its
                // internal ApplyLoadedDocument sets IsEditMode = false,
                // unmounting the EditWorkspace and momentarily flashing
                // reader mode before we re-toggle back to edit. Use the
                // in-place variant instead — it updates Document AND
                // RenderedDocument AND _currentPath AND State AND
                // EditorSession in one pass, keeping IsEditMode=true so
                // the edit workspace stays mounted throughout. The
                // previous code only set Document + session.ApplyLoaded,
                // leaving RenderedDocument stale. On leave-edit Bridge
                // would show the viewer at the new tab's title but with
                // the OLD tab's RenderedDocument painted — visible as
                // "tabs and file don't match" desync (user-reported).
                if (viewModel.NeedsDirtySwitchRouting)
                {
                    // Stale-activation guard — the edit-branch counterpart of the
                    // reader guard at its apply site below. This lambda is POSTED, and
                    // EnsureLoadedAsync above really suspends whenever the activated tab
                    // is a restored stub the startup pre-read did not cache (it caches
                    // only the active path). A newer activation then runs to completion
                    // inside that window, and this one resumes stale. Applying it would
                    // clobber the newer document AND drag the tab strip back to the stale
                    // one (the posted reconciler re-asserts `target`) — the user's last
                    // click loses to an older one.
                    //
                    // Placed before the H2 load-failure guard on purpose: a stale failed
                    // load must not toast "load failed" for a tab the user already left,
                    // nor snap the strip back to `previous`. The current activation's own
                    // lambda owns the current tab.
                    //
                    // One currency check per return path, after that path's last
                    // suspension, before its first side effect. This is NOT a second layer
                    // over the reader guard: the branches are disjoint return paths — this
                    // one returns below and never reaches the reader guard.
                    //
                    // Runtime-proven (first reproduction of this race in the repo):
                    // .scratch/bug9/PROOF-trace.txt.
                    if (!ReferenceEquals(args.ActiveDocument, openDocs.ActiveDocument))
                    {
                        return;
                    }

                    var target = args.ActiveDocument;

                    // The tab we are leaving = the document the editor holds.
                    var previous = FindOpenDocumentByPath(
                        openDocs, viewModel.EditorSession!.CurrentPath);

                    // Audit H2 guard: the stub load above failed (swallowed
                    // IOException / UnauthorizedAccessException) — its
                    // SourceText is still EMPTY. Applying it would show an
                    // empty editor for a file with real on-disk content, and
                    // a later Ctrl+S would truncate the file. Bail WITHOUT
                    // overwriting: keep the current session, snap the tab
                    // strip back, and tell the user. (Do NOT route through
                    // OpenPathAsync here — its failure path clears
                    // IsEditMode/EditorSession, killing any draft.)
                    if (!target.IsLoaded)
                    {
                        viewModel.NotifyActiveTabLoadFailed(target.DisplayName);
                        if (previous is not null
                            && !ReferenceEquals(openDocs.ActiveDocument, previous))
                        {
                            inVmMirror = true;
                            try
                            {
                                openDocs.Activate(previous);
                            }
                            finally
                            {
                                inVmMirror = false;
                            }
                        }

                        return;
                    }

                    // Audit Critical #1: route the swap through the same
                    // unsaved-changes prompt used by close/reload/open. Clean
                    // editor -> runs immediately (behavior unchanged). Dirty
                    // editor -> queues the swap behind Save / Discard / Cancel
                    // instead of silently overwriting the draft. The service
                    // already committed the click, so Cancel snaps the tab
                    // strip back to the previous document.
                    //
                    // When a DIRTY session-only untitled owns the window, that
                    // queued prompt leaves the just-clicked file tab highlighted
                    // over the untitled for the whole time it is open. Clear the
                    // active file first so no tab is highlighted behind the draft.
                    // Gate on IsDirty (mirrors the VM's mode-independent
                    // RequiresDirtyResolution = EditorSession?.IsDirty == true):
                    // a CLEAN untitled switches immediately with no prompt, and an
                    // unconditional clear there would add a null->target
                    // double-Rebuild flicker on every clean switch. Hold the
                    // inVmMirror latch (as P1/P2/P4 do) so this null activation does
                    // not re-enter the handler and reach the CloseFile branch.
                    if (UntitledSessionOwnsWindow()
                        && viewModel.EditorSession!.IsDirty
                        && openDocs.ActiveDocument is not null)
                    {
                        inVmMirror = true;
                        try
                        {
                            openDocs.ClearActive();
                        }
                        finally
                        {
                            inVmMirror = false;
                        }
                    }

                    pendingDirtySwitchTarget = target;
                    await viewModel.RequestDocumentSwitchWithDirtyCheckAsync(
                        () =>
                        {
                            // ONE posted reconciler resolves the switch. A Save
                            // resolution publishes the OLD document (via
                            // ApplySavedDocument) and its Document-mirror lambda
                            // is POSTED before this queued switch runs — so the
                            // suppression flag must stay up until that post has
                            // drained, and only then may the target be
                            // re-asserted. Clearing the flag synchronously here
                            // would let the drained mirror re-activate the old
                            // tab (tabs/editor split-brain, fable acceptance
                            // must-fix). Posts drain only after this synchronous
                            // action completes, so posting BEFORE the apply
                            // keeps the same FIFO (mirror → reconciler) AND
                            // guarantees the flag is released even if the apply
                            // throws.
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                pendingDirtySwitchTarget = null;
                                if (ReferenceEquals(openDocs.ActiveDocument, target))
                                {
                                    return;
                                }

                                inVmMirror = true;
                                try
                                {
                                    openDocs.Activate(target);
                                }
                                finally
                                {
                                    inVmMirror = false;
                                }
                            });

                            inServiceLoad = true;
                            try
                            {
                                ApplyOpenedDocumentInPlaceWithScroll(target);
                            }
                            finally
                            {
                                inServiceLoad = false;
                            }

                            return System.Threading.Tasks.Task.CompletedTask;
                        },
                        onCancel: () =>
                        {
                            // User kept the draft: the editor stays on `previous`,
                            // so the tab strip must revert to it as well. When an
                            // untitled session owns the window there is NO `previous`
                            // file to revert to (CurrentPath is null) — clear the
                            // active file instead, so the tab the user clicked does
                            // not stay highlighted behind the kept untitled draft.
                            pendingDirtySwitchTarget = null;
                            if (previous is null)
                            {
                                if (UntitledSessionOwnsWindow()
                                    && openDocs.ActiveDocument is not null)
                                {
                                    inVmMirror = true;
                                    try
                                    {
                                        openDocs.ClearActive();
                                    }
                                    finally
                                    {
                                        inVmMirror = false;
                                    }
                                }

                                return;
                            }

                            if (ReferenceEquals(openDocs.ActiveDocument, previous))
                            {
                                return;
                            }

                            inVmMirror = true;
                            try
                            {
                                openDocs.Activate(previous);
                            }
                            finally
                            {
                                inVmMirror = false;
                            }
                        }).ConfigureAwait(true);
                    return;
                }

                // Reader-mode tab switch: the open-doc service already owns
                // the activated tab's text once EnsureLoadedAsync succeeds.
                // Apply it in-place so every activation avoids the
                // OpenPathAsync disk/read pipeline; keep OpenPathAsync only
                // as the typed-error fallback when a restored stub could not
                // be materialized.
                //
                // Stale-activation guard: this handler is posted async (rapid
                // A->B->A queues several lambdas), and EnsureLoadedAsync above may
                // have awaited. If a newer activation has since superseded this one
                // (openDocs.ActiveDocument moved on), applying args.ActiveDocument
                // now would paint the wrong document under the now-current tab
                // (tabs show B, doc area shows A). Skip it — the current
                // activation's own posted lambda applies the correct document.
                if (!ReferenceEquals(args.ActiveDocument, openDocs.ActiveDocument))
                {
                    return;
                }

                var wasEditMode = viewModel.IsEditMode;
                inServiceLoad = true;
                try
                {
                    if (args.ActiveDocument.IsLoaded)
                    {
                        ApplyOpenedDocumentInPlaceWithScroll(args.ActiveDocument);
                    }
                    else
                    {
                        await viewModel.OpenPathAsync(newPath).ConfigureAwait(true);
                        // A newer activation may have superseded us during the
                        // async load; if so, the correct doc's own lambda will
                        // re-apply it, so stop rather than leave this stale one.
                        if (!ReferenceEquals(args.ActiveDocument, openDocs.ActiveDocument))
                        {
                            return;
                        }
                    }

                    if (wasEditMode
                        && !viewModel.IsEditMode
                        && viewModel.ToggleEditModeCommand.CanExecute(null))
                    {
                        viewModel.ToggleEditModeCommand.Execute(null);
                    }
                }
                finally
                {
                    inServiceLoad = false;
                }
            }, "active-document-changed-mirror");
        };

        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.ReadingProgress))
            {
                var active = openDocs.ActiveDocument;
                if (active is not null)
                {
                    openDocs.UpdateState(active, active.EditorCaret, viewModel.ReadingProgress);
                }
                return;
            }

            if (args.PropertyName == nameof(MainWindowViewModel.IsDirty))
            {
                // Mirror the dirty state onto the tab of the document the editor
                // session actually owns, NOT blindly onto ActiveDocument. VM.IsDirty
                // describes the doc at EditorSession.CurrentPath, which can differ from
                // ActiveDocument while a dirty-switch prompt is open (the service commits
                // the click to the target tab before the prompt resolves). Mirroring onto
                // ActiveDocument then clears/sets the marker on the WRONG tab: after a
                // Save/Discard-resolved switch, the previous tab's ● would never clear
                // because SetModified(newActive, false) no-ops. Resolve by the session's
                // path and fall back to ActiveDocument only when there is no session.
                var target = viewModel.EditorSession?.CurrentPath is { } sessionPath
                    ? FindOpenDocumentByPath(openDocs, sessionPath) ?? openDocs.ActiveDocument
                    : openDocs.ActiveDocument;
                if (target is not null)
                {
                    openDocs.SetModified(target, viewModel.IsDirty);
                }
                return;
            }

            if (args.PropertyName != nameof(MainWindowViewModel.Document))
            {
                return;
            }

            // Scan the freshly-loaded document so the health banner can REPORT a
            // multi-line "\[ … \]" display block (it offers no repair; see the
            // view-model's diagnostics partial). Runs on every document change
            // including service-driven tab loads, so it sits before the
            // inServiceLoad early-return.
            viewModel.AnalyzeCurrentDocumentHealth();

            if (inServiceLoad)
            {
                return;
            }

            var document = viewModel.Document;
            var path = document?.Path;
            if (string.IsNullOrEmpty(path))
            {
                // VM cleared its document. If the user routed a tab close
                // through CloseFileCommand and the dirty prompt resolved
                // with Save/Discard, the service still holds that doc.
                // Mirror the VM clear by closing the active OpenDocument so
                // the tabs strip matches. If the user clicked Cancel, the
                // VM keeps its document and this branch is never entered.
                ApplicateDispatch.PostGuarded(async () =>
                {
                    // CreateNewDocument (Ctrl+N) also clears VM.Document before it
                    // installs the untitled EditorSession, but a session-only
                    // untitled now owns the window — NOT a close. Clear the active
                    // FILE tab (so none stays highlighted while the editor shows
                    // the untitled) WITHOUT closing, then bail.
                    //
                    // Snapshot/restore inVmMirror rather than forcing it false: a
                    // concurrent Save-As mirror (the non-null-Document branch
                    // below) may be parked on an await while holding this same
                    // latch (dirty untitled -> Ctrl+N -> Save-As posts that mirror
                    // FIRST, then this one). Clobbering the latch to false would let
                    // that mirror's post-await SetActive re-enter UNSUPPRESSED and
                    // swallow the freshly-created untitled draft.
                    if (UntitledSessionOwnsWindow())
                    {
                        var priorMirror = inVmMirror;
                        inVmMirror = true;
                        try
                        {
                            openDocs.ClearActive();
                        }
                        finally
                        {
                            inVmMirror = priorMirror;
                        }
                        return;
                    }

                    // Defensive: a real CloseFile leaves EditorSession null before
                    // it nulls Document, so this never fires today; kept so any
                    // future Document-null-with-a-live-session path is still not
                    // read as a tab close.
                    if (viewModel.EditorSession is not null)
                    {
                        return;
                    }

                    var active = openDocs.ActiveDocument;
                    if (active is null)
                    {
                        return;
                    }
                    inVmMirror = true;
                    try
                    {
                        openDocs.Close(active);
                    }
                    finally
                    {
                        inVmMirror = false;
                    }

                    // After Close, the service may have promoted a neighbor
                    // as the new active document. The ActiveDocumentChanged
                    // event for that promotion fires while inVmMirror == true
                    // (still in the close call stack), so the normal bridge
                    // path skips it and VM.Document stays null — leaving the
                    // user at the welcome screen instead of the neighbor.
                    // Catch up here: if a neighbor became active, mirror it
                    // back to the VM explicitly.
                    var promoted = openDocs.ActiveDocument;
                    if (promoted is null)
                    {
                        return;
                    }

                    // Pre-set Document + State synchronously from the open
                    // document's cached source so the welcome view does not
                    // render between the VM.Document = null tick and the
                    // (async) OpenPathAsync completion below. The full async
                    // load still runs to refresh RenderedDocument, but by
                    // then State is already Viewing and Document is non-null,
                    // so IsWelcome stays false and the welcome panel never
                    // becomes visible.
                    viewModel.Document = new MarkdownSource(
                        promoted.FilePath,
                        promoted.DisplayName,
                        promoted.SourceText);
                    viewModel.State = MarkMello.Presentation.ViewModels.ViewState.Viewing;

                    // No wasInEditMode snapshot/restore here: this block is
                    // reachable only with EditorSession == null (guard above),
                    // and the only path that nulls Document to get here is
                    // CloseFileCore, which sets IsEditMode = false BEFORE it
                    // nulls Document (pinned by
                    // ClosingFromEditModeClearsIsEditModeBeforeNullingDocument).
                    // So IsEditMode is already false; a restore would only
                    // resurrect an intent CloseFileCore deliberately dropped
                    // (close boots the user to reader mode by design). The old
                    // snapshot/restore pair here was dead code fighting that.
                    inServiceLoad = true;
                    try
                    {
                        await viewModel.OpenPathAsync(promoted.FilePath).ConfigureAwait(true);
                    }
                    catch (System.IO.IOException)
                    {
                        // Neighbor file became unreadable between close and
                        // reopen; user stays at welcome.
                    }
                    finally
                    {
                        inServiceLoad = false;
                    }
                }, "vm-document-cleared-mirror");
                return;
            }
            var fileName = document!.FileName;
            var content = document.Content;

            ApplicateDispatch.PostGuarded(async () =>
            {
                // If service already knows about this path, just activate it.
                // Otherwise also try a cross-source content+filename match
                // so that dropping the same physical file via WebView (temp
                // path) and Native (real path) produces a single tab.
                OpenDocument? known = null;
                foreach (var doc in openDocs.OpenDocuments)
                {
                    if (string.Equals(doc.FilePath, path, System.StringComparison.OrdinalIgnoreCase))
                    {
                        known = doc;
                        break;
                    }
                }

                if (known is null)
                {
                    foreach (var doc in openDocs.OpenDocuments)
                    {
                        if (string.Equals(doc.DisplayName, fileName, System.StringComparison.OrdinalIgnoreCase)
                            && string.Equals(doc.SourceText, content, System.StringComparison.Ordinal))
                        {
                            known = doc;
                            break;
                        }
                    }
                }

                inVmMirror = true;
                try
                {
                    if (known is null)
                    {
                        try
                        {
                            await openDocs.OpenAsync(path).ConfigureAwait(true);
                        }
                        catch (System.IO.IOException)
                        {
                            // File became unreadable between VM load and service mirror.
                        }

                        // While this save-mirror was parked on the file read, a
                        // Ctrl+N may have installed a session-only untitled that now
                        // owns the window. OpenAsync's own activation is stale in
                        // that case — re-clear so no file tab stays highlighted over
                        // the untitled editor (suppressed via the latch held here).
                        if (UntitledSessionOwnsWindow())
                        {
                            openDocs.ClearActive();
                        }
                    }
                    else if (!ReferenceEquals(known, openDocs.ActiveDocument)
                        && (pendingDirtySwitchTarget is null
                            || ReferenceEquals(known, pendingDirtySwitchTarget)))
                    {
                        // While a dirty-prompted tab switch is pending, a Save
                        // resolution publishes the OLD document (ApplySavedDocument)
                        // before the queued switch runs; re-activating it here
                        // would flip the tab strip back and split-brain tabs vs
                        // editor. Only the pending target may activate.
                        openDocs.Activate(known);
                    }

                    if (known is not null
                        && !string.Equals(known.SourceText, content, System.StringComparison.Ordinal))
                    {
                        openDocs.UpdateSourceText(known, content);
                    }
                }
                finally
                {
                    inVmMirror = false;
                }
            }, "vm-document-save-mirror");
        };

        // Persistence: restore the open documents list saved from the last
        // session, then layer any argv-opened document on top. While the
        // restore loop runs we suppress the auto-save subscription (below)
        // so the saved file isn't rewritten with each intermediate Add.
        var sessionStore = App.Services?.GetService<IApplicateSessionStore>();
        var isRestoring = sessionStore is not null;

        // D11 Recent files: accumulate USED document paths (most-recent-first, dedup, capped) across
        // sessions. Seeded from the restored session below, folded on each doc open AND on each
        // activation, persisted by SaveSession, and mirrored to the VM so the welcome screen can offer
        // them for re-opening. Two triggers, ONE writer (NoteRecentDocument) -- d11 clause 3.
        var recentPaths = new List<string>();

        // D12 clause 2: the ONE path the restore replay currently has in hand.
        // Declared HERE, in the same closure as recentPaths, so NoteRecentDocument below can read it.
        // NOT a second writer-owner of the recent state: it holds one path identity -- no order, no MRU
        // membership, no persistence -- and cannot outlive the single replay call that set it.
        // Written by the replay's TWO brackets and nowhere else: ReplayOpenAsync (the per-path open)
        // and the post-restore Activate. Both are the restore machinery acting on its own behalf --
        // the user clicked nothing -- which is exactly the origin the decline exists for. An
        // assignment anywhere else, or a replay-driven mutation left unbracketed, re-opens the defect.
        string? replayFoldInFlight = null;

        // D13 clause 1/4: the pre-restore on-disk baseline AS OBSERVED by the store. null means the
        // store could NOT observe it (an IO or access failure), so the user's real tabs and recents
        // may still be intact on disk and this process must persist nothing over them. Assigned
        // exactly ONCE, from the store call itself, and NEVER cleared -- the convergence save runs
        // after the restore loop's finally, so clearing it there would restore the defect in full.
        ApplicateSession? observedSession = null;

        void SaveSession()
        {
            if (isRestoring || sessionStore is null)
            {
                return;
            }

            var snapshot = ComposeSessionSnapshot(
                observedSession,
                openDocs.OpenDocuments.Select(d => d.FilePath).ToList(),
                openDocs.ActiveDocument?.FilePath,
                lastActivePath,
                recentPaths);
            if (snapshot is null)
            {
                // The on-disk session was never observed, so it may still hold the user's
                // tabs and recents. The composer owns that decision; this branch obeys it.
                return;
            }

            _ = sessionStore.SaveAsync(snapshot).AsTask();
        }

        // Fold a just-USED document into the recent list and mirror it to the VM. The ONE automatic
        // writer (d11 clause 3), reached from BOTH triggers below: every document add, and every
        // activation. D12: the eligibility check lives in this OWNER, not at either call site --
        // "is this the path the replay currently has in hand" is the writer's own precondition. The
        // marker is read LIVE on every invocation, so the core sees the value in force at that instant.
        void NoteRecentDocument(string? path)
        {
            NoteRecentDocumentCore(recentPaths, replayFoldInFlight, path, viewModel.SetRecentFiles);
        }

        // Explicit user-initiated storage writers (distinct from the auto-fold above): the
        // VM raises intent only, so the host performs the mutation, mirror, and persist.
        viewModel.RecentFileRemoveRequested += (_, path) =>
            RemoveRecentPathAndCommit(recentPaths, path, viewModel.SetRecentFiles, SaveSession);
        viewModel.RecentFilesClearRequested += (_, _) =>
            ClearRecentPathsAndCommit(recentPaths, viewModel.SetRecentFiles, SaveSession);

        ((INotifyCollectionChanged)openDocs.OpenDocuments).CollectionChanged += (_, e) =>
            HandleOpenDocumentsChanged(e, NoteRecentDocument, SaveSession);
        openDocs.ActiveDocumentChanged += (_, _) =>
        {
            if (openDocs.ActiveDocument is not null)
            {
                lastActivePath = openDocs.ActiveDocument.FilePath;
            }

            // The MRU's SECOND trigger. Activating a document is the "use" the list is named for, and
            // it is the only one that reaches a switch between already-open tabs -- OpenAsync dedupes
            // those without an Add, so the collection trigger above never sees them. Routed into the
            // SAME NoteRecentDocument writer, so d11 clause 3 keeps one automatic writer, and placed
            // BEFORE SaveSession so the save below persists the folded order in the same pass. This
            // adds no save: the SaveSession call was already unconditional on every activation.
            HandleActiveDocumentChangedForRecent(
                recentPaths,
                openDocs.ActiveDocument?.FilePath,
                NoteRecentDocument);

            SaveSession();
        };

        // Warm the OTHER open tabs' rendered body once the active document has
        // painted, so a tab click lands on a cache hit instead of a cold render.
        // Installed from HERE because this is the one scope that holds both the
        // open-documents service and the D11 recent-files (MRU) list the
        // prefetcher orders its candidates by. The list is snapshotted per
        // trigger, on this (UI) thread, and never mutated — d11 clause 1 keeps
        // the closure below the single writer-owner.
        InstallBackgroundTabPrefetch(openDocs, () => recentPaths.ToList());

        ApplicateDispatch.PostGuarded(async () =>
        {
            ApplicateSession saved = ApplicateSession.Empty;
            if (sessionStore is not null)
            {
                try
                {
                    // The SAME window-side observation the constructor's hold decision used. On an
                    // ordinary launch the constructor already made it, so this consumes that exact
                    // result and performs no second physical read; when command-line activation
                    // short-circuited the constructor before any read, this IS the first and only
                    // one. Either way the two window-side consumers can no longer disagree, which is
                    // what used to install the reveal gate for a document that then never restored.
                    observedSession = await ObserveStartupSessionOnce().ConfigureAwait(true);
                    saved = observedSession ?? ApplicateSession.Empty;
                    if (observedSession is null)
                    {
                        // Logged ONCE, at the cause. A line inside SaveSession's refusal would fire on
                        // every tab open and close for the whole process lifetime; this single cause
                        // fully determines every refusal that follows it.
                        ApplicateTrace.Diag("startup-applicate-window", "session-load unobserved");
                    }
                }
                catch
                {
                    // Contract-defensive only: the shipped store has no observable throwing path. It
                    // deliberately assigns NOTHING to observedSession -- an unobserved state must stay
                    // unobserved, so a future throwing store cannot license the destructive write.
                    saved = ApplicateSession.Empty;
                }
            }

            // Resolve argv BEFORE the seed so the up-front fold can include it. Nothing between the
            // session load above and here awaits, so this stays inside the same uninterruptible
            // dispatcher turn -- the user cannot interleave a remove or a clear before the seed lands.
            var argvPath = App.Services?.GetService<ICommandLineActivation>()?.GetActivationFilePath();
            if (string.IsNullOrWhiteSpace(argvPath))
            {
                argvPath = viewModel.Document?.Path;
            }

            // D12 clause 1: seed the recent list from the persisted history AND fold the whole restore
            // set (every saved open path, then argv) UP FRONT, then mirror ONCE. Previously the seed
            // carried RecentPaths only and each restored tab re-folded through NoteRecentDocument, which
            // (a) reshuffled the visible list once per tab and (b) folded back in the very entries a user
            // remove or clear had just dropped during the restore window -- the convergence save then
            // persisted that resurrected list. Folding here makes the first list the user sees the final
            // one, and the marker below declines the replay's own adds so they cannot re-pollute it.
            SeedRecentPathsForRestore(recentPaths, saved.RecentPaths, saved.OpenPaths, argvPath);
            viewModel.SetRecentFiles(recentPaths);

            // Multi-tab startup-scaling polish: determine the preferred
            // active path UP FRONT so the restore loop knows which one
            // single tab needs a full open (file read) and which ones
            // can be added as lightweight stubs. Argv wins over saved
            // active path because the user just explicitly asked for it
            // (mirrors the existing toActivate priority further below).
            // When no explicit ActivePath exists (legacy session), fall back
            // to the first non-empty open path as the startup document. That
            // keeps cold startup visible-first instead of fully opening every
            // restored tab before the user sees anything.
            var preferredActivePath = !string.IsNullOrWhiteSpace(argvPath)
                ? argvPath
                : saved.GetStartupDocumentPath();
            var canUseStubs = !string.IsNullOrWhiteSpace(preferredActivePath);

            // Open saved paths: the preferred-active path goes through
            // the full OpenAsync so its contents are read into the
            // OpenDocument right here. Non-active paths go through
            // OpenStubAsync (no file read) so cold-startup time does
            // not scale with N tabs. The early-document cache filled
            // by Program.StartSessionStartupDocumentPreRead is the
            // rendezvous for the active-doc fast path; stubs load when the
            // user clicks them later (EnsureLoadedAsync).
            // D12 clause 2: the ONE bracket every replay open goes through. It NAMES the path it is
            // about to open for exactly the lifetime of that one call, so the MRU writer -- which runs
            // synchronously inside ObservableCollection.Add, on this thread, inside this very await --
            // declines that add instead of re-folding a path the user just removed. The marker is
            // cleared in this finally on EVERY path (success, dedup, throw), so it cannot outlive the
            // call and cannot leak on a no-add route. An open added beside this bracket, unmarked,
            // silently restores the original defect for that path.
            async Task ReplayOpenAsync(string path, bool stub)
            {
                replayFoldInFlight = path;
                try
                {
                    if (stub)
                    {
                        await openDocs.OpenStubAsync(path).ConfigureAwait(true);
                    }
                    else
                    {
                        await openDocs.OpenAsync(path, activate: false).ConfigureAwait(true);
                    }
                }
                finally
                {
                    replayFoldInFlight = null;
                }
            }

            inVmMirror = true;
            try
            {
                foreach (var path in saved.OpenPaths)
                {
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    var isPreferred = canUseStubs
                        && string.Equals(
                            path,
                            preferredActivePath,
                            System.StringComparison.OrdinalIgnoreCase);

                    try
                    {
                        await ReplayOpenAsync(path, stub: canUseStubs && !isPreferred).ConfigureAwait(true);
                    }
                    catch (System.Exception ex) when (IsUnusablePersistedPath(ex))
                    {
                        // The persisted path is unusable: moved, deleted, access lost since last
                        // session, or corrupt enough that Path.GetFullPath rejects it. Drop this entry
                        // and keep restoring the rest -- exactly today's missing-file semantic, now
                        // covering the corrupt-path throws that used to escape the loop entirely and
                        // skip the whole post-restore tail. Every other exception type still propagates.
                    }
                }

                if (!string.IsNullOrWhiteSpace(argvPath))
                {
                    try
                    {
                        await ReplayOpenAsync(argvPath, stub: false).ConfigureAwait(true);
                    }
                    catch (System.Exception ex) when (IsUnusablePersistedPath(ex))
                    {
                        // Argv file may have moved between argv parse and now, or be unusable.
                        // Same one predicate as the per-path catch above, deliberately.
                    }
                }
            }
            finally
            {
                inVmMirror = false;
                isRestoring = false;
            }

            // D12: the post-restore tail runs under a finally so the consolidated save happens
            // even when the activation work below throws -- otherwise a remove or clear the user
            // made during the restore window is silently lost, because SaveSession was muted for
            // the whole window and nothing else writes it.
            //
            // The try opens HERE, AFTER the restore loop's own finally, deliberately and
            // load-bearingly: widening it over the loop would let SaveSession persist a PARTIAL
            // OpenPaths (it reads the LIVE openDocs.OpenDocuments), permanently dropping the tabs
            // that had not opened yet -- where today the session file survives untouched and the
            // next launch retries them all.
            try
            {
                // Pick the document to activate. Argv wins over the saved active
                // because the user just explicitly asked for it. If the preferred
                // path no longer exists in the restored set (file deleted, argv
                // pointed at a missing file, etc.) fall back to the first open
                // doc so the user is never left with an "active tab does not
                // match displayed file" state.
                // (preferredActivePath was already computed above to drive the
                // stub-vs-full-open decision in the restore loop; reused here
                // so the activation target stays consistent with the loop's
                // "full open" choice.)
                OpenDocument? toActivate = null;
                if (!string.IsNullOrWhiteSpace(preferredActivePath))
                {
                    foreach (var doc in openDocs.OpenDocuments)
                    {
                        if (string.Equals(doc.FilePath, preferredActivePath, System.StringComparison.OrdinalIgnoreCase))
                        {
                            toActivate = doc;
                            break;
                        }
                    }
                }
                if (toActivate is null && openDocs.OpenDocuments.Count > 0)
                {
                    toActivate = openDocs.OpenDocuments[0];
                }

                if (toActivate is not null)
                {
                    // D12: seed the last-active path BEFORE the first throwing await below. If
                    // EnsureLoadedAsync throws a type it does not catch, control reaches the convergence
                    // finally with ActiveDocument still null (the loop opened with activate: false) and
                    // lastActivePath null -- so the save would write ActivePath = null over a correct
                    // on-disk value. ComposeSessionSnapshot's PathIfStillOpen fallback (which SaveSession
                    // routes through) then writes the right path instead, and it already proves the path
                    // is still open -- that policy lives in the composer, not here. On the happy path the
                    // Activate below overwrites this via ActiveDocumentChanged: zero behaviour change.
                    lastActivePath = toActivate.FilePath;

                    // Multi-tab startup-scaling polish: make sure the
                    // chosen-active OpenDocument is fully loaded before
                    // anything reads its SourceText. In the happy path the
                    // restore loop above already called the full OpenAsync
                    // for the preferred path, so this is a no-op. In the
                    // fallback path (preferredActivePath was empty, missing,
                    // or refused to load and we picked OpenDocuments[0]
                    // which is a stub) the cache hit from
                    // Program.StartSessionStartupDocumentPreRead pays for the
                    // startup-tab read; on a true cache miss EnsureLoadedAsync
                    // falls through to disk. The Activate below fires
                    // ActiveDocumentChanged with inVmMirror=true so the
                    // bridge handler does not re-EnsureLoadedAsync on top
                    // of this call.
                    if (!toActivate.IsLoaded)
                    {
                        try
                        {
                            await openDocs.EnsureLoadedAsync(toActivate).ConfigureAwait(true);
                        }
                        catch (System.IO.IOException)
                        {
                            // Fall through; the OpenPathAsync below will
                            // surface the typed-error to the VM.
                        }
                        catch (System.UnauthorizedAccessException)
                        {
                            // Same fallthrough as IOException.
                        }
                    }

                    // Single canonical Activate — no ReferenceEquals dance because
                    // the restore loop above intentionally left ActiveDocument
                    // unchanged (likely null, unless upstream's argv-load fired
                    // PropertyChanged on Document before this lambda ran and the
                    // bridge's mirror set it to argvPath's OpenDocument). Either
                    // way, an explicit Activate here is correct: either it
                    // promotes from null to toActivate, or it confirms toActivate
                    // (which the existing SetActive-no-op guard handles silently).
                    inVmMirror = true;

                    // D12 clause 2, carried onto the MRU's activation trigger: this activation is the
                    // REPLAY's own, not a use -- the user clicked nothing, the restore simply finished.
                    // Naming its path for exactly this call makes the one MRU writer decline it, so a
                    // remove or clear the user made during the restore window is not undone by the
                    // restore completing. The seed above already placed the whole restored set in its
                    // d12 clause 1 order; this activation must not re-head it.
                    //
                    // inVmMirror is deliberately NOT the discriminator here: it is set around genuine
                    // USER activations too (the VM-to-service bridge sets it whenever the view model's
                    // Document drives the service, which is how opening a recent-files entry arrives),
                    // so gating the fold on it would silently swallow the very tab-switch case this
                    // trigger exists to record. The path identity is the discriminator, per d12 clause 3.
                    replayFoldInFlight = toActivate.FilePath;
                    try
                    {
                        openDocs.Activate(toActivate);
                    }
                    finally
                    {
                        replayFoldInFlight = null;
                        inVmMirror = false;
                    }

                    var startupLoadIsPending = viewModel.IsOpeningPath(toActivate.FilePath);
                    if (!string.Equals(viewModel.Document?.Path, toActivate.FilePath, System.StringComparison.OrdinalIgnoreCase)
                        && !startupLoadIsPending)
                    {
                        inServiceLoad = true;
                        try
                        {
                            await viewModel.OpenPathAsync(toActivate.FilePath).ConfigureAwait(true);
                        }
                        catch (System.IO.IOException)
                        {
                            // File may have moved between restore and the VM load.
                        }
                        finally
                        {
                            inServiceLoad = false;
                        }
                    }
                }
            }
            finally
            {
                // Flush a consolidated save now that the restored set is final.
                SaveSession();
            }
        }, "startup-session-restore");
    }

    // PE r2 item A — pre-warm wiring. Runs once at ctor time, right after
    // InstallSharedWebViewWarmupPanel populated _warmupParent and parented the
    // shared View under it. The visible reader host gets first claim on cold
    // WebView2 startup; edit-preview prewarm is deferred until the reader has
    // revealed or the fallback timer fires. That keeps startup scoped to the
    // visible surface before background work warms the first Ctrl+E path.
    private void InstallSharedWebViewPreWarm()
    {
        var provider = App.Services?.GetService<IApplicateSharedWebViewHostProvider>();
        if (provider is not null)
        {
            _ = provider.ViewerHost.PreWarmShellAsync();
            if (!ReferenceEquals(provider.ViewerHost, provider.EditPreviewHost))
            {
                InstallDeferredSecondaryWebViewPreWarm(provider.ViewerHost, provider.EditPreviewHost);
            }

            return;
        }

        var sharedHost = App.Services?.GetService<IApplicateSharedWebViewHost>();
        if (sharedHost is not null)
        {
            _ = sharedHost.PreWarmShellAsync();
        }
    }

    private void InstallDeferredSecondaryWebViewPreWarm(
        IApplicateSharedWebViewHost visibleHost,
        IApplicateSharedWebViewHost secondaryHost)
    {
        var queued = false;
        DispatcherTimer? delayTimer = null;
        var fallbackTimer = new DispatcherTimer { Interval = SecondaryWebViewPreWarmFallbackDelay };
        EventHandler? onPrimaryDocumentRevealReady = null;
        EventHandler? onPrimaryProgressiveAppendCompleted = null;
        EventHandler<ApplicateRendererFailureEvent>? onPrimaryRendererFailed = null;
        EventHandler? onWindowClosed = null;

        void CleanupTriggers()
        {
            if (onPrimaryDocumentRevealReady is not null)
            {
                visibleHost.View.DocumentRevealReady -= onPrimaryDocumentRevealReady;
            }

            if (onPrimaryProgressiveAppendCompleted is not null)
            {
                visibleHost.View.ProgressiveAppendCompleted -= onPrimaryProgressiveAppendCompleted;
            }

            if (onPrimaryRendererFailed is not null)
            {
                visibleHost.RendererFailed -= onPrimaryRendererFailed;
            }

            fallbackTimer.Stop();
            fallbackTimer.Tick -= OnFallbackTick;
        }

        void CleanupAll()
        {
            CleanupTriggers();
            if (delayTimer is not null)
            {
                delayTimer.Stop();
                delayTimer.Tick -= OnDelayTick;
                delayTimer = null;
            }

            if (onWindowClosed is not null)
            {
                Closed -= onWindowClosed;
            }
        }

        void QueueSecondaryPreWarm(string reason)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(
                    () => QueueSecondaryPreWarm(reason),
                    DispatcherPriority.Background);
                return;
            }

            if (queued)
            {
                return;
            }

            queued = true;
            CleanupTriggers();
            ApplicateTrace.DiagMs(
                "startup-webview",
                "secondary-shell-prewarm-deferred",
                $"reason={reason} delayMs={SecondaryWebViewPreWarmDelay.TotalMilliseconds:F0}");

            delayTimer = new DispatcherTimer { Interval = SecondaryWebViewPreWarmDelay };
            delayTimer.Tick += OnDelayTick;
            delayTimer.Start();
        }

        void QueueSecondaryPreWarmWhenVisibleWorkComplete(string reason)
        {
            if (visibleHost.View.HasPendingProgressiveAppend)
            {
                ApplicateTrace.DiagMs(
                    "startup-webview",
                    "secondary-shell-prewarm-wait-progressive");
                return;
            }

            QueueSecondaryPreWarm(reason);
        }

        void OnDelayTick(object? sender, EventArgs e)
        {
            if (delayTimer is not null)
            {
                delayTimer.Stop();
                delayTimer.Tick -= OnDelayTick;
                delayTimer = null;
            }

            if (onWindowClosed is not null)
            {
                Closed -= onWindowClosed;
                onWindowClosed = null;
            }

            ApplicateTrace.DiagMs("startup-webview", "secondary-shell-prewarm-start");
            InstallWarmupPanelForHost(secondaryHost, index: 1);
            _ = secondaryHost.PreWarmShellAsync();
        }

        void OnFallbackTick(object? sender, EventArgs e)
            => QueueSecondaryPreWarmWhenVisibleWorkComplete("fallback");

        onPrimaryDocumentRevealReady = (_, _) => QueueSecondaryPreWarmWhenVisibleWorkComplete("visible-document-reveal-ready");
        onPrimaryProgressiveAppendCompleted = (_, _) => QueueSecondaryPreWarm("visible-progressive-append-ready");
        onPrimaryRendererFailed = (_, _) => QueueSecondaryPreWarm("visible-renderer-failed");
        onWindowClosed = (_, _) => CleanupAll();

        visibleHost.View.DocumentRevealReady += onPrimaryDocumentRevealReady;
        visibleHost.View.ProgressiveAppendCompleted += onPrimaryProgressiveAppendCompleted;
        visibleHost.RendererFailed += onPrimaryRendererFailed;
        Closed += onWindowClosed;
        fallbackTimer.Tick += OnFallbackTick;
        fallbackTimer.Start();
    }

    /// <summary>
    /// Install the background tab prefetch: wiring ONLY. Every decision — which
    /// documents, in what order, how many, which are skipped, how many run at
    /// once, and what is measured — belongs to
    /// <see cref="ApplicateBackgroundTabPrefetcher"/>. This method subscribes
    /// the renderer's own state events and hands over a UI-thread snapshot.
    ///
    /// <para><b>No timers.</b> The wiring deliberately does NOT inherit
    /// <see cref="InstallDeferredSecondaryWebViewPreWarm"/>'s
    /// <see cref="SecondaryWebViewPreWarmDelay"/> or its fallback tick. Those
    /// exist to bound a startup pre-warm that must eventually happen; a prefetch
    /// must not. The events alone are complete: if the active document never
    /// settles and never fails, no prefetch happens, and that fail-closed
    /// behaviour is the correct one.</para>
    /// </summary>
    private void InstallBackgroundTabPrefetch(
        IOpenDocumentsService openDocs,
        Func<IReadOnlyList<string>> recentPathsSnapshot)
    {
        var services = App.Services;
        var cache = services?.GetService<ApplicateRenderedBodyCache>();
        var renderer = services?.GetService<IApplicateHtmlMarkdownRenderer>();
        var settings = services?.GetService<ISettingsStore>();
        var visibleHost = services?.GetService<IApplicateSharedWebViewHostProvider>()?.ViewerHost
            ?? services?.GetService<IApplicateSharedWebViewHost>();
        if (cache is null || renderer is null || settings is null || visibleHost is null)
        {
            // Nothing to warm and nothing to warm it with. A prefetch is a pure
            // optimisation, so an incomplete container costs a cache miss the
            // ordinary activation path already handles.
            return;
        }

        var prefetcher = new ApplicateBackgroundTabPrefetcher(
            cache,
            renderer,
            settings,
            services?.GetService<IImageSourceResolver>(),
            new ApplicateOpenTabPrefetchDocumentSource(openDocs));

        // Set when first paint arrives while the visible document is still
        // appending, so ProgressiveAppendCompleted triggers ONLY the pass that
        // was actually deferred — never an append that lands before the visible
        // document has painted at all.
        var deferredForProgressiveAppend = false;

        void TriggerPrefetch(string reason)
        {
            deferredForProgressiveAppend = false;

            // The renderer's state events arrive on the UI thread, which is the
            // only thread on which the live open-documents collection and the
            // MRU list can be read without racing their writers.
            prefetcher.Trigger(
                new ApplicatePrefetchSnapshot(
                    openDocs.OpenDocuments.Select(document => document.FilePath).ToList(),
                    openDocs.ActiveDocument?.FilePath,
                    recentPathsSnapshot()),
                reason);
        }

        void OnVisibleDocumentFirstPaint(object? sender, EventArgs e)
        {
            if (visibleHost.View.HasPendingProgressiveAppend)
            {
                deferredForProgressiveAppend = true;
                ApplicateTrace.DiagMs(
                    "perf-tab-prefetch",
                    "trigger-deferred",
                    "cause=progressive-append-pending");
                return;
            }

            TriggerPrefetch("document-first-paint");
        }

        void OnVisibleProgressiveAppendCompleted(object? sender, EventArgs e)
        {
            if (!deferredForProgressiveAppend)
            {
                return;
            }

            TriggerPrefetch("progressive-append-completed");
        }

        void OnVisibleRendererFailed(object? sender, ApplicateRendererFailureEvent e)
        {
            // Abort rather than proceed: the visible document did not reach a
            // usable state, so spending CPU warming the tabs beside it is the
            // wrong trade. The next successful paint re-arms the pass.
            deferredForProgressiveAppend = false;
            prefetcher.CancelInFlight("renderer-failed");
        }

        void OnActiveDocumentChanged(object? sender, ActiveDocumentChangedEventArgs e)
        {
            // The candidate set this pass was computed from no longer describes
            // the user's position. The new active document's own first paint
            // re-arms with the correct set.
            deferredForProgressiveAppend = false;
            prefetcher.CancelInFlight("active-document-changed");
        }

        void OnOpenDocumentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Remove)
            {
                prefetcher.CancelInFlight("tab-closed");
            }
        }

        void OnWindowClosed(object? sender, EventArgs e)
        {
            visibleHost.View.DocumentFirstPaint -= OnVisibleDocumentFirstPaint;
            visibleHost.View.ProgressiveAppendCompleted -= OnVisibleProgressiveAppendCompleted;
            visibleHost.RendererFailed -= OnVisibleRendererFailed;
            openDocs.ActiveDocumentChanged -= OnActiveDocumentChanged;
            ((INotifyCollectionChanged)openDocs.OpenDocuments).CollectionChanged -= OnOpenDocumentsChanged;
            Closed -= OnWindowClosed;
            prefetcher.Dispose();
        }

        visibleHost.View.DocumentFirstPaint += OnVisibleDocumentFirstPaint;
        visibleHost.View.ProgressiveAppendCompleted += OnVisibleProgressiveAppendCompleted;
        visibleHost.RendererFailed += OnVisibleRendererFailed;
        openDocs.ActiveDocumentChanged += OnActiveDocumentChanged;
        ((INotifyCollectionChanged)openDocs.OpenDocuments).CollectionChanged += OnOpenDocumentsChanged;
        Closed += OnWindowClosed;
    }

    private void InstallSharedWebViewWarmupPanel()
    {
        var provider = App.Services?.GetService<IApplicateSharedWebViewHostProvider>();
        if (provider is not null)
        {
            InstallWarmupPanelForHost(provider.ViewerHost, index: 0);
            return;
        }

        var sharedHost = App.Services?.GetService<IApplicateSharedWebViewHost>();
        if (sharedHost is not null)
        {
            InstallWarmupPanelForHost(sharedHost, index: 0);
        }
    }

    private void InstallWarmupPanelForHost(IApplicateSharedWebViewHost sharedHost, int index)
    {
        var bodyPanel = _mountPoints.BodyPanel;
        if (bodyPanel is null)
        {
            return;
        }

        var warmupPanel = new Panel
        {
            Width = WarmupPanelWidth,
            Height = WarmupPanelHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(
                WarmupPanelMargin.Left - (WarmupPanelWidth + 32) * index,
                WarmupPanelMargin.Top,
                WarmupPanelMargin.Right,
                WarmupPanelMargin.Bottom),
            IsHitTestVisible = false,
            UseLayoutRounding = true
        };

        bodyPanel.Children.Add(warmupPanel);
        sharedHost.SetWarmupParent(warmupPanel);
    }
}
