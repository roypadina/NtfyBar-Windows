using System.Windows;
using System.Windows.Threading;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace Pictures;

internal static class HistoryPictures
{
    private static readonly Guid Files = NoticeHistory.Id("picture-file-burst");

    internal static IEnumerable<(string, Func<FrameworkElement>, double, double, string?)> Pages(
        Func<bool, Action<AppModel>, IPopups?, AppModel> model)
    {
        var width = RecentPanel.Width0;
        var height = RecentPanel.Height0;
        yield return ("history-panel", () => Panel(), width, height, null);
        yield return ("history-panel-150", () => Panel(), width, height, null);
        yield return ("history-message-open", () => Panel(open: "m1"), width, height, null);
        yield return ("history-own-open", () => Panel(open: Files.ToString("D")), width, height, null);
        yield return ("history-hebrew-open", () => Panel(open: "h1", hebrew: true), width, height, null);
        yield return ("history-window-open", () =>
        {
            var app = Model();
            var view = new HistoryView(app);
            view.OpenMessage(app.Engine.History.Find("m1")!);
            return view;
        }, HistoryWindow.Width0, HistoryWindow.Height0, "NtfyBar History");
        yield return ("settings-history-retention", () =>
        {
            var app = model(false, SeedOlder, null);
            var window = new SettingsWindow(app, "Topics");
            var content = (PDSettings)window.Content;
            window.Content = null;
            content.Go("Topics", "History");
            return content;
        }, 940d, 700d, "NtfyBar Settings");

        AppModel Model(bool hebrew = false)
        {
            var popups = new SnapshotPopups();
            return model(hebrew, app => Seed(app, hebrew, popups), popups);
        }

        FrameworkElement Panel(string? open = null, bool hebrew = false)
        {
            var app = Model(hebrew);
            var view = new RecentPanel(app);
            view.Show(open);
            return view;
        }
    }

    private static void Seed(AppModel app, bool hebrew, SnapshotPopups popups)
    {
        var now = DateTimeOffset.Now;
        var history = app.Engine.History;
        var first = history.Find(hebrew ? "h1" : "m1")!;
        app.Engine.Record(new(first.Date, Shown, NoticeWho.App, "banner"), first);
        app.Engine.Record(new(first.Date.AddSeconds(10), Shown, NoticeWho.App, "popup"), first);
        app.Engine.Record(new(first.Date.AddSeconds(26), Acted, NoticeWho.You, "copied"), first);
        app.Engine.Record(new(first.Date.AddMinutes(1), ShownAgain, NoticeWho.You, "popup"), first);
        if (hebrew) return;
        var next = history.Find("m2")!;
        var back = now.AddMinutes(12);
        popups.Sleep = (next.Key, back);
        app.Engine.Record(new(now.AddMinutes(-3), Snoozed, NoticeWho.You, Until: back), next);
        var more = history.Items.Where(item => item.Id != "m1" && item.Id != "m2").Take(3).ToArray();
        if (more.Length > 0)
        {
            more[0].Read = false;
            app.Engine.Record(new(more[0].Date, TimedOut, NoticeWho.App), more[0]);
        }
        if (more.Length > 1) app.Engine.Record(new(more[1].Date, NotShown, NoticeWho.App, "muted"), more[1]);
        if (more.Length > 2) app.Engine.Record(new(more[2].Date, RunFailed, NoticeWho.Rule, "command"), more[2]);
        var entry = AppModel.AppNotice("files", "Files saved") with
        {
            Id = Files,
            Refs = new Dictionary<string, string> { ["folder"] = AppModel.FolderRef(app.Engine.Config.DownloadDir)! },
            Steps = [new(first.Date.AddMinutes(-12), Shown, NoticeWho.App, "banner")],
        };
        app.Engine.OwnNotices.BeginNow(entry);
        app.Engine.OwnNotices.BeginNow(AppModel.AppNotice("history", "NtfyBar started a new message history") with
        {
            Steps = [new(first.Date.AddMinutes(-32), Shown, NoticeWho.App, "banner")],
        });
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void SeedOlder(AppModel app)
    {
        var topic = app.Engine.Config.Topics[0];
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 12; i++)
        {
            var row = new NtfyMessage { Id = $"example-history-{i}", Topic = topic.Topic, Event = "message",
                Time = now.AddDays(-8 - i).ToUnixTimeSeconds(), Message = "An example from last week" };
            app.Engine.History.Add(new(topic.ServerId, topic, row, ClipKind.Text, Handling.Live, false, now.AddDays(-8 - i)));
        }
        app.Edits.Topics[topic.Id] = new TopicEdit(topic.Copy()) { Dirty = true };
        app.Edits.Topics[topic.Id].Draft.Retention = topic.Retention with { Days = 1 };
    }

    private sealed class SnapshotPopups : IPopups
    {
        internal (HistoryKey Key, DateTimeOffset Until)? Sleep { get; set; }
        public int Count => 0;
        public void Show(PopupContent content, AlertStyle style, GroupRows rows, PopupReplay? replay = null, bool reopening = false) { }
        public void ShowPreview(PopupUrgency urgency, AlertStyle style) { }
        public void Dismiss(string key) { }
        public void DismissAll() { }
        public DateTimeOffset? SnoozedUntil(Guid topic, string id) =>
            Sleep is { } sleep && sleep.Key == new HistoryKey(topic, id) ? sleep.Until : null;
    }
}
