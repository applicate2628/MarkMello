namespace MarkMello.Presentation.Accessibility;

public enum AccessibilityAnnouncementSeverity
{
    Degraded,
}

public sealed record AccessibilityAnnouncementFailure(
    string FailureId,
    AccessibilityAnnouncementSeverity Severity,
    string ActivityId,
    Exception? Cause = null);

public sealed record AccessibilityAnnouncementResult
{
    private AccessibilityAnnouncementResult(
        bool succeeded,
        AccessibilityAnnouncementFailure? failure)
    {
        Succeeded = succeeded;
        Failure = failure;
    }

    public bool Succeeded { get; }

    public AccessibilityAnnouncementFailure? Failure { get; }

    public static AccessibilityAnnouncementResult Success() => new(true, null);

    public static AccessibilityAnnouncementResult Failed(AccessibilityAnnouncementFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new AccessibilityAnnouncementResult(false, failure);
    }
}

public interface IAccessibilityAnnouncementSink
{
    AccessibilityAnnouncementResult Announce(string message, string activityId);
}
