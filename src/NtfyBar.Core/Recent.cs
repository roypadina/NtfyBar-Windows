namespace NtfyBar.Core;

/// <summary>One message in the panel and the tray's Recent menu: received, or own (echoed), plus what was fetched for it.</summary>
public sealed class RecentItem(IncomingMessage message)
{
    public const int LabelChars = 60;

    private readonly (string Emoji, IReadOnlyList<string> OtherTags) _tags = SplitTags(message.Message.Tags);

    public IncomingMessage Message { get; } = message;
    public string Id => Message.Message.Id;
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

    private static string? Web(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u.AbsoluteUri : null;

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

/// <summary>The last <c>capacity</c> messages, newest first. UI thread only.</summary>
public sealed class RecentList(int capacity = 20)
{
    private readonly List<RecentItem> _items = [];

    public IReadOnlyList<RecentItem> Items => _items;

    /// <summary>Something came, went or was read.</summary>
    public event Action? Changed;

    public RecentItem Add(IncomingMessage m)
    {
        if (Find(m.Message.Id) is { } known) return known;
        var item = new RecentItem(m);
        _items.Insert(0, item);
        if (_items.Count > capacity) _items.RemoveAt(_items.Count - 1);
        Changed?.Invoke();
        return item;
    }

    /// <summary>What was stored, at the start.</summary>
    public void Load(IEnumerable<RecentItem> items)
    {
        _items.Clear();
        _items.AddRange(items.Take(capacity));
        Changed?.Invoke();
    }

    public RecentItem? Find(string? id) => _items.FirstOrDefault(i => i.Id == id);

    public int Unread => _items.Count(i => !i.Read);

    public void SetRead(IEnumerable<RecentItem> items, bool read)
    {
        foreach (var i in items.ToList()) i.Read = read;
        Changed?.Invoke();
    }

    /// <summary>Takes it out; <see cref="Restore"/> with the place it had puts it back.</summary>
    public int Remove(RecentItem item)
    {
        var at = _items.IndexOf(item);
        if (at < 0) return -1;
        _items.RemoveAt(at);
        Changed?.Invoke();
        return at;
    }

    public void Restore(RecentItem item, int at)
    {
        if (at < 0 || _items.Contains(item)) return;
        _items.Insert(Math.Min(at, _items.Count), item);
        Changed?.Invoke();
    }

    public void RemoveTopic(Guid topicId)
    {
        if (_items.RemoveAll(i => i.Message.Topic.Id == topicId) > 0) Changed?.Invoke();
    }

    /// <summary>It was fetched, or its file is known now.</summary>
    public void Touch() => Changed?.Invoke();
}

/// <summary>A <see cref="RecentItem"/> in <c>recent.dat</c>: the topic by its id, so a new label shows on old messages too.</summary>
internal sealed record StoredRecent(Guid ServerId, Guid TopicId, NtfyMessage Message, ClipKind Kind, Handling Handling, bool IsCatchUp, DateTimeOffset ReceivedAt, string? Text, string? Path, bool Read)
{
    public static StoredRecent From(RecentItem i) => new(i.Message.ServerId, i.Message.Topic.Id, i.Message.Message, i.Message.Kind, i.Message.Handling, i.Message.IsCatchUp, i.Message.ReceivedAt,
        i.Message.Kind == ClipKind.TextAttachment ? i.Text : null, i.Path, i.Read);

    public RecentItem? ToItem(AppConfig config)
    {
        if (config.Topic(TopicId) is not { } topic || Message is null) return null;
        var item = new RecentItem(new IncomingMessage(ServerId, topic, Message, Kind, Handling, IsCatchUp, ReceivedAt)) { Path = Path, Read = Read };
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
