using System;
using System.ComponentModel;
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
    private readonly LiveRegionAnnouncementGate _announcementGate;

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

    public void AttachPopup(Popup popup)
    {
        _popup = popup;
        Synchronize();
    }

    public void Synchronize()
    {
        var visible = _viewModel.IsDocumentHealthBannerVisible;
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
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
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

    private void ClearSilently() => _announcementGate.ClearSilently();
}
