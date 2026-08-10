using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using MarkMello.Applicate.Desktop.Diagnostics;
using MarkMello.Applicate.Desktop.Views;
using Avalonia.Threading;
using System.Runtime.InteropServices;
using SysMath = System.Math;

namespace MarkMello.Applicate.Desktop.Rendering;

internal sealed class ApplicateModeRevealCoverWindow : IDisposable
{
    private static readonly IBrush FallbackLightBrush = new SolidColorBrush(Color.FromRgb(0xFC, 0xFA, 0xF6));
    private static readonly IBrush FallbackDarkBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x11, 0x0E));
    private static readonly IBrush FallbackLightTextBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x19, 0x15));
    private static readonly IBrush FallbackDarkTextBrush = new SolidColorBrush(Color.FromRgb(0xE7, 0xE4, 0xDF));
    private static readonly IBrush FallbackLightSoftTextBrush = new SolidColorBrush(Color.FromRgb(0x5A, 0x54, 0x4F));
    private static readonly IBrush FallbackDarkSoftTextBrush = new SolidColorBrush(Color.FromRgb(0xA2, 0x9E, 0x98));
    private static readonly IBrush FallbackLightAccentBrush = new SolidColorBrush(Color.FromRgb(0xBD, 0x59, 0x2F));
    private static readonly IBrush FallbackDarkAccentBrush = new SolidColorBrush(Color.FromRgb(0xE3, 0x8A, 0x67));
    private static readonly Uri StartupLogoUri = new("avares://MarkMello.Presentation/Assets/Images/logo.png");
    // Startup-splash CONTENT fade-in only. The cover background stays opaque from the
    // first frame (Show sets Opacity=1.0), so the splash appears smoothly without any
    // white bleed; the document reveal (Hide) is unchanged — still an instant cut on
    // heavy docs, keeping the stale WebView backing hidden (ce455d2).
    private static readonly TimeSpan StartupSplashContentFadeIn = TimeSpan.FromMilliseconds(280);

    private Window? _window;
    private Border? _shield;
    private Window? _owner;
    private Control? _host;
    private PixelSize _pixelSize;
    private DispatcherTimer? _hideTimer;
    private long _hideGeneration;

    /// <summary>
    /// The cover window itself, carrying one added invariant:
    /// <b>a window may not be destroyed while its own <c>Show</c> is executing.</b>
    /// </summary>
    /// <remarks>
    /// Avalonia's <c>ShowCore</c> publishes the window to the framework (raising
    /// <c>WindowOpenedEvent</c>) and then spends some fifty further lines dereferencing that
    /// same window's platform state. One of those lines — <c>SetEffectiveIcon</c>, one line
    /// before <c>SetExpectedScaling</c> — reaches Win32 through
    /// <c>TaskBarList.SetOverlayIcon</c>, and that COM call pumps. A close already pending on
    /// the SHELL is therefore delivered from inside our own <c>Show</c>: the shell tears down
    /// synchronously, its <c>Closed</c> handler reaches
    /// <see cref="ApplicateModeRevealCoverWindow.Hide"/>, and this cover is destroyed —
    /// <c>TopLevel.HandleClosed</c> nulls its platform impl. Execution then returns into
    /// <c>ShowCore</c>, which dereferences that impl on the very next line:
    /// "Windowing backend wasn't properly initialized." Measured 12/12 by the
    /// close-at-first-compositor-frame harness, on both the previous fix and its successor;
    /// the icon pump is unconditional on a first <c>Show</c>, so only whether a close is
    /// pending varies — which is why the failure is a certainty rather than a flake.
    ///
    /// <para>The barrier lives here, on the object whose invariant is violated, rather than on
    /// any one caller: <c>OnClosing</c> is the single chokepoint every MANAGED destroyer
    /// passes (both <c>Window.CloseCore</c> and <c>Window.HandleClosing</c> route through
    /// <c>ShouldCancelClose</c>), so the application's own <c>Hide</c>, a platform close on
    /// the cover, and the desktop lifetime's shutdown sweep are all covered by one rule.</para>
    ///
    /// <para>The destruction is refused, never dropped: it is recorded in
    /// <see cref="DeferredCloseReason"/> and carried out by
    /// <see cref="ApplicateModeRevealCoverWindow.Show"/>'s <c>finally</c> the instant the
    /// interval closes. The deferral therefore lasts exactly the remainder of one synchronous
    /// call — no timer, no delay, no scheduled work, nothing time-based.</para>
    /// </remarks>
    private sealed class CoverWindow : Window
    {
        /// <summary>
        /// True from construction until <see cref="ApplicateModeRevealCoverWindow.Show"/>'s
        /// <c>finally</c> — the whole interval during which this window's platform state is
        /// being read by framework code that cannot survive its destruction. It opens at
        /// construction rather than at <c>Show(owner)</c> because a teardown arriving between
        /// the two would destroy the window and turn the crash into
        /// "Cannot re-show a closed window": a substituted failure, not a fix.
        /// </summary>
        internal bool IsShowing { get; set; }

        /// <summary>
        /// The reason carried by the first close vetoed during the interval, or null if none
        /// was. Non-null is both <c>Show</c>'s abort signal and the drain's trigger.
        /// </summary>
        internal WindowCloseReason? DeferredCloseReason { get; private set; }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (IsShowing)
            {
                DeferredCloseReason ??= e.CloseReason;
                e.Cancel = true;
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-cover-close-deferred",
                    $"reason={e.CloseReason} programmatic={e.IsProgrammatic}");

                // Deliberately does NOT call base: the Closing event must not observe a close
                // this window is refusing, and no subscriber may clear the veto.
                return;
            }

            base.OnClosing(e);
        }
    }

    public bool Show(Control host, ThemeVariant? themeVariant = null)
        => Show(host, themeVariant, content: null, contentKind: "shield");

    public bool ShowStartupSplash(Control host, string? documentName = null, ThemeVariant? themeVariant = null)
        => Show(
            host,
            themeVariant,
            CreateStartupSplashContent(host, themeVariant, documentName),
            contentKind: "startup-splash");

    private bool Show(Control host, ThemeVariant? themeVariant, Control? content, string contentKind)
    {
        ArgumentNullException.ThrowIfNull(host);

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var owner = TopLevel.GetTopLevel(host) as Window;
        if (owner is null)
        {
            return false;
        }

        // The owner preconditions Avalonia publishes and enforces for itself, in
        // Window.ShowCore -> EnsureParentStateBeforeShow, checked here before anything is
        // constructed. The startup cover is raised from a dispatcher-posted operation whose
        // only guard is the compositor's `_released` flag, and StartupRevealSession.Dispose
        // sets `_disposed` WITHOUT setting `_released` — so a queued raise can legitimately
        // run after the shell is gone and ask Avalonia to parent a window to a corpse.
        // Avalonia answers that with "Cannot show a window with a closed owner." Refusing to
        // raise a cover over a dead shell is the correct behaviour, not a suppressed symptom;
        // the third documented precondition (owner == this) cannot hold, since owner is the
        // shell.
        //
        // Note for future edits: do NOT spell the raise call literally in a comment above the
        // real call site. A source-text guard anchors on the FIRST occurrence of that spelling
        // to prove the owner handlers are subscribed only after the raise returns, and a
        // mention in a comment moves the anchor and voids the guard while it still passes.
        if (owner.PlatformImpl is null || !owner.IsVisible)
        {
            ApplicateTrace.DiagMs("pane-seq", "bridge-cover-window-show-skipped", "reason=owner-closed");
            return false;
        }

        var bounds = host.Bounds;
        if (bounds.Width <= 1 || bounds.Height <= 1)
        {
            return false;
        }

        Hide();

        var topLeft = host.PointToScreen(new Point(0, 0));
        var size = new Size(bounds.Width, bounds.Height);
        var pixelSize = ResolveHostPixelSize(host, size);
        var background = ResolveShieldBrush(host, themeVariant);
        _owner = owner;
        _host = host;
        _pixelSize = pixelSize;
        _shield = new Border
        {
            Background = background,
            Child = content,
            ClipToBounds = true,
            Focusable = false,
            Height = size.Height,
            IsHitTestVisible = false,
            Width = size.Width
        };
        // Work through a local for the rest of the method. `Hide()` nulls the field, and
        // there is a synchronous route into it from inside this call — the shell's Closed
        // event reaches Dispose() and so Hide() — which would otherwise NRE below.
        var window = new CoverWindow
        {
            Background = background,
            CanResize = false,
            Content = _shield,
            Focusable = false,
            Height = size.Height,
            Position = topLeft,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            Opacity = 1.0,
            Width = size.Width,
            WindowDecorations = WindowDecorations.None,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        // The hazard interval opens HERE, at construction — not at Show(owner). See
        // CoverWindow.IsShowing: a teardown landing in the gap between the two would
        // destroy the window and substitute a different exception for the one being fixed.
        window.IsShowing = true;
        _window = window;

        try
        {
            window.Show(owner);

            // The veto fired while Avalonia's ShowCore was still on the stack, so this
            // window is doomed and the finally below destroys it. Stamp no geometry, run no
            // layout pass, subscribe to nothing — and above all do not emit
            // bridge-cover-window-shown, which is every validation harness's "a cover is
            // up" oracle. `false` is what this method already returned on this path before
            // the veto existed (via the torn-down check further down, because the re-entrant
            // Hide() had nulled _owner); it is now decided one step earlier and for a
            // reason the trace states.
            if (window.DeferredCloseReason is not null)
            {
                ApplicateTrace.DiagMs(
                    "pane-seq",
                    "bridge-cover-window-show-aborted",
                    "reason=close-deferred-during-show");
                return false;
            }

            window.Position = topLeft;
            window.Topmost = true;
            if (TryGetPlatformHandle(window, out var handle))
            {
                NativeMethods.SetWindowPos(
                    handle,
                    NativeMethods.HwndTopmost,
                    topLeft.X,
                    topLeft.Y,
                    pixelSize.Width,
                    pixelSize.Height,
                    NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
            }

            // Force a synchronous layout pass so the solid cover content is measured
            // and arranged before Show() returns. Callers that raise the cover
            // immediately BEFORE a synchronous teardown (the document-switch
            // cover-first path) rely on the cover being painted first; without this
            // the cover Window can present one frame of unsized/unpainted content,
            // leaking a sliver of the teardown the cover exists to hide. Mirrors the
            // mode-toggle bridge's post-Show UpdateLayout.
            window.UpdateLayout();

            ApplicateTrace.DiagMs(
                "pane-seq",
                "bridge-cover-window-shown",
                $"screen={topLeft.X},{topLeft.Y} size={size.Width:F0}x{size.Height:F0} px={pixelSize.Width}x{pixelSize.Height} brush={DescribeBrush(background)} content={contentKind}");

            // Subscribe only now, with Show fully returned and every mutation of the
            // window done. BOTH handlers mutate this window and OnOwnerSizeChanged
            // CLOSES it, so subscribing before Show opens a re-entrancy window: an owner
            // resize arriving mid-Show destroys the window Avalonia is still initialising,
            // and Avalonia then dereferences its now-null platform impl in
            // SetExpectedScaling — "Windowing backend wasn't properly initialized."
            // A maximize is delivered as a SENT message, so it lands at any USER32 wait
            // point inside Show, not only at a message-pump boundary.
            // Runtime evidence: across 46/46 crash logs the owner's handler had fired
            // (repositioned=1, owner-resized-hidden=1) while "bridge-cover-window-shown"
            // above — which only runs once Show returns — appeared 0 times.
            // The same re-entrancy the local above guards against can also tear the cover
            // down outright: the shell's Closed event reaches Dispose() and so Hide()
            // synchronously, which nulls _owner along with _window. Subscribing then
            // would dereference null, and even if it did not it would leak handlers Hide()
            // has already unsubscribed. The veto above now catches that case one step
            // earlier, but this stays as the belt-and-braces for any future path that
            // tears the instance down WITHOUT closing the window, and it keeps emitting
            // its own mark rather than returning false silently — bridge-cover-window-shown
            // above is the validation harness's oracle, and a silent abort would leave it
            // saying the cover is up when it is not.
            if (_owner is null || _window is null)
            {
                ApplicateTrace.DiagMs("pane-seq", "bridge-cover-window-show-aborted", "reason=torn-down-during-show");
                return false;
            }

            _owner.PositionChanged += OnOwnerPositionChanged;
            _owner.SizeChanged += OnOwnerSizeChanged;

            // A resize that arrived while Show was on the stack was observed by nobody,
            // and the geometry stamped above is the pre-Show one. Re-read the host once,
            // now that the handlers are live so nothing can be missed between the two.
            ResyncGeometryIfStale(topLeft, pixelSize);
            return true;
        }
        finally
        {
            // The interval closes the moment control leaves the body, by any route: the
            // success return, either abort return, or an exception out of Show,
            // SetWindowPos or UpdateLayout. That much is unconditional — clearing
            // IsShowing is what re-arms ordinary destruction.
            //
            // The DRAIN below is narrower on purpose, and the difference matters: it runs
            // only when a close was actually vetoed. An exception with no deferral pending
            // therefore leaves the window alive — exactly as it did before this change, so
            // nothing regressed, but this is not an exception-safety net and must not be
            // read as one.
            //
            // When a close WAS vetoed, draining it is not optional. A cover left alive is a
            // permanent opaque rectangle over the document, and it also keeps the process
            // up: the desktop lifetime's close-driven auto-shutdown only fires at
            // _windows.Count == 0, so a surviving cover means it never fires at all.
            window.IsShowing = false;
            if (window.DeferredCloseReason is { } deferred)
            {
                if (ReferenceEquals(_window, window))
                {
                    // Nothing tore this instance down, so its fields still describe THIS
                    // window and Hide() is the only correct teardown: it unsubscribes both
                    // owner handlers, clears _owner, _host, _shield and _pixelSize, and
                    // cancels any animated hide. Its Close() is no longer vetoed, because
                    // IsShowing went false one line above. Nulling _window by hand instead
                    // would leak both owner subscriptions and the host reference.
                    Hide();
                }
                else
                {
                    // Either Hide() already ran re-entrantly during Show — the measured
                    // path, which left _window null — or a later session replaced _window.
                    // Either way this instance's fields belong to somebody else: destroy
                    // only our own local and touch nothing that is no longer ours.
                    window.Content = null;
                    window.Close();
                }

                ApplicateTrace.DiagMs("pane-seq", "bridge-cover-close-drained", $"reason={deferred}");

                // A deferred application- or OS-shutdown close was answered "cancel" by the
                // veto, and the desktop lifetime reads a surviving window as "shutdown
                // refused". Re-issue it so nothing is swallowed.
                //
                // REACHABLE, and this arm is load-bearing rather than defensive. A review
                // pass called it dead on the grounds that the lifetime's shutdown sweep
                // cannot run while this cover is registered. That is true of exactly ONE
                // route — the auto-trigger in HandleWindowClosed, which fires only at
                // _windows.Count == 0. It is NOT true of a Windows session end. There,
                // WM_QUERYENDSESSION is handled synchronously inside the window procedure
                // (Win32Platform.cs:152-160) and goes straight to DoShutdown, which never
                // consults the window count. Its sweep selects on `item.Owner == null`, and
                // at the pump point that opens this whole interval — SetEffectiveIcon at
                // Window.cs:1051 — the cover is already registered (:1040) but does not
                // receive its owner until :1071, twenty lines later. So the sweep selects
                // the cover directly, carrying OSShutdown.
                //
                // On that route `force` is false, so `ignoreCancel` is false and the veto is
                // HONOURED: DoShutdown returns false, the application answers Windows "no",
                // and it keeps running with an invisible cover over the document. This arm
                // is what turns that into a correct exit. Deleting it would introduce a bug.
                //
                // Not covered by the harness, and cannot be: it closes the window
                // programmatically, so it can only ever produce WindowClosing. The absence
                // of a shutdown reason across 60 measured runs is a property of the
                // instrument, not of the system. `ASSUMPTION (UNVERIFIED)`: that this arm
                // behaves correctly when it does fire — settled only by a real session end,
                // or by a test if Avalonia's headless platform registers
                // IPlatformLifetimeEventsImpl, which is itself unchecked.
                if (deferred is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
                {
                    (Avalonia.Application.Current?.ApplicationLifetime
                        as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
                }
            }
        }
    }

    public void Hide()
    {
        CancelAnimatedHide();
        if (_owner is not null)
        {
            _owner.PositionChanged -= OnOwnerPositionChanged;
            _owner.SizeChanged -= OnOwnerSizeChanged;
            _owner = null;
        }
        _host = null;

        if (_window is null)
        {
            return;
        }

        _window.Content = null;
        _window.Close();
        _window = null;
        _shield = null;
        _pixelSize = default;
    }

    public void Hide(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || _window is null)
        {
            Hide();
            return;
        }

        CancelAnimatedHide();
        var generation = ++_hideGeneration;
        var window = _window;
        window.Transitions =
        [
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = ApplicateMotion.Easing
            }
        ];
        window.Opacity = 0.0;

        DispatcherTimer? timer = null;
        EventHandler? tick = null;
        tick = (_, _) =>
        {
            if (timer is not null)
            {
                timer.Stop();
                timer.Tick -= tick;
            }
            if (ReferenceEquals(_hideTimer, timer))
            {
                _hideTimer = null;
            }
            if (generation == _hideGeneration)
            {
                Hide();
            }
        };

        timer = new DispatcherTimer
        {
            Interval = duration + TimeSpan.FromMilliseconds(40)
        };
        timer.Tick += tick;
        _hideTimer = timer;
        timer.Start();

        ApplicateTrace.DiagMs(
            "pane-seq",
            "bridge-cover-window-hide-animated",
            $"durationMs={duration.TotalMilliseconds:F0}");
    }

    public bool UpdateBrush(Control host, ThemeVariant? themeVariant = null)
    {
        if (_window is null || _shield is null)
        {
            return false;
        }

        var background = ResolveShieldBrush(host, themeVariant);
        _window.Background = background;
        _shield.Background = background;
        ApplicateTrace.DiagMs("pane-seq", "bridge-cover-window-brush-updated", $"brush={DescribeBrush(background)}");
        return true;
    }

    public void Dispose()
        => Hide();

    private void OnOwnerPositionChanged(object? sender, PixelPointEventArgs e)
        => RepositionToHost();

    private void OnOwnerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplicateTrace.DiagMs("pane-seq", "bridge-cover-owner-resized-hidden");
        Hide();
    }

    private void RepositionToHost()
    {
        if (_window is null || _host is null)
        {
            return;
        }

        var topLeft = _host.PointToScreen(new Point(0, 0));
        _pixelSize = ResolveHostPixelSize(_host, _host.Bounds.Size);
        _window.Position = topLeft;
        if (TryGetPlatformHandle(_window, out var handle))
        {
            NativeMethods.SetWindowPos(
                handle,
                NativeMethods.HwndTopmost,
                topLeft.X,
                topLeft.Y,
                _pixelSize.Width,
                _pixelSize.Height,
                NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
        }

        ApplicateTrace.DiagMs(
            "pane-seq",
            "bridge-cover-window-repositioned",
            $"screen={topLeft.X},{topLeft.Y} px={_pixelSize.Width}x{_pixelSize.Height}");
    }

    /// <summary>
    /// Repairs geometry for a host resize that landed while <c>Show</c> was still on the
    /// stack, where no handler was subscribed to see it. Compares against the values
    /// <c>Show</c> actually stamped rather than against the window's own position, which
    /// the platform may have adjusted. Emits its own mark only when it does something, so
    /// its presence is a direct signal that a resize was missed rather than background noise.
    /// </summary>
    private void ResyncGeometryIfStale(PixelPoint shownTopLeft, PixelSize shownPixelSize)
    {
        if (_window is null || _host is null)
        {
            return;
        }

        var topLeft = _host.PointToScreen(new Point(0, 0));
        var pixelSize = ResolveHostPixelSize(_host, _host.Bounds.Size);
        if (topLeft == shownTopLeft && pixelSize == shownPixelSize)
        {
            return;
        }

        ApplicateTrace.DiagMs(
            "pane-seq",
            "bridge-cover-geometry-resynced",
            $"fromScreen={shownTopLeft.X},{shownTopLeft.Y} fromPx={shownPixelSize.Width}x{shownPixelSize.Height} "
            + $"toScreen={topLeft.X},{topLeft.Y} toPx={pixelSize.Width}x{pixelSize.Height}");
        RepositionToHost();
    }

    private static PixelSize ResolveHostPixelSize(Control host, Size size)
    {
        // Window APIs take physical pixels; siblingPanel bounds are DIPs, so
        // derive cover geometry from the owning host, never from captured content.
        var scaling = TopLevel.GetTopLevel(host)?.RenderScaling ?? 1.0;
        return new PixelSize(
            SysMath.Max(1, (int)SysMath.Round(size.Width * scaling, MidpointRounding.AwayFromZero)),
            SysMath.Max(1, (int)SysMath.Round(size.Height * scaling, MidpointRounding.AwayFromZero)));
    }

    private static IBrush ResolveShieldBrush(Control host, ThemeVariant? themeVariant = null)
        => ResolveThemeBrush(
            host,
            "MmBackgroundBrush",
            themeVariant,
            IsDarkVariant(themeVariant ?? host.ActualThemeVariant ?? Avalonia.Application.Current?.ActualThemeVariant)
                ? FallbackDarkBrush
                : FallbackLightBrush);

    private static IBrush ResolveTextBrush(Control host, ThemeVariant? themeVariant = null)
        => ResolveThemeBrush(
            host,
            "MmTextBrush",
            themeVariant,
            IsDarkVariant(themeVariant ?? host.ActualThemeVariant ?? Avalonia.Application.Current?.ActualThemeVariant)
                ? FallbackDarkTextBrush
                : FallbackLightTextBrush);

    private static IBrush ResolveSoftTextBrush(Control host, ThemeVariant? themeVariant = null)
        => ResolveThemeBrush(
            host,
            "MmTextSoftBrush",
            themeVariant,
            IsDarkVariant(themeVariant ?? host.ActualThemeVariant ?? Avalonia.Application.Current?.ActualThemeVariant)
                ? FallbackDarkSoftTextBrush
                : FallbackLightSoftTextBrush);

    private static IBrush ResolveAccentBrush(Control host, ThemeVariant? themeVariant = null)
        => ResolveThemeBrush(
            host,
            "MmAccentBrush",
            themeVariant,
            IsDarkVariant(themeVariant ?? host.ActualThemeVariant ?? Avalonia.Application.Current?.ActualThemeVariant)
                ? FallbackDarkAccentBrush
                : FallbackLightAccentBrush);

    private static IBrush ResolveThemeBrush(
        Control host,
        string resourceKey,
        ThemeVariant? themeVariant,
        IBrush fallback)
    {
        var resolvedHostVariant = themeVariant ?? host.ActualThemeVariant;
        if (host.TryFindResource(resourceKey, resolvedHostVariant, out var resource)
            && resource is IBrush brush)
        {
            return brush;
        }

        var app = Avalonia.Application.Current;
        var resolvedAppVariant = themeVariant ?? app?.ActualThemeVariant;
        if (app?.TryGetResource(resourceKey, resolvedAppVariant, out var appResource) == true
            && appResource is IBrush appBrush)
        {
            return appBrush;
        }

        return fallback;
    }

    private static FontFamily ResolveFontFamily(Control host, string resourceKey, string fallback)
    {
        if (host.TryFindResource(resourceKey, host.ActualThemeVariant, out var resource)
            && resource is FontFamily family)
        {
            return family;
        }

        var app = Avalonia.Application.Current;
        if (app?.TryGetResource(resourceKey, app.ActualThemeVariant, out var appResource) == true
            && appResource is FontFamily appFamily)
        {
            return appFamily;
        }

        return new FontFamily(fallback);
    }

    private static bool IsDarkVariant(ThemeVariant? variant)
        => variant == ThemeVariant.Dark;

    private static Control CreateStartupSplashContent(
        Control host,
        ThemeVariant? themeVariant,
        string? documentName)
    {
        var textBrush = ResolveTextBrush(host, themeVariant);
        var softTextBrush = ResolveSoftTextBrush(host, themeVariant);
        var accentBrush = ResolveAccentBrush(host, themeVariant);
        var titleFont = ResolveFontFamily(host, "MmDocumentSerifFontFamily", "Georgia, Cambria, serif");
        var bodyFont = ResolveFontFamily(host, "MmDocumentSansFontFamily", "Segoe UI, system-ui, sans-serif");
        var status = string.IsNullOrWhiteSpace(documentName)
            ? MarkMello.Applicate.Desktop.Localization.ApplicateLocalizedText.Resolve(
                "SplashPreparingDocument",
                "Preparing document...")
            : MarkMello.Applicate.Desktop.Localization.ApplicateLocalizedText.Format(
                "SplashPreparingNamedDocument",
                "Preparing {0}...",
                documentName);

        var wordmark = new TextBlock
        {
            FontFamily = titleFont,
            FontSize = 44,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        wordmark.Inlines!.Add(new Run
        {
            Text = "Mark",
            Foreground = textBrush,
        });
        wordmark.Inlines.Add(new Run
        {
            Text = "Mello",
            Foreground = accentBrush,
        });

        var content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(32),
            MaxWidth = 520,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (TryCreateStartupLogo() is { } logo)
        {
            content.Children.Add(logo);
        }

        content.Children.Add(wordmark);
        content.Children.Add(new TextBlock
        {
            FontFamily = bodyFont,
            FontSize = 13,
            Foreground = softTextBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 0),
            MaxWidth = 420,
            Text = status,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });

        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.0,
            Children =
            {
                content,
            },
        };
        // Fade the splash content in over the already-opaque cover background. The
        // change fires once the cover window is on screen (AttachedToVisualTree), so
        // it animates 0 -> 1; the opaque background means no white bleed during the
        // fade. Reveal (Hide) is untouched: instant cut on heavy docs as before.
        root.Transitions =
        [
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = StartupSplashContentFadeIn,
                Easing = ApplicateMotion.Easing,
            },
        ];
        root.AttachedToVisualTree += (_, _) =>
            Dispatcher.UIThread.Post(() => root.Opacity = 1.0, DispatcherPriority.Render);
        return root;
    }

    private static Image? TryCreateStartupLogo()
    {
        try
        {
            using var stream = AssetLoader.Open(StartupLogoUri);
            return new Image
            {
                Height = 160,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, -15),
                Source = new Bitmap(stream),
                Width = 160,
            };
        }
        catch (Exception ex)
        {
            ApplicateTrace.DiagMs(
                "pane-seq",
                "startup-splash-logo-load-failed",
                $"ex={ex.GetType().Name}");
            return null;
        }
    }

    private static string DescribeBrush(IBrush brush)
        => brush is ISolidColorBrush solid
            ? $"#{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}"
            : brush.GetType().Name;

    private void CancelAnimatedHide()
    {
        _hideGeneration++;
        if (_hideTimer is null)
        {
            return;
        }

        _hideTimer.Stop();
        _hideTimer = null;
    }

    private static bool TryGetPlatformHandle(Window window, out IntPtr handle)
    {
        handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        return handle != IntPtr.Zero;
    }

    private static class NativeMethods
    {
        public static readonly IntPtr HwndTopmost = new(-1);
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpShowWindow = 0x0040;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);
    }
}
