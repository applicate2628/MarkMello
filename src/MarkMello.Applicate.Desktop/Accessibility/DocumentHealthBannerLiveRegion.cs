using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using MarkMello.Presentation.Accessibility;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Applicate.Desktop.Accessibility;

/// <summary>Owns the document-health banner's stable automation peer for one window lifetime.</summary>
internal sealed class DocumentHealthBannerLiveRegion : IDisposable
{
    internal const string ActivityId = "markmello.document-health.banner";

    private readonly Border _owner;
    private readonly MainWindowViewModel _viewModel;
    private Popup? _popup;
    private Window? _ownerWindow;
    private readonly LiveRegionAnnouncementGate _announcementGate;
    private bool _disposed;

    public DocumentHealthBannerLiveRegion(
        Border owner,
        MainWindowViewModel viewModel,
        IAccessibilityAnnouncementSink? announcementSink = null,
        Action<AccessibilityAnnouncementFailure>? failureObserver = null)
    {
        _owner = owner;
        _viewModel = viewModel;
        _announcementGate = new LiveRegionAnnouncementGate(
            _owner,
            announcementSink,
            ActivityId,
            failureObserver);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public Border Owner => _owner;

    public void AttachPopup(Popup popup, Window? ownerWindow = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _popup = popup ?? throw new ArgumentNullException(nameof(popup));
        AttachOwnerWindow(ownerWindow ?? ResolveOwnerWindow());
        Synchronize();
    }

    public void Synchronize()
    {
        if (_disposed)
        {
            return;
        }

        AttachOwnerWindow(_ownerWindow ?? ResolveOwnerWindow());
        var visible = _viewModel.IsDocumentHealthBannerVisible
            && _ownerWindow is { IsVisible: true, WindowState: not WindowState.Minimized };
        if (!visible)
        {
            if (_popup is not null)
            {
                _popup.IsOpen = false;
            }
            ClearSilently();
            return;
        }

        _announcementGate.Publish(_viewModel.DocumentHealthBannerText);
        if (_popup is not null)
        {
            _popup.IsOpen = true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        AttachOwnerWindow(null);
        if (_popup is not null)
        {
            _popup.IsOpen = false;
        }

        _popup = null;
        _announcementGate.ClearSilently();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsDocumentHealthBannerVisible)
            or nameof(MainWindowViewModel.DocumentHealthBannerText))
        {
            Synchronize();
        }
    }

    private void OnOwnerWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Visual.IsVisibleProperty)
        {
            Synchronize();
        }
    }

    private void AttachOwnerWindow(Window? ownerWindow)
    {
        if (ReferenceEquals(_ownerWindow, ownerWindow))
        {
            return;
        }

        if (_ownerWindow is not null)
        {
            _ownerWindow.PropertyChanged -= OnOwnerWindowPropertyChanged;
        }

        _ownerWindow = ownerWindow;
        if (_ownerWindow is not null && !_disposed)
        {
            _ownerWindow.PropertyChanged += OnOwnerWindowPropertyChanged;
        }
    }

    private Window? ResolveOwnerWindow()
    {
        if (TopLevel.GetTopLevel(_owner) is Window ownerWindow)
        {
            return ownerWindow;
        }

        return _popup?.PlacementTarget is Control placementTarget
            ? TopLevel.GetTopLevel(placementTarget) as Window
            : null;
    }

    private void ClearSilently() => _announcementGate.ClearSilently();
}
