using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkMello.Applicate.Desktop.Accessibility;
using MarkMello.Applicate.Desktop;
using MarkMello.Presentation.Accessibility;
using MarkMello.Applicate.Tests.Fakes;
using MarkMello.Domain;
using MarkMello.Presentation.ViewModels;
using MarkMello.Presentation.Views;
using Xunit;

namespace MarkMello.Applicate.Tests;

/// <summary>
/// The delimiter review sheet driven through the REAL Avalonia input pipeline — headless
/// Tab / Shift+Tab / Space / Escape routing against the shipped
/// <see cref="DocumentHealthReviewSheetView"/>, not against a re-implementation of it.
///
/// <para>The precedent and the reason: <c>ApplicateTocPanelKeyboardAccessibilityTests</c>'s
/// own header records that six presence-only tests on this codebase had already passed for
/// the wrong reason. <c>Assert.True(Focusable)</c> proves nothing about whether a reader
/// can actually reach a control.</para>
///
/// <para>The sheet is hosted in a bare <see cref="Window"/> beside one control OUTSIDE it,
/// which is what makes the focus-trap assertion mean anything: without an outside control
/// in the tab order, "Tab never leaves the card" is unfalsifiable. FluentTheme and this
/// repository's Controls.axaml are added for the test's lifetime because this assembly's
/// Application carries no styles at all — without them <c>CheckBox</c>, <c>Button</c> and
/// <c>ItemsControl</c> have no template, no container is realized, and every assertion
/// below would pass vacuously.</para>
///
/// <para>What these tests CANNOT observe: the sheet over the real WebView2's airspace, and
/// the window-level Enter that opens it from the banner popup. The headless platform has
/// no native child window and <c>ApplicateMainWindow</c> cannot be shown under it (its
/// status-hint Popup throws without an overlay layer). Those two are covered structurally
/// here and are named as GUI-verification items rather than claimed.</para>
/// </summary>
public sealed class DocumentHealthReviewSheetKeyboardTests
{
    private const string Fixture =
        "# Title\n\n\\[\nE = mc^2\n\\]\n\n## Two\n\n\\[\na = 1\nb = 2\n\\]\n\nEnd.\n";

    [Fact]
    public async Task SheetTakesFocusOnTheFirstRowCheckboxAndGivesItBackOnCancel()
    {
        await WithSheetAsync(wired =>
        {
            wired.Outside.Focus(NavigationMethod.Tab);
            Assert.True(wired.Outside.IsFocused, "Setup: the control outside the sheet must hold focus first.");

            Open(wired);

            // The reader's task here is to REVIEW. Landing on the primary action invites
            // pressing Enter through a document change they have not read, so the sheet
            // deliberately lands on the first row instead.
            var focused = Focused(wired);
            var checkBox = Assert.IsType<CheckBox>(focused);
            var row = Assert.IsType<DocumentHealthReviewRow>(checkBox.DataContext);
            Assert.Equal(3, row.LineNumber);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewRows[0].LineNumber, row.LineNumber);

            wired.ViewModel.CancelDocumentHealthReviewCommand.Execute(null);
            Pump();

            Assert.Same(wired.Outside, Focused(wired));
        });
    }

    [Fact]
    public async Task TabCyclesInsideTheCardAndNeverReachesTheDocument()
    {
        await WithSheetAsync(wired =>
        {
            wired.Outside.Focus(NavigationMethod.Tab);
            Open(wired);

            // Strictly document order, and the rows come before the actions: reviewing is
            // the content, deciding is the footer.
            var forward = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                forward.Add(FocusLabel(wired));
                PressTab(wired.Window);
            }

            Assert.Equal(
                ["row:3", "row:9", "DocumentHealthReviewCancelButton", "DocumentHealthReviewApplyButton", "DocumentHealthReviewCloseButton"],
                forward);

            // Five Tabs from the first row wrapped back to it: nothing in that cycle is the
            // control outside the card, which is the whole point of a modal focus trap.
            Assert.Equal("row:3", FocusLabel(wired));
            Assert.NotSame(wired.Outside, Focused(wired));

            var backward = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                PressTab(wired.Window, shift: true);
                backward.Add(FocusLabel(wired));
            }

            Assert.Equal(
                ["DocumentHealthReviewCloseButton", "DocumentHealthReviewApplyButton", "DocumentHealthReviewCancelButton", "row:9", "row:3"],
                backward);
        });
    }

    [Fact]
    public async Task EscapeCancelsFromInsideTheCardAndWritesNothing()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            var before = wired.ViewModel.EditorSession!.SourceText;

            wired.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            wired.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Pump();

            Assert.Equal(DocumentHealthReviewState.Closed, wired.ViewModel.DocumentHealthReviewState);
            Assert.Same(before, wired.ViewModel.EditorSession!.SourceText);
            Assert.False(wired.ViewModel.IsDirty);
        });
    }

    [Fact]
    public async Task SpaceTogglesTheFocusedRowAndTheCountOnTheApplyButtonFollows()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            Assert.Equal("Replace (2)", ApplyButton(wired).Content);

            // Platform default on a real CheckBox, asserted so it is not lost: the row's
            // whole selection story is reachable without a pointer.
            wired.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            wired.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Pump();

            Assert.False(wired.ViewModel.DocumentHealthReviewRows[0].IsIncluded);
            Assert.Equal("Replace (1)", ApplyButton(wired).Content);
            // IsEffectivelyEnabled, not IsEnabled: a command's CanExecute drives the
            // former (Avalonia routes it through IsEnabledCore) and leaves the latter true.
            // Asserting IsEnabled here passes whatever the command says, which is exactly
            // the presence-only shape this file exists to avoid.
            Assert.True(ApplyButton(wired).IsEffectivelyEnabled);

            PressTab(wired.Window);
            wired.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            wired.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Pump();

            Assert.Equal("Replace (0)", ApplyButton(wired).Content);
            // The sheet does not become a button that looks like it works and does nothing.
            Assert.False(ApplyButton(wired).IsEffectivelyEnabled);
        });
    }

    [Fact]
    public async Task RefusedAndNothingToDoStatesPlaceFocusOnTheActionThatSurvived()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);

            // The reader types while the sheet is open. The list is replaced in place, so a
            // keyboard user would otherwise be stranded on a checkbox that no longer exists.
            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();

            Assert.Equal(DocumentHealthReviewState.Stale, wired.ViewModel.DocumentHealthReviewState);
            Assert.Equal("DocumentHealthReviewRecheckButton", FocusLabel(wired));

            // Re-check against a buffer the reader already fixed themselves.
            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
            Pump();
            wired.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);
            Pump();

            Assert.Equal(DocumentHealthReviewState.Empty, wired.ViewModel.DocumentHealthReviewState);
            Assert.Equal("DocumentHealthReviewCloseActionButton", FocusLabel(wired));
        });
    }

    [Fact]
    public async Task StableSheetPeerAnnouncesEachTerminalReviewStateWithoutUsingFocus()
    {
        // This catches the missing peer Name property-change event. It would fail if the
        // state cards merely become visible, if a transient card owns LiveSetting, or if
        // a repeated stale transition emits a duplicate announcement.
        await WithSheetAsync(wired =>
        {
            Open(wired);

            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var nameChanges = new List<AutomationPropertyChangedEventArgs>();
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == AutomationElementIdentifiers.NameProperty)
                {
                    nameChanges.Add(e);
                }
            };

            Assert.Empty(nameChanges);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();

            var stale = Assert.Single(nameChanges);
            Assert.Same(AutomationElementIdentifiers.NameProperty, stale.Property);
            Assert.Equal(string.Empty, stale.OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewStaleLabel, stale.NewValue);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewStaleLabel, peer.GetName());
            Assert.Equal(AutomationLiveSetting.Polite, peer.GetLiveSetting());
            Assert.Equal("DocumentHealthReviewRecheckButton", FocusLabel(wired));

            // A second buffer mutation while stale leaves the state unchanged and must not
            // re-announce the same message.
            wired.ViewModel.EditorSession.ApplyInPlaceEditToBuffer(Fixture + "\ntyped again\n");
            Pump();
            Assert.Single(nameChanges);

            wired.ViewModel.EditorSession.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
            Pump();
            wired.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);
            Pump();

            Assert.Equal(2, nameChanges.Count);
            var empty = nameChanges[1];
            Assert.Same(AutomationElementIdentifiers.NameProperty, empty.Property);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewStaleLabel, empty.OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewEmptyLabel, empty.NewValue);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewEmptyLabel, peer.GetName());
            Assert.Equal("DocumentHealthReviewCloseActionButton", FocusLabel(wired));
        });
    }

    [Fact]
    public async Task DetachingAndRebindingAStaleSheetSilentlyResetsItsPeerBeforeNewAnnouncements()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var nameChanges = CollectNameChanges(peer);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            Assert.Single(nameChanges);

            wired.Host.Children.Remove(wired.Sheet);
            Pump();

            Assert.Equal(string.Empty, AutomationProperties.GetName(wired.Sheet));
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Single(nameChanges);

            var rebound = CreateReviewingViewModel();
            wired.Sheet.DataContext = rebound;
            wired.Host.Children.Add(wired.Sheet);
            Pump();

            Assert.True(wired.Sheet.IsVisible);
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Single(nameChanges);

            rebound.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped again\n");
            Pump();

            Assert.Equal(2, nameChanges.Count);
            Assert.Equal(string.Empty, nameChanges[1].OldValue);
            Assert.Equal(rebound.DocumentHealthReviewStaleLabel, nameChanges[1].NewValue);
            Assert.Equal("DocumentHealthReviewRecheckButton", FocusLabel(wired));

            rebound.EditorSession.ApplyInPlaceEditToBuffer(Fixture + "\ntyped twice\n");
            Pump();
            Assert.Equal(2, nameChanges.Count);

            rebound.EditorSession.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
            Pump();
            rebound.RecheckDocumentHealthReviewCommand.Execute(null);
            Pump();

            Assert.Equal(3, nameChanges.Count);
            Assert.Equal(rebound.DocumentHealthReviewStaleLabel, nameChanges[2].OldValue);
            Assert.Equal(rebound.DocumentHealthReviewEmptyLabel, nameChanges[2].NewValue);
            Assert.Equal("DocumentHealthReviewCloseActionButton", FocusLabel(wired));
        });
    }

    [Fact]
    public async Task ReplacingAVisibleStaleSheetViewModelSilentlyClearsTheOldPeerName()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var nameChanges = CollectNameChanges(peer);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            Assert.Single(nameChanges);

            var rebound = CreateReviewingViewModel();
            wired.Sheet.DataContext = rebound;
            Pump();

            Assert.True(wired.Sheet.IsVisible);
            Assert.Equal(string.Empty, AutomationProperties.GetName(wired.Sheet));
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Single(nameChanges);
        });
    }

    [Fact]
    public async Task PersistentBannerPeerRaisesNameChangesWhenItBecomesVisibleOrItsTextChanges()
    {
        await WithSheetAsync(wired =>
        {
            var banner = new Border();
            banner.Bind(
                Visual.IsVisibleProperty,
                new Binding(nameof(MainWindowViewModel.IsDocumentHealthBannerVisible)));
            wired.Host.Children.Add(banner);
            Pump();

            var owner = new DocumentHealthBannerLiveRegion(banner, wired.ViewModel);
            var peer = ControlAutomationPeer.CreatePeerForElement(banner);
            var nameChanges = CollectNameChanges(peer);

            wired.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
            Pump();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Empty(nameChanges);

            wired.ViewModel.AnalyzeCurrentDocumentHealth();
            Pump();
            Assert.Empty(nameChanges);

            wired.ViewModel.SelectRussianLanguageCommand.Execute(null);
            Pump();
            Assert.Empty(nameChanges);
            banner.UpdateLayout();

            var visible = Assert.Single(nameChanges);
            Assert.Equal(string.Empty, visible.OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthBannerText, visible.NewValue);
            Assert.Equal(wired.ViewModel.DocumentHealthBannerText, peer.GetName());

            wired.ViewModel.SelectEnglishLanguageCommand.Execute(null);
            Pump();

            Assert.Equal(2, nameChanges.Count);
            Assert.Equal(visible.NewValue, nameChanges[1].OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthBannerText, nameChanges[1].NewValue);

            owner.Synchronize();
            Assert.Equal(2, nameChanges.Count);

            wired.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
            Pump();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Equal(2, nameChanges.Count);

            wired.ViewModel.AnalyzeCurrentDocumentHealth();
            Pump();
            Assert.Equal(2, nameChanges.Count);
            wired.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
            Pump();
            banner.UpdateLayout();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Equal(2, nameChanges.Count);

            wired.ViewModel.AnalyzeCurrentDocumentHealth();
            Pump();
            banner.UpdateLayout();
            Assert.Equal(3, nameChanges.Count);
            Assert.Equal(string.Empty, nameChanges[2].OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthBannerText, nameChanges[2].NewValue);

            owner.Dispose();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Equal(3, nameChanges.Count);

            wired.ViewModel.SelectEnglishLanguageCommand.Execute(null);
            Pump();
            Assert.Equal(3, nameChanges.Count);
        });
    }

    [Fact]
    public async Task InjectedAnnouncementSinkReceivesTheBannerMessageWithoutManagedPeerEvent()
    {
        await WithSheetAsync(wired =>
        {
            var banner = new Border();
            wired.Host.Children.Add(banner);
            Pump();
            var sink = new RecordingAnnouncementSink();
            var gate = new LiveRegionAnnouncementGate(banner, sink, "test.activity");
            var peer = ControlAutomationPeer.CreatePeerForElement(banner);
            var changes = CollectNameChanges(peer);

            gate.Publish("announcement");
            banner.UpdateLayout();

            Assert.Equal([("announcement", "test.activity")], sink.Messages);
            Assert.Empty(changes);
        });
    }

    [Fact]
    public async Task BannerUsesTheInjectedWindowSinkExactlyOnceWithoutManagedPeerDuplicate()
    {
        await WithSheetAsync(wired =>
        {
            var banner = new Border();
            wired.Host.Children.Add(banner);
            Pump();
            var sink = new RecordingAnnouncementSink();
            using var owner = new DocumentHealthBannerLiveRegion(banner, wired.ViewModel, sink);
            var peer = ControlAutomationPeer.CreatePeerForElement(banner);
            var changes = CollectNameChanges(peer);

            owner.Synchronize();
            banner.UpdateLayout();
            owner.Synchronize();

            Assert.Equal(
                [(wired.ViewModel.DocumentHealthBannerText, "markmello.document-health.banner")],
                sink.Messages);
            Assert.Empty(changes);
        });
    }

    [Fact]
    public async Task AttachPopupDeliversFirstVisibleBannerWithoutManualOwnerLayout()
    {
        await WithSheetAsync(wired =>
        {
            var banner = new Border();
            var popup = new Avalonia.Controls.Primitives.Popup
            {
                PlacementTarget = wired.Host,
                Child = banner,
            };
            wired.Host.Children.Add(popup);
            Pump();
            popup.PropertyChanged += (_, change) =>
            {
                if (change.Property == Avalonia.Controls.Primitives.Popup.IsOpenProperty
                    && change.GetNewValue<bool>())
                {
                    // Deterministically widen the reported race: popup opening completes
                    // the owner's only materializing layout before AttachPopup continues.
                    banner.UpdateLayout();
                }
            };
            var sink = new RecordingAnnouncementSink();
            using var owner = new DocumentHealthBannerLiveRegion(
                banner,
                wired.ViewModel,
                sink);

            owner.AttachPopup(popup);

            Assert.Equal(
                [(wired.ViewModel.DocumentHealthBannerText, "markmello.document-health.banner")],
                sink.Messages);
        });
    }

    [Fact]
    public async Task VisibleBannerClosesAndClearsOnMinimizeThenPublishesCurrentTextOnceOnRestore()
    {
        await WithSheetAsync(wired =>
        {
            using var banner = BuildOwnedBanner(wired);
            var initialText = wired.ViewModel.DocumentHealthBannerText;
            Assert.True(banner.Popup.IsOpen);
            Assert.Equal([(initialText, DocumentHealthBannerLiveRegion.ActivityId)], banner.Sink.Messages);

            wired.Window.WindowState = WindowState.Minimized;
            Pump();

            Assert.False(banner.Popup.IsOpen);
            Assert.Single(banner.Sink.Messages);

            // Re-publishing the SAME text after restore proves minimization cleared the
            // announcement gate rather than merely hiding the popup shell.
            wired.Window.WindowState = WindowState.Normal;
            Pump();

            Assert.True(banner.Popup.IsOpen);
            Assert.Equal(2, banner.Sink.Messages.Count);
            Assert.Equal((initialText, DocumentHealthBannerLiveRegion.ActivityId), banner.Sink.Messages[1]);

            wired.Window.WindowState = WindowState.Minimized;
            Pump();
            wired.ViewModel.SelectRussianLanguageCommand.Execute(null);
            wired.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
            wired.ViewModel.AnalyzeCurrentDocumentHealth();
            Pump();

            Assert.False(banner.Popup.IsOpen);
            Assert.Equal(2, banner.Sink.Messages.Count);

            wired.Window.WindowState = WindowState.Normal;
            Pump();

            var currentText = wired.ViewModel.DocumentHealthBannerText;
            Assert.True(banner.Popup.IsOpen);
            Assert.Equal(3, banner.Sink.Messages.Count);
            Assert.Equal((currentText, DocumentHealthBannerLiveRegion.ActivityId), banner.Sink.Messages[2]);
            banner.Owner.Synchronize();
            Assert.Equal(3, banner.Sink.Messages.Count);
        });
    }

    [Fact]
    public async Task InitiallyMinimizedOwnerKeepsBannerClosedUntilRestore()
    {
        await WithSheetAsync(wired =>
        {
            wired.Window.WindowState = WindowState.Minimized;
            Pump();

            using var banner = BuildOwnedBanner(wired);

            Assert.False(banner.Popup.IsOpen);
            Assert.Empty(banner.Sink.Messages);

            wired.Window.WindowState = WindowState.Normal;
            Pump();

            Assert.True(banner.Popup.IsOpen);
            Assert.Equal(
                [(wired.ViewModel.DocumentHealthBannerText, DocumentHealthBannerLiveRegion.ActivityId)],
                banner.Sink.Messages);
        });
    }

    [Fact]
    public void OwnerDeactivationStillChangesOnlyNoticeTopmost()
    {
        var mainWindow = ReadRepositorySource(
            "src", "MarkMello.Applicate.Desktop", "ApplicateMainWindow.cs");
        var activationFollow = ExtractMethod(
            mainWindow,
            "private void InstallNoticePopupActivationFollow()");
        var lifecycleOwner = ReadRepositorySource(
            "src", "MarkMello.Applicate.Desktop", "Accessibility", "DocumentHealthBannerLiveRegion.cs");

        Assert.Contains("popup.Topmost = active", activationFollow, StringComparison.Ordinal);
        Assert.Contains("Deactivated +=", activationFollow, StringComparison.Ordinal);
        Assert.DoesNotContain("IsOpen", activationFollow, StringComparison.Ordinal);
        Assert.DoesNotContain("IsActive", lifecycleOwner, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisposedBannerUnsubscribesOwnerAndViewModelAndClosesPopup()
    {
        await WithSheetAsync(wired =>
        {
            var banner = BuildOwnedBanner(wired);
            Assert.True(banner.Popup.IsOpen);
            Assert.Single(banner.Sink.Messages);

            banner.Owner.Dispose();

            Assert.False(banner.Popup.IsOpen);
            wired.Window.WindowState = WindowState.Minimized;
            wired.ViewModel.SelectRussianLanguageCommand.Execute(null);
            wired.ViewModel.DismissDocumentHealthBannerCommand.Execute(null);
            wired.ViewModel.AnalyzeCurrentDocumentHealth();
            wired.Window.WindowState = WindowState.Normal;
            Pump();

            Assert.False(banner.Popup.IsOpen);
            Assert.Single(banner.Sink.Messages);
        });
    }

    [Fact]
    public void ApplicateMainWindowPassesItsOwnerWindowToTheBannerLifecycleOwner()
    {
        var source = ReadRepositorySource(
            "src", "MarkMello.Applicate.Desktop", "ApplicateMainWindow.cs");
        var install = ExtractMethod(
            source,
            "private void InstallDocumentHealthBannerOverlay(MainWindowViewModel viewModel)");

        Assert.Contains(
            "_documentHealthBannerLiveRegion.AttachPopup(_healthBannerPopup, this);",
            install,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SheetUsesTheInjectedWindowSinkForEachTerminalStateWithoutManagedPeerDuplicate()
    {
        await WithSheetAsync(wired =>
        {
            var sink = new RecordingAnnouncementSink();
            wired.Sheet.SetAccessibilityAnnouncementSink(sink);
            Open(wired);
            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var changes = CollectNameChanges(peer);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            wired.ViewModel.EditorSession.ApplyInPlaceEditToBuffer(Fixture + "\ntyped again\n");
            Pump();

            Assert.Equal(
                [(wired.ViewModel.DocumentHealthReviewStaleLabel, "markmello.document-health.review-sheet")],
                sink.Messages);
            Assert.Empty(changes);

            wired.ViewModel.EditorSession.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
            Pump();
            wired.ViewModel.RecheckDocumentHealthReviewCommand.Execute(null);
            Pump();

            Assert.Equal(2, sink.Messages.Count);
            Assert.Equal(
                (wired.ViewModel.DocumentHealthReviewEmptyLabel, "markmello.document-health.review-sheet"),
                sink.Messages[1]);
            Assert.Empty(changes);
        });
    }

    [Fact]
    public async Task CompositionInjectsTheSameWindowSinkIntoTheSingletonSheetAndBanner()
    {
        await WithSheetAsync(wired =>
        {
            var sink = new RecordingAnnouncementSink();
            var failures = new List<AccessibilityAnnouncementFailure>();
            using var composition = Assert.IsType<DocumentHealthAccessibilityComposition>(
                ApplicateMainWindow.CreateDocumentHealthAccessibilityComposition(
                    wired.Window,
                    sink,
                    failures.Add));

            var banner = new Border();
            wired.Host.Children.Add(banner);
            Pump();
            using var bannerOwner = composition.CreateBanner(banner, wired.ViewModel);
            var bannerChanges = CollectNameChanges(ControlAutomationPeer.CreatePeerForElement(banner));
            var sheetChanges = CollectNameChanges(ControlAutomationPeer.CreatePeerForElement(wired.Sheet));

            bannerOwner.Synchronize();
            banner.UpdateLayout();
            Open(wired);
            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();

            Assert.Equal(2, sink.Messages.Count);
            Assert.Equal(
                (wired.ViewModel.DocumentHealthBannerText, "markmello.document-health.banner"),
                sink.Messages[0]);
            Assert.Equal(
                (wired.ViewModel.DocumentHealthReviewStaleLabel, "markmello.document-health.review-sheet"),
                sink.Messages[1]);
            Assert.Empty(bannerChanges);
            Assert.Empty(sheetChanges);
            Assert.Empty(failures);
        });
    }

    [Fact]
    public async Task CompositionObservesOneFailedResultForTheBannerAndSheet()
    {
        await WithSheetAsync(wired =>
        {
            var sink = new RecordingAnnouncementSink
            {
                ResultFactory = (_, activityId) => AccessibilityAnnouncementResult.Failed(
                    new AccessibilityAnnouncementFailure(
                        "test-announcement-failed",
                        AccessibilityAnnouncementSeverity.Degraded,
                        activityId,
                        new InvalidOperationException("forced failure"))),
            };
            var failures = new List<AccessibilityAnnouncementFailure>();
            using var composition = Assert.IsType<DocumentHealthAccessibilityComposition>(
                ApplicateMainWindow.CreateDocumentHealthAccessibilityComposition(
                    wired.Window,
                    sink,
                    failures.Add));

            var banner = new Border();
            wired.Host.Children.Add(banner);
            Pump();
            using var bannerOwner = composition.CreateBanner(banner, wired.ViewModel);

            bannerOwner.Synchronize();
            banner.UpdateLayout();
            Open(wired);
            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();

            Assert.Equal(2, failures.Count);
            Assert.Equal("markmello.document-health.banner", failures[0].ActivityId);
            Assert.Equal("markmello.document-health.review-sheet", failures[1].ActivityId);
            Assert.All(failures, failure =>
            {
                Assert.Equal("test-announcement-failed", failure.FailureId);
                Assert.Equal(AccessibilityAnnouncementSeverity.Degraded, failure.Severity);
            });
            Assert.Equal(2, sink.Messages.Count);
        });
    }

    [Fact]
    public async Task ThrowingFailureObserverDoesNotEscapeOrRepeatTheAnnouncement()
    {
        await WithSheetAsync(wired =>
        {
            var failure = new AccessibilityAnnouncementFailure(
                "test-announcement-failed",
                AccessibilityAnnouncementSeverity.Degraded,
                "test.activity");
            var sink = new RecordingAnnouncementSink
            {
                ResultFactory = (_, _) => AccessibilityAnnouncementResult.Failed(failure),
            };
            var gate = new LiveRegionAnnouncementGate(
                wired.Sheet,
                sink,
                "test.activity",
                _ => throw new InvalidOperationException("observer failed"));

            var escaped = Record.Exception(() =>
            {
                gate.Publish("announcement");
                wired.Sheet.UpdateLayout();
            });

            Assert.Null(escaped);
            Assert.Single(sink.Messages);
        });
    }

    [Fact]
    public async Task DeferredAnnouncementFailureIsObservedExactlyOnce()
    {
        await WithSheetAsync(wired =>
        {
            var failure = new AccessibilityAnnouncementFailure(
                "test-announcement-failed",
                AccessibilityAnnouncementSeverity.Degraded,
                "test.deferred");
            var sink = new RecordingAnnouncementSink
            {
                ResultFactory = (_, _) => AccessibilityAnnouncementResult.Failed(failure),
            };
            var failures = new List<AccessibilityAnnouncementFailure>();
            var owner = new Border();
            wired.Host.Children.Add(owner);
            var gate = new LiveRegionAnnouncementGate(
                owner,
                sink,
                "test.deferred",
                failures.Add);

            var pending = gate.Publish("deferred announcement");
            Assert.True(pending.Succeeded);
            Assert.Empty(failures);

            owner.UpdateLayout();
            owner.UpdateLayout();

            Assert.Single(failures);
            Assert.Same(failure, failures[0]);
            Assert.Single(sink.Messages);
        });
    }

    [Fact]
    public async Task MaterializedAnnouncementReturnsAndObservesTheSameFailureExactlyOnce()
    {
        await WithSheetAsync(wired =>
        {
            var sink = new RecordingAnnouncementSink();
            var failures = new List<AccessibilityAnnouncementFailure>();
            var owner = new Border();
            wired.Host.Children.Add(owner);
            var gate = new LiveRegionAnnouncementGate(
                owner,
                sink,
                "test.immediate",
                failures.Add);

            gate.Publish("materialize");
            owner.UpdateLayout();
            Assert.Empty(failures);

            var failure = new AccessibilityAnnouncementFailure(
                "test-announcement-failed",
                AccessibilityAnnouncementSeverity.Degraded,
                "test.immediate");
            sink.ResultFactory = (_, _) => AccessibilityAnnouncementResult.Failed(failure);

            var result = gate.Publish("immediate failure");

            Assert.False(result.Succeeded);
            Assert.Same(failure, result.Failure);
            Assert.Single(failures);
            Assert.Same(failure, failures[0]);
            Assert.Equal(2, sink.Messages.Count);
        });
    }

    [Fact]
    public async Task CompositionRefusesMissingOrAmbiguousReviewSheetRoots()
    {
        await WithSheetAsync(wired =>
        {
            var sink = new RecordingAnnouncementSink();
            using var composition = new DocumentHealthAccessibilityComposition(sink);
            var emptyRoot = new Panel();
            Assert.False(composition.TryAttachSheet(emptyRoot));

            var duplicate = new DocumentHealthReviewSheetView
            {
                DataContext = wired.ViewModel,
                IsVisible = false,
            };
            wired.Host.Children.Add(duplicate);
            Pump();

            Assert.False(composition.TryAttachSheet(wired.Window));
            Assert.Empty(sink.Messages);
        });
    }

    [Fact]
    public async Task StaleSheetUpdatesItsStablePeerForTheCurrentLanguageWithoutMovingFocus()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var nameChanges = CollectNameChanges(peer);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            Assert.Single(nameChanges);
            Assert.Equal("DocumentHealthReviewRecheckButton", FocusLabel(wired));

            wired.ViewModel.SelectRussianLanguageCommand.Execute(null);
            Pump();

            Assert.Equal(2, nameChanges.Count);
            Assert.Equal(nameChanges[0].NewValue, nameChanges[1].OldValue);
            Assert.Equal(wired.ViewModel.DocumentHealthReviewStaleLabel, nameChanges[1].NewValue);
            Assert.Equal("DocumentHealthReviewRecheckButton", FocusLabel(wired));

            wired.Sheet.SynchronizeLiveRegionAnnouncement();
            Assert.Equal(2, nameChanges.Count);
        });
    }

    [Fact]
    public async Task DirectEmptyEntryAndTerminalCloseAnnounceOnlyTheStateMessage()
    {
        await WithSheetAsync(wired =>
        {
            var empty = CreateEmptyReviewViewModel();
            var sheet = new DocumentHealthReviewSheetView { DataContext = empty, IsVisible = false };
            wired.Host.Children.Add(sheet);
            Pump();

            var peer = ControlAutomationPeer.CreatePeerForElement(sheet);
            var nameChanges = CollectNameChanges(peer);
            sheet.IsVisible = true;
            Assert.Empty(nameChanges);
            empty.SelectRussianLanguageCommand.Execute(null);
            Assert.Empty(nameChanges);
            Pump();

            var announced = Assert.Single(nameChanges);
            Assert.Equal(string.Empty, announced.OldValue);
            Assert.Equal(empty.DocumentHealthReviewEmptyLabel, announced.NewValue);
            Assert.Equal(empty.DocumentHealthReviewEmptyLabel, peer.GetName());
            sheet.UpdateLayout();
            Assert.Single(nameChanges);

            empty.CancelDocumentHealthReviewCommand.Execute(null);
            Pump();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Single(nameChanges);
        });
    }

    [Fact]
    public async Task PendingEmptySheetAnnouncementIsCancelledByHideDetachOrViewModelEnd()
    {
        await WithSheetAsync(wired =>
        {
            var empty = CreateEmptyReviewViewModel();
            var sheet = new DocumentHealthReviewSheetView { DataContext = empty, IsVisible = false };
            wired.Host.Children.Add(sheet);
            Pump();
            var peer = ControlAutomationPeer.CreatePeerForElement(sheet);
            var changes = CollectNameChanges(peer);

            sheet.IsVisible = true;
            Assert.Empty(changes);
            sheet.IsVisible = false;
            sheet.UpdateLayout();
            Assert.Empty(changes);
            Assert.Equal(string.Empty, peer.GetName());

            sheet.IsVisible = true;
            Assert.Empty(changes);
            wired.Host.Children.Remove(sheet);
            sheet.UpdateLayout();
            Assert.Empty(changes);
            Assert.Equal(string.Empty, peer.GetName());

            var replacement = new DocumentHealthReviewSheetView { DataContext = empty, IsVisible = false };
            wired.Host.Children.Add(replacement);
            Pump();
            var replacementPeer = ControlAutomationPeer.CreatePeerForElement(replacement);
            var replacementChanges = CollectNameChanges(replacementPeer);
            replacement.IsVisible = true;
            Assert.Empty(replacementChanges);
            replacement.DataContext = null;
            replacement.UpdateLayout();
            Assert.Empty(replacementChanges);
            Assert.Equal(string.Empty, replacementPeer.GetName());
        });
    }

    [Fact]
    public async Task RowCheckboxToggleAndStaleCloseDoNotRaiseLiveRegionNameChanges()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            var peer = ControlAutomationPeer.CreatePeerForElement(wired.Sheet);
            var nameChanges = CollectNameChanges(peer);

            wired.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            wired.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Pump();
            Assert.Empty(nameChanges);

            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            Assert.Single(nameChanges);

            wired.ViewModel.CancelDocumentHealthReviewCommand.Execute(null);
            Pump();
            Assert.Equal(string.Empty, peer.GetName());
            Assert.Single(nameChanges);
        });
    }

    [Fact]
    public async Task EscapeCancelsFromTheRefusedStateToo()
    {
        await WithSheetAsync(wired =>
        {
            wired.Outside.Focus(NavigationMethod.Tab);
            Open(wired);
            wired.ViewModel.EditorSession!.ApplyInPlaceEditToBuffer(Fixture + "\ntyped\n");
            Pump();
            Assert.Equal(DocumentHealthReviewState.Stale, wired.ViewModel.DocumentHealthReviewState);

            // "Escapable from every open state" is the half of WCAG 2.1.2 a focus trap can
            // fail silently: the handler carries no state condition, but a key that is
            // never pressed in that state proves nothing about it.
            var buffer = wired.ViewModel.EditorSession!.SourceText;
            wired.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            wired.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Pump();

            Assert.Equal(DocumentHealthReviewState.Closed, wired.ViewModel.DocumentHealthReviewState);
            Assert.Same(buffer, wired.ViewModel.EditorSession!.SourceText);
            Assert.Same(wired.Outside, Focused(wired));
        });
    }

    [Fact]
    public async Task EveryRowCheckboxIsNamedAndTheSourceLinesAroundItAreNotAnnounced()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);

            var checkBoxes = wired.Sheet.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(2, checkBoxes.Length);

            foreach (var box in checkBoxes)
            {
                var row = Assert.IsType<DocumentHealthReviewRow>(box.DataContext);
                // Read back through the peer, which is what the UIA bridge queries — not
                // through the attached property the template just wrote.
                var name = ControlAutomationPeer.CreatePeerForElement(box).GetName();
                Assert.Contains(row.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), name, StringComparison.Ordinal);
                Assert.Contains("Apply the source replacement shown", name, StringComparison.Ordinal);
            }

            // The before/after columns and the elided-body line carry their meaning inside
            // the row's named container; announcing them again would make a screen-reader
            // user walk source lines to learn what one sentence already told them.
            var scrim = wired.Sheet.FindControl<Grid>("DocumentHealthReviewScrim")!;
            Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(scrim));

            foreach (var box in checkBoxes)
            {
                var rowColumn = ((Visual)box.Parent!).GetVisualChildren().OfType<StackPanel>().First();
                Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(rowColumn));
                Assert.False(
                    ControlAutomationPeer.CreatePeerForElement(rowColumn).IsControlElement(),
                    "A Raw element must drop out of the UIA control view, or the row's source lines are announced twice.");
            }
        });
    }

    [Fact]
    public async Task ApplyFromTheSheetLeavesTheFormulasRenderableAndTheFileUntouched()
    {
        await WithSheetAsync(wired =>
        {
            Open(wired);
            ApplyButton(wired).Command!.Execute(ApplyButton(wired).CommandParameter);
            Pump();

            Assert.Equal(DocumentHealthReviewState.Closed, wired.ViewModel.DocumentHealthReviewState);
            Assert.False(wired.Sheet.IsVisible);
            Assert.Contains("$$\nE = mc^2\n$$", wired.ViewModel.EditorSession!.SourceText, StringComparison.Ordinal);
            Assert.True(wired.ViewModel.IsDirty);
        });
    }

    // ---- Structural guards for the surfaces headless cannot drive -----------------------

    [Fact]
    public void TheSheetIsHostedInMainWindowBoundToTheOpenPredicate()
    {
        var mainWindow = ReadRepositorySource("src", "MarkMello.Presentation", "Views", "MainWindow.axaml");

        Assert.Contains(
            "<views:DocumentHealthReviewSheetView IsVisible=\"{Binding IsDocumentHealthReviewOpen}\" />",
            mainWindow,
            StringComparison.Ordinal);

        // The sheet must sit BEFORE the dirty prompt in the panel's child order: if both are
        // ever open, the prompt is the one that has to be reachable.
        var sheetAt = mainWindow.IndexOf("<views:DocumentHealthReviewSheetView", StringComparison.Ordinal);
        var promptAt = mainWindow.IndexOf("IsVisible=\"{Binding IsDirtyPromptOpen}\"", StringComparison.Ordinal);
        Assert.True(sheetAt > 0 && promptAt > sheetAt);
    }

    [Fact]
    public void TheAirspaceOwnerParksTheWebViewForOneModalPredicateAndNoOther()
    {
        var view = ReadRepositorySource(
            "src", "MarkMello.Applicate.Desktop", "Views", "ApplicateWebMarkdownDocumentView.cs");

        // ONE owner for "park the native child window so an in-tree modal can be seen".
        // A second tracker keyed to a second modal is the failure the notice-popup owner's
        // own remarks already name.
        Assert.Contains(
            "_mainWindowViewModel?.IsWebViewOccludingModalOpen == true",
            view,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_hiddenForPrompt", view, StringComparison.Ordinal);
        Assert.DoesNotContain("IsDirtyPromptOpen", view, StringComparison.Ordinal);
        Assert.Single(
            System.Text.RegularExpressions.Regex.Matches(view, @"private void SyncWebViewAirspaceVisibility\(\)"));
    }

    [Fact]
    public void TheBannerGainsOneButtonAndTheEnterHandlerMirrorsTheEscapeGuards()
    {
        var window = ReadRepositorySource("src", "MarkMello.Applicate.Desktop", "ApplicateMainWindow.cs");

        // The whole banner-side diff: one button, before dismiss, bound to the open command.
        Assert.Contains("summaryRight.Children.Add(reviewButton);", window, StringComparison.Ordinal);
        Assert.Contains(
            "B(nameof(MainWindowViewModel.OpenDocumentHealthReviewCommand))",
            window,
            StringComparison.Ordinal);
        var reviewAt = window.IndexOf("summaryRight.Children.Add(reviewButton);", StringComparison.Ordinal);
        var dismissAt = window.IndexOf("summaryRight.Children.Add(dismissButton);", StringComparison.Ordinal);
        Assert.True(reviewAt > 0 && dismissAt > reviewAt);

        // The banner popup is non-focusable, so its buttons are not in the tab order. Enter
        // is the keyboard path, and each of its guard clauses is separately load bearing.
        var enter = ExtractMethod(window, "private void InstallDocumentHealthReviewEnter(MainWindowViewModel viewModel)");
        foreach (var clause in new[]
        {
            "e.Key != Key.Enter",
            "!viewModel.IsDocumentHealthBannerVisible",
            "viewModel.IsDirtyPromptOpen",
            "viewModel.IsDocumentHealthReviewOpen",
            "viewModel.HasOpenOverlay",
            "viewModel.IsEditMode",
        })
        {
            Assert.Contains(clause, enter, StringComparison.Ordinal);
        }

        Assert.Contains("InstallDocumentHealthReviewEnter(viewModel);", window, StringComparison.Ordinal);

        // ...and the banner's own Escape now yields to the sheet, so one key never both
        // cancels the sheet and dismisses the banner underneath it.
        var escape = ExtractMethod(window, "private void InstallDocumentHealthBannerEscape(MainWindowViewModel viewModel)");
        Assert.Contains("viewModel.IsDocumentHealthReviewOpen", escape, StringComparison.Ordinal);
    }

    // ---- Wiring ---------------------------------------------------------------------------

    private static async Task WithSheetAsync(Action<WiredSheet> body)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            var app = Avalonia.Application.Current!;
            var fluent = new FluentTheme();
            var controls = new StyleInclude(new Uri("avares://MarkMello.Presentation/"))
            {
                Source = new Uri("avares://MarkMello.Presentation/Themes/Controls.axaml"),
            };
            app.Styles.Add(fluent);
            app.Styles.Add(controls);
            try
            {
                var wired = BuildWiredSheet();
                try
                {
                    body(wired);
                }
                finally
                {
                    wired.Window.Close();
                }
            }
            finally
            {
                app.Styles.Remove(controls);
                app.Styles.Remove(fluent);
            }
        }, CancellationToken.None);
    }

    private static WiredSheet BuildWiredSheet()
    {
        var viewModel = MinimalMainWindowViewModelFactory.Create();
        viewModel.Document = new MarkdownSource("review.md", "review.md", Fixture);
        viewModel.AnalyzeCurrentDocumentHealth();
        Assert.True(viewModel.IsDocumentHealthBannerVisible, "Setup: the fixture must raise the banner.");

        var sheet = new DocumentHealthReviewSheetView { DataContext = viewModel };
        // The same binding MainWindow.axaml applies, asserted separately by
        // TheSheetIsHostedInMainWindowBoundToTheOpenPredicate.
        sheet.Bind(Visual.IsVisibleProperty, new Binding(nameof(MainWindowViewModel.IsDocumentHealthReviewOpen)));

        var outside = new Button { Content = "outside the card" };
        var host = new Panel();
        host.Children.Add(outside);
        host.Children.Add(sheet);

        var window = new Window { Content = host, Width = 900, Height = 700 };
        window.Show();
        Pump();

        return new WiredSheet(window, viewModel, sheet, outside, host);
    }

    private static MainWindowViewModel CreateReviewingViewModel()
    {
        var viewModel = MinimalMainWindowViewModelFactory.Create();
        viewModel.Document = new MarkdownSource("review.md", "review.md", Fixture);
        viewModel.AnalyzeCurrentDocumentHealth();
        Assert.True(viewModel.IsDocumentHealthBannerVisible, "Setup: the rebound fixture must raise the banner.");
        viewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Assert.Equal(DocumentHealthReviewState.Reviewing, viewModel.DocumentHealthReviewState);
        return viewModel;
    }

    private static MainWindowViewModel CreateEmptyReviewViewModel()
    {
        var viewModel = CreateReviewingViewModel();
        viewModel.EditorSession!.ApplyInPlaceEditToBuffer("# Title\n\n$$\nE = mc^2\n$$\n");
        viewModel.RecheckDocumentHealthReviewCommand.Execute(null);
        Assert.Equal(DocumentHealthReviewState.Empty, viewModel.DocumentHealthReviewState);
        return viewModel;
    }

    private static void Open(WiredSheet wired)
    {
        wired.ViewModel.OpenDocumentHealthReviewCommand.Execute(null);
        Pump();
        Assert.True(wired.Sheet.IsVisible, "Setup: opening the sheet must make it visible.");
    }

    private static Button ApplyButton(WiredSheet wired)
        => wired.Sheet.FindControl<Button>("DocumentHealthReviewApplyButton")!;

    private static Control? Focused(WiredSheet wired)
        => wired.Window.FocusManager?.GetFocusedElement() as Control;

    private static string FocusLabel(WiredSheet wired)
    {
        var focused = Focused(wired);
        if (focused is null)
        {
            return "<null>";
        }

        if (focused.DataContext is DocumentHealthReviewRow row && focused is CheckBox)
        {
            return $"row:{row.LineNumber}";
        }

        return string.IsNullOrEmpty(focused.Name) ? focused.GetType().Name : focused.Name;
    }

    private static void PressTab(Window window, bool shift = false)
    {
        var modifiers = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
        window.KeyPress(Key.Tab, modifiers, PhysicalKey.Tab, null);
        window.KeyRelease(Key.Tab, modifiers, PhysicalKey.Tab, null);
    }

    // The row containers are realized across TWO layout passes: the first builds the
    // ItemsPresenter, the second the checkboxes. Mirrors the loop
    // HeadlessWindowExtensions runs around every simulated input call.
    private static void Pump()
    {
        for (var i = 0; i < 10; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static OwnedBanner BuildOwnedBanner(WiredSheet wired)
    {
        var banner = new Border();
        var popup = new Avalonia.Controls.Primitives.Popup
        {
            PlacementTarget = wired.Host,
            Child = banner,
        };
        wired.Host.Children.Add(popup);
        Pump();

        var sink = new RecordingAnnouncementSink();
        var owner = new DocumentHealthBannerLiveRegion(banner, wired.ViewModel, sink);
        owner.AttachPopup(popup);
        Pump();
        return new OwnedBanner(owner, popup, sink);
    }

    private static List<AutomationPropertyChangedEventArgs> CollectNameChanges(AutomationPeer peer)
    {
        var changes = new List<AutomationPropertyChangedEventArgs>();
        peer.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutomationElementIdentifiers.NameProperty)
            {
                changes.Add(e);
            }
        };
        return changes;
    }

    private sealed class RecordingAnnouncementSink : IAccessibilityAnnouncementSink
    {
        public List<(string Message, string ActivityId)> Messages { get; } = [];

        public Func<string, string, AccessibilityAnnouncementResult> ResultFactory { get; set; }
            = (_, _) => AccessibilityAnnouncementResult.Success();

        public AccessibilityAnnouncementResult Announce(string message, string activityId)
        {
            Messages.Add((message, activityId));
            return ResultFactory(message, activityId);
        }
    }

    private static string ReadRepositorySource(params string[] relativeParts)
    {
        var parts = new List<string> { AppContext.BaseDirectory, "..", "..", "..", "..", ".." };
        parts.AddRange(relativeParts);
        return System.IO.File.ReadAllText(System.IO.Path.Combine(parts.ToArray()));
    }

    private static string ExtractMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method not found: {signature}");
        var open = source.IndexOf('{', start);
        Assert.True(open > start, $"Method body not found: {signature}");

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                depth++;
            }
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[start..(i + 1)];
                }
            }
        }

        throw new InvalidOperationException($"Unbalanced braces after: {signature}");
    }

    private sealed record WiredSheet(
        Window Window,
        MainWindowViewModel ViewModel,
        DocumentHealthReviewSheetView Sheet,
        Button Outside,
        Panel Host);

    private sealed record OwnedBanner(
        DocumentHealthBannerLiveRegion Owner,
        Avalonia.Controls.Primitives.Popup Popup,
        RecordingAnnouncementSink Sink) : IDisposable
    {
        public void Dispose() => Owner.Dispose();
    }
}
