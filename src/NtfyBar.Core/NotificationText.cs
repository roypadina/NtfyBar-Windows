using System.Globalization;

namespace NtfyBar.Core;

public sealed record NotificationText(string Title, string Body, string Subtitle = "")
{
    public static NotificationText Message(RecentItem message, string label)
    {
        var title = AlertBand.EmptyToNull(message.Title);
        return new(EmojiPrefix(message.Tags) + (title ?? label), Preview(message.Body), title is null ? "" : label);
    }

    public static NotificationText CatchUp(string label, int count) =>
        new($"{count} message{(count == 1 ? "" : "s")} while away · {label}", "Open NtfyBar's History to read them.");

    public static NotificationText Flood(string label) => new($"Lots of messages · {label}",
        "NtfyBar is holding further alerts for this topic until it calms down. They're all in History.");

    public static NotificationText ServerRefuses(StreamStatus status) => new("NtfyBar can't receive", status.State == StreamState.Redirected
        ? StatusSummary.Redirected : "The server refused the sign-in. Check Settings.");

    private static string Preview(string text)
    {
        if (text.Length <= 2000) return text;
        var end = 0;
        for (var count = 0; count < 2000 && end < text.Length; count++)
            end += StringInfo.GetNextTextElementLength(text.AsSpan(end));
        return end == text.Length ? text : text[..end] + "…";
    }

    internal static string EmojiPrefix(IReadOnlyList<string> tags)
    {
        var emoji = Emoji.Split(tags).Emoji;
        return emoji.Count == 0 ? "" : string.Concat(emoji) + " ";
    }
}

public static class StatusSummary
{
    internal const string Redirected = "Server redirects — enter its final URL in Settings › Servers";
    public enum Problem { Settings, Reconnecting }
    public sealed record ConnectionState(string Text, Problem? Problem = null);

    public static ConnectionState Connection(AppConfig config, IReadOnlyDictionary<Guid, StreamStatus> states)
    {
        var active = config.Topics.Count(t => t.Enabled && TopicConfig.IsValidTopicName(t.Topic));
        if (active == 0) return new(config.Topics.Count == 0 ? "No topics yet — add one in Settings" : "No active topics");
        if (states.Values.Any(s => s.State == StreamState.AuthFailed))
            return new("Sign-in failed — check Settings › Servers", Problem.Settings);
        if (states.Values.Any(s => s.State == StreamState.Redirected))
            return new(Redirected, Problem.Settings);
        if (states.Values.Any(s => s.State == StreamState.Reconnecting)) return new("Reconnecting…", Problem.Reconnecting);
        return states.Count > 0 && states.Values.All(s => s.State == StreamState.Connected)
            ? new($"Connected · {active} topic{(active == 1 ? "" : "s")}") : new("Connecting…");
    }

    public static string? Paused(AppConfig config, DateTimeOffset now) => config.PausedUntil is { } until && until > now
        ? until == MuteTime.Always ? "Paused until resumed" : $"Paused until {until.LocalDateTime:t}" : null;

    public static string Line(AppConfig config, IReadOnlyDictionary<Guid, StreamStatus> states, DateTimeOffset now) =>
        string.Join(" · ", new[] { Paused(config, now), Connection(config, states).Text }.OfType<string>());
}
