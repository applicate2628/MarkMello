using System.Windows.Automation;
using System.Windows.Automation.Provider;
using MarkMello.Presentation.Accessibility;

namespace MarkMello.Applicate.Desktop.Accessibility;

internal interface IWindowsAutomationNotificationInterop
{
    IRawElementProviderSimple? HostProviderFromHandle(IntPtr hwnd);

    void RaiseAutomationEvent(
        AutomationEvent eventId,
        IRawElementProviderSimple provider,
        AutomationEventArgs eventArgs);
}

internal sealed class WindowsAccessibilityNotificationSink : IAccessibilityAnnouncementSink, IDisposable
{
    private readonly IWindowsAutomationNotificationInterop _interop;
    private NotificationProvider? _provider;

    internal IRawElementProviderSimple? Provider => _provider;

    internal WindowsAccessibilityNotificationSink(IntPtr hwnd)
        : this(hwnd, WindowsAutomationNotificationInterop.Instance)
    {
    }

    internal WindowsAccessibilityNotificationSink(
        IntPtr hwnd,
        IWindowsAutomationNotificationInterop interop)
    {
        ArgumentNullException.ThrowIfNull(interop);
        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("A non-zero root window handle is required.", nameof(hwnd));
        }

        _interop = interop;
        _provider = new NotificationProvider(hwnd, interop);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Accessibility notification failures must remain observable without terminating the UI event path.")]
    public AccessibilityAnnouncementResult Announce(string message, string activityId)
    {
        var provider = _provider;
        if (provider is null)
        {
            return AccessibilityAnnouncementResult.Success();
        }

        try
        {
            _interop.RaiseAutomationEvent(
                AutomationElementIdentifiers.NotificationEvent,
                provider,
                new NotificationEventArgs(
                    AutomationNotificationKind.ActionCompleted,
                    AutomationNotificationProcessing.ImportantMostRecent,
                    message,
                    activityId));
            return AccessibilityAnnouncementResult.Success();
        }
        catch (Exception exception)
        {
            return AccessibilityAnnouncementResult.Failed(
                new AccessibilityAnnouncementFailure(
                    "uia-notification-raise-failed",
                    AccessibilityAnnouncementSeverity.Degraded,
                    activityId,
                    exception));
        }
    }

    public void Dispose()
    {
        _provider?.ReleaseWindow();
        _provider = null;
    }

    private sealed class NotificationProvider(
        IntPtr hwnd,
        IWindowsAutomationNotificationInterop interop) : IRawElementProviderSimple
    {
        private IntPtr _hwnd = hwnd;

        public ProviderOptions ProviderOptions => ProviderOptions.ServerSideProvider;

        public IRawElementProviderSimple? HostRawElementProvider
            => _hwnd == IntPtr.Zero ? null : interop.HostProviderFromHandle(_hwnd);

        public object? GetPatternProvider(int patternId) => null;

        public object? GetPropertyValue(int propertyId) => null;

        public void ReleaseWindow() => _hwnd = IntPtr.Zero;
    }

    private sealed class WindowsAutomationNotificationInterop : IWindowsAutomationNotificationInterop
    {
        public static WindowsAutomationNotificationInterop Instance { get; } = new();

        private WindowsAutomationNotificationInterop()
        {
        }

        public IRawElementProviderSimple? HostProviderFromHandle(IntPtr hwnd)
            => AutomationInteropProvider.HostProviderFromHandle(hwnd);

        public void RaiseAutomationEvent(
            AutomationEvent eventId,
            IRawElementProviderSimple provider,
            AutomationEventArgs eventArgs)
            => AutomationInteropProvider.RaiseAutomationEvent(eventId, provider, eventArgs);
    }
}
