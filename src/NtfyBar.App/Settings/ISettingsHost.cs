using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>Windows effects that the Settings pages can request.</summary>
internal interface ISettingsHost
{
    KitParts? Kit => null;
    bool? NotificationsAllowed => null;
    bool SetAutostart(bool on) => false;
    bool SetSendTo(bool on) => false;
    void ShowWelcome() { }

    // The existing shortcut for the last topic, separate from the topic's own Send Clipboard shortcut.
    string HotKeyProblem => "";
    void ApplyHotKey(bool quiet = false) { }
    void SuspendHotKey() { }

    IReadOnlyDictionary<HotkeySlot, string> HotKeyProblems { get; }
    void SuspendTopicHotKeys(bool suspended);

    /// <summary>Run only the draft's plan on an invented local message. Do not publish, add history, or run rules.</summary>
    Task<string> TestTopic(TopicConfig draft, int priority);

    /// <summary>Show a made-up message whose buttons only close it.</summary>
    void PreviewPopup(PopupUrgency urgency);
}
