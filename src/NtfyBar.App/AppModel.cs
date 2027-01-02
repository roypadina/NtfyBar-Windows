using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using PopupButtonAction = NtfyBar.Core.PopupAction;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;

namespace NtfyBar.App;

/// <summary>
/// Connects the engine to Windows effects, history views and user actions.
/// Engine events, notification clicks and a second launch's arguments arrive on the UI thread.
/// </summary>
internal sealed partial class AppModel : IDisposable, ISettingsHost
{
    // What a notification's button or a click on it does. Value: a message (copy, fetch, link, message) or a saved file path (open, reveal).
    internal const string CopyAction = "copy", MessageAction = "message", FetchAction = "fetch", LinkAction = "link", OpenAction = "open", RevealAction = "reveal", SettingsAction = "settings", ServersAction = "servers", HistoryAction = "history";
    // The same on a command's result. As on the Mac they are no moment for the support card.
    internal const string OutputAction = "output", OutputCopyAction = "output-copy", OutputLinkAction = "output-link";

    private readonly ConfigStore _store;
    private readonly EffectPerformer _performer;
    private readonly UndoOffer _undo = new();
    private readonly Dictionary<HistoryKey, Task<string?>> _texts = [], _files = [];
    private readonly CancellationTokenSource _quit = new();
    private readonly CancellationTokenSource _sessionEnd = new();
    private readonly HashSet<Task> _sends = [], _downloads = [];
    private Action? _stopTaking;
    private bool _ending, _savingOnExit, _disposed, _started, _configOk, _openingWindow;
    private bool _historyNotePosted;
    private (HistoryKey Key, long Until) _agentCopy;
    internal const string AgentCopyTip = "Copy a prompt for an agent session that is already running";
    internal const string AgentCopied = "Copied";
    private DateTimeOffset _panelOpened;
    // Servers whose "can't receive" notification was shown, with the settings it was about, until they connect.
    private readonly Dictionary<Guid, (string Url, string? Auth)> _warned = [];
    private readonly PDLater _networkSettled;
    private readonly System.Windows.Threading.DispatcherTimer _pauseEnds = new();
    private TrayIcon? _tray;
    private (int Count, bool Urgent) _badge;
    private readonly List<IDisposable> _hotKeys = [];
    private readonly HashSet<Guid> _runningLatest = [];
    private HotkeyPlan? _appliedHotkeys;
    private bool _recordingHotKey;
    private PDPanelWindow? _panel;
    private RecentPanel? _panelView;
    private SettingsWindow? _settings;
    private PublishWindow? _publish;
    private PublishDraft? _publishDraft;
    private bool _readDrafts;
    private HistoryWindow? _history;
    private PDWindow? _welcome;

    public Engine Engine { get; }
    public KitParts Kit { get; }
    public bool IsEnding => _ending;
    internal bool IsDisposed => _disposed;
    internal bool CanPerformEffects => !_savingOnExit && !_disposed;
    public bool ShowsWindow => _panel is not null || Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible);
    public string? BusyWith
    {
        get
        {
            var text = Engine.IsDownloadingText;
            return UpdateActivity.BusyWith(_sends.Count, _downloads.Count + (text ? 1 : 0),
                _publish is { IsVisible: true, HasDraft: true }, Engine.Commands.IsRunning,
                Edits.HasTypedSecret || _settings?.IsVisible == true && Edits.HasDraft, Engine.IsHandlingMessage && !text,
                _welcome is not null && SetupEdit?.HasTypedSecret == true);
        }
    }
    public ILog Log { get; }
    public RecentList Recent => Engine.History;
    public IPopups Popups { get; }
    internal UndoOffer Undo => _undo;
    /// <summary>Settings being edited: not stored before Save, and still there when the window opens again.</summary>
    public SettingsEdits Edits { get; } = new();
    /// <summary>The sign-in on the open setup page of Welcome.</summary>
    internal ServerEdit? SetupEdit { get; set; }
    public string ConfigPath => _store.ConfigPath;
    public string DataFolder => _store.Directory;
    internal NotificationText? NewHistoryNote => Engine.DamagedHistory is { } name
        ? new("NtfyBar started a new message history", $"The old file is damaged. It is kept as {name} in NtfyBar's folder.")
        : null;

    /// <summary>A notification at the start that found it, and in the panel until a topic has the shortcut or the user dismisses it.</summary>
    internal NotificationText? UnplacedShortcutNote => Engine.Config.Publish.UnplacedHotkey is { } keys
        && !new HotkeyPlan(Engine.Config).Bindings.Any(b => b.Hotkey.Text == keys)
        ? new($"{keys} no longer sends the clipboard", "Choose a topic for it in Settings › Topics › Shortcuts.")
        : null;

    /// <summary>Messages, settings or the connection changed.</summary>
    public event Action? Changed;

    public AppModel(ConfigStore store, ILog log, IPopups popups, HttpMessageHandler? handler = null, KitApp? pictureApp = null,
        ICommandRunner? commandRunner = null)
    {
        (_store, Log) = (store, log);
        Engine = new Engine(store, log, handler, commandRunner: commandRunner, pluginProcess: (id, source, preview) =>
            WindowsPluginProcess.StartForPlugin(id, source, preview, Engine!.Config.DownloadDir, store.Directory));
        Edits.Engine = Engine;
        Popups = popups;
        _performer = new(this, popups);
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Notices = new(Engine, dispatcher);
        Popups.ObserveHistory(RecordPopup, PopupNotBack, HistoryPresentationChanged);
        Engine.History.StepsChanged += HistoryPresentationChanged;
        Engine.HistoryCleared += _ =>
        {
            if (_undo.Current is not { } offer) return;
            dispatcher.BeginInvoke(() =>
            {
                if (!_disposed && ReferenceEquals(_undo.Current, offer)) _undo.Clear();
            });
        };
        Notices.Changed += HistoryPresentationChanged;
        _networkSettled = new PDLater(TimeSpan.FromSeconds(2), () =>
        {
            Log.Info("network changed: reconnecting");
            Engine.ReconnectAll();
        });
        _pauseEnds.Tick += (_, _) => { ScheduleResume(); Tell(); };
        Engine.History.Changed += Tell;
        Engine.ConfigChanged += ConfigChanged;
        Engine.RulesChanged += Tell;
        Engine.DamagedHistoryChanged += Tell;
        Engine.StatusChanged += OnStatusChanged;
        Engine.OnEffects += effects => _performer.Perform(effects);
        Kit = new(this, handler is not null || pictureApp is not null, pictureApp);
    }

    public async Task Start(StartOptions options, Action stopTaking)
    {
        _stopTaking = stopTaking;
        Log.Info($"NtfyBar {Version} starting");
        _tray = new TrayIcon(Theme.Tray(0, false), TrayClick, TrayMenu);
        if (options.Background) _ = ShowTrayAgain();

        _configOk = StartEngine();
        _started = true;
        ScheduleResume();
        if (!_configOk && !options.Quiet)
            PostToast("NtfyBar: config.json is not valid", "Open Settings to save a new configuration.", [new("Settings", SettingsAction)]);
        if (!Kit.IsPreview)
        {
            TrySystem("Start with Windows", () => Kit.MigrateAutostart(_configOk ? Engine.Config.LaunchAtLogin : null), quiet: options.Quiet);
            TrySystem("the command line PATH", Kit.AddCommandPath, quiet: true);
            ApplyHotKey();
        }
        Tell();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;

        await Kit.Begin(options, Kit.WelcomeShown || Engine.Config.Topics.Count > 0 || options.UpdatedFrom is not null || options.UpdateFailed is not null);
        if (_ending) return;
        if (options.Action == StartAction.Open)
        {
            if (_configOk && Engine.Config.Topics.Count == 0 && !Kit.WelcomeShown && options.UpdateFailed is null) ShowWelcome();
        }
        else if (options.Action is StartAction.Send or StartAction.InstallUpdate)
            HandleStart(options with { UpdatedFrom = null, UpdateFailed = null });
    }

    internal bool StartEngine()
    {
        var valid = Engine.Start();
        if (valid) RestoreDrafts();
        if (Engine.SendShortcutUnplaced && UnplacedShortcutNote is { } note)
            PostToast(note.Title, note.Body, [new("Settings", SettingsAction)], notice: AppNotice("history", "A shortcut needs a topic"));
        return valid;
    }

    private void RestoreDrafts()
    {
        if (_ending || _readDrafts) return;
        _readDrafts = true;
        if (_store.TakeDrafts() is not { } drafts) return;
        _publishDraft = drafts.Publish;
        Edits.RestoreDrafts(drafts, Engine);
        if (Kit.ReportDraft is null) Kit.ReportDraft = drafts.Report;
    }

    public void SaveDrafts()
    {
        if (!_readDrafts) return;
        try { _store.SaveDrafts(Edits.SaveDrafts(_publish?.Draft ?? _publishDraft, Kit.ReportDraft)); }
        catch (Exception e) { Log.Warn($"drafts.dat could not be saved ({e.GetType().Name})"); }
    }

    private async Task ShowTrayAgain()
    {
        // Explorer can still be starting when the sign-in entry runs.
        await Task.Delay(TimeSpan.FromSeconds(30));
        _tray?.ShowAgain();
    }

    public async void HandleStart(StartOptions request, string? activation = null)
    {
        if (_ending) return;
        if (request.UpdatedFrom is not null || request.UpdateFailed is not null)
            await Kit.ApplyOutcome(request);
        if (_ending) return;
        switch (request.Action)
        {
            case StartAction.Open:
                Kit.Guide.UserOpenedApp();
                if (_configOk && Engine.Config.Topics.Count == 0) ShowWelcome();
                else ShowPanel();
                break;
            case StartAction.Send: await SendFromExplorer(request); break;
            case StartAction.Toast:
                if (activation is null) ShowPanel();
                else ActivateToast(activation);
                break;
            case StartAction.Quit: Quit(); break;
            case StartAction.InstallUpdate: await Kit.InstallUpdate(); break;
        }
    }

    public void ActivateToast(string arguments)
    {
        if (!_ending) OnToastActivated(ToastArguments.Parse(arguments));
    }

    public static string Version => typeof(AppModel).Assembly.GetName().Version?.ToString(3) ?? "";

    private void Tell()
    {
        if (_ending) return;
        if (_started && !_historyNotePosted && NewHistoryNote is { } note)
        {
            _historyNotePosted = true;
            PostToast(note.Title, note.Body, notice: AppNotice("history", "NtfyBar started a new message history"));
        }
        var unread = Engine.PanelUnread;
        var count = unread.Sum(row => row.Count);
        if (_tray is not null)
        {
            var badge = (Math.Min(count, 10), unread.Any(row => row.Priority == 5));
            _tray.Tip = count == 0 ? $"NtfyBar, {StatusLine}" : $"NtfyBar, {count} unread, {StatusLine}";
            if (_badge != badge)
            {
                _tray.Icon = Theme.Tray(badge.Item1, badge.Item2);
                _badge = badge;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>For pictures: what Windows says about notifications.</summary>
    public Func<bool?> AskWindows { get; init; } = () => Toasts.Allowed;
    public bool? NotificationsAllowed => AskWindows();

    // ---- State in words ----

    public string Label(IncomingMessage m) => (Engine.Config.Topic(m.Topic.Id) ?? m.Topic).DisplayLabel;

    /// <summary>"Connected", "Notifications paused until 14:30": one line for the menu and the icon's tooltip.</summary>
    public string StatusLine => StatusSummary.Line(Engine.Config, Engine.StreamStates, DateTimeOffset.Now);

    internal bool AlertsMuted(Guid topicId) => Engine.Config.IsPaused(DateTimeOffset.Now)
        || Engine.Config.Topic(topicId) is not { Enabled: true } topic || topic.IsMuted(DateTimeOffset.Now);

    internal Func<ToastNotice, bool> Toast { get; init; } = Toasts.Show;
    internal Func<string, bool> Browse { get; init; } = Shell.Browse;
    internal Func<string, bool> StartFile { get; init; } = Shell.Open;
    internal Action<string>? RevealFile { get; init; }
    internal Func<string, bool> OpenFolder { get; init; } = Shell.OpenFolder;
    internal Func<ClipboardContent?> ReadClipboard { get; init; } = ClipboardIO.Read;
    internal Func<string, bool> PutText { get; init; } = ClipboardIO.SetText;
    internal Action<string> PlaySound { get; init; } = Sounds.Play;
    internal bool PostToast(string title, string? body = null, IEnumerable<ToastButtonSpec>? buttons = null,
        string? tag = null, bool silent = false, string? activation = null, string? activationValue = null,
        NoticeEntry? notice = null, bool recordNotice = true)
    {
        if (!Toast(new(title, body, buttons, tag, silent, activation, activationValue, notice?.Id))) return false;
        if (recordNotice && notice is not null)
            Engine.OwnNotices.Present(notice, "banner");
        return true;
    }

    private void ConfigChanged()
    {
        if (_started)
        {
            _configOk = true;
            RestoreDrafts();
        }
        ScheduleResume();
        _publish?.RefreshTopic();
        if (_started && !Kit.IsPreview && !_ending && !_recordingHotKey) RegisterHotkeys(new HotkeyPlan(Engine.Config));
        Tell();
    }

    private void ScheduleResume()
    {
        _pauseEnds.Stop();
        if (Engine.Config.PausedUntil is not { } until || until == MuteTime.Always || until <= DateTimeOffset.Now) return;
        _pauseEnds.Interval = TimeSpan.FromSeconds(Math.Clamp((until - DateTimeOffset.Now).TotalSeconds, 0.01, 86400));
        _pauseEnds.Start();
    }

    // ---- Settings ----

    /// <summary>Changes and stores the settings; "" or what went wrong.</summary>
    public string Update(Action<AppConfig> change, bool repairInvalid = true)
    {
        try
        {
            Engine.UpdateConfig(change, repairInvalid);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"settings not saved: {e.GetType().Name}");
            return $"Couldn't save: {e.Message}";
        }
        return "";
    }

    public string UpdateRules(Action<RulesFile> change)
    {
        try { Engine.EditRules(change, repairInvalid: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"rules not saved: {e.GetType().Name}");
            return $"Couldn't save: {e.Message}";
        }
        return "";
    }

    /// <summary>For switches, which have no place for an error of their own.</summary>
    public void Try(Action<AppConfig> change, bool repairInvalid = true)
    {
        if (Update(change, repairInvalid) is { Length: > 0 } problem) PostToast("Settings not saved", problem);
    }

    public bool CommandOnPath => !Kit.IsPreview && UserPath.CommandOnPath;
    public bool SetAutostart(bool on) => !Kit.IsPreview && TrySystem("Start with Windows", () => Kit.SetAutostart(on));
    public bool SetSendTo(bool on) => !Kit.IsPreview && TrySystem("the Send To menu", () => Kit.SetSendTo(on));

    private bool TrySystem(string what, Action action, bool quiet = false)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            // Registry or shortcut trouble (policy, missing WScript.Shell …).
            Log.Error($"{what} not changed: {e.GetType().Name}");
            if (!quiet) PostToast($"Couldn't change {what}", e.Message);
            return false;
        }
    }

    internal delegate IDisposable? RegisterHotkey(string spec, Action pressed, out string? error);
    internal RegisterHotkey RegisterKey { get; init; } = HotKey.TryRegister;

    public IReadOnlyDictionary<HotkeySlot, string> HotKeyProblems { get; private set; } = new Dictionary<HotkeySlot, string>();

    public void ApplyHotKey()
    {
        _recordingHotKey = false;
        RegisterHotkeys(new HotkeyPlan(Engine.Config), force: true);
    }

    private void RegisterHotkeys(HotkeyPlan plan, bool force = false)
    {
        if (!force && _appliedHotkeys is { } previous && plan.Bindings.SequenceEqual(previous.Bindings)
            && plan.Problems.SequenceEqual(previous.Problems)) return;
        ClearHotKeys();
        _appliedHotkeys = plan;
        var problems = new Dictionary<HotkeySlot, string>(plan.Problems);
        foreach (var binding in plan.Bindings)
        {
            var key = RegisterKey(binding.Hotkey.Text, () => HotkeyPressed(binding.Slot), out var error);
            if (key is not null) _hotKeys.Add(key);
            else if (error is not null) problems[binding.Slot] = error;
        }
        HotKeyProblems = problems;
    }

    private async void HotkeyPressed(HotkeySlot slot)
    {
        if (_ending || Engine.Config.Topic(slot.TopicId) is not { Enabled: true } topic) return;
        Kit.Usage.Count("hotkeys");
        if (slot.Action == HotkeyAction.SendClipboard) { SendClipboard(topic); return; }
        var latest = Engine.History.Recent(topic.Id, 1).FirstOrDefault();
        if (latest is null)
        {
            FinishHotkey(HotkeyActions.CopyOutcome(null, topic.DisplayLabel));
            return;
        }

        var running = slot.Action == HotkeyAction.RunLatest;
        if (running && (string.IsNullOrWhiteSpace(topic.RunLatestCommand) || !_runningLatest.Add(topic.Id))) return;
        if ((latest.Message.Kind == ClipKind.TextAttachment && await FetchTextAsync(latest) is null) || _ending)
        {
            if (running) _runningLatest.Remove(topic.Id);
            else if (!_ending) ActionResult(latest, false, "copied");
            return;
        }
        if (!running)
        {
            FinishHotkey(HotkeyActions.CopyOutcome(latest, topic.DisplayLabel), latest);
            return;
        }
        if (Engine.Config.Topic(topic.Id) is not { Enabled: true })
        {
            _runningLatest.Remove(topic.Id);
            return;
        }
        Engine.RunCommand(new(topic.RunLatestCommand!, TimeoutSec: 60, NotifyOnFailure: false), latest, onResult: result =>
        {
            _runningLatest.Remove(topic.Id);
            FinishHotkey(HotkeyActions.CommandOutcome(result));
        }, onDiscarded: () => _runningLatest.Remove(topic.Id), recordHistory: false);
    }

    private void FinishHotkey(HotkeyActions.Outcome outcome, RecentItem? message = null)
    {
        if (_ending) return;
        if (outcome.Copy is not { } text || ActionResult(message, CopyText(text), "copied"))
            PostToast(outcome.Feedback);
    }

    /// <summary>While a new shortcut is recorded none of the app's shortcuts fire.</summary>
    public void SuspendHotKey()
    {
        _recordingHotKey = true;
        ClearHotKeys();
    }

    private void ClearHotKeys()
    {
        foreach (var hotkey in _hotKeys) hotkey.Dispose();
        _hotKeys.Clear();
    }

    public void SuspendTopicHotKeys(bool suspended)
    {
        if (suspended) SuspendHotKey();
        else ApplyHotKey();
    }

    public void PreviewPopup(PopupUrgency urgency) => Popups.ShowPreview(urgency, Engine.Config.AlertStyleFor(urgency));

    public async Task<string> TestTopic(TopicConfig draft, int priority)
    {
        var now = DateTimeOffset.UtcNow;
        var message = new NtfyMessage
        {
            Id = "preview-" + Guid.NewGuid().ToString("N"), Time = now.ToUnixTimeSeconds(), Event = "message",
            Title = "NtfyBar test", Message = "Test message from NtfyBar Settings.", Priority = Math.Clamp(priority, 1, 5),
        };
        var item = new RecentItem(new(draft.ServerId, draft, message, ClipKind.Text, Handling.Live, false, now));
        var config = Engine.Config;
        var effects = await Engine.Dispatcher.PlanPreviewAsync(item, draft, config, _quit.Token, Engine.CanRenderCard);
        _performer.Perform(effects, preview: true);
        return "";
    }

    // ---- Receiving ----

    private void OnStatusChanged(Guid serverId, StreamStatus status)
    {
        if (_ending) return;
        Tell();
        if (status.State == StreamState.Connected) _warned.Remove(serverId);
        if (status.IsTerminal && _tray is not null && Engine.Config.Server(serverId) is { } server)
        {
            // Once per outage, because network retries end here again; once more after the server's settings changed.
            var about = (server.Url, server.Auth.HeaderValue);
            if (_warned.TryGetValue(serverId, out var known) && known == about) return;
            _warned[serverId] = about;
            var note = NotificationText.ServerRefuses(status);
            PostToast(note.Title, note.Body, [new("Settings", ServersAction)], activation: ServersAction, notice: AppNotice("server", "NtfyBar can't receive"));
        }
    }

    internal Task<string?> FetchTextAsync(RecentItem item, bool quiet = false) => item.Text is { } known
        ? Task.FromResult<string?>(known) : FetchOnce(_texts, item.Key, () => FetchText(item, quiet));

    private async Task<string?> FetchOnce(Dictionary<HistoryKey, Task<string?>> pending, HistoryKey key, Func<Task<string?>> fetch)
    {
        if (pending.TryGetValue(key, out var current)) return await current;
        var work = fetch();
        pending.Add(key, work);
        try { return await Track(_downloads, work); }
        finally { pending.Remove(key); }
    }

    private async Task<string?> FetchText(RecentItem item, bool quiet)
    {
        if (_disposed) return null;
        var r = await Engine.DownloadTextAsync(item.Message, _quit.Token);
        Log.Info($"text attachment {item.Id}: {r.Status}");
        if (r.Status == DownloadStatus.Saved)
        {
            item.Text = r.Text ?? "";
            Engine.History.Touch();
            return item.Text;
        }
        if (!quiet) Say($"Long text not copied: {r.Describe()}", false);
        return null;
    }

    internal Task<string?> FetchFileAsync(RecentItem item, bool quiet = false) => item.Path is { } known && File.Exists(known)
        ? Task.FromResult<string?>(known) : FetchOnce(_files, item.Key, () => FetchFile(item, quiet));

    private async Task<string?> FetchFile(RecentItem item, bool quiet)
    {
        if (_disposed) return null;
        var r = await Engine.DownloadAsync(item.Message, _quit.Token);
        Log.Info($"attachment {item.Id}: {r.Status}");
        if (r is { Status: DownloadStatus.Saved, Path: { } path })
        {
            Shell.MarkFromInternet(path);
            item.Path = path;
            Engine.History.Touch();
            return path;
        }
        if (!quiet) Say($"{AttachmentName(item)}: {r.Describe()}", false);
        return null;
    }

    internal bool CopyText(string text)
    {
        if (text.Length == 0) return false;
        if (PutText(text))
        {
            Log.Info($"copied text ({text.Length} chars)");
            return true;
        }
        Log.Warn("clipboard busy: text not copied");
        Say("Couldn't copy: another app is holding the clipboard. Try again.", false);
        return false;
    }

    internal Func<string, bool, bool>? PutFile { get; init; }

    internal bool CopyFile(string path, bool picture)
    {
        // A picture GDI+ can't decode (WebP, HEIC …) still goes on the clipboard, as a file.
        var ok = PutFile?.Invoke(path, picture) ?? ((picture && ClipboardIO.SetImageFile(path)) || ClipboardIO.SetFiles(path));
        if (!ok) Log.Warn("clipboard busy: file not copied");
        return ok;
    }

    internal bool CopyAutomatically(long order, Func<bool> copy)
    {
        if (!CanPerformEffects || order > 0 && order < Engine.ClipboardOrder || !copy()) return false;
        Engine.RememberClipboardOrder(order);
        return true;
    }

    private bool CopyForAgent(RecentItem item, string label)
    {
        if (_ending) return false;
        var executable = Path.Combine(AppContext.BaseDirectory, "bin", "ntfybar.exe");
        var prompt = MessageAgentPrompt.Make(item, label, Engine.Config, File.Exists(executable) ? executable : null, DateTimeOffset.Now);
        return prompt is not null && PutText(prompt);
    }

    private PDMenuEntry AgentCopyEntry(RecentItem item)
    {
        var copied = _agentCopy.Key == item.Key && Environment.TickCount64 < _agentCopy.Until;
        return new(copied ? AgentCopied : MessageAgentPrompt.Label, () =>
        {
            if (!ActionResult(item, CopyForAgent(item, Label(item.Message)), "agent")) return;
            _agentCopy = (item.Key, Environment.TickCount64 + 2000);
            Say("Copied. Paste it into an agent's session.", true);
        }, Glyph: copied ? PDGlyph.Check : PDGlyph.Copy);
    }

    public static string AttachmentName(RecentItem item) => item.Message.Message.Attachment?.Name ?? "Attachment";

    // ---- What one can do with a message ----

    /// <summary>Its text, or its file (downloaded first when needed). True when it is on the clipboard.</summary>
    public async Task<bool> CopyAsync(RecentItem item, bool handled = true)
    {
        bool copied;
        if (item.Message.Kind is ClipKind.Text or ClipKind.TextAttachment)
            copied = await FetchTextAsync(item) is { } text && !_ending && CopyText(text.Length > 0 ? text : item.Message.Message.Title ?? "");
        else copied = await FetchFileAsync(item) is { } path && !_ending && CopyFile(path, item.Message.Kind == ClipKind.Image);
        if (copied && handled) Kit.Handled(item.Message);
        return ActionResult(item, copied, item.Message.Kind is ClipKind.Image or ClipKind.File ? "fileCopied" : "copied");
    }

    /// <summary>Its page, or its file.</summary>
    public async void Open(RecentItem item, bool handled = true)
    {
        Engine.MarkRead(item);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File)
        {
            var path = await FetchFileAsync(item);
            if (!_ending && ActionResult(item, path is not null && OpenFile(path), path is not null && !FileNames.CanOpen(path) ? "folder" : "file")
                && handled) Kit.Handled(item.Message);
        }
        else if (item.Link is { } link)
        {
            if (!ActionResult(item, Browse(link), "opened")) Say(NoBrowser, false);
            else if (handled) Kit.Handled(item.Message);
        }
    }

    public async void Reveal(RecentItem item)
    {
        var path = await FetchFileAsync(item);
        if (!_ending && ActionResult(item, path is not null && RevealPath(path), "folder")) Kit.Handled(item.Message);
    }

    private bool RevealPath(string path)
    {
        if (RevealFile is not { } overrideReveal) return Shell.Reveal(path);
        overrideReveal(path);
        return true;
    }

    /// <summary>Anyone who may write to a topic can send a file, so only harmless types start here. The others are shown in their folder.</summary>
    private bool OpenFile(string path)
    {
        if (!FileNames.CanOpen(path)) return RevealPath(path);
        if (StartFile(path)) return true;
        PostToast("Couldn't open the file", "Windows has no app for this file type.", [new("Open folder", RevealAction, path)]);
        return false;
    }

    private async void OnToastActivated(ToastArguments args)
    {
        args.TryGetValue(Toasts.ActionKey, out var action);
        args.TryGetValue(Toasts.ValueKey, out var value);
        Log.Info($"notification clicked: {action ?? "(body)"}");
        if (args.TryGetValue(Toasts.NoticeKey, out var entryId) && Guid.TryParse(entryId, out var noticeId))
        {
            await ActivateOwnNotice(noticeId, action, value);
            return;
        }
        switch (action)
        {
            case CopyAction or FetchAction or LinkAction or MessageAction or OutputAction or OutputCopyAction or OutputLinkAction:
                var output = action is OutputAction or OutputCopyAction or OutputLinkAction;
                if (FindToastMessage(value) is not { } item) PostToast("That message is gone", "It was deleted, or many newer ones came since.");
                else if (action is CopyAction or OutputCopyAction)
                {
                    if (await CopyAsync(item, handled: !output)) Engine.MarkRead(item);
                }
                else if (action is MessageAction or OutputAction) FollowNotification(item, handled: !output);
                else Open(item, handled: !output);
                break;
            case OpenAction or RevealAction when File.Exists(value):
                if (Engine.History.Items.FirstOrDefault(item => item.Path == value) is { } saved)
                {
                    if (action == OpenAction) Open(saved); else Reveal(saved);
                }
                else if (action == OpenAction) OpenFile(value);
                else RevealPath(value);
                break;
            case OpenAction or RevealAction:
                Shell.OpenFolder(Engine.Config.DownloadDir);  // the file was moved or deleted
                break;
            case HistoryAction:
                ShowHistory();
                break;
            case SettingsAction:
                ShowSettings();
                break;
            case ServersAction:
                ShowSettings("Servers");
                break;
            default:
                ShowPanel();
                break;
        }
    }

    /// <summary>A click on a message's notification, as on the Mac: its link, else its popup.</summary>
    private void FollowNotification(RecentItem item, bool handled)
    {
        Engine.MarkRead(item);
        if (handled) Kit.Handled(item.Message);
        if (SafeOpen.Url(item.Ntfy.Click) is not { } link)
        {
            Record(item, NoticeWhat.Acted, NoticeWho.You, "opened");
            ShowRecent(item);
        }
        else if (!ActionResult(item, Browse(link.AbsoluteUri), "opened")) Say(NoBrowser, false);
    }

    private const string NoBrowser = "Windows has no browser to open the link.";

    internal static string ToastKey(RecentItem item) => $"{item.TopicId:N}/{item.Id}";

    private RecentItem? FindToastMessage(string? value) =>
        value is { Length: > 33 } && value[32] == '/' && Guid.TryParseExact(value[..32], "N", out var topic)
            ? Engine.History.Find(topic, value[33..]) : Engine.History.Find(value);

    public void ShowRecent(RecentItem item)
    {
        Engine.MarkRead(item);
        _performer.Show(MessagePopup(item), reopening: true);
    }

    public async Task<string?> PerformPopup(PopupContent content, PopupContent.Button button)
    {
        const string failure = "Failed";
        if (_ending) return failure;
        if (content.IsPreview)
        {
            if (button.Action is PopupButtonAction.Dismiss) Popups.Dismiss(content.Key);
            return button.Action is PopupButtonAction.Open or PopupButtonAction.Dismiss ? null : failure;
        }
        var item = PopupMessage(content);
        void Step(string what, string who, string? code = null) =>
            RecordPopup(content, new(DateTimeOffset.UtcNow, what, who, code));
        string Failed(string label = failure)
        {
            if (!_ending) Step(NoticeWhat.Joined, NoticeWho.App, "buttonFailed");  // the quit stopped it, not a fault
            return label;
        }

        if (button.Action is not PopupButtonAction.Dismiss && !Engine.CanUsePopup(content))
            return Failed(content.Plugin is null ? failure : "Failed ✗");
        string? code = null;
        if (button.Action is PopupButtonAction.CopyForAgent(var received))
        {
            if (content.Plugin is not null || !content.Buttons.Contains(button) || !CopyForAgent(item ?? received, content.Header))
                return Failed();
            Step(NoticeWhat.Acted, NoticeWho.You, "agent");
            return null;
        }
        switch (button.Action)
        {
            case PopupButtonAction.Open(var url):
                if (SafeOpen.Url(url.OriginalString) is not { } safe || !Browse(safe.AbsoluteUri)) return Failed();
                code = content.Buttons.Contains(button) ? "opened" : "link";
                ReadAndDismiss();
                break;
            case PopupButtonAction.Copy(var text):
                if (!CopyText(text)) return Failed();
                code = "copied";
                break;
            case PopupButtonAction.Attachment(var copy) when item is not null:
                if (item.Message.Kind == ClipKind.TextAttachment && copy)
                {
                    if (await FetchTextAsync(item) is not { } full || _ending || !CopyText(full)) return Failed();
                }
                else if (await FetchFileAsync(item) is not { } path || _ending || copy && !CopyFile(path, item.Message.Kind == ClipKind.Image))
                    return Failed();
                code = copy ? "fileCopied" : "file";
                break;
            case PopupButtonAction.AttachmentFolder:
                var opened = item?.Path is { } saved && File.Exists(saved) ? RevealPath(saved) : OpenFolder(Engine.Config.DownloadDir);
                if (!opened) return Failed();
                code = "folder";
                break;
            case PopupButtonAction.Plugin(var pluginButton):
                var result = await Engine.PerformPluginButton(content, pluginButton);
                if (_ending || !Popups.Contains(content)) return null;
                if (!result.Succeeded) return Failed("Failed ✗");
                if (result.Content is not { } replacement) ReadAndDismiss();
                else if (Engine.CanUsePopup(replacement)) _performer.Show(replacement);
                else return Failed("Failed ✗");
                code = "button";
                break;
            case PopupButtonAction.Dismiss:
                ReadAndDismiss();
                break;
            case PopupButtonAction.ShowPopup when item is not null:
                ShowRecent(item);
                return null;
            case PopupButtonAction.ShowHistory:
                ShowHistory();
                Popups.Dismiss(content.Key);
                code = "opened";
                break;
            case PopupButtonAction.Http(var action):
                if (!await Track(_downloads, Engine.PerformHttpActionAsync(action, _quit.Token)) || _ending) return Failed();
                if (item is not null) Engine.MarkRead(item);
                if (button.Clears) Popups.Dismiss(content.Key);
                code = "button";
                break;
            default:
                return Failed();
        }
        if (code is not null) Step(NoticeWhat.Acted, NoticeWho.You, code);
        if (item is not null) Kit.Handled(item.Message);
        return null;

        void ReadAndDismiss()
        {
            if (item is not null) Engine.MarkRead(item);
            Popups.Dismiss(content.Key);
        }
    }

    internal void TrackDownload(Task work) => _ = Track(_downloads, Complete(work));

    private async Task<bool> Complete(Task work)
    {
        try { await work; return true; }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) { Log.Warn($"effect failed: {e.GetType().Name}"); return false; }
    }

    internal async Task<bool> WaitUntil(DateTimeOffset time)
    {
        try
        {
            var remaining = time - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, _quit.Token);
        }
        catch (OperationCanceledException) { return false; }
        return !_disposed;
    }

    internal void PublishEffect(Effect.Publish publish) => _ = Track(_sends, Complete(Engine.PublishDeliveryAsync(publish, _quit.Token)));

    // ---- Sending ----

    /// <summary>A topic's Send clipboard shortcut.</summary>
    private async void SendClipboard(TopicConfig topic)
    {
        Log.Info("send clipboard");
        var clip = ReadClipboard();
        if (clip is null) Say("Couldn't send: another app is holding the clipboard. Try again.", false);
        else if (clip.Payload == ClipboardPayload.Empty) Say("Couldn't send: the clipboard is empty", false);
        else if (clip.Files.Any(Directory.Exists)) Say("Couldn't send: folders can't be sent. Zip it first.", false);
        else await SendAsync(topic.Id, clip.Text, clip.Png, clip.Files);
    }

    /// <summary>Explorer's Send to and <c>--send</c> open Publish with the files. Only a topic named with <c>--topic</c> gets them at once.</summary>
    private async Task SendAsync(Guid topic, string? text, byte[]? png, IReadOnlyList<string> files)
    {
        if (files.Count > 0 || png is not null) Say("Sending…", null);
        var r = await PublishAsync(topic, text, png, files);
        Log.Info($"send {(r.Ok ? "ok" : "failed")}");
        Say(r.Text, r.Ok);
    }

    public Task<SendOutcome> PublishAsync(Guid topic, string? text, byte[]? png, IReadOnlyList<string> files,
        string? title = null, IReadOnlyList<string>? tags = null, int priority = 3, Action<SendProgress>? onSent = null, bool excludeDataFiles = false)
    {
        return Track(_sends, Send());

        async Task<SendOutcome> Send()
        {
            if (_ending) return new(false, "NtfyBar is closing.");
            var result = await Engine.SendAsync(topic, text, png, files.ToArray(), title, tags, priority, _quit.Token, onSent, excludeDataFiles);
            if (result.Ok) Kit.Usage.Count("published");
            return result;
        }
    }

    private async Task<T> Track<T>(HashSet<Task> pending, Task<T> work)
    {
        pending.Add(work);
        try { return await work; }
        finally { pending.Remove(work); }
    }

    public async Task FinishWork(CancellationToken stop)
    {
        await Engine.WaitForDispatchAsync(stop);
        while (_sends.Count + _downloads.Count > 0 || Engine.Commands.IsRunning)
        {
            var commands = Engine.Commands.WaitForIdleAsync(stop);
            await Task.WhenAll(_sends.Concat(_downloads).Append(commands).ToArray()).WaitAsync(stop);
            _sends.RemoveWhere(task => task.IsCompleted);
            _downloads.RemoveWhere(task => task.IsCompleted);
        }
        stop.ThrowIfCancellationRequested();
        await Engine.FlushHistoryAsync(stop);
    }

    /// <summary>In the panel while it is open, else as a notification. <paramref name="ok"/> null: still going on, only for the panel.</summary>
    private void Say(string text, bool? ok)
    {
        if (_ending) return;
        if (_panelView is not null) _panelView.Say(text, ok);
        else if (ok is { } done) PostToast(text, silent: done);
    }

    // ---- Windows ----

    internal BellOpens TrayAction(bool secondary) => Engine.Config.OpenBell(secondary);

    private void TrayClick(bool secondary)
    {
        if (_ending || _tray is null) return;
        if (TrayAction(secondary) == BellOpens.Menu)
        {
            LeavePanel(_tray.OpenMenu);
        }
        else if (DateTime.UtcNow - _tray.PanelClosed > TimeSpan.FromMilliseconds(400))
            TogglePanel();
    }

    private void TogglePanel()
    {
        if (_panel is not null) _panel.Close();
        else ShowPanel();
    }

    public void ShowPanel()
    {
        if (_ending) return;
        Kit.MakeWay();
        if (_panel is not null) { _panel.Activate(); return; }
        var view = new RecentPanel(this);
        _panel = new PDPanelWindow(RecentPanel.Width0, RecentPanel.Height0) { Content = view };
        _panelView = view;
        _panelOpened = DateTimeOffset.UtcNow;
        _panel.PreviewKeyDown += (_, e) => view.OnKey(e);
        _panel.Closed += (_, _) =>
        {
            view.Closed();
            (_panel, _panelView) = (null, null);
            if (_tray is not null) _tray.PanelClosed = DateTime.UtcNow;
            if (!_openingWindow && !_ending) Kit.PanelClosed(DateTimeOffset.UtcNow - _panelOpened);
        };
        _panel.ShowAtTray();
        view.Focus();
    }

    /// <summary>The way out of the panel to another window.</summary>
    public void LeavePanel(Action open)
    {
        if (_ending) return;
        _openingWindow = true;
        try
        {
            _panel?.Close();
            Kit.MakeWay();
            open();
        }
        finally { _openingWindow = false; }
    }

    public void ShowSettings(string page = "", string group = "") => LeavePanel(() =>
    {
        if (_settings is null)
        {
            Kit.Usage.Count(UsageCounter.SettingsOpened);
            _settings = new SettingsWindow(this, page);
            _settings.Closed += (_, _) => _settings = null;
        }
        else if (page.Length > 0) _settings.Go(page);
        _settings.Bring();
        if (group.Length > 0) _settings.Go(page, group);
    });

    public void ShowHistory(RecentItem? reveal = null) => LeavePanel(() =>
    {
        if (_history is null)
        {
            _history = new HistoryWindow(this);
            _history.Closed += (_, _) => _history = null;
        }
        _history.Bring();
        if (reveal is not null) _history.View.Reveal(reveal);
        else if (_revealNotice is { } notice)
        {
            _revealNotice = null;
            _history.View.RevealNotice(notice);
        }
    });

    public void MarkRead(HistoryFilter scope, (long Start, long End)? times = null, RecentItem? olderThan = null)
    {
        var items = Engine.MarkRead(scope, times, olderThan);
        if (items.Count > 0) _undo.Show($"Marked {items.Count} read", "Undo makes them unread again", () => Engine.MarkUnread(items));
    }

    public void Delete(RecentItem item)
    {
        if (Engine.History.Find(item.TopicId, item.Id) is not { } current || current.ReceivedAt != item.ReceivedAt || !Engine.Delete(current)) return;
        var title = current.Title is { Length: > 0 } name ? name : OneLine(current.Body);
        if (string.IsNullOrWhiteSpace(title)) title = current.Ntfy.Attachment?.Name ?? "Message";
        _undo.Show($"Deleted: {Publisher.Preview(title, RecentItem.LabelChars)}", "Deleted from this PC, not from the server", () => Engine.Restore(current));
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

    public IEnumerable<PDMenuEntry?> MessageMenu(RecentItem item, HistoryFilter scope, bool inPanel, Action copy, Action delete)
    {
        var file = item.Message.Kind is ClipKind.Image or ClipKind.File;
        var expired = item.Message.Kind == ClipKind.ExpiredAttachment;
        if (file) yield return new("Open", () => Open(item), "Enter", PDGlyph.Open);
        else if (item.Link is not null) yield return new("Open Link", () => Open(item), OwnLink(item) is null ? "" : "Enter", PDGlyph.Open);
        if (file) yield return new("Show in Folder", () => Reveal(item), Glyph: PDGlyph.Folder);
        if (!expired) yield return new(file ? "Copy File" : "Copy Message", copy, inPanel ? "C" : "", PDGlyph.Copy);
        if (item.Title is { Length: > 0 } title) yield return new("Copy Title", () => ActionResult(item, CopyText(title), "copied"));
        if (item.Link is { } link) yield return new("Copy Link", () => ActionResult(item, CopyText(link), "copied"));
        if (!item.Sent) yield return AgentCopyEntry(item);
        yield return null;
        if (!item.Sent)
            yield return new(item.Read ? "Mark Unread" : "Mark Read",
                () => SetRead(item, !item.Read), inPanel ? "R" : "");
        yield return new("Mark Older as Read", () => MarkRead(scope, olderThan: item),
            Enabled: Engine.History.UnreadMatching(scope, item) > 0);
        yield return null;
        if (!item.Sent) yield return new("Snooze", Glyph: PDGlyph.Clock, Items: PDSnooze.Menu(delay => Snooze(item, delay)));
        yield return new("Show Its Popup Again", () => LeavePanel(() => ShowRecent(item)));
        if (inPanel) yield return new("Show in History", () => ShowHistory(item));
        if (Engine.Config.Topic(item.TopicId) is { } topic)
        {
            var now = DateTimeOffset.Now;
            yield return topic.IsMuted(now)
                ? new($"Unmute This Topic (muted {MuteTime.Words(topic.MutedUntil!.Value, now)})", () => Mute(topic.Id, null), Glyph: PDGlyph.Bell)
                : new("Mute This Topic", Glyph: PDGlyph.BellOff, Items: MuteTimes(topic.Id));
        }
        yield return null;
        yield return new("Delete from History", delete, inPanel ? "Del" : "", PDGlyph.Delete);
    }

    public void ShowPublish(IReadOnlyList<string> files) => LeavePanel(() =>
    {
        if (_publish is null)
        {
            _publish = new PublishWindow(this, _publishDraft);
            _publishDraft = null;
            _publish.Closed += (_, _) => _publish = null;
        }
        if (files.Count > 0) _publish.AddFiles(files);
        _publish.Bring();
    });

    public void ShowWelcome() => LeavePanel(() =>
    {
        if (_welcome is null)
        {
            _welcome = Welcome.Window(this);
            _welcome.Closed += (_, _) => _welcome = null;
        }
        _welcome.Bring();
        Kit.MarkWelcomeShown();
    });

    /// <summary>The icon's menu, also the panel's "…". Built per click, so it shows how things are.</summary>
    public IEnumerable<PDMenuEntry?> TrayMenu()
    {
        var card = Kit.Cards.Entries();
        foreach (var entry in card) yield return entry;
        if (card.Count > 0) yield return null;
        yield return new(StatusLine, Enabled: false);
        if (Engine.OverallStatus is { IsTerminal: true }) yield return new("Check Settings…", () => ShowSettings("Servers"), Glyph: PDGlyph.Warning);
        yield return null;
        if (_panel is null) yield return new("Recent Messages", ShowPanel, Glyph: PDGlyph.Bell);
        yield return new("Publish…", () => ShowPublish([]), Glyph: PDGlyph.Send, Enabled: Engine.Config.Topics.Any(t => t.Enabled));
        var recent = Engine.Recent;
        if (recent.Count > 0) yield return new("Recent", Items: [.. recent.Select(RecentMenu)]);
        yield return new("Mark All Read", () => MarkRead(new()), Glyph: PDGlyph.Check, Enabled: Engine.UnreadCount > 0);
        yield return new("Dismiss All Popups", Popups.DismissAll, Enabled: Popups.Count > 0);
        var pause = PauseTimes();
        if (Engine.Config.IsPaused(DateTimeOffset.Now))
        {
            pause.Insert(0, null);
            pause.Insert(0, new("Resume", () => Pause(null)));
        }
        yield return new("Pause Notifications", Glyph: PDGlyph.BellOff, Items: pause);
        yield return null;
        yield return new("History…", () => ShowHistory());
        yield return new("Open Downloads", () => Shell.OpenFolder(Engine.Config.DownloadDir), Glyph: PDGlyph.Folder);
        yield return Kit.UpdateEntry();
        yield return new("Settings…", () => ShowSettings(), Glyph: PDGlyph.Gear);
        yield return null;
        foreach (var entry in Kit.ReportEntries()) yield return entry;
        yield return null;
        yield return new("About NtfyBar", () => ShowSettings("About"), Glyph: PDGlyph.Info);
        foreach (var entry in Kit.GuideEntries()) yield return entry;
        yield return Kit.SupportEntry();
        yield return null;
        yield return new("Quit NtfyBar", Quit, Glyph: PDGlyph.Power);
    }

    private PDMenuEntry RecentMenu(RecentItem item)
    {
        var title = item.DisplayTitle(Engine.Config.Publish.Title) ?? OneLine(item.Body);
        if (string.IsNullOrWhiteSpace(title)) title = AttachmentName(item);
        var file = item.Message.Kind is ClipKind.Image or ClipKind.File;
        List<PDMenuEntry?> actions =
        [
            new("Copy", async () => await CopyAsync(item), Enabled: item.Message.Kind != ClipKind.ExpiredAttachment),
            new("Open", file || item.Link is not null ? () => Open(item) : () => LeavePanel(() => ShowRecent(item))),
        ];
        if (!item.Sent) actions.Insert(1, AgentCopyEntry(item));
        return new($"{(item.Sent ? "Sent · " : "")}{Label(item.Message)} · {Publisher.Preview(title, RecentItem.LabelChars)}", Items: actions);
    }

    public List<PDMenuEntry?> PauseTimes() =>
    [
        new("For 15 Minutes", () => Pause(DateTimeOffset.Now.AddMinutes(15))),
        new("For 1 Hour", () => Pause(DateTimeOffset.Now.AddHours(1))),
        new("Until Resumed", () => Pause(MuteTime.Always)),
    ];

    public List<PDMenuEntry?> MuteTimes(Guid topic) =>
    [
        new("For 1 Hour", () => Mute(topic, DateTimeOffset.Now.AddHours(1))),
        new($"Until Tomorrow, {MuteTime.Tomorrow(DateTimeOffset.Now).LocalDateTime:t}", () => Mute(topic, MuteTime.Tomorrow(DateTimeOffset.Now))),
        new("Until I Turn It Back On", () => Mute(topic, MuteTime.Always)),
    ];

    public void Pause(DateTimeOffset? until) => Try(c => c.PausedUntil = until, repairInvalid: false);

    public void Mute(Guid topic, DateTimeOffset? until) => Try(c =>
    {
        if (c.Topic(topic) is { } t) t.MutedUntil = until;
    }, repairInvalid: false);

    // ---- System ----

    /// <summary>After sleep the old connection is often dead; reconnect now instead of waiting for the 90 s watchdog.</summary>
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (_ending) return;
            if (e.Mode == PowerModes.Suspend) Kit.MakeWay();
            if (e.Mode == PowerModes.Resume)
            {
                Log.Info("resumed from sleep: reconnecting");
                Engine.ReconnectAll();
            }
        });
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var locked = e.Reason == SessionSwitchReason.SessionLock;
            Popups.SetSessionLocked(locked);
            if (locked) Kit.MakeWay();
        });
    }

    /// <summary>Wi-Fi, cable or VPN changes come in bursts on a pool thread: reconnect once, 2 s after the last one.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(_networkSettled.Start);

    public void EndSession()
    {
        if (_disposed || _sessionEnd.IsCancellationRequested) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        _sessionEnd.Cancel();
        _ending = true;
        SaveDrafts();
        try
        {
            // Windows can terminate us when this handler returns.
            StopEngine(limit.Token, sessionEnding: true).GetAwaiter().GetResult();
        }
        finally { DisposeView(); }
    }

    public async void Quit()
    {
        if (_ending) return;
        _ending = true;
        SaveDrafts();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_sessionEnd.Token);
        // Leave the last second of the quit deadline to return unhanded claims to disk.
        work.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var stoppingIntake = Engine.PrepareToStopAsync(work.Token);
            _stopTaking?.Invoke();
            _tray?.Dispose();
            _tray = null;
            Kit.MakeWay();
            await stoppingIntake;
            await FinishWork(work.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn($"could not finish work: {e.GetType().Name}"); }
        finally
        {
            if (!_sessionEnd.IsCancellationRequested)
            {
                try { await StopEngine(limit.Token); }
                finally
                {
                    if (!_sessionEnd.IsCancellationRequested) SaveDrafts();
                    DisposeView();
                    if (!_sessionEnd.IsCancellationRequested) Application.Current.Shutdown();
                }
            }
        }
    }

    private Task StopEngine(CancellationToken deadline, bool sessionEnding = false)
    {
        _savingOnExit = true;
        _quit.Cancel();
        return Engine.DisposeAsync(deadline, sessionEnding);
    }

    public void Dispose()
    {
        if (DisposeView()) Engine.Dispose();
    }

    private bool DisposeView()
    {
        if (_disposed) return false;
        _disposed = _ending = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _networkSettled.Stop();
        _pauseEnds.Stop();
        _undo.Dispose();
        Notices.Dispose();
        Engine.History.StepsChanged -= HistoryPresentationChanged;
        _quit.Cancel();
        _publish?.Close();
        ClearHotKeys();
        Popups.Stop();
        Kit.Dispose();
        _tray?.Dispose();
        Log.Info("NtfyBar stopped");
        return true;
    }
}
