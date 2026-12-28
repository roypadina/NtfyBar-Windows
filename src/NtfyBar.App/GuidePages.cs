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
            "Click the bell to see recent messages, with Copy, Mark Read and more on each. Right-click the bell or use … in the panel for the menu. The number on the bell shows how many messages are unread.",
            "The bell and the panel with two example messages.", PanelArt),
        Page("topics", "Add the topics you follow",
            "In Settings › Topics, click + and give the topic a label, a server and the topic name your phone or scripts use. Random makes a name that is hard to guess.",
            "The topic editor for a shared Notes topic.", TopicArt),
        SettingsGuide.MessagePlans(),
        PopupGuide.Page(),
        SettingsGuide.PopupStyle(),
        Page("shortcuts", "Share the clipboard between devices",
            "Turn on Copy the message to the clipboard in a topic’s settings. In Settings › General › Sending, record a Send Clipboard shortcut. It sends whatever you copied, from any app, to the topic you last sent to.",
            "The clipboard options for a topic and the Send Clipboard shortcut.", ClipboardArt),
        Page("publish", "Send a message or a file",
            "Open Publish from the bell to write a message or drop in files. To send straight from File Explorer, turn on its Send to entry in Settings › General. Right-click a file and choose Show more options › Send to › NtfyBar.",
            "The Publish window with a message ready to send.", PublishArt),
        SettingsGuide.Rules(),
        Page("history", "Your messages are in History",
            "The bell's panel shows the newest messages, and its History button opens the window with all of them. Pick a topic or search titles and messages, and double-click a message to see its pop-up again.",
            "The History window with three messages from the Home, Builds and Alerts topics.", HistoryArt),
    ];

    public static readonly IReadOnlyList<GuidePage> News = [];

    private static GuidePage Page(string id, string title, string text, string picture, Func<FrameworkElement> art) =>
        new() { Id = id, Introduced = "1.16.0", Title = title, Text = text, Picture = picture, Art = art };

    private static FrameworkElement PanelArt()
    {
        var model = Sample();
        var topic = model.Engine.Config.Topics[0];
        var now = DateTimeOffset.Now;
        RecentItem Make(string id, string text, int minutes) => new(new(topic.ServerId, topic,
            new NtfyMessage { Id = id, Event = "message", Time = now.AddMinutes(-minutes).ToUnixTimeSeconds(), Message = text },
            ClipKind.Text, Handling.Live, false, now.AddMinutes(-minutes)));

        model.Engine.History.Load([Make("sample-2", "The printed copies are ready.", 1), Make("sample-1", "Meet by the library at noon.", 4)]);
        var panel = new RecentPanel(model) { Width = RecentPanel.Width0, Height = 415 };
        var tray = H(8, new Image { Source = PDLook.AppIcon, Width = 21, Height = 21 },
            Text("19:33", PDFont.Meta));
        tray.HorizontalAlignment = HorizontalAlignment.Right;
        return Fit(V(6, Frame(panel), tray));
    }

    private static FrameworkElement TopicArt()
    {
        var model = Sample();
        var settings = new SettingsWindow(model, "Topics");
        var topic = model.Engine.Config.Topics[0];
        return Fit(Frame(TopicGroup(settings, topic, "Subscription")));
    }

    private static FrameworkElement ClipboardArt()
    {
        var model = Sample();
        var settings = new SettingsWindow(model, "Topics");
        var topic = model.Engine.Config.Topics[0];
        return Fit(V(6, Frame(TopicGroup(settings, topic, "Also")),
            Frame(new PDGroup("Sending", settings.ClipboardShortcut()) { Width = 560 })));
    }

    private static PDGroup TopicGroup(SettingsWindow settings, TopicConfig topic, string title)
    {
        var editor = (Panel)settings.TopicEditor(topic.Id, () => { });
        var pane = editor.Children.OfType<PDPane>().Single();
        var groups = (Panel)pane.Content;
        var group = groups.Children.OfType<PDGroup>().Single(g => g.Title == title);
        groups.Children.Remove(group);
        group.Width = 560;
        return group;
    }

    private static FrameworkElement PublishArt()
    {
        var publish = new PublishWindow(Sample());
        publish.Fill("The printed copies are ready.");
        var content = (FrameworkElement)publish.Content;
        publish.Content = null;
        content.Width = 500;
        content.Height = 545;
        return Fit(Frame(content));
    }

    private static FrameworkElement HistoryArt()
    {
        var model = Sample();
        var config = model.Engine.Config;
        var server = config.Servers[0];
        var now = DateTimeOffset.Now;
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
                Title = title, Message = body, Priority = priority, Tags = [tag],
            };
            return new RecentItem(new(server.Id, topic, message, ClipKind.Text, Handling.Live, false, date)) { Read = read };
        }
        model.Engine.History.Load([
            Make(0, 5, "Disk almost full", "Volume 1 is at 94%.", 5, "warning", false),
            Make(1, 50, "main deployed", "Build #482 passed and went live.", 3, "white_check_mark", false),
            Make(2, 95, "Backup finished", "1,204 files, no errors.", 2, "floppy_disk", true),
        ]);
        return Fit(Frame(new HistoryView(model) { Width = HistoryWindow.Width0, Height = 275 }));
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
    public void Show(PopupContent content, AlertStyle style, GroupRows rows) { }
    public void ShowPreview(PopupUrgency urgency, AlertStyle style) { }
    public void Dismiss(string key) { }
    public void DismissAll() { }
}
