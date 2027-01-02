using System.Text.Json;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NtfyBar.Core;

public enum PopupAccent { Info, Success, Warning, Critical }
public enum PopupUrgency { Low, Normal, High, Urgent }

public static class PopupUrgencies
{
    public static PopupUrgency Of(int? priority, PopupAccent accent) => priority switch
    {
        <= 2 => PopupUrgency.Low,
        3 => PopupUrgency.Normal,
        4 => PopupUrgency.High,
        >= 5 => PopupUrgency.Urgent,
        _ => accent switch
        {
            PopupAccent.Warning => PopupUrgency.High,
            PopupAccent.Critical => PopupUrgency.Urgent,
            _ => PopupUrgency.Normal,
        },
    };

    public static AlertStyle DefaultStyle(this PopupUrgency urgency) =>
        urgency is PopupUrgency.Low or PopupUrgency.Normal ? AlertStyle.Thread : AlertStyle.Hairline;

    public static string Key(this PopupUrgency urgency) => urgency == PopupUrgency.Normal ? "default" : urgency.ToString().ToLowerInvariant();
}

public abstract record PopupAction
{
    public sealed record Open(Uri Url) : PopupAction;
    public sealed record Http(NtfyAction Action) : PopupAction;
    public sealed record Copy(string Text) : PopupAction;
    public sealed record CopyForAgent(RecentItem Message) : PopupAction;
    public sealed record Attachment(bool CopyFile) : PopupAction;
    public sealed record AttachmentFolder : PopupAction;
    public sealed record Dismiss : PopupAction;
    public sealed record ShowHistory : PopupAction;
    public sealed record ShowPopup : PopupAction;
    public sealed record Plugin(string ButtonId) : PopupAction;
}

public sealed partial record PopupContent
{
    public sealed record PluginRef(string PluginId, JsonElement State, long Revision);
    public abstract record Block;
    public sealed record TextBlock(string Text, bool Markdown = false) : Block;
    public sealed record KeyValueBlock(IReadOnlyList<(string Key, string Value)> Rows) : Block;
    public sealed record ProgressBlock(double Value, string? Label = null) : Block;
    public sealed record BadgeBlock(string Text) : Block;
    public sealed record Button(string Id, string Label, PopupAction Action, PopupButtonStyle Style = PopupButtonStyle.Default,
        bool Clears = false, string? SenderHost = null);
    public sealed record AttachmentInfo(string Label, Uri? Url)
    {
        /// <summary>A file already saved by the app, if available.</summary>
        public string? LocalPath { get; init; }
    }

    public required string Key { get; init; }
    public required string Header { get; init; }
    public DateTimeOffset? Date { get; init; }
    public int? Priority { get; init; }
    public required string Icon { get; init; }
    public PopupAccent Accent { get; init; }
    public required string Title { get; init; }
    public IReadOnlyList<Block> Blocks { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public AttachmentInfo? Attachment { get; init; }
    public IReadOnlyList<Button> Buttons { get; init; } = [];
    public int TimeoutSec { get; init; }
    public PopupLevel Level { get; init; }
    public PopupPosition Position { get; init; } = PopupSettings.DefaultPosition;
    public Guid? TopicId { get; init; }
    public string? MessageId { get; init; }
    public string? CopyText { get; init; }
    public PluginRef? Plugin { get; init; }
    public bool IsPreview { get; init; }
    public Guid? NoticeId { get; init; }
    internal RecentItem? TriggerItem { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public RecentItem? Source => TriggerItem;
    internal long? TriggerRevision { get; init; }
    public PopupUrgency Urgency => PopupUrgencies.Of(Priority, Accent);

    public static (string Word, string Icon, PopupAccent Accent) PriorityInfo(int priority) => priority switch
    {
        5 => ("Urgent", "exclamationmark.triangle.fill", PopupAccent.Critical),
        4 => ("High", "exclamationmark.circle.fill", PopupAccent.Warning),
        2 => ("Low", "arrow.down.circle", PopupAccent.Info),
        1 => ("Min", "arrow.down.to.line.circle", PopupAccent.Info),
        _ => ("Default", "bell.fill", PopupAccent.Info),
    };

    [GeneratedRegex(@"^\p{P}+|\p{P}+$")]
    private static partial Regex EdgePunctuation();
    [GeneratedRegex(@"\r\n|[\r\n\v\f\u0085\u2028\u2029]")]
    private static partial Regex LineBreak();

    public static IReadOnlyList<string> UnsaidTags(IEnumerable<string> tags, IEnumerable<string> texts)
    {
        var words = texts.SelectMany(t => t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var said = words.Concat(words.Select(w => EdgePunctuation().Replace(w, ""))).ToHashSet(StringComparer.Ordinal);
        return [.. tags.Where(t => t.Any(char.IsWhiteSpace) || !said.Contains(t))];
    }

    public static int? FooterStart(string text)
    {
        var lines = LineBreak().Split(text);
        var last = Array.FindLastIndex(lines, l => !string.IsNullOrWhiteSpace(l));
        if (last < 2) return null;
        var separator = Array.FindLastIndex(lines, last - 1, string.IsNullOrWhiteSpace);
        if (separator < 1 || last - separator < 2 || !lines.Take(separator).Any(l => !string.IsNullOrWhiteSpace(l))) return null;
        foreach (var line in lines[(separator + 1)..(last + 1)])
        {
            var colon = line.IndexOf(':');
            if (colon is < 1 or > 24 || !char.IsLetter(line[0]) || line.Length == colon + 1 || !char.IsWhiteSpace(line[colon + 1])
                || string.IsNullOrWhiteSpace(line[(colon + 1)..])) return null;
        }
        var separatorBreak = LineBreak().Matches(text)[separator];
        return separatorBreak.Index + separatorBreak.Length;
    }

    public PopupContent ForList()
    {
        var first = Buttons.TakeWhile(button => !NeedsPopup(button)).Count();
        if (first == Buttons.Count) return this;
        var buttons = Buttons.Where(button => !NeedsPopup(button)).ToList();
        buttons.Insert(first, new("ntfybar.show-popup", "Show Pop-up", new PopupAction.ShowPopup()));
        return this with { Buttons = buttons.AsReadOnly() };

        static bool NeedsPopup(Button button) => button.Action is PopupAction.Http or PopupAction.Plugin;
    }

    public static PopupContent ForMessage(PopupRequest request)
    {
        var message = request.Message;
        var settings = request.Settings;
        var info = PriorityInfo(message.Priority);
        var buttons = new List<Button>();
        for (var i = 0; i < Math.Min(3, message.Ntfy.Actions.Count); i++)
        {
            var action = message.Ntfy.Actions[i];
            if (SafeOpen.Url(action.Url) is not { } target) continue;
            var effect = action.Action switch
            {
                "view" => (PopupAction)new PopupAction.Open(target),
                "http" => new PopupAction.Http(action),
                _ => null,
            };
            if (effect is not null)
                buttons.Add(new Button($"ntfy-{i}", action.Label, effect, Clears: action.Clear == true, SenderHost: target.IdnHost));
        }
        foreach (var button in request.ExtraButtons ?? [])
        {
            if (SafeOpen.Url(button.OpenUrl) is { } url) buttons.Add(new(button.Id, button.Label, new PopupAction.Open(url), button.Style));
            else if (button.Copy is { } copy) buttons.Add(new(button.Id, button.Label, new PopupAction.Copy(copy), button.Style));
        }
        if (settings.ShowCopy && message.Body.Length > 0) buttons.Add(new("copy", "Copy", new PopupAction.Copy(message.Body)));
        AttachmentInfo? attachment = null;
        if (message.Ntfy.Attachment is { } a && !(message.Message.Kind == ClipKind.TextAttachment && message.Text is not null))
        {
            var url = SafeOpen.Url(a.Url);
            var label = a.Name ?? "Attachment";
            if (a.Size is { } bytes) label += " · " + ByteSize(bytes);
            attachment = new(label, url) { LocalPath = message.Message.Kind == ClipKind.Image ? message.Path : null };
            if (url is not null && message.Message.Kind != ClipKind.ExpiredAttachment)
            {
                buttons.Add(new("attach-copy", "Copy file", new PopupAction.Attachment(true)));
                buttons.Add(new("attach-download", "Download", new PopupAction.Attachment(false)));
                buttons.Add(new("attach-folder", "Open folder", new PopupAction.AttachmentFolder()));
            }
        }
        if (settings.ShowOpen && SafeOpen.Url(message.Ntfy.Click) is { } click)
        {
            var style = buttons.Any(b => b.Style == PopupButtonStyle.Prominent) ? PopupButtonStyle.Default : PopupButtonStyle.Prominent;
            buttons.Add(new("open", "Open", new PopupAction.Open(click), style));
        }
        if (!message.Sent) buttons.Add(new("copy-for-agent", MessageAgentPrompt.Label, new PopupAction.CopyForAgent(message)));
        buttons.Add(new("dismiss", "Dismiss", new PopupAction.Dismiss(),
            buttons.Any(b => b.Style == PopupButtonStyle.Prominent) ? PopupButtonStyle.Default : PopupButtonStyle.Prominent));

        return new PopupContent
        {
            Key = $"{message.TopicId:D}/{message.Id}", Header = request.Label, Date = message.Date, Priority = message.Priority,
            Icon = info.Icon, Accent = info.Accent, Title = NotificationText.EmojiPrefix(message.Tags) + (AlertBand.EmptyToNull(message.Title) ?? request.Label),
            Blocks = message.Body.Length == 0 ? [] : [new TextBlock(message.Body, message.Ntfy.IsMarkdown)],
            Tags = Emoji.Split(message.Tags).OtherTags, Attachment = attachment, Buttons = buttons,
            TimeoutSec = message.Priority == 5 && settings.StickyForUrgent ? 0 : settings.TimeoutSec,
            Level = settings.Level, Position = settings.Position, TopicId = message.TopicId, MessageId = message.Id, CopyText = message.Body,
            TriggerItem = message,
        };
    }

    public static PopupContent Flood(Guid topicId, string label, int count, DateTimeOffset? now = null) => new()
    {
        Key = $"flood-{topicId:D}", Header = label, Date = now ?? DateTimeOffset.Now, Icon = "rectangle.stack.fill",
        Accent = PopupAccent.Warning, Title = $"{count} more message{(count == 1 ? "" : "s")}",
        Blocks = [new TextBlock("This topic is busy. NtfyBar is holding further alerts until it calms down; every message is in History.")],
        Buttons = [new("history", "Open History", new PopupAction.ShowHistory(), PopupButtonStyle.Prominent),
            new("dismiss", "Dismiss", new PopupAction.Dismiss())],
        TopicId = topicId,
    };

    private static string ByteSize(long bytes)
    {
        var units = new[] { "bytes", "KB", "MB", "GB", "TB", "PB", "EB" };
        var unit = 0;
        var size = (double)bytes;
        while (size >= 1000 && unit < units.Length - 1) { size /= 1000; unit++; }
        return $"{size.ToString(unit < 2 ? "0" : "0.##", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}

/// <summary>Builds an explicit sender button request. The caller uses a client without cookies, redirects or server credentials.</summary>
public static class HttpAction
{
    public static HttpRequestMessage? RequestFor(NtfyAction action)
    {
        if (action.Action != "http" || SafeOpen.Url(action.Url) is not { } url) return null;
        try
        {
            var method = new HttpMethod((AlertBand.EmptyToNull(action.Method) ?? "POST").ToUpperInvariant());
            var request = new HttpRequestMessage(method, url);
            if (action.Body is not null && method != HttpMethod.Get)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(action.Body));
            }
            foreach (var (key, value) in action.Headers ?? [])
            {
                if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(key, value))
                    request.Content?.Headers.TryAddWithoutValidation(key, value);
            }
            return request;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return null; }
    }
}
