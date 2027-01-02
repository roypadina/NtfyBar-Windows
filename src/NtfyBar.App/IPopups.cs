using NtfyBar.Core;
using PadinaKit;

namespace NtfyBar.App;

/// <summary>The pop-ups as the rest of the app sees them. UI thread only.</summary>
internal interface IPopups
{
    int Count { get; }
    /// <summary>A pop-up with the same <see cref="PopupContent.Key"/> changes in place.</summary>
    void Show(PopupContent content, AlertStyle style, GroupRows rows, PopupReplay? replay = null, bool reopening = false);
    /// <summary>A made-up message whose buttons only close it: Settings, General.</summary>
    void ShowPreview(PopupUrgency urgency, AlertStyle style);
    bool Contains(PopupContent content) => true;
    void Dismiss(string key);
    void DismissAll();
    void Stop() => DismissAll();
    void ObserveHistory(Action<PopupContent, NoticeStep> step, Action<PopupContent> notBack, Action changed) { }
    void SnoozeMessage(PopupContent content, AlertStyle style, PopupReplay replay, TimeSpan delay, Func<PopupContent?> fresh) { }
    DateTimeOffset? SnoozedUntil(Guid topic, string id) => null;
    bool IsShowing(Guid topic, string id) => false;
    void SetSessionLocked(bool locked) { }
}

/// <summary>Does what a pop-up's button says. Null: it worked; else what went wrong, in words for the button's line.</summary>
internal delegate Task<string?> PopupAction(PopupContent content, PopupContent.Button button);

/// <summary>Live checks for a popup tied to a received message in History.</summary>
internal sealed record PopupReplay(Func<bool> IsUnread, Func<bool> CanReplay);
