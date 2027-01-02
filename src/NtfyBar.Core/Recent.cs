using System.Text.Json;
using System.Text.Json.Serialization;
using PadinaKit;

namespace NtfyBar.Core;

/// <summary>One message in the panel and the tray's Recent menu: received, or own (echoed), plus what was fetched for it.</summary>
public sealed class RecentItem(IncomingMessage message)
{
    public const int LabelChars = 60;
    internal const int StepLimit = 50;

    private volatile IReadOnlyList<NoticeStep> _steps = [];
    public IReadOnlyList<NoticeStep> Steps
    {
        get => _steps;
        internal set => _steps = value;
    }

    internal NoticeStep? ReadUndoStep { get; set; }
    /// <summary>The step that made room for <see cref="ReadUndoStep"/>.</summary>
    internal NoticeStep? ReadUndoRoom { get; set; }

    private readonly (IReadOnlyList<string> Emoji, IReadOnlyList<string> OtherTags) _tags = Core.Emoji.Split(message.Message.Tags);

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
    internal string? CommandAddress { get; set; }
    /// <summary>Text to copy: the message for <see cref="ClipKind.Text"/>; the downloaded text for <see cref="ClipKind.TextAttachment"/> (null until fetched).</summary>
    public string? Text { get; set; } = message.Kind == ClipKind.Text ? message.Message.Message ?? "" : null;
    /// <summary>Saved file of an image or file attachment, once downloaded.</summary>
    public string? Path { get; set; }
    /// <summary>Own messages count as read.</summary>
    public bool Read { get; set; } = message.Handling == Handling.OwnEcho;
    public bool Sent => Message.Handling == Handling.OwnEcho;

    /// <summary>Emoji to show before the title, separated by spaces. Empty when there are none.</summary>
    public string Emoji => string.Join(' ', _tags.Emoji);
    /// <summary>The tags that are no emoji, the sender's own tag too.</summary>
    public IReadOnlyList<string> OtherTags => _tags.OtherTags;

    /// <summary>A sent message under the sender's own name: the name says nothing here, so its words stand in for the title.</summary>
    public bool HasOnlySenderName(string senderName) => Sent && Title == senderName;

    /// <summary>The title a list shows; null when there is none.</summary>
    public string? DisplayTitle(string senderName) => !HasOnlySenderName(senderName) ? AlertBand.EmptyToNull(Title)
        : Lines(Body).FirstOrDefault() ?? Ntfy.Attachment?.Name;

    /// <summary>The words below <see cref="DisplayTitle"/>, without the line that is the title already.</summary>
    public string DisplayBody(string senderName) => HasOnlySenderName(senderName) ? string.Join('\n', Lines(Body).Skip(1)) : Body;

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The page the message points to; only http(s): anything else could start a program here.</summary>
    public string? Link => Web(Message.Message.Click) ?? Message.Message.Actions.Where(a => a.Action == "view").Select(a => Web(a.Url)).FirstOrDefault(u => u is not null);

    private static string? Web(string? url) => SafeOpen.Url(url)?.AbsoluteUri;

    /// <summary>What a search looks through.</summary>
    public bool Matches(string words) => words.Length == 0 || new[] { Message.Message.Title, Text ?? Message.Message.Message, Message.Message.Attachment?.Name, Message.Topic.DisplayLabel }
        .Any(t => t?.Contains(words, StringComparison.CurrentCultureIgnoreCase) == true);

    /// <summary>"Notes · hello world", "Sent · Notes · photo.jpg": one line, never the raw topic name.</summary>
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
internal sealed record StoredRecent(Guid ServerId, Guid TopicId, NtfyMessage Message, ClipKind Kind, Handling Handling, bool IsCatchUp, DateTimeOffset ReceivedAt, string? Text, string? Path, bool Read, string? Raw = null, long ArrivalOrder = 0, string? ServerAddress = null, string? CommandAddress = null)
{
    [JsonConverter(typeof(StoredStepsConverter))]
    public StoredStep[]? Steps { get; init; }

    public static StoredRecent From(RecentItem i) => Create(i);
    internal static StoredRecent WithSteps(RecentItem i) => Create(i) with
    {
        Steps = i.Steps is { Count: > 0 } steps ? [.. steps.Select(StoredStep.From)] : null,
    };

    private static StoredRecent Create(RecentItem i) => new(i.Message.ServerId, i.Message.Topic.Id, i.Message.Message, i.Message.Kind, i.Message.Handling, i.Message.IsCatchUp, i.Message.ReceivedAt,
        i.Message.Kind == ClipKind.TextAttachment ? i.Text : null, i.Path, i.Read, i.StoredRaw, i.ArrivalOrder, i.ServerAddress, i.CommandAddress);

    internal StoredRecent WithoutSteps() => Steps is null ? this : this with { Steps = null };

    public RecentItem? ToItem(AppConfig config)
    {
        if (config.Topic(TopicId) is not { } topic || Message is null) return null;
        var item = new RecentItem(new IncomingMessage(ServerId, topic, Message with { RawJson = Raw }, Kind, Handling, IsCatchUp, ReceivedAt)) { Path = Path, Read = Read, ServerAddress = ServerAddress, CommandAddress = CommandAddress };
        item.ArrivalOrder = ArrivalOrder;
        if (Raw is not null) _ = item.Raw; // Keep a wire record the previous write already chose to save.
        if (Text is not null) item.Text = Text;
        if (Steps is { Length: > 0 }) item.Steps = Array.AsReadOnly(Steps.Select(step => step.ToStep()).ToArray());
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
