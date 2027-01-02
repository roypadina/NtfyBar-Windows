using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal static class GuidePages
{
    public static readonly IReadOnlyList<GuidePage> Tour =
    [
        Page("menu-bar", "NtfyBar lives by the clock",
            "Click the bell to see your recent messages, with Copy, Mark Read and more on each. Right-click it for the menu, which also has this guide. The number on the bell counts unread messages.",
            "The bell and the panel with two example messages.", PanelArt),
        Page("topics", "Add the topics you follow",
            "In Settings › Topics, click + and give the topic a label, its server and its name, the same one your phone or scripts use. Random makes a name that is hard to guess.",
            "The Topics list with Add and Remove, and the Builds subscription.", TopicArt),
        SettingsGuide.MessagePlans(),
        PopupGuide.Page(),
        SettingsGuide.PopupStyle(),
        Page("shortcuts", "Shortcuts that work in any app",
            "In Settings › Topics › Shortcuts, a topic can have Copy latest message, Run command on latest message and Send clipboard to this topic. Click Record Shortcut, then press the keys.",
            "The three shortcuts in a topic’s settings.", ShortcutsArt),
        SettingsGuide.Rules(),
        Page("command-line", "Use NtfyBar from a terminal",
            "Run ntfybar --help for commands, or compose to review a message in Publish. General › Command line shows if it works in new terminals and allows protected changes. In Topics › Command line, pick which topics commands can read or send to.",
            "The Command line permission switches in Settings.", CommandLineArt),
        new()
        {
            Id = "history", Introduced = "1.16.0", Title = "Your messages are in History",
            Updated = "NEXT", Changed = "Click a message to see what happened to it",
            Text = "The bell's panel shows the newest messages, and its History button opens the window with all of them. Click a message for its buttons and everything that happened to it. Pick a topic or search titles and messages.",
            Picture = "The History window with three messages from the Home, Builds and Alerts topics.", Art = HistoryArt,
        },
    ];

    public static readonly IReadOnlyList<GuidePage> News =
    [
        new()
        {
            Id = "copy-for-agent", Introduced = "NEXT", Title = "Copy for Agent",
            Text = "Copy a prompt about a received message and paste it into an agent session you already have open. Find Copy for Agent in popups and message menus.",
            Picture = "A received message popup with the Copy for Agent button.",
            Art = PopupGuide.Sample, ShowInGuide = "popup",
        },
        new()
        {
            Id = "update-notices", Introduced = "NEXT", Title = "Update choices and movable pop-ups",
            Text = "Choose when to hear about updates in Settings. Drag a pop-up to move it. Use Snooze to bring an unread message back later.",
            Picture = "A message pop-up with a Snooze button.",
            Art = PopupGuide.SnoozableSample, ShowInGuide = "popup",
        },
        new()
        {
            Id = "message-steps", Introduced = "NEXT", Title = "See what happened to each message",
            Text = "Open a message in the bell's panel or in History. It shows when its pop-up came, was snoozed or closed by itself, what you did, or why it was not shown. NtfyBar's own notices are there too.",
            Picture = "An open message with the steps: shown, snoozed for 15 minutes, shown again, opened.",
            Art = StepsArt, ShowInGuide = "history",
        },
    ];

    private static GuidePage Page(string id, string title, string text, string picture, Func<FrameworkElement> art) =>
        new() { Id = id, Introduced = "1.16.0", Title = title, Text = text, Picture = picture, Art = art };

    private static FrameworkElement PanelArt()
    {
        var model = Sample();
        var topic = model.Engine.Config.Topics[0];
        var now = new DateTimeOffset(DateTime.Today.AddHours(19).AddMinutes(33));
        RecentItem Make(string id, string title, string text, int priority, int minutes) => new(new(topic.ServerId, topic,
            new NtfyMessage { Id = id, Event = "message", Time = now.AddMinutes(-minutes).ToUnixTimeSeconds(),
                Title = title, Message = text, Priority = priority, ContentType = "text/markdown" },
            ClipKind.Text, Handling.Live, false, now.AddMinutes(-minutes)));

        model.Engine.History.Load([
            Make("sample-2", "Disk almost full", "Volume 1 is at **94%**.", 5, 1),
            Make("sample-1", "main deployed", "Build #482 passed and went live.", 3, 4),
        ]);
        var panel = new RecentPanel(model) { Width = RecentPanel.Width0 };
        var list = panel.Children.OfType<PDPanelList>().Single();
        list.Bar = null;
        list.Header = new PDHeader("2 unread messages", [new(PDRole.Fix, 1, "urgent"), new(PDRole.News, 1, "other")],
            "Connected · 1 topic", problem: false);
        panel.Children.RemoveAt(0); // The picture has room for the connection and two complete messages.
        var bell = new Grid { Width = 25, Height = 24 };
        bell.Children.Add(new Image { Source = PDLook.AppIcon, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
        var count = Box(Text("2", PDFont.SmallStrong, PDColor.OnAccent), PDColor.Accent, PDRadius.Chip, 4, 0);
        count.HorizontalAlignment = HorizontalAlignment.Right;
        count.VerticalAlignment = VerticalAlignment.Top;
        bell.Children.Add(count);
        var tray = H(5, bell, Text("19:33", PDFont.Meta));
        tray.HorizontalAlignment = HorizontalAlignment.Right;
        return Fit(V(4, Frame(panel), tray));
    }

    private static FrameworkElement TopicArt()
    {
        var topics = new PDList("Topics", _ => { }, "Add topic", () => { }, "Remove topic", _ => { }) { Width = 150 };
        topics.Set([
            new("builds", "Builds", "Notification + popup", PDGlyph.Bell),
            new("home", "Home", "Popup, stays", PDGlyph.Bell),
            new("alerts", "Alerts", "Notification", PDGlyph.Bell),
        ], "builds");
        var subscription = new PDGroup("Subscription",
            new PDField("Label", "Builds", _ => { }, width: 144),
            new PDPicker<string>("Server", [("ntfy.example", "ntfy.example")], "ntfy.example", _ => { }),
            new PDField("Topic", "builds-7f3k9q2x", _ => { }, width: 144, mono: true),
            new PDToggle("Enabled", true, _ => { })) { Width = 312 };
        return Fit(Frame(H(10, topics, subscription)));
    }

    private static FrameworkElement CommandLineArt() => Fit(Frame(V(8,
        new PDGroup("Command line",
            new PDToggle("Let commands change protected settings", false, _ => { }),
            new PDLine("ntfybar", "Works in new terminals")),
        new PDGroup("Command line",
            new PDToggle("Commands may read its messages", false, _ => { }),
            new PDToggle("Commands may send to it", true, _ => { })))));

    private static FrameworkElement ShortcutsArt() => Fit(Frame(new PDGroup("Shortcuts",
        new PDShortcut(HotkeyAction.CopyLatest.Title(), "Ctrl+Alt+L", _ => { }),
        new PDShortcut(HotkeyAction.RunLatest.Title(), "", _ => { }),
        new PDShortcut(HotkeyAction.SendClipboard.Title(), "Ctrl+Alt+V", _ => { })) { Width = 480 }));

    private static FrameworkElement HistoryArt()
    {
        var model = Sample();
        var config = model.Engine.Config;
        var server = config.Servers[0];
        var now = new DateTimeOffset(DateTime.Today.AddHours(19).AddMinutes(33));
        config.Topics =
        [
            new() { ServerId = server.Id, Label = "Home", Topic = "sample-home-48" },
            new() { ServerId = server.Id, Label = "Builds", Topic = "sample-builds-48" },
            new() { ServerId = server.Id, Label = "Alerts", Topic = "sample-alerts-48" },
        ];
        RecentItem Make(int index, int minutes, string title, string body, int priority, string tag, bool read)
        {
            var topic = config.Topics[index];
            var date = now.AddMinutes(-minutes);
            var message = new NtfyMessage
            {
                Id = $"sample-history-{index}", Event = "message", Time = date.ToUnixTimeSeconds(),
                Title = title, Message = body, Priority = priority, Tags = [tag], ContentType = "text/markdown",
            };
            return new RecentItem(new(server.Id, topic, message, ClipKind.Text, Handling.Live, false, date)) { Read = read };
        }
        model.Engine.History.Load([
            Make(0, 5, "Disk almost full", "Volume 1 is at **94%**.", 5, "warning", false),
            Make(1, 50, "main deployed", "Build #482 passed and went live.", 3, "white_check_mark", false),
            Make(2, 95, "Backup finished", "1,204 files, no errors.", 2, "floppy_disk", true),
        ]);
        return Fit(Frame(new HistoryView(model) { Width = HistoryWindow.Width0, Height = 275 }));
    }

    private static FrameworkElement StepsArt()
    {
        var shown = new DateTimeOffset(DateTime.Today.AddHours(19).AddMinutes(3));
        var steps = new NoticeStep[]
        {
            new(shown, NoticeWhat.Shown, NoticeWho.App, "popup"),
            new(shown.AddMinutes(1), NoticeWhat.Snoozed, NoticeWho.You, Until: shown.AddMinutes(16)),
            new(shown.AddMinutes(16), NoticeWhat.ShownAgain, NoticeWho.App, "popup"),
            new(shown.AddMinutes(17), NoticeWhat.Acted, NoticeWho.You, "opened"),
        };
        var box = Box(V(7, Text("What happened to it", PDFont.BodyStrong),
            new NoticeTimeline(new() { Kind = "", Title = "", Steps = steps }, step => StepWords.Sentence(step))), PDColor.Soft, PDRadius.Card, 10, 8);
        var row = new PDRow(new PDSign(Theme.Critical, Theme.OnSignal, PDGlyph.Warning), "Disk almost full", strong: false, over: "Home",
            when: shown.LocalDateTime.ToString("t"), line: Said("Volume 1 is at 94%.", PDFont.Body, PDColor.SecondaryInk), details: box);
        var card = Frame(row);
        card.Width = 400;
        return Fit(card);
    }

    private static AppModel Sample()
    {
        var home = Path.Combine(Path.GetTempPath(), "ntfybar-guide-" + Guid.NewGuid().ToString("N"));
        var model = new AppModel(new ConfigStore(home), NullLog.Instance, new PicturePopups(), pictureApp: new()
        {
            Name = "NtfyBar", Slug = KitParts.Slug, Repo = new(KitParts.Repository), DataFolder = home, Version = AppModel.Version,
        }) { AskWindows = () => true };
        var config = model.Engine.Config;
        var server = new ServerConfig { Url = "https://ntfy.example" };
        config.Servers = [server];
        config.Topics = [new() { ServerId = server.Id, Label = "Notes", Topic = "sample-notes-48", CopyToClipboard = true, DownloadAttachments = true }];
        config.Publish.Title = "Example PC";
        config.DownloadDir = @"C:\Downloads\NtfyBar";
        return model;
    }

    private static FrameworkElement Fit(FrameworkElement content) => new Viewbox { Child = content, Margin = new Thickness(10) };

    private static FrameworkElement Frame(UIElement content) => Box(content, PDColor.Window, PDRadius.Group, 0, 6, PDColor.Stroke);
}

/// <summary>Static guide and picture views never open popup windows.</summary>
internal sealed class PicturePopups : IPopups
{
    public int Count => 0;
    public void Show(PopupContent content, AlertStyle style, GroupRows rows, PopupReplay? replay = null, bool reopening = false) { }
    public void ShowPreview(PopupUrgency urgency, AlertStyle style) { }
    public void Dismiss(string key) { }
    public void DismissAll() { }
}
