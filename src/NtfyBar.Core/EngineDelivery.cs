using PadinaKit;

namespace NtfyBar.Core;

public sealed partial class Engine
{
    private readonly Dictionary<Guid, StoredCommand> _pendingCommands = [];
    private readonly Dictionary<Guid, StoredCommand> _claimedCommands = [];
    private readonly Dictionary<Guid, Effect.Attachment> _pendingAttachments = [];
    private long _clipboardOrder;

    public long ClipboardOrder => Interlocked.Read(ref _clipboardOrder);

    public void RememberClipboardOrder(long order)
    {
        lock (_gate)
        {
            if (order <= _clipboardOrder) return;
            Interlocked.Exchange(ref _clipboardOrder, order);
            JournalChanged();
        }
    }

    private void RestoreDeliveryState(AppConfig? config)
    {
        var persisted = config is not null ? _store.ReadHistory(config) : null;
        History.Load(persisted?.Items ?? [], persisted?.Deleted ?? []);
        _cursors.Clear();
        _baselines.Clear();
        _unbookmarked.Clear();
        _pendingDispatches.Clear();
        _topicDispatches.Clear();
        _planKeys.Clear();
        _runningDispatches.Clear();
        _pendingCommands.Clear();
        _claimedCommands.Clear();
        _pendingAttachments.Clear();
        _clipboardOrder = persisted?.ClipboardOrder ?? 0;
        _latestCopy = _clipboardOrder;
        _arrivalOrder = _clipboardOrder;
        if (config is not null && persisted is { } history)
        {
            foreach (var dispatch in history.PendingDispatches)
                if (dispatch.Message.ToItem(config) is { } row)
                    RestoreDispatch(row, dispatch);
            // Older records included running commands, so only records explicitly marked waiting are safe to resume.
            foreach (var command in history.PendingCommands)
                if (command.Waiting) _pendingCommands[command.Id] = command;
            foreach (var attachment in history.PendingAttachments)
                if (attachment.Message.ToItem(config) is { } row)
                    _pendingAttachments[attachment.Id] = new(History.Find(row.TopicId, row.Id) ?? row, attachment.CopyAfterSec)
                    { DeliveryId = attachment.Id, NotifyWhenSaved = attachment.NotifyWhenSaved, Silent = attachment.Silent };
            _arrivalOrder = history.Items.Select(i => i.ArrivalOrder).Concat(_pendingDispatches.Values.Select(p => p.Item.ArrivalOrder))
                .Concat(history.PendingCommands.Select(c => c.Message.ArrivalOrder))
                .Concat(history.PendingAttachments.Select(a => a.Message.ArrivalOrder))
                .Append(_clipboardOrder).Max();

            void RestoreDispatch(RecentItem row, StoredDispatch dispatch)
            {
                var item = History.Find(row.TopicId, row.Id) ?? row;
                _pendingDispatches.TryAdd(row.Key, new(item, dispatch.FetchText)
                {
                    SkipPlugins = dispatch.SkipPlugins || dispatch.PluginMayHaveSent,
                    DefaultsOnly = dispatch.DefaultsOnly,
                    PlanKey = dispatch.PlanKey,
                    SuppressedPublishSteps = dispatch.SuppressedPublishSteps?.ToHashSet(),
                });
            }
        }
        if (config is not null)
            foreach (var (key, cursor) in _store.LoadState())
                _cursors[key] = cursor;
        _writer.Restore(History.Version, _cursorVersion, _cursors.ToDictionary(p => p.Key, p => p.Value.Copy()));
        if (persisted is not null) JournalChanged();
    }

    /// <summary>Persists commands while waiting. Claims the entry durably before starting the runner.</summary>
    public void RunDeliveryCommand(Effect.RunCommand command, Action<string> onFailure, Action<CommandResult> onResult)
    {
        lock (_gate)
        {
            if (_lifetime is not { } generation || !CanDeliver(command.Message)) return;
            var id = command.DeliveryId ?? Guid.NewGuid();
            var message = StoredRecent.From(command.Message) with { Raw = command.Message.Ntfy.RawJson };
            _pendingCommands[id] = new(id, command.Settings, message, command.Label, command.Output,
                Waiting: true, RuleKey: command.RuleKey ?? (command.DeliveryId is null ? "" : null));
            JournalChanged();
            var token = generation.Token;
            Commands.Enqueue(new(command.Message.TopicId, Run, result =>
            {
                onResult(result);
                if (!result.Succeeded && command.Settings.NotifyOnFailure)
                    onFailure(result.Refusal ?? (result.TimedOut ? $"timed out after {command.Settings.TimeoutSec} s" : $"exit code {result.ExitCode}"));
            }, Discard));

            async Task<CommandResult> Run()
            {
                Task saved;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (!_pendingCommands.ContainsKey(id)) throw new OperationCanceledException();
                    saved = QueueSave();
                }
                try
                {
                    // Write a waiting record before attempting its removal. A stalled claim can leave this on disk.
                    await saved.WaitAsync(token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!_pendingCommands.Remove(id, out var waiting)) throw new OperationCanceledException();
                        JournalChanged();
                        if (!CanRun(command)) throw new OperationCanceledException();
                        _claimedCommands[id] = waiting;
                        saved = QueueSave();
                    }
                    await saved.WaitAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsStorageError(ex))
                {
                    lock (_gate)
                        if (_lifetime == generation && _claimedCommands.Remove(id, out var waiting) && CanRun(command))
                        {
                            _pendingCommands[id] = waiting;
                            JournalChanged();
                        }
                    return new(-1, false, "", "Could not save the command's delivery state");
                }

                Task<CommandResult> running;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (!_claimedCommands.Remove(id) || !CanRun(command)) throw new OperationCanceledException();
                    running = RunRecordedCommandAsync(command.Settings, command.Message, Config.Topic(command.Message.TopicId)!, token);
                }
                return await running.ConfigureAwait(false);
            }

            void Discard()
            {
                lock (_gate)
                    if (_lifetime == generation && _pendingCommands.Remove(id)) JournalChanged();
            }
        }
    }

    private bool CanRun(Effect.RunCommand command)
    {
        var item = command.Message;
        if (!CanDeliver(item) || Config.Topic(item.TopicId) is not { } topic) return false;
        if (MessageDispatcher.IsMissed(item, topic))
        {
            var row = History.Find(item.TopicId, item.Id) ?? item;
            if (row.Message.Handling != Handling.Missed)
            {
                row.Message = row.Message with { Handling = Handling.Missed };
                Dispatcher.CountMissed(topic.Id);
                ScheduleCatchUp();
                JournalChanged();
            }
            return false;
        }
        if (command.RuleKey is { Length: > 0 } key)
            return Dispatcher.Rules.Rules.Any(rule => Applies(rule, topic.Id) && RuleEngine.PlanKey(rule) == key);
        return SameCommand(topic.Command, command.Settings) ||
            command.RuleKey is null && command.DeliveryId is not null && Dispatcher.Rules.Evaluate(item, topic, Config).Effects
                .OfType<Effect.RunCommand>().Any(candidate => SameCommand(candidate.Settings, command.Settings) && candidate.Output == command.Output);

        static bool SameCommand(CommandSettings? current, CommandSettings queued) =>
            current is not null && (current with { Extra = null }) == (queued with { Extra = null });
    }

    public async Task PerformDeliveryAttachmentAsync(Effect.Attachment attachment, Func<Task> perform)
    {
        Guid id;
        CancellationToken lifetime;
        lock (_gate)
        {
            if (_lifetime is null || !CanDeliver(attachment.Message)) return;
            lifetime = _lifetime.Token;
            id = attachment.DeliveryId ?? Guid.NewGuid();
            _pendingAttachments[id] = attachment;
            JournalChanged();
        }
        await perform();
        lock (_gate)
            if (!lifetime.IsCancellationRequested && _pendingAttachments.Remove(id)) JournalChanged();
    }

    public async Task<PublishResult> PublishDeliveryAsync(Effect.Publish publish, CancellationToken ct)
    {
        (Guid ServerId, string Topic, string Address)? target;
        Task saved;
        lock (_gate)
        {
            target = Subscription(Config, publish.Request.TopicId);
            if (target is null) return new(PublishStatus.InvalidTarget);
            saved = QueueSave();
        }
        // Once a request starts, its outcome may be unknown. Persist the dispatch's removal before sending.
        try { await saved.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(PublishStatus.Canceled); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"publish delivery could not be saved ({ex.GetType().Name})");
            return new(PublishStatus.Canceled);
        }

        Task<PublishResult> sending;
        lock (_gate)
        {
            if (ct.IsCancellationRequested) return new(PublishStatus.Canceled);
            if (target != Subscription(Config, publish.Request.TopicId)) return new(PublishStatus.InvalidTarget);
            sending = PublishAsync(publish, ct);
        }
        return await sending.ConfigureAwait(false);
    }

    internal async Task<PublishResult> PublishPluginAsync(PublishRequest request, string rateKey, CancellationToken ct, Func<bool> canCommit)
    {
        if (_pluginDispatch.Value is not { } pending) return await PublishAsync(request, rateKey, ct).ConfigureAwait(false);
        (Guid ServerId, string Topic, string Address)? target;
        Task saved;
        lock (_gate)
        {
            target = Subscription(Config, request.TopicId);
            if (target is null) return new(PublishStatus.InvalidTarget);
            if (ct.IsCancellationRequested || pending.SkipPlugins || pending.Dropped) return new(PublishStatus.Canceled);
            if (!pending.PluginMayHaveSent)
            {
                pending.PluginMayHaveSent = true;
                JournalChanged();
            }
            saved = QueueSave();
        }
        try { await saved.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(PublishStatus.Canceled); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"plugin send could not be recorded ({ex.GetType().Name})");
            return new(PublishStatus.Canceled);
        }

        Task<PublishResult> sending;
        lock (_gate)
        {
            if (!canCommit() || pending.SkipPlugins || pending.Dropped || _pendingDispatches.GetValueOrDefault(pending.Item.Key) != pending)
                return new(PublishStatus.Canceled);
            if (target != Subscription(Config, request.TopicId)) return new(PublishStatus.InvalidTarget);
            sending = PublishAsync(request, rateKey, ct);
        }
        var result = await sending.ConfigureAwait(false);
        if (result.Ok) RecordMessage(pending.Item, NoticeWhat.Acted, NoticeWho.Rule, "forwarded");
        return result;
    }

    public Task PrepareToStopAsync(CancellationToken deadline)
    {
        _intakeClosed = true;
        return Task.Run(() =>
        {
            StopReceiving();
            StopPlugins();
        }).WaitAsync(deadline);
    }

    public void StopReceiving()
    {
        lock (_gate)
        {
            _receiving = false;
            _intakeClosed = true;
            _maintenance?.Dispose();
            _reconnectTimer?.Dispose();
            _reconnectTimer = null;
            foreach (var (stream, _) in _streams.Values.ToArray()) stream.Stop();
            _streams.Clear();
        }
    }

    public Task WaitForDispatchAsync(CancellationToken stop)
    {
        lock (_gate) return Task.WhenAll(_pendingDispatches.Values.Select(p => p.Done.Task)).WaitAsync(stop);
    }

    public bool IsDownloadingText { get { lock (_gate) return _pendingDispatches.Values.Any(p => p.FetchText && p.TextFetch is not null); } }
    public bool IsHandlingMessage { get { lock (_gate) return _pendingDispatches.Count != 0; } }

    private void PruneDeliveryState(IReadOnlySet<Guid> removed)
    {
        var changed = false;
        foreach (var (id, command) in _pendingCommands.ToArray())
            if (removed.Contains(command.Message.TopicId)) changed |= _pendingCommands.Remove(id);
        foreach (var (id, attachment) in _pendingAttachments.ToArray())
            if (removed.Contains(attachment.Message.TopicId)) changed |= _pendingAttachments.Remove(id);
        if (changed) JournalChanged();
    }

    private static (Guid ServerId, string Topic, string Address)? Subscription(AppConfig config, Guid topicId) =>
        config.EnabledTarget(topicId) is { } topic && config.Server(topic.ServerId)?.BaseUri is { } uri
            ? (topic.ServerId, topic.Topic, uri.AbsoluteUri) : null;

    private string? ServerAddress(Guid serverId) => Config.Server(serverId)?.BaseUri?.AbsoluteUri;

    private bool StillSubscribed(RecentItem item) =>
        Config.Topic(item.TopicId) is { Enabled: true } topic && topic.ServerId == item.Message.ServerId && topic.Topic == item.Ntfy.Topic
        && (item.ServerAddress is null || ServerAddress(topic.ServerId) == item.ServerAddress);

    private bool CanDeliver(RecentItem item) => StillSubscribed(item) && !History.IsDeleted(item.Key);

    private bool MissedOnRestart(RecentItem item) =>
        Config.Topic(item.TopicId) is { } topic && (MessageDispatcher.IsMissed(item, topic)
            || !topic.ProcessMissed && _clock() - item.ReceivedAt > Clip.FreshWindow);

    private void ResumeDispatch()
    {
        if (_lifetime is null) return;
        var missed = new HashSet<HistoryKey>();
        var pending = _pendingDispatches.Values.OrderBy(p => p.Item.ArrivalOrder).ToArray();
        _pendingDispatches.Clear();
        foreach (var work in pending)
        {
            var item = work.Item;
            if (!CanDeliver(item))
            {
                JournalChanged();
                continue;
            }
            if (MissedOnRestart(item))
            {
                item.Message = item.Message with { Handling = Handling.Missed, IsCatchUp = true };
                missed.Add(item.Key);
            }
            if (item.ArrivalOrder == 0) item.ArrivalOrder = ++_arrivalOrder;
            var changed = work.PlanKey is not null && work.PlanKey != PluginPlanKey(Config.Topic(item.TopicId)!);
            EnqueueDispatch(item, work.FetchText, work.SkipPlugins || changed, work.DefaultsOnly || changed, start: false,
                suppressedPublishSteps: work.SuppressedPublishSteps);
        }

        foreach (var command in _pendingCommands.Values.OrderBy(c => c.Message.ArrivalOrder).ToArray())
        {
            if (command.Message.ToItem(Config) is { } item && ResumeEffect(item))
            {
                if (item.ArrivalOrder == 0) item.ArrivalOrder = ++_arrivalOrder;
                var effect = new Effect.RunCommand(command.Settings, item, command.Label, command.Output)
                    { DeliveryId = command.Id, RuleKey = command.RuleKey };
                if (CanRun(effect)) EmitEffects([effect]);
                else if (_pendingCommands.Remove(command.Id)) JournalChanged();
            }
            else if (_pendingCommands.Remove(command.Id)) JournalChanged();
        }
        foreach (var (id, attachment) in _pendingAttachments.ToArray())
        {
            if (ResumeEffect(attachment.Message))
            {
                if (attachment.Message.ArrivalOrder == 0) attachment.Message.ArrivalOrder = ++_arrivalOrder;
                EmitEffects([attachment]);
            }
            else if (_pendingAttachments.Remove(id)) JournalChanged();
        }
        foreach (var topicId in _topicDispatches.Keys.ToArray()) PumpDispatch(topicId);
        ScheduleCatchUp();

        bool ResumeEffect(RecentItem item)
        {
            if (!CanDeliver(item)) return false;
            if (!MissedOnRestart(item)) return true;
            if (missed.Add(item.Key)) Dispatcher.CountMissed(item.TopicId);
            return false;
        }
    }
}
