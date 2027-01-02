using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>What a click on the bell shows: how things are, the filters, the messages by day, and the ways out. The Mac app's panel.</summary>
internal sealed class RecentPanel : DockPanel
{
    public const double Width0 = 430, Height0 = 724;
    private const int Page = 50;

    private readonly AppModel _model;
    private readonly ContentControl _footer = new() { Focusable = false };
    private readonly PDStack _bar = V(7), _list = V(6);
    private readonly PDPanelList _body;
    private readonly PDSearch _search;
    private readonly Border _filters = new();
    private readonly PDLater _statusGone;
    private bool _hasMore;
    private bool _unreadOnly;
    private Guid? _topic;
    private object? _open, _cursor;
    private HistoryKey? _copied;
    private readonly HistoryRows _rows = new();
    private readonly Dictionary<DateTime, (int Unread, HistoryFilter Scope, UIElement Heading)> _headings = [];
    private int _shown = Page;
    private (string Text, bool? Ok)? _status;
    private List<HistoryItem> _items = [];

    public RecentPanel(AppModel model)
    {
        _model = model;
        Focusable = true;
        FocusVisualStyle = null;
        _statusGone = new PDLater(TimeSpan.FromSeconds(4), () => { _status = null; Footer(); });

        _search = new PDSearch("Search titles and messages", _ => { ResetPage(); MarkButton(); Fill(); }, "Search titles and messages", "Clear the search");

        _list.Margin = new Thickness(14, 0, 14, 14);
        _body = new PDPanelList(_list) { Bar = new Border { Child = _bar, Padding = new Thickness(14, 9, 14, 7) } };
        _body.Children.OfType<PDScroll>().Single().SetResourceReference(StyleProperty, typeof(ScrollViewer));
        _body.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not PDScroll || !_hasMore || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 200) return;
            Dispatcher.BeginInvoke(() => { if (_hasMore) LoadMore(); });
        }));
        var foot = new Border { Child = _footer, Padding = new Thickness(14, 8, 14, 8), BorderThickness = new Thickness(0, 1, 0, 0) }.Color(Border.BorderBrushProperty, PDColor.Stroke);
        SetDock(foot, Dock.Bottom);
        Children.Add(foot);
        Children.Add(_body);
        _model.Changed += Refresh;
        _model.HistoryPresentation += Fill;
        _model.Undo.Changed += Footer;
        Refresh();
    }

    private readonly Border _mark = new();

    public void Closed()
    {
        _model.Changed -= Refresh;
        _model.HistoryPresentation -= Fill;
        _model.Undo.Changed -= Footer;
        _statusGone.Stop();
    }

    /// <summary>For pictures: a message open, a filter, a search.</summary>
    internal void Show(string? open = null, bool unreadOnly = false, Guid? topic = null, string search = "")
    {
        (_unreadOnly, _topic, _search.Value) = (unreadOnly, topic, search);
        _open = open is null ? null : Engine.History.Find(open)?.Key;
        if (_open is null && Guid.TryParse(open, out var notice)) _open = notice;
        Refresh();
    }

    private Engine Engine => _model.Engine;
    private bool Filtered => _unreadOnly || _topic is not null || _search.Value.Trim().Length > 0;

    private void Refresh()
    {
        if (_topic is { } t && Engine.Config.Topic(t)?.InPanel != true) { _topic = null; ResetPage(); }
        Header();
        Bar();
        Fill();
        Footer();
    }

    // ---- Header, banners, filters ----

    private void Header()
    {
        var unread = Engine.PanelUnread;
        var total = unread.Sum(c => c.Count);
        var counts = new[]
        {
            new PDCount(PDRole.Fix, unread.Where(i => i.Priority == 5).Sum(i => i.Count), "urgent"),
            new PDCount(PDRole.Turn, unread.Where(i => i.Priority == 4).Sum(i => i.Count), "high"),
            new PDCount(PDRole.News, unread.Where(i => i.Priority < 4).Sum(i => i.Count), "other"),
        }.Where(c => c.Count > 0).ToList();
        var status = StatusSummary.Connection(Engine.Config, Engine.StreamStates);
        _body.Header = new PDHeader(total > 0 ? $"{total} unread message{(total == 1 ? "" : "s")}" : Engine.History.Count() == 0 ? "No messages yet" : "All read",
            counts, status.Problem == StatusSummary.Problem.Settings ? "Not connected" : status.Text, status.Problem is not null,
            () => Engine.ReconnectAll(), "Reconnect now (Ctrl+R)", _model.TrayMenu,
            string.Join(" · ", counts.Select(c => $"{c.Count} {c.Words}")));
    }

    private void Bar()
    {
        // The search box stays the same one: it may hold the caret.
        _filters.Child = null;
        if (_search.Parent is Panel old) old.Children.Remove(_search);
        _bar.Children.Clear();
        var now = DateTimeOffset.Now;
        if (StatusSummary.Paused(Engine.Config, now) is { } paused)
            _bar.Children.Add(new PDBanner($"{paused}. Messages still come in here.", PDGlyph.BellOff, PDRole.Waiting,
                new PDButton("Resume", () => _model.Pause(null), "Show notifications and popups again", small: true)));
        if (_model.UnplacedShortcutNote is { } note)
            _bar.Children.Add(new PDBanner($"{note.Title}. {note.Body}", PDGlyph.Clipboard, PDRole.Turn,
                H(4, new PDButton("Open Settings", () => _model.ShowSettings("Topics", "Shortcuts"), "Settings › Topics › Shortcuts", small: true),
                    PDButton.OnlyIcon(PDGlyph.Close, "Dismiss", () => _model.Try(c => c.Publish.UnplacedHotkey = null), size: 12))));
        var status = StatusSummary.Connection(Engine.Config, Engine.StreamStates);
        if (status.Problem == StatusSummary.Problem.Settings)
            _bar.Children.Add(new PDBanner(status.Text, action: new PDButton("Open Settings", () => _model.ShowSettings("Servers"), "Settings › Servers", small: true)));
        else if (status.Problem == StatusSummary.Problem.Reconnecting)
            _bar.Children.Add(new PDBanner("Connection lost. New messages come in once it is back.", PDGlyph.Offline,
                action: new PDButton("Try Now", () => Engine.ReconnectAll(), "Reconnect now (Ctrl+R)", small: true)));
        if (_topic is { } id && Engine.Config.Topic(id) is { } topic && topic.IsMuted(now))
            _bar.Children.Add(new PDBanner($"{topic.DisplayLabel} is muted {MuteTime.Words(topic.MutedUntil!.Value, now)}.", PDGlyph.BellOff, PDRole.Waiting, new PDButton("Unmute", () => _model.Mute(id, null), "Alerts and sounds for this topic again", small: true)));

        if (Engine.Config.Topics.Count == 0) return;
        MarkButton();
        if (_mark.Parent is Panel fill) fill.Children.Remove(_mark);
        _bar.Children.Add(PD.Fill(_search, right: _mark));

        var ofTopic = Engine.History.UnreadMatching(Scope with { UnreadOnly = false });
        PDChip? pick = null;
        pick = new PDChip(_topic is { } chosen ? Short(Engine.Config.Topic(chosen)!.DisplayLabel) : "All Topics", () => PDMenu.Below(pick!, TopicMenu(), right: true), "Show one topic, or all", chosen: _topic is not null, chevron: true);
        _filters.Child = PD.Fill(H(7, new PDChip("All", () => Filter(false), "Show read and unread messages", chosen: !_unreadOnly), new PDChip("Unread", () => Filter(true), "Show unread messages only", ofTopic, _unreadOnly)),
            right: pick);
        _bar.Children.Add(_filters);
    }

    // On its own: a typed search changes what it marks, and must not rebuild the box the caret is in.
    private void MarkButton()
    {
        var scope = Scope;
        var unread = Engine.History.UnreadMatching(scope);
        _mark.Child = unread == 0 ? null : new PDButton(Filtered ? $"Mark {unread} Read" : "Mark All Read", () => _model.MarkRead(scope),
            Filtered ? $"Mark all {FilterWords(scope with { UnreadOnly = true })} read" : "Mark every message here read", PDButtonKind.Tinted, small: true, glyph: PDGlyph.Check).Margin(8);
    }

    private string FilterWords(HistoryFilter scope)
    {
        var text = scope.UnreadOnly ? "unread messages" : "messages";
        if (scope.TopicId is { } id && Engine.Config.Topic(id) is { } topic) text += $" from {topic.DisplayLabel}";
        return scope.Text.Length == 0 ? text : $"{text} with “{scope.Text}”";
    }

    private static string Short(string label) => label.Length > 24 ? label[..23] + "…" : label;

    private void Filter(bool unreadOnly)
    {
        _unreadOnly = unreadOnly;
        ResetPage();
        Refresh();
    }

    private IEnumerable<PDMenuEntry?> TopicMenu()
    {
        PDMenuEntry Entry(string title, Guid? id)
        {
            var unread = Engine.History.UnreadMatching(new HistoryFilter(id) { Hidden = Engine.HiddenInPanel });
            return new(title, () => { _topic = id; ResetPage(); Refresh(); }, unread > 0 ? $"{unread}" : "", On: _topic == id);
        }
        yield return Entry("All Topics", null);
        yield return null;
        foreach (var t in Engine.Config.Topics.Where(t => t.InPanel)) yield return Entry(t.DisplayLabel, t.Id);
        yield return null;
        yield return new("Choose Topics…", () => _model.ShowSettings("General"));
    }

    // ---- The list ----

    private HistoryFilter Scope => new(_topic, _unreadOnly, _search.Value.Trim())
    {
        Hidden = Engine.HiddenInPanel,
        SearchTopicAndAttachment = true,
    };

    private void ResetPage()
    {
        (_shown, _open, _cursor) = (Page, null, null);
        if (_body is not null) _body.Offset = 0;
    }

    private void Fill()
    {
        var scope = Scope;
        var old = _items;
        var fresh = Engine.History.Page(scope, limit: _shown + 1);
        _hasMore = fresh.Count > _shown;
        var messages = fresh.Take(_shown).ToList();
        var boundary = _hasMore ? messages.LastOrDefault()?.Date : null;
        if (_open is HistoryKey open && !messages.Any(item => item.Key == open)
            && Engine.History.Find(open.TopicId, open.Id) is { Read: true } kept
            && scope.UnreadOnly && !scope.Hidden.Contains(open.TopicId))
        {
            var at = messages.FindIndex(item => item.Ntfy.Time <= kept.Ntfy.Time);
            messages.Insert(at < 0 ? messages.Count : at, kept);
        }

        _items = HistoryItem.Merge(messages, _model.Notices.Entries, boundary, scope, Engine.Config, inPanel: true);
        if (_open is { } openKey && !_items.Any(item => Equals(item.Key, openKey))) _open = null;
        if (_cursor is { } cursor && !_items.Any(item => Equals(item.Key, cursor)))
        {
            var at = old.FindIndex(item => Equals(item.Key, cursor));
            var remaining = _items.Select(item => item.Key).ToHashSet();
            _cursor = (old.Skip(at + 1).FirstOrDefault(item => remaining.Contains(item.Key))
                ?? old.Take(Math.Max(0, at)).LastOrDefault(item => remaining.Contains(item.Key)))?.Key;
        }
        Draw();
    }

    internal void LoadMore()
    {
        if (!_hasMore) return;
        _shown += Page;
        Fill();
    }

    private void ChooseTopic(Guid topic)
    {
        _topic = topic;
        _unreadOnly = false;
        _search.Value = "";
        ResetPage();
        Refresh();
    }

    private void Draw()
    {
        var elements = new List<UIElement>();
        if (_items.Count == 0) elements.Add(Empty());
        var scope = Scope;
        var activeDays = new HashSet<DateTime>();
        foreach (var day in _items.GroupBy(item => item.Date.LocalDateTime.Date))
        {
            activeDays.Add(day.Key);
            var unread = day.Count(item => item.Message is { Read: false });
            if (!_headings.TryGetValue(day.Key, out var heading) || unread != heading.Unread
                || (scope with { Hidden = heading.Scope.Hidden }) != heading.Scope || !scope.Hidden.SetEquals(heading.Scope.Hidden))
            {
                var start = new DateTimeOffset(day.Key).ToUnixTimeSeconds();
                var end = new DateTimeOffset(day.Key.AddDays(1)).ToUnixTimeSeconds();
                var title = DayTitle(day.Key, DateTime.Today);
                heading = (unread, scope, new PDHeading(title, unread == 0 ? null
                    : new PDButton("Mark Read", () => _model.MarkRead(scope, (start, end)),
                        $"Mark what is listed under {title} read", PDButtonKind.Plain, small: true).Named($"Mark Read: {title}")));
                _headings[day.Key] = heading;
            }
            elements.Add(heading.Heading);
            foreach (var item in day)
            {
                var open = Equals(_open, item.Key);
                if (item.Message is { } message)
                {
                    var stamp = (message, message.Read, message.Body, message.Path, open, _copied == message.Key,
                        _model.Label(message.Message), Engine.Config.Publish.Title, Engine.Config.Topic(message.TopicId)?.Popup);
                    elements.Add(_rows.Row(item.Key, stamp, tail => Row(message, tail), (row, tail) =>
                    {
                        PaintSelection(row, item.Key);
                        tail.Update(row, open ? null : HistoryItem.MessageStatusFor(_model, message), message.Steps, open);
                    }));
                }
                else if (item.Notice is { } notice)
                {
                    var topic = HistoryItem.TopicOf(notice);
                    var stamp = (open, HistoryItem.Title(notice), item.Date, notice.Text, HistoryItem.ButtonKey(_model, notice),
                        topic is { } id ? Engine.Config.Topic(id)?.DisplayLabel : null);
                    elements.Add(_rows.Row(item.Key, stamp, tail => HistoryItem.NoticeRow(_model, notice, open, panel: true,
                        () => Toggle(item.Key), ChooseTopic, () => Delete(item.Key), tail), (row, tail) =>
                    {
                        PaintSelection(row, item.Key);
                        tail.Update(row, open ? null : HistoryItem.NoticeStatus(notice), notice.Steps, open, notice.Kind);
                    }));
                }
            }
        }
        foreach (var key in _headings.Keys.Where(key => !activeDays.Contains(key)).ToArray()) _headings.Remove(key);
        _rows.Set(_list, elements, _body.Children.OfType<PDScroll>().FirstOrDefault());
    }

    private void PaintSelection(PDRow row, object key)
    {
        var selected = Equals(key, _cursor);
        if (row.Selected != selected) row.Selected = selected;
        row.Padding = selected ? new Thickness(9, 3, 8, 3) : new Thickness(10, 4, 9, 4);
    }

    internal static string DayTitle(DateTime day, DateTime today) =>
        day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString(day.Year == today.Year ? "dddd, d MMMM" : "d MMMM yyyy");

    private UIElement Empty()
    {
        if (Filtered)
            return new PDEmpty("Nothing to show", $"The filter shows only {FilterWords(Scope)}.", PDGlyph.Filter, PDRole.Quiet, new PDButton("Show All Messages", () =>
            {
                (_unreadOnly, _topic) = (false, null);
                _search.Value = "";
                Refresh();
            }, "Clear the filter and the search", PDButtonKind.Filled));
        if (Engine.Config.Topics.Count == 0)
            return new PDEmpty("No topics yet", "Add the ntfy topics you want to follow.", PDGlyph.Bell, PDRole.News,
                new PDButton("Add a Topic", () => _model.ShowSettings("Topics"), "Settings › Topics", PDButtonKind.Filled));
        if (Engine.Config.Topics.All(t => !t.InPanel))
            return new PDEmpty("No topics in the panel", "Settings › General leaves every topic out of it.", PDGlyph.Filter, PDRole.Quiet,
                new PDButton("Choose Topics", () => _model.ShowSettings("General"), "Settings › General", PDButtonKind.Filled));
        return new PDEmpty("No messages yet", "Messages from your topics will show up here.", PDGlyph.Inbox, PDRole.News);
    }

    private PDRow Row(RecentItem item, HistoryRowTail tail)
    {
        var m = item.Message.Message;
        var open = Equals(item.Key, _open);
        var isFile = item.Message.Kind is ClipKind.Image or ClipKind.File or ClipKind.ExpiredAttachment;
        var body = item.Text ?? m.Message ?? "";
        // ntfy fills in "You received a file: …" when a file came without words.
        // Others, this app too, send its name as the message.
        if (isFile && (body.StartsWith("You received a file", StringComparison.Ordinal) || body.Trim() == AppModel.AttachmentName(item))) body = "";
        var title = m.Title is { Length: > 0 } t && !item.HasOnlySenderName(_model.Engine.Config.Publish.Title) ? t : isFile ? AppModel.AttachmentName(item) : OneLine(body);
        var untitled = title == OneLine(body) || (isFile && title == AppModel.AttachmentName(item));

        if (item.Emoji.Length > 0) title = $"{item.Emoji} {title}";

        var over = _model.Label(item.Message) + (item.Sent ? " · sent from here" : item.Message.Handling == Handling.Missed ? " · while away" : "");
        var line = V(3);
        if (isFile)
        {
            var name = title == AppModel.AttachmentName(item) ? "" : AppModel.AttachmentName(item);
            var state = item.Message.Kind == ClipKind.ExpiredAttachment ? "no longer on the server" : item.Sent ? "" : item.Path is not null ? "saved" : "not downloaded";
            line.Children.Add(Text(string.Join(" · ", new[] { name, m.Attachment?.Size is { } size and > 0 ? Size(size) : "", state }.Where(w => w.Length > 0)), PDFont.Body, PDColor.SecondaryInk));
            if (body.Length > 0)
                line.Children.Add(PopupDetails.MessageText(open ? body : OneLine(body), m.IsMarkdown, selectable: open, linkAction: Link));
        }
        else if (open) line.Children.Add(PopupDetails.MessageText(body, m.IsMarkdown, selectable: true, ink: PDColor.Ink, linkAction: Link));
        else if (!untitled) line.Children.Add(PopupDetails.MessageText(body.Trim(), m.IsMarkdown, linkAction: Link));
        else if (m.IsMarkdown)
        {
            line.Children.Add(PopupDetails.MessageText(title, true,
                font: item.Read ? PDFont.TitleCalm : PDFont.Title, ink: PDColor.Ink, linkAction: Link));
            title = "";
        }

        var more = PDMenu.Button(() => MenuFor(item), "More: mute, delete, open in History");
        more.Height = 22;
        var actions = Actions(item, isFile, open);
        UIElement? facts = null;
        if (open)
        {
            var words = new[] { m.Date.LocalDateTime.ToString("f"), item.OtherTags.Count > 0 ? "tags: " + string.Join(", ", item.OtherTags) : "", m.PriorityValue switch { 5 => "urgent", 4 => "high priority", 2 => "low priority", 1 => "lowest priority", _ => "" } };
            facts = V(3, item.Link is { } link ? new PDSelectable(link, PDFont.Meta, PDColor.Accent) : null,
                Text(string.Join(" · ", words.Where(w => w.Length > 0)), PDFont.Small, PDColor.SecondaryInk, wrap: true),
                HistoryItem.Buttons(_model, item), PD.Fill(new PDFlow(6, [.. actions]), right: more), tail.TimelineBox);
        }
        // An open message without a title: only its whole text, not its first words twice.
        line.Children.Add(tail.StatusBox);
        tail.Name = string.Join(", ", new[] { item.Read ? "" : "Unread", over, title, body, m.Date.LocalDateTime.ToString("t") }.Where(s => s.Length > 0));
        var row = new PDRow(Sign(item), open && untitled && !isFile ? item.Emoji : title, strong: !item.Read, over: over, when: m.Date.LocalDateTime.ToString("t"), isNew: !item.Read, line: line.Children.Count > 0 ? line : null,
            actions: open ? null : actions, trailing: open ? null : more, details: facts, titleLines: untitled && !isFile ? 2 : 1)
        {
            Toggle = () => Toggle(item.Key),
            Menu = () => MenuFor(item),
            Tag = item.Key,
            Key = item.Key,
        };
        return row;

        void Link(PopupContent.Button button) => _model.OpenListLink(item, button);
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static string Size(long bytes) => bytes < 1000 ? $"{bytes} B" : bytes < 1_000_000 ? $"{bytes / 1000.0:0} KB" : $"{bytes / 1_000_000.0:0.0} MB";

    internal static PDSign Sign(RecentItem item)
    {
        if (item.Sent) return new PDSign(PDRole.Quiet, PDGlyph.Send);
        var kind = item.Message.Kind switch { ClipKind.Image => PDGlyph.Picture, ClipKind.File or ClipKind.ExpiredAttachment => PDGlyph.File, _ => PDGlyph.Bell };
        return item.Message.Message.PriorityValue switch
        {
            5 => new PDSign(Theme.Critical, Theme.OnSignal, PDGlyph.Warning),
            4 => new PDSign(Theme.Warning, Theme.OnSignal, PDGlyph.Important),
            < 3 when item.Message.Kind == ClipKind.Text => new PDSign(Theme.Info, Theme.OnSignal, PDGlyph.Download),
            _ => new PDSign(Theme.Info, Theme.OnSignal, kind),
        };
    }

    private List<UIElement> Actions(RecentItem item, bool isFile, bool open)
    {
        List<UIElement> all = [];
        var gone = item.Message.Kind == ClipKind.ExpiredAttachment;
        if (isFile && !gone) all.Add(new PDButton("Open", () => _model.Open(item), item.Path is null ? "Download the file and open it (Enter)" : "Open the file (Enter)", PDButtonKind.Tinted, small: true));
        else if (item.Link is not null) all.Add(new PDButton("Open", () => _model.Open(item), "Open its page in the browser" + (AppModel.OwnLink(item) is null ? "" : " (Enter)"), PDButtonKind.Tinted, small: true));
        if (!gone) all.Add(new PDButton(_copied == item.Key ? "Copied ✓" : "Copy", () => Copy(item), isFile ? "Copy the file (C)" : "Copy the message (C)", all.Count == 0 ? PDButtonKind.Tinted : PDButtonKind.Quiet, small: true));
        if (!item.Sent) all.Add(new PDButton(item.Read ? "Mark Unread" : "Mark Read", () => SetRead(item), item.Read ? "Count it as unread again (R)" : "Mark this message read (R)", small: true));
        if (open && !item.Sent) all.Add(_model.SnoozeButton(item));
        foreach (var button in all.OfType<PDButton>()) button.Height = 22;
        return all;
    }

    private IEnumerable<PDMenuEntry?> MenuFor(RecentItem item) =>
        _model.MessageMenu(item, Scope, inPanel: true, () => Copy(item), () => Delete(item.Key, item));

    // ---- What one does ----

    private void Toggle(object key)
    {
        _cursor = key;
        _open = Equals(_open, key) ? null : key;
        if (_open is HistoryKey message && Engine.History.Find(message.TopicId, message.Id) is { } item) _model.SetRead(item, true);
        Fill();
        Focus();
        Reach();
    }

    private async void Copy(RecentItem item)
    {
        if (!await _model.CopyAsync(item)) return;
        _copied = item.Key;
        Fill();
        await Task.Delay(1500);
        if (_copied != item.Key) return;
        _copied = null;
        Fill();
    }

    private void SetRead(RecentItem item) => _model.SetRead(item, !item.Read);

    private void Delete(object key, RecentItem? expected = null)
    {
        var at = _items.FindIndex(item => Equals(item.Key, key));
        if (at < 0) return;
        var selected = _items[at];
        _cursor = (at + 1 < _items.Count ? _items[at + 1] : at > 0 ? _items[at - 1] : null)?.Key;
        if (selected.Message is { } message) _model.Delete(expected ?? message);
        else if (selected.Notice is { } notice) _model.Notices.Delete(notice, _model.Undo);
        Fill();
    }

    /// <summary>What a send came to, in the footer's place. null: still going on.</summary>
    public void Say(string text, bool? ok)
    {
        _status = (text, ok);
        _statusGone.Stop();
        if (ok is not null) _statusGone.Start();
        Footer();
    }

    private void Footer()
    {
        if (_model.Undo.Current is { } u)
        {
            _footer.Content = new PDUndo(u.Text, u.Tip, _model.Undo.Undo) { MinHeight = 32 };
            return;
        }
        if (_status is { } status)
        {
            var ink = status.Ok switch { true => PDColor.RoleInk(PDRole.Ready), false => PDColor.RoleInk(PDRole.Fix), _ => PDColor.SecondaryInk };
            var words = Text(status.Text, PDFont.BodyStrong, ink, wrap: true);
            AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Assertive);
            _footer.Content = new Border { Child = PD.Fill(words, left: Icon(status.Ok switch
            {
                true => PDGlyph.Check, false => PDGlyph.Warning, _ => PDGlyph.Send,
            }, 14, ink).Margin(4, 0, 10)), MinHeight = 32 };
            return;
        }
        var canSend = Engine.Config.Topics.Any(t => t.Enabled);
        _footer.Content = H(7,
            new PDButton("History", () => _model.ShowHistory(), "Open the window with every message", small: true),
            new PDButton("Publish", () => _model.ShowPublish([]), "Send a message to a topic", small: true) { IsEnabled = canSend },
            new PDButton("Settings", () => _model.ShowSettings(), "Open Settings (Ctrl+,)", small: true));
    }

    // ---- Keys ----

    public void OnKey(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        var plain = Keyboard.Modifiers == ModifierKeys.None;
        if (ctrl && Ctrl(e.Key)) { e.Handled = true; return; }
        if (!plain || Keyboard.FocusedElement is MenuItem || Keyboard.FocusedElement is ContextMenu) return;
        if (Keyboard.FocusedElement is TextBox { IsReadOnly: false })
        {
            if (e.Key is Key.Down or Key.Enter) { e.Handled = true; Focus(); Move(0); }
            return;
        }
        var onButton = Keyboard.FocusedElement is ButtonBase;
        if (onButton && e.Key is Key.Enter or Key.Space) return;
        var selected = _items.FirstOrDefault(i => Equals(i.Key, _cursor));
        var item = selected?.Message;
        switch (e.Key)
        {
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Space or Key.Right or Key.Left when selected is not null:
                if (e.Key != Key.Space && e.Key == Key.Right == Equals(_open, selected.Key)) return;
                Toggle(selected.Key);
                break;
            case Key.Enter when item is not null:
                if (!_model.OpenListReturn(item)) Toggle(item.Key);
                break;
            case Key.C when item is not null: Copy(item); break;
            case Key.R when item is { Sent: false }: SetRead(item); break;
            case Key.Enter when selected is not null: Toggle(selected.Key); break;
            case Key.Delete or Key.Back when selected is not null: Delete(selected.Key); break;
            default: return;
        }
        e.Handled = true;
    }

    private bool Ctrl(Key key)
    {
        switch (key)
        {
            case Key.R: Engine.ReconnectAll(); return true;
            case Key.F: _search.Focus(); return true;
            case Key.OemComma: _model.ShowSettings(); return true;
            case Key.Z when _model.Undo.Current is not null && Keyboard.FocusedElement is not TextBox { IsReadOnly: false }: _model.Undo.Undo(); return true;
            default: return false;
        }
    }

    private void Move(int step)
    {
        if (_items.Count == 0) return;
        var at = _items.FindIndex(i => Equals(i.Key, _cursor));
        if (step > 0 && at >= _items.Count - 2 && _hasMore) LoadMore();
        var next = at < 0 ? 0 : Math.Clamp(at + step, 0, _items.Count - 1);
        _cursor = _items[next].Key;
        Draw();
        Focus();
        Reach();
    }

    private void Reach() => Dispatcher.BeginInvoke(() =>
    {
        if (_items.Count > 0 && Equals(_items[0].Key, _cursor)) _body.Offset = 0;  // its heading and the whole header, too
        else _list.Children.OfType<PDRow>().FirstOrDefault(r => Equals(r.Key, _cursor))?.BringIntoView();
    }, System.Windows.Threading.DispatcherPriority.Loaded);
}
