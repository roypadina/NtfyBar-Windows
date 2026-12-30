using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private readonly PDRows _rows = new(gap: 0);
    private readonly ContentControl _main = new(), _footer = new();
    private readonly TextBlock _historyNotice = Text("", PDFont.Small, PDColor.SecondaryInk, wrap: true).Margin(12, 8, 12, 8);
    private readonly PDScroll _scroll;
    private (Guid Id, string Label)[] _choices = [];
    private Guid? _topic;
    private RecentItem[] _messages = [];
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
        _historyNotice.TextTrimming = TextTrimming.None;
        Children.Add(bar);
        Children.Add(_footer);
        Children.Add(_historyNotice);
        Children.Add(_main);
        PreviewKeyDown += OnKey;
        _model.Changed += Refresh;
        _model.Undo.Changed += DrawUndo;
        Refresh();
        DrawUndo();
    }

    private Engine Engine => _model.Engine;
    private HistoryFilter Filter => new(_topic, Text: _search.Value.Trim());

    internal void Closed()
    {
        _model.Changed -= Refresh;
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
            _rows.Focus();
            _rows.Select(item.Key);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void LoadMore()
    {
        _limit += PageSize;
        Refresh();
    }

    internal (Guid? TopicId, string Title, string Text) ClearPrompt => _topic is { } id
        ? (id, "Clear this topic's history?", $"All messages in “{Engine.Config.Topic(id)?.DisplayLabel}” are deleted from this PC. This can't be undone.")
        : (null, "Clear all history?", "Messages from every topic are deleted from this PC. This can't be undone.");

    internal void ClearHistory(Guid? topic)
    {
        _model.Undo.Clear();
        Engine.ClearHistory(topic);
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

        var filter = Filter;
        var page = Engine.History.Page(filter, limit: _limit + 1);
        _messages = page.Take(_limit).ToArray();
        _mark.IsEnabled = Engine.UnreadCount > 0;
        _clear.IsEnabled = Engine.History.Count(_topic) > 0;
        _more.Visibility = page.Count > _limit ? Visibility.Visible : Visibility.Collapsed;
        var list = new List<UIElement>();
        foreach (var item in _messages)
        {
            if (list.Count > 0) list.Add(Hairline().Margin(56, 0, 11));
            list.Add(Row(item, filter));
        }
        _rows.Set(list);
        _main.Content = _messages.Length > 0 ? _scroll
            : filter.Text.Length == 0
                ? new PDEmpty("No messages yet", "Messages from your topics will show up here.", PDGlyph.Inbox, PDRole.News)
                : new PDEmpty("No matches", "Try a different search or topic.", PDGlyph.Search, PDRole.Quiet);
    }

    private PDRow Row(RecentItem item, HistoryFilter filter)
    {
        var topic = Engine.Config.Topic(item.TopicId);
        var muted = topic?.IsMuted(DateTimeOffset.Now) == true;
        var label = _model.Label(item.Message);
        var sender = Engine.Config.Publish.Title;
        var over = label + (item.Sent ? " · sent from here" : "") + (muted ? " · topic muted" : "") + (item.IsCatchUp ? " · while away" : "");
        var title = (item.Emoji.Length > 0 ? item.Emoji + " " : "") + (item.DisplayTitle(sender) ?? label);
        var date = item.Date.LocalDateTime;
        var when = $"{date:d MMM yyyy} at {date:t}";
        var body = item.HasOnlySenderName(sender) || item.Body.Length > 0 ? item.DisplayBody(sender) : item.Ntfy.Attachment?.Name ?? "";
        var row = new PDRow(RecentPanel.Sign(item), title, strong: !item.Read, over: over, when: when, isNew: !item.Read,
            line: body.Length == 0 ? null : PopupDetails.MessageText(body, item.Body.Length > 0 && item.Ntfy.IsMarkdown))
        {
            Key = item.Key,
            Launch = () => _model.ShowRecent(item),
            Menu = () => _model.MessageMenu(item, filter, inPanel: false, async () => await _model.CopyAsync(item), () => _model.Delete(item)),
            CornerRadius = new CornerRadius(0),
        };
        row.Resources[PDColor.Stroke] = Brushes.Transparent;
        row.Color(Border.BackgroundProperty, PDColor.Window);

        return row.Named(string.Join(", ", new[] { item.Read ? "" : "Unread", item.Sent ? "" : $"{PopupContent.PriorityInfo(item.Priority).Word} priority",
            over, title, body, when }.Where(s => s.Length > 0)));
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
        if (!_rows.IsKeyboardFocusWithin) return;
        var key = _rows.Selected.FirstOrDefault();
        if (_messages.FirstOrDefault(item => Equals(item.Key, key)) is not { } selected) return;
        if (e.Key == Key.C && (ctrl || Keyboard.Modifiers == ModifierKeys.None))
        {
            e.Handled = true;
            _ = _model.CopyAsync(selected);
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Delete: _model.Delete(selected); break;
            case Key.R when !selected.Sent: Engine.History.SetRead([selected], !selected.Read); break;
            default: return;
        }
        e.Handled = true;
    }
}
