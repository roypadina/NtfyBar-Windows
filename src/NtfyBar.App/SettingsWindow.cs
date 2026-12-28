using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>A topic being edited: nothing is stored before Save.</summary>
internal sealed class TopicEdit(TopicConfig draft, bool isNew = false)
{
    public TopicConfig Draft { get; } = draft;
    public bool IsNew { get; } = isNew;
    public bool Dirty { get; set; } = isNew;
}

/// <summary>A server being edited. Saved secrets are never shown: an empty box keeps the saved one.</summary>
internal sealed class ServerEdit
{
    public Guid Id { get; }
    public bool IsNew { get; }
    public bool Dirty { get; set; }
    public string Url { get; set; }
    public string Type { get; set; }
    public string User { get; set; }
    public string Pass { get; set; } = "";
    public string Token { get; set; } = "";
    private readonly ServerAuth _saved;

    public ServerEdit(ServerConfig server, bool isNew = false)
    {
        (Id, IsNew, Dirty, Url, Type, User, _saved) = (server.Id, isNew, isNew, server.Url, server.Auth.Type, server.Auth.User ?? "", server.Auth);
    }

    public bool HasPass => _saved is { Type: AuthTypes.Basic, Pass.Length: > 0 };
    public bool HasToken => _saved is { Type: AuthTypes.Token, Token.Length: > 0 };

    /// <summary>The server as it would be saved, or what is missing.</summary>
    public (ServerConfig? Server, string Problem) Build()
    {
        if (ServerConfig.ValidatedUri(Url) is null) return (null, "That is not a server address. Example: https://ntfy.example");
        ServerAuth auth;
        switch (Type)
        {
            case AuthTypes.Basic:
                var pass = Pass.Length > 0 ? Pass : HasPass ? _saved.Pass! : "";
                if (User.Trim().Length == 0 || pass.Length == 0) return (null, "Enter the username and the password.");
                auth = ServerAuth.WithBasic(User.Trim(), pass);
                break;
            case AuthTypes.Token:
                var token = Token.Trim().Length > 0 ? Token.Trim() : HasToken ? _saved.Token! : "";
                if (token.Length == 0) return (null, "Enter the access token.");
                auth = ServerAuth.WithToken(token);
                break;
            default:
                auth = new ServerAuth();
                break;
        }
        return (new ServerConfig { Id = Id, Url = Url.Trim(), Auth = auth }, "");
    }
}

internal sealed class SettingsEdits
{
    public Dictionary<Guid, TopicEdit> Topics { get; } = [];
    public Dictionary<Guid, ServerEdit> Servers { get; } = [];
    public Guid? Topic { get; set; }
    public Guid? Server { get; set; }
    public string Page { get; set; } = "General";
}

/// <summary>Settings: the Mac app's pages, as far as this app has what is on them. Switches apply at once; a topic and a server have a Save.</summary>
internal sealed class SettingsWindow : PDWindow
{
    private readonly AppModel _model;
    private readonly PDSettings _pages;
    private bool? _allowed;

    public SettingsWindow(AppModel model, string page = "") : base("NtfyBar Settings", new Border(), 940, 700)
    {
        _model = model;
        Content = _pages = Pages(page);
        // Windows' own settings may have changed meanwhile. Only then: a page built anew under the pointer eats the click.
        Activated += (_, _) =>
        {
            if (_pages.Open == "General" && _allowed != _model.NotificationsAllowed) _pages.Refresh();
        };
    }

    public void Go(string page, string group = "") => _pages.Go(page, group);

    internal PDSettings Pages(string page) => new(
    [
        new("General", PDGlyph.Gear, General),
        new("Topics", PDGlyph.Bell, Topics),
        new("Servers", PDGlyph.Globe, Servers),
        new("About", PDGlyph.Info, About),
    ], page.Length > 0 ? page : _model.Edits.Page, p => _model.Edits.Page = p);

    private Engine Engine => _model.Engine;

    // ---- General ----

    private UIElement General()
    {
        var c = Engine.Config;
        PDToggle? start = null, sendTo = null;
        start = new PDToggle("Start with Windows", c.LaunchAtLogin, on =>
        {
            if (_model.SetAutostart(on)) _model.Try(x => x.LaunchAtLogin = on); else start!.On = !on;
        }, "Runs by the clock, so messages reach this PC without opening the app.");
        sendTo = new PDToggle("Show in File Explorer's Send to menu", Shell.SendToExists, on => { if (!_model.SetSendTo(on)) sendTo!.On = !on; }, "Right-click a file, Show more options, Send to, NtfyBar.");

        var allowed = _allowed = _model.NotificationsAllowed;
        var now = DateTimeOffset.Now;
        PDButton? pause = null;
        pause = c.IsPaused(now) ? new PDButton("Resume", () => { _model.Pause(null); _pages.Refresh(); }, "Show notifications again", small: true)
            : new PDButton("Pause", () => PDMenu.Below(pause!, _model.PauseTimes().Select(e => e! with { Run = () => { e.Run!(); _pages.Refresh(); } }), right: true), "No notifications for a while", small: true, menu: true);

        PDField? tag = null;
        tag = new PDField("Device tag", c.Publish.DeviceTag, s =>
        {
            s = s.Trim();
            var ok = s.Length > 0 && !s.Contains(',') && !s.Contains(' ');
            tag!.Problem = ok ? "" : "One word, no commas. Not saved yet.";
            if (ok) _model.Try(x => x.Publish.DeviceTag = s);
        }, "ntfybar-win", "One word that marks what comes from this PC. Every device needs its own.", 200, mono: true);

        var folder = Text(c.DownloadDir, PDFont.Meta, PDColor.SecondaryInk).Tip(c.DownloadDir);
        folder.MaxWidth = 250;
        return new PDPane(
            new PDGroup("Guide", new PDBlock(KitButtons(_model.Kit.GuideEntries()))),
            UpdateSettings.Group(_model.Kit.Updater),
            new PDGroup("Windows", start, sendTo),
            new PDGroup("Notifications",
                new PDLine("Windows notifications", allowed == false ? "Off in Windows: NtfyBar still copies and saves, but shows nothing." : "Windows decides whether NtfyBar may show any.", H(8,
                    allowed switch { true => new PDPill("Allowed", PDGlyph.Check, PDRole.Ready), false => new PDPill("Off", PDGlyph.Warning, PDRole.Turn), _ => null },
                    new PDButton("Open Windows Settings…", () => Shell.Open("ms-settings:notifications"), "Allow or stop NtfyBar's notifications there", small: true))),
                new PDLine("Pause notifications", c.IsPaused(now) ? "Paused " + MuteTime.Words(c.PausedUntil!.Value, now, "until you resume them") + "." : "Hides them for a while. Messages still come in, and are still copied and saved.", pause)),
            new PDGroup("Sending",
                ClipboardShortcut(),
                new PDField("Sender name", c.Publish.Title, s => _model.Try(x => x.Publish.Title = s.Trim()), "none", "The title over what this PC sends.", 200),
                tag),
            new PDGroup("Received files",
                new PDLine("Save them to", "", H(8, folder,
                    new PDButton("Change…", PickFolder, "Choose where received files and pictures go", small: true),
                    new PDButton("Open", () => Shell.OpenFolder(Engine.Config.DownloadDir), "Open the folder", small: true)))),
            UsageSettings.Group(_model.Kit.Usage, UsageFacts.Never),
            new PDGroup("Advanced", new PDBlock(new PDFlow(8,
                new PDButton("Edit Config File…", () => Shell.Open(_model.ConfigPath), "Open config.json. NtfyBar reads it when it starts.", small: true),
                new PDButton("Show Data Folder", () => Shell.OpenFolder(_model.DataFolder), "Settings and messages, for your Windows account only", small: true),
                new PDButton("Show Log", () => Shell.OpenFolder(FileLog.DefaultDirectory), "It has no message text, names or passwords in it", small: true)))));
    }

    internal PDShortcut ClipboardShortcut()
    {
        var c = Engine.Config;
        PDShortcut? shortcut = null;
        shortcut = new PDShortcut("Send Clipboard shortcut", c.Publish.Hotkey, keys =>
        {
            _model.Try(x => x.Publish.Hotkey = keys);
            _model.ApplyHotKey(quiet: true);
            shortcut!.Problem = _model.HotKeyProblem;
        }, recording =>
        {
            if (recording) _model.SuspendHotKey(); else { _model.ApplyHotKey(quiet: true); shortcut!.Problem = _model.HotKeyProblem; }
        }, $"Sends what you copied last, from any app, to {(_model.LastTopic is { } last ? $"“{last.DisplayLabel}”, where you sent last" : "the topic you last sent to")}.") { Problem = _model.HotKeyProblem };

        return shortcut;
    }

    private void PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Folder for received files" };
        if (Directory.Exists(Engine.Config.DownloadDir)) dialog.InitialDirectory = Engine.Config.DownloadDir;
        if (dialog.ShowDialog(this) != true) return;
        _model.Try(c => c.DownloadDir = dialog.FolderName);
        _pages.Refresh();
    }

    // ---- Topics ----

    private UIElement Topics()
    {
        var edits = _model.Edits;
        var pending = edits.Topics.Values.FirstOrDefault(e => e.IsNew);
        if (edits.Topic is not { } chosen || (Engine.Config.Topic(chosen) is null && pending?.Draft.Id != chosen)) edits.Topic = pending?.Draft.Id ?? Engine.Config.Topics.FirstOrDefault()?.Id;

        var list = new PDList("Topics", id => { edits.Topic = Guid.Parse(id); _pages.Refresh(fromTop: true); }, "Add a topic", AddTopic, "Remove this topic", id => RemoveTopic(Guid.Parse(id)));
        void FillList() => list.Set(Engine.Config.Topics.Select(t => new PDListItem($"{t.Id}", t.DisplayLabel, Plan(t), t.Enabled && !t.IsMuted(DateTimeOffset.Now) ? PDGlyph.Bell : PDGlyph.BellOff, !t.Enabled))
            .Concat(pending is null ? [] : [new PDListItem($"{pending.Draft.Id}", pending.Draft.Label.Length > 0 ? pending.Draft.Label : "New topic", "Not saved yet", PDGlyph.Bell)]), $"{edits.Topic}");
        FillList();
        return edits.Topic is { } id ? Beside(list, TopicEditor(id, FillList))
            : new PDEmpty("No topics yet", "A topic is a channel your devices share. Use the same name here and in the ntfy app on your phone.", PDGlyph.Bell, PDRole.News, new PDButton("Add a Topic", AddTopic, "Start listening to a topic", PDButtonKind.Filled));
    }

    private static UIElement Beside(PDList list, UIElement editor)
    {
        (list.Width, list.Margin) = (204, new Thickness(24, 4, 0, 24));
        return PD.Fill(editor, left: list);
    }

    /// <summary>What a topic does, in a few words; never its name, which is a secret.</summary>
    private static string Plan(TopicConfig t)
    {
        if (!t.Enabled) return "Off, nothing is received";
        var now = DateTimeOffset.Now;
        List<string> all = [t.IsMuted(now) ? "Muted" : t.Notify ? "Notifications" : "Silent"];
        if (t.CopyToClipboard) all.Add("copy text");
        if (t.DownloadAttachments) all.Add("save files");
        return string.Join(" · ", all);
    }

    private void AddTopic()
    {
        var edits = _model.Edits;
        if (edits.Topics.Values.FirstOrDefault(e => e.IsNew) is { } open) { edits.Topic = open.Draft.Id; _pages.Refresh(); return; }
        if (Engine.Config.Servers.Count == 0) { _pages.Go("Servers"); return; }
        var draft = new TopicConfig { ServerId = Engine.Config.Servers[0].Id };
        edits.Topics[draft.Id] = new TopicEdit(draft, isNew: true);
        edits.Topic = draft.Id;
        _pages.Refresh();
    }

    private void RemoveTopic(Guid id)
    {
        var edits = _model.Edits;
        if (Engine.Config.Topic(id) is { } topic)
        {
            if (!Ask(this, $"Remove “{topic.DisplayLabel}”?", "NtfyBar stops listening to it and deletes its messages from this PC.", "Remove", danger: true)) return;
            _model.Try(c => c.Topics.RemoveAll(t => t.Id == id));
            _model.Recent.RemoveTopic(id);
        }
        edits.Topics.Remove(id);
        edits.Topic = null;
        _pages.Refresh();
    }

    internal UIElement TopicEditor(Guid id, Action fillList)
    {
        var edits = _model.Edits;
        if (!edits.Topics.TryGetValue(id, out var edit)) edits.Topics[id] = edit = new TopicEdit(Engine.Config.Clone().Topic(id)!);
        var d = edit.Draft;
        PDButton test = null!;
        PDField name = null!;
        PDSaveBar bar = null!;
        bar = new PDSaveBar(
            edit.IsNew ? new PDButton("Cancel", () => { edits.Topics.Remove(id); edits.Topic = null; _pages.Refresh(); }, "Drop this new topic (Esc)") { IsCancel = true } : null,
            edit.IsNew ? null : new PDButton("Remove Topic…", () => RemoveTopic(id), "Stop listening to it and delete its messages from this PC"),
            test = new PDButton("Send Test Message", Test, "Sends one to this topic: it shows on your other devices"),
            new PDButton("Save", Save, "Save this topic (Enter)", PDButtonKind.Filled) { IsDefault = true });
        test.IsEnabled = !edit.IsNew;

        void Touch()
        {
            edit.Dirty = true;
            bar.Say("Not saved yet");
        }
        if (edit.Dirty && !edit.IsNew) bar.Say("Not saved yet");

        name = new PDField("Topic name", d.Topic, s => { d.Topic = s.Trim(); name!.Problem = ""; Touch(); }, "e.g. ntfybar-k3Xq9Lw2…", mono: true, width: 214,
            button: new PDButton("Random", () => name!.Box.Text = TopicConfig.RandomName(), "A long name nobody can guess", small: true));
        PDToggle? copyFiles = null;
        copyFiles = new PDToggle("Copy the saved file, too", d.CopyAttachment, on => { d.CopyAttachment = on; Touch(); }, "A picture as a picture, anything else as a file.") { IsEnabled = d.DownloadAttachments };
        var live = Engine.Config.Topic(id);
        var now = DateTimeOffset.Now;
        PDButton? mute = null;
        if (live is not null)
            mute = live.IsMuted(now) ? new PDButton("Unmute", () => { _model.Mute(id, null); _pages.Refresh(); }, "Notifications from this topic again", small: true)
                : new PDButton("Mute", () => PDMenu.Below(mute!, _model.MuteTimes(id).Select(e => e! with { Run = () => { e.Run!(); _pages.Refresh(); } }), right: true), "No notifications from this topic for a while", small: true, menu: true);

        var pane = new PDPane(
            new PDGroup("Topic", "The channel your devices share: the same server and topic name on each. On a public server anyone who knows the name can read it, so use a long random one.", null,
                new PDField("Display name", d.Label, s => { d.Label = s.Trim(); Touch(); }, "only for this PC"),
                Engine.Config.Servers.Count > 1 ? new PDPicker<Guid>("Server", Engine.Config.Servers.Select(s => (s.Id, Host(s))), d.ServerId, s => { d.ServerId = s; Touch(); }) : null,
                name,
                new PDToggle("Listen to this topic", d.Enabled, on => { d.Enabled = on; Touch(); }, "Off: nothing is received.")),
            new PDGroup("When a message arrives",
                new PDToggle("Show a notification", d.Notify, on => { d.Notify = on; Touch(); }, "The message always shows in the panel."),
                mute is null ? null : new PDLine("Mute for a while", live!.IsMuted(now) ? "Muted " + MuteTime.Words(live.MutedUntil!.Value, now) + "." : "No notifications from this topic. Its messages still come in.", mute)),
            new PDGroup("Clipboard and files", "Turn these on for a clipboard shared between your devices. They work while the topic is muted, too.", null,
                new PDToggle("Copy incoming text", d.CopyToClipboard, on => { d.CopyToClipboard = on; Touch(); }, "Replaces what is on this PC's clipboard."),
                new PDToggle("Save incoming files and pictures", d.DownloadAttachments, on => { d.DownloadAttachments = on; copyFiles!.IsEnabled = on; Touch(); }, $"To {Path.GetFileName(Path.TrimEndingDirectorySeparator(Engine.Config.DownloadDir))}, the folder in General."),
                copyFiles,
                new PDToggle("Also what came while away", d.ProcessMissed, on => { d.ProcessMissed = on; Touch(); }, "Off: messages older than five minutes only show in the panel.")));
        return PD.Fill(pane, bottom: bar);

        void Save()
        {
            if (!TopicConfig.IsValidTopicName(d.Topic))
            {
                name.Problem = d.Topic.Length == 0 ? "Enter the topic's name." : "Letters, digits, - and _ only, up to 64.";
                name.Box.Focus();
                bar.Say("The topic's name needs a fix", PDRole.Fix);
                return;
            }
            if (Engine.Config.Topics.FirstOrDefault(t => t.Id != id && t.ServerId == d.ServerId && t.Topic == d.Topic) is { } twin)
            {
                name.Problem = $"“{twin.DisplayLabel}” already listens to it.";
                bar.Say("The topic's name needs a fix", PDRole.Fix);
                return;
            }
            var problem = _model.Update(c =>
            {
                var copy = d.Copy();
                copy.MutedUntil = c.Topic(id)?.MutedUntil;  // the panel may have muted it meanwhile
                if (copy.Label.Length == 0) copy.Label = copy.Topic.Length > 20 ? "Topic" : copy.Topic;
                var at = c.Topics.FindIndex(t => t.Id == id);
                if (at < 0) c.Topics.Add(copy); else c.Topics[at] = copy;
            });
            if (problem.Length > 0) { bar.Say(problem, PDRole.Fix); return; }
            edits.Topics.Remove(id);
            _pages.Refresh();
            CurrentBar?.Say("Saved", PDRole.Ready);
        }

        async void Test()
        {
            test!.IsEnabled = false;
            bar.Say("Sending…");
            var r = await _model.PublishAsync(id, $"Test message from {Environment.MachineName}", null, []);
            test.IsEnabled = true;
            bar.Say(r.Ok ? "Sent. It shows on your other devices." : r.Text, r.Ok ? PDRole.Ready : PDRole.Fix);
        }
    }

    /// <summary>The save bar of the page that was built last.</summary>
    private PDSaveBar? CurrentBar => Find(_pages);

    private static PDSaveBar? Find(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if ((child as PDSaveBar ?? Find(child)) is { } bar) return bar;
        return null;
    }

    private static string Host(ServerConfig s) => s.BaseUri?.Authority ?? "No address yet";

    // ---- Servers ----

    private UIElement Servers()
    {
        var edits = _model.Edits;
        var pending = edits.Servers.Values.FirstOrDefault(e => e.IsNew);
        if (edits.Server is not { } chosen || (Engine.Config.Server(chosen) is null && pending?.Id != chosen)) edits.Server = pending?.Id ?? Engine.Config.Servers.FirstOrDefault()?.Id;
        bool InUse(string id) => Engine.Config.Topics.Any(t => $"{t.ServerId}" == id);
        var list = new PDList("Servers", id => { edits.Server = Guid.Parse(id); _pages.Refresh(fromTop: true); }, "Add a server", AddServer, "Remove this server", id => RemoveServer(Guid.Parse(id)), id => !InUse(id), "A topic still uses this server: remove or move the topic first");
        list.Set(Engine.Config.Servers.Select(s => new PDListItem($"{s.Id}", Host(s), s.Auth.Type switch { AuthTypes.Basic => "Username and password", AuthTypes.Token => "Access token", _ => "No sign-in" }, PDGlyph.Globe))
            .Concat(pending is null ? [] : [new PDListItem($"{pending.Id}", "New server", "Not saved yet", PDGlyph.Globe)]), $"{edits.Server}");
        return edits.Server is { } id ? Beside(list, ServerEditor(id))
            : new PDEmpty("No server yet", "Add your own ntfy server, or https://ntfy.sh.", PDGlyph.Globe, PDRole.News, new PDButton("Add a Server", AddServer, "Its address and your sign-in", PDButtonKind.Filled));
    }

    private void AddServer()
    {
        var edits = _model.Edits;
        if (edits.Servers.Values.FirstOrDefault(e => e.IsNew) is not { } edit)
        {
            edit = new ServerEdit(new ServerConfig { Url = "" }, isNew: true);
            edits.Servers[edit.Id] = edit;
        }
        edits.Server = edit.Id;
        _pages.Refresh();
    }

    private void RemoveServer(Guid id)
    {
        if (Engine.Config.Server(id) is { } server)
        {
            if (!Ask(this, "Remove this server?", $"The address {Host(server)} and its sign-in are deleted from NtfyBar.", "Remove", danger: true)) return;
            _model.Try(c => c.Servers.RemoveAll(s => s.Id == id));
        }
        _model.Edits.Servers.Remove(id);
        _model.Edits.Server = null;
        _pages.Refresh();
    }

    private UIElement ServerEditor(Guid id)
    {
        var edits = _model.Edits;
        if (!edits.Servers.TryGetValue(id, out var edit)) edits.Servers[id] = edit = new ServerEdit(Engine.Config.Server(id)!);
        var used = Engine.Config.Topics.Any(t => t.ServerId == id);
        PDButton test = null!;
        PDSaveBar bar = null!;
        bar = new PDSaveBar(
            edit.IsNew ? new PDButton("Cancel", () => { edits.Servers.Remove(id); edits.Server = null; _pages.Refresh(); }, "Drop this new server (Esc)") { IsCancel = true } : null,
            edit.IsNew ? null : new PDButton("Remove Server…", () => RemoveServer(id), used ? "A topic still uses this server: remove or move the topic first" : "Delete its address and sign-in from this PC") { IsEnabled = !used },
            test = new PDButton("Test Connection", Test, "Asks the server with this sign-in, without saving"),
            new PDButton("Save", Save, "Save this server (Enter)", PDButtonKind.Filled) { IsDefault = true });
        if (edit.Dirty && !edit.IsNew) bar.Say("Not saved yet");
        var fields = new ServerFields(edit, () => { edit.Dirty = true; bar.Say("Not saved yet"); });
        return PD.Fill(new PDPane(fields.Group), bottom: bar);

        void Save()
        {
            var (server, missing) = edit.Build();
            if (server is null) { bar.Say(missing, PDRole.Fix); return; }
            var problem = _model.Update(c =>
            {
                var at = c.Servers.FindIndex(s => s.Id == id);
                if (at < 0) c.Servers.Add(server); else c.Servers[at] = server;
            });
            if (problem.Length > 0) { bar.Say(problem, PDRole.Fix); return; }
            edits.Servers.Remove(id);
            _pages.Refresh();
            CurrentBar?.Say("Saved", PDRole.Ready);
        }

        async void Test()
        {
            var (server, missing) = edit.Build();
            if (server is null) { bar.Say(missing, PDRole.Fix); return; }
            test!.IsEnabled = false;
            bar.Say("Asking the server…");
            var r = await Engine.TestConnectionAsync(server, Engine.Config.Topics.Where(t => t.Enabled && t.ServerId == id).Select(t => t.Topic));
            test.IsEnabled = true;
            bar.Say(r.Describe(), r.Check == ConnectionCheck.Ok ? PDRole.Ready : PDRole.Fix);
        }
    }

    // ---- About ----

    private UIElement About()
    {
        var kit = _model.Kit;
        var middle = V(6,
            new Image { Source = PDLook.AppIcon, Width = 72, Height = 72 }.Margin(0, 0, 0, 6),
            Text("NtfyBar", PDFont.Sentence).Heading(2),
            Text($"Version {AppModel.Version} · Beta", PDFont.Body, PDColor.SecondaryInk),
            Text("Messages, pictures and files between your devices, through any ntfy server.", PDFont.Body, PDColor.SecondaryInk, wrap: true),
            KitButtons([kit.UpdateEntry()]).Margin(0, 12, 0, 0),
            KitButtons([new("Welcome…", _model.ShowWelcome), .. kit.GuideEntries()]),
            KitButtons(kit.ReportEntries()),
            KitButtons([new("GitHub", () => Shell.Browse(KitParts.Repository)), kit.SupportEntry()]));
        foreach (FrameworkElement e in middle.Children)
        {
            e.HorizontalAlignment = HorizontalAlignment.Center;
            if (e is TextBlock t) t.TextAlignment = TextAlignment.Center;
        }
        middle.Margin = new Thickness(24, 28, 24, 28);
        var small = Text("© Roy Padina · MIT License · An independent app, not made by ntfy.", PDFont.Small, PDColor.SecondaryInk);
        small.HorizontalAlignment = HorizontalAlignment.Center;
        return new PDPane(new PDGroup("", middle), small);
    }
    private static PDFlow KitButtons(IEnumerable<PDMenuEntry> entries) =>
        new(8, entries.Select(entry => new PDButton(entry.Title, () => entry.Run?.Invoke(), entry.Title) { IsEnabled = entry.Enabled }).ToArray());

}

/// <summary>Address and sign-in: the same lines in Settings and in the welcome window.</summary>
internal sealed class ServerFields
{
    private readonly ServerEdit _edit;
    private readonly Action _changed;
    private readonly PDGroup _group;
    private readonly PDField _url;

    public ServerFields(ServerEdit edit, Action changed, string title = "Server", string caption = "The sign-in is stored encrypted for your Windows account. Redirects are never followed: enter the server's final address.")
    {
        (_edit, _changed) = (edit, changed);
        _url = new PDField("Address", edit.Url, s => { edit.Url = s; Changed(); }, "https://ntfy.sh");
        _group = new PDGroup(title, caption, null);
        Lines();
    }

    public PDGroup Group => _group;
    public PDField Address => _url;

    private void Changed()
    {
        Warn();
        _changed();
    }

    private void Warn() => _url.Problem = _edit.Type != AuthTypes.None && _edit.Url.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "Plain http sends your password unencrypted." : "";

    private void Lines()
    {
        Warn();
        if (_url.Parent is Panel p) p.Children.Remove(_url);
        List<UIElement?> lines =
        [
            _url,
            new PDPicker<string>("Sign-in", [(AuthTypes.None, "No sign-in"), (AuthTypes.Basic, "Username and password"), (AuthTypes.Token, "Access token")], _edit.Type, t => { _edit.Type = t; Changed(); Lines(); }),
        ];
        if (_edit.Type == AuthTypes.Basic)
        {
            lines.Add(new PDField("Username", _edit.User, s => { _edit.User = s; Changed(); }));
            lines.Add(new PDSecret("Password", s => { _edit.Pass = s; Changed(); }, _edit.HasPass ? "Saved. Type to replace it" : ""));
        }
        else if (_edit.Type == AuthTypes.Token) lines.Add(new PDSecret("Token", s => { _edit.Token = s; Changed(); }, _edit.HasToken ? "Saved. Type to replace it" : "tk_…"));
        _group.Set([.. lines]);
    }
}
