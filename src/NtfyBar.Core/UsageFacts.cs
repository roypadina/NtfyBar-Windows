namespace NtfyBar.Core;

/// <summary>The NtfyBar fields accepted by the relay, with the same buckets as the Mac app.</summary>
public static class UsageFacts
{
    public const string Never = "Never topics, servers, messages or rules.";

    public static IReadOnlyDictionary<string, string> Settings(AppConfig config, bool startsWithWindows, bool? notifications, DateTimeOffset now)
    {
        var topics = config.Topics;
        var hotkey = !string.IsNullOrWhiteSpace(config.Publish.Hotkey);
        var values = new Dictionary<string, string>
        {
            ["topics"] = Bucket(topics.Count),
            ["topicsOn"] = Bucket(topics.Count(t => t.Enabled)),
            ["servers"] = Bucket(config.Servers.Count),
            ["selfHosted"] = Flag(config.Servers.Any(s => !string.Equals(s.BaseUri?.Host, "ntfy.sh", StringComparison.OrdinalIgnoreCase))),
            ["serverAuth"] = Flag(config.Servers.Any(s => s.Auth.Type != AuthTypes.None)),
            ["hotkeys"] = Bucket(hotkey ? 1 : 0),
            ["hotkeySend"] = Flag(hotkey),
            ["clipboardCopy"] = Flag(topics.Any(t => t.CopyToClipboard)),
            ["attachments"] = Flag(topics.Any(t => t.DownloadAttachments)),
            ["catchUp"] = Flag(topics.Any(t => t.ProcessMissed)),
            ["paused"] = Flag(config.IsPaused(now)),
            ["topicsMuted"] = Flag(topics.Any(t => t.IsMuted(now))),
            ["topicsSilent"] = Flag(topics.Any(t => !t.Notify)),
            ["launchAtLogin"] = Flag(startsWithWindows),
            ["copyAttachment"] = Flag(topics.Any(t => t.CopyAttachment)),
            ["publishCustom"] = Flag(config.Publish.DeviceTag != "ntfybar-win" || config.Publish.Title != Environment.MachineName),
        };
        if (notifications is { } allowed) values["notifications"] = Flag(allowed);
        return values;
    }

    public static IReadOnlyList<string> Diagnostics(AppConfig config, bool? notifications, DateTimeOffset now) =>
    [
        $"Windows notifications: {notifications switch { true => "allowed", false => "denied", _ => "unknown" }}",
        $"Topics: {config.Topics.Count} ({config.Topics.Count(t => t.Enabled)} on)",
        $"Paused: {(config.IsPaused(now) ? "yes" : "no")}",
    ];

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Bucket(int count) => count switch
    {
        0 => "0", <= 2 => "1-2", <= 5 => "3-5", <= 10 => "6-10", _ => "11+"
    };
}

