using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public abstract record Effect
{
    public sealed record Notify(RecentItem Message, string Label) : Effect;
    public sealed record Popup(PopupRequest Request) : Effect;
    public sealed record PluginPopup(PopupContent Content) : Effect
    {
        public PopupRequest? Fallback { get; init; }
    }
    public sealed record SummaryPopup(Guid TopicId, string Label, int Count) : Effect;
    public sealed record SummaryNotification(Guid TopicId, string Label, int Count) : Effect;
    public sealed record FloodNotification(Guid TopicId, string Label) : Effect;
    public sealed record Copy(string Text) : Effect
    {
        public long ArrivalOrder { get; init; }
        [JsonIgnore]
        public RecentItem? Source { get; init; }
    }
    public sealed record Attachment(RecentItem Message, double? CopyAfterSec) : Effect
    {
        public Guid? DeliveryId { get; init; }
        public bool NotifyWhenSaved { get; init; }
        public bool Silent { get; init; }
    }
    public sealed record PlaySound(string Name) : Effect;
    public sealed record RunCommand(CommandSettings Settings, RecentItem Message, string Label, CommandOutput? Output = null) : Effect
    {
        public Guid? DeliveryId { get; init; }
        internal string? RuleKey { get; init; }
    }
    public sealed record OpenUrl(Uri Url) : Effect
    {
        [JsonIgnore]
        public RecentItem? Source { get; init; }
    }
    public sealed record Publish(PublishRequest Request, string RateKey = "rules") : Effect
    {
        internal RecentItem? Source { get; init; }
    }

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
        public Guid? BurstId { get; set; }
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
        if (state.Recent.Count <= threshold) return null;
        state.BurstId = Guid.NewGuid();
        return ++state.Suppressed;
    }

    public Guid? BurstId(Guid topicId) => _topics.GetValueOrDefault(topicId)?.BurstId;

    internal void Forget(Guid topicId) => _topics.Remove(topicId);
}

public sealed class MessageDispatcher(RuleEngine? rules = null, FloodGuard? flood = null)
{
    private readonly object _state = new();
    private readonly FloodGuard _flood = flood ?? new();
    private readonly Dictionary<Guid, int> _catchUpCounts = [];
    public RuleEngine Rules { get; } = rules ?? new();

    public sealed record Decision(IReadOnlyList<Effect> Effects, string? NotShown);

    public Guid? FloodId(Guid topicId)
    {
        lock (_state) return _flood.BurstId(topicId);
    }

    public Decision Decide(RecentItem message, AppConfig config, DateTimeOffset now) =>
        CompleteDecision(message, config, now, receivedAt: now);

    public bool HasPendingCatchUp { get { lock (_state) return _catchUpCounts.Count != 0; } }

    public IReadOnlyList<Effect> Handle(RecentItem message, AppConfig config, DateTimeOffset now) =>
        Decide(message, config, now).Effects;

    internal IReadOnlyList<Effect> Complete(RecentItem message, AppConfig config, DateTimeOffset now,
        List<Effect>? planned = null, bool defaultsOnly = false, DateTimeOffset? receivedAt = null,
        IReadOnlySet<Guid>? suppressedPublishSteps = null) =>
        CompleteDecision(message, config, now, planned, defaultsOnly, receivedAt, suppressedPublishSteps).Effects;

    internal Decision CompleteDecision(RecentItem message, AppConfig config, DateTimeOffset now,
        List<Effect>? planned = null, bool defaultsOnly = false, DateTimeOffset? receivedAt = null,
        IReadOnlySet<Guid>? suppressedPublishSteps = null)
    {
        if (message.Sent || config.Topic(message.TopicId) is not { Enabled: true } topic) return new([], null);
        if (IsMissed(message, topic))
        {
            CountMissed(topic.Id);
            return new([], "away");
        }
        if (planned is null)
        {
            var outcome = defaultsOnly ? new RuleOutcome([], false) : Rules.Evaluate(message, topic, config, suppressedPublishSteps);
            planned = outcome.SkipTopicDefaults ? [] : Plan(message, topic, config).ToList();
            planned.AddRange(outcome.Effects);
        }
        var effects = Finish(topic, config, now, receivedAt ?? message.ReceivedAt, planned, out var notShown);
        return new(effects, notShown);
    }

    internal static bool IsMissed(RecentItem message, TopicConfig topic) =>
        !topic.ProcessMissed && (message.IsCatchUp || message.Message.Handling == Handling.Missed);

    internal async ValueTask<List<Effect>> SelectAsync(RecentItem message, TopicConfig topic, AppConfig config,
        IReadOnlyList<Rule> rules, CancellationToken token, Func<ProviderDescriptor, bool> cardAvailable, Func<int>? bridgeSendCount = null,
        Action<List<Effect>>? drainBridgeEffects = null)
    {
        var outcome = await Rules.EvaluateAsync(message, topic, config, token, rules, bridgeSendCount, drainBridgeEffects).ConfigureAwait(false);
        var effects = outcome.SkipTopicDefaults ? [] : Plan(message, topic, config).ToList();
        if (!outcome.SkipTopicDefaults)
            await ReplaceCard(effects, message, topic, config, token, preview: false, cardAvailable).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        drainBridgeEffects?.Invoke(effects);
        effects.AddRange(outcome.Effects);
        return effects;
    }

    public async ValueTask<IReadOnlyList<Effect>> PlanPreviewAsync(RecentItem message, TopicConfig topic, AppConfig config,
        CancellationToken token = default, Func<ProviderDescriptor, bool>? cardAvailable = null)
    {
        var effects = Plan(message, topic, config).ToList();
        await ReplaceCard(effects, message, topic, config, token, preview: true, cardAvailable).ConfigureAwait(false);
        return effects;
    }

    private async ValueTask ReplaceCard(List<Effect> effects, RecentItem message, TopicConfig topic, AppConfig config,
        CancellationToken token, bool preview, Func<ProviderDescriptor, bool>? cardAvailable)
    {
        var slot = effects.FindIndex(effect => effect is Effect.Popup);
        if (slot < 0) return;
        var (rendered, popup) = await RenderCard(message, topic, config, token, preview, cardAvailable).ConfigureAwait(false);
        if (!rendered) return;
        if (popup is not null) effects[slot] = popup with { Fallback = ((Effect.Popup)effects[slot]).Request };
        else effects.RemoveAt(slot);
    }

    public async ValueTask<Effect.PluginPopup?> PlanCard(RecentItem message, TopicConfig topic, AppConfig config,
        CancellationToken token = default, bool preview = false) =>
        (await RenderCard(message, topic, config, token, preview, null).ConfigureAwait(false)).Popup;

    private async ValueTask<(bool Rendered, Effect.PluginPopup? Popup)> RenderCard(RecentItem message, TopicConfig topic,
        AppConfig config, CancellationToken token, bool preview, Func<ProviderDescriptor, bool>? cardAvailable)
    {
        if (!topic.Band(message.Priority).ShowsPopup || topic.Popup.Card is not { } card
            || Rules.Registry.Descriptors.GetValueOrDefault(card.ProviderId) is not { IsPluginCard: true, Available: true } descriptor
            || cardAvailable?.Invoke(descriptor) == false)
            return (false, null);
        try
        {
            var output = await Rules.Registry.RunAsync(card.ProviderId, new ProviderContext(message, topic, config, preview) { DeclaredParametersOnly = true }, card.Params, token)
                .ConfigureAwait(false);
            return (true, output.Effects.OfType<Effect.PluginPopup>().FirstOrDefault());
        }
        catch (ProviderException) { return (false, null); }
    }

    internal void CountMissed(Guid topicId)
    {
        lock (_state) _catchUpCounts[topicId] = _catchUpCounts.GetValueOrDefault(topicId) + 1;
    }

    private IReadOnlyList<Effect> Finish(TopicConfig topic, AppConfig config, DateTimeOffset now, DateTimeOffset receivedAt, List<Effect> effects) =>
        Finish(topic, config, now, receivedAt, effects, out _);

    private IReadOnlyList<Effect> Finish(TopicConfig topic, AppConfig config, DateTimeOffset now, DateTimeOffset receivedAt,
        List<Effect> effects, out string? notShown)
    {
        lock (_state)
        {
            var hadAlert = effects.Any(IsAlert);
            notShown = hadAlert ? null : "off";
            if (hadAlert && _flood.Record(topic.Id, receivedAt) is { } collapsed)
            {
                notShown = "flood";
                var hadPopup = effects.Any(e => e is Effect.Popup or Effect.PluginPopup);
                var hadNotify = effects.Any(e => e is Effect.Notify);
                effects.RemoveAll(e => IsAlert(e) || e is Effect.PlaySound);
                if (collapsed == 1 && hadNotify) effects.Add(new Effect.FloodNotification(topic.Id, topic.DisplayLabel));
                if (hadPopup) effects.Add(new Effect.SummaryPopup(topic.Id, topic.DisplayLabel, collapsed));
            }

            var muted = topic.IsMuted(now);
            var paused = config.IsPaused(now);
            if (muted) effects.RemoveAll(e => e.IsMutable);
            if (paused) effects.RemoveAll(e => e.Interrupts);
            if (hadAlert)
            {
                if (muted) notShown = "muted";
                else if (paused) notShown = "paused";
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
        || !string.IsNullOrWhiteSpace(topic.Command?.Command);

    public IReadOnlyList<Effect> Plan(RecentItem message, TopicConfig topic, AppConfig config)
    {
        var effects = new List<Effect>();
        var band = topic.Band(message.Priority);
        if (band.ShowsNotification) effects.Add(new Effect.Notify(message, topic.DisplayLabel));
        if (band.ShowsPopup)
            effects.Add(new Effect.Popup(new PopupRequest(message, topic.DisplayLabel, topic.Popup.Settings(band.TimeoutSec))));
        if (!string.IsNullOrEmpty(band.Sound)) effects.Add(new Effect.PlaySound(band.Sound));
        if (topic.CopyToClipboard && (message.Message.Kind != ClipKind.TextAttachment || message.Text is not null))
            effects.Add(new Effect.Copy(message.Body));
        if (topic.DownloadAttachments && message.Ntfy.Attachment is { } attachment && attachment.Size is not > AttachmentDownloader.MaxBytes
            && message.Message.Kind is not (ClipKind.Text or ClipKind.ExpiredAttachment) && (message.Message.Kind != ClipKind.TextAttachment || message.Text is null))
            effects.Add(new Effect.Attachment(message, topic.CopyAttachment ? (topic.CopyToClipboard ? 1 : 0) : null));
        if (topic.Command is { } command && !string.IsNullOrWhiteSpace(command.Command))
            effects.Add(new Effect.RunCommand(command, message, topic.DisplayLabel));
        return effects;
    }

    public static bool IsAlert(Effect effect) => effect is Effect.Notify or Effect.Popup or Effect.PluginPopup;
}
