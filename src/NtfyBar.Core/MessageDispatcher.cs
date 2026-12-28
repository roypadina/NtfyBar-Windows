using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public abstract record Effect
{
    public sealed record Notify(RecentItem Message, string Label) : Effect;
    public sealed record Popup(PopupRequest Request) : Effect;
    public sealed record PluginPopup(PopupContent Content) : Effect;
    public sealed record SummaryPopup(Guid TopicId, string Label, int Count) : Effect;
    public sealed record SummaryNotification(Guid TopicId, string Label, int Count) : Effect;
    public sealed record FloodNotification(Guid TopicId, string Label) : Effect;
    public sealed record Copy(string Text) : Effect;
    public sealed record Attachment(RecentItem Message, double? CopyAfterSec) : Effect;
    public sealed record PlaySound(string Name) : Effect;
    public sealed record RunCommand(CommandSettings Settings, RecentItem Message, string Label, CommandOutput? Output = null) : Effect;
    public sealed record OpenUrl(Uri Url) : Effect;
    public sealed record Publish(PublishRequest Request, string RateKey = "rules") : Effect;

    public bool Interrupts => this is not (Copy or Attachment or Publish);
    public bool IsMutable => Interrupts && this is not RunCommand;
}

public sealed record PopupRequest(RecentItem Message, string Label, PopupSettings Settings, IReadOnlyList<PopupButton>? ExtraButtons = null);
public enum PopupButtonStyle { Default, Prominent, Destructive }
public sealed record PopupButton(string Id, string Label, PopupButtonStyle Style = PopupButtonStyle.Default,
    [property: JsonPropertyName("openURL")] string? OpenUrl = null, string? Copy = null);

public sealed record PublishFile(string Name, byte[] Data);
public sealed record PublishRequest(
    Guid TopicId, string Message, string? Title = null, int Priority = 3, IReadOnlyList<string>? Tags = null,
    string? Click = null, int? Delay = null, PublishFile? File = null, bool CopyButton = false);

public sealed class FloodGuard(int threshold = 5, TimeSpan? window = null)
{
    private sealed class TopicState
    {
        public Queue<DateTimeOffset> Recent { get; } = new();
        public DateTimeOffset Last { get; set; }
        public int Suppressed { get; set; }
    }

    private readonly TimeSpan _window = window ?? TimeSpan.FromSeconds(10);
    private readonly Dictionary<Guid, TopicState> _topics = [];

    public int? Record(Guid topicId, DateTimeOffset now)
    {
        if (!_topics.TryGetValue(topicId, out var state) || now - state.Last >= _window)
            _topics[topicId] = state = new TopicState();
        state.Last = now;
        if (state.Suppressed > 0) return ++state.Suppressed;
        while (state.Recent.TryPeek(out var time) && now - time >= _window)
            state.Recent.Dequeue();
        state.Recent.Enqueue(now);
        return state.Recent.Count > threshold ? ++state.Suppressed : null;
    }

    internal void Forget(Guid topicId) => _topics.Remove(topicId);
}

public sealed class MessageDispatcher(RuleEngine? rules = null, FloodGuard? flood = null)
{
    private readonly object _state = new();
    private readonly FloodGuard _flood = flood ?? new();
    private readonly Dictionary<Guid, int> _catchUpCounts = [];
    public RuleEngine Rules { get; } = rules ?? new();

    public bool HasPendingCatchUp { get { lock (_state) return _catchUpCounts.Count != 0; } }

    public IReadOnlyList<Effect> Handle(RecentItem message, AppConfig config, DateTimeOffset now)
    {
        if (Begin(message, config) is not { } topic) return [];
        var outcome = Rules.Evaluate(message, topic, config);
        var effects = outcome.SkipTopicDefaults ? [] : Plan(message, topic, config).ToList();
        effects.AddRange(outcome.Effects);
        return Finish(topic, config, now, effects);
    }

    internal async ValueTask<IReadOnlyList<Effect>> HandleAsync(RecentItem message, Func<AppConfig> current,
        Func<DateTimeOffset> clock, CancellationToken token)
    {
        var config = current();
        if (Begin(message, config) is not { } topic) return [];
        var outcome = await Rules.EvaluateAsync(message, topic, config, token);
        token.ThrowIfCancellationRequested();
        config = current();
        if (config.Topic(topic.Id) is not { Enabled: true } latest) return [];
        var effects = outcome.SkipTopicDefaults ? [] : Plan(message, latest, config).ToList();
        if (!outcome.SkipTopicDefaults && await PlanCard(message, latest, config, token) is { } card)
            effects.Insert(latest.Band(message.Priority).ShowsNotification ? 1 : 0, card);
        token.ThrowIfCancellationRequested();
        config = current();
        if (config.Topic(topic.Id) is not { Enabled: true } finalTopic) return [];
        effects.AddRange(outcome.Effects);
        return Finish(finalTopic, config, clock(), effects);
    }

    public async ValueTask<Effect.PluginPopup?> PlanCard(RecentItem message, TopicConfig topic, AppConfig config,
        CancellationToken token = default, bool preview = false)
    {
        if (!topic.Band(message.Priority).ShowsPopup || topic.Popup.Card is not { } card
            || Rules.Registry.Descriptors.GetValueOrDefault(card.ProviderId) is not { IsPluginCard: true, Available: true })
            return null;
        try
        {
            var output = await Rules.Registry.RunAsync(card.ProviderId, new(message, topic, config, preview), card.Params, token);
            return output.Effects.OfType<Effect.PluginPopup>().FirstOrDefault();
        }
        catch (ProviderException) { return null; }
    }

    private TopicConfig? Begin(RecentItem message, AppConfig config)
    {
        if (message.Sent || config.Topic(message.TopicId) is not { Enabled: true } topic) return null;
        if (message.Message.Handling != Handling.Missed || topic.ProcessMissed) return topic;
        lock (_state) _catchUpCounts[topic.Id] = _catchUpCounts.GetValueOrDefault(topic.Id) + 1;
        return null;
    }

    private IReadOnlyList<Effect> Finish(TopicConfig topic, AppConfig config, DateTimeOffset now, List<Effect> effects)
    {
        lock (_state)
        {
            if (topic.IsMuted(now)) effects.RemoveAll(e => e.IsMutable);
            if (config.IsPaused(now)) effects.RemoveAll(e => e.Interrupts);

            if (effects.Any(IsAlert) && _flood.Record(topic.Id, now) is { } collapsed)
            {
                var hadPopup = effects.Any(e => e is Effect.Popup or Effect.PluginPopup);
                var hadNotify = effects.Any(e => e is Effect.Notify);
                effects.RemoveAll(e => IsAlert(e) || e is Effect.PlaySound);
                if (collapsed == 1 && hadNotify) effects.Add(new Effect.FloodNotification(topic.Id, topic.DisplayLabel));
                if (hadPopup) effects.Add(new Effect.SummaryPopup(topic.Id, topic.DisplayLabel, collapsed));
            }
            return effects;
        }
    }

    public IReadOnlyList<Effect> FlushCatchUp(AppConfig config, DateTimeOffset now)
    {
        KeyValuePair<Guid, int>[] counts;
        lock (_state)
        {
            counts = _catchUpCounts.OrderBy(p => p.Key).ToArray();
            _catchUpCounts.Clear();
        }
        if (config.IsPaused(now)) return [];
        return [.. counts.Where(p => config.Topic(p.Key) is { Enabled: true } topic && !topic.IsMuted(now) && ActsOnMessages(topic))
            .Select(p => new Effect.SummaryNotification(p.Key, config.Topic(p.Key)!.DisplayLabel, p.Value))];
    }

    internal void Forget(Guid topicId)
    {
        lock (_state)
        {
            _catchUpCounts.Remove(topicId);
            _flood.Forget(topicId);
        }
    }

    private static bool ActsOnMessages(TopicConfig topic) =>
        topic.NotifiesSomewhere || topic.PopsUpSomewhere || topic.CopyToClipboard || topic.DownloadAttachments
        || !string.IsNullOrWhiteSpace(topic.Command?.Command) || TopicConfig.Priorities.Any(p => !string.IsNullOrEmpty(topic.Band(p).Sound));

    public IReadOnlyList<Effect> Plan(RecentItem message, TopicConfig topic, AppConfig config)
    {
        var effects = new List<Effect>();
        var band = topic.Band(message.Priority);
        if (band.ShowsNotification) effects.Add(new Effect.Notify(message, topic.DisplayLabel));
        if (band.ShowsPopup && topic.Popup.Card is null)
            effects.Add(new Effect.Popup(new PopupRequest(message, topic.DisplayLabel, topic.Popup.Settings(band.TimeoutSec))));
        if (!string.IsNullOrEmpty(band.Sound)) effects.Add(new Effect.PlaySound(band.Sound));
        if (topic.CopyToClipboard && (message.Message.Kind != ClipKind.TextAttachment || message.Text is not null))
            effects.Add(new Effect.Copy(message.Body));
        if (topic.DownloadAttachments && message.Ntfy.Attachment is { } attachment && attachment.Size is not > AttachmentDownloader.MaxBytes
            && message.Message.Kind != ClipKind.ExpiredAttachment && (message.Message.Kind != ClipKind.TextAttachment || message.Text is null))
            effects.Add(new Effect.Attachment(message, topic.CopyAttachment ? (topic.CopyToClipboard ? 1 : 0) : null));
        if (topic.Command is { } command && !string.IsNullOrWhiteSpace(command.Command))
            effects.Add(new Effect.RunCommand(command, message, topic.DisplayLabel));
        return effects;
    }

    public static bool IsAlert(Effect effect) => effect is Effect.Notify or Effect.Popup or Effect.PluginPopup;
}
