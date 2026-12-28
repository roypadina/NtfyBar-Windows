using System.Security.Cryptography;

namespace NtfyBar.Core;

/// <summary>A received message with everything the UI needs to act on it.</summary>
/// <param name="IsCatchUp">Replayed from the server cache (older than the stream's <c>open</c>); see <see cref="Handling"/> for the decision.</param>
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
public sealed class Engine : IDisposable
{
    private readonly ConfigStore _store;
    private readonly ILog _log;
    private readonly HttpClient _http;
    private readonly StreamTiming? _timing;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _missedDebounce;
    private readonly EchoGuard _echo;
    private readonly Publisher _publisher;
    private readonly AttachmentDownloader _downloader;
    private readonly Dictionary<Guid, (NtfyStream Stream, string Signature)> _streams = [];
    private readonly Dictionary<Guid, StreamCursor> _cursors = [];
    private Dictionary<Guid, StreamCursor> _durableCursors = [];
    private readonly object _gate = new();
    private readonly TimeSpan _saveDebounce;
    private readonly TimeSpan _reloadInterval;
    private readonly ICommandRunner _commandRunner;
    private readonly RateLimiter _publishLimiter = new();
    private readonly Dictionary<Guid, Task> _dispatches = [];
    private Timer? _maintenance;
    private Timer? _saveTimer;
    private Timer? _missedTimer;
    private Timer? _reconnectTimer;
    private SynchronizationContext? _context;
    private CancellationTokenSource? _lifetime;
    private long _savedHistoryVersion;
    private bool _cursorDirty;
    private byte[]? _configBytes, _rulesBytes;
    private bool _validConfig, _pluginsStopping;
    private DateTimeOffset? _lastReconnect;
    private long? _reconnectDue;
    private DateTimeOffset _lastPurge;
    private long _historyChanges;
    private Action<IReadOnlyList<Effect>>? _onEffects;

    /// <param name="handler">Tests pass a fake; the default never follows redirects and keeps no cookies.</param>
    /// <param name="missedDebounce">Quiet time after the last missed message before a catch-up summary (default 2 s).</param>
    public Engine(ConfigStore store, ILog? log = null, HttpMessageHandler? handler = null, StreamTiming? timing = null,
        Func<DateTimeOffset>? clock = null, TimeSpan? missedDebounce = null,
        MessageDispatcher? dispatcher = null, ICommandRunner? commandRunner = null, TimeSpan? saveDebounce = null, TimeSpan? reloadInterval = null,
        Func<IPluginProcess>? pluginProcess = null)
    {
        _store = store;
        _log = log ?? NullLog.Instance;
        _timing = timing;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _missedDebounce = missedDebounce ?? TimeSpan.FromSeconds(2);
        _saveDebounce = saveDebounce ?? TimeSpan.FromMilliseconds(400);
        _reloadInterval = reloadInterval ?? TimeSpan.FromSeconds(1);
        _commandRunner = commandRunner ?? new CommandRunner();
        Dispatcher = dispatcher ?? new MessageDispatcher(new RuleEngine(log: _log));
        Commands = new CommandQueue(log: _log);
        if (pluginProcess is not null) Plugins = new PluginManager(this, pluginProcess);
        History.Changed += OnHistoryChanged;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,  // the stream is long-lived; requests set their own deadlines
        };
        _echo = new EchoGuard(_clock);
        _publisher = new Publisher(_http, _echo, _log);
        _downloader = new AttachmentDownloader(_http, _log);
    }

    /// <summary>Current config. Edit a <see cref="AppConfig.Clone"/> and pass it to <see cref="UpdateConfig"/>.</summary>
    public AppConfig Config { get; private set; } = new();

    public ConfigStore Store => _store;
    public PluginManager? Plugins { get; }
    public RecentList History { get; } = new(Retention.MaxCount, perTopic: true);
    public MessageDispatcher Dispatcher { get; }
    public RulesFile Rules { get; private set; } = new();
    public CommandQueue Commands { get; }
    public IReadOnlyList<string> MigrationNotes { get; private set; } = [];
    public long HistoryChanges => Interlocked.Read(ref _historyChanges);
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
            _configBytes = ReadConfigBytes(_store.ConfigPath);
            _rulesBytes = ReadConfigBytes(_store.RulesPath);
            var loaded = _store.LoadConfig();
            if (loaded is not null) Config = loaded;
            _validConfig = loaded is not null;
            if (loaded is not null && _store.PlainSecretFound) ProtectSecrets(loaded);
            MigrationNotes = [];
            _pluginsStopping = false;
            Plugins?.Reload(force: true);
            if (_store.LoadRules() is { } rules)
            {
                SetRules(rules, notify: false);
                if (_validConfig && Config.SchemaVersion < 2) MigrateConfig();
            }

            var persisted = _validConfig ? _store.ReadHistory(Config) : null;
            History.Load(persisted?.Items ?? [], persisted?.Deleted ?? []);
            _savedHistoryVersion = History.Version;
            _cursors.Clear();
            // Also without a history file: the first bookmark is written before the first message.
            if (_validConfig)
                foreach (var (key, cursor) in _store.LoadState())
                    if (cursor?.Ids is not null)
                    {
                        cursor.TopicIds ??= [.. (persisted?.Items ?? []).Where(i => i.Message.ServerId == key && i.Ntfy.Time == cursor.Time
                            && cursor.Ids.Contains(i.Id)).Select(i => new StreamCursor.CursorId(i.Ntfy.Topic, i.Id))];
                        _cursors[key] = cursor;
                    }
            _durableCursors = _cursors.ToDictionary(p => p.Key, p => p.Value.Copy());
            _cursorDirty = false;
            _lastReconnect = null;
            _lifetime = new CancellationTokenSource();
            var generation = _lifetime;
            _maintenance = new Timer(_ => OnContext(generation, Maintain), null, _reloadInterval, _reloadInterval);
            _saveTimer = new Timer(_ => OnContext(generation, () => SavePending()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _missedTimer = new Timer(_ => OnContext(generation, FlushMissed), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _reconnectTimer = new Timer(_ => OnContext(generation, ReconnectTrailing), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            PurgeHistory();
            ApplyStreams();
            return loaded is not null;
        }
    }

    private void MigrateConfig()
    {
        var migrated = Migration.ToV2(Config, Rules, Plugins?.Cards.Select(card => card.Id).ToHashSet(StringComparer.Ordinal));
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

    private void ProtectSecrets(AppConfig config)
    {
        try
        {
            if (!SameBytes(_configBytes, ReadConfigBytes(_store.ConfigPath))) return;
            _store.SaveConfig(config);
            _configBytes = ReadConfigBytes(_store.ConfigPath);
        }
        catch (Exception e) when (IsStorageError(e))
        {
            _log.Warn($"config.json holds a readable password and could not be saved again: {e.GetType().Name}");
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
        var ok = true;
        var rulesBytes = ReadConfigBytes(_store.RulesPath);
        if (rulesBytes is not null && (force || !SameBytes(rulesBytes, _rulesBytes)))
        {
            _rulesBytes = rulesBytes;
            if (_store.LoadRules() is { } rules) SetRules(rules);
            else ok = false;
        }

        var configBytes = ReadConfigBytes(_store.ConfigPath);
        if (configBytes is not null && (force || !SameBytes(configBytes, _configBytes)))
        {
            _configBytes = configBytes;
            if (_store.LoadConfig() is { } config)
            {
                if (!_validConfig && !Config.Topics.Any() && _store.ReadHistory(config) is { } persisted)
                    History.Load(persisted.Items, persisted.Deleted);
                _validConfig = true;
                ApplyConfig(config);
                if (_store.PlainSecretFound) ProtectSecrets(config);
            }
            else ok = false;
        }
        return ok;
    }

    /// <summary>Saves config and applies its subscriptions after checking the disk file can be read.</summary>
    public void UpdateConfig(AppConfig config, bool repairInvalid = false)
    {
        lock (_gate)
        {
            var invalid = _store.LoadConfig() is null;
            if (invalid && !repairInvalid) throw new IOException("config.json contains an invalid external edit");
            _store.SaveConfig(config, preserveInvalid: invalid);
            if (!_validConfig && !Config.Topics.Any() && _store.ReadHistory(config) is { } persisted)
            {
                History.Load(persisted.Items, persisted.Deleted);
                _savedHistoryVersion = History.Version;
            }
            _validConfig = true;
            _configBytes = ReadConfigBytes(_store.ConfigPath);
            ApplyConfig(config);
        }
    }

    public void UpdateRules(RulesFile rules, bool repairInvalid = false)
    {
        lock (_gate)
        {
            var invalid = _store.LoadRules() is null;
            if (invalid && !repairInvalid) throw new IOException("rules.json contains an invalid external edit");
            _store.SaveRules(rules, preserveInvalid: invalid);
            _rulesBytes = ReadConfigBytes(_store.RulesPath);
            SetRules(rules);
        }
    }

    private void SetRules(RulesFile rules, bool notify = true)
    {
        Rules = rules;
        Dispatcher.Rules.Rules = rules.Rules;
        if (notify) RulesChanged?.Invoke();
    }

    private void ApplyConfig(AppConfig config)
    {
        var removed = Config.Topics.Where(t => config.Topic(t.Id) is null).Select(t => t.Id).ToArray();
        Config = config;
        var pluginsChanged = !_pluginsStopping && Plugins?.Reload() == true;
        var rules = Rules.Clone();
        var changed = false;
        foreach (var id in removed)
        {
            History.RemoveTopic(id);
            Dispatcher.Forget(id);
            changed |= RulesFile.DetachTopic(id, rules.Rules);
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
            PurgeHistory();
            ApplyStreams();
        }
        ConfigChanged?.Invoke();
        if (pluginsChanged) RulesChanged?.Invoke();
    }

    public void Mute(Guid topicId, DateTimeOffset? until)
    {
        lock (_gate)
        {
            var config = Config.Clone();
            if (config.Topic(topicId) is not { } topic) return;
            topic.MutedUntil = until;
            UpdateConfig(config);
        }
    }

    public void MarkAllRead() => History.MarkRead(new());
    public IReadOnlyList<RecentItem> MarkRead(HistoryFilter filter, (long Start, long End)? times = null, RecentItem? olderThan = null) =>
        History.MarkRead(filter, times, olderThan);
    public void MarkRead(RecentItem message) => History.SetRead([message], true);
    public void MarkUnread(RecentItem message) => History.SetRead([message], false);
    public void MarkUnread(IEnumerable<RecentItem> messages) => History.SetRead(messages, false);
    public bool Delete(RecentItem message) => History.Delete(message);
    public void ClearHistory(Guid? topicId = null) => History.Clear(topicId);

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
        }
    }

    public void RunCommand(CommandSettings settings, RecentItem message, Action<string>? onFailure = null,
        Action<CommandResult>? onResult = null, Action? onDiscarded = null)
    {
        lock (_gate)
        {
            if (Config.Topic(message.TopicId) is not { } topic) return;
            var ct = _lifetime?.Token ?? CancellationToken.None;
            Commands.Enqueue(new CommandQueue.Job(topic.Id, () => _commandRunner.RunAsync(settings, message, topic, ct), result =>
            {
                onResult?.Invoke(result);
                if (!result.Succeeded && settings.NotifyOnFailure)
                    onFailure?.Invoke(result.TimedOut ? $"timed out after {settings.TimeoutSec} s" : $"exit code {result.ExitCode}");
            }, onDiscarded));
        }
    }

    public void ReconnectAll()
    {
        lock (_gate)
        {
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
        lock (_gate)
        {
            if (_lifetime is null) return;
            var lifetime = _lifetime;
            _lifetime = null;
            Commands.DiscardWaiting();
            lifetime.Cancel();
            Plugins?.Stop();
            _dispatches.Clear();
            lifetime.Dispose();
            _maintenance?.Dispose();
            _missedTimer?.Dispose();
            _saveTimer?.Dispose();
            _reconnectTimer?.Dispose();
            _maintenance = _missedTimer = _saveTimer = _reconnectTimer = null;
            _reconnectDue = null;
            foreach (var (stream, _) in _streams.Values.ToArray()) stream.Stop();
            _streams.Clear();
            Dispatcher.FlushCatchUp(Config, _clock());
            SavePending();
        }
    }

    public void Dispose()
    {
        Stop();
        Plugins?.Dispose();
        _http.Dispose();
    }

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
    /// One user-initiated send (Send Clipboard, Publish…, Send To): files are checked first (count,
    /// size, readable), then the text goes (skipped when blank), then the picture, then each file;
    /// stops at the first failure. Success remembers the topic as
    /// <see cref="PublishSettings.LastTopicId"/>.
    /// </summary>
    public async Task<SendOutcome> SendAsync(Guid topicId, string? text, byte[]? png, IReadOnlyList<string> files,
        string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, CancellationToken ct = default)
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
        if (Resolve(topicId, title, tags, priority) is not { } target) return Failed(new PublishResult(PublishStatus.InvalidTarget));
        PublishOptions Options() => target.Options with { Priority = Config.QuietHours.Cap(Math.Clamp(priority, 1, 5), _clock()) };

        if (hasText)
        {
            var r = await _publisher.PublishTextAsync(target.Server, target.Topic, text!, Options(), ct);
            if (!r.Ok) return Failed(r);
            progress = progress with { TextSent = true };
        }
        if (png is not null)
        {
            var r = await _publisher.PublishBytesAsync(target.Server, target.Topic, png, "clip.png", Options(), ct);
            if (!r.Ok) return Failed(r);
            progress = progress with { ImageSent = true };
        }
        if (files.Count > 0)
        {
            var results = await _publisher.PublishFilesAsync(target.Server, target.Topic, files, Options(), ct);
            progress = progress with { FilesSent = results.TakeWhile(r => r.Ok).Count() };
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

    public Task<PublishResult> PublishAsync(Effect.Publish effect, CancellationToken ct = default) =>
        PublishAsync(effect.Request, effect.RateKey, ct);

    /// <summary>
    /// Settings → Test connection, with unsaved settings: one authenticated request. With topics it
    /// polls them (read access, nothing new returned); without, it asks <c>/v1/account</c>.
    /// </summary>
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

    private void ApplyStreams()
    {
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
                DurableCursor = () =>
                {
                    lock (_gate) return _durableCursors.GetValueOrDefault(id) ?? new StreamCursor();
                },
                FirstOpened = time =>
                {
                    lock (_gate)
                    {
                        if (_lifetime is null || !_cursors.TryAdd(id, new StreamCursor { Time = time })) return;
                        _durableCursors[id] = _cursors[id].Copy();
                        // On disk before the first message, so that a crash can still ask for it again.
                        try { _store.SaveState(_durableCursors); }
                        catch (Exception e) when (IsStorageError(e)) { _cursorDirty = true; ScheduleSave(); }
                    }
                },
            };
            stream.StatusChanged += status =>
            {
                lock (_gate)
                    if (_streams.GetValueOrDefault(id).Stream == stream) StatusChanged?.Invoke(id, status);
            };
            stream.MessageReceived += (m, isCatchUp) => OnMessage(id, stream, m, isCatchUp);
            _streams[id] = (stream, signature);
            stream.Start();
        }
    }

    private void OnMessage(Guid serverId, NtfyStream stream, NtfyMessage message, bool isCatchUp)
    {
        lock (_gate)
        {
            if (_lifetime is null || _streams.GetValueOrDefault(serverId).Stream != stream) return;
            var topic = Config.Topics.FirstOrDefault(t => t.ServerId == serverId && t.Topic == message.Topic && t.Enabled);
            if (topic is null) return;
            var now = _clock();
            var handling = Clip.Decide(message, isCatchUp, _echo.IsOwnEcho(serverId, message, Config.Publish.DeviceTag), topic.ProcessMissed, now);
            var incoming = new IncomingMessage(serverId, topic, message, Clip.Classify(message, now), handling, isCatchUp, now);
            var item = new RecentItem(incoming);
            var inserted = History.Insert(item);
            if (!_cursors.TryGetValue(serverId, out var cursor)) _cursors[serverId] = cursor = new();
            cursor.Advance(message);
            _cursorDirty = true;
            ScheduleSave();
            if (!inserted) return;
            PurgeTopicRows(topic, now);

            var fetchText = handling == Handling.Live && topic.CopyToClipboard && incoming.Kind == ClipKind.TextAttachment;
            if (Plugins?.HasActive == true || _dispatches.ContainsKey(topic.Id))
            {
                var work = DispatchOrdered(item, fetchText, _dispatches.GetValueOrDefault(topic.Id), _lifetime);
                if (!work.IsCompleted)
                {
                    _dispatches[topic.Id] = work;
                    _ = RemoveDispatch(item.TopicId, work, _lifetime);
                }
            }
            else if (fetchText) _ = DispatchTextAsync(item, _lifetime);
            else Dispatch(item);
        }
    }

    private static long RetentionCutoff(TopicConfig topic, DateTimeOffset now) =>
        now.ToUnixTimeSeconds() - Math.Max(1, topic.Retention.Days) * 86_400L;

    private void PurgeTopicRows(TopicConfig topic, DateTimeOffset now) =>
        History.PurgeRows(topic.Id, Math.Clamp(topic.Retention.Count, 1, Retention.MaxCount), RetentionCutoff(topic, now));

    private async Task DispatchTextAsync(RecentItem item, CancellationTokenSource generation)
    {
        try
        {
            var fetched = await DownloadTextAsync(item.Message, generation.Token).ConfigureAwait(false);
            OnContext(generation, () =>
            {
                if (Config.Topic(item.TopicId) is not { Enabled: true } || History.IsDeleted(item.Key)) return;
                if (fetched is { Status: DownloadStatus.Saved, Text: { } text })
                {
                    item.Text = text;
                    History.Touch();
                }
                Dispatch(item);
            });
        }
        catch (OperationCanceledException) { }
    }

    private async Task DispatchOrdered(RecentItem item, bool fetchText, Task? prior, CancellationTokenSource generation)
    {
        var token = generation.Token;
        try
        {
            if (prior is not null) await prior;
            token.ThrowIfCancellationRequested();
            if (fetchText)
            {
                var fetched = await DownloadTextAsync(item.Message, token);
                if (fetched is { Status: DownloadStatus.Saved, Text: { } text })
                {
                    item.Text = text;
                    History.Touch();
                }
            }
            if (History.IsDeleted(item.Key)) return;
            var effects = await Dispatcher.HandleAsync(item, () => Config, _clock, token);
            OnContext(generation, () => Deliver(effects));
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) _log.Warn($"message dispatch failed ({ex.GetType().Name})");
        }
    }

    private async Task RemoveDispatch(Guid topic, Task work, CancellationTokenSource generation)
    {
        await work;
        OnContext(generation, () =>
        {
            if (_dispatches.GetValueOrDefault(topic) == work) _dispatches.Remove(topic);
        });
    }

    private void Dispatch(RecentItem item)
    {
        Deliver(Dispatcher.Handle(item, Config, _clock()));
    }

    private void Deliver(IReadOnlyList<Effect> effects)
    {
        if (Dispatcher.HasPendingCatchUp)
            _missedTimer?.Change(_missedDebounce, Timeout.InfiniteTimeSpan);
        if (effects.Count > 0) _onEffects?.Invoke(effects);
    }

    public void ReloadPlugins()
    {
        lock (_gate)
        {
            if (!_pluginsStopping) Plugins?.Reload(force: true);
            RulesChanged?.Invoke();
        }
    }

    public void StopPlugins()
    {
        lock (_gate)
        {
            _pluginsStopping = true;
            Plugins?.Stop();
        }
    }

    internal bool PluginCallsAllowed => _lifetime is not null && !_pluginsStopping;
    internal DateTimeOffset PluginNow => _clock();
    internal void EmitPluginEffect(Effect effect) => _onEffects?.Invoke([effect]);
    internal void LogPluginActivity(string id) => _log.Info($"Plugin {id} logged an event");

    internal void PluginStatusChanged()
    {
        if (_lifetime is { } generation) OnContext(generation, () => RulesChanged?.Invoke());
    }

    internal Task<PluginBridgeResult> OnPluginContext(Func<PluginBridgeResult> action, CancellationToken token)
    {
        var completion = new TaskCompletionSource<PluginBridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = _lifetime;
        void Perform()
        {
            lock (_gate)
            {
                if (token.IsCancellationRequested || generation is null || generation != _lifetime)
                {
                    completion.TrySetResult(PluginBridgeResult.Deny);
                    return;
                }
                try { completion.TrySetResult(action()); }
                catch (Exception ex)
                {
                    _log.Warn($"plugin bridge failed ({ex.GetType().Name})");
                    completion.TrySetResult(PluginBridgeResult.Deny);
                }
            }
        }
        if (_context is { } context && context != SynchronizationContext.Current) context.Post(_ => Perform(), null);
        else Perform();
        return completion.Task.WaitAsync(token);
    }

    public async ValueTask<PopupContent?> PluginPopupAction(PopupContent content, string button)
    {
        if (Plugins is not { } plugins || _lifetime is not { } lifetime || content.TopicId is not { } topicId
            || content.MessageId is not { } messageId || History.Find(topicId, messageId) is not { } item
            || Config.Topic(topicId) is not { Enabled: true } topic) return null;
        try { return await plugins.PopupAction(content, button, new(item, topic, Config), lifetime.Token); }
        catch (OperationCanceledException) { return null; }
    }

    private void FlushMissed()
    {
        var effects = Dispatcher.FlushCatchUp(Config, _clock());
        if (effects.Count > 0) _onEffects?.Invoke(effects);
    }

    private void OnHistoryChanged()
    {
        Interlocked.Increment(ref _historyChanges);
        lock (_gate) ScheduleSave();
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

    public void FlushHistory()
    {
        lock (_gate)
        {
            if (_validConfig) SavePending(strict: true);
        }
    }

    private void SavePending(bool strict = false)
    {
        _saveScheduled = false;
        try
        {
            if (_savedHistoryVersion != History.Version)
            {
                var snapshot = History.Snapshot();
                _store.SaveHistory(snapshot.Data);
                _savedHistoryVersion = snapshot.Version;
            }
            if (!_cursorDirty) return;
            _store.SaveState(_cursors);
            _durableCursors = _cursors.ToDictionary(p => p.Key, p => p.Value.Copy());
            _cursorDirty = false;
        }
        catch (Exception e) when (!strict && IsStorageError(e))
        {
            _log.Warn($"history or state not saved ({e.GetType().Name}); keeping the last disk bookmark");
            ScheduleSave();
        }
    }

    private void Maintain()
    {
        ReloadFiles(force: false);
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
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool SameBytes(byte[]? first, byte[]? second) =>
        (first is null) == (second is null) && first.AsSpan().SequenceEqual(second);

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException or NotSupportedException;
}
