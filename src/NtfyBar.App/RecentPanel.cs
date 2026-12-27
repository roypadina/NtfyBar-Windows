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
    private const int Page = 40;

    private readonly AppModel _model;
    private readonly ContentControl _footer = new() { Focusable = false };
    private readonly PDStack _bar = V(8), _list = V(6);
    private readonly PDPanelList _body;
    private readonly TextBox _search = new() { MinHeight = 30, Height = 30, Padding = new Thickness(31, 4, 26, 5), FontSize = 13.5 };
    private readonly Border _filters = new();
    private readonly PDLater _undoGone;
    private bool _unreadOnly;
    private Guid? _topic;
    private string? _open, _cursor, _copied;
    private int _shown = Page;
    private (string Text, string Tip, Action Run)? _undo;
    private List<RecentItem> _items = [];

    public RecentPanel(AppModel model)
    {
        _model = model;
        Focusable = true;
        FocusVisualStyle = null;
        _undoGone = new PDLater(TimeSpan.FromSeconds(10), () => { _undo = null; Footer(); });

        PDHint.SetText(_search, "Search titles and messages");
        _search.SetResourceReference(BackgroundProperty, PDColor.Soft);
        _search.Named("Search titles and messages");
        _search.TextChanged += (_, _) => { _shown = Page; MarkButton(); Fill(); };
        var clear = PDButton.OnlyIcon(PDGlyph.Close, "Clear the search", () => _search.Clear(), size: 10);
        (clear.HorizontalAlignment, clear.Width, clear.Height, clear.Margin) = (HorizontalAlignment.Right, 24, 24, new Thickness(0, 0, 3, 0));
        clear.SetBinding(VisibilityProperty, new System.Windows.Data.Binding("Text.Length") { Source = _search, Converter = new Filled() });
        var glass = Icon(PDGlyph.Search, 14, PDColor.SecondaryInk);
        (glass.HorizontalAlignment, glass.Margin, glass.IsHitTestVisible) = (HorizontalAlignment.Left, new Thickness(10, 0, 0, 0), false);
        _searchBox = new Grid { Children = { _search, glass, clear } };

        _list.Margin = new Thickness(14, 0, 14, 14);
        _body = new PDPanelList(_list) { Bar = new Border { Child = _bar, Padding = new Thickness(14, 10, 14, 8) } };
        _body.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not PDScroll || _shown >= _items.Count || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 200) return;
            _shown += Page;
            Dispatcher.BeginInvoke(Fill);
        }));
        var foot = new Border { Child = _footer, Padding = new Thickness(14, 10, 14, 11), BorderThickness = new Thickness(0, 1, 0, 0) }.Color(Border.BorderBrushProperty, PDColor.Stroke);
        SetDock(foot, Dock.Bottom);
        Children.Add(foot);
        Children.Add(_body);
        _model.Changed += Refresh;
        Refresh();
    }

    private readonly Grid _searchBox;
    private readonly Border _mark = new();

    public void Closed()
    {
        _model.Changed -= Refresh;
        _undoGone.Stop();
    }

    /// <summary>For pictures: a message open, a filter, a search.</summary>
    internal void Show(string? open = null, bool unreadOnly = false, Guid? topic = null, string search = "")
    {
        (_open, _unreadOnly, _topic, _search.Text) = (open, unreadOnly, topic, search);
        Refresh();
    }

    private Engine Engine => _model.Engine;
    private bool Filtered => _unreadOnly || _topic is not null || _search.Text.Trim().Length > 0;

    private void Refresh()
    {
        if (_topic is { } t && Engine.Config.Topic(t) is null) _topic = null;
        Header();
        Bar();
        Fill();
        Footer();
    }

    // ---- Header, banners, filters ----

    private void Header()
    {
        var unread = _model.Recent.Items.Where(i => !i.Read).ToList();
        var counts = new[]
        {
            new PDCount(PDRole.Fix, unread.Count(i => i.Message.Message.PriorityValue == 5), "urgent"),
            new PDCount(PDRole.Turn, unread.Count(i => i.Message.Message.PriorityValue == 4), "high"),
            new PDCount(PDRole.News, unread.Count(i => i.Message.Message.PriorityValue < 4), "normal"),
        }.Where(c => c.Count > 0).ToList();
        var on = Engine.Config.Topics.Count(x => x.Enabled);
        var state = Engine.OverallStatus;
        var problem = state is { State: StreamState.AuthFailed or StreamState.Redirected or StreamState.Reconnecting };
        var status = state is null ? on == 0 && Engine.Config.Topics.Count > 0 ? "Every topic is off" : "Not connected yet"
            : state.IsTerminal ? "Not connected" : $"{state.Describe()} · {on} topic{(on == 1 ? "" : "s")}";
        _body.Header = new PDHeader(unread.Count > 0 ? $"{unread.Count} unread message{(unread.Count == 1 ? "" : "s")}" : on == 0 && Engine.Config.Topics.Count == 0 ? "Not set up yet" : _model.Recent.Items.Count == 0 ? "No messages yet" : "All read",
            counts, Engine.Config.Topics.Count == 0 ? "" : status, problem, () => Engine.ReconnectAll(), "Reconnect now (Ctrl+R)", _model.TrayMenu,
            string.Join(", ", counts.Select(c => $"{c.Count} {c.Words}")));
    }

    private void Bar()
    {
        // The search box stays the same one: it may hold the caret.
        _filters.Child = null;
        if (_searchBox.Parent is Panel old) old.Children.Remove(_searchBox);
        _bar.Children.Clear();
        var now = DateTimeOffset.Now;
        if (Engine.Config.IsPaused(now))
            _bar.Children.Add(new PDBanner($"Paused {MuteTime.Words(Engine.Config.PausedUntil!.Value, now, "until you resume")}", PDGlyph.BellOff, PDRole.Waiting, new PDButton("Resume", () => _model.Pause(null), "Show notifications again", small: true)));
        if (Engine.OverallStatus is { } s)
        {
            if (s.State == StreamState.AuthFailed)
                _bar.Children.Add(new PDBanner("The server refused the sign-in.", action: new PDButton("Open Settings", () => _model.ShowSettings("Servers"), "Settings, Servers", small: true)));
            else if (s.State == StreamState.Redirected)
                _bar.Children.Add(new PDBanner("The server moved. Enter its new address.", action: new PDButton("Open Settings", () => _model.ShowSettings("Servers"), "Settings, Servers", small: true)));
            else if (s.State == StreamState.Reconnecting)
                _bar.Children.Add(new PDBanner("No connection. Trying again.", PDGlyph.Offline, action: new PDButton("Try Now", () => Engine.ReconnectAll(), "Reconnect now (Ctrl+R)", small: true)));
        }
        if (_topic is { } id && Engine.Config.Topic(id) is { } topic && topic.IsMuted(now))
            _bar.Children.Add(new PDBanner($"{topic.DisplayLabel} is muted {MuteTime.Words(topic.MutedUntil!.Value, now)}.", PDGlyph.BellOff, PDRole.Waiting, new PDButton("Unmute", () => _model.Mute(id, null), "Notifications from this topic again", small: true)));

        if (_model.Recent.Items.Count == 0) return;  // nothing to search or filter
        MarkButton();
        if (_mark.Parent is Panel fill) fill.Children.Remove(_mark);
        _bar.Children.Add(PD.Fill(_searchBox, right: _mark));

        var ofTopic = _model.Recent.Items.Count(i => !i.Read && (_topic is null || i.Message.Topic.Id == _topic));
        PDChip? pick = null;
        pick = new PDChip(_topic is { } chosen ? Short(Engine.Config.Topic(chosen)!.DisplayLabel) : "All Topics", () => PDMenu.Below(pick!, TopicMenu(), right: true), "Show one topic, or all", chosen: _topic is not null, chevron: true);
        _filters.Child = PD.Fill(H(7, new PDChip("All", () => Filter(false), "Show read and unread messages", chosen: !_unreadOnly), new PDChip("Unread", () => Filter(true), "Show unread messages only", ofTopic, _unreadOnly)),
            right: Engine.Config.Topics.Count > 1 ? pick : null);
        _bar.Children.Add(_filters);
    }

    // On its own: a typed search changes what it marks, and must not rebuild the box the caret is in.
    private void MarkButton()
    {
        var unread = Scope().Where(i => !i.Read).ToList();
        _mark.Child = unread.Count == 0 ? null : new PDButton(Filtered ? $"Mark {unread.Count} Read" : "Mark All Read", () => MarkRead(unread), Filtered ? "Mark what is listed here read" : "Mark every message read", PDButtonKind.Tinted, small: true, glyph: PDGlyph.Check).Margin(8);
    }

    private static string Short(string label) => label.Length > 24 ? label[..23] + "…" : label;

    private void Filter(bool unreadOnly)
    {
        (_unreadOnly, _shown) = (unreadOnly, Page);
        Refresh();
        _body.Offset = 0;
    }

    private IEnumerable<PDMenuEntry?> TopicMenu()
    {
        PDMenuEntry Entry(string title, Guid? id)
        {
            var unread = _model.Recent.Items.Count(i => !i.Read && (id is null || i.Message.Topic.Id == id));
            return new(title, () => { (_topic, _shown) = (id, Page); Refresh(); _body.Offset = 0; }, unread > 0 ? $"{unread}" : "", On: _topic == id);
        }
        yield return Entry("All Topics", null);
        yield return null;
        foreach (var t in Engine.Config.Topics) yield return Entry(t.DisplayLabel, t.Id);
    }

    // ---- The list ----

    private IEnumerable<RecentItem> Scope()
    {
        var words = _search.Text.Trim();
        return _model.Recent.Items.Where(i => (_topic is null || i.Message.Topic.Id == _topic) && i.Matches(words));
    }

    private void Fill()
    {
        // The open one stays while it is open, also when reading it takes it out of the filter.
        _items = [.. Scope().Where(i => !_unreadOnly || !i.Read || i.Id == _open)];
        if (_open is not null && _items.All(i => i.Id != _open)) _open = null;
        if (_cursor is not null && _items.All(i => i.Id != _cursor)) _cursor = null;
        _list.Children.Clear();
        if (_items.Count == 0) { _list.Children.Add(Empty()); return; }
        foreach (var day in _items.Take(_shown).GroupBy(i => i.Message.Message.Date.LocalDateTime.Date))
        {
            var unread = _items.Where(i => !i.Read && i.Message.Message.Date.LocalDateTime.Date == day.Key).ToList();
            var title = DayTitle(day.Key, DateTime.Today);
            _list.Children.Add(new PDHeading(title, unread.Count == 0 || unread.Count == _items.Count(i => !i.Read) ? null : new PDButton("Mark Read", () => MarkRead(unread), $"Mark what is listed under {title} read", PDButtonKind.Plain, small: true)));
            foreach (var i in day) _list.Children.Add(Row(i));
        }
    }

    internal static string DayTitle(DateTime day, DateTime today) =>
        day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString(day.Year == today.Year ? "dddd, d MMMM" : "d MMMM yyyy");

    private UIElement Empty()
    {
        if (Filtered && _model.Recent.Items.Count > 0)
            return new PDEmpty("Nothing to show", "No message fits the filter.", PDGlyph.Filter, PDRole.Quiet, new PDButton("Show All Messages", () =>
            {
                (_unreadOnly, _topic) = (false, null);
                _search.Clear();
                Refresh();
            }, "Clear the filter and the search", PDButtonKind.Filled));
        return Engine.Config.Topics.Count == 0
            ? new PDEmpty("Share between your devices", "NtfyBar needs a server and one topic, the channel your devices share.", PDGlyph.Bell, PDRole.News, new PDButton("Set Up NtfyBar", () => _model.ShowWelcome(), "Your server, your sign-in and one topic", PDButtonKind.Filled))
            : new PDEmpty("Nothing here yet", "Send something from the ntfy app on your phone, and it shows up here.", PDGlyph.Inbox, PDRole.News);
    }

    private PDRow Row(RecentItem item)
    {
        var m = item.Message.Message;
        var open = item.Id == _open;
        var isFile = item.Message.Kind is ClipKind.Image or ClipKind.File or ClipKind.ExpiredAttachment;
        var body = item.Text ?? m.Message ?? "";
        // ntfy fills in "You received a file: …" when a file came without words.
        // Others, this app too, send its name as the message.
        if (isFile && (body.StartsWith("You received a file", StringComparison.Ordinal) || body.Trim() == AppModel.AttachmentName(item))) body = "";
        var title = m.Title is { Length: > 0 } t && !item.Sent ? t : isFile ? AppModel.AttachmentName(item) : OneLine(body);
        var untitled = title == OneLine(body) || (isFile && title == AppModel.AttachmentName(item));

        if (item.Emoji.Length > 0) title = $"{item.Emoji} {title}";

        var over = _model.Label(item.Message) + (item.Sent ? " · sent from here" : item.Message.Handling == Handling.Missed ? " · while away" : "");
        var line = V(3);
        if (isFile)
        {
            var name = title == AppModel.AttachmentName(item) ? "" : AppModel.AttachmentName(item);
            var state = item.Message.Kind == ClipKind.ExpiredAttachment ? "no longer on the server" : item.Sent ? "" : item.Path is not null ? "saved" : "not downloaded";
            line.Children.Add(Text(string.Join(" · ", new[] { name, m.Attachment?.Size is { } size and > 0 ? Size(size) : "", state }.Where(w => w.Length > 0)), PDFont.Body, PDColor.SecondaryInk));
            if (body.Length > 0) line.Children.Add(open ? new PDSelectable(body, PDFont.Body) : Said(OneLine(body), PDFont.Body, PDColor.SecondaryInk, lines: 2));
        }
        else if (open) line.Children.Add(new PDSelectable(body, PDFont.Body));
        else if (!untitled) line.Children.Add(Said(body.Trim(), PDFont.Body, PDColor.SecondaryInk, lines: 2));

        UIElement? facts = null;
        if (open)
        {
            var words = new[] { m.Date.LocalDateTime.ToString("f"), item.OtherTags.Count > 0 ? "tags: " + string.Join(", ", item.OtherTags) : "", m.PriorityValue switch { 5 => "urgent", 4 => "high priority", 2 => "low priority", 1 => "lowest priority", _ => "" } };
            facts = V(3, item.Link is { } link ? new PDSelectable(link, PDFont.Meta, PDColor.Accent) : null, Text(string.Join(" · ", words.Where(w => w.Length > 0)), PDFont.Small, PDColor.SecondaryInk, wrap: true));
        }
        // An open message without a title: only its whole text, not its first words twice.
        var row = new PDRow(Sign(item), open && untitled && !isFile ? item.Emoji : title, strong: !item.Read, over: over, when: m.Date.LocalDateTime.ToString("t"), isNew: !item.Read, line: line.Children.Count > 0 ? line : null,
            actions: Actions(item, isFile), trailing: PDMenu.Button(() => MenuFor(item), "More: mute, delete"), details: facts, titleLines: untitled && !isFile ? 2 : 1)
        {
            Toggle = () => Toggle(item),
            Menu = () => MenuFor(item),
            Tag = item.Id,
            Selected = item.Id == _cursor,
        };
        return row;
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static string Size(long bytes) => bytes < 1000 ? $"{bytes} B" : bytes < 1_000_000 ? $"{bytes / 1000.0:0} KB" : $"{bytes / 1_000_000.0:0.0} MB";

    private static PDSign Sign(RecentItem item)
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

    private List<UIElement> Actions(RecentItem item, bool isFile)
    {
        List<UIElement> all = [];
        var gone = item.Message.Kind == ClipKind.ExpiredAttachment;
        if (isFile && !gone) all.Add(new PDButton("Open", () => _model.Open(item), item.Path is null ? "Download the file and open it (Enter)" : "Open the file (Enter)", PDButtonKind.Tinted, small: true));
        else if (item.Link is not null) all.Add(new PDButton("Open", () => _model.Open(item), "Open its page in the browser (Enter)", PDButtonKind.Tinted, small: true));
        if (!gone) all.Add(new PDButton(_copied == item.Id ? "Copied ✓" : "Copy", () => Copy(item), isFile ? "Copy the file (C)" : "Copy the message (C)", all.Count == 0 ? PDButtonKind.Tinted : PDButtonKind.Quiet, small: true));
        if (!item.Sent) all.Add(new PDButton(item.Read ? "Mark Unread" : "Mark Read", () => SetRead(item), item.Read ? "Count it as unread again (R)" : "Mark this message read (R)", small: true));
        return all;
    }

    private IEnumerable<PDMenuEntry?> MenuFor(RecentItem item)
    {
        var m = item.Message.Message;
        var isFile = item.Message.Kind is ClipKind.Image or ClipKind.File;
        if (isFile) yield return new("Open", () => _model.Open(item), "Enter", PDGlyph.Open);
        else if (item.Link is not null) yield return new("Open Link", () => _model.Open(item), "Enter", PDGlyph.Open);
        if (isFile) yield return new("Show in Folder", () => _model.Reveal(item), Glyph: PDGlyph.Folder);
        if (item.Message.Kind != ClipKind.ExpiredAttachment) yield return new(isFile ? "Copy File" : "Copy Message", () => Copy(item), "C", PDGlyph.Copy);
        if (m.Title is { Length: > 0 } title) yield return new("Copy Title", () => ClipboardIO.SetText(title));
        if (item.Link is { } link) yield return new("Copy Link", () => ClipboardIO.SetText(link));
        yield return null;
        if (!item.Sent) yield return new(item.Read ? "Mark Unread" : "Mark Read", () => SetRead(item), "R");
        if (Engine.Config.Topic(item.Message.Topic.Id) is { } topic)
        {
            var now = DateTimeOffset.Now;
            yield return topic.IsMuted(now)
                ? new($"Unmute This Topic (muted {MuteTime.Words(topic.MutedUntil!.Value, now)})", () => _model.Mute(topic.Id, null), Glyph: PDGlyph.Bell)
                : new("Mute This Topic", Glyph: PDGlyph.BellOff, Items: _model.MuteTimes(topic.Id));
        }
        yield return null;
        yield return new("Delete", () => Delete(item), "Del", PDGlyph.Delete);
    }

    // ---- What one does ----

    private void Toggle(RecentItem item)
    {
        _cursor = item.Id;
        _open = _open == item.Id ? null : item.Id;
        if (_open is not null && !item.Read) _model.Recent.SetRead([item], true);
        else Fill();
        Focus();
        Reach();
    }

    private async void Copy(RecentItem item)
    {
        if (!await _model.CopyAsync(item)) return;
        _copied = item.Id;
        Fill();
        await Task.Delay(1500);
        if (_copied != item.Id) return;
        _copied = null;
        Fill();
    }

    private void SetRead(RecentItem item) => _model.Recent.SetRead([item], !item.Read);

    private void MarkRead(List<RecentItem> items)
    {
        _model.Recent.SetRead(items, true);
        Offer($"Marked {items.Count} read", "Undo makes them unread again", () => _model.Recent.SetRead(items, false));
    }

    private void Delete(RecentItem item)
    {
        var next = _items.SkipWhile(i => i != item).Skip(1).FirstOrDefault() ?? _items.TakeWhile(i => i != item).LastOrDefault();
        var at = _model.Recent.Remove(item);
        _cursor = next?.Id;
        Fill();
        Offer($"Deleted: {item.Label}", "Deleted from this PC, not from the server", () => _model.Recent.Restore(item, at));
    }

    private void Offer(string text, string tip, Action undo)
    {
        _undo = (text, tip, undo);
        _undoGone.Start();
        Footer();
    }

    private void Undo()
    {
        var run = _undo?.Run;
        _undo = null;
        Footer();
        run?.Invoke();
    }

    /// <summary>What a send came to, in the footer's place. null: still going on.</summary>
    public void Say(string text, bool? ok)
    {
        _undo = null;
        var ink = ok switch { true => PDColor.RoleInk(PDRole.Ready), false => PDColor.RoleInk(PDRole.Fix), _ => PDColor.SecondaryInk };
        var words = Text(text, PDFont.BodyStrong, ink, wrap: true);
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Assertive);
        _footer.Content = new Border { Child = PD.Fill(words, left: Icon(ok switch { true => PDGlyph.Check, false => PDGlyph.Warning, _ => PDGlyph.Send }, 14, ink).Margin(4, 0, 10)), MinHeight = 32 };
        if (ok is not null) new PDLater(TimeSpan.FromSeconds(ok == true ? 3 : 6), Footer).Start();
    }

    private void Footer()
    {
        if (_undo is { } u) { _footer.Content = new PDUndo(u.Text, u.Tip, Undo) { MinHeight = 32 }; return; }
        var any = Engine.Config.Topics.Any(t => t.Enabled);
        PDButton With(PDButton b, bool on = true) { b.IsEnabled = on; return b; }
        _footer.Content = H(7,
            With(new PDButton("Send Clipboard", _model.SendClipboard, _model.LastTopic is { } t ? $"Send what you copied last to “{t.DisplayLabel}”" : "Send what you copied last", glyph: PDGlyph.Clipboard), any),
            With(new PDButton("Publish", () => _model.ShowPublish([]), "Write a message to a topic, or send files"), any),
            new PDButton("Settings", () => _model.ShowSettings(), "Open Settings (Ctrl+,)"));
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
        var item = _items.FirstOrDefault(i => i.Id == _cursor);
        switch (e.Key)
        {
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Space or Key.Right or Key.Left when item is not null:
                if (e.Key != Key.Space && e.Key == Key.Right == (_open == item.Id)) return;
                Toggle(item);
                break;
            case Key.Enter when item is not null:
                if (item.Link is not null || item.Message.Kind is ClipKind.Image or ClipKind.File) _model.Open(item); else Toggle(item);
                break;
            case Key.C when item is not null: Copy(item); break;
            case Key.R when item is { Sent: false }: SetRead(item); break;
            case Key.Delete or Key.Back when item is not null: Delete(item); break;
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
            case Key.Z when _undo is not null && !(Keyboard.FocusedElement is TextBox { IsReadOnly: false }): Undo(); return true;
            default: return false;
        }
    }

    private void Move(int step)
    {
        if (_items.Count == 0) return;
        var at = _items.FindIndex(i => i.Id == _cursor);
        var next = at < 0 ? 0 : Math.Clamp(at + step, 0, _items.Count - 1);
        _cursor = _items[next].Id;
        while (next >= _shown) _shown += Page;
        Fill();
        Focus();
        Reach();
    }

    private void Reach() => Dispatcher.BeginInvoke(() =>
    {
        if (_items.Count > 0 && _items[0].Id == _cursor) _body.Offset = 0;  // its heading and the whole header, too
        else _list.Children.OfType<PDRow>().FirstOrDefault(r => (string)r.Tag == _cursor)?.BringIntoView();
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    private sealed class Filled : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type t, object? p, System.Globalization.CultureInfo c) => value is > 0 ? Visibility.Visible : Visibility.Collapsed;
        public object ConvertBack(object value, Type t, object? p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
    }
}
