using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>First start: the server, the sign-in and one topic, tried out before they are saved; then where to find the app.</summary>
internal static class Welcome
{
    public const double Width = 520;

    public static PDWindow Window(AppModel model, UsageData? usage = null)
    {
        usage ??= model.Kit.Usage;
        PDWindow? w = null;
        var place = new Border();
        if (model.Engine.Config.Topics.Count > 0) ReadyPage(); else SetupPage();
        w = new PDWindow("Welcome", place, Width);
        w.Closed += (_, _) => usage.AwaitingWelcome = false;
        // On a low screen the window would scroll as a whole: the part above the usage switch gives up that height instead.
        var outer = (ScrollViewer)w.Content;
        outer.ScrollChanged += (_, _) =>
        {
            if (outer.ScrollableHeight > 0.5 && place.Child is PDSetupSheet { Tag: ScrollViewer body })
                body.MaxHeight = Math.Max(0, body.ActualHeight - outer.ScrollableHeight);
        };
        return w;

        void SetupPage() => place.Child = Setup(model, done: ReadyPage, later: () =>
        {
            if (model.Engine.Config.Topics.Count > 0) ReadyPage(); else w!.Close();
        }, usage: usage);

        void ReadyPage()
        {
            model.SetupEdit = null;
            place.Child = Ready(model, usage, () => w!.Close(), SetupPage);
        }
    }

    internal static PDSetupSheet Setup(AppModel model, Action done, Action later, Action<ServerEdit>? fill = null, UsageData? usage = null)
    {
        var known = model.Engine.Config.Servers.FirstOrDefault();
        var edit = new ServerEdit(known ?? new ServerConfig());
        fill?.Invoke(edit);
        model.SetupEdit = edit;
        var topic = "";
        var revision = 0;
        var said = V(0);
        PDButton? connect = null, anyway = null;
        PDField? name = null;
        void Say(string words, PDRole? role = null)
        {
            said.Children.Clear();
            if (words.Length > 0) said.Children.Add(role is { } r ? new PDBanner(words, r == PDRole.Ready ? PDGlyph.Check : PDGlyph.Warning, r) : Text(words, PDFont.Body, PDColor.SecondaryInk).Margin(4));
            said.Margin = new Thickness(0, words.Length > 0 ? 16 : 0, 0, 0);
            // Where the page scrolls, the answer to Connect would be below its edge.
            if (words.Length > 0) said.Dispatcher.BeginInvoke(() => said.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        void Changed()
        {
            revision++;
            anyway!.Visibility = Visibility.Collapsed;
            Say("");
        }
        anyway = new PDButton("Save Anyway", () => { if (Check() is { } proposed) Save(proposed); }, "Keep these settings and try again later") { Visibility = Visibility.Collapsed };
        connect = new PDButton("Connect", Connect, "Test the connection, then start (Enter)", PDButtonKind.Filled) { IsDefault = true };
        name = new PDField("Topic name", "", s => { topic = s.Trim(); name!.Problem = ""; Changed(); }, "e.g. builds-7f3k9q2x", mono: true, width: 214,
            button: new PDButton("Random", () => name!.Box.Text = TopicConfig.RandomName(), "A long name nobody can guess", small: true));
        var server = new ServerFields(edit, () => { edit.Dirty = true; Changed(); }, "Your server", "The free public one is fine to start with, or enter your own ntfy server. A sign-in is stored encrypted for your Windows account.");
        var (content, body) = Pinned(V(0, V(18, server.Group,
                new PDGroup("One topic", "Messages sent to this name show up here. On a public server, pick a name nobody can guess.", null, name)), said), usage ?? model.Kit.Usage);
        var sheet = new PDSetupSheet("Welcome to NtfyBar", "Scripts and servers send ntfy push messages with one HTTP request. NtfyBar shows them on this PC, as a notification or a popup that stays until you act.",
            content,
            [anyway, connect], leading: new PDButton(known is not null && model.Engine.Config.Topics.Count > 0 ? "Back" : "Set Up Later", () => { Abandon(); later(); }, "Return to setup later") { HorizontalAlignment = HorizontalAlignment.Left }, sign: new Image { Source = PDLook.AppIcon, Width = 52, Height = 52, VerticalAlignment = VerticalAlignment.Top });

        sheet.Tag = body;
        sheet.Unloaded += (_, _) => Abandon();
        return sheet;

        void Abandon()
        {
            revision++;
            if (ReferenceEquals(model.SetupEdit, edit)) model.SetupEdit = null;
        }

        async void Connect()
        {
            if (Check() is not { } s) return;
            var testedRevision = revision;
            connect!.IsEnabled = false;
            Say("Asking the server…");
            var r = await model.Engine.TestConnectionAsync(s, [topic]);
            connect.IsEnabled = true;
            if (testedRevision != revision) return;
            if (r.Check == ConnectionCheck.Ok) { Save(s); return; }
            Say(r.Describe(), PDRole.Fix);
            if (r.Check is ConnectionCheck.Unreachable or ConnectionCheck.NotAllowed or ConnectionCheck.HttpError) anyway!.Visibility = Visibility.Visible;
        }

        ServerConfig? Check()
        {
            var (s, missing) = edit.Build();
            name!.Problem = "";
            if (s is null) { Say(missing, PDRole.Fix); return null; }
            if (TopicConfig.IsValidTopicName(topic)) return s;
            name.Problem = topic.Length == 0 ? "Enter the topic's name." : "Letters, digits, - and _ only, up to 64.";
            name.Box.Focus();
            return null;
        }

        void Save(ServerConfig proposed)
        {
            var problem = model.Update(c =>
            {
                var at = c.Servers.FindIndex(x => x.Id == edit.Id);
                ServerConfig s;
                if (edit.AddressChanged && (c.Topics.Any(t => t.ServerId == edit.Id) || File.Exists(model.Engine.Store.ConfigPath)))
                {
                    var match = c.Servers.FirstOrDefault(x => Equals(x.BaseUri, proposed.BaseUri)
                        && x.Auth.Type == proposed.Auth.Type && x.Auth.User == proposed.Auth.User
                        && x.Auth.Pass == proposed.Auth.Pass && x.Auth.Token == proposed.Auth.Token);
                    s = match ?? new ServerConfig { Url = proposed.Url, Auth = proposed.Auth };
                    if (match is null) c.Servers.Add(s);
                }
                else
                {
                    if (at < 0 && known is not null) throw new IOException("This server was removed from config.json.");
                    var (merged, missing) = edit.Build(at < 0 ? null : c.Servers[at]);
                    s = merged ?? throw new IOException(missing);
                    if (at < 0) c.Servers.Add(s); else c.Servers[at] = s;
                }
                var t = c.Topics.FirstOrDefault(x => x.ServerId == s.Id && x.Topic == topic);
                if (t is null)
                {
                    t = new TopicConfig { ServerId = s.Id, Topic = topic, Label = "Messages", Popup = PopupStyle.ForNewTopic() };
                    c.Topics.Add(t);
                }
            });
            if (problem.Length > 0) Say(problem, PDRole.Fix); else done();
        }
    }

    internal static PDSetupSheet Ready(AppModel model, UsageData usage, Action close, Action? addTopic = null)
    {
        UIElement Point(string glyph, string title, string text) => PD.Fill(V(1, Text(title, PDFont.Title), Text(text, PDFont.Body, PDColor.SecondaryInk, wrap: true)), left: new PDSign(PDRole.News, glyph, 34).Margin(0, 2, 14));
        PDToggle? start = null;
        start = new PDToggle("Start with Windows", !model.Kit.IsPreview && Shell.StartsWithWindows, on => { if (!model.SetAutostart(on)) start!.On = !on; }, "So messages reach this PC without opening the app.");
        var (content, body) = Pinned(V(18,
                Point(PDGlyph.Bell, "The bell is by the clock", "Click it for your messages, right-click it for the menu. Not there? Click the small arrow beside the clock and drag the bell onto the taskbar."),
                Point(PDGlyph.Gear, "Each topic decides what happens", "In Settings, Topics, pick what its messages do: a notification, a popup that stays, a copy to the clipboard, or nothing."),
                new PDGroup("", start)), usage);
        return new PDSetupSheet(model.Engine.Config.Topics.LastOrDefault() is { } topic ? $"“{topic.DisplayLabel}” is set up" : "NtfyBar is ready", "Messages sent to it show up here.",
            content,
            [new PDButton("Open Settings", () => { close(); model.ShowSettings("Topics"); }, "More topics, and what each one does"), new PDButton("Done", close, "Close this window (Enter)", PDButtonKind.Filled) { IsDefault = true, IsCancel = true }],
            leading: addTopic is null ? null : new PDButton("Add a Topic…", addTopic, "Set up another topic") { HorizontalAlignment = HorizontalAlignment.Left },
            sign: new Image { Source = PDLook.AppIcon, Width = 52, Height = 52, VerticalAlignment = VerticalAlignment.Top })
        { Tag = body };
    }

    /// <summary>The usage switch stays under what scrolls: whoever can press a button here has had it on screen.</summary>
    private static (UIElement Content, ScrollViewer Body) Pinned(UIElement words, UsageData usage)
    {
        var body = new ScrollViewer { Content = words, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        if (UsageSettings.WelcomeGroup(usage, "Settings › General › Usage Data") is not { } group) return (body, body);
        group.Margin = new Thickness(0, 18, 0, 0);
        // It is docked first, so the keyboard's order has to be said.
        foreach (var (part, order) in new (FrameworkElement, int)[] { (body, 0), (group, 1) })
        {
            KeyboardNavigation.SetTabNavigation(part, KeyboardNavigationMode.Local);
            KeyboardNavigation.SetTabIndex(part, order);
        }
        DockPanel.SetDock(group, Dock.Bottom);
        var panel = new DockPanel();
        panel.Children.Add(group);
        panel.Children.Add(body);
        return (panel, body);
    }
}
