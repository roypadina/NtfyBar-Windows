using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.App;

internal sealed record HistoryItem(RecentItem? Message, NoticeEntry? Notice)
{
    internal object Key => Message is { } message ? message.Key : Notice!.Id;
    internal DateTimeOffset Date => Message?.Date ?? Notice!.LastShown!.Value;
    internal static Guid? TopicOf(NoticeEntry entry) =>
        entry.Refs.TryGetValue("topic", out var topic) && Guid.TryParse(topic, out var id) ? id : null;

    internal static List<HistoryItem> Merge(IEnumerable<RecentItem> messages, IEnumerable<NoticeEntry> notices,
        DateTimeOffset? boundary, HistoryFilter filter, AppConfig config, bool inPanel)
    {
        var items = messages.Select(message => new HistoryItem(message, null));
        if (filter.UnreadOnly) return items.ToList();
        return items.Concat(notices.Where(Visible).Select(entry => new HistoryItem(null, entry)))
            .OrderByDescending(item => item.Date).ToList();

        bool Visible(NoticeEntry entry)
        {
            if (entry.LastShown is not { } shown || boundary is { } at && shown <= at) return false;
            var topicId = TopicOf(entry);
            if (filter.TopicId is { } chosen && chosen != topicId) return false;
            var topic = topicId is { } id ? config.Topic(id) : null;
            if (entry.Refs.ContainsKey("topic") && (topic is null || inPanel && !topic.InPanel)) return false;
            if (filter.Text.Length == 0) return true;
            return new[] { Title(entry), entry.Text, topic?.DisplayLabel, NoticeStatus(entry)?.Text }
                .Concat(entry.Steps.Select(step => Words(step, entry.Kind)))
                .Any(word => word?.Contains(filter.Text, StringComparison.CurrentCultureIgnoreCase) == true);
        }
    }

    internal static string Title(NoticeEntry entry) => entry.Kind switch
    {
        "away" => entry.Refs.TryGetValue("count", out var count) && int.TryParse(count, out var size) && size != 1
            ? $"{size} messages while away" : "1 message while away",
        "files" => FilesTitle(entry),
        _ => entry.Title,
    };

    private static string FilesTitle(NoticeEntry entry)
    {
        var first = entry.Refs.TryGetValue("count", out var value) && int.TryParse(value, out var count) ? Math.Max(2, count) : 2;
        var files = (long)first + entry.Steps.Count(step => step.What == Joined);
        return files >= 49 ? "Many files saved" : $"{files} files saved";
    }

    internal static string Words(NoticeStep step, string kind) =>
        (kind == "update" ? NoticeUpdates.Words(step) : null) ?? StepWords.Sentence(step, kind);

    internal static HistoryStatus? NoticeStatus(NoticeEntry entry) =>
        entry.OutcomeStep is { } step ? new(Words(step, entry.Kind), Glyph(step), step.What == RunFailed) : null;

    internal static HistoryStatus? MessageStatusFor(AppModel model, RecentItem message)
    {
        var next = message.Read ? null : model.Popups.SnoozedUntil(message.TopicId, message.Id);
        var visible = model.Popups.IsShowing(message.TopicId, message.Id);
        return MessageStatus.Decision(message.Steps, message.Read, next, visible) is { } decision
            ? new(decision.Status.Text, Glyph(decision.Step), decision.Status.Kind == MessageStatusKind.Failed) : null;
    }

    internal static string Glyph(NoticeStep? step) => step?.What switch
    {
        null or Snoozed => PDGlyph.Moon,
        RunFailed => PDGlyph.Warning,
        RunStarted => PDGlyph.Gears,
        TimedOut or Closed or Interrupted => PDGlyph.Clock,
        NotShown => PDGlyph.BellOff,
        Acted => PDGlyph.Check,
        Dismissed => PDGlyph.Close,
        _ => PDGlyph.Bell,
    };

    internal static string NoticeGlyph(string kind) => kind switch
    {
        "away" => PDGlyph.Moon, "flood" => PDGlyph.Inbox, "files" => PDGlyph.Folder,
        "server" => PDGlyph.Warning, "history" => PDGlyph.Clock, "update" => PDGlyph.Download,
        _ => PDGlyph.Bell,
    };

    internal static PopupContent.Button[] SenderButtons(PopupContent content) => content.ForList().Buttons
        .Where(button => button.Action is Core.PopupAction.ShowPopup || button.Id.StartsWith("ntfy-", StringComparison.Ordinal)
            || button.Id is "rule-button").ToArray();

    internal static FrameworkElement? Buttons(AppModel model, RecentItem message)
    {
        var content = model.MessagePopup(message).ForList();
        var buttons = SenderButtons(content);
        return buttons.Length == 0 ? null : Popups.ListButtons(content, buttons, model.PerformListAction);
    }

    internal static PDRow NoticeRow(AppModel model, NoticeEntry entry, bool open, bool panel, Action toggle,
        Action<Guid> choose, Action delete, HistoryRowTail tail)
    {
        var source = "From NtfyBar";
        if (TopicOf(entry) is { } topic && model.Engine.Config.Topic(topic) is { } config)
            source += " · " + config.DisplayLabel;
        var title = Title(entry);
        var at = entry.LastShown!.Value.LocalDateTime;
        var when = panel ? at.ToString("t") : $"{at:d MMM yyyy} at {at:t}";
        IEnumerable<PDMenuEntry?> Menu() => [new("Delete from History", delete, Glyph: PDGlyph.Delete)];
        var button = NoticeButton(model, entry, choose);
        var more = PDMenu.Button(Menu, "More");
        var row = new PDRow(new PDSign(PDRole.Quiet, NoticeGlyph(entry.Kind)), title, strong: false, over: source, when: when,
            line: V(3, entry.Text is { Length: > 0 } text ? Said(text, PDFont.Body, wrap: true) : null, tail.StatusBox),
            details: open ? V(6, Fill(button is null ? new PDFlow(6) : new PDFlow(6, button), right: more), tail.TimelineBox) : null,
            actions: open || button is null ? null : [button], trailing: open ? null : more)
        {
            Key = entry.Id, Tag = entry.Id, Toggle = toggle, Menu = Menu, Focusable = !panel,
        };
        if (!panel) Flat(row);
        tail.Name = string.Join(", ", new[] { source, title, entry.Text, when }.Where(word => !string.IsNullOrEmpty(word)));
        return row;
    }

    /// <summary>A row of the History window: lines between the rows, no card of its own.</summary>
    internal static void Flat(PDRow row)
    {
        row.CornerRadius = new CornerRadius(0);
        row.Resources[PDColor.Stroke] = System.Windows.Media.Brushes.Transparent;
        row.Color(Border.BackgroundProperty, PDColor.Window);
    }

    internal static string? ButtonKey(AppModel model, NoticeEntry entry)
    {
        if ((entry.Kind is "away" or "flood") && TopicOf(entry) is { } topic && model.Engine.Config.Topic(topic) is not null) return "messages";
        if (entry.Kind == "files" && model.IsNoticeFolder(entry, model.Engine.Config.DownloadDir)) return "folder";
        if (entry.Kind == "server") return "servers";
        if (entry is { Kind: "history", Title: "A shortcut needs a topic" }) return "shortcuts";
        if (entry.Kind == "update") return NoticeUpdates.Live(entry, model.Kit.Updater).Buttons?.FirstOrDefault()?.Stamp;
        return null;
    }

    private static PDButton? NoticeButton(AppModel model, NoticeEntry entry, Action<Guid> choose) => entry.Kind switch
    {
        "away" or "flood" when ButtonKey(model, entry) is not null && TopicOf(entry) is { } id =>
            new("Show Messages", () => { model.RecordNoticeAction(entry.Id, "opened"); choose(id); }, "Show messages from this topic", small: true),
        "files" when ButtonKey(model, entry) is not null =>
            new("Open Folder", () => model.OpenNoticeFolder(entry), "Open the download folder", small: true),
        "server" or "history" when ButtonKey(model, entry) is not null =>
            new("Open Settings", () =>
            {
                model.ShowSettings(entry.Kind == "server" ? "Servers" : "Topics", entry.Kind == "history" ? "Shortcuts" : "");
                model.RecordNoticeAction(entry.Id, "opened");
            }, "Open the related settings", small: true),
        "update" when NoticeUpdates.Live(entry, model.Kit.Updater).Buttons?.FirstOrDefault() is { } update =>
            new(update.Title, () =>
            {
                var live = NoticeUpdates.Live(entry, model.Kit.Updater).Buttons?.FirstOrDefault();
                if (live?.Stamp == update.Stamp) live?.Run?.Invoke();
            }, update.Tip, small: true),
        _ => null,
    };
}

internal sealed record HistoryStatus(string Text, string Glyph, bool Failed);

/// <summary>Update a timeline and its spoken summary without replacing the message text or its buttons.</summary>
internal sealed class HistoryRowTail
{
    internal ContentControl StatusBox { get; } = new() { Visibility = Visibility.Collapsed, Focusable = false, FlowDirection = FlowDirection.LeftToRight };
    internal ContentControl TimelineBox { get; } = new() { Visibility = Visibility.Collapsed, Focusable = false, FlowDirection = FlowDirection.LeftToRight };
    internal string Name { get; set; } = "";
    private HistoryStatus? _status;
    private IReadOnlyList<NoticeStep> _steps = [];

    internal void Update(PDRow row, HistoryStatus? status, IReadOnlyList<NoticeStep> steps, bool open, string kind = "")
    {
        if (!Equals(_status, status))
        {
            _status = status;
            StatusBox.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
            var ink = status?.Failed == true ? PDColor.RoleInk(PDRole.Fix) : PDColor.SecondaryInk;
            StatusBox.Content = status is null ? null : H(5, Icon(status.Glyph, 11, ink), Said(status.Text, PDFont.Meta, ink));
        }
        if (open && !_steps.SequenceEqual(steps))
        {
            _steps = steps;
            TimelineBox.Visibility = steps.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (steps.Count == 0) TimelineBox.Content = null;
            else
            {
                var box = Box(V(7, Text("What happened to it", PDFont.BodyStrong),
                    new NoticeTimeline(new() { Kind = kind, Title = "", Steps = steps }, step => HistoryItem.Words(step, kind))),
                    PDColor.Soft, PDRadius.Card);
                box.Padding = new Thickness(8);
                TimelineBox.Content = box;
            }
        }
        row.Named(status is null ? Name : $"{Name}, {status.Text}");
    }
}

internal sealed class HistoryRows
{
    private readonly Dictionary<object, (object Stamp, PDRow Row, HistoryRowTail Tail)> _rows = [];

    internal PDRow Row(object key, object stamp, Func<HistoryRowTail, PDRow> make, Action<PDRow, HistoryRowTail> update)
    {
        if (!_rows.TryGetValue(key, out var current) || !Equals(current.Stamp, stamp))
        {
            var tail = new HistoryRowTail();
            var old = current.Row;
            current = (stamp, make(tail), tail);
            _rows[key] = current;
            if (old?.IsKeyboardFocusWithin == true)
                current.Row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => current.Row.Focus());
        }
        update(current.Row, current.Tail);
        return current.Row;
    }

    internal void Set(Panel panel, IReadOnlyList<UIElement> elements, ScrollViewer? scroll)
    {
        var keep = elements.ToHashSet();
        foreach (var key in _rows.Where(pair => !keep.Contains(pair.Value.Row)).Select(pair => pair.Key).ToArray())
            _rows.Remove(key);
        var anchor = scroll is null || panel.Children.Count == 0 ? null : FirstVisible(panel, scroll);
        var altered = false;
        for (var i = panel.Children.Count - 1; i >= 0; i--)
        {
            if (keep.Contains(panel.Children[i])) continue;
            panel.Children.RemoveAt(i);
            altered = true;
        }
        for (var i = 0; i < elements.Count; i++)
        {
            if (i < panel.Children.Count && ReferenceEquals(panel.Children[i], elements[i])) continue;
            var element = elements[i];
            panel.Children.Remove(element);
            panel.Children.Insert(i, element);
            altered = true;
        }
        if (altered && anchor is { } before && keep.Contains(before.Row) && scroll is not null)
            panel.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (before.Row.IsDescendantOf(scroll))
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset
                        + before.Row.TransformToAncestor(scroll).Transform(new()).Y - before.Offset);
            });
    }

    private static (PDRow Row, double Offset)? FirstVisible(Panel panel, ScrollViewer scroll)
    {
        foreach (var row in panel.Children.OfType<PDRow>())
        {
            if (!row.IsDescendantOf(scroll)) continue;
            var end = row.TransformToAncestor(scroll).Transform(new Point(0, row.ActualHeight)).Y;
            if (end > 0) return (row, end - row.ActualHeight);
        }
        return null;
    }
}
