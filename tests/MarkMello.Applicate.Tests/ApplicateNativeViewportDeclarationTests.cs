using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.VisualTree;
using MarkMello.Applicate.Desktop.Rendering;
using MarkMello.Applicate.Desktop.Views;
using Xunit;

namespace MarkMello.Applicate.Tests;

/// <summary>
/// Component C2 of decision
/// <c>work-items/decisions/2026-08-10-webview2-native-geometry-ownership.md</c>:
/// the host declares one target viewport geometry so the document is built at
/// the geometry it will be revealed at.
///
/// The Avalonia premises this rests on are EXECUTED here rather than recalled:
/// that an invisible slot's container keeps arranging, that the container's
/// arrangement minus the slot's Margin is exactly what the slot arranges to,
/// that the container still raises Bounds changes while the slot is invisible,
/// and that IsEffectivelyVisible flips synchronously with the slot's IsVisible.
/// If any of them stops holding in a future Avalonia, this file fails rather
/// than the fix silently going inert.
/// </summary>
public sealed class ApplicateNativeViewportDeclarationTests
{
    private const double ScrollBarGutter = ApplicateDocumentLayout.DefaultScrollBarSize;

    [Fact]
    public void DeclaredViewportSubtractsTheSlotMarginFromTheContainer()
    {
        // The 2026-08-10 measurement: container 1177.6 x 1126.4 against the
        // arranged wrapper's 1165.6 x 1126.4 — height exact, width differing by
        // exactly the 12.0 dip scrollbar gutter.
        Assert.True(ApplicateWebMarkdownDocumentView.TryCalculateDeclaredViewportDips(
            new Rect(0, 0, 1177.6, 1126.4),
            new Thickness(0, 0, ScrollBarGutter, 0),
            out var dips));

        Assert.Equal(1165.6, dips.Width, 3);
        Assert.Equal(1126.4, dips.Height, 3);
    }

    [Theory]
    // Degenerate containers must not produce a declaration: every one of these
    // would size the viewport worse than leaving the shipped path alone.
    [InlineData(0, 0, 0)]
    [InlineData(12, 1126.4, 0)]      // container exactly the gutter -> zero width
    [InlineData(8, 1126.4, 0)]       // container narrower than the gutter -> negative
    [InlineData(1177.6, 0, 0)]
    [InlineData(double.NaN, 1126.4, 0)]
    [InlineData(double.PositiveInfinity, 1126.4, 0)]
    public void DegenerateContainerGeometryDeclaresNothing(double width, double height, double _)
    {
        Assert.False(ApplicateWebMarkdownDocumentView.TryCalculateDeclaredViewportDips(
            new Rect(0, 0, width, height),
            new Thickness(0, 0, ScrollBarGutter, 0),
            out var dips));

        Assert.Equal(default, dips);
    }

    [Fact]
    public async Task ContainerKeepsArrangingAndRaisingBoundsWhileTheSlotIsInvisible()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            // The shape of ApplicateViewerView's document layer: a Grid that
            // carries an explicit Width and stretches vertically, holding a
            // Panel slot whose right Margin is the scrollbar gutter.
            var slot = new Panel { Margin = new Thickness(0, 0, ScrollBarGutter, 0) };
            var probe = new Border();
            slot.Children.Add(probe);

            var container = new Grid { Width = 1177.6 };
            container.Children.Add(slot);

            var window = new Window { Content = container, Width = 1660, Height = 1200 };
            window.Show();
            container.UpdateLayout();

            // Baseline: visible, so Avalonia arranges the slot. This is the
            // measurement the declaration rule has to reproduce.
            var arrangedWhileVisible = slot.Bounds.Size;
            Assert.True(ApplicateWebMarkdownDocumentView.TryCalculateDeclaredViewportDips(
                container.Bounds,
                slot.Margin,
                out var declaredWhileVisible));
            Assert.Equal(arrangedWhileVisible.Width, declaredWhileVisible.Width, 3);
            Assert.Equal(arrangedWhileVisible.Height, declaredWhileVisible.Height, 3);
            Assert.Equal(container.Bounds.Width - ScrollBarGutter, arrangedWhileVisible.Width, 3);

            // Now the document-build window: the slot goes invisible.
            var containerBoundsEvents = new List<Rect>();
            container.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.BoundsProperty)
                {
                    containerBoundsEvents.Add(container.Bounds);
                }
            };

            slot.IsVisible = false;

            // PREMISE 1 — IsEffectivelyVisible flips synchronously for the
            // descendant, with no layout pass in between. This is the condition
            // the declaration uses to know Avalonia has abdicated the geometry.
            Assert.False(probe.IsEffectivelyVisible);

            container.UpdateLayout();
            var slotBoundsWhileInvisible = slot.Bounds.Size;

            // PREMISE 2 — the container re-arranges while the slot is
            // invisible. This models the TOC opening mid-startup (1658.4 ->
            // 1177.6 was measured with the slot still invisible).
            container.Width = 1658.4;
            container.UpdateLayout();

            // NB the assertions below read container.Bounds, never the
            // requested Width. UseLayoutRounding snaps the arrangement to whole
            // DEVICE pixels, so a fractional Width is only preserved when it is
            // already device-pixel aligned (1177.6 dips is exactly 1472 px at
            // dpr 1.25 — which is why the 2026-08-10 runtime measurement shows
            // fractions and this headless run at scaling 1.0 shows 1659). The
            // declaration rule consumes the arranged Bounds for exactly this
            // reason; asserting against the request would encode the bug.
            Assert.Contains(containerBoundsEvents, r => r.Width > 1600);
            var containerWidthAfterReArrange = container.Bounds.Width;
            Assert.True(containerWidthAfterReArrange > 1600);

            // PREMISE 3 — and the slot itself does NOT follow: its Bounds stay
            // stale, which is exactly why the container is the source of truth
            // and the slot is not.
            Assert.Equal(slotBoundsWhileInvisible.Width, slot.Bounds.Width, 3);

            // The declaration tracks the container through that re-arrangement.
            Assert.True(ApplicateWebMarkdownDocumentView.TryCalculateDeclaredViewportDips(
                container.Bounds,
                slot.Margin,
                out var declaredAfterReArrange));
            Assert.Equal(containerWidthAfterReArrange - ScrollBarGutter, declaredAfterReArrange.Width, 3);

            // And when the slot is revealed, Avalonia arranges it to exactly
            // what was declared — build geometry == reveal geometry.
            slot.IsVisible = true;
            container.UpdateLayout();
            Assert.Equal(declaredAfterReArrange.Width, slot.Bounds.Width, 3);
            Assert.Equal(declaredAfterReArrange.Height, slot.Bounds.Height, 3);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TheViewResolvesItsSlotAndContainerThroughTheVisualTree()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            // The declaration finds its source by walking parent -> grandparent
            // from the view itself, so neither consumer has to know about it.
            // This asserts the walk lands on the slot and the container for the
            // exact parenting the shared host performs (target.Children.Add).
            var child = new Border();
            var slot = new Panel { Margin = new Thickness(0, 0, ScrollBarGutter, 0) };
            slot.Children.Add(child);
            var container = new Grid { Width = 900 };
            container.Children.Add(slot);
            var window = new Window { Content = container, Width = 1000, Height = 800 };
            window.Show();
            container.UpdateLayout();

            Assert.Same(slot, child.GetVisualParent());
            Assert.Same(container, slot.GetVisualParent());
            Assert.Equal(ScrollBarGutter, ((Layoutable)child.GetVisualParent()!).Margin.Right);

            window.Close();
        }, CancellationToken.None);
    }

    private sealed class AttachOrderProbe : Control
    {
        public int AttachedCount { get; private set; }

        public bool? SlotVisibleAtAttach { get; private set; }

        public Layoutable? Slot { get; set; }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            AttachedCount++;
            SlotVisibleAtAttach ??= Slot?.IsVisible;
        }
    }

    [Fact]
    public async Task TheViewIsAttachedBeforeTheHostHidesTheSlot()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            // Reproduces ApplicateSharedWebViewHost.AttachTo's exact ordering:
            // the view is added to the slot inside the reparent scope, and only
            // afterwards does HostAttachCompleted set the slot invisible
            // (ApplicateAirspaceCompositor.OnAttachCompleted:
            // e.Target.IsVisible = e.HasEverCommitted, false on cold start).
            //
            // The declaration subscribes from OnAttachedToVisualTree. If that
            // fired only on a LATER layout pass, the subscription would miss the
            // slot's IsVisible=false edge and the declaration would depend
            // entirely on the container happening to change size afterwards —
            // which on a startup where the TOC is already open never happens.
            var slot = new Panel { Margin = new Thickness(0, 0, ScrollBarGutter, 0) };
            var container = new Grid { Width = 1177.6 };
            container.Children.Add(slot);
            var window = new Window { Content = container, Width = 1660, Height = 1200 };
            window.Show();
            container.UpdateLayout();

            var view = new AttachOrderProbe { Slot = slot };
            slot.Children.Add(view);

            Assert.Equal(1, view.AttachedCount);
            Assert.True(
                view.SlotVisibleAtAttach,
                "the view must attach while the slot is still visible, i.e. BEFORE the host hides it");

            slot.IsVisible = false;

            // The edge the declaration needs must therefore still be ahead of
            // the subscription, not behind it.
            Assert.False(view.IsEffectivelyVisible);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public void DeclarationIsEnabledByDefaultAndOnUnknownValues()
    {
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: null));
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: ""));
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: "  "));
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: "1"));
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: "yes"));
        Assert.True(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue: "banana"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("FALSE")]
    [InlineData("no")]
    [InlineData(" off ")]
    public void DeclarationOptsOutOnTheFourFalseForms(string envValue)
        => Assert.False(ApplicateNativeViewportDeclarationMode.ReadFromEnvironment(envValue));
}
