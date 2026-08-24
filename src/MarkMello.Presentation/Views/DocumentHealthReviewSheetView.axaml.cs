using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using MarkMello.Presentation.Accessibility;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Views;

/// <summary>
/// The delimiter review sheet's own focus behaviour, which is the exact INVERSE of the
/// health banner's.
///
/// <para>The banner is a status message (WCAG 2.2 AA, 4.1.3): it appears because the
/// reader opened a document, so it must never take focus, and its popup's
/// <c>Focusable = false</c> is load bearing. This sheet is a dialog: it appears because
/// the reader asked for it, so it must take focus on open, keep it while open, and give it
/// back on close. One surface cannot be both, which is why these are two surfaces.</para>
///
/// <para>Focus arrives on the FIRST ROW'S CHECKBOX, not on the primary action. The
/// reader's task here is to review; landing on <c>Replace</c> invites pressing
/// <c>Enter</c> through a document change they have not read. <c>Escape</c> and
/// <c>Cancel</c> are the escapable half of the focus trap (WCAG 2.1.2) and are reachable
/// from every open state.</para>
///
/// <para>Nothing here is deferred, timed, or polled: the sheet's visibility change and the
/// view model's own state changes are the only triggers, and the layout pass they need is
/// forced synchronously rather than posted.</para>
/// </summary>
public partial class DocumentHealthReviewSheetView : UserControl
{
    private const string AccessibilityActivityId = "markmello.document-health.review-sheet";

    private MainWindowViewModel? _viewModel;

    /// <summary>
    /// Whatever held focus when the sheet opened, so closing can give it back. Null while
    /// the sheet is closed, which is also what makes the capture happen once per open
    /// rather than on every state change inside one.
    /// </summary>
    private IInputElement? _focusBeforeOpen;

    /// <summary>
    /// A focus move is waiting for the layout pass that will realize the control it has to
    /// land on. See <see cref="RequestFocusMoveIntoCard"/> for why the move cannot happen
    /// where it is asked for.
    /// </summary>
    private bool _focusMovePending;

    private LiveRegionAnnouncementGate _liveRegionAnnouncementGate;

    public DocumentHealthReviewSheetView()
    {
        InitializeComponent();
        _liveRegionAnnouncementGate = new LiveRegionAnnouncementGate(this);
    }

    public void SetAccessibilityAnnouncementSink(
        IAccessibilityAnnouncementSink? sink,
        Action<AccessibilityAnnouncementFailure>? failureObserver = null)
    {
        _liveRegionAnnouncementGate.ClearSilently();
        _liveRegionAnnouncementGate = new LiveRegionAnnouncementGate(
            this,
            sink,
            AccessibilityActivityId,
            failureObserver);
        if (sink is not null)
        {
            SynchronizeVisibleLiveRegionAnnouncement();
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as MainWindowViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The subscription's whole lifetime is this view's attachment. Detaching without
        // this leaves the view model holding the last sheet the window ever built.
        AttachViewModel(null);
        CancelPendingFocusMove();
        _focusBeforeOpen = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as MainWindowViewModel);
    }

    private void AttachViewModel(MainWindowViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            SynchronizeVisibleLiveRegionAnnouncement();
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        ClearLiveRegionAnnouncement();
        _viewModel = viewModel;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        SynchronizeVisibleLiveRegionAnnouncement();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A state change WITHIN an open sheet replaces the list without moving focus of
        // its own accord, which would strand a keyboard user on a control that no longer
        // exists. Put focus on the action that survived.
        if (!IsVisible)
        {
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.DocumentHealthReviewStaleLabel)
            or nameof(MainWindowViewModel.DocumentHealthReviewEmptyLabel))
        {
            SynchronizeLiveRegionAnnouncement();
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.DocumentHealthReviewState))
        {
            SynchronizeLiveRegionAnnouncement();
            RequestFocusMoveIntoCard();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // IsVisible is bound to IsDocumentHealthReviewOpen in MainWindow.axaml, so this
        // fires AFTER the binding has run and the subtree is genuinely in or out of
        // layout. Keying on the view model property instead would run one step too early.
        if (change.Property != IsVisibleProperty)
        {
            return;
        }

        if (change.GetNewValue<bool>())
        {
            _focusBeforeOpen = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            SynchronizeLiveRegionAnnouncement();
            RequestFocusMoveIntoCard();
        }
        else
        {
            ClearLiveRegionAnnouncement();
            CancelPendingFocusMove();
            RestoreFocus();
        }
    }

    internal void SynchronizeLiveRegionAnnouncement()
    {
        var announcement = _viewModel?.DocumentHealthReviewState switch
        {
            DocumentHealthReviewState.Stale => _viewModel.DocumentHealthReviewStaleLabel,
            DocumentHealthReviewState.Empty => _viewModel.DocumentHealthReviewEmptyLabel,
            _ => string.Empty,
        };

        if (string.IsNullOrEmpty(announcement))
        {
            ClearLiveRegionAnnouncement();
            return;
        }

        _liveRegionAnnouncementGate.Publish(announcement);
    }

    private void SynchronizeVisibleLiveRegionAnnouncement()
    {
        if (IsVisible)
        {
            SynchronizeLiveRegionAnnouncement();
        }
    }

    private void ClearLiveRegionAnnouncement()
    {
        // A cleared state is intentionally silent: an empty live-region message has no
        // useful meaning for an assistive-technology user.
        _liveRegionAnnouncementGate.ClearSilently();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Escape cancels from every open state and writes nothing. It is handled HERE,
        // inside the card, rather than at the window: the sheet traps focus, so the key
        // always arrives here first, and marking it handled is what keeps the health
        // banner's own window-level Escape from dismissing the banner underneath an open
        // sheet.
        if (!e.Handled
            && e.Key == Key.Escape
            && _viewModel?.CancelDocumentHealthReviewCommand.CanExecute(null) == true)
        {
            _viewModel.CancelDocumentHealthReviewCommand.Execute(null);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    /// <summary>
    /// Ask for focus to move to the control this state should land on, once that control
    /// exists.
    ///
    /// <para>It cannot be done where it is asked for. The row checkboxes are realized by
    /// the <c>ItemsControl</c> during a layout pass, and this method is reached from a
    /// property-change notification — measured on Avalonia 12.1.0 headless, a
    /// <c>UpdateLayout()</c> issued from inside that notification realizes NOTHING (0 row
    /// checkboxes), while the identical call one statement later realizes both. Focusing
    /// immediately therefore silently lands on the header close button instead of the
    /// first row, which is the wrong target and looks like it worked.</para>
    ///
    /// <para>So the move waits for Avalonia's own layout-completed event rather than for a
    /// timer or a dispatcher hop. It takes TWO passes, also measured: the first realizes
    /// the <c>ItemsPresenter</c> and reports zero row checkboxes, the second realizes the
    /// checkboxes themselves. The wait therefore ends on the pass that produces the
    /// target, not on the first pass to arrive — and it ends by itself, because
    /// <see cref="ResolveFocusTarget"/> returns null rather than a stand-in until the real
    /// target exists. Nothing here forces a pass of its own: re-invalidating on every miss
    /// would turn a missing target into an endless layout loop.</para>
    /// </summary>
    private void RequestFocusMoveIntoCard()
    {
        if (TryMoveFocusIntoCard() || _focusMovePending)
        {
            return;
        }

        _focusMovePending = true;
        LayoutUpdated += OnLayoutUpdatedForFocusMove;
        InvalidateMeasure();
    }

    private void OnLayoutUpdatedForFocusMove(object? sender, System.EventArgs e)
    {
        if (!IsVisible)
        {
            CancelPendingFocusMove();
            return;
        }

        if (TryMoveFocusIntoCard())
        {
            CancelPendingFocusMove();
        }
    }

    private bool TryMoveFocusIntoCard()
    {
        if (ResolveFocusTarget() is not { } target)
        {
            return false;
        }

        target.Focus(NavigationMethod.Tab);
        return true;
    }

    private void CancelPendingFocusMove()
    {
        if (!_focusMovePending)
        {
            return;
        }

        _focusMovePending = false;
        LayoutUpdated -= OnLayoutUpdatedForFocusMove;
    }

    private Control? ResolveFocusTarget()
    {
        if (_viewModel is null)
        {
            return null;
        }

        // Null means "not yet", never "close enough". A stand-in here would end the wait
        // on the first layout pass and silently park the reader on the header close button
        // instead of the first row — which looks like it worked.
        return _viewModel.DocumentHealthReviewState switch
        {
            DocumentHealthReviewState.Reviewing => FirstFocusableRowCheckBox(),
            DocumentHealthReviewState.Stale => Named("DocumentHealthReviewRecheckButton"),
            DocumentHealthReviewState.Empty => Named("DocumentHealthReviewCloseActionButton"),
            _ => null,
        };
    }

    private CheckBox? FirstFocusableRowCheckBox()
        => this.FindControl<ItemsControl>("DocumentHealthReviewRowsHost")?
            .GetVisualDescendants()
            .OfType<CheckBox>()
            .FirstOrDefault(static box => box.IsEffectivelyVisible && box.Focusable);

    private Control? Named(string name)
    {
        var control = this.FindControl<Control>(name);
        return control is { IsEffectivelyVisible: true } ? control : null;
    }

    private void RestoreFocus()
    {
        var restore = _focusBeforeOpen;
        _focusBeforeOpen = null;

        if (restore is Control { IsEffectivelyVisible: true, Focusable: true } control)
        {
            control.Focus();
        }
    }
}
