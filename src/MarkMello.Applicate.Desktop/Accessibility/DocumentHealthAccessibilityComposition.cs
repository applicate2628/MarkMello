using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using MarkMello.Presentation.Accessibility;
using MarkMello.Presentation.ViewModels;
using MarkMello.Presentation.Views;

namespace MarkMello.Applicate.Desktop.Accessibility;

/// <summary>Owns one announcement sink and its two document-health consumers for one window.</summary>
internal sealed class DocumentHealthAccessibilityComposition(
    IAccessibilityAnnouncementSink announcementSink,
    Action<AccessibilityAnnouncementFailure>? failureObserver = null) : IDisposable
{
    private IAccessibilityAnnouncementSink? _announcementSink =
        announcementSink ?? throw new ArgumentNullException(nameof(announcementSink));
    private DocumentHealthReviewSheetView? _reviewSheet;

    public bool TryAttachSheet(Visual root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var sink = _announcementSink
            ?? throw new ObjectDisposedException(nameof(DocumentHealthAccessibilityComposition));
        var sheets = root.GetVisualDescendants()
            .OfType<DocumentHealthReviewSheetView>()
            .Take(2)
            .ToArray();
        if (sheets.Length != 1)
        {
            return false;
        }

        if (!ReferenceEquals(_reviewSheet, sheets[0]))
        {
            _reviewSheet?.SetAccessibilityAnnouncementSink(null);
            _reviewSheet = sheets[0];
            _reviewSheet.SetAccessibilityAnnouncementSink(sink, failureObserver);
        }

        return true;
    }

    public DocumentHealthBannerLiveRegion CreateBanner(
        Border owner,
        MainWindowViewModel viewModel)
        => new(
            owner,
            viewModel,
            _announcementSink
                ?? throw new ObjectDisposedException(nameof(DocumentHealthAccessibilityComposition)),
            failureObserver);

    public void Dispose()
    {
        _reviewSheet?.SetAccessibilityAnnouncementSink(null);
        _reviewSheet = null;
        if (_announcementSink is IDisposable disposable)
        {
            disposable.Dispose();
        }
        _announcementSink = null;
    }
}
