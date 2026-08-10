using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MarkMello.Applicate.Desktop;
using MarkMello.Applicate.Desktop.Rendering;
using MarkMello.Applicate.Desktop.Views;
using MarkMello.Applicate.Tests.Fakes;
using MarkMello.Domain;
using MarkMello.Presentation.Services;
using MarkMello.Presentation.ViewModels;
using Xunit;

namespace MarkMello.Applicate.Tests;

public sealed class ApplicateSiblingMountTests
{
    private static readonly string BridgeSourcePath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src",
        "MarkMello.Applicate.Desktop",
        "ApplicateSiblingMountBridge.cs");
    private static readonly string AirspaceCompositorSourcePath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src",
        "MarkMello.Applicate.Desktop",
        "Rendering",
        "ApplicateAirspaceCompositor.cs");
    private static readonly string CoverWindowSourcePath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src",
        "MarkMello.Applicate.Desktop",
        "Rendering",
        "ApplicateModeRevealCoverWindow.cs");
    private static readonly string RendererCssSourcePath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src",
        "MarkMello.Applicate.Desktop",
        "RendererWeb",
        "assets",
        "renderer.css");
    private static readonly string SrcRootPath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src");
    private static readonly string MainWindowSourcePath = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "src",
        "MarkMello.Presentation",
        "Views",
        "MainWindow.axaml.cs");

    private static ApplicateSiblingMountBridge MakeBridge(
        FakeMainWindowVm vm,
        ContentControl viewer,
        Panel edit,
        Control editContent,
        IApplicateHostRevealIntents? hostRevealIntents = null) =>
        new(vm, viewer, edit, editContent,
            () => vm.IsViewer, () => vm.IsEditMode,
            () => vm.EditorSession, () => vm.Document,
            () => vm.ReadingPreferences,
            viewerContent: vm,
            modeRevealSessionFactory: hostRevealIntents is null
                ? null
                : adapter => CreateModeRevealSession(hostRevealIntents, adapter, vm));

    private static IApplicateModeRevealSession CreateModeRevealSession(
        IApplicateHostRevealIntents hostRevealIntents,
        IApplicateModeTransitionSlotAdapter adapter,
        FakeMainWindowVm vm)
    {
        var compositor = new ApplicateAirspaceCompositor(
            new Panel(),
            new FakeDocumentRevealState(),
            static () => new NoCoverPresenter(),
            new NoopPaintGate());
        return compositor.RegisterModeSession(
            hostRevealIntents,
            adapter,
            () => vm.ReadingPreferences);
    }

    [Fact]
    public async Task OpeningDocumentInReaderModeShowsViewerSlot()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm();
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            vm.Document = new object();
            vm.IsViewer = true;

            Assert.True(viewerSlot.IsVisible);
            Assert.True(viewerSlot.IsEnabled);
            Assert.True(viewerSlot.IsHitTestVisible);
            Assert.True(viewerSlot.IsTabStop);
            Assert.False(editSlot.IsVisible);
            Assert.False(editSlot.IsHitTestVisible);
            Assert.Null(editContent.DataContext);
        }, CancellationToken.None);
    }

    [Fact]
    public void BridgeOwnsModeSwitchFadeMechanismForEverySurface()
    {
        var source = File.ReadAllText(BridgeSourcePath);

        Assert.Contains("InstallModeSwitchFade(_viewerSlot, preferences);", source, StringComparison.Ordinal);
        Assert.Contains("InstallModeSwitchFade(_editSlot, preferences);", source, StringComparison.Ordinal);
        Assert.Contains("InstallModeSwitchFade(_editContent, preferences);", source, StringComparison.Ordinal);
        Assert.Contains("new DoubleTransition", source, StringComparison.Ordinal);
        Assert.Contains("ApplicateMotion.ModeSwitchDuration", source, StringComparison.Ordinal);
        Assert.Contains("ApplicateMotion.Easing", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeModeRevealCoverUsesOpaqueThemeShieldWithoutSnapshot()
    {
        var bridge = File.ReadAllText(BridgeSourcePath);
        var cover = File.ReadAllText(CoverWindowSourcePath);

        Assert.DoesNotContain("ApplicateModeTransitionCapture", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("TryCapture", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("bridge-cover-capture", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplicateModeTransitionCapture", cover, StringComparison.Ordinal);
        Assert.DoesNotContain("TryCapture", cover, StringComparison.Ordinal);
        Assert.DoesNotContain("Stretch.Uniform", cover, StringComparison.Ordinal);
        Assert.Contains("new Border", cover, StringComparison.Ordinal);
        Assert.Contains("MmBackgroundBrush", cover, StringComparison.Ordinal);
        Assert.Contains("ResolveHostPixelSize", cover, StringComparison.Ordinal);
        Assert.Contains("NativeMethods.SetWindowPos", cover, StringComparison.Ordinal);
        Assert.Contains("bridge-cover-window-shown", cover, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupCoverCanShowSplashWithoutChangingTransitionShieldPath()
    {
        var bridge = File.ReadAllText(BridgeSourcePath);
        var compositor = File.ReadAllText(AirspaceCompositorSourcePath);
        var cover = File.ReadAllText(CoverWindowSourcePath);

        Assert.Contains("public bool Show(Control host, ThemeVariant? themeVariant = null)", cover, StringComparison.Ordinal);
        Assert.Contains("public bool ShowStartupSplash(Control host, string? documentName = null, ThemeVariant? themeVariant = null)", cover, StringComparison.Ordinal);
        Assert.Contains("CreateStartupSplashContent", cover, StringComparison.Ordinal);
        Assert.Contains("StartupLogoUri", cover, StringComparison.Ordinal);
        Assert.Contains("logo.png", cover, StringComparison.Ordinal);
        Assert.Contains("new Image", cover, StringComparison.Ordinal);
        Assert.Contains("new Bitmap(stream)", cover, StringComparison.Ordinal);
        Assert.Contains("Text = \"Mark\"", cover, StringComparison.Ordinal);
        Assert.Contains("Text = \"Mello\"", cover, StringComparison.Ordinal);
        Assert.Contains("Foreground = accentBrush", cover, StringComparison.Ordinal);
        Assert.Contains("\"Preparing document...\"", cover, StringComparison.Ordinal);
        Assert.Contains("\"startup-splash\"", cover, StringComparison.Ordinal);
        Assert.Contains("ShowStartupSplash", compositor, StringComparison.Ordinal);
        Assert.DoesNotContain("TryPrimeModeRevealCover", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowStartupSplash", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeModeRevealCoverSupportsAnimatedRelease()
    {
        var bridge = File.ReadAllText(BridgeSourcePath);
        var compositor = File.ReadAllText(AirspaceCompositorSourcePath);
        var cover = File.ReadAllText(CoverWindowSourcePath);

        Assert.Contains("public void Hide(TimeSpan duration)", cover, StringComparison.Ordinal);
        Assert.Contains("new DoubleTransition", cover, StringComparison.Ordinal);
        Assert.Contains("Visual.OpacityProperty", cover, StringComparison.Ordinal);
        Assert.Contains("new DispatcherTimer", cover, StringComparison.Ordinal);
        Assert.Contains("HideModeRevealCoverAnimated()", compositor, StringComparison.Ordinal);
        Assert.Contains("ApplicateMotion.ModeSwitchDuration(_getReadingPreferences())", compositor, StringComparison.Ordinal);
        Assert.DoesNotContain("HideModeRevealCoverAnimated()", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeModeRevealCoverFallbackPaletteMatchesRendererDocumentBackground()
    {
        var cover = File.ReadAllText(CoverWindowSourcePath);
        var rendererCss = File.ReadAllText(RendererCssSourcePath);

        Assert.Contains("Color.FromRgb(0xFC, 0xFA, 0xF6)", cover, StringComparison.Ordinal);
        Assert.Contains("Color.FromRgb(0x14, 0x11, 0x0E)", cover, StringComparison.Ordinal);
        Assert.Contains("--mm-document-background: #fcfaf6;", rendererCss, StringComparison.Ordinal);
        Assert.Contains("--mm-document-background: #14110e;", rendererCss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BridgeInstallsOpacityTransitionsOnBothModeSlotsAndEditContent()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm();
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            AssertOpacityTransition(viewerSlot);
            AssertOpacityTransition(editSlot);
            AssertOpacityTransition(editContent);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ModeSwitchAppliesFadeStateInBothDirections()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.False(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;

            Assert.False(viewerSlot.IsVisible);
            Assert.Equal(0.0, viewerSlot.Opacity);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(1.0, editSlot.Opacity);
            Assert.True(editSlot.IsHitTestVisible);

            vm.IsEditMode = false;

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.False(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.False(editSlot.IsHitTestVisible);
        }, CancellationToken.None);
    }

    [Fact]
    public void ModeSwitchCoverUsesSeparateWindowForNativeWebViewAirspace()
    {
        var bridge = File.ReadAllText(BridgeSourcePath);
        var compositor = File.ReadAllText(AirspaceCompositorSourcePath);
        var coverWindow = File.ReadAllText(CoverWindowSourcePath);

        Assert.DoesNotContain("ApplicateModeRevealCoverWindow", bridge, StringComparison.Ordinal);
        Assert.Contains("ApplicateModeRevealCoverWindow", compositor, StringComparison.Ordinal);
        Assert.Contains("ModeRevealSession", compositor, StringComparison.Ordinal);
        Assert.DoesNotContain("_modeRevealCoverPopup", bridge, StringComparison.Ordinal);
        // The cover is still its own top-level Window; it is now a Window SUBCLASS, because
        // the subclass is where the "may not be destroyed mid-Show" veto lives. Assert both
        // halves so the invariant this test guards — separate top-level window, not an
        // in-tree overlay — stays explicit after the type changed.
        Assert.Contains("class CoverWindow : Window", coverWindow, StringComparison.Ordinal);
        Assert.Contains("new CoverWindow", coverWindow, StringComparison.Ordinal);
        Assert.Contains("ShowInTaskbar = false", coverWindow, StringComparison.Ordinal);
        Assert.Contains("ShowActivated = false", coverWindow, StringComparison.Ordinal);
        Assert.Contains("WindowDecorations = WindowDecorations.None", coverWindow, StringComparison.Ordinal);
        Assert.Contains("Topmost = true", coverWindow, StringComparison.Ordinal);
        Assert.Contains(".Show(owner)", coverWindow, StringComparison.Ordinal);
        Assert.Contains("_owner.PositionChanged += OnOwnerPositionChanged", coverWindow, StringComparison.Ordinal);
        Assert.Contains("bridge-cover-window-repositioned", coverWindow, StringComparison.Ordinal);
        Assert.Contains("bridge-cover-cancelled", compositor, StringComparison.Ordinal);
        Assert.DoesNotContain("bridge-cover-cancelled", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverCloseVetoIsNotBypassableByTheDesktopLifetimeShutdownSweep()
    {
        // ApplicateModeRevealCoverWindow.CoverWindow refuses a close while its own Show is
        // executing, and Avalonia honours that refusal at exactly one chokepoint:
        // ShouldCancelClose. There is one bypass — CloseCore's `ignoreCancel`, which the
        // desktop lifetime's shutdown sweep sets when it is forced, or when ShutdownMode is
        // OnMainWindowClose. Two repository facts keep that bypass out of reach today, and
        // BOTH are one edit away from silently expiring, taking the fix with them:
        //
        //   1. ShutdownMode is never assigned, so it stays the enum default
        //      OnLastWindowClose. The sweep is then reached only through TryShutdown, which
        //      requires an EMPTY window list — and the cover is in that list for the whole
        //      hazard interval, because Avalonia registers it before the interval opens.
        //   2. The only forced Shutdown() route is ShutdownClassicDesktopLifetime, and both
        //      of its call sites are startup-smoke-test-gated.
        //
        // Assert both as source text. A future edit that assigns ShutdownMode, or that calls
        // ShutdownClassicDesktopLifetime from an ungated path, must re-read the veto's
        // reachability argument rather than discover the crash in the field.
        // Resolve first: the shared path helpers above are built out of AppContext.BaseDirectory,
        // so the unresolved string still carries the test binary's own "\bin\Debug\" segments and
        // a bin/obj filter applied to it would reject every file.
        var srcRoot = Path.GetFullPath(SrcRootPath);
        var sources = Directory
            .EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = Path.GetRelativePath(srcRoot, path);
                return !relative.Contains(
                        $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                        StringComparison.OrdinalIgnoreCase)
                    && !relative.Contains(
                        $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                        StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();

        Assert.NotEmpty(sources);

        var mainWindowFullPath = Path.GetFullPath(MainWindowSourcePath);
        foreach (var path in sources)
        {
            var text = File.ReadAllText(path);

            // Not "no assignment" but "no mention": the distinction between reading and
            // assigning ShutdownMode is not decidable from text, and the exclusion above is
            // thin enough that any touch deserves a human re-read.
            Assert.DoesNotContain("ShutdownMode", text, StringComparison.Ordinal);

            if (!string.Equals(Path.GetFullPath(path), mainWindowFullPath, StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain("ShutdownClassicDesktopLifetime", text, StringComparison.Ordinal);
            }
        }

        var mainWindow = File.ReadAllText(MainWindowSourcePath);
        var smokeCatchGate = mainWindow.IndexOf(
            "catch (Exception exception) when (_startupSmokeTestOptions.IsEnabled)",
            StringComparison.Ordinal);
        var failureExit = mainWindow.IndexOf("ShutdownClassicDesktopLifetime(exitCode: 1)", StringComparison.Ordinal);
        var smokeReturnGate = mainWindow.IndexOf("if (!_startupSmokeTestOptions.IsEnabled)", StringComparison.Ordinal);
        var successExit = mainWindow.IndexOf("ShutdownClassicDesktopLifetime(exitCode: 0)", StringComparison.Ordinal);

        Assert.True(smokeCatchGate >= 0, "the smoke-test-gated catch clause is gone");
        Assert.True(failureExit > smokeCatchGate, "the exitCode:1 shutdown is no longer inside the smoke-test-gated catch");
        Assert.True(smokeReturnGate >= 0, "the smoke-test early return is gone");
        Assert.True(successExit > smokeReturnGate, "the exitCode:0 shutdown is no longer behind the smoke-test early return");

        // Exactly three mentions: the declaration plus those two call sites.
        var mentions = 0;
        for (var index = mainWindow.IndexOf("ShutdownClassicDesktopLifetime", StringComparison.Ordinal);
             index >= 0;
             index = mainWindow.IndexOf("ShutdownClassicDesktopLifetime", index + 1, StringComparison.Ordinal))
        {
            mentions++;
        }

        Assert.Equal(3, mentions);
    }

    [Fact]
    public void CoverRefusesDestructionWhileItsOwnShowIsExecuting()
    {
        var coverWindow = File.ReadAllText(CoverWindowSourcePath);

        // The veto and its drain are one mechanism: a refusal with no drain is a cover that
        // never dies and a process that never exits, because the desktop lifetime shuts down
        // only when the LAST window closes. Assert the pair, and assert the ORDER that makes
        // the drain's own Close() legal — IsShowing must be cleared before the teardown runs,
        // or the drain vetoes itself and the deferral becomes permanent.
        Assert.Contains("protected override void OnClosing(WindowClosingEventArgs e)", coverWindow, StringComparison.Ordinal);
        Assert.Contains("DeferredCloseReason ??= e.CloseReason;", coverWindow, StringComparison.Ordinal);
        Assert.Contains("e.Cancel = true;", coverWindow, StringComparison.Ordinal);
        Assert.Contains("bridge-cover-close-deferred", coverWindow, StringComparison.Ordinal);
        Assert.Contains("bridge-cover-close-drained", coverWindow, StringComparison.Ordinal);

        var construction = coverWindow.IndexOf("new CoverWindow", StringComparison.Ordinal);
        var intervalOpens = coverWindow.IndexOf("window.IsShowing = true;", StringComparison.Ordinal);
        var show = coverWindow.IndexOf(".Show(owner)", StringComparison.Ordinal);
        var intervalCloses = coverWindow.IndexOf("window.IsShowing = false;", StringComparison.Ordinal);
        var drain = coverWindow.IndexOf("window.DeferredCloseReason is { } deferred", StringComparison.Ordinal);

        Assert.True(construction >= 0);
        Assert.True(intervalOpens > construction, "the interval must open at construction, not at Show");
        Assert.True(show > intervalOpens, "Show must run inside the interval");
        Assert.True(intervalCloses > show, "the interval must stay open across the whole of Show");
        Assert.True(drain > intervalCloses, "the drain must run with the veto already lifted");
    }

    [Fact]
    public void CoverSubscribesToOwnerEventsOnlyAfterShowReturns()
    {
        var coverWindow = File.ReadAllText(CoverWindowSourcePath);

        var show = coverWindow.IndexOf(".Show(owner)", StringComparison.Ordinal);
        var position = coverWindow.IndexOf("_owner.PositionChanged += OnOwnerPositionChanged", StringComparison.Ordinal);
        var size = coverWindow.IndexOf("_owner.SizeChanged += OnOwnerSizeChanged", StringComparison.Ordinal);
        var resync = coverWindow.IndexOf("ResyncGeometryIfStale(topLeft, pixelSize);", StringComparison.Ordinal);

        Assert.True(show >= 0);

        // Both handlers mutate the cover window and OnOwnerSizeChanged CLOSES it, so
        // subscribing before Show opens a re-entrancy window: an owner resize delivered
        // while Avalonia's ShowCore is still on the stack destroys the window it is
        // initialising, and the next dereference throws "Windowing backend wasn't
        // properly initialized." A maximize arrives as a SENT message, so it lands at any
        // USER32 wait point inside Show rather than only at a pump boundary.
        //
        // The ORDER is the entire invariant, which is why it is asserted as order. The
        // sibling test above asserts only that these lines EXIST, so it stays green both
        // before and after the regression this one exists to catch.
        Assert.True(size > show, "_owner.SizeChanged must be subscribed only AFTER _window.Show(owner) returns");
        Assert.True(position > show, "_owner.PositionChanged must be subscribed only AFTER _window.Show(owner) returns");

        // A resize arriving during Show is seen by nobody, so the geometry Show stamped is
        // stale. The resync repairs it, and must run with the handlers already live.
        Assert.True(resync > size, "the post-Show geometry resync must run after both subscriptions");
    }

    [Fact]
    public void TransactionCommitDisarmsCompositorCoverBeforeNextModeSwitch()
    {
        var source = File.ReadAllText(AirspaceCompositorSourcePath);
        var commit = ExtractMethodBody(
            source,
            source.IndexOf("private void CommitQueuedModeTransaction()", StringComparison.Ordinal));

        var disarm = commit.IndexOf("_modeRevealCoverArmed = false;", StringComparison.Ordinal);
        var hide = commit.IndexOf("HideModeRevealCoverAnimated();", StringComparison.Ordinal);

        Assert.True(disarm >= 0);
        Assert.True(hide > disarm);
    }

    [Fact]
    public void TransactionRevealRejectionRestoresShieldAndHidesCompositorCover()
    {
        var source = File.ReadAllText(AirspaceCompositorSourcePath);
        var commit = ExtractMethodBody(
            source,
            source.IndexOf("private void CommitQueuedModeTransaction()", StringComparison.Ordinal));
        var rejectedBranch = commit[
            commit.IndexOf("if (!_hostRevealIntents.RevealNativeRendererForCommittedTransaction(generation))", StringComparison.Ordinal)..];

        var rejectedLog = rejectedBranch.IndexOf("bridge-transaction-native-reveal-rejected", StringComparison.Ordinal);
        var rollback = rejectedBranch.IndexOf(
            "RollbackActiveModeTransaction(",
            StringComparison.Ordinal);

        Assert.True(rejectedLog >= 0);
        Assert.True(rollback > rejectedLog);
    }

    [Fact]
    public void TransactionCancellationDisarmsCompositorCoverBeforeNextModeSwitch()
    {
        var source = File.ReadAllText(AirspaceCompositorSourcePath);
        var reconcile = ExtractMethodBody(
            source,
            source.IndexOf("private bool TryReconcileTransactionalModeSwitch(", StringComparison.Ordinal));
        var cancelBranch = reconcile[
            reconcile.IndexOf("else", reconcile.IndexOf("if (generation > 0)", StringComparison.Ordinal), StringComparison.Ordinal)..];

        var disarm = cancelBranch.IndexOf("_modeRevealCoverArmed = false;", StringComparison.Ordinal);
        var hide = cancelBranch.IndexOf("HideModeRevealCover();", StringComparison.Ordinal);

        Assert.True(disarm >= 0);
        Assert.True(hide > disarm);
    }

    [Fact]
    public void TransactionRouterDoesNotParkNonTargetHostAfterReveal()
    {
        var viewerHost = new FakeTransactionHost(() => (ViewerOpacity: 1.0, EditOpacity: 0.0));
        var editHost = new FakeTransactionHost(() => (ViewerOpacity: 0.0, EditOpacity: 1.0));
        using var router = new ApplicateModeTransactionHostRouter(viewerHost, editHost);

        editHost.RaiseCommitCompleted(57, ApplicateMode.Edit);

        Assert.True(router.RevealNativeWebViewForCommittedTransaction(57));
        Assert.Equal(0, viewerHost.SuppressNativeRendererCallCount);
        Assert.Equal(0, editHost.SuppressNativeRendererCallCount);
        Assert.Single(editHost.RevealedGenerations);
    }

    // Roadmap #30. The router's pending-reveal state is private, so residency is
    // asserted behaviourally: a RESIDENT entry forwards the reveal call to the
    // owning host (the fake records every attempt); an ABSENT entry
    // short-circuits inside the router and never touches the host.
    //
    // A transaction that commits but never reveals (rolled back by a rapid
    // toggle, renderer failure, or stale-commit discard) must not strand its
    // entry: the router outlives every transaction, so a stranded entry
    // accumulates for the whole window session.
    [Fact]
    public void TransactionRouterDropsSupersededGenerationOnSameHost()
    {
        var viewerHost = new FakeTransactionHost(() => (ViewerOpacity: 1.0, EditOpacity: 0.0));
        var editHost = new FakeTransactionHost(() => (ViewerOpacity: 0.0, EditOpacity: 1.0));
        using var router = new ApplicateModeTransactionHostRouter(viewerHost, editHost);

        // Generation 101 commits, then its transaction is abandoned — no reveal.
        editHost.RaiseCommitCompleted(101, ApplicateMode.Edit);

        // Generation 102 commits on the SAME host, overwriting that host's own
        // pending-reveal scalar and making 101 permanently unrevealable.
        editHost.RaiseCommitCompleted(102, ApplicateMode.Edit);

        var attemptsBeforeProbe = editHost.RevealedGenerations.Count;

        Assert.False(router.RevealNativeWebViewForCommittedTransaction(101));
        Assert.Equal(attemptsBeforeProbe, editHost.RevealedGenerations.Count);
        Assert.True(router.RevealNativeWebViewForCommittedTransaction(102));
    }

    // Guards against an over-strong fix: the router fronts TWO hosts, each with
    // its own pending-reveal scalar, so a commit on one host must not evict the
    // other host's still-live pending generation.
    [Fact]
    public void TransactionRouterKeepsPendingGenerationPerHostIndependently()
    {
        var viewerHost = new FakeTransactionHost(() => (ViewerOpacity: 1.0, EditOpacity: 0.0));
        var editHost = new FakeTransactionHost(() => (ViewerOpacity: 0.0, EditOpacity: 1.0));
        using var router = new ApplicateModeTransactionHostRouter(viewerHost, editHost);

        editHost.RaiseCommitCompleted(301, ApplicateMode.Edit);
        viewerHost.RaiseCommitCompleted(302, ApplicateMode.Viewer);

        Assert.True(router.RevealNativeWebViewForCommittedTransaction(301));
        Assert.Single(editHost.RevealedGenerations);
        Assert.Equal(301L, editHost.RevealedGenerations[0].Generation);

        Assert.True(router.RevealNativeWebViewForCommittedTransaction(302));
        Assert.Single(viewerHost.RevealedGenerations);
        Assert.Equal(302L, viewerHost.RevealedGenerations[0].Generation);
    }

    // Supersession — not rejection — is what drops an entry. A rejected reveal
    // leaves the generation as the host's latest pending one, so it stays
    // routable; dropping it here would strand a still-serviceable transaction.
    [Fact]
    public void TransactionRouterRetainsGenerationEntryWhenRevealIsRejected()
    {
        var viewerHost = new FakeTransactionHost(() => (ViewerOpacity: 1.0, EditOpacity: 0.0));
        var editHost = new FakeTransactionHost(() => (ViewerOpacity: 0.0, EditOpacity: 1.0))
        {
            RejectReveals = true
        };
        using var router = new ApplicateModeTransactionHostRouter(viewerHost, editHost);

        editHost.RaiseCommitCompleted(201, ApplicateMode.Edit);
        Assert.False(router.RevealNativeWebViewForCommittedTransaction(201));

        editHost.RejectReveals = false;
        var attemptsBeforeProbe = editHost.RevealedGenerations.Count;

        Assert.True(router.RevealNativeWebViewForCommittedTransaction(201));
        Assert.Equal(attemptsBeforeProbe + 1, editHost.RevealedGenerations.Count);
    }

    [Fact]
    public void TransactionRouterSuppressesOnlyDisplayedModeHostBeforeLayoutMutation()
    {
        var viewerHost = new FakeTransactionHost(() => (ViewerOpacity: 1.0, EditOpacity: 0.0));
        var editHost = new FakeTransactionHost(() => (ViewerOpacity: 0.0, EditOpacity: 1.0));
        using var router = new ApplicateModeTransactionHostRouter(viewerHost, editHost);

        router.SuppressNativeRendererForModeSwitch(ApplicateMode.Viewer);

        Assert.Equal(1, viewerHost.SuppressNativeRendererCallCount);
        Assert.Equal(0, editHost.SuppressNativeRendererCallCount);

        router.SuppressNativeRendererForModeSwitch(ApplicateMode.Edit);

        Assert.Equal(1, viewerHost.SuppressNativeRendererCallCount);
        Assert.Equal(1, editHost.SuppressNativeRendererCallCount);
        Assert.Equal(new[] { ApplicateMode.Viewer }, viewerHost.SuppressedModes);
        Assert.Equal(new[] { ApplicateMode.Edit }, editHost.SuppressedModes);

        router.RestoreNativeRendererAfterModeSwitchSuppression(ApplicateMode.Viewer);

        Assert.Equal(new[] { ApplicateMode.Viewer }, viewerHost.RestoredModes);
        Assert.Empty(editHost.RestoredModes);
    }

    [Fact]
    public void TransactionalModeSwitchSuppressesOutgoingNativeRendererBeforeSlotVisibilityChanges()
    {
        var source = File.ReadAllText(AirspaceCompositorSourcePath);
        var reconcile = ExtractMethodBody(
            source,
            source.IndexOf("private bool TryReconcileTransactionalModeSwitch(", StringComparison.Ordinal));

        var suppress = reconcile.IndexOf(
            "SuppressOutgoingNativeRendererForActiveTransaction(",
            StringComparison.Ordinal);
        var applySlots = reconcile.IndexOf("ApplyTransactionalSlotStates();", StringComparison.Ordinal);
        var restore = reconcile.IndexOf(
            "RestoreOutgoingNativeRenderer(",
            StringComparison.Ordinal);

        Assert.True(suppress >= 0);
        Assert.True(applySlots > suppress);
        Assert.Equal(-1, restore);
        Assert.Contains(
            "_hostRevealIntents.SuppressOutgoingNativeRenderer(outgoingMode);",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "_hostRevealIntents.RestoreOutgoingNativeRenderer(outgoingMode.Value);",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "_transactionHost.SuppressNativeRendererForModeSwitch",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "_transactionHost.RestoreNativeRendererAfterModeSwitchSuppression",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TransactionalModeSwitchRestoresOutgoingBeforeCoverHideOnRollback()
    {
        var source = File.ReadAllText(AirspaceCompositorSourcePath);
        var rollback = ExtractMethodBody(
            source,
            source.IndexOf("private void RollbackActiveModeTransaction(", StringComparison.Ordinal));

        var restore = rollback.IndexOf(
            "RestoreOutgoingNativeRenderer(outgoingMode.Value)",
            StringComparison.Ordinal);
        var hideCover = rollback.LastIndexOf("HideModeRevealCover();", StringComparison.Ordinal);

        Assert.True(restore >= 0);
        Assert.True(hideCover > restore);
        Assert.Contains("RollbackActiveModeTransaction(", ExtractMethodBody(
            source,
            source.IndexOf("private void OnTransactionRendererFailed(", StringComparison.Ordinal)),
            StringComparison.Ordinal);
        Assert.Contains("RollbackActiveModeTransaction(", ExtractMethodBody(
            source,
            source.IndexOf("private void CancelModeTransaction(", StringComparison.Ordinal)),
            StringComparison.Ordinal);
        Assert.Contains("RollbackActiveModeTransaction(", ExtractMethodBody(
            source,
            source.IndexOf("private void CommitQueuedModeTransaction()", StringComparison.Ordinal)),
            StringComparison.Ordinal);
        var modeSessionStart = source.IndexOf("private sealed class ModeRevealSession", StringComparison.Ordinal);
        Assert.Contains("RollbackActiveModeTransaction(", ExtractMethodBody(
            source,
            source.IndexOf("public void Dispose()", modeSessionStart, StringComparison.Ordinal)),
            StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeConsumesModeRevealSessionWithoutHostRevealInternals()
    {
        var source = File.ReadAllText(BridgeSourcePath);

        Assert.Contains("IApplicateModeRevealSession", source, StringComparison.Ordinal);
        Assert.Contains("IApplicateModeTransitionSlotAdapter", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IApplicateHostRevealIntents", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_hostRevealIntents", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RevealNativeRendererForCommittedTransaction", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IApplicateModeTransactionHost", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IApplicateSharedWebViewHost", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplicateSharedWebViewHost", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplicateModeTransactionHostRouter", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplicateWebMarkdownDocumentView", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_transactionHost.RevealNativeWebViewForCommittedTransaction", source, StringComparison.Ordinal);
    }

    private sealed class FakeHostRevealIntents(
        Func<(double ViewerOpacity, double EditOpacity)> slotSnapshot) : IApplicateHostRevealIntents
    {
        public readonly record struct RevealSnapshot(
            long Generation,
            double ViewerOpacity,
            double EditOpacity);

        public List<RevealSnapshot> RevealedGenerations { get; } = [];

        public List<ApplicateMode> SuppressedModes { get; } = [];

        public List<ApplicateMode> RestoredModes { get; } = [];

        public bool RejectReveals { get; set; }

        public bool ThrowOnRestore { get; set; }

        public TimeSpan RendererSettleFallbackTimeout => ApplicateAirspaceCompositor.HostRendererSettleFallbackTimeout;

        public event EventHandler<ApplicateHostAttachStartingEventArgs>? AttachStarting
        {
            add { }
            remove { }
        }

        public event EventHandler<ApplicateHostAttachCompletedEventArgs>? AttachCompleted
        {
            add { }
            remove { }
        }

        public event EventHandler<ApplicateHostRenderStartingEventArgs>? RenderStarting
        {
            add { }
            remove { }
        }

        public event EventHandler<ApplicateHostCommitPreparingEventArgs>? CommitPreparing
        {
            add { }
            remove { }
        }

        public event EventHandler? DocumentRenderVisualReady
        {
            add { }
            remove { }
        }

        public event EventHandler<ApplicateRendererFailureEvent>? RendererFailed;

        public event EventHandler<ApplicateMinimapSettledEventArgs>? MinimapSettled;

        public event EventHandler<ApplicateCommitCompletedEventArgs>? CommitCompleted;

        public event EventHandler? RendererRevealSettled
        {
            add { }
            remove { }
        }

        public event EventHandler<ApplicateRendererSettledEventArgs>? RendererSettled;

        public event EventHandler<ApplicateTransactionRendererSettleProbeEventArgs>? TransactionRendererSettleProbeReady
        {
            add { }
            remove { }
        }

        public void ParkNativeWebViewForReparent()
        {
        }

        public void SetNativeWebViewVisibility(bool isVisible)
        {
        }

        public void PrepareNativeWebViewHiddenPaint()
        {
        }

        public void CompleteNativeWebViewHiddenPaint()
        {
        }

        public void PrepareModeRendererReveal(TimeSpan duration)
        {
        }

        public void StartModeRendererReveal(TimeSpan duration)
        {
        }

        public void PrepareDocumentRendererReveal(TimeSpan duration)
        {
        }

        public void StartDocumentRendererReveal(TimeSpan duration)
        {
        }

        public void RequestRendererSettleProbe()
        {
        }

        public void RequestTransactionRendererSettleProbe(long transactionGeneration, bool skipFrameWait)
        {
        }

        public void SuppressOutgoingNativeRenderer(ApplicateMode displayedMode)
            => SuppressedModes.Add(displayedMode);

        public void RestoreOutgoingNativeRenderer(ApplicateMode displayedMode)
        {
            RestoredModes.Add(displayedMode);
            if (ThrowOnRestore)
            {
                throw new InvalidOperationException("restore failed");
            }
        }

        public bool RevealNativeRendererForCommittedTransaction(long transactionGeneration)
        {
            var snapshot = slotSnapshot();
            RevealedGenerations.Add(
                new RevealSnapshot(
                    transactionGeneration,
                    snapshot.ViewerOpacity,
                    snapshot.EditOpacity));
            return !RejectReveals;
        }

        public void RaiseCommitCompleted(long generation, ApplicateMode mode)
            => CommitCompleted?.Invoke(
                this,
                new ApplicateCommitCompletedEventArgs(
                    mode,
                    new Rect(0, 0, 800, 600),
                    generation));

        public void RaiseMinimapSettledNotApplicable(long generation)
            => MinimapSettled?.Invoke(
                this,
                ApplicateMinimapSettledEventArgs.NotApplicable(generation));

        public void RaiseMinimapSettled(long generation, bool visible = true, double reservedWidth = 168)
            => MinimapSettled?.Invoke(
                this,
                new ApplicateMinimapSettledEventArgs(
                    generation,
                    new ApplicateWebMinimapStateEventArgs(visible, reservedWidth)));

        public void RaiseRendererSettled(long generation)
            => RendererSettled?.Invoke(
                this,
                new ApplicateRendererSettledEventArgs(generation));

        public void RaiseRendererFailed()
            => RendererFailed?.Invoke(
                this,
                new ApplicateRendererFailureEvent(
                    ApplicateRendererFailureKind.DocumentRenderFailed,
                    DocumentPath: null,
                    DateTime.UtcNow));
    }

    private sealed class FakeDocumentRevealState : IApplicateDocumentRevealState
    {
        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? DocumentTransitionStarting
        {
            add { }
            remove { }
        }

        public event EventHandler? SuppressNextDocumentReveal
        {
            add { }
            remove { }
        }

        public event EventHandler<ThemeTransitionStartingEventArgs>? ThemeTransitionStarting
        {
            add { }
            remove { }
        }

        public MarkdownSource? Document => null;

        public ReadingPreferences ReadingPreferences => ReadingPreferences.Default;

        public void ClearDocumentHeadings()
        {
        }
    }

    private sealed class NoCoverPresenter : IApplicateAirspaceCoverPresenter
    {
        public bool Show(Control host) => false;

        public bool Show(Control host, ThemeVariant? themeVariant) => false;

        public bool ShowStartupSplash(Control host, string? documentName) => false;

        public bool UpdateBrush(Control host, ThemeVariant? themeVariant) => false;

        public void Hide()
        {
        }

        public void Hide(TimeSpan duration)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoopPaintGate : IApplicateAirspacePaintGate
    {
        public void AfterTwoFrames(Control anchor, Action action)
            => action();
    }

    private sealed class FakeTransactionHost(
        Func<(double ViewerOpacity, double EditOpacity)> slotSnapshot) : IApplicateSharedWebViewHost
    {
        public readonly record struct RevealSnapshot(
            long Generation,
            double ViewerOpacity,
            double EditOpacity);

        public List<RevealSnapshot> RevealedGenerations { get; } = [];

        public List<ApplicateMode> SuppressedModes { get; } = [];

        public List<ApplicateMode> RestoredModes { get; } = [];

        public bool RejectReveals { get; set; }

        public bool ThrowOnRestore { get; set; }

        public int SuppressNativeRendererCallCount { get; private set; }

        public ApplicateWebMarkdownDocumentView View => throw new NotSupportedException();

        public event EventHandler<ApplicateRendererFailureEvent>? RendererFailed;

        public event EventHandler<ApplicateMinimapSettledEventArgs>? MinimapSettled;

        public event EventHandler<ApplicateCommitCompletedEventArgs>? CommitCompleted;

        public event EventHandler<ApplicateRendererSettledEventArgs>? RendererSettled;

        public event EventHandler<ApplicateTransactionRendererSettleProbeEventArgs>? TransactionRendererSettleProbeReady
        {
            add { }
            remove { }
        }

        public void SetWarmupParent(Panel parent)
        {
        }

        public void AttachTo(Panel target, ApplicateWebMountIntent intent)
        {
        }

        public bool IsAttachedTo(Panel target) => false;

        public void RequestRender(MarkdownSource? source, ApplicateWebRenderRequest request)
        {
        }

        public void RequestRender(
            MarkdownSource? source,
            ApplicateWebRenderRequest request,
            long transactionGeneration)
        {
        }

        public void RequestInactivePrimeRender(MarkdownSource? source, ApplicateWebRenderRequest request)
        {
        }

        public void RetryRender()
        {
        }

        public void SuppressNativeRendererForModeSwitch() => SuppressNativeRendererCallCount++;

        public List<MarkdownSource> CommittedInPlaceSources { get; } = [];

        public void CommitInPlaceSourceSwap(MarkdownSource source) => CommittedInPlaceSources.Add(source);

        public void SuppressNativeRendererForModeSwitch(ApplicateMode displayedMode)
        {
            SuppressedModes.Add(displayedMode);
            SuppressNativeRendererForModeSwitch();
        }

        public void RestoreNativeRendererAfterModeSwitchSuppression(ApplicateMode displayedMode)
        {
            RestoredModes.Add(displayedMode);
            if (ThrowOnRestore)
            {
                throw new InvalidOperationException("restore failed");
            }
        }

        public bool RevealNativeWebViewForCommittedTransaction(long transactionGeneration)
        {
            var snapshot = slotSnapshot();
            RevealedGenerations.Add(
                new RevealSnapshot(
                    transactionGeneration,
                    snapshot.ViewerOpacity,
                    snapshot.EditOpacity));
            return !RejectReveals;
        }

        public Task PreWarmShellAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task WaitForShellReadyAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void RaiseCommitCompleted(long generation, ApplicateMode mode)
            => CommitCompleted?.Invoke(
                this,
                new ApplicateCommitCompletedEventArgs(
                    mode,
                    new Rect(0, 0, 800, 600),
                    generation));

        public void RaiseMinimapSettledNotApplicable(long generation)
            => MinimapSettled?.Invoke(
                this,
                ApplicateMinimapSettledEventArgs.NotApplicable(generation));

        public void RaiseMinimapSettled(long generation, bool visible = true, double reservedWidth = 168)
            => MinimapSettled?.Invoke(
                this,
                new ApplicateMinimapSettledEventArgs(
                    generation,
                    new ApplicateWebMinimapStateEventArgs(visible, reservedWidth)));

        public void RaiseRendererSettled(long generation)
            => RendererSettled?.Invoke(
                this,
                new ApplicateRendererSettledEventArgs(generation));

        public void RaiseRendererFailed()
            => RendererFailed?.Invoke(
                this,
                new ApplicateRendererFailureEvent(
                    ApplicateRendererFailureKind.DocumentRenderFailed,
                    DocumentPath: null,
                    DateTime.UtcNow));
    }

    [Fact]
    public async Task BridgeUsesModeSwitchSmoothPreferenceForOpacityTransitions()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm
            {
                ReadingPreferences = ReadingPreferences.Default with { ModeSwitchSmoothDurationMs = 260 }
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            AssertOpacityTransition(viewerSlot, TimeSpan.FromMilliseconds(260));
            AssertOpacityTransition(editSlot, TimeSpan.FromMilliseconds(260));
            AssertOpacityTransition(editContent, TimeSpan.FromMilliseconds(260));

            vm.ReadingPreferences = vm.ReadingPreferences with
            {
                ModeSwitchSmoothEnabled = false
            };

            Assert.Null(viewerSlot.Transitions);
            Assert.Null(editSlot.Transitions);
            Assert.Null(editContent.Transitions);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EnteringEditModeShowsEditSlotWithSessionContent()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            var sessionRef = new object();
            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;

            Assert.False(viewerSlot.IsVisible);
            Assert.True(editSlot.IsVisible);
            Assert.True(editSlot.IsHitTestVisible);
            Assert.Same(sessionRef, editContent.DataContext);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ExitingEditModeShowsViewerSlotButKeepsStickyContent()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object(),
                EditorSession = sessionRef,
                IsEditMode = true
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);
            bridge.ForceReconcile();

            Assert.True(editSlot.IsVisible);
            Assert.Same(sessionRef, editContent.DataContext);

            vm.IsEditMode = false;

            Assert.True(viewerSlot.IsVisible);
            Assert.False(editSlot.IsVisible);
            Assert.Same(sessionRef, editContent.DataContext);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CloseFileFromEditModeHidesViewerWhenDocumentClearsBeforeIsViewerFalse()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var sessionRef = new object();
            var document = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                IsEditMode = true,
                EditorSession = sessionRef,
                Document = document
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);
            bridge.ForceReconcile();

            Assert.True(editSlot.IsVisible);
            Assert.Same(sessionRef, editContent.DataContext);

            vm.IsEditMode = false;
            Assert.False(editSlot.IsVisible);
            Assert.Same(sessionRef, editContent.DataContext);
            Assert.True(viewerSlot.IsVisible);

            vm.EditorSession = null;
            Assert.Null(editContent.DataContext);
            Assert.True(viewerSlot.IsVisible);

            vm.Document = null;
            Assert.False(viewerSlot.IsVisible);
            Assert.False(editSlot.IsVisible);

            vm.IsViewer = false;
            Assert.False(viewerSlot.IsVisible);
            Assert.False(editSlot.IsVisible);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PropertyChangedFromBackgroundThreadDoesNotThrow()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        Exception? capturedException = null;

        await session.Dispatch(async () =>
        {
            try
            {
                var vm = new FakeMainWindowVm { Document = new object() };
                var viewerSlot = new ContentControl();
                var editSlot = new Grid();
                var editContent = new ContentControl();
                editSlot.Children.Add(editContent);
                using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

                await vm.FireFromBackgroundThreadAsync(nameof(FakeMainWindowVm.IsViewer));
                await Task.Delay(100);
                await vm.FireFromBackgroundThreadAsync(nameof(FakeMainWindowVm.Document));
                await Task.Delay(100);
            }
            catch (Exception ex)
            {
                capturedException = ex;
            }

            // `return 0;` is LOAD-BEARING: HeadlessUnitTestSession.Dispatch has three
            // overloads (Action; Func<TResult>; Func<Task<TResult>>) and a void-bodied
            // async lambda (no return statement) resolves to Func<TResult> with
            // TResult=Task, i.e. an unwrapped Task<Task> -- the single `await` above
            // only awaits the OUTER task, so none of this lambda's internal awaits
            // (including the background-thread signal this test races against) were
            // ever actually waited for before the assertion below ran. See
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md.
            return 0;
        }, CancellationToken.None);

        Assert.Null(capturedException);
    }

    [Fact]
    public async Task NewSessionReplacesContentWhenEditorSessionRefChanges()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var firstSession = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object(),
                EditorSession = firstSession,
                IsEditMode = true
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);
            bridge.ForceReconcile();

            Assert.Same(firstSession, editContent.DataContext);

            var secondSession = new object();
            vm.IsEditMode = false;
            vm.EditorSession = secondSession;
            vm.IsEditMode = true;

            Assert.Same(secondSession, editContent.DataContext);
            Assert.True(editSlot.IsVisible);
        }, CancellationToken.None);
    }

    [Fact]
    public void TransactionControllerSeparatesDisplayedAndRequestedModes()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);

        var generation = controller.RequestMode(ApplicateMode.Edit);
        var snapshot = controller.Snapshot;

        Assert.True(generation > 0);
        Assert.Equal(ApplicateMode.Viewer, snapshot.DisplayedMode);
        Assert.Equal(ApplicateMode.Edit, snapshot.RequestedMode);
        Assert.Equal(generation, snapshot.ActiveGeneration);
        Assert.True(snapshot.IsSwitching);

        var viewer = controller.GetSlotState(ApplicateMode.Viewer);
        var edit = controller.GetSlotState(ApplicateMode.Edit);
        Assert.True(viewer.IsVisible);
        Assert.Equal(1.0, viewer.Opacity);
        Assert.False(viewer.IsInteractive);
        Assert.True(edit.IsVisible);
        Assert.Equal(0.0, edit.Opacity);
        Assert.False(edit.IsInteractive);
    }

    [Fact]
    public void TransactionControllerCommitsOnlyAfterFullReadinessQuorum()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);
        var generation = controller.RequestMode(ApplicateMode.Edit);

        Assert.False(controller.ApplyLayoutSettled(generation));
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);

        Assert.False(controller.ApplyCommitCompleted(generation, ApplicateMode.Edit));
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);

        Assert.False(controller.ApplyMinimapSettled(generation));
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);

        Assert.True(controller.ApplyRendererSettled(generation));
        Assert.Equal(ApplicateMode.Edit, controller.Snapshot.DisplayedMode);
        Assert.Equal(ApplicateMode.Edit, controller.Snapshot.RequestedMode);
        Assert.False(controller.Snapshot.IsSwitching);

        var edit = controller.GetSlotState(ApplicateMode.Edit);
        Assert.True(edit.IsVisible);
        Assert.Equal(1.0, edit.Opacity);
        Assert.True(edit.IsInteractive);
    }

    [Fact]
    public void TransactionControllerDoesNotCommitWithoutReadinessSignals()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);

        controller.RequestMode(ApplicateMode.Edit);

        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
        Assert.True(controller.Snapshot.IsSwitching);
        Assert.False(controller.Snapshot.IsReadyToCommit);
    }

    [Fact]
    public void TransactionControllerDropsStaleGenerationSignals()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);
        var staleGeneration = controller.RequestMode(ApplicateMode.Edit);
        Assert.Equal(staleGeneration, controller.RequestMode(ApplicateMode.Edit));
        Assert.Equal(0, controller.RequestMode(ApplicateMode.Viewer));
        var activeGeneration = controller.RequestMode(ApplicateMode.Edit);

        Assert.NotEqual(staleGeneration, activeGeneration);
        Assert.False(controller.ApplyLayoutSettled(staleGeneration));
        Assert.False(controller.ApplyCommitCompleted(staleGeneration, ApplicateMode.Edit));
        Assert.False(controller.ApplyMinimapSettled(staleGeneration));
        Assert.False(controller.ApplyRendererSettled(staleGeneration));

        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
        Assert.Equal(activeGeneration, controller.Snapshot.ActiveGeneration);

        Assert.False(controller.ApplyLayoutSettled(activeGeneration));
        Assert.False(controller.ApplyMinimapSettled(activeGeneration));
        Assert.False(controller.ApplyCommitCompleted(activeGeneration, ApplicateMode.Edit));
        Assert.True(controller.ApplyRendererSettled(activeGeneration));
        Assert.Equal(ApplicateMode.Edit, controller.Snapshot.DisplayedMode);
    }

    [Fact]
    public void TransactionControllerCancelsWhenRapidToggleReturnsToDisplayedMode()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);
        var staleGeneration = controller.RequestMode(ApplicateMode.Edit);

        var cancelGeneration = controller.RequestMode(ApplicateMode.Viewer);

        Assert.Equal(0, cancelGeneration);
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.RequestedMode);
        Assert.False(controller.Snapshot.IsSwitching);
        Assert.Equal(0, controller.Snapshot.ActiveGeneration);

        Assert.False(controller.ApplyLayoutSettled(staleGeneration));
        Assert.False(controller.ApplyCommitCompleted(staleGeneration, ApplicateMode.Edit));
        Assert.False(controller.ApplyMinimapSettled(staleGeneration));
        Assert.False(controller.ApplyRendererSettled(staleGeneration));
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
    }

    [Fact]
    public void TransactionControllerAbortsOnRendererFailure()
    {
        var controller = new ApplicateModeTransitionController(ApplicateMode.Viewer);
        var generation = controller.RequestMode(ApplicateMode.Edit);

        Assert.True(controller.ApplyRendererFailed(generation));

        Assert.True(controller.Snapshot.IsAborted);
        Assert.False(controller.Snapshot.IsSwitching);
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
        Assert.Equal(ApplicateMode.Edit, controller.Snapshot.RequestedMode);
        Assert.Equal(0, controller.Snapshot.ActiveGeneration);

        Assert.False(controller.ApplyLayoutSettled(generation));
        Assert.False(controller.ApplyCommitCompleted(generation, ApplicateMode.Edit));
        Assert.False(controller.ApplyMinimapSettled(generation));
        Assert.False(controller.ApplyRendererSettled(generation));
        Assert.Equal(ApplicateMode.Viewer, controller.Snapshot.DisplayedMode);
    }

    [Fact]
    public async Task BridgeAppliesTransactionGenerationContextToRequestedSlotOnly()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm();
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            var inheritedChild = new Panel();
            editSlot.Children.Add(editContent);
            editSlot.Children.Add(inheritedChild);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            bridge.ApplyTransactionGenerationContext(ApplicateMode.Edit, 55);

            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot));
            Assert.Equal(55, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));
            Assert.Equal(55, ApplicateModeTransactionContext.GetTransactionGeneration(inheritedChild));

            bridge.ApplyTransactionGenerationContext(ApplicateMode.Viewer, 77);

            Assert.Equal(77, ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot));
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(inheritedChild));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BridgeClearsTransactionGenerationContextForLegacyPath()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm();
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            using var bridge = MakeBridge(vm, viewerSlot, editSlot, editContent);

            bridge.ApplyTransactionGenerationContext(ApplicateMode.Edit, 55);
            bridge.ClearTransactionGenerationContext();

            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot));
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BridgeModeSwitchPublishesTransactionGenerationContextThroughReconcile()
    {
        // Regression guard for 2026-07-26-two-tests-wrong-since-inception.md:
        // the original fixture called MakeBridge with no hostRevealIntents, so
        // _modeRevealSession was null and every reconcile ran the legacy,
        // non-transactional path (ApplicateSiblingMountBridge.Reconcile),
        // which never calls ApplyTransactionGenerationContext at all. The
        // assertions below were unreachable from the day this test was
        // written; wiring FakeHostRevealIntents is required to exercise the
        // transactional path the test's name claims to cover.
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        // `return 0;` at the end of this lambda is LOAD-BEARING, not decorative
        // -- do not remove it. HeadlessUnitTestSession.Dispatch has three
        // overloads: Dispatch(Action, ...), Dispatch<TResult>(Func<TResult>, ...),
        // and Dispatch<TResult>(Func<Task<TResult>>, ...). A void-bodied async
        // lambda (no return statement) is convertible to BOTH of the first two,
        // and the compiler resolves the ambiguity to the Func<TResult> overload
        // with TResult=Task, i.e. Dispatch<Task>(...) returning Task<Task>. A
        // single `await` on that only awaits the OUTER task (which completes as
        // soon as the async lambda call returns its Task, before the lambda body
        // has actually finished) -- the INNER task carrying the lambda's real
        // completion and any exception is never observed. This was verified
        // empirically: an unconditional throw placed deep in the reconcile path
        // this test exercises did not fail the test until the lambda was given
        // an explicit return value, which forces the compiler onto the
        // Func<Task<TResult>> overload (the only one that awaits/unwraps the
        // inner task and lets an exception fault the outer one). This is a
        // sharper variant of work-items/bugs/2026-07-26-headless-dispatch-
        // swallows-assertions.md that guard G11 (DispatchAwaitDisciplineTests)
        // does not catch, because the call below IS awaited textually -- the
        // gap is which overload that await resolves to. See adjacent-finding
        // notes filed alongside this change.
        await session.Dispatch(async () =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            var editChild = new Panel();
            editSlot.Children.Add(editContent);
            editSlot.Children.Add(editChild);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity));
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot));
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;

            var editGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);
            Assert.True(editGeneration > 0);
            Assert.Equal(editGeneration, ApplicateModeTransactionContext.GetTransactionGeneration(editChild));
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot));

            bridge.ForceReconcile();
            Assert.Equal(editGeneration, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));

            // Commit the edit transaction through all four settle signals
            // (layout is already settled from ArrangeForLayout above) so the
            // next switch below is a genuine forward transition. Flipping
            // IsEditMode back before commit would hit the compositor's rapid-
            // toggle rollback branch (_suppressedOutgoingMode == requestedMode
            // in TryReconcileTransactionalModeSwitch), which restores the
            // pre-transaction slot state instead of allocating a new
            // generation — a different, already-covered contract (see
            // TransactionalModeSwitchDoesNotRestoreOutgoingNativeRendererOnSuccessInBothDirections).
            host.RaiseCommitCompleted(editGeneration, ApplicateMode.Edit);
            host.RaiseMinimapSettledNotApplicable(editGeneration);
            host.RaiseRendererSettled(editGeneration);
            await Task.Delay(50);
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));

            vm.IsEditMode = false;

            var viewerGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot);
            Assert.True(viewerGeneration > editGeneration);
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));
            return 0; // load-bearing -- see comment above Dispatch(async () => ...
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchWaitsForRendererSettledBeforeReveal()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(async () =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity));
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;

            var generation = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);
            Assert.True(generation > 0);
            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.False(viewerSlot.IsHitTestVisible);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.False(editSlot.IsHitTestVisible);
            Assert.Empty(host.RevealedGenerations);

            host.RaiseCommitCompleted(generation, ApplicateMode.Edit);
            await Task.Delay(50);

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.Empty(host.RevealedGenerations);

            host.RaiseMinimapSettledNotApplicable(generation);
            await Task.Delay(50);

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.False(editSlot.IsHitTestVisible);
            Assert.Empty(host.RevealedGenerations);

            host.RaiseRendererSettled(generation);
            await Task.Delay(50);

            Assert.False(viewerSlot.IsVisible);
            Assert.Equal(0.0, viewerSlot.Opacity);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(1.0, editSlot.Opacity);
            Assert.True(editSlot.IsHitTestVisible);
            Assert.Equal(0, ApplicateModeTransactionContext.GetTransactionGeneration(editSlot));

            var revealed = Assert.Single(host.RevealedGenerations);
            Assert.Equal(generation, revealed.Generation);
            Assert.Equal(0.0, revealed.ViewerOpacity);
            Assert.Equal(1.0, revealed.EditOpacity);
            Assert.Equal(new[] { ApplicateMode.Viewer }, host.SuppressedModes);
            Assert.Empty(host.RestoredModes);
            // load-bearing -- forces the Func<Task<TResult>> overload; see
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchDoesNotRestoreOutgoingNativeRendererOnSuccessInBothDirections()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(async () =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity));
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;
            var editGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);
            host.RaiseCommitCompleted(editGeneration, ApplicateMode.Edit);
            host.RaiseMinimapSettledNotApplicable(editGeneration);
            host.RaiseRendererSettled(editGeneration);
            await Task.Delay(50);

            Assert.Equal(new[] { ApplicateMode.Viewer }, host.SuppressedModes);
            Assert.Empty(host.RestoredModes);
            Assert.False(viewerSlot.IsVisible);
            Assert.True(editSlot.IsVisible);
            Assert.True(editSlot.IsHitTestVisible);

            host.SuppressedModes.Clear();
            host.RestoredModes.Clear();
            host.RevealedGenerations.Clear();

            vm.IsEditMode = false;
            var viewerGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot);
            host.RaiseCommitCompleted(viewerGeneration, ApplicateMode.Viewer);
            host.RaiseMinimapSettled(viewerGeneration);
            host.RaiseRendererSettled(viewerGeneration);
            await Task.Delay(50);

            Assert.Equal(new[] { ApplicateMode.Edit }, host.SuppressedModes);
            Assert.Empty(host.RestoredModes);
            Assert.True(viewerSlot.IsVisible);
            Assert.True(viewerSlot.IsHitTestVisible);
            Assert.False(editSlot.IsVisible);
            // load-bearing -- forces the Func<Task<TResult>> overload; see
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchHasNoTimeoutFallbackCommit()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(async () =>
        {
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity));
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = new object();
            vm.IsEditMode = true;

            var generation = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);
            host.RaiseCommitCompleted(generation, ApplicateMode.Edit);
            await Task.Delay(750);

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.True(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.False(editSlot.IsHitTestVisible);
            Assert.Empty(host.RevealedGenerations);
            // load-bearing -- forces the Func<Task<TResult>> overload; see
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchDropsStaleGenerationBeforeNativeReveal()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(async () =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity));
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;
            var staleGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);

            vm.IsEditMode = false;
            var activeGeneration = ApplicateModeTransactionContext.GetTransactionGeneration(viewerSlot);
            Assert.Equal(0, activeGeneration);
            Assert.Equal(new[] { ApplicateMode.Viewer }, host.RestoredModes);

            host.RaiseCommitCompleted(staleGeneration, ApplicateMode.Edit);
            host.RaiseMinimapSettledNotApplicable(staleGeneration);
            host.RaiseRendererSettled(staleGeneration);
            await Task.Delay(50);

            Assert.Empty(host.RevealedGenerations);
            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.True(viewerSlot.IsHitTestVisible);
            Assert.False(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.Single(host.RestoredModes);
            // load-bearing -- forces the Func<Task<TResult>> overload; see
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchRestoresShieldWhenNativeRevealIsRejected()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(async () =>
        {
            var sessionRef = new object();
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity))
            {
                RejectReveals = true
            };
            using var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = sessionRef;
            vm.IsEditMode = true;

            var generation = ApplicateModeTransactionContext.GetTransactionGeneration(editSlot);
            host.RaiseCommitCompleted(generation, ApplicateMode.Edit);
            host.RaiseMinimapSettledNotApplicable(generation);
            host.RaiseRendererSettled(generation);
            await Task.Delay(50);

            var rejectedReveal = Assert.Single(host.RevealedGenerations);
            Assert.Equal(generation, rejectedReveal.Generation);
            Assert.Equal(0.0, rejectedReveal.ViewerOpacity);
            Assert.Equal(1.0, rejectedReveal.EditOpacity);
            Assert.Equal(new[] { ApplicateMode.Viewer }, host.RestoredModes);

            Assert.True(viewerSlot.IsVisible);
            Assert.Equal(1.0, viewerSlot.Opacity);
            Assert.True(viewerSlot.IsHitTestVisible);
            Assert.False(editSlot.IsVisible);
            Assert.Equal(0.0, editSlot.Opacity);
            Assert.False(editSlot.IsHitTestVisible);
            // load-bearing -- forces the Func<Task<TResult>> overload; see
            // work-items/bugs/2026-07-26-async-lambda-dispatch-overload-swallows-exceptions.md
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransactionalModeSwitchDisposeClearsSuppressionWhenRestoreThrows()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var vm = new FakeMainWindowVm
            {
                IsViewer = true,
                Document = new object()
            };
            var viewerSlot = new ContentControl();
            var editSlot = new Grid();
            var editContent = new ContentControl();
            editSlot.Children.Add(editContent);
            ArrangeForLayout(viewerSlot, editSlot);

            var host = new FakeHostRevealIntents(
                () => (viewerSlot.Opacity, editSlot.Opacity))
            {
                ThrowOnRestore = true
            };
            var bridge = MakeBridge(
                vm,
                viewerSlot,
                editSlot,
                editContent,
                hostRevealIntents: host);

            vm.EditorSession = new object();
            vm.IsEditMode = true;

            var exception = Record.Exception(() => bridge.Dispose());

            Assert.Null(exception);
            Assert.Equal(new[] { ApplicateMode.Viewer }, host.RestoredModes);
        }, CancellationToken.None);
    }

    private static void ArrangeForLayout(params Control[] controls)
    {
        foreach (var control in controls)
        {
            control.Measure(new Size(800, 600));
            control.Arrange(new Rect(0, 0, 800, 600));
        }
    }

    private static void AssertOpacityTransition(Control control)
        => AssertOpacityTransition(control, TimeSpan.FromMilliseconds(180));

    private static string ExtractMethodBody(string source, int methodStart)
    {
        Assert.True(methodStart >= 0);

        var bodyStart = source.IndexOf('{', methodStart);
        Assert.True(bodyStart >= 0);

        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[bodyStart..(index + 1)];
                }
            }
        }

        throw new InvalidOperationException("Could not find method body.");
    }

    private static void AssertOpacityTransition(Control control, TimeSpan expectedDuration)
    {
        var transition = Assert.Single(Assert.IsType<Transitions>(control.Transitions).OfType<DoubleTransition>());
        Assert.Equal(Visual.OpacityProperty, transition.Property);
        Assert.Equal(expectedDuration, transition.Duration);
        Assert.NotNull(transition.Easing);
    }
}
