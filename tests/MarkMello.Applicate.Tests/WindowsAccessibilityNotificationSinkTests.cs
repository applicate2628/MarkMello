using MarkMello.Applicate.Desktop;
using MarkMello.Applicate.Desktop.Accessibility;
using MarkMello.Presentation.Accessibility;
using System.Windows.Automation;
using System.Windows.Automation.Provider;
using Xunit;

namespace MarkMello.Applicate.Tests;

public sealed class WindowsAccessibilityNotificationSinkTests
{
    [Fact]
    public void WindowsNotificationAdapterIsPartOfTheApplicateCompositionLayer()
    {
        var adapterType = typeof(ApplicateMainWindow).Assembly.GetType(
            "MarkMello.Applicate.Desktop.Accessibility.WindowsAccessibilityNotificationSink",
            throwOnError: false);

        Assert.NotNull(adapterType);
    }

    [Fact]
    public void AnnounceRaisesOneNotificationFromTheCustomProviderForTheExactWindow()
    {
        var interop = new RecordingAutomationInterop();
        using var sink = new WindowsAccessibilityNotificationSink(
            new IntPtr(0x1234),
            interop);

        var result = sink.Announce(
            "Review completed.",
            "markmello.document-health.review-sheet");

        Assert.True(result.Succeeded);
        Assert.Null(result.Failure);
        Assert.Same(AutomationElementIdentifiers.NotificationEvent, interop.EventId);
        var provider = Assert.IsAssignableFrom<IRawElementProviderSimple>(interop.Provider);
        Assert.Equal(ProviderOptions.ServerSideProvider, provider.ProviderOptions);
        Assert.Same(interop.HostProvider, provider.HostRawElementProvider);
        Assert.Equal(new IntPtr(0x1234), interop.HostHandle);
        Assert.Null(provider.GetPatternProvider(10000));
        Assert.Null(provider.GetPropertyValue(AutomationElementIdentifiers.NameProperty.Id));

        var eventArgs = Assert.IsType<NotificationEventArgs>(interop.EventArgs);
        Assert.Equal(AutomationNotificationKind.ActionCompleted, eventArgs.NotificationKind);
        Assert.Equal(
            AutomationNotificationProcessing.ImportantMostRecent,
            eventArgs.NotificationProcessing);
        Assert.Equal("Review completed.", eventArgs.DisplayString);
        Assert.Equal("markmello.document-health.review-sheet", eventArgs.ActivityId);
        Assert.Equal(1, interop.RaiseCount);
    }

    [Fact]
    public void InteropFailureReturnsTypedDegradedResultWithoutAReporter()
    {
        var interop = new RecordingAutomationInterop
        {
            RaiseException = new InvalidOperationException("UI Automation unavailable"),
        };
        using var sink = new WindowsAccessibilityNotificationSink(
            new IntPtr(0x5678),
            interop);

        AccessibilityAnnouncementResult? result = null;
        var escaped = Record.Exception(() => result = sink.Announce(
            "Banner message",
            "markmello.document-health.banner"));

        Assert.Null(escaped);
        Assert.NotNull(result);
        Assert.False(result.Succeeded);
        var failure = Assert.IsType<AccessibilityAnnouncementFailure>(result.Failure);
        Assert.Equal("uia-notification-raise-failed", failure.FailureId);
        Assert.Equal(AccessibilityAnnouncementSeverity.Degraded, failure.Severity);
        Assert.Equal("markmello.document-health.banner", failure.ActivityId);
        Assert.Same(interop.RaiseException, failure.Cause);
    }

    [Fact]
    public void DisposeReleasesTheProviderAndMakesLateAnnouncementsInert()
    {
        var interop = new RecordingAutomationInterop();
        var sink = new WindowsAccessibilityNotificationSink(
            new IntPtr(0x9abc),
            interop);

        sink.Dispose();
        var result = sink.Announce("late", "late.activity");

        Assert.True(result.Succeeded);
        Assert.Null(result.Failure);
        Assert.Equal(0, interop.RaiseCount);
        Assert.Null(sink.Provider);
    }

    private sealed class RecordingAutomationInterop : IWindowsAutomationNotificationInterop
    {
        public IRawElementProviderSimple HostProvider { get; } = new StubProvider();

        public IntPtr HostHandle { get; private set; }

        public AutomationEvent? EventId { get; private set; }

        public IRawElementProviderSimple? Provider { get; private set; }

        public AutomationEventArgs? EventArgs { get; private set; }

        public Exception? RaiseException { get; init; }

        public int RaiseCount { get; private set; }

        public IRawElementProviderSimple HostProviderFromHandle(IntPtr hwnd)
        {
            HostHandle = hwnd;
            return HostProvider;
        }

        public void RaiseAutomationEvent(
            AutomationEvent eventId,
            IRawElementProviderSimple provider,
            AutomationEventArgs eventArgs)
        {
            RaiseCount++;
            EventId = eventId;
            Provider = provider;
            EventArgs = eventArgs;
            if (RaiseException is not null)
            {
                throw RaiseException;
            }
        }
    }

    private sealed class StubProvider : IRawElementProviderSimple
    {
        public ProviderOptions ProviderOptions => ProviderOptions.ServerSideProvider;

        public IRawElementProviderSimple? HostRawElementProvider => null;

        public object? GetPatternProvider(int patternId) => null;

        public object? GetPropertyValue(int propertyId) => null;
    }
}
