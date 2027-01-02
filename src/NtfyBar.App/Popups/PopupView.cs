using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class PopupMessageViewState
{
    internal bool Expanded, MoreActions, Snoozable, WaitingForReplay;
    internal PopupReplay? Replay;
    internal PopupContent.Button? Running;
    internal string? FeedbackId;
    internal PopupInteraction.Result? Feedback;
    internal Task<BitmapSource?>? Picture;
}

internal sealed class PopupView(
    Func<PopupFeed.Entry, PopupMessageViewState> state,
    Action<PopupFeed.Entry, PopupContent.Button> run,
    Action<PopupFeed.Entry> dismiss,
    Action dismissAll,
    Action openHistory,
    Action refresh,
    Action pin,
    Action<PopupFeed.Entry, TimeSpan>? snooze = null,
    Action<FrameworkElement, IReadOnlyList<PDMenuEntry?>>? openMenu = null) : UserControl
{
    internal const double PreferredWidth = 520;
    private const string StackGlyph = "\uE7C4";

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    internal static FrameworkElement Picture(PopupFeed feed, bool compactOpen = true, double maxHeight = 590, bool snoozable = false)
    {
        var states = feed.Items.ToDictionary(e => e, e => new PopupMessageViewState
        {
            Snoozable = snoozable && e.Content.MessageId is not null,
        });
        var view = new PopupView(e => states[e], (_, _) => { }, _ => { }, () => { }, () => { }, () => { }, () => { });
        view.Draw(feed, PreferredWidth, maxHeight, compactOpen);
        return view;
    }

    private ScrollViewer? _scroll;
    private readonly Dictionary<PopupFeed.Entry, FrameworkElement> _cards = [];

    internal IEnumerable<PopupFeed.Entry> VisibleCards()
    {
        foreach (var (entry, card) in _cards)
        {
            if (!card.IsLoaded || !card.IsVisible || card.ActualHeight <= 0) continue;
            if (_scroll is not null && card.IsDescendantOf(_scroll))
            {
                var top = card.TransformToAncestor(_scroll).Transform(new()).Y;
                if (top >= _scroll.ViewportHeight || top + card.ActualHeight <= 0) continue;
            }
            yield return entry;
        }
    }

    internal void Draw(PopupFeed feed, double width, double height, bool compactOpen)
    {
        var offset = _scroll?.VerticalOffset ?? 0;
        _cards.Clear();
        Width = Math.Max(1, Math.Min(PreferredWidth, width));
        Focusable = false;
        UseLayoutRounding = true;
        var newest = feed.Items.Last();
        var style = feed.Mode == PopupMode.Single ? newest.Style : AlertStyle.Thread;
        var compact = style is AlertStyle.Capsule or AlertStyle.Island;
        if (style == AlertStyle.Island && !compactOpen) Width = Math.Min(Width, 420);
        var hero = style == AlertStyle.Island || feed.Mode == PopupMode.Block;
        FrameworkElement? header = null;
        FrameworkElement? body = null;
        if (feed.Count == 1)
        {
            var entry = newest;
            if (compact)
            {
                header = CompactHeader(entry, style, compactOpen);
                if (compactOpen)
                    body = V(6, style == AlertStyle.Island ? Said(entry.Content.Title, PDFont.Title, wrap: true) : null,
                        Details(entry), Actions(entry, includeDismiss: style == AlertStyle.Island,
                            skip: style == AlertStyle.Capsule ? Primary(entry.Content)?.Id : null,
                            skipCopy: style == AlertStyle.Capsule));
            }
            else
            {
                var c = entry.Content;
                var plain = style == AlertStyle.Thread;
                header = Fill(Said(c.Header, plain ? PDFont.BodyStrong : PDFont.Meta,
                        plain ? PDColor.Ink : PDColor.SecondaryInk, wrap: plain).Heading(2),
                    left: H(7, Source(), plain ? null : Signal(c, filled: true)).Margin(0, 0, 7),
                    right: H(4, plain ? Signal(c) : null, Time(c), plain ? Copy(entry) : null,
                        plain || !c.Buttons.Any(IsDismiss) ? Close(entry) : null));
                body = V(6, c.Title == c.Header ? null : Said(c.Title, PDFont.Title, wrap: true), Details(entry),
                    Actions(entry, includeDismiss: !plain, skip: plain ? QuietCopy(c)?.Id : null));
            }

            _cards[entry] = header;
            header.Margin(13, 7, 10, body is null ? 7 : 4);
            body?.Margin(13, 0, 12, 9);
        }
        else if (feed.Mode == PopupMode.Thread)
        {
            var groups = feed.Threads().ToArray();
            body = Thread(groups, includeFirstTopic: false).Margin(8, 4, 8, 8);
            body.Measure(new Size(Width, double.PositiveInfinity));
            var scrolls = body.DesiredSize.Height + 42 > height;
            if (scrolls) body = Thread(groups, includeFirstTopic: true).Margin(8, 4, 8, 8);
            header = Fill(scrolls ? Text($"{feed.Count} messages", PDFont.BodyStrong) : GroupName(groups[0]), left: Source().Margin(0, 0, 7),
                right: IconButton(PDGlyph.Close, "Dismiss All", dismissAll)).Margin(13, 5, 9, 0);
        }
        else
        {
            var urgent = feed.Items.Count(e => e.Content.Urgency == PopupUrgency.Urgent);
            var words = $"{feed.Count} messages" + (urgent > 0 ? $" · {urgent} urgent" : "");
            header = Fill(Text(words, PDFont.BodyStrong).Heading(2), left: H(7, Source(), Icon(StackGlyph, 12, PDColor.SecondaryInk)).Margin(0, 0, 7),
                right: new PDButton("Dismiss All", dismissAll, "Dismiss every message", small: true) { Focusable = false })
                .Margin(13, 6, 8, 6);
            var list = V(4, [.. feed.VisibleRows.Select(e => Row(feed, e))]);
            var hidden = feed.HiddenRows.ToArray();
            if (hidden.Length > 0)
            {
                var hiddenUrgent = hidden.Count(e => e.Content.Urgency == PopupUrgency.Urgent);
                var label = $"+{hidden.Length} more" + (hiddenUrgent > 0 ? $" · {hiddenUrgent} urgent" : "");
                list.Children.Add(new PDButton(label, openHistory, "Open History", small: true)
                { Focusable = false, HorizontalAlignment = HorizontalAlignment.Left });
            }
            if (feed.Threads().ToArray() is { Length: > 0 } groups) list.Children.Add(Thread(groups, includeFirstTopic: true, mixed: true));
            body = list.Margin(7, 0, 7, 7);
        }

        // A long title or topic can grow beyond the work area too. Scroll the header with the body in that case.
        var limit = Math.Max(1, height);
        header.Measure(new Size(Width - Math.Min(2, Width), double.PositiveInfinity));
        var scrollHeader = header.DesiredSize.Height + 55 >= limit;
        var scrollBody = scrollHeader ? V(0, header, body) : body;
        _scroll = scrollBody is null ? null : new ScrollViewer
        {
            Content = scrollBody, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        FrameworkElement content = scrollHeader ? _scroll! : Fill((UIElement?)_scroll ?? new Border(), top: header);

        var radius = compact && !compactOpen ? 22 : hero ? 19 : PDRadius.Card;
        Content = Surface(content, hero ? PDColor.Hero : PDColor.Surface, radius);
        MaxHeight = limit;
        if (_scroll is not null && offset > 0) _scroll.ScrollToVerticalOffset(offset);
    }

    internal void Announce(PopupContent content) => Announce(Announcement(content), content.Key);

    internal void Announce(string announcement, string key)
    {
        UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantAll, announcement, key);
    }

    internal static string Announcement(PopupContent content)
    {
        var priority = content.Priority is { } p ? PopupContent.PriorityInfo(p).Word + ": " : "";
        return $"{priority}{content.Header}: {content.Title}";
    }

    private FrameworkElement CompactHeader(PopupFeed.Entry entry, AlertStyle style, bool open)
    {
        var c = entry.Content;
        var capsule = style == AlertStyle.Capsule;
        var left = H(6, Source(), Signal(c, filled: true)).Margin(0, 0, 7);
        if (!capsule)
        {
            var label = open ? Said(c.Header, PDFont.Meta, PDColor.SecondaryInk)
                : Said(c.Title, PDFont.BodyStrong, lines: 2);
            return Fill(Click(label, pin, open ? "Collapse" : "Show message"),
                left: left, right: Time(c)?.Margin(8));
        }

        var primary = Primary(c);
        var meta = c.Title != c.Header ? Topic(c.Header, open) : null;
        var time = Time(c);
        var topicAndTime = time is null ? meta : meta is null ? time
            : Fill(meta, right: time.Margin(5));
        if (topicAndTime is not null) topicAndTime.HorizontalAlignment = HorizontalAlignment.Left;
        var words = V(0, topicAndTime,
            Said(c.Title, PDFont.BodyStrong, wrap: open, lines: open ? 0 : 2));
        return Fill(Click(words, pin, open ? "Collapse" : "Show message"),
            left: left,
            right: H(5, primary is not null ? ActionButton(entry, primary, primary.Style == PopupButtonStyle.Prominent) : null,
                primary?.Action is Core.PopupAction.Dismiss ? null : Close(entry),
                primary?.Id != QuietCopy(c)?.Id ? Copy(entry, pill: true) : null).Margin(7));
    }

    private FrameworkElement Row(PopupFeed feed, PopupFeed.Entry entry)
    {
        var c = entry.Content;
        var s = state(entry);
        var open = feed.IsOpen(entry) || s.Feedback?.Failed == true || s.Running is not null;
        var toggle = feed.CanToggle(entry);
        var title = V(0, c.Title == c.Header ? null : Topic(c.Header, open),
            Said(c.Title, PDFont.BodyStrong, wrap: open, lines: open ? 0 : 2));
        title.VerticalAlignment = VerticalAlignment.Center;
        var leading = H(7, toggle ? Icon(open ? PDGlyph.Down : PDGlyph.Right, 10, PDColor.SecondaryInk) : null,
            Signal(c, filled: true)).Margin(0, 0, 7);
        leading.Height = 28;
        leading.VerticalAlignment = VerticalAlignment.Top;
        var label = Fill(title, left: leading);
        FrameworkElement expansion = toggle ? Click(label, () => { if (feed.Toggle(c.Key)) refresh(); },
            $"{c.Header}: {c.Title}", open ? "Hides the message" : "Shows the message and its buttons") : label;
        var primary = Primary(c, includeDismiss: false);
        var trailing = H(5, Time(c), !open && primary is not null ? ActionButton(entry, primary) : null,
            !open && c.Buttons.Count(b => !IsDismiss(b) && !IsAgentCopy(b)) > 1
                ? IconButton(PDGlyph.More, "More Actions", () => { if (feed.Toggle(c.Key)) refresh(); }, pill: true) : null,
            open ? Copy(entry) : null, Close(entry)).Margin(12);
        trailing.Height = 28;
        trailing.VerticalAlignment = VerticalAlignment.Top;
        var row = Fill(expansion, right: trailing);
        var inset = toggle ? 17 : 0;
        return _cards[entry] = Surface(V(4, row, open ? Details(entry).Margin(inset) : null,
            open ? Actions(entry, includeDismiss: false, skipCopy: true)?.Margin(inset, 2) : null),
            PDColor.Surface, PDRadius.Quote, 8, 5);
    }

    private static FrameworkElement Topic(string text, bool open)
    {
        var words = Said(text, PDFont.Small, PDColor.SecondaryInk, wrap: open);
        return open ? words : new MiddleTopic(words, text);
    }

    private sealed class MiddleTopic : Decorator
    {
        private readonly TextBlock _text;
        private readonly string _full;

        internal MiddleTopic(TextBlock text, string full)
        {
            _text = text;
            _full = full;
            Child = text;
        }

        protected override Size MeasureOverride(Size constraint)
        {
            var text = _text;
            var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            text.Text = MiddleCut(_full, constraint.Width - text.Padding.Right, words =>
                new FormattedText(words, CultureInfo.CurrentCulture, text.FlowDirection, typeface, text.FontSize, Brushes.Black, dpi)
                    .WidthIncludingTrailingWhitespace);
            return base.MeasureOverride(constraint);
        }
    }

    internal static string MiddleCut(string words, double width, Func<string, double> measure)
    {
        if (measure(words) <= width || words.Length == 0) return words;
        var boundaries = StringInfo.ParseCombiningCharacters(words);
        var low = 0;
        var high = boundaries.Length - 1;
        var result = "…";
        while (low <= high)
        {
            var count = (low + high) / 2;
            var end = count / 2;
            var shortened = words[..boundaries[count - end]] + "…" +
                (end == 0 ? "" : words[boundaries[^end]..]);
            if (measure(shortened) <= width)
            {
                result = shortened;
                low = count + 1;
            }
            else high = count - 1;
        }
        return result;
    }

    private FrameworkElement Thread(IGrouping<(Guid? TopicId, string? Label), PopupFeed.Entry>[] groups, bool includeFirstTopic, bool mixed = false)
    {
        var result = V(5);
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (index > 0) result.Children.Add(Hairline().Margin(0, 3));
            if (index > 0 || includeFirstTopic) result.Children.Add(GroupName(group).Margin(10, 5, 0, 5));
            foreach (var entry in group)
            {
                var c = entry.Content;
                var title = c.Title != c.Header || c.Blocks.Count == 0 ? Said(c.Title, PDFont.BodyStrong, wrap: true) : null;
                var side = H(4, Signal(c), Time(c), Copy(entry)).Margin(6, -5, 0, -5);
                side.VerticalAlignment = VerticalAlignment.Top;
                var details = Details(entry);
                var top = Fill((UIElement?)title ?? details, right: side);
                result.Children.Add(_cards[entry] = Surface(V(3, top, title is null ? null : details, Actions(entry, includeDismiss: false,
                    skipCopy: true)?.Margin(0, 4)), mixed ? PDColor.Surface : PDColor.Soft, PDRadius.Quote, 9, 8));
            }
        }
        return result;
    }

    private FrameworkElement Details(PopupFeed.Entry entry)
    {
        var s = state(entry);
        return new PopupDetails(entry.Content, b => run(entry, b)).Draw(s.Expanded, () => { s.Expanded = !s.Expanded; refresh(); }, s.Picture);
    }

    private FrameworkElement? Actions(PopupFeed.Entry entry, bool includeDismiss, string? skip = null, bool skipCopy = false)
    {
        var c = entry.Content;
        var s = state(entry);
        // Keep one primary even when a plugin supplied several.
        var primary = c.Buttons.FirstOrDefault(b => b.Style == PopupButtonStyle.Prominent);
        var copy = skipCopy ? QuietCopy(c) : null;
        var buttons = c.Buttons.Where(b => b.Id != skip && b != copy && (!IsDismiss(b) || includeDismiss))
            .OrderBy(b => IsDismiss(b) ? 2 : ReferenceEquals(b, primary) ? 0 : 1).ToArray();
        if (buttons.Length == 0 && !s.Snoozable) return null;
        var agent = s.Snoozable ? buttons.FirstOrDefault(IsAgentCopy) : null;
        var controls = buttons.Where(b => !IsDismiss(b) && b != agent)
            .Select(b => ActionButton(entry, b, ReferenceEquals(b, primary))).ToArray();
        var more = new PDButton(s.MoreActions ? "Less" : "More", () => { s.MoreActions = !s.MoreActions; refresh(); },
            "More actions", small: true) { Focusable = false };
        PDButton? snoozeButton = null;
        FittingActions bar = null!;
        if (s.Snoozable)
        {
            var choice = PDSnooze.Button(delay => snooze?.Invoke(entry, delay));
            snoozeButton = new PDButton(choice.Text, () =>
            {
                IReadOnlyList<PDMenuEntry?> items = choice.Items!;
                if (bar.AgentInSnooze && agent is not null)
                {
                    var label = s.FeedbackId == agent.Id ? s.Feedback?.Label ?? agent.Label : agent.Label;
                    items = [.. items, null, new(label, () => run(entry, agent),
                        Glyph: label == AppModel.AgentCopied ? PDGlyph.Check : PDGlyph.Copy, Enabled: s.Running is null)];
                }
                openMenu?.Invoke(snoozeButton!, items);
            }, choice.Tip!, small: true, glyph: choice.Glyph, menu: true) { Focusable = false, IsEnabled = s.Running is null };
        }

        bar = new FittingActions(controls, more, s.MoreActions, snoozeButton, agent is null ? null : ActionButton(entry, agent));
        return buttons.FirstOrDefault(IsDismiss) is { } close
            ? Fill(bar, right: ActionButton(entry, close, ReferenceEquals(close, primary)).Margin(8))
            : bar;
    }

    private sealed class FittingActions(PDButton[] actions, PDButton more, bool expanded, PDButton? snooze, PDButton? agent) : Decorator
    {
        private int _shown = -1;
        internal bool AgentInSnooze { get; private set; }

        protected override Size MeasureOverride(Size constraint)
        {
            const double gap = 6;
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var action in actions) action.Measure(unbounded);
            more.Measure(unbounded);
            snooze?.Measure(unbounded);
            agent?.Measure(unbounded);
            var widths = actions.Select(a => a.DesiredSize.Width).ToArray();
            var reserved = snooze is null ? 0 : snooze.DesiredSize.Width + (actions.Length > 0 ? gap : 0);
            var agentInSnooze = agent is not null &&
                widths.Sum() + Math.Max(0, actions.Length - 1) * gap + reserved + gap + agent.DesiredSize.Width > constraint.Width;
            var shown = FittingActionCount(widths, more.DesiredSize.Width, gap, constraint.Width - reserved);
            if (shown != _shown || agentInSnooze != AgentInSnooze)
            {
                if (Child is Panel old) old.Children.Clear();
                var controls = (expanded ? actions : actions.Take(shown)).Cast<UIElement>().ToList();
                if (snooze is not null) controls.Add(snooze);
                if (agent is not null && !agentInSnooze) controls.Add(agent);
                if (shown < actions.Length) controls.Add(more);
                Child = new PDFlow(gap, [.. controls]);
                (_shown, AgentInSnooze) = (shown, agentInSnooze);
            }
            return base.MeasureOverride(constraint);
        }
    }

    private static int FittingActionCount(IReadOnlyList<double> widths, double more, double gap, double available)
    {
        if (widths.Sum() + Math.Max(0, widths.Count - 1) * gap <= available) return widths.Count;
        var shown = 0;
        while (shown < widths.Count && more + widths[shown] + gap <= available)
        {
            more += widths[shown] + gap;
            shown++;
        }
        return shown;
    }

    private PDButton ActionButton(PopupFeed.Entry entry, PopupContent.Button b, bool filled = false)
    {
        var s = state(entry);
        var feedback = s.FeedbackId == b.Id ? s.Feedback?.Label : null;
        var label = s.Running?.Id == b.Id ? "…" : feedback ?? b.Label;
        var button = MakeActionButton(entry.Content, b, () => run(entry, b), filled, keyboard: false);
        SetActionLabel(button, b, label);
        button.IsEnabled = s.Running is null || IsDismiss(b);
        return button;
    }

    internal static PDButton MakeActionButton(PopupContent content, PopupContent.Button b, Action run, bool filled, bool keyboard)
    {
        var kind = filled ? PDButtonKind.Filled : PDButtonKind.Quiet;
        var tip = IsAgentCopy(b) ? AppModel.AgentCopyTip : b.SenderHost is { } host ? $"From the message: {host}" : "";
        var button = new PDButton("", run, tip, kind, small: true) { Focusable = keyboard, MaxWidth = 220 };
        SetActionLabel(button, b, b.Label);
        if (filled)
        {
            button.Color(Control.BackgroundProperty, SignalColor(content));
            button.Color(Control.ForegroundProperty, Theme.OnSignal);
        }
        return button;
    }

    internal static void SetActionLabel(PDButton button, PopupContent.Button b, string label)
    {
        if (IsAgentCopy(b))
        {
            button.Label(label, label == AppModel.AgentCopied ? PDGlyph.Check : PDGlyph.Copy);
            button.Named(label, AppModel.AgentCopyTip);
            return;
        }
        var glyph = b.SenderHost is null ? null : b.Action is Core.PopupAction.Http ? PDGlyph.Refresh : PDGlyph.Open;
        button.Label(label, glyph);
        button.Named(b.SenderHost is { } sender ? $"{label}, {(b.Action is Core.PopupAction.Http ? "request to" : "link to")} {sender}" : label);
    }

    private FrameworkElement? Copy(PopupFeed.Entry entry, bool pill = false)
    {
        if (QuietCopy(entry.Content) is not { } button) return null;
        var s = state(entry);
        if (s.FeedbackId == button.Id || s.Running?.Id == button.Id) return ActionButton(entry, button);
        var copy = IconButton(PDGlyph.Copy, "Copy the message", () => run(entry, button), pill);
        copy.IsEnabled = s.Running is null;
        return copy;
    }

    private FrameworkElement Close(PopupFeed.Entry entry) => IconButton(PDGlyph.Close, "Dismiss", () => dismiss(entry));

    private static Border Surface(UIElement child, string color, double radius, double x = 0, double y = 0)
    {
        var surface = Box(child, color, radius, x, y, PDLook.HighContrast ? PDColor.Ink : PDColor.Stroke);
        if (PDLook.HighContrast) surface.BorderThickness = new Thickness(2);
        return surface;
    }

    private static PDButton Click(UIElement label, Action action, string name, string help = "") =>
        new PDButton("", action, help, PDButtonKind.Plain)
        {
            Content = label, Focusable = false, Height = double.NaN, MinHeight = 28,
            Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
        }.Named(name, help);

    private static PDButton IconButton(string glyph, string name, Action run, bool pill = false)
    {
        var button = PDButton.OnlyIcon(glyph, name, run, pill ? PDButtonKind.Quiet : PDButtonKind.OnHero, 12);
        if (!pill) button.Color(Control.ForegroundProperty, PDColor.SecondaryInk);
        button.Focusable = false;
        button.Width = pill ? 34 : 24;
        return button;
    }

    private static PDStack Source() =>
        H(5, PDLook.AppIcon is { } icon ? new Image { Source = icon, Width = 15, Height = 15 } : null,
            Text("NtfyBar", PDFont.SmallStrong, PDColor.SecondaryInk), Text("·", PDFont.Meta, PDColor.SecondaryInk));

    private static PDStack GroupName(IGrouping<(Guid? TopicId, string? Label), PopupFeed.Entry> group) =>
        H(6, Icon(PDGlyph.Inbox, 12, PDColor.SecondaryInk), Said(group.First().Content.Header, PDFont.BodyStrong),
            group.Count() > 1 ? Text($"· {group.Count()} messages", PDFont.Small, PDColor.SecondaryInk) : null);

    private static TextBlock? Time(PopupContent c) => c.Date is { } date
        ? Text(date.ToLocalTime().ToString("t"), PDFont.Small, PDColor.SecondaryInk) : null;

    private static FrameworkElement? Signal(PopupContent c, bool filled = false)
    {
        if (c.Priority == 3 && !filled) return null;
        var word = c.Priority is { } priority ? PopupContent.PriorityInfo(priority).Word : "";
        if (word.Length == 0 && !filled) return null;
        var glyph = c.Priority switch
        {
            5 => PDGlyph.Warning,
            4 => PDGlyph.Important,
            1 or 2 => PDGlyph.Down,
            3 => PDGlyph.Bell,
            _ => c.Icon.StartsWith("rectangle.stack", StringComparison.Ordinal) ? PDGlyph.Inbox : PDGlyph.Info,
        };
        var ink = SignalColor(c);
        if (filled)
        {
            var pill = new PDPill(word, glyph, Role(c), filled: true);
            pill.Color(Border.BackgroundProperty, ink);
            foreach (FrameworkElement child in ((PDStack)pill.Child).Children)
                child.Color(TextBlock.ForegroundProperty, Theme.OnSignal);
            return pill;
        }
        return H(4, Icon(glyph, 11, ink), Text(word, PDFont.SmallStrong, PDColor.SecondaryInk));
    }

    private static PopupContent.Button? QuietCopy(PopupContent content) =>
        content.Buttons.FirstOrDefault(b => b.Id == "copy" && b.Label == "Copy" && b.Action is Core.PopupAction.Copy);
    private static bool IsAgentCopy(PopupContent.Button b) => b.Action is Core.PopupAction.CopyForAgent;
    private static bool IsDismiss(PopupContent.Button b) => b.Action is Core.PopupAction.Dismiss;
    private static PopupContent.Button? Primary(PopupContent content, bool includeDismiss = true)
    {
        var buttons = content.Buttons.Where(b => !IsAgentCopy(b) && (includeDismiss || !IsDismiss(b)));
        return buttons.FirstOrDefault(b => b.Style == PopupButtonStyle.Prominent) ?? buttons.FirstOrDefault();
    }

    internal static PDRole Role(PopupContent content) => content.Accent switch
    {
        PopupAccent.Critical => PDRole.Fix,
        PopupAccent.Warning => PDRole.Turn,
        PopupAccent.Success => PDRole.Ready,
        _ => PDRole.News,
    };

    private static string SignalColor(PopupContent content) => content.Accent switch
    {
        PopupAccent.Critical => Theme.Critical,
        PopupAccent.Warning => Theme.Warning,
        PopupAccent.Success => Theme.Success,
        _ => Theme.Info,
    };
}
