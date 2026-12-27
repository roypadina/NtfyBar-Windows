using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;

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
    public ILog Log { get; }
    public RecentList Recent { get; } = new(Kept);
    /// <summary>Settings being edited: not stored before Save, and still there when the window opens again.</summary>
    public SettingsEdits Edits { get; } = new();
    public string ConfigPath => _store.ConfigPath;
    public string DataFolder => _store.Directory;

    /// <summary>Messages, settings or the connection changed.</summary>
    public event Action? Changed;

    public AppModel(ConfigStore store, ILog log, HttpMessageHandler? handler = null)
    {
        (_store, Log) = (store, log);
        Engine = new Engine(store, log, handler);
        _networkSettled = new PDLater(TimeSpan.FromSeconds(2), () =>
        {
            Log.Info("network changed: reconnecting");
            Engine.ReconnectAll();
        });
        _saveRecent = new PDLater(TimeSpan.FromMilliseconds(400), SaveRecent);
        Recent.Changed += () =>
        {
            _saveRecent.Start();
            Tell();
        };
        Engine.StatusChanged += OnStatusChanged;
        Engine.MessageReceived += OnMessage;
        Engine.MissedSummaryReady += OnMissedSummary;
    }

    public void Start(string[] args)
    {
        Log.Info($"NtfyBar {Version} starting");
        var firstRun = !File.Exists(_store.ConfigPath);
        _tray = new PDTray(Theme.Tray(false), TogglePanel, TrayMenu);

        var toastLaunch = false;
        try
        {
            Toasts.Init(OnToastActivated, Log);
            toastLaunch = ToastNotificationManagerCompat.WasCurrentProcessToastActivated();
            if (toastLaunch) Log.Info("started by a notification click");
        }
        catch (Exception e)
        {
            Log.Warn($"notifications unavailable: {e.GetType().Name}");  // the rest works; Toasts.Show swallows its own failures
        }

        // The stored messages before the first new one; Start reads the config again, together with the stream's bookmark.
        if (_store.LoadConfig() is { } config) Recent.Load(_store.LoadRecent(config));
        var configOk = Engine.Start();
        if (!configOk) Toasts.Show("NtfyBar: config.json is not valid", "Fix it (or delete it) and restart. Nothing was overwritten.");
        if (Engine.Config.LaunchAtLogin) SetAutostart(true);  // re-points the entry if the exe moved
        ApplyHotKey();
        Tell();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;

        _ = SingleInstance.ListenAsync(OnSecondLaunch, Log, _quit.Token);
        SendTo(args);
        // Not when a notification click started us or config.json needs fixing by hand.
        if (configOk && !toastLaunch && Engine.Config.Topics.Count == 0) ShowWelcome(firstRun);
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

    private bool TrySystem(string what, Action action)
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
            Toasts.Show($"Couldn't change {what}", e.Message);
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
        _hotKey = HotKey.TryRegister(spec, SendClipboard, out var error);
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
                    CopyText(text);
                    ShowText(item, text);
                }
                break;
            case ClipKind.Image or ClipKind.File:
                await OnAttachmentAsync(item);
                break;
            case ClipKind.ExpiredAttachment:
                if (!Quiet(topic)) Toasts.Show(Sender(m), $"{AttachmentName(item)}: attachment expired on the server");
                break;
        }
    }

    private void ShowText(RecentItem item, string text)
    {
        if (Quiet(item.Message.Topic)) return;
        List<ToastButtonSpec> buttons = [];
        if (item.Link is not null) buttons.Add(new("Open", LinkAction, item.Id));
        if (text.Length > 0) buttons.Add(new("Copy", CopyAction, item.Id));
        Toasts.Show(Sender(item.Message), Publisher.Preview(text), buttons);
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
        var copied = m.Topic.CopyAttachment && CopyFile(path, m.Kind == ClipKind.Image);
        // Several files within seconds: one notification that counts up (same tag = replaces the previous one).
        var count = _burst.Add(DateTimeOffset.Now);
        if (count == 1) _burstNumber++;
        if (quiet) return;
        var tag = $"files-{_burstNumber}";
        if (count == 1)
            Toasts.Show(Sender(m), $"{Path.GetFileName(path)} {(copied ? "saved and copied" : "saved")}",
                [new("Open", OpenAction, path), new("Open folder", RevealAction, path)], tag);
        else
            Toasts.Show($"{count} files saved", copied ? "The last one is on the clipboard." : null, [new("Open folder", RevealAction, path)], tag);
    }

    private void OnMissedSummary(MissedSummary s)
    {
        if (Quiet(s.Topic)) return;
        Toasts.Show($"{s.Count} {(s.Count == 1 ? "message" : "messages")} from “{s.Topic.DisplayLabel}” while away", "Nothing was copied. Click the bell to see them.", silent: true);
    }

    private async Task<string?> FetchTextAsync(RecentItem item, bool quiet = false)
    {
        if (item.Text is { } known) return known;
        var r = await Engine.DownloadTextAsync(item.Message);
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

    private async Task<string?> FetchFileAsync(RecentItem item, bool quiet = false)
    {
        if (item.Path is { } known && File.Exists(known)) return known;
        var r = await Engine.DownloadAsync(item.Message);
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
        if (item.Message.Kind is ClipKind.Text or ClipKind.TextAttachment)
            return await FetchTextAsync(item) is { } text && CopyText(text.Length > 0 ? text : item.Message.Message.Title ?? "");
        return await FetchFileAsync(item) is { } path && CopyFile(path, item.Message.Kind == ClipKind.Image);
    }

    /// <summary>Its page, or its file.</summary>
    public async void Open(RecentItem item)
    {
        Recent.SetRead([item], true);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File)
        {
            if (await FetchFileAsync(item) is { } path) OpenFile(path);
        }
        else if (item.Link is { } link && !Shell.Browse(link)) Say("Windows has no browser to open the link.", false);
    }

    public async void Reveal(RecentItem item)
    {
        if (await FetchFileAsync(item) is { } path) Shell.Reveal(path);
    }

    private void OpenFile(string path)
    {
        if (!Shell.Open(path)) Toasts.Show("Couldn't open the file", "Windows has no app for this file type.", [new("Open folder", RevealAction, path)]);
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
            case OpenAction when File.Exists(value):
                OpenFile(value);
                break;
            case RevealAction when File.Exists(value):
                Shell.Reveal(value);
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
    private async void SendTo(string[] args)
    {
        if (CommandLine.SendFiles(args) is not { Count: > 0 } files) return;
        Log.Info($"Send To with {files.Count} file(s)");
        if (LastTopic is not { } topic) ShowPublish(files);
        else if (files.Any(Directory.Exists)) Say("Couldn't send: folders can't be sent. Zip it first.", false);
        else await SendAsync(topic.Id, null, null, files);
    }

    private async Task SendAsync(Guid topic, string? text, byte[]? png, IReadOnlyList<string> files)
    {
        if (files.Count > 0 || png is not null) Say("Sending…", null);
        var r = await Engine.SendAsync(topic, text, png, files);
        Log.Info($"send {(r.Ok ? "ok" : "failed")}");
        Say(r.Text, r.Ok);
    }

    /// <summary>A second launch without files: the user looks for the app.</summary>
    private void OnSecondLaunch(string[] args)
    {
        if (CommandLine.SendFiles(args) is { Count: > 0 }) SendTo(args);
        else if (args.Length == 0) { if (Engine.Config.Topics.Count == 0) ShowWelcome(true); else ShowPanel(); }
    }

    /// <summary>In the panel while it is open, else as a notification. <paramref name="ok"/> null: still going on, only for the panel.</summary>
    private void Say(string text, bool? ok)
    {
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
        if (_panel is not null) { _panel.Activate(); return; }
        var view = new RecentPanel(this);
        _panel = new PDPanelWindow(RecentPanel.Width0, RecentPanel.Height0) { Content = view };
        _panelView = view;
        _panel.PreviewKeyDown += (_, e) => view.OnKey(e);
        _panel.Closed += (_, _) =>
        {
            view.Closed();
            (_panel, _panelView) = (null, null);
            if (_tray is not null) _tray.PanelClosed = DateTime.UtcNow;
        };
        _panel.ShowAtTray();
        view.Focus();
    }

    /// <summary>The way out of the panel to another window.</summary>
    private void ClosePanel() => _panel?.Close();

    public void ShowSettings(string page = "", string group = "")
    {
        ClosePanel();
        if (_settings is null)
        {
            _settings = new SettingsWindow(this, page);
            _settings.Closed += (_, _) => _settings = null;
        }
        else if (page.Length > 0) _settings.Go(page);
        _settings.Bring();
        if (group.Length > 0) _settings.Go(page, group);
    }

    public void ShowPublish(IReadOnlyList<string> files)
    {
        ClosePanel();
        if (_publish is null)
        {
            _publish = new PublishWindow(this);
            _publish.Closed += (_, _) => _publish = null;
        }
        _publish.AddFiles(files);
        _publish.Bring();
    }

    public void ShowWelcome(bool firstRun = false)
    {
        ClosePanel();
        if (_welcome is null)
        {
            _welcome = Welcome.Window(this);
            _welcome.Closed += (_, _) => _welcome = null;
        }
        _welcome.Bring();
        if (firstRun) Log.Info("first run");
    }

    /// <summary>The icon's menu, also the panel's "…". Built per click, so it shows how things are.</summary>
    public IEnumerable<PDMenuEntry?> TrayMenu()
    {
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
        yield return new("Settings…", () => ShowSettings(), Glyph: PDGlyph.Gear);
        yield return null;
        yield return new("Quit NtfyBar", Application.Current.Shutdown, Glyph: PDGlyph.Power);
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
        if (e.Mode != PowerModes.Resume) return;
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            Log.Info("resumed from sleep: reconnecting");
            Engine.ReconnectAll();
        });
    }

    /// <summary>Wi-Fi, cable or VPN changes come in bursts on a pool thread: reconnect once, 2 s after the last one.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(_networkSettled.Start);

    private void SaveRecent()
    {
        try
        {
            _store.SaveRecent(Recent.Items);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log.Warn($"recent.dat not saved: {e.GetType().Name}");
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _networkSettled.Stop();
        _saveRecent.Stop();
        SaveRecent();
        _quit.Cancel();
        _hotKey?.Dispose();
        Engine.Dispose();
        _tray?.Dispose();
        Log.Info("NtfyBar stopped");
    }
}
