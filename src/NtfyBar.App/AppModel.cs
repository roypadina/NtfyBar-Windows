using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;

namespace NtfyBar.App;

/// <summary>
/// The app: engine messages → clipboard, files, notifications and the panel's list; sending; and the windows. Everything runs on the UI thread:
/// engine events, notification clicks and a second launch's arguments arrive there. Nothing touches the tray or the screen before <see cref="Start"/>.
/// </summary>
internal sealed class AppModel : IDisposable
{
    // Notification button actions. Value: a message id (copy, fetch, link) or a saved file path (open, reveal).
    private const string CopyAction = "copy", FetchAction = "fetch", LinkAction = "link", OpenAction = "open", RevealAction = "reveal", SettingsAction = "settings";
    private const int Kept = 200;

    private readonly ConfigStore _store;
    private readonly FileBurst _burst = new(FileBurst.DefaultWindow);
    private readonly CancellationTokenSource _quit = new();
    private readonly CancellationTokenSource _sessionEnd = new();
    private readonly HashSet<Task> _sends = [], _downloads = [];
    private Action? _stopTaking;
    private bool _ending, _disposed, _started, _configOk, _openingWindow;
    private DateTimeOffset _panelOpened;
    private readonly HashSet<Guid> _warned = [];  // servers whose "can't receive" notification was shown and not yet resolved
    private readonly PDLater _networkSettled, _saveRecent;
    private int _burstNumber;
    private PDTray? _tray;
    private bool _dot;
    private HotKey? _hotKey;
    private PDPanelWindow? _panel;
    private RecentPanel? _panelView;
    private SettingsWindow? _settings;
    private PublishWindow? _publish;
    private PDWindow? _welcome;

    public Engine Engine { get; }
    public KitParts Kit { get; }
    public bool IsEnding => _ending;
    public bool ShowsWindow => _panel is not null || Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible);
    public string? BusyWith => UpdateActivity.BusyWith(_sends.Count, _downloads.Count, _publish?.HasDraft == true);
    public ILog Log { get; }
    public RecentList Recent { get; } = new(Kept);
    /// <summary>Settings being edited: not stored before Save, and still there when the window opens again.</summary>
    public SettingsEdits Edits { get; } = new();
    public string ConfigPath => _store.ConfigPath;
    public string DataFolder => _store.Directory;

    /// <summary>Messages, settings or the connection changed.</summary>
    public event Action? Changed;

    public AppModel(ConfigStore store, ILog log, HttpMessageHandler? handler = null, KitApp? pictureApp = null)
    {
        (_store, Log) = (store, log);
        Engine = new Engine(store, log, handler);
        _networkSettled = new PDLater(TimeSpan.FromSeconds(2), () =>
        {
            Log.Info("network changed: reconnecting");
            Engine.ReconnectAll();
        });
        _saveRecent = new PDLater(TimeSpan.FromMilliseconds(400), () => SaveRecent());
        Recent.Changed += () =>
        {
            if (_started && !_ending) _saveRecent.Start();
            Tell();
        };
        Engine.StatusChanged += OnStatusChanged;
        Engine.MessageReceived += OnMessage;
        Engine.MissedSummaryReady += OnMissedSummary;
        Kit = new(this, handler is not null || pictureApp is not null, pictureApp);
    }

    public async Task Start(StartOptions options, Action stopTaking)
    {
        _stopTaking = stopTaking;
        Log.Info($"NtfyBar {Version} starting");
        _tray = new PDTray(Theme.Tray(false), TogglePanel, TrayMenu);
        if (options.Background) _ = ShowTrayAgain();

        // Load recent messages before the stream or an activation can reach them.
        var config = _store.LoadConfig();
        if (config is not null) Recent.Load(_store.LoadRecent(config));
        _configOk = Engine.Start();
        _started = true;
        if (!_configOk && !options.Quiet)
            Toasts.Show("NtfyBar: config.json is not valid", "Fix it (or delete it) and restart. Nothing was overwritten.");
        TrySystem("Start with Windows", () => Shell.FollowAutostart(Engine.Config.LaunchAtLogin), quiet: options.Quiet);
        ApplyHotKey(quiet: options.Quiet);
        Tell();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;

        await Kit.Begin(options, Kit.WelcomeShown || config?.Topics.Count > 0 || options.UpdatedFrom is not null || options.UpdateFailed is not null);
        if (_ending) return;
        if (options.Action == StartAction.Open)
        {
            if (_configOk && Engine.Config.Topics.Count == 0 && !Kit.WelcomeShown && options.UpdateFailed is null) ShowWelcome();
        }
        else if (options.Action is StartAction.Send or StartAction.InstallUpdate)
            HandleStart(options with { UpdatedFrom = null, UpdateFailed = null });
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
            case StartAction.Send: SendTo(request.Files); break;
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
        var unread = Recent.Unread;
        if (_tray is not null)
        {
            _tray.Tip = unread > 0 ? $"NtfyBar: {StatusLine}, {unread} unread" : $"NtfyBar: {StatusLine}";
            if (_dot != unread > 0) _tray.Icon = Theme.Tray(_dot = unread > 0);
        }
        Changed?.Invoke();
    }

    /// <summary>For pictures: what Windows says about notifications.</summary>
    public Func<bool?> AskWindows { get; init; } = () => Toasts.Allowed;
    public bool? NotificationsAllowed => AskWindows();

    // ---- State in words ----

    public string Label(IncomingMessage m) => (Engine.Config.Topic(m.Topic.Id) ?? m.Topic).DisplayLabel;

    /// <summary>"Connected", "Notifications paused until 14:30": one line for the menu and the icon's tooltip.</summary>
    public string StatusLine
    {
        get
        {
            var status = Engine.OverallStatus?.Describe() ?? (Engine.Config.Topics.Count == 0 ? "no topics yet" : "every topic is off");
            return Engine.Config.IsPaused(DateTimeOffset.Now) ? $"{status}, paused {MuteTime.Words(Engine.Config.PausedUntil!.Value, DateTimeOffset.Now, "until resumed")}" : status;
        }
    }

    private bool Quiet(TopicConfig topic) =>
        Engine.Config.IsPaused(DateTimeOffset.Now) || Engine.Config.Topic(topic.Id) is not { Notify: true } t || t.IsMuted(DateTimeOffset.Now);

    // ---- Settings ----

    /// <summary>Changes and stores the settings; "" or what went wrong.</summary>
    public string Update(Action<AppConfig> change)
    {
        var c = Engine.Config.Clone();
        change(c);
        try
        {
            Engine.UpdateConfig(c);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"settings not saved: {e.GetType().Name}");
            return $"Couldn't save: {e.Message}";
        }
        _warned.Clear();  // new settings: say again if they are still refused
        Tell();
        return "";
    }

    /// <summary>For switches, which have no place for an error of their own.</summary>
    public void Try(Action<AppConfig> change)
    {
        if (Update(change) is { Length: > 0 } problem) Toasts.Show("Settings not saved", problem);
    }

    public bool SetAutostart(bool on) => TrySystem("Start with Windows", () => Shell.SetAutostart(on));
    public bool SetSendTo(bool on) => TrySystem("the Send To menu", () => Shell.SetSendTo(on));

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
            if (!quiet) Toasts.Show($"Couldn't change {what}", e.Message);
            return false;
        }
    }

    /// <summary>Why the shortcut does not work; "" when it does or there is none.</summary>
    public string HotKeyProblem { get; private set; } = "";

    public void ApplyHotKey(bool quiet = false)
    {
        _hotKey?.Dispose();
        _hotKey = null;
        HotKeyProblem = "";
        var spec = Engine.Config.Publish.Hotkey;
        if (string.IsNullOrWhiteSpace(spec)) return;
        _hotKey = HotKey.TryRegister(spec, () =>
        {
            if (_ending) return;
            Kit.Usage.Count("hotkeys");
            SendClipboard();
        }, out var error);
        if (error is null) return;
        HotKeyProblem = error;
        Log.Warn("hotkey not registered");
        if (!quiet) Toasts.Show("The Send Clipboard shortcut does not work", $"{error}. Pick another one in Settings.", [new("Settings", SettingsAction)]);
    }

    /// <summary>While a new shortcut is recorded the old one must not fire.</summary>
    public void SuspendHotKey()
    {
        _hotKey?.Dispose();
        _hotKey = null;
    }

    // ---- Receiving ----

    private void OnStatusChanged(Guid serverId, StreamStatus status)
    {
        Tell();
        if (status.State == StreamState.Connected) _warned.Remove(serverId);
        if (status.IsTerminal && _tray is not null && _warned.Add(serverId))  // once per outage: network retries end here again
            Toasts.Show("NtfyBar can't receive", status.Describe() + ". Check Settings.", [new("Settings", SettingsAction)]);
    }

    private async void OnMessage(IncomingMessage m)
    {
        var item = Recent.Add(m);
        if (_ending) return;
        Log.Info($"message {m.Message.Id}: {m.Kind}, {m.Handling}");
        if (m.Handling != Handling.Live) return;  // own echo: listed as sent; missed: listed + the summary
        var topic = m.Topic;
        switch (m.Kind)
        {
            case ClipKind.Text:
                if (topic.CopyToClipboard) CopyText(item.Text!);
                ShowText(item, item.Text!);
                break;
            case ClipKind.TextAttachment:
                if (!topic.CopyToClipboard) ShowText(item, m.Message.Message ?? "Long text");
                else if (await FetchTextAsync(item, Quiet(topic)) is { } text)
                {
                    if (!_ending) CopyText(text);
                    ShowText(item, text);
                }
                break;
            case ClipKind.Image or ClipKind.File:
                await OnAttachmentAsync(item);
                break;
            case ClipKind.ExpiredAttachment:
                if (!Quiet(topic)) Deliver(Sender(m), $"{AttachmentName(item)}: attachment expired on the server");
                break;
        }
    }

    private void ShowText(RecentItem item, string text)
    {
        if (Quiet(item.Message.Topic)) return;
        List<ToastButtonSpec> buttons = [];
        if (item.Link is not null) buttons.Add(new("Open", LinkAction, item.Id));
        if (text.Length > 0) buttons.Add(new("Copy", CopyAction, item.Id));
        Deliver(Sender(item.Message), Publisher.Preview(text), buttons);
    }

    /// <summary>Download (topic "download files"), then the clipboard (topic "copy files"): pictures as a picture, other files as a file.</summary>
    private async Task OnAttachmentAsync(RecentItem item)
    {
        var m = item.Message;
        var quiet = Quiet(m.Topic);
        if (!m.Topic.DownloadAttachments)
        {
            if (!quiet) Toasts.Show(Sender(m), AttachmentName(item), [new("Open", FetchAction, item.Id)]);
            return;
        }
        if (await FetchFileAsync(item, quiet) is not { } path) return;
        if (_ending) return;
        var copied = m.Topic.CopyAttachment && CopyFile(path, m.Kind == ClipKind.Image);
        // Several files within seconds: one notification that counts up (same tag = replaces the previous one).
        var count = _burst.Add(DateTimeOffset.Now);
        if (count == 1) _burstNumber++;
        if (quiet) return;
        var tag = $"files-{_burstNumber}";
        if (count == 1)
            Deliver(Sender(m), $"{Path.GetFileName(path)} {(copied ? "saved and copied" : "saved")}",
                [new("Open", OpenAction, path), new("Open folder", RevealAction, path)], tag);
        else
            Deliver($"{count} files saved", copied ? "The last one is on the clipboard." : null, [new("Open folder", RevealAction, path)], tag);
    }

    private void Deliver(string title, string? body, IEnumerable<ToastButtonSpec>? buttons = null, string? tag = null)
    {
        if (!_ending && Toasts.Show(title, body, buttons, tag) && NotificationsAllowed != false)
            Kit.Delivered();
    }

    private void OnMissedSummary(MissedSummary s)
    {
        if (_ending || Quiet(s.Topic)) return;
        Toasts.Show($"{s.Count} {(s.Count == 1 ? "message" : "messages")} from “{s.Topic.DisplayLabel}” while away", "Nothing was copied. Click the bell to see them.", silent: true);
    }

    private Task<string?> FetchTextAsync(RecentItem item, bool quiet = false) => item.Text is { } known
        ? Task.FromResult<string?>(known) : Track(_downloads, FetchText(item, quiet));

    private async Task<string?> FetchText(RecentItem item, bool quiet)
    {
        if (_ending) return null;
        var r = await Engine.DownloadTextAsync(item.Message, _quit.Token);
        Log.Info($"text attachment {item.Id}: {r.Status}");
        if (r.Status == DownloadStatus.Saved)
        {
            item.Text = r.Text ?? "";
            Recent.Touch();
            return item.Text;
        }
        if (!quiet) Say($"Long text not copied: {r.Describe()}", false);
        return null;
    }

    private Task<string?> FetchFileAsync(RecentItem item, bool quiet = false) => item.Path is { } known && File.Exists(known)
        ? Task.FromResult<string?>(known) : Track(_downloads, FetchFile(item, quiet));

    private async Task<string?> FetchFile(RecentItem item, bool quiet)
    {
        if (_ending) return null;
        var r = await Engine.DownloadAsync(item.Message, _quit.Token);
        Log.Info($"attachment {item.Id}: {r.Status}");
        if (r is { Status: DownloadStatus.Saved, Path: { } path })
        {
            Shell.MarkFromInternet(path);
            item.Path = path;
            Recent.Touch();
            return path;
        }
        if (!quiet) Say($"{AttachmentName(item)}: {r.Describe()}", false);
        return null;
    }

    private bool CopyText(string text)
    {
        if (text.Length == 0) return false;
        if (ClipboardIO.SetText(text))
        {
            Log.Info($"copied text ({text.Length} chars)");
            return true;
        }
        Log.Warn("clipboard busy: text not copied");
        Say("Couldn't copy: another app is holding the clipboard. Try again.", false);
        return false;
    }

    private bool CopyFile(string path, bool picture)
    {
        // A picture GDI+ can't decode (WebP, HEIC …) still goes on the clipboard, as a file.
        var ok = (picture && ClipboardIO.SetImageFile(path)) || ClipboardIO.SetFiles(path);
        if (!ok) Log.Warn("clipboard busy: file not copied");
        return ok;
    }

    private static string Sender(IncomingMessage m)
    {
        var title = m.Message.Title is { Length: > 0 } t ? t : m.Topic.DisplayLabel;
        return new RecentItem(m).Emoji is { Length: > 0 } emoji ? $"{emoji} {title}" : title;
    }

    public static string AttachmentName(RecentItem item) => item.Message.Message.Attachment?.Name ?? "Attachment";

    // ---- What one can do with a message ----

    /// <summary>Its text, or its file (downloaded first when needed). True when it is on the clipboard.</summary>
    public async Task<bool> CopyAsync(RecentItem item)
    {
        bool copied;
        if (item.Message.Kind is ClipKind.Text or ClipKind.TextAttachment)
            copied = await FetchTextAsync(item) is { } text && !_ending && CopyText(text.Length > 0 ? text : item.Message.Message.Title ?? "");
        else copied = await FetchFileAsync(item) is { } path && !_ending && CopyFile(path, item.Message.Kind == ClipKind.Image);
        if (copied) Kit.Handled(item.Message);
        return copied;
    }

    /// <summary>Its page, or its file.</summary>
    public async void Open(RecentItem item)
    {
        Recent.SetRead([item], true);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File)
        {
            if (await FetchFileAsync(item) is { } path && !_ending && OpenFile(path)) Kit.Handled(item.Message);
        }
        else if (item.Link is { } link)
        {
            if (Shell.Browse(link)) Kit.Handled(item.Message);
            else Say("Windows has no browser to open the link.", false);
        }
    }

    public async void Reveal(RecentItem item)
    {
        if (await FetchFileAsync(item) is { } path && !_ending)
        {
            Shell.Reveal(path);
            Kit.Handled(item.Message);
        }
    }

    private static bool OpenFile(string path)
    {
        if (Shell.Open(path)) return true;
        Toasts.Show("Couldn't open the file", "Windows has no app for this file type.", [new("Open folder", RevealAction, path)]);
        return false;
    }

    private async void OnToastActivated(ToastArguments args)
    {
        args.TryGetValue(Toasts.ActionKey, out var action);
        args.TryGetValue(Toasts.ValueKey, out var value);
        Log.Info($"notification clicked: {action ?? "(body)"}");
        switch (action)
        {
            case CopyAction or FetchAction or LinkAction:
                if (Recent.Find(value) is not { } item) Toasts.Show("That message is gone", "It was deleted, or many newer ones came since.");
                else if (action == CopyAction)
                {
                    if (await CopyAsync(item)) Recent.SetRead([item], true);
                }
                else Open(item);
                break;
            case OpenAction or RevealAction when File.Exists(value):
                if (Recent.Items.FirstOrDefault(item => item.Path == value) is { } saved)
                {
                    if (action == OpenAction) Open(saved); else Reveal(saved);
                }
                else if (action == OpenAction) OpenFile(value);
                else Shell.Reveal(value);
                break;
            case OpenAction or RevealAction:
                Shell.OpenFolder(Engine.Config.DownloadDir);  // the file was moved or deleted
                break;
            case SettingsAction:
                ShowSettings();
                break;
            default:
                ShowPanel();
                break;
        }
    }

    // ---- Sending ----

    public TopicConfig? LastTopic =>
        Engine.Config.Publish.LastTopicId is { } id && Engine.Config.Topic(id) is { Enabled: true } t ? t : Engine.Config.Topics.Where(t => t.Enabled).ToList() is [var only] ? only : null;

    /// <summary>Panel, menu and hotkey: the clipboard to the last topic; none yet → Publish.</summary>
    public async void SendClipboard()
    {
        if (_ending) return;
        Log.Info("send clipboard");
        if (LastTopic is not { } topic)
        {
            ShowPublish([]);
            return;
        }
        var clip = ClipboardIO.Read();
        if (clip is null) Say("Couldn't send: another app is holding the clipboard. Try again.", false);
        else if (clip.Payload == ClipboardPayload.Empty) Say("Couldn't send: the clipboard is empty", false);
        else if (clip.Files.Any(Directory.Exists)) Say("Couldn't send: folders can't be sent. Zip it first.", false);
        else await SendAsync(topic.Id, clip.Text, clip.Png, clip.Files);
    }

    /// <summary><c>--send &lt;files&gt;</c> (Explorer Send To) publishes to the last topic; none yet → Publish with the files filled in.</summary>
    private async void SendTo(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        Log.Info($"Send To with {files.Count} file(s)");
        if (LastTopic is not { } topic) ShowPublish(files);
        else if (files.Any(Directory.Exists)) Say("Couldn't send: folders can't be sent. Zip it first.", false);
        else await SendAsync(topic.Id, null, null, files);
    }

    private async Task SendAsync(Guid topic, string? text, byte[]? png, IReadOnlyList<string> files)
    {
        if (files.Count > 0 || png is not null) Say("Sending…", null);
        var r = await PublishAsync(topic, text, png, files);
        Log.Info($"send {(r.Ok ? "ok" : "failed")}");
        Say(r.Text, r.Ok);
    }

    public Task<SendOutcome> PublishAsync(Guid topic, string? text, byte[]? png, IReadOnlyList<string> files,
        string? title = null, IReadOnlyList<string>? tags = null, int priority = 3)
    {
        return Track(_sends, Send());

        async Task<SendOutcome> Send()
        {
            if (_ending) return new(false, "NtfyBar is closing.");
            var result = await Engine.SendAsync(topic, text, png, files.ToArray(), title, tags, priority, _quit.Token);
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
        while (_sends.Count + _downloads.Count > 0)
        {
            await Task.WhenAll(_sends.Concat(_downloads).ToArray()).WaitAsync(stop);
            _sends.RemoveWhere(task => task.IsCompleted);
            _downloads.RemoveWhere(task => task.IsCompleted);
        }
        stop.ThrowIfCancellationRequested();
        if (_configOk) SaveRecent(strict: true);
        // Engine saves the cursor on receipt and flushes it once more when the app ends.
    }

    /// <summary>In the panel while it is open, else as a notification. <paramref name="ok"/> null: still going on, only for the panel.</summary>
    private void Say(string text, bool? ok)
    {
        if (_ending) return;
        if (_panelView is not null) _panelView.Say(text, ok);
        else if (ok is { } done) Toasts.Show(text, silent: done);
    }

    // ---- Windows ----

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

    public void ShowPublish(IReadOnlyList<string> files) => LeavePanel(() =>
    {
        if (_publish is null)
        {
            _publish = new PublishWindow(this);
            _publish.Closed += (_, _) => _publish = null;
        }
        _publish.AddFiles(files);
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
        yield return new(char.ToUpper(StatusLine[0]) + StatusLine[1..], Enabled: false);
        if (Engine.OverallStatus is { IsTerminal: true }) yield return new("Check Settings…", () => ShowSettings("Servers"), Glyph: PDGlyph.Warning);
        yield return null;
        if (_panel is null) yield return new("Recent Messages", ShowPanel, Glyph: PDGlyph.Bell);
        yield return new(LastTopic is { } topic ? $"Send Clipboard to “{topic.DisplayLabel}”" : "Send Clipboard…", SendClipboard, Engine.Config.Publish.Hotkey, PDGlyph.Clipboard, Enabled: Engine.Config.Topics.Any(t => t.Enabled));
        yield return new("Publish…", () => ShowPublish([]), Glyph: PDGlyph.Send, Enabled: Engine.Config.Topics.Any(t => t.Enabled));
        yield return new("Mark All Read", () => Recent.SetRead(Recent.Items.Where(i => !i.Read), true), Glyph: PDGlyph.Check, Enabled: Recent.Unread > 0);
        yield return Engine.Config.IsPaused(DateTimeOffset.Now)
            ? new("Resume Notifications", () => Pause(null), Glyph: PDGlyph.Bell)
            : new("Pause Notifications", Glyph: PDGlyph.BellOff, Items: PauseTimes());
        yield return null;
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

    public void Pause(DateTimeOffset? until) => Try(c => c.PausedUntil = until);

    public void Mute(Guid topic, DateTimeOffset? until) => Try(c =>
    {
        if (c.Topic(topic) is { } t) t.MutedUntil = until;
    });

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
        if (e.Reason == SessionSwitchReason.SessionLock)
            Application.Current?.Dispatcher.BeginInvoke(Kit.MakeWay);
    }

    /// <summary>Wi-Fi, cable or VPN changes come in bursts on a pool thread: reconnect once, 2 s after the last one.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(_networkSettled.Start);

    private void SaveRecent(bool strict = false)
    {
        if (_started && !_configOk) return;
        try
        {
            _store.SaveRecent(Recent.Items);
        }
        catch (Exception e) when (!strict && e is (IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException))
        {
            Log.Warn($"recent.dat not saved: {e.GetType().Name}");
        }
    }

    public void EndSession()
    {
        _sessionEnd.Cancel();
        Quit();
    }

    public async void Quit()
    {
        if (_ending) return;
        _ending = true;
        _stopTaking?.Invoke();
        _tray?.Dispose();
        _tray = null;
        Kit.MakeWay();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_sessionEnd.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await FinishWork(limit.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn($"could not finish work: {e.GetType().Name}"); }
        finally
        {
            Dispose();
            if (!_sessionEnd.IsCancellationRequested) Application.Current.Shutdown();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = _ending = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _networkSettled.Stop();
        _saveRecent.Stop();
        if (_started || Recent.Items.Count > 0) SaveRecent();
        _quit.Cancel();
        _hotKey?.Dispose();
        Engine.Dispose();
        Kit.Dispose();
        _tray?.Dispose();
        Log.Info("NtfyBar stopped");
    }
}
