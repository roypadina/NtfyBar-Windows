using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class HistoryWindow : PDWindow
{
    public const double Width0 = 640, Height0 = 520;

    public HistoryWindow(AppModel model) : base("NtfyBar History", new HistoryView(model), Width0, Height0)
    {
        View = (HistoryView)Content;
        Closed += (_, _) => View.Closed();
    }

    public HistoryView View { get; }
}

internal sealed class HistoryView : DockPanel
{
    private const int PageSize = 200;
    private readonly AppModel _model;
    private readonly ComboBox _topics = new() { Width = 136 };
    private readonly PDSearch _search;
    private readonly PDButton _mark, _clear, _more;
    private readonly PDStack _rows = V(0);
    private readonly HistoryRows _views = new();
    private readonly Dictionary<object, UIElement> _rules = [];
    private readonly DispatcherTimer _click = new();
    private object? _pendingClick, _cursor, _open;
    private Guid? _pendingNotice;
    private List<HistoryItem> _items = [];
    private readonly TextBlock _clearProblem = Text("History could not be cleared.", PDFont.Small, PDColor.RoleInk(PDRole.Fix), wrap: true)
        .Margin(12, 8, 12, 8);
    private bool _clearing, _closed;
    private readonly ContentControl _main = new(), _footer = new();
    private readonly TextBlock _historyNotice = Text("", PDFont.Small, PDColor.SecondaryInk, wrap: true).Margin(12, 8, 12, 8);
    private readonly PDScroll _scroll;
    private (Guid Id, string Label)[] _choices = [];
    private Guid? _topic;
    private int _limit = PageSize;
    private bool _choosing;

    public HistoryView(AppModel model)
    {
        _model = model;
        _topics.Named("Topic");
        _topics.SelectionChanged += (_, _) =>
        {
            if (_choosing) return;
            _topic = (_topics.SelectedItem as ComboBoxItem)?.Tag as Guid?;
            Reset();
        };
        _rows.Named("History messages");
        _rows.Focusable = true;
        _rows.GotKeyboardFocus += FocusMoved;
        _click.Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime);
        _click.Tick += (_, _) =>
        {
            _click.Stop();
            var key = _pendingClick;
            _pendingClick = null;
            if (key is not null) Toggle(key);
        };
        _search = new PDSearch("Search titles and messages", _ => Reset(), "Search titles and messages", "Clear the search") { Next = _rows };
        _mark = new PDButton("Mark All Read", () => model.MarkRead(new()), "Nothing counts as unread any more");
        _clear = new PDButton("Clear…", ConfirmClear, "Delete history from this PC");
        _more = new PDButton("Load More", LoadMore, "Show 200 older messages") { HorizontalAlignment = HorizontalAlignment.Center };

        var bar = new Border
        {
            Child = Fill(_search, left: H(8, Text("Topic", PDFont.Body), _topics).Margin(0, 0, 12),
                right: H(8, _mark, _clear).Margin(12)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 10, 12, 10),
        }.Color(Border.BorderBrushProperty, PDColor.Stroke);
        _scroll = new PDScroll(V(10, _rows, _more).Margin(8, 7, 18, 12));
        _scroll.SetResourceReference(StyleProperty, typeof(ScrollViewer));
        SetDock(bar, Dock.Top);
        SetDock(_footer, Dock.Bottom);
        SetDock(_historyNotice, Dock.Bottom);
        SetDock(_clearProblem, Dock.Bottom);
        _clearProblem.Visibility = Visibility.Collapsed;
        _historyNotice.TextTrimming = TextTrimming.None;
        Children.Add(bar);
        Children.Add(_footer);
        Children.Add(_historyNotice);
        Children.Add(_clearProblem);
        Children.Add(_main);
        PreviewKeyDown += OnKey;
        _model.Changed += Refresh;
        _model.HistoryPresentation += Refresh;
        _model.Undo.Changed += DrawUndo;
        Refresh();
        DrawUndo();
    }

    private Engine Engine => _model.Engine;
    private HistoryFilter Filter => new(_topic, Text: _search.Value.Trim());

    internal void Closed()
    {
        _closed = true;
        _click.Stop();
        _model.Changed -= Refresh;
        _model.HistoryPresentation -= Refresh;
        _model.Undo.Changed -= DrawUndo;
    }

    internal void Reveal(RecentItem item)
    {
        _topic = item.TopicId;
        _search.Value = "";
        _limit = PageSize;
        // Find the position in the same ordering as the list, including ids in the same second.
        var rows = Engine.History.Page(Filter, limit: Engine.History.Count(item.TopicId));
        var at = rows.ToList().FindIndex(r => r.Key == item.Key);
        if (at < 0) { Reset(); return; }
        _limit = (at / PageSize + 1) * PageSize;
        Refresh();
        Dispatcher.BeginInvoke(() =>
        {
            Select(item.Key);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void LoadMore()
    {
        _limit += PageSize;
        Refresh();
    }

    internal void OpenMessage(RecentItem item)
    {
        _open = item.Key;
        Refresh();
    }

    internal void RevealNotice(Guid id)
    {
        _topic = null;
        _search.Value = "";
        _pendingNotice = id;
        OpenNoticeWhenLoaded();
    }

    private void OpenNoticeWhenLoaded()
    {
        if (_pendingNotice is not { } noticeId || _model.Notices.Entries.FirstOrDefault(entry => entry.Id == noticeId) is not { LastShown: { } at })
            return;
        _pendingNotice = null;
        var messages = Engine.History.Page(Filter, limit: Engine.History.Count(_topic));
        var newer = messages.TakeWhile(message => message.Date >= at).Count();
        _limit = (newer / PageSize + 1) * PageSize;
        _open = noticeId;
        Refresh();
        Dispatcher.BeginInvoke(() => Select(noticeId), DispatcherPriority.Loaded);
    }

    internal (Guid? TopicId, string Title, string Text) ClearPrompt => _topic is { } id
        ? (id, "Clear this topic's history?", $"All messages in “{Engine.Config.Topic(id)?.DisplayLabel}” and NtfyBar notices for that topic are deleted from this PC. This can't be undone.")
        : (null, "Clear all history?", "Messages from every topic and NtfyBar's own notices are deleted from this PC. This can't be undone.");

    internal async void ClearHistory(Guid? topic)
    {
        if (_clearing) return;
        _clearing = true;
        _clearProblem.Visibility = Visibility.Collapsed;
        var clear = Engine.ClearHistoryAsync(topic);
        Refresh();
        var cleared = await clear;
        _clearing = false;
        if (_closed) return;
        _clearProblem.Visibility = cleared ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    private void ConfirmClear()
    {
        if (Window.GetWindow(this) is not { } owner) return;
        // A file reload can change the selection while the confirmation dialog is open.
        var (topic, title, text) = ClearPrompt;
        if (MessageBox.Show(owner, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            ClearHistory(topic);
    }

    private void Reset()
    {
        _limit = PageSize;
        _open = _cursor = _pendingClick = null;
        _scroll.ScrollToTop();
        Refresh();
    }

    private void Refresh()
    {
        var note = _model.NewHistoryNote;
        _historyNotice.Text = note is null ? "" : $"{note.Title}. {note.Body}";
        _historyNotice.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        var choices = Engine.Config.Topics.Select(t => (t.Id, t.DisplayLabel)).ToArray();
        if (_topic is { } id && !choices.Any(choice => choice.Id == id)) _topic = null;
        if (!_choices.SequenceEqual(choices) || _topics.Items.Count == 0 || !Equals((_topics.SelectedItem as ComboBoxItem)?.Tag, _topic))
        {
            _choices = choices;
            _choosing = true;
            _topics.Items.Clear();
            _topics.Items.Add(new ComboBoxItem { Content = "All topics" });
            foreach (var (key, label) in choices) _topics.Items.Add(new ComboBoxItem { Tag = key, Content = label });
            _topics.SelectedIndex = _topic is { } chosen ? Array.FindIndex(choices, choice => choice.Id == chosen) + 1 : 0;
            _choosing = false;
        }

        if (_pendingNotice is not null) OpenNoticeWhenLoaded();
        var filter = Filter;
        var page = Engine.History.Page(filter, limit: _limit + 1);
        var messages = page.Take(_limit).ToArray();
        var hasMore = page.Count > _limit;
        var old = _items;
        _items = HistoryItem.Merge(messages, _model.Notices.Entries, hasMore ? messages.LastOrDefault()?.Date : null,
            filter, Engine.Config, inPanel: false);
        if (_open is { } open && !_items.Any(item => Equals(item.Key, open))) _open = null;
        if (_cursor is { } cursor && !_items.Any(item => Equals(item.Key, cursor)))
        {
            var at = old.FindIndex(item => Equals(item.Key, cursor));
            _cursor = _items.Count == 0 ? null : _items[Math.Clamp(at, 0, _items.Count - 1)].Key;
        }
        _mark.IsEnabled = Engine.UnreadCount > 0;
        _clear.IsEnabled = !_clearing && (Engine.History.Count(_topic) > 0
            || _model.Notices.Entries.Any(entry => _topic is null || HistoryItem.TopicOf(entry) == _topic));
        _more.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        var list = new List<UIElement>();
        var keys = new HashSet<object>();
        foreach (var item in _items)
        {
            var isOpen = Equals(_open, item.Key);
            if (list.Count > 0)
            {
                keys.Add(item.Key);
                if (!_rules.TryGetValue(item.Key, out var line)) _rules[item.Key] = line = Hairline().Margin(56, 0, 11);
                list.Add(line);
            }
            if (item.Message is { } message)
            {
                var label = _model.Label(message.Message);
                var muted = Engine.Config.Topic(message.TopicId)?.IsMuted(DateTimeOffset.Now) == true;
                var stamp = (message, message.Read, message.Body, message.Path, isOpen, label, muted,
                    Engine.Config.Publish.Title, Engine.Config.Topic(message.TopicId)?.Popup);
                list.Add(_views.Row(item.Key, stamp, tail => Row(message, isOpen, label, muted, tail), (row, tail) =>
                {
                    PaintSelection(row, item.Key);
                    tail.Update(row, isOpen ? null : HistoryItem.MessageStatusFor(_model, message), message.Steps, isOpen);
                }));
            }
            else if (item.Notice is { } entry)
            {
                var topic = HistoryItem.TopicOf(entry);
                var stamp = (isOpen, HistoryItem.Title(entry), item.Date, entry.Text, HistoryItem.ButtonKey(_model, entry),
                    topic is { } scopedId ? Engine.Config.Topic(scopedId)?.DisplayLabel : null);
                list.Add(_views.Row(item.Key, stamp, tail => HistoryItem.NoticeRow(_model, entry, isOpen, panel: false,
                    () => QueueToggle(item.Key), ChooseTopic, () => Delete(item.Key), tail), (row, tail) =>
                {
                    PaintSelection(row, item.Key);
                    tail.Update(row, isOpen ? null : HistoryItem.NoticeStatus(entry), entry.Steps, isOpen, entry.Kind);
                }));
            }
        }
        foreach (var key in _rules.Keys.Where(key => !keys.Contains(key)).ToArray()) _rules.Remove(key);
        _views.Set(_rows, list, _scroll);
        if (_items.Count > 0)
        {
            if (!ReferenceEquals(_main.Content, _scroll)) _main.Content = _scroll;
        }
        else
        {
            _main.Content = filter.Text.Length == 0
                ? new PDEmpty("No messages yet", "Messages from your topics will show up here.", PDGlyph.Inbox, PDRole.News)
                : new PDEmpty("No matches", "Try a different search or topic.", PDGlyph.Search, PDRole.Quiet);
        }
    }

    private void PaintSelection(PDRow row, object key)
    {
        var selected = Equals(_cursor, key);
        if (row.Selected != selected) row.Selected = selected;
    }

    private PDRow Row(RecentItem item, bool open, string label, bool muted, HistoryRowTail tail)
    {
        var sender = Engine.Config.Publish.Title;
        var over = label + (item.Sent ? " · sent from here" : "") + (muted ? " · topic muted" : "") + (item.IsCatchUp ? " · while away" : "");
        var title = (item.Emoji.Length > 0 ? item.Emoji + " " : "") + (item.DisplayTitle(sender) ?? label);
        var date = item.Date.LocalDateTime;
        var when = $"{date:d MMM yyyy} at {date:t}";
        var body = item.HasOnlySenderName(sender) || item.Body.Length > 0 ? item.DisplayBody(sender) : item.Ntfy.Attachment?.Name ?? "";
        var line = V(3, body.Length == 0 ? null : PopupDetails.MessageText(body, item.Body.Length > 0 && item.Ntfy.IsMarkdown,
            selectable: open, linkAction: button => _model.OpenListLink(item, button)), tail.StatusBox);
        var row = new PDRow(RecentPanel.Sign(item), title, strong: !item.Read, over: over, when: when, isNew: !item.Read, line: line,
            details: open ? V(6, MessageActions(item), HistoryItem.Buttons(_model, item), tail.TimelineBox) : null)
        {
            Key = item.Key, Focusable = true,
            Toggle = () => QueueToggle(item.Key),
            Launch = () => Launch(item),
            Menu = () => _model.MessageMenu(item, Filter, inPanel: false, async () => await _model.CopyAsync(item), () => Delete(item.Key, item)),
            CornerRadius = new CornerRadius(0),
        };
        row.Resources[PDColor.Stroke] = Brushes.Transparent;
        row.Color(Border.BackgroundProperty, PDColor.Window);
        tail.Name = string.Join(", ", new[] { item.Read ? "" : "Unread", item.Sent ? "" : $"{PopupContent.PriorityInfo(item.Priority).Word} priority",
            over, title, body, when }.Where(s => s.Length > 0));
        return row;
    }

    private UIElement MessageActions(RecentItem item)
    {
        var actions = new PDFlow(6);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File || item.Link is not null)
            actions.Children.Add(new PDButton("Open", () => _model.Open(item), "Open this message", small: true));
        if (item.Message.Kind != ClipKind.ExpiredAttachment)
            actions.Children.Add(new PDButton("Copy", async () => await _model.CopyAsync(item), "Copy this message", small: true));
        if (!item.Sent)
        {
            actions.Children.Add(new PDButton(item.Read ? "Mark Unread" : "Mark Read", () => _model.SetRead(item, !item.Read), "Change whether this message counts as unread", small: true));
            actions.Children.Add(_model.SnoozeButton(item));
        }
        return actions;
    }

    private void QueueToggle(object key)
    {
        Select(key);
        _pendingClick = key;
        _click.Stop();
        _click.Start();
    }

    private void Launch(RecentItem item)
    {
        _click.Stop();
        _pendingClick = null;
        if (Equals(_open, item.Key)) _open = null;
        _model.SetRead(item, true);
        _model.ShowRecent(item);
        Refresh();
    }

    private void Toggle(object key)
    {
        _cursor = key;
        _open = Equals(_open, key) ? null : key;
        if (_open is HistoryKey message && Engine.History.Find(message.TopicId, message.Id) is { } item) _model.SetRead(item, true);
        Refresh();
    }

    private void ChooseTopic(Guid id)
    {
        _topic = id;
        _search.Value = "";
        Reset();
    }

    private void Select(object key)
    {
        MoveCursor(key);
        foreach (var row in _rows.Children.OfType<PDRow>())
        {
            if (!row.Selected) continue;
            row.Focus();
            row.BringIntoView();
        }
    }

    /// <summary>A click that still waits for its second half must not move the selection back.</summary>
    private void MoveCursor(object key)
    {
        _click.Stop();
        _pendingClick = null;
        _cursor = key;
        foreach (var row in _rows.Children.OfType<PDRow>()) PaintSelection(row, row.Key!);
    }

    private void FocusMoved(object sender, KeyboardFocusChangedEventArgs e)
    {
        foreach (var row in _rows.Children.OfType<PDRow>())
            if (row.IsKeyboardFocusWithin && !Equals(row.Key, _cursor)) { MoveCursor(row.Key!); return; }
    }

    private void Delete(object key, RecentItem? expected = null)
    {
        var item = _items.FirstOrDefault(item => Equals(item.Key, key));
        if (item?.Message is { } message) _model.Delete(expected ?? message);
        else if (item?.Notice is { } entry) _model.Notices.Delete(entry, _model.Undo);
        Refresh();
        if (_cursor is { } cursor) Select(cursor);
    }

    private void DrawUndo()
    {
        _footer.Content = _model.Undo.Current is { } offer ? new Border
        {
            Child = new PDUndo(offer.Text, offer.Tip, _model.Undo.Undo),
            Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(0, 1, 0, 0),
        }.Color(Border.BorderBrushProperty, PDColor.Stroke) : null;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == Key.F) { e.Handled = true; _search.Focus(); return; }
        if (ctrl && e.Key == Key.Z && _model.Undo.Current is not null && Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            _model.Undo.Undo();
            return;
        }
        if (!_rows.IsKeyboardFocusWithin || Keyboard.FocusedElement is TextBox or RichTextBox) return;
        var current = _items.FindIndex(item => Equals(item.Key, _cursor));
        var selected = current >= 0 ? _items[current] : null;
        if (e.Key == Key.C && selected?.Message is { } copy && (ctrl || Keyboard.Modifiers == ModifierKeys.None))
        {
            e.Handled = true;
            _ = _model.CopyAsync(copy);
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || _items.Count == 0 ||
            (Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase && e.Key is (Key.Enter or Key.Space))) return;
        switch (e.Key)
        {
            case Key.Up or Key.Down:
                var next = current < 0 ? 0 : Math.Clamp(current + (e.Key == Key.Up ? -1 : 1), 0, _items.Count - 1);
                Select(_items[next].Key);
                break;
            case Key.Enter when selected?.Message is { } linked && _model.OpenListReturn(linked): break;
            case Key.Enter or Key.Space when selected is not null: Toggle(selected.Key); break;
            case Key.Delete when selected is not null: Delete(selected.Key); break;
            case Key.R when selected?.Message is { Sent: false } message: _model.SetRead(message, !message.Read); break;
            default: return;
        }
        e.Handled = true;
    }
}
