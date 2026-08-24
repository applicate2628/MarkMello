using System;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace MarkMello.Presentation.Accessibility;

/// <summary>Delays a live-region event until the owner control has completed its first layout.</summary>
public sealed class LiveRegionAnnouncementGate
{
    private readonly Control _owner;
    private readonly IAccessibilityAnnouncementSink? _sink;
    private readonly string _activityId;
    private readonly Action<AccessibilityAnnouncementFailure>? _failureObserver;
    private bool _materialized;
    private string _lastAnnouncement = string.Empty;
    private string _pendingAnnouncement = string.Empty;
    private string _pendingOldName = string.Empty;

    public LiveRegionAnnouncementGate(
        Control owner,
        IAccessibilityAnnouncementSink? sink = null,
        string activityId = "markmello.accessibility.announcement",
        Action<AccessibilityAnnouncementFailure>? failureObserver = null)
    {
        _owner = owner;
        _sink = sink;
        _activityId = activityId;
        _failureObserver = failureObserver;
        AutomationProperties.SetLiveSetting(_owner, AutomationLiveSetting.Polite);
    }

    public AccessibilityAnnouncementResult Publish(string announcement)
    {
        if (string.IsNullOrEmpty(announcement))
        {
            ClearSilently();
            return AccessibilityAnnouncementResult.Success();
        }

        if (string.Equals(_lastAnnouncement, announcement, StringComparison.Ordinal)
            || string.Equals(_pendingAnnouncement, announcement, StringComparison.Ordinal))
        {
            return AccessibilityAnnouncementResult.Success();
        }

        var oldName = AutomationProperties.GetName(_owner) ?? string.Empty;
        AutomationProperties.SetName(_owner, announcement);
        if (_materialized)
        {
            return Raise(oldName, announcement);
        }

        if (string.IsNullOrEmpty(_pendingAnnouncement))
        {
            _pendingOldName = oldName;
            _owner.LayoutUpdated += OnOwnerLayoutUpdated;
        }
        _pendingAnnouncement = announcement;
        return AccessibilityAnnouncementResult.Success();
    }

    public void ClearSilently()
    {
        _owner.LayoutUpdated -= OnOwnerLayoutUpdated;
        _materialized = false;
        _pendingAnnouncement = string.Empty;
        _pendingOldName = string.Empty;
        _lastAnnouncement = string.Empty;
        AutomationProperties.SetName(_owner, string.Empty);
    }

    private void OnOwnerLayoutUpdated(object? sender, EventArgs e)
    {
        _owner.LayoutUpdated -= OnOwnerLayoutUpdated;
        _materialized = true;
        if (string.IsNullOrEmpty(_pendingAnnouncement))
        {
            return;
        }

        var announcement = _pendingAnnouncement;
        var oldName = _pendingOldName;
        _pendingAnnouncement = string.Empty;
        _pendingOldName = string.Empty;
        Raise(oldName, announcement);
    }

    private AccessibilityAnnouncementResult Raise(string oldName, string announcement)
    {
        if (_sink is not null)
        {
            var result = _sink.Announce(announcement, _activityId);
            _lastAnnouncement = announcement;
            ObserveFailure(result);
            return result;
        }

        ControlAutomationPeer.CreatePeerForElement(_owner).RaisePropertyChangedEvent(
            AutomationElementIdentifiers.NameProperty,
            oldName,
            announcement);
        _lastAnnouncement = announcement;
        return AccessibilityAnnouncementResult.Success();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A diagnostic observer cannot be allowed to crash the UI event path.")]
    private void ObserveFailure(AccessibilityAnnouncementResult result)
    {
        if (result.Succeeded || result.Failure is not { } failure || _failureObserver is null)
        {
            return;
        }

        try
        {
            _failureObserver(failure);
        }
        catch (Exception)
        {
            // The failed delivery was already represented by the returned result. A
            // diagnostic failure must not emit again or replace it with a UI exception.
        }
    }
}
