using System.Security.Cryptography;
using PadinaKit;

namespace NtfyBar.Core;

/// <summary>A received message with everything the UI needs to act on it.</summary>
/// <param name="IsCatchUp">Replayed outside the stream's live window, based on server time.</param>
public sealed record IncomingMessage(
    Guid ServerId, TopicConfig Topic, NtfyMessage Message, ClipKind Kind, Handling Handling, bool IsCatchUp, DateTimeOffset ReceivedAt);

public enum ConnectionCheck { Ok, NotAllowed, Unreachable, Redirected, InvalidUrl, HttpError }

/// <summary>Outcome of <see cref="Engine.TestConnectionAsync"/>.</summary>
public sealed record ConnectionResult(ConnectionCheck Check, int HttpStatus = 0)
{
    public string Describe() => Check switch
    {
        ConnectionCheck.Ok => "The server answered and accepted the sign-in.",
        ConnectionCheck.NotAllowed when HttpStatus == 401 => "The server refused the sign-in. Check the username and password, or the token.",
        ConnectionCheck.NotAllowed => "This sign-in may not read the topic. Check the topic name, or ask whoever runs the server.",
        ConnectionCheck.Unreachable => "No answer from the server. Check the address and your connection.",
        ConnectionCheck.Redirected => "The server sends us to another address. Enter that one, for example https instead of http.",
        ConnectionCheck.InvalidUrl => "That is not a server address. Example: https://ntfy.example",
        _ => $"The server answered with an error (HTTP {HttpStatus}). Is it an ntfy server?",
    };
}

/// <summary>
/// The app's Core facade: owns config, one <see cref="NtfyStream"/> per server, the own-echo guard,
/// publishing and attachment downloads. No UI types. Events run on the
/// <see cref="SynchronizationContext"/> that called <see cref="Start"/> (the UI thread in the app).
/// </summary>
public sealed partial class Engine : IDisposable
{
    private readonly ConfigStore _store;
    private readonly ILog _log;
    private readonly HttpClient _http;
    private readonly StreamTiming? _timing;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _missedDebounce;
    private readonly EchoGuard _echo;
    private readonly Publisher _publisher;
    private readonly AttachmentDownloader _downloader;
    private readonly Dictionary<Guid, (NtfyStream Stream, string Signature)> _streams = [];
    private readonly Dictionary<Guid, StreamCursor> _cursors = [];
    private readonly Dictionary<Guid, StreamCursor> _baselines = [];
    private readonly Dictionary<Guid, Dictionary<StreamCursor.CursorId, long>> _unbookmarked = [];
    private readonly HistoryWriter _writer;
    private bool _receiving;
    private volatile bool _intakeClosed;
    private long _arrivalOrder, _latestCopy;
    private readonly object _gate = new();
    private readonly TimeSpan _saveDebounce;
    private readonly TimeSpan _reloadInterval;
    private readonly ICommandRunner _commandRunner;
    private readonly RateLimiter _publishLimiter = new();
    private Timer? _maintenance;
    private Timer? _saveTimer;
    private Timer? _missedTimer;
    private Timer? _reconnectTimer;
    private SynchronizationContext? _context;
    private CancellationTokenSource? _lifetime;
    private long _cursorVersion;
    private byte[]? _configBytes, _rulesBytes;
    private string? _knownDamagedHistory;
    private bool _validConfig, _pluginsStopping;
    private bool _validRulesRevision = true;
    private DateTimeOffset? _lastReconnect;
    private long? _reconnectDue;
    private DateTimeOffset _lastPurge;
    private Action<IReadOnlyList<Effect>>? _onEffects;

    /// <param name="handler">Tests pass a fake; the default never follows redirects and keeps no cookies.</param>
    /// <param name="missedDebounce">Quiet time after the last missed message before a catch-up summary (default 2 s).</param>
    public Engine(ConfigStore store, ILog? log = null, HttpMessageHandler? handler = null, StreamTiming? timing = null,
        Func<DateTimeOffset>? clock = null, TimeSpan? missedDebounce = null,
        MessageDispatcher? dispatcher = null, ICommandRunner? commandRunner = null, TimeSpan? saveDebounce = null, TimeSpan? reloadInterval = null,
        PluginLaunch? pluginProcess = null, TimeProvider? timeProvider = null)
    {
        _store = store;
        OwnNotices = new NoticeHistory(Path.Combine(store.Directory, "notices.jsonl"));
        _writer = new HistoryWriter(store);
        _log = log ?? NullLog.Instance;
        _timing = timing;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _missedDebounce = missedDebounce ?? TimeSpan.FromSeconds(2);
        _saveDebounce = saveDebounce ?? TimeSpan.FromMilliseconds(400);
        _reloadInterval = reloadInterval ?? TimeSpan.FromSeconds(1);
        _commandRunner = commandRunner ?? new CommandRunner();
        Dispatcher = dispatcher ?? new MessageDispatcher(new RuleEngine(log: _log));
        Commands = new CommandQueue(log: _log);
        if (pluginProcess is not null) Plugins = new PluginManager(this, pluginProcess);
        History.DispatchChanged = OnHistoryChanged;
        History.LogListenerError = ex => _log.Warn($"history listener failed ({ex.GetType().Name})");
        History.RowsDeleted += OnRowsDeleted;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,  // the stream is long-lived; requests set their own deadlines
        };
        _echo = new EchoGuard(_clock, store, _log);
        _publisher = new Publisher(_http, _echo, _log);
        _downloader = new AttachmentDownloader(_http, _log);
    }

    /// <summary>Current config. Edit a <see cref="AppConfig.Clone"/> and pass it to <see cref="UpdateConfig"/>.</summary>
    public AppConfig Config { get; private set; } = new();

    public ConfigStore Store => _store;
    /// <summary>The file name kept when unreadable history was set aside.</summary>
    /// <summary>This start found the old Send Clipboard shortcut and no topic for it.</summary>
    public bool SendShortcutUnplaced { get; private set; }
    public string? DamagedHistory => _store.DamagedHistory;
    public PluginManager? Plugins { get; }
    public RecentList History { get; } = new(Retention.MaxCount, perTopic: true);
    public MessageDispatcher Dispatcher { get; }
    public RulesFile Rules { get; private set; } = new();
    public CommandQueue Commands { get; }
    public IReadOnlyList<string> MigrationNotes { get; private set; } = [];
    public IReadOnlyList<RecentItem> Recent => History.Recent(limit: 8);
    public IReadOnlyList<UnreadCount> Unread => History.UnreadByTopicAndPriority();
    public int UnreadCount => History.Unread;
    public IReadOnlySet<Guid> HiddenInPanel => Config.Topics.Where(t => !t.InPanel).Select(t => t.Id).ToHashSet();
    public IReadOnlyList<UnreadCount> PanelUnread
    {
        get
        {
            var hidden = HiddenInPanel;
            return [.. Unread.Where(count => !hidden.Contains(count.TopicId))];
        }
    }
    public int PanelUnreadCount => PanelUnread.Sum(count => count.Count);

    public IReadOnlyDictionary<Guid, StreamStatus> StreamStates
    {
        get { lock (_gate) return _streams.ToDictionary(p => p.Key, p => p.Value.Stream.Status); }
    }

    /// <summary>Worst status across servers, or null when nothing is subscribed.</summary>
    public StreamStatus? OverallStatus => StreamStates.Values.MaxBy(s => s.State switch
    {
        StreamState.AuthFailed => 5,
        StreamState.Redirected => 4,
        StreamState.Reconnecting => 3,
        StreamState.Connecting => 2,
        StreamState.Stopped => 1,
        _ => 0,
    });

    public event Action<Guid, StreamStatus>? StatusChanged;
    public event Action? ConfigChanged;
    public event Action? RulesChanged;
    public event Action? DamagedHistoryChanged;
    public event Action<IReadOnlyList<Effect>>? OnEffects
    {
        add { lock (_gate) _onEffects += value; }
        remove { lock (_gate) _onEffects -= value; }
    }

    /// <summary>Loads settings, rules and history, and starts receiving and watching files.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_lifetime is not null) return _validConfig;
            _context = SynchronizationContext.Current;
            var loaded = ReadSettings(_store.ConfigPath, _store.DecodeConfig, out _configBytes);
            if (loaded is not null && _configBytes is null)
            {
                try { _store.ArchiveDeliveryState(); }
                catch (Exception ex) when (IsStorageError(ex))
                {
                    _log.Warn($"delivery state could not be set aside ({ex.GetType().Name})");
                    loaded = null;
                }
            }
            var loadedRules = ReadSettings(_store.RulesPath, _store.DecodeRules, out _rulesBytes);
            _validRulesRevision = loadedRules is not null;
            if (loaded is not null) Config = loaded;
            _validConfig = loaded is not null;
            SendShortcutUnplaced = _store.SendShortcutMoved && loaded?.Publish.UnplacedHotkey is not null;
            if (loaded is not null && _store.ShouldSaveAgain) SaveLoaded(loaded);
            MigrationNotes = [];
            _pluginsStopping = false;
            Plugins?.Reload(force: true);
            if (loadedRules is { } rules)
            {
                SetRules(rules, notify: false);
                if (_validConfig && Config.SchemaVersion < 2) MigrateConfig();
            }

            RestoreDeliveryState(_validConfig ? Config : null);
            _knownDamagedHistory = DamagedHistory;
            _lastReconnect = null;
            _lifetime = new CancellationTokenSource();
            _intakeClosed = false;
            _receiving = _validConfig;
            var generation = _lifetime;
            _maintenance = new Timer(_ => OnContext(generation, Maintain), null, _reloadInterval, _reloadInterval);
            _saveTimer = new Timer(state =>
            {
                lock (_gate)
                    if (_lifetime == generation)
                    {
                        _saveScheduled = false;
                        _ = SaveScheduledAsync(generation, QueueSave());
                    }
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _missedTimer = new Timer(_ => OnContext(generation, FlushMissed), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _reconnectTimer = new Timer(_ => OnContext(generation, ReconnectTrailing), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var started = _clock();
            History.InterruptOpen(started);
            MaintainOwnNotices(started, starting: true);
            PruneBookmarks();
            PurgeHistory();
            ResumeDispatch();
            ApplyStreams(liveWindow: true);
            return loaded is not null;
        }
    }

    private void MigrateConfig()
    {
        var migrated = Migration.ToV2(Config, Rules); // Keep legacy plugin rules until the user has a working card.
        try
        {
            if (!SameBytes(_configBytes, ReadConfigBytes(_store.ConfigPath)) || !SameBytes(_rulesBytes, ReadConfigBytes(_store.RulesPath)))
                return;
            if (migrated.Notes.Count > 0)
            {
                _store.Backup(_store.ConfigPath, _configBytes);
                _store.Backup(_store.RulesPath, _rulesBytes);
                // Keep version 1 until the rule file is durable. Old rules still override their bands if interrupted.
                _store.SaveConfig(migrated.Config);
                _configBytes = ReadConfigBytes(_store.ConfigPath);
                _store.SaveRules(migrated.Rules);
                _rulesBytes = ReadConfigBytes(_store.RulesPath);
                Config = migrated.Config;
                SetRules(migrated.Rules, notify: false);
                MigrationNotes = migrated.Notes;
            }
            var finalized = migrated.Config.Clone();
            finalized.SchemaVersion = 2;
            _store.SaveConfig(finalized);
            _configBytes = ReadConfigBytes(_store.ConfigPath);
            Config = finalized;
        }
        catch (Exception ex) when (IsStorageError(ex)) { _log.Warn($"Legacy config migration interrupted ({ex.GetType().Name})"); }
    }

    /// <summary>A readable password is encrypted now, or the old Send Clipboard shortcut has its topic.</summary>
    private void SaveLoaded(AppConfig config)
    {
        try
        {
            SaveUnchanged(config);
        }
        catch (Exception e) when (IsStorageError(e))
        {
            _log.Warn($"config.json holds a readable password or an old shortcut and could not be saved again: {e.GetType().Name}");
        }
    }

    /// <summary>Writes only over the file this config came from.</summary>
    private void SaveUnchanged(AppConfig config) =>
        _configBytes = _store.SaveConfigRevision(config, preserveInvalid: false, () =>
        {
            if (!SameBytes(_configBytes, ConfigStore.ReadSettingsBytes(_store.ConfigPath))) throw new SettingsRevisionChanged();
        });

    /// <summary>What plugin recovery and clean-up changed in the running config. Throws when the file is invalid or was edited meanwhile.</summary>
    internal void SavePluginSettings()
    {
        lock (_gate)
        {
            if (!_validConfig) throw new IOException("config.json is not valid");
            SaveUnchanged(Config);
        }
    }

    /// <summary>Re-reads both files. Any invalid file leaves its running settings in place.</summary>
    public bool Reload() => ReloadFromDisk();

    public bool ReloadFromDisk()
    {
        lock (_gate) return ReloadFiles(force: true);
    }

    public bool ReloadIfChangedOnDisk()
    {
        lock (_gate) return ReloadFiles(force: false);
    }

    private bool ReloadFiles(bool force)
    {
        var rulesOk = ReloadSettings(_store.RulesPath, _store.DecodeRules, force || !_validRulesRevision, ref _rulesBytes,
            ApplyRulesRevision, reloadMissing: force);
        var configOk = ReloadSettings(_store.ConfigPath, _store.DecodeConfig, force, ref _configBytes,
            ApplyReloadedConfig, reloadMissing: false);
        return rulesOk && configOk;
    }

    private void ApplyReloadedConfig(AppConfig config)
    {
        if (_store.ShouldSaveAgain) SaveLoaded(config); // Before the app hears of it and saves something newer.
        ApplyLoadedConfig(config);
    }

    private void ApplyRulesRevision(RulesFile rules)
    {
        _validRulesRevision = true;
        SetRules(rules);
    }

    public void UpdateConfig(AppConfig config, bool repairInvalid = false) =>
        WriteConfig(_ => config, repairInvalid, replace: true);

    public void UpdateConfig(Action<AppConfig> change, bool repairInvalid = false) =>
        WriteConfig(current => { var draft = current.Clone(); change(draft); return draft; }, repairInvalid, replace: false);

    private void WriteConfig(Func<AppConfig, AppConfig> edit, bool repairInvalid, bool replace)
    {
        lock (_gate)
        {
            _configBytes = WriteSettings(_store.ConfigPath, _configBytes,
                bytes => bytes is null && !_validConfig && _lifetime is not null ? null : _store.DecodeConfig(bytes),
                Config, edit, Save, repairInvalid, replace, out var config, missingUsesCurrent: _validConfig);
            ApplyLoadedConfig(config);

            byte[] Save(AppConfig updated, bool invalid, Action? beforeCommit) =>
                _store.SaveConfigRevision(updated, invalid, () =>
                {
                    beforeCommit?.Invoke();
                    if (invalid && !_validConfig) _store.ArchiveDeliveryState();
                });
        }
    }

    private void ApplyLoadedConfig(AppConfig config, bool updateRulesForRemovedTopics = true)
    {
        var repaired = !_validConfig;
        if (repaired)
        {
            RestoreDeliveryState(config);
            _receiving = _lifetime is not null && !_intakeClosed;
        }
        _validConfig = true;
        ApplyConfig(config, resumeDispatch: repaired, updateRulesForRemovedTopics: updateRulesForRemovedTopics);
    }

    public void UpdateRules(RulesFile rules, bool repairInvalid = false) =>
        WriteRules(_ => rules, repairInvalid, replace: true);

    public void EditRules(Action<RulesFile> change, bool repairInvalid = false) =>
        WriteRules(current => { var draft = current.Clone(); change(draft); return draft; }, repairInvalid, replace: false);

    private void WriteRules(Func<RulesFile, RulesFile> edit, bool repairInvalid, bool replace)
    {
        lock (_gate)
        {
            _rulesBytes = WriteSettings(_store.RulesPath, _rulesBytes, _store.DecodeRules, Rules, edit, _store.SaveRulesRevision,
                repairInvalid, replace, out var rules);
            ApplyRulesRevision(rules);
        }
    }

    private void SetRules(RulesFile rules, bool notify = true)
    {
        InvalidateChangedRules(Dispatcher.Rules.Rules, rules.Rules);
        Rules = rules;
        Dispatcher.Rules.Rules = rules.Rules;
        if (notify) RulesChanged?.Invoke();
    }

    private void ApplyConfig(AppConfig config, bool resumeDispatch = false, bool updateRulesForRemovedTopics = true)
    {
        var removed = Config.Topics.Where(t => config.Topic(t.Id) is null).Select(t => t.Id).ToArray();
        var previous = Config;
        foreach (var id in removed) NotifyHistoryCleared(id);
        Config = config;
        InvalidateChangedTopics(previous, config);
        PruneBookmarks();
        if (removed.Length > 0) PruneDeliveryState(removed.ToHashSet());
        var pluginsChanged = !_pluginsStopping && Plugins?.Reload() == true;
        if (pluginsChanged)
            foreach (var pending in _pendingDispatches.Values.Where(p => !p.SkipPlugins).ToArray()) SkipPluginWork(pending);
        var rules = Rules.Clone();
        var changed = false;
        foreach (var id in removed)
        {
            History.RemoveTopic(id);
            _ = ClearOwnNotices(id);
            Dispatcher.Forget(id);
            if (updateRulesForRemovedTopics) changed |= RulesFile.DetachTopic(id, rules.Rules);
        }
        if (changed)
        {
            try
            {
                if (!SameBytes(_rulesBytes, ReadConfigBytes(_store.RulesPath)))
                    throw new IOException("rules.json changed externally");
                UpdateRules(rules);
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                SetRules(rules);
                _log.Warn($"Topic removal could not update rules.json ({ex.GetType().Name})");
            }
        }
        foreach (var topic in config.Topics) History.RebindTopic(topic);
        if (_lifetime is not null)
        {
            if (resumeDispatch)
            {
                var started = _clock();
                History.InterruptOpen(started);
                MaintainOwnNotices(started, starting: true);
            }
            PurgeHistory();
            if (resumeDispatch) ResumeDispatch();
            ApplyStreams();
        }
        ConfigChanged?.Invoke();
        if (pluginsChanged) RulesChanged?.Invoke();
    }

    private void PruneBookmarks()
    {
        var changed = false;
        foreach (var (server, cursor) in _cursors.ToArray())
        {
            var names = Config.Topics.Where(t => t.ServerId == server).Select(t => t.Topic).ToHashSet(StringComparer.Ordinal);
            if (names.Count == 0)
            {
                _cursors.Remove(server);
                _baselines.Remove(server);
                _unbookmarked.Remove(server);
                changed = true;
            }
            else
            {
                if (_unbookmarked.TryGetValue(server, out var ids))
                    foreach (var id in ids.Keys.Where(i => !names.Contains(i.Topic)).ToArray()) ids.Remove(id);
                changed |= Prune(cursor, names);
            }
        }
        if (changed)
        {
            _cursorVersion++;
            ScheduleSave();
        }

        static bool Prune(StreamCursor cursor, HashSet<string> names)
        {
            if (cursor.TopicIds is not { } ids || ids.RemoveAll(i => !names.Contains(i.Topic)) == 0) return false;
            cursor.Ids = ids.Select(i => i.Id).Concat(cursor.LegacyIds ?? []).Distinct(StringComparer.Ordinal).ToList();
            return true;
        }
    }

    public void Mute(Guid topicId, DateTimeOffset? until)
    {
        UpdateConfig(config =>
        {
            if (config.Topic(topicId) is { } topic) topic.MutedUntil = until;
        });
    }

    public void MarkAllRead() => MarkRead(new HistoryFilter());
    public IReadOnlyList<RecentItem> MarkRead(HistoryFilter filter, (long Start, long End)? times = null, RecentItem? olderThan = null) =>
        History.MarkRead(filter, times, olderThan, _clock());
    public void MarkRead(RecentItem message) => History.SetRead([message], true);
    public void MarkUnread(RecentItem message) => History.SetRead([message], false);
    public void MarkUnread(IEnumerable<RecentItem> messages)
    {
        if (!History.UndoMarkRead(messages)) History.SetRead(messages, false);
    }
    public bool Delete(RecentItem message)
    {
        lock (_gate) return History.Delete(message);
    }

    public void Restore(RecentItem message)
    {
        lock (_gate)
        {
            if (Config.Topic(message.TopicId) is not { } topic) return;
            message.Message = message.Message with { Topic = topic };
            History.Restore(message);
            PurgeTopicRows(topic, _clock());
        }
    }

    public void PurgeHistory()
    {
        lock (_gate)
        {
            var now = _clock();
            foreach (var topic in Config.Topics)
                History.Purge(topic.Id, topic.Retention.Count, topic.Retention.Days, now);
            _lastPurge = now;
            MaintainOwnNotices(now);
        }
    }

    public void RunCommand(CommandSettings settings, RecentItem message, Action<string>? onFailure = null,
        Action<CommandResult>? onResult = null, Action? onDiscarded = null)
    {
        lock (_gate)
        {
            if (Config.Topic(message.TopicId) is not { } topic) return;
            var ct = _lifetime?.Token ?? CancellationToken.None;
            Commands.Enqueue(new CommandQueue.Job(topic.Id, () => RunRecordedCommandAsync(settings, message, topic, ct), result =>
            {
                onResult?.Invoke(result);
                if (!result.Succeeded && settings.NotifyOnFailure)
                    onFailure?.Invoke(result.Refusal ?? (result.TimedOut ? $"timed out after {settings.TimeoutSec} s" : $"exit code {result.ExitCode}"));
            }, onDiscarded));
        }
    }

    public void ReconnectAll()
    {
        lock (_gate)
        {
            if (!_receiving) return;
            var elapsed = _clock() - _lastReconnect;
            if (elapsed is { } since && since < TimeSpan.FromSeconds(1))
            {
                if (_reconnectDue is null)
                {
                    var delay = TimeSpan.FromSeconds(Math.Clamp(1 - since.TotalSeconds, 0, 1));
                    _reconnectDue = Environment.TickCount64 + (long)Math.Ceiling(delay.TotalMilliseconds);
                    _reconnectTimer?.Change(delay, Timeout.InfiniteTimeSpan);
                }
                return;
            }
            ReconnectStreams();
        }
    }

    private void ReconnectTrailing()
    {
        if (_reconnectDue is not { } due) return;
        var remaining = due - Environment.TickCount64;
        if (remaining > 0) _reconnectTimer?.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
        else ReconnectStreams();
    }

    private void ReconnectStreams()
    {
        _reconnectDue = null;
        _reconnectTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _lastReconnect = _clock();
        foreach (var (stream, _) in _streams.Values.ToArray()) stream.ReconnectNow();
    }

    public void Stop()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        StopWithinAsync(limit.Token, dispose: false).GetAwaiter().GetResult();
    }

    private Task StopCore(bool sessionEnding)
    {
        lock (_gate)
        {
            // Session ending can arrive while a normal quit is already saving.
            if (_lifetime is null) return sessionEnding ? QueueSave(final: true) : Task.CompletedTask;
            var lifetime = _lifetime;
            StopReceiving();
            _lifetime = null;
            Commands.DiscardWaiting();
            foreach (var (id, command) in _claimedCommands) _pendingCommands[id] = command;
            if (_claimedCommands.Count != 0) JournalChanged();
            _claimedCommands.Clear();
            lifetime.Cancel();
            lifetime.Dispose();
            _maintenance?.Dispose();
            _missedTimer?.Dispose();
            _saveTimer?.Dispose();
            _reconnectTimer?.Dispose();
            _maintenance = _missedTimer = _saveTimer = _reconnectTimer = null;
            _reconnectDue = null;
            foreach (var pending in _pendingDispatches.Values)
            {
                pending.PluginCall?.Dispose();
                pending.PluginCall = null;
                pending.TextFetch?.Dispose();
                pending.TextFetch = null;
                pending.Work?.Dispose();
                pending.Work = null;
                pending.Done.TrySetCanceled();
            }
            Dispatcher.FlushCatchUp(Config, _clock());
            _saveScheduled = false;
            return QueueSave(final: true);
        }
    }

    private async Task StopWithinAsync(CancellationToken deadline, bool dispose, bool sessionEnding = false)
    {
        _intakeClosed = true;
        _writer.StopAt(deadline, replace: sessionEnding);
        var stopping = Task.Run(async () =>
        {
            var saving = StopCore(sessionEnding);
            Task noticeEdits;
            lock (_gate) noticeEdits = _noticeEdits;
            var notices = FlushOwnNoticesAsync(noticeEdits, deadline);
            try
            {
                if (dispose)
                {
                    Plugins?.Dispose();
                    _http.Dispose();
                }
                else Plugins?.Stop();
            }
            finally { await Task.WhenAll(saving, notices).ConfigureAwait(false); }
        });
        try { await stopping.WaitAsync(deadline).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"history or state not saved ({ex.GetType().Name}); keeping the last disk bookmark");
        }
    }

    public void Dispose()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        DisposeAsync(limit.Token).GetAwaiter().GetResult();
    }

    public Task DisposeAsync(CancellationToken deadline) => DisposeAsync(deadline, sessionEnding: false);

    public Task DisposeAsync(CancellationToken deadline, bool sessionEnding) =>
        StopWithinAsync(deadline, dispose: true, sessionEnding: sessionEnding);

    // Publishing: the sender tag and default title come from Config.Publish.

    /// <param name="title">null = <see cref="PublishSettings.Title"/>; "" = no title.</param>
    public Task<PublishResult> PublishTextAsync(Guid topicId, string text, string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, CancellationToken ct = default) =>
        Resolve(topicId, title, tags, priority) is { } t
            ? _publisher.PublishTextAsync(t.Server, t.Topic, text, t.Options, ct)
            : Task.FromResult(new PublishResult(PublishStatus.InvalidTarget));

    public Task<IReadOnlyList<PublishResult>> PublishFilesAsync(Guid topicId, IReadOnlyList<string> paths, string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, CancellationToken ct = default) =>
        Resolve(topicId, title, tags, priority) is { } t
            ? _publisher.PublishFilesAsync(t.Server, t.Topic, paths, t.Options, ct)
            : Task.FromResult<IReadOnlyList<PublishResult>>([new PublishResult(PublishStatus.InvalidTarget)]);

    /// <summary>A clipboard image, sent as <c>clip.png</c>.</summary>
    public Task<PublishResult> PublishImageAsync(Guid topicId, byte[] png, string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, CancellationToken ct = default) =>
        Resolve(topicId, title, tags, priority) is { } t
            ? _publisher.PublishBytesAsync(t.Server, t.Topic, png, "clip.png", t.Options, ct)
            : Task.FromResult(new PublishResult(PublishStatus.InvalidTarget));

    /// <summary>
    /// One user-initiated send (a topic's Send clipboard shortcut, Publish…, Send To): files are checked first (count,
    /// size, readable), then the text goes (skipped when blank), then the picture, then each file;
    /// stops at the first failure. Success remembers the topic as
    /// <see cref="PublishSettings.LastTopicId"/>.
    /// </summary>
    /// <param name="onSent">Reports cumulative progress before the next part is sent.</param>
    public async Task<SendOutcome> SendAsync(Guid topicId, string? text, byte[]? png, IReadOnlyList<string> files,
        string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, CancellationToken ct = default,
        Action<SendProgress>? onSent = null, bool excludeDataFiles = false)
    {
        text = text?.ReplaceLineEndings("\n");  // protocol: LF on the wire, so the byte thresholds count LF
        var hasText = !string.IsNullOrWhiteSpace(text);
        var total = (hasText ? 1 : 0) + (png is null ? 0 : 1) + files.Count;
        if (total == 0) return new SendOutcome(false, "Couldn't send: nothing to send");
        var progress = new SendProgress();
        SendOutcome Failed(PublishResult r) =>
            new SendOutcome(false, $"Couldn't send: {r.Describe()}" +
                (progress.Count > 0 ? $" ({progress.Count} of {total} went out)" : "")) { Progress = progress };

        if (png?.LongLength > Publisher.MaxFileBytes) return Failed(new PublishResult(PublishStatus.TooLarge));
        if (files.Count > 0 && Publisher.CheckFiles(files) is { } refused) return Failed(refused);
        Func<string, FileStream?>? openFile = null;
        if (files.Count > 0 && excludeDataFiles)
        {
            if (!CommandFiles(files, _store.Directory))
                return new SendOutcome(false, "Use readable files outside NtfyBar's data folder.");
            var data = CliPaths.Real(_store.Directory) ?? Path.GetFullPath(_store.Directory);
            openFile = path => CliPaths.OpenOutside(path, data);
        }
        if (Resolve(topicId, title, tags, priority) is not { } target) return Failed(new PublishResult(PublishStatus.InvalidTarget));
        PublishOptions Options() => target.Options with { Priority = Config.QuietHours.Cap(Math.Clamp(priority, 1, 5), _clock()) };

        if (hasText)
        {
            var r = await _publisher.PublishTextAsync(target.Server, target.Topic, text!, Options(), ct);
            if (!r.Ok) return Failed(r);
            progress = progress with { TextSent = true };
            onSent?.Invoke(progress);
        }
        if (png is not null)
        {
            var r = await _publisher.PublishBytesAsync(target.Server, target.Topic, png, "clip.png", Options(), ct);
            if (!r.Ok) return Failed(r);
            progress = progress with { ImageSent = true };
            onSent?.Invoke(progress);
        }
        if (files.Count > 0)
        {
            var results = await _publisher.PublishFilesAsync(target.Server, target.Topic, files, Options(), ct, () =>
            {
                progress = progress with { FilesSent = progress.FilesSent + 1 };
                onSent?.Invoke(progress);
            }, openFile);
            if (results.FirstOrDefault(r => !r.Ok) is { } bad) return Failed(bad);
        }
        RememberTopic(topicId);
        var fileCount = files.Count + (png is null ? 0 : 1);
        return new SendOutcome(true, $"Sent to “{Config.Topic(topicId)?.DisplayLabel}”" + (fileCount == 0 ? "" : $" · {fileCount} {(fileCount == 1 ? "file" : "files")}")) { Progress = progress };
    }

    private void RememberTopic(Guid topicId)
    {
        lock (_gate)
        {
            if (!SameBytes(_configBytes, ReadConfigBytes(_store.ConfigPath))) return;
            if (Config.Publish.LastTopicId == topicId) return;
            var config = Config.Clone();
            config.Publish.LastTopicId = topicId;
            try { UpdateConfig(config); }
            catch (Exception e) when (IsStorageError(e)) { _log.Warn($"last topic not saved: {e.GetType().Name}"); }
        }
    }

    public Task<PublishResult> PublishAsync(PublishRequest request, string? rateKey = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Config.Topic(request.TopicId) is not { } topic || Config.Server(topic.ServerId) is not { BaseUri: not null } server
                || !TopicConfig.IsValidTopicName(topic.Topic))
                return Task.FromResult(new PublishResult(PublishStatus.InvalidTarget));
            var now = _clock();
            if (rateKey is not null && !_publishLimiter.Allow(rateKey, now))
                return Task.FromResult(new PublishResult(PublishStatus.RateLimited));
            var priority = Config.QuietHours.Cap(Math.Clamp(request.Priority, 1, 5), now.AddSeconds(Math.Max(0, request.Delay ?? 0)));
            return _publisher.PublishAsync(server, topic.Topic, request with { Priority = priority }, ct);
        }
    }

    public async Task<PublishResult> PublishAsync(Effect.Publish effect, CancellationToken ct = default)
    {
        var result = await PublishAsync(effect.Request, effect.RateKey, ct).ConfigureAwait(false);
        if (result.Ok && effect.Source is { } item) RecordMessage(item, NoticeWhat.Acted, NoticeWho.Rule, "forwarded");
        return result;
    }

    /// <summary>
    /// Settings → Test connection, with unsaved settings: one authenticated request. With topics it
    /// polls them (read access, nothing new returned); without, it asks <c>/v1/account</c>.
    /// </summary>
    /// <summary>Test Connection in Settings: asks with this sign-in, without saving it. Topics are named only to the address they
    /// are saved for: on a public server a topic's name is its only protection.</summary>
    public Task<ConnectionResult> TestServerAsync(ServerConfig server, CancellationToken ct = default)
    {
        var known = server.BaseUri is { } asked && Config.Server(server.Id)?.BaseUri is { } saved && AttachmentDownloader.SameOrigin(asked, saved);
        return TestConnectionAsync(server, known ? Config.Topics.Where(t => t.Enabled && t.ServerId == server.Id).Select(t => t.Topic) : [], ct);
    }

    public async Task<ConnectionResult> TestConnectionAsync(ServerConfig server, IEnumerable<string> topics, CancellationToken ct = default)
    {
        if (server.BaseUri is not { } baseUri) return new ConnectionResult(ConnectionCheck.InvalidUrl);
        var names = topics.Where(TopicConfig.IsValidTopicName).Distinct(StringComparer.Ordinal).ToList();
        var url = names.Count > 0
            ? new Uri($"{NtfyStream.BuildUri(baseUri, names, null).AbsoluteUri}?poll=1&since={_clock().ToUnixTimeSeconds()}")
            : new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/v1/account");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (server.Auth.HeaderValue is { } auth) request.Headers.TryAddWithoutValidation("Authorization", auth);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var status = (int)response.StatusCode;
            _log.Info($"connection test: HTTP {status}");
            return new ConnectionResult(status switch
            {
                >= 200 and < 300 => ConnectionCheck.Ok,
                401 or 403 => ConnectionCheck.NotAllowed,
                >= 300 and < 400 => ConnectionCheck.Redirected,
                _ => ConnectionCheck.HttpError,
            }, status);
        }
        catch (HttpRequestException e)
        {
            _log.Info($"connection test: {e.HttpRequestError}");
            return new ConnectionResult(ConnectionCheck.Unreachable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.Info("connection test timed out");
            return new ConnectionResult(ConnectionCheck.Unreachable);
        }
    }

    public async Task<bool> PerformHttpActionAsync(NtfyAction action, CancellationToken ct = default)
    {
        using var request = HttpAction.RequestFor(action);
        if (request is null) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            _log.Info($"notification action failed ({e.GetType().Name})");
            return false;
        }
    }

    // Downloads: credentials only to the message's own server origin.

    /// <summary>File or image attachment into <see cref="AppConfig.DownloadDir"/>.</summary>
    public Task<DownloadResult> DownloadAsync(IncomingMessage m, CancellationToken ct = default) =>
        Attachment(m) is { } a
            ? _downloader.DownloadFileAsync(a, Config.Server(m.ServerId), Config.DownloadDir, ct)
            : Task.FromResult(new DownloadResult(DownloadStatus.Expired));

    /// <summary><see cref="ClipKind.TextAttachment"/> → its text (<see cref="DownloadResult.Text"/>).</summary>
    public Task<DownloadResult> DownloadTextAsync(IncomingMessage m, CancellationToken ct = default) =>
        Attachment(m) is { } a
            ? _downloader.DownloadTextAsync(a, Config.Server(m.ServerId), ct)
            : Task.FromResult(new DownloadResult(DownloadStatus.Expired));

    private static NtfyAttachment? Attachment(IncomingMessage m) =>
        m.Kind == ClipKind.ExpiredAttachment ? null : m.Message.Attachment;

    private (ServerConfig Server, string Topic, PublishOptions Options)? Resolve(Guid topicId, string? title, IReadOnlyList<string>? tags, int priority)
    {
        var config = Config;
        if (config.Topic(topicId) is not { } t || config.Server(t.ServerId) is not { } s) return null;
        var capped = config.QuietHours.Cap(Math.Clamp(priority, 1, 5), _clock());
        return (s, t.Topic, new PublishOptions(config.Publish.DeviceTag, title ?? config.Publish.Title, tags, capped));
    }

    private void ApplyStreams(bool liveWindow = false)
    {
        if (!_receiving) return;
        var wanted = new Dictionary<Guid, (ServerConfig Server, List<string> Topics)>();
        foreach (var t in Config.Topics)
        {
            if (!t.Enabled || !TopicConfig.IsValidTopicName(t.Topic) || Config.Server(t.ServerId) is not { BaseUri: not null } s) continue;
            if (!wanted.TryGetValue(s.Id, out var w)) wanted[s.Id] = w = (s, []);
            if (!w.Topics.Contains(t.Topic)) w.Topics.Add(t.Topic);
        }
        foreach (var id in _streams.Keys.Where(id => !wanted.ContainsKey(id)).ToList())
        {
            _streams[id].Stream.Stop();
            _streams.Remove(id);
        }
        foreach (var (id, w) in wanted)
        {
            var baseUri = w.Server.BaseUri!;
            var signature = string.Join('\n', [baseUri.AbsoluteUri, w.Server.Auth.HeaderValue ?? "", .. w.Topics.Order(StringComparer.Ordinal)]);
            if (_streams.TryGetValue(id, out var old))
            {
                if (old.Signature == signature && !old.Stream.Status.IsTerminal) continue;
                old.Stream.Stop();
            }
            var stream = new NtfyStream(_http, baseUri, w.Server.Auth.HeaderValue, w.Topics, new StreamCursor(), _log, _timing)
            {
                Clock = _clock,
                LiveWindow = liveWindow,
                Bookmark = () =>
                {
                    lock (_gate)
                    {
                        var durable = _writer.Durable;
                        var cursor = durable.Cursors.GetValueOrDefault(id)?.Copy() ?? new StreamCursor();
                        var seen = _unbookmarked.TryGetValue(id, out var ids)
                            ? ids.Where(p => p.Value > durable.CursorVersion).Select(p => p.Key).ToHashSet() : null;
                        return (cursor, seen);
                    }
                },
                FirstOpened = time =>
                {
                    lock (_gate)
                    {
                        if (!_receiving || _lifetime is not { } generation || !_cursors.TryAdd(id, new StreamCursor { Time = time }))
                            return Task.CompletedTask;
                        _baselines[id] = new StreamCursor { Time = time };
                        _cursorVersion++;
                        return SaveScheduledAsync(generation, QueueSave());
                    }
                },
            };
            stream.StatusChanged += status =>
            {
                lock (_gate)
                    if (_streams.GetValueOrDefault(id).Stream == stream) StatusChanged?.Invoke(id, status);
            };
            stream.ClassifiedMessage += (m, isCatchUp) => OnMessage(id, stream, m, isCatchUp);
            _streams[id] = (stream, signature);
            stream.Start();
        }
    }

    private void OnMessage(Guid serverId, NtfyStream stream, NtfyMessage message, bool isCatchUp)
    {
        lock (_gate)
        {
            if (_intakeClosed || !_receiving || _lifetime is null || _streams.GetValueOrDefault(serverId).Stream != stream) return;
            var topic = Config.Topics.FirstOrDefault(t => t.ServerId == serverId && t.Topic == message.Topic && t.Enabled);
            if (topic is null) return;
            if (!_unbookmarked.TryGetValue(serverId, out var seen)) _unbookmarked[serverId] = seen = [];
            var durableVersion = _writer.Durable.CursorVersion;
            var identity = new StreamCursor.CursorId(message.Topic, message.Id);
            if (seen.TryGetValue(identity, out var version) && version > durableVersion) return;
            seen[identity] = ++_cursorVersion;
            var now = _clock();
            var handling = _echo.IsOwnEcho(serverId, message, Config.Publish.DeviceTag) ? Handling.OwnEcho
                : isCatchUp && !topic.ProcessMissed ? Handling.Missed : Handling.Live;
            var overflow = handling != Handling.OwnEcho && DispatchQueueFull(topic.Id);
            if (overflow) handling = Handling.Missed;
            var incoming = new IncomingMessage(serverId, topic, message, Clip.Classify(message, now), handling, isCatchUp, now);
            var item = new RecentItem(incoming)
            {
                ArrivalOrder = ++_arrivalOrder, ServerAddress = ServerAddress(serverId),
                CommandAddress = Config.Server(serverId)?.CommandAddress,
            };
            var inserted = History.Insert(item);
            if (!_cursors.TryGetValue(serverId, out var cursor)) _cursors[serverId] = cursor = new();
            cursor.Advance(message);
            ScheduleSave();
            if (!inserted || _pendingDispatches.ContainsKey(item.Key)) return;
            Plugins?.CaptureArrival(item, Config);
            PurgeTopicRows(topic, now);

            if (overflow) return;
            var fetchText = handling == Handling.Live && CanFetchText(topic)
                && incoming.Kind == ClipKind.TextAttachment;
            EnqueueDispatch(item, fetchText, skipPlugins: false);
        }
    }

    private static long RetentionCutoff(TopicConfig topic, DateTimeOffset now) =>
        now.ToUnixTimeSeconds() - Math.Max(1, topic.Retention.Days) * 86_400L;

    private void PurgeTopicRows(TopicConfig topic, DateTimeOffset now) =>
        History.PurgeRows(topic.Id, Math.Clamp(topic.Retention.Count, 1, Retention.MaxCount), RetentionCutoff(topic, now));

    private void Deliver(RecentItem item, IReadOnlyList<Effect> effects)
    {
        if (effects.Any(e => e is Effect.Copy { Text.Length: > 0 }))
        {
            if (item.ArrivalOrder < _latestCopy) effects = [.. effects.Where(e => e is not Effect.Copy)];
            else
            {
                _latestCopy = item.ArrivalOrder;
                effects = [.. effects.Select(e => e is Effect.Copy copy ? copy with { ArrivalOrder = item.ArrivalOrder } : e)];
            }
        }
        ScheduleCatchUp();
        if (effects.Count == 0 || _onEffects is null) return;
        var copied = false;
        var opened = false;
        foreach (var effect in effects)
        {
            switch (effect)
            {
                case Effect.Copy { Text.Length: > 0 } when !copied:
                    RecordMessage(item, NoticeWhat.Acted, NoticeWho.Rule, "copied");
                    copied = true;
                    break;
                case Effect.OpenUrl when !opened:
                    RecordMessage(item, NoticeWhat.Acted, NoticeWho.Rule, "opened");
                    opened = true;
                    break;
            }
        }
        if (effects.Any(e => e is Effect.Publish))
            effects = [.. effects.Select(e => e is Effect.Publish publish ? publish with { Source = item } : e)];
        EmitEffects(effects);
    }

    private void ScheduleCatchUp()
    {
        if (Dispatcher.HasPendingCatchUp)
            _missedTimer?.Change(_missedDebounce, Timeout.InfiniteTimeSpan);
    }

    public void ReloadPlugins()
    {
        lock (_gate)
        {
            if (!_pluginsStopping)
            {
                foreach (var pending in _pendingDispatches.Values.Where(p => !p.SkipPlugins).ToArray()) SkipPluginWork(pending);
                Plugins?.Reload(force: true);
            }
            RulesChanged?.Invoke();
        }
    }

    public void StopPlugins()
    {
        lock (_gate)
        {
            _pluginsStopping = true;
            foreach (var pending in _pendingDispatches.Values.Where(p => !p.SkipPlugins).ToArray()) SkipPluginWork(pending);
            foreach (var call in _buttonCalls.Keys) call.Cancel();
            Plugins?.Stop();
        }
    }

    internal bool PluginCallsAllowed => _lifetime is not null && !_pluginsStopping;
    internal DateTimeOffset PluginNow => _clock();
    internal void EmitPluginEffect(Effect effect)
    {
        if (_pluginDispatch.Value is { } pending)
        {
            if (!pending.SkipPlugins && !pending.Dropped) pending.BridgeEffects.Add(effect);
        }
        else EmitEffects([effect]);
    }
    /// <summary>A plugin's own send went out: its action did something, also without an effect here.</summary>
    internal void CountPluginSend()
    {
        if (_pluginDispatch.Value is { } pending) Interlocked.Increment(ref pending.Sends);
    }
    internal void LogPluginActivity(string id) => _log.Info($"Plugin {id} logged an event");

    internal void PluginStatusChanged()
    {
        if (_lifetime is { } generation) OnContext(generation, () => RulesChanged?.Invoke());
    }

    internal Task<PluginBridgeResult> OnPluginContext(Func<PluginBridgeResult> action, CancellationToken token)
    {
        var completion = new TaskCompletionSource<PluginBridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = _lifetime;
        var pending = _pluginDispatch.Value;
        void Perform()
        {
            lock (_gate)
            {
                if (token.IsCancellationRequested || generation is null || generation != _lifetime)
                {
                    completion.TrySetResult(PluginBridgeResult.Deny);
                    return;
                }
                var previous = _pluginDispatch.Value;
                _pluginDispatch.Value = pending;
                try { completion.TrySetResult(action()); }
                catch (Exception ex)
                {
                    _log.Warn($"plugin bridge failed ({ex.GetType().Name})");
                    completion.TrySetResult(PluginBridgeResult.Deny);
                }
                finally { _pluginDispatch.Value = previous; }
            }
        }
        if (_context is { } context && context != SynchronizationContext.Current) context.Post(_ => Perform(), null);
        else Perform();
        return completion.Task.WaitAsync(token);
    }

    public async ValueTask<PopupContent?> PluginPopupAction(PopupContent content, string button) =>
        (await PerformPluginButton(content, button).ConfigureAwait(false)).Content;

    public async ValueTask<PluginButtonResult> PerformPluginButton(PopupContent content, string button)
    {
        PluginManager plugins;
        CancellationTokenSource call;
        ProviderContext input;
        long revision;
        lock (_gate)
        {
            if (Plugins is not { } manager || _pluginsStopping || _lifetime is not { } lifetime || !CanUsePopup(content)
                || content.TopicId is not { } topicId || content.MessageId is not { } messageId
                || History.Find(topicId, messageId) is not { } item || Config.Topic(topicId) is not { } topic)
                return PluginButtonResult.Failed;
            plugins = manager;
            revision = _popupRevisions.GetValueOrDefault(topicId);
            call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _buttonCalls.Add(call, item.Key);
            input = new(item, topic, Config);
        }
        try
        {
            var result = await plugins.RunPopupAction(content, button, input, call.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!result.Succeeded || call.IsCancellationRequested || !CanUsePopup(content)) return PluginButtonResult.Failed;
                var replacement = result.Content;
                return replacement is null ? result
                    : result with { Content = replacement with { TriggerRevision = revision, TriggerItem = input.Message } };
            }
        }
        catch (OperationCanceledException) { return PluginButtonResult.Failed; }
        finally
        {
            lock (_gate) _buttonCalls.Remove(call);
            call.Dispose();
        }
    }

    private void FlushMissed()
    {
        var effects = Dispatcher.FlushCatchUp(Config, _clock());
        if (effects.Count > 0) EmitEffects(effects);
    }

    private void JournalChanged()
    {
        History.TouchJournal();
        ScheduleSave();
    }

    private void OnHistoryChanged(Action? notify)
    {
        lock (_gate) ScheduleSave();
        if (notify is null) return;
        if (_context is { } context && context != SynchronizationContext.Current) context.Post(_ => notify(), null);
        else notify();
    }

    private void EmitEffects(IReadOnlyList<Effect> effects)
    {
        if (_onEffects is not { } listeners) return;
        foreach (Action<IReadOnlyList<Effect>> listener in listeners.GetInvocationList())
            try { listener(effects); }
            catch (Exception ex) { _log.Warn($"effect subscriber failed ({ex.GetType().Name})"); }
    }

    private void ScheduleSave()
    {
        // Only one pending write per batch, including a stream that never goes idle.
        if (!_saveScheduled && _saveTimer is { } timer)
        {
            _saveScheduled = true;
            timer.Change(_saveDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private bool _saveScheduled;

    public void FlushHistory() => FlushHistoryAsync(CancellationToken.None).GetAwaiter().GetResult();

    public Task FlushHistoryAsync(CancellationToken stop)
    {
        lock (_gate) return QueueSave().WaitAsync(stop);
    }

    private Task QueueSave(bool final = false)
    {
        if (!_validConfig) return Task.CompletedTask;
        var durable = _writer.Durable;
        foreach (var ids in _unbookmarked.Values)
            foreach (var key in ids.Where(p => p.Value <= durable.CursorVersion).Select(p => p.Key).ToArray()) ids.Remove(key);
        foreach (var id in _baselines.Keys.Where(durable.Cursors.ContainsKey).ToArray()) _baselines.Remove(id);

        var version = History.Version;
        StoredHistory? data = null;
        if (version != durable.HistoryVersion)
        {
            var snapshot = History.Snapshot();
            version = snapshot.Version;
            data = snapshot.Data with
            {
                PendingDispatches = _pendingDispatches.Count == 0 ? null : [.. _pendingDispatches.Values.Where(p => !p.Dropped).Select(p =>
                    new StoredDispatch(StoredRecent.From(p.Item), p.FetchText, p.SkipPlugins, p.DefaultsOnly, p.PlanKey,
                        p.PluginMayHaveSent, p.SuppressedPublishSteps?.ToArray()))],
                PendingCommands = _pendingCommands.Count == 0 ? null : [.. _pendingCommands.Values],
                PendingAttachments = _pendingAttachments.Count == 0 ? null : [.. _pendingAttachments.Select(p =>
                    new StoredAttachment(p.Key, StoredRecent.From(p.Value.Message), p.Value.CopyAfterSec, p.Value.NotifyWhenSaved, p.Value.Silent))],
                ClipboardOrder = _clipboardOrder,
            };
        }
        if (data is null && _cursorVersion == durable.CursorVersion) return Task.CompletedTask;
        return _writer.Queue(new(version, data, _cursorVersion, _cursors.ToDictionary(p => p.Key, p => p.Value.Copy()), new(_baselines)), final);
    }

    private async Task SaveScheduledAsync(CancellationTokenSource generation, Task save)
    {
        try { await save.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"history or state not saved ({ex.GetType().Name}); keeping the last disk bookmark");
            lock (_gate)
                if (_lifetime == generation) ScheduleSave();
        }
    }

    private void Maintain()
    {
        if (_intakeClosed) return;
        ReloadFiles(force: false);
        // The history writer can set the old file aside after startup.
        if (DamagedHistory is { } name && name != _knownDamagedHistory)
        {
            _knownDamagedHistory = name;
            DamagedHistoryChanged?.Invoke();
        }
        if (_clock() - _lastPurge >= TimeSpan.FromDays(1)) PurgeHistory();
    }

    private void OnContext(CancellationTokenSource generation, Action action)
    {
        void Run()
        {
            lock (_gate)
            {
                if (generation != _lifetime) return;
                try { action(); }
                catch (Exception ex) { _log.Warn($"engine callback failed ({ex.GetType().Name})"); }
            }
        }
        if (_context is { } context && context != SynchronizationContext.Current) context.Post(_ => Run(), null);
        else Run();
    }

    private static byte[]? ReadConfigBytes(string path)
    {
        try { return ConfigStore.ReadSettingsBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool SameBytes(byte[]? first, byte[]? second) =>
        (first is null) == (second is null) && first.AsSpan().SequenceEqual(second);

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException or NotSupportedException;
}
