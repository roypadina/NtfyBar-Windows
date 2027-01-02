using System.Security.Cryptography;
using System.Text.Json;
using PadinaKit;

namespace NtfyBar.Core;

public sealed partial class Engine
{
    private const int DispatchesPerTopic = 200;
    private const int DispatchesTotal = 1000;

    private sealed class PendingDispatch(RecentItem item, bool fetchText)
    {
        internal RecentItem Item { get; } = item;
        internal bool FetchText { get; set; } = fetchText;
        internal bool SkipPlugins { get; set; }
        internal bool DefaultsOnly { get; set; }
        internal HashSet<Guid>? SuppressedPublishSteps { get; set; }
        internal bool Dropped { get; set; }
        internal string? PlanKey { get; set; }
        internal List<Effect> BridgeEffects { get; } = [];
        internal int Sends;
        internal bool PluginMayHaveSent { get; set; }
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenSource? Work { get; set; }
        internal CancellationTokenSource? TextFetch { get; set; }
        internal CancellationTokenSource? PluginCall { get; set; }
    }

    private readonly Dictionary<HistoryKey, PendingDispatch> _pendingDispatches = [];
    private readonly Dictionary<Guid, Queue<PendingDispatch>> _topicDispatches = [];
    private readonly HashSet<Guid> _runningDispatches = [];
    private readonly Dictionary<Guid, long> _popupRevisions = [];
    private readonly Dictionary<Guid, string> _planKeys = [];
    private readonly AsyncLocal<PendingDispatch?> _pluginDispatch = new();
    private readonly Dictionary<CancellationTokenSource, HistoryKey> _buttonCalls = [];

    private bool DispatchQueueFull(Guid topicId) =>
        _pendingDispatches.Count >= DispatchesTotal || _topicDispatches.GetValueOrDefault(topicId)?.Count >= DispatchesPerTopic;

    private void EnqueueDispatch(RecentItem item, bool fetchText, bool skipPlugins, bool defaultsOnly = false, bool start = true,
        HashSet<Guid>? suppressedPublishSteps = null)
    {
        if (item.Sent) return;
        var topicId = item.TopicId;
        if (DispatchQueueFull(topicId))
        {
            item.Message = item.Message with { Handling = Handling.Missed };
            History.Touch();
            return;
        }
        var pending = new PendingDispatch(item, fetchText)
            { SkipPlugins = skipPlugins, DefaultsOnly = defaultsOnly, SuppressedPublishSteps = suppressedPublishSteps };
        _pendingDispatches.Add(item.Key, pending);
        if (!_topicDispatches.TryGetValue(topicId, out var queue)) _topicDispatches[topicId] = queue = new();
        queue.Enqueue(pending);

        if (!skipPlugins && !_pluginsStopping && item.Message.Handling == Handling.Live
            && Config.Topic(topicId) is { } topic && HasPluginWork(item, topic))
            pending.PlanKey = PluginPlanKey(topic);
        else pending.SkipPlugins = true;

        JournalChanged();
        if (start) PumpDispatch(topicId);
    }

    private bool HasPluginWork(RecentItem item, TopicConfig topic)
    {
        var registry = Dispatcher.Rules.Registry;
        return (topic.Band(item.Priority).ShowsPopup && topic.Popup.Card is { } card && IsPlugin(card.ProviderId))
            || Dispatcher.Rules.Rules.Any(rule => Applies(rule, topic.Id)
                && rule.Conditions.Concat(rule.Actions).Any(step => IsPlugin(step.ProviderId)));

        bool IsPlugin(string id) => registry.Descriptors.GetValueOrDefault(id) is { PackageId: not null, Available: true };
    }

    private static bool Applies(Rule rule, Guid topicId) =>
        rule.Enabled && (rule.TopicIds.Count == 0 || rule.TopicIds.Contains(topicId));

    // Only the head of a topic's queue can select or deliver effects, including when no plugin is enabled.
    private void PumpDispatch(Guid topicId)
    {
        if (_lifetime is not { } generation || !_runningDispatches.Add(topicId)) return;
        var queue = _topicDispatches[topicId];
        while (queue.TryPeek(out var pending))
        {
            var item = pending.Item;
            if (!pending.Dropped && CanDeliver(item))
            {
                var config = Config;
                var topic = config.Topic(topicId)!;
                pending.FetchText = pending.FetchText && CanFetchText(topic);
                if (!pending.FetchText && pending.SkipPlugins)
                {
                    FinishDispatch(queue, pending);
                    continue;
                }
                pending.Work = CancellationTokenSource.CreateLinkedTokenSource(generation.Token);
                var token = pending.Work.Token;
                if (pending.FetchText) pending.TextFetch = CancellationTokenSource.CreateLinkedTokenSource(token);
                var textToken = pending.TextFetch?.Token;
                var rules = Dispatcher.Rules.Rules;
                if (!pending.SkipPlugins)
                    pending.PluginCall = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pluginToken = pending.PluginCall?.Token;
                _ = Task.Run(() => DispatchAsync(pending, config, topic, rules, generation, token, pluginToken, textToken));
                return;
            }
            FinishDispatch(queue, pending);
        }
        _runningDispatches.Remove(topicId);
        _topicDispatches.Remove(topicId);
    }

    private async Task DispatchAsync(PendingDispatch pending, AppConfig config, TopicConfig topic, IReadOnlyList<Rule> rules,
        CancellationTokenSource generation, CancellationToken lifetime, CancellationToken? pluginToken, CancellationToken? textToken)
    {
        var item = pending.Item;
        List<Effect>? effects = null;
        try
        {
            if (textToken is { } fetch)
            {
                DownloadResult? fetched = null;
                var useShortText = false;
                try
                {
                    fetch.ThrowIfCancellationRequested();
                    if (Attachment(item.Message) is { } attachment)
                        fetched = await _downloader.DownloadTextAsync(attachment, config.Server(item.Message.ServerId), fetch)
                            .WaitAsync(TimeSpan.FromSeconds(60), _timeProvider, fetch).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    useShortText = true;
                    lock (_gate)
                        if (_lifetime == generation) pending.TextFetch?.Cancel();
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { useShortText = true; }
                lock (_gate)
                {
                    if (_lifetime != generation || pending.Dropped || !CanDeliver(item)) return;
                    pending.FetchText = false;
                    if (fetched is { Status: DownloadStatus.Saved, Text: { } text } && CanFetchText(Config.Topic(item.TopicId)!))
                        item.Text = text;
                    else if (useShortText)
                    {
                        item.Message = item.Message with { Kind = ClipKind.Text };
                        item.Text = item.Ntfy.Message ?? "";
                    }
                    else if (item.Message.Handling == Handling.Live) item.Message = item.Message with { Kind = ClipKind.File };
                    History.Touch();
                }
            }
            if (pluginToken is { IsCancellationRequested: false } token)
            {
                _pluginDispatch.Value = pending;
                try
                {
                    effects = await Dispatcher.SelectAsync(item, topic, config, rules, token, CanRenderCard,
                        () => Volatile.Read(ref pending.Sends), DrainBridgeEffects).AsTask()
                        .WaitAsync(token).ConfigureAwait(false);
                }
                finally { _pluginDispatch.Value = null; }
            }
        }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested && pluginToken?.IsCancellationRequested != true)
                _log.Warn($"message dispatch failed ({ex.GetType().Name})");
        }
        finally
        {
            OnContext(generation, () =>
            {
                try { FinishDispatch(_topicDispatches[item.TopicId], pending, effects); }
                finally
                {
                    _runningDispatches.Remove(item.TopicId);
                    PumpDispatch(item.TopicId);
                }
            });
        }

        void DrainBridgeEffects(List<Effect> selected)
        {
            lock (_gate)
            {
                selected.AddRange(pending.BridgeEffects);
                pending.BridgeEffects.Clear();
            }
        }
    }

    private void FinishDispatch(Queue<PendingDispatch> queue, PendingDispatch pending, List<Effect>? effects = null)
    {
        var item = pending.Item;
        try
        {
            queue.Dequeue();
            _pendingDispatches.Remove(item.Key);
            pending.PluginCall?.Dispose();
            pending.TextFetch?.Dispose();
            pending.Work?.Dispose();
            JournalChanged();
            if (!pending.Dropped && CanDeliver(item))
            {
                var topic = Config.Topic(item.TopicId)!;
                if (item.IsCatchUp)
                    item.Message = item.Message with { Handling = topic.ProcessMissed ? Handling.Live : Handling.Missed };
                var defaultsOnly = pending.DefaultsOnly && pending.SuppressedPublishSteps is null;
                var now = _clock();
                var decision = Dispatcher.CompleteDecision(item, Config, now, pending.SkipPlugins ? null : effects, defaultsOnly,
                    suppressedPublishSteps: pending.SuppressedPublishSteps);
                if (decision.NotShown is { } code)
                    Record(new(now, NoticeWhat.NotShown, NoticeWho.App, code), item);
                var selected = decision.Effects;
                var revision = _popupRevisions.GetValueOrDefault(item.TopicId);
                if (selected.Any(effect => effect is Effect.PluginPopup))
                    selected = [.. selected.Select(effect => effect is Effect.PluginPopup popup
                        ? popup with { Content = popup.Content with { TriggerRevision = revision, TriggerItem = item } } : effect)];
                Deliver(item, selected);
            }
        }
        catch (Exception ex) { _log.Warn($"message effects failed ({ex.GetType().Name})"); }
        finally { pending.Done.TrySetResult(); }
    }

    private void SkipPluginWork(PendingDispatch pending, bool defaultsOnly = false)
    {
        pending.SkipPlugins = true;
        pending.BridgeEffects.Clear();
        pending.DefaultsOnly |= defaultsOnly;
        pending.PluginCall?.Cancel();
        JournalChanged();
    }

    private void InvalidateTopic(Guid topicId, bool subscriptionChanged, bool defaultsOnly = true, Guid[]? changedPublishSteps = null)
    {
        _planKeys.Remove(topicId);
        _popupRevisions[topicId] = _popupRevisions.GetValueOrDefault(topicId) + 1;
        if (_topicDispatches.TryGetValue(topicId, out var queue))
            foreach (var pending in queue)
            {
                if (subscriptionChanged) DropDispatch(pending);
                else
                {
                    if (changedPublishSteps is { Length: > 0 })
                    {
                        (pending.SuppressedPublishSteps ??= []).UnionWith(changedPublishSteps);
                        JournalChanged();
                    }
                    if (!pending.SkipPlugins) SkipPluginWork(pending, defaultsOnly);
                }
            }
        foreach (var (call, key) in _buttonCalls)
            if (key.TopicId == topicId) call.Cancel();
    }

    private void DropDispatch(PendingDispatch pending)
    {
        pending.Dropped = true;
        SkipPluginWork(pending);
        pending.Work?.Cancel();
    }

    private void OnRowsDeleted(IReadOnlyList<HistoryKey> keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (_pendingDispatches.TryGetValue(key, out var pending))
                    DropDispatch(pending);
                foreach (var (call, trigger) in _buttonCalls)
                    if (trigger == key) call.Cancel();
            }
        }
    }

    private string PluginPlanKey(TopicConfig topic)
    {
        if (_planKeys.TryGetValue(topic.Id, out var key)) return key;
        var plan = JsonSerializer.SerializeToUtf8Bytes(new
        {
            TopicEffects = TopicEffects(topic),
            Rules = Dispatcher.Rules.Rules.Where(rule => Applies(rule, topic.Id)),
        }, Json.Compact);
        return _planKeys[topic.Id] = Convert.ToHexString(SHA256.HashData(plan));
    }

    private void InvalidateChangedRules(IReadOnlyList<Rule> previous, IReadOnlyList<Rule> current)
    {
        if (_lifetime is null) return;
        foreach (var topic in Config.Topics)
        {
            if (RulePlan(previous, topic.Id) != RulePlan(current, topic.Id))
            {
                var oldSteps = PublishSteps(previous, topic.Id).ToArray();
                var changedPublishSteps = PublishSteps(current, topic.Id)
                    .Where(step => oldSteps.Any(old => old.Id == step.Id && old.Target != step.Target))
                    .Select(step => step.Id).ToArray();
                InvalidateTopic(topic.Id, subscriptionChanged: false, changedPublishSteps: changedPublishSteps);
            }
        }

        static string RulePlan(IReadOnlyList<Rule> rules, Guid id) =>
            JsonSerializer.Serialize(rules.Where(rule => Applies(rule, id)), Json.Compact);
    }

    private void InvalidateChangedTopics(AppConfig previous, AppConfig current)
    {
        foreach (var topic in previous.Topics)
        {
            var id = topic.Id;
            if (Subscription(previous, id) != Subscription(current, id))
                InvalidateTopic(id, subscriptionChanged: true);
            else if (current.Topic(id) is { } updated)
            {
                var changedPublishSteps = PublishSteps(Dispatcher.Rules.Rules, id)
                    .Where(step => Subscription(previous, step.Target) != Subscription(current, step.Target))
                    .Select(step => step.Id)
                    .Distinct().ToArray();
                if (TopicEffects(topic) != TopicEffects(updated) || changedPublishSteps.Length > 0)
                    InvalidateTopic(id, subscriptionChanged: false, defaultsOnly: false, changedPublishSteps: changedPublishSteps);

                if (!CanFetchText(updated) && _topicDispatches.TryGetValue(id, out var queue))
                    foreach (var pending in queue) pending.TextFetch?.Cancel();
            }
        }
    }

    private static IEnumerable<(Guid Id, Guid Target)> PublishSteps(IReadOnlyList<Rule> rules, Guid topicId) =>
        rules.Where(rule => Applies(rule, topicId)).SelectMany(rule => rule.Actions)
            .Where(step => step.ProviderId == "builtin.publish")
            .Select(step => (step.Id, Guid.TryParse(step.Params.String("topicId"), out var target) ? target : Guid.Empty));

    private static bool CanFetchText(TopicConfig topic) => topic.CopyToClipboard || topic.DownloadAttachments;

    private static string TopicEffects(TopicConfig topic) => JsonSerializer.Serialize(new
    {
        topic.DisplayLabel, topic.CopyToClipboard, topic.DownloadAttachments, topic.CopyAttachment, topic.ProcessMissed,
        topic.Command, topic.Popup, Bands = TopicConfig.Priorities.Select(topic.Band),
    }, Json.Compact);

    public bool CanRenderCard(ProviderDescriptor descriptor) =>
        descriptor.PackageId is { } id && Plugins?.Package(id) is { } package
            ? PluginManager.Granted(package, Config.Plugins, "ui") : Plugins is null;

    public bool CanUsePopup(PopupContent content)
    {
        lock (_gate)
        {
            if (content.IsPreview) return true;
            if (content.TopicId is not { } topicId || content.MessageId is not { } messageId) return true;
            if (content.Plugin is not null && Plugins?.CanShow(content) != true) return false;
            if (content.Plugin is not null && content.TriggerRevision is { } revision
                && revision != _popupRevisions.GetValueOrDefault(topicId)) return false;
            var item = History.Find(topicId, messageId);
            if (content.Plugin is null && item is null && content.TriggerItem is { } original)
                return !History.IsDeleted(original.Key) && StillSubscribed(original);
            return item is not null && StillSubscribed(item) && (content.TriggerItem is null || ReferenceEquals(content.TriggerItem, item));
        }
    }
}
