using System.Text.Json;

namespace NtfyBar.Core;

/// <summary>One message in the panel and the tray's Recent menu: received, or own (echoed), plus what was fetched for it.</summary>
public sealed class RecentItem(IncomingMessage message)
{
    public const int LabelChars = 60;

    private readonly (string Emoji, IReadOnlyList<string> OtherTags) _tags = SplitTags(message.Message.Tags);

    public IncomingMessage Message { get; internal set; } = message;
    public string Id => Ntfy.Id;
    public Guid TopicId => Message.Topic.Id;
    public HistoryKey Key => new(TopicId, Id);
    public NtfyMessage Ntfy => Message.Message;
    public string? Title => Ntfy.Title;
    public string Body => Text ?? Ntfy.Message ?? "";
    public int Priority => Ntfy.PriorityValue;
    public IReadOnlyList<string> Tags => Ntfy.Tags;
    public DateTimeOffset Date => Ntfy.Date;
    public DateTimeOffset ReceivedAt => Message.ReceivedAt;
    public bool IsCatchUp => Message.IsCatchUp;
    private volatile bool _rawRead;
    public string Raw
    {
        get
        {
            _rawRead = true;
            return Ntfy.RawJson ?? JsonSerializer.Serialize(Ntfy, Json.Compact);
        }
    }
    internal string? StoredRaw => _rawRead ? Ntfy.RawJson : null;
    internal long Order { get; set; }
    public long ArrivalOrder { get; internal set; }
    internal string? ServerAddress { get; set; }
    /// <summary>Text to copy: the message for <see cref="ClipKind.Text"/>; the downloaded text for <see cref="ClipKind.TextAttachment"/> (null until fetched).</summary>
    public string? Text { get; set; } = message.Kind == ClipKind.Text ? message.Message.Message ?? "" : null;
    /// <summary>Saved file of an image or file attachment, once downloaded.</summary>
    public string? Path { get; set; }
    /// <summary>Own messages count as read.</summary>
    public bool Read { get; set; } = message.Handling == Handling.OwnEcho;
    public bool Sent => Message.Handling == Handling.OwnEcho;

    /// <summary>Emoji to show before the title, separated by spaces. Empty when there are none.</summary>
    public string Emoji => _tags.Emoji;
    /// <summary>Plain tags with the sender's device tag omitted if it comes first.</summary>
    public IReadOnlyList<string> OtherTags => _tags.OtherTags;

    private static (string Emoji, IReadOnlyList<string> OtherTags) SplitTags(IReadOnlyList<string> tags)
    {
        if (tags is [var first, ..] && (first == "maccyplus" || first?.StartsWith("ntfybar-", StringComparison.Ordinal) == true))
            tags = [.. tags.Skip(1)];
        var (emoji, otherTags) = Core.Emoji.Split(tags);
        return (string.Join(' ', emoji), otherTags);
    }

    /// <summary>The page the message points to; only http(s): anything else could start a program here.</summary>
    public string? Link => Web(Message.Message.Click) ?? Message.Message.Actions.Where(a => a.Action == "view").Select(a => Web(a.Url)).FirstOrDefault(u => u is not null);

    private static string? Web(string? url) => SafeOpen.Url(url)?.AbsoluteUri;

    /// <summary>What a search looks through.</summary>
    public bool Matches(string words) => words.Length == 0 || new[] { Message.Message.Title, Text ?? Message.Message.Message, Message.Message.Attachment?.Name, Message.Topic.DisplayLabel }
        .Any(t => t?.Contains(words, StringComparison.CurrentCultureIgnoreCase) == true);

    /// <summary>"Clipboard · hello world", "Sent · Clipboard · photo.jpg": one line, never the raw topic name.</summary>
    public string Label
    {
        get
        {
            var m = Message.Message;
            var what = Message.Kind switch
            {
                ClipKind.Text => m.Message ?? "",
                ClipKind.TextAttachment => Text ?? m.Message ?? "long text",
                ClipKind.ExpiredAttachment => $"{m.Attachment?.Name ?? "attachment"} (expired)",
                _ => m.Attachment?.Name ?? "attachment",
            };
            var sent = Message.Handling == Handling.OwnEcho ? "Sent · " : "";
            var line = string.Join(' ', $"{sent}{Message.Topic.DisplayLabel} · {what}".Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
            return Publisher.Preview(line, LabelChars);
        }
    }
}

/// <summary>A <see cref="RecentItem"/> in <c>recent.dat</c>: the topic by its id, so a new label shows on old messages too.</summary>
internal sealed record StoredRecent(Guid ServerId, Guid TopicId, NtfyMessage Message, ClipKind Kind, Handling Handling, bool IsCatchUp, DateTimeOffset ReceivedAt, string? Text, string? Path, bool Read, string? Raw = null, long ArrivalOrder = 0, string? ServerAddress = null)
{
    public static StoredRecent From(RecentItem i) => new(i.Message.ServerId, i.Message.Topic.Id, i.Message.Message, i.Message.Kind, i.Message.Handling, i.Message.IsCatchUp, i.Message.ReceivedAt,
        i.Message.Kind == ClipKind.TextAttachment ? i.Text : null, i.Path, i.Read, i.StoredRaw, i.ArrivalOrder, i.ServerAddress);

    public RecentItem? ToItem(AppConfig config)
    {
        if (config.Topic(TopicId) is not { } topic || Message is null) return null;
        var item = new RecentItem(new IncomingMessage(ServerId, topic, Message with { RawJson = Raw }, Kind, Handling, IsCatchUp, ReceivedAt)) { Path = Path, Read = Read, ServerAddress = ServerAddress };
        item.ArrivalOrder = ArrivalOrder;
        if (Text is not null) item.Text = Text;
        return item;
    }
}

/// <summary>When notifications come back.</summary>
public static class MuteTime
{
    public static readonly DateTimeOffset Always = DateTimeOffset.MaxValue;

    /// <summary>Tomorrow is the morning, not midnight.</summary>
    public static DateTimeOffset Tomorrow(DateTimeOffset now) => new(now.LocalDateTime.Date.AddDays(1).AddHours(8));

    /// <summary>"until 14:30", "until Sunday 08:00", "until you turn it back on".</summary>
    public static string Words(DateTimeOffset until, DateTimeOffset now, string always = "until you turn it back on")
    {
        if (until.Year > 9000) return always;
        var t = until.LocalDateTime;
        return "until " + (t.Date == now.LocalDateTime.Date ? t.ToString("t") : $"{t:dddd} {t:t}");
    }
}
