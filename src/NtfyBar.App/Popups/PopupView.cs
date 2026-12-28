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
    internal bool Expanded, MoreActions;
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
    Action pin) : UserControl
{
    internal const double PreferredWidth = 520;

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    internal static FrameworkElement Picture(PopupFeed feed, bool compactOpen = true, double maxHeight = 590)
    {
        var states = feed.Items.ToDictionary(e => e, _ => new PopupMessageViewState());
        var view = new PopupView(e => states[e], (_, _) => { }, _ => { }, () => { }, () => { }, () => { }, () => { });
        view.Draw(feed, PreferredWidth, maxHeight, compactOpen);
        return view;
    }

    private ScrollViewer? _scroll;

    internal void Draw(PopupFeed feed, double width, double height, bool compactOpen)
    {
        var offset = _scroll?.VerticalOffset ?? 0;
        Width = Math.Max(1, Math.Min(PreferredWidth, width));
        Focusable = false;
        UseLayoutRounding = true;
        var newest = feed.Items.Last();
        var style = feed.Mode == PopupMode.Single ? newest.Style : AlertStyle.Thread;
        var compact = style is AlertStyle.Capsule or AlertStyle.Island;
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
                    body = V(6, Details(entry), Actions(entry, includeDismiss: style == AlertStyle.Island,
                        skip: style == AlertStyle.Capsule ? Primary(entry.Content)?.Id : null));
            }
            else
            {
                var c = entry.Content;
                var plain = style == AlertStyle.Thread;
                header = Fill(Said(c.Header, PDFont.BodyStrong, wrap: true).Heading(2),
                    left: H(7, Source(), plain ? null : Signal(c, filled: true)).Margin(0, 0, 7),
                    right: H(4, plain ? Signal(c) : null, Time(c), plain ? Copy(entry) : null,
                        plain || !c.Buttons.Any(IsDismiss) ? Close(entry) : null));
                body = V(6, c.Title == c.Header ? null : Said(c.Title, PDFont.Title, wrap: true), Details(entry),
                    Actions(entry, includeDismiss: !plain, skip: plain ? QuietCopy(c)?.Id : null));
            }

            header.Margin(13, 7, 10, body is null ? 7 : 4);
            body?.Margin(13, 0, 12, 12);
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
            header = Fill(Text(words, PDFont.BodyStrong).Heading(2), left: Source().Margin(0, 0, 7),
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
            if (feed.Threads().ToArray() is { Length: > 0 } groups) list.Children.Add(Thread(groups, includeFirstTopic: true));
            body = list.Margin(7, 0, 7, 7);
        }

        _scroll = body is null ? null : new ScrollViewer
        {
            Content = body, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        // A long title or topic can grow beyond the work area too. Scroll the header with the body in that case.
        var limit = Math.Max(1, height);
        header.Measure(new Size(Width - Math.Min(2, Width), double.PositiveInfinity));
        FrameworkElement content;
        if (header.DesiredSize.Height + 55 >= limit)
        {
            _scroll ??= new ScrollViewer { Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _scroll.Content = V(0, header, body);
            content = _scroll;
        }
        else content = Fill((UIElement?)_scroll ?? new Border(), top: header);

        var radius = compact && !compactOpen ? 22 : hero ? 19 : PDRadius.Card;
        Content = Surface(content, hero ? PDColor.Hero : PDColor.Surface, radius);
        MaxHeight = limit;
        if (_scroll is not null && offset > 0) _scroll.ScrollToVerticalOffset(offset);
    }

    internal void Announce(PopupContent content)
    {
        var announcement = Announcement(content);
        UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantAll, announcement, content.Key);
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
        var primary = capsule ? Primary(c) : null;
        var words = V(0, c.Title == c.Header ? null : Said(c.Header, PDFont.Small, PDColor.SecondaryInk, wrap: open),
            Said(c.Title, PDFont.SmallStrong, wrap: open, lines: open ? 0 : 2));
        return Fill(Click(words, pin, open ? "Collapse" : "Show message"),
            left: H(6, Source(), Signal(c, filled: true)).Margin(0, 0, 7),
            right: H(5, Time(c),
                primary is not null ? ActionButton(entry, primary, primary.Style == PopupButtonStyle.Prominent) : null,
                capsule && !open && primary?.Id != QuietCopy(c)?.Id ? Copy(entry) : null,
                capsule ? primary?.Action is Core.PopupAction.Dismiss ? null : Close(entry)
                    : open && c.Buttons.Any(IsDismiss) ? null : Close(entry)));
    }

    private FrameworkElement Row(PopupFeed feed, PopupFeed.Entry entry)
    {
        var c = entry.Content;
        var s = state(entry);
        var open = feed.IsOpen(entry) || s.Feedback?.Failed == true || s.Running is not null;
        var toggle = feed.CanToggle(entry);
        var title = V(0, c.Title == c.Header ? null : Said(c.Header, PDFont.Small, PDColor.SecondaryInk, wrap: open),
            Said(c.Title, PDFont.BodyStrong, wrap: open, lines: open ? 0 : 2));
        var label = Fill(title, left: H(6, toggle ? Icon(open ? PDGlyph.Down : PDGlyph.Right, 10, PDColor.SecondaryInk) : null,
            Signal(c, filled: true)).Margin(0, 0, 7));
        FrameworkElement expansion = toggle ? Click(label, () => { if (feed.Toggle(c.Key)) refresh(); },
            $"{c.Header}: {c.Title}", open ? "Hides the message" : "Shows the message and its buttons") : label;
        var primary = Primary(c, includeDismiss: false);
        var row = Fill(expansion, right: H(5, Time(c), !open && primary is not null ? ActionButton(entry, primary) : null,
            !open && c.Buttons.Count(b => !IsDismiss(b)) > 1
                ? IconButton(PDGlyph.More, "More Actions", () => { if (feed.Toggle(c.Key)) refresh(); }) : null,
            open ? Copy(entry) : null, Close(entry)));
        return Surface(V(4, row, open ? Details(entry) : null,
            open ? Actions(entry, includeDismiss: false, skip: QuietCopy(c)?.Id) : null), PDColor.Surface, PDRadius.Quote, 8, 4);
    }

    private FrameworkElement Thread(IGrouping<(Guid? TopicId, string? Label), PopupFeed.Entry>[] groups, bool includeFirstTopic)
    {
        var result = V(5);
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (index > 0) result.Children.Add(Hairline().Margin(0, 3));
            if (index > 0 || includeFirstTopic) result.Children.Add(GroupName(group).Margin(7, 3));
            foreach (var entry in group)
            {
                var c = entry.Content;
                var title = c.Title != c.Header || c.Blocks.Count == 0 ? Said(c.Title, PDFont.BodyStrong, wrap: true) : null;
                var side = H(4, Signal(c), Time(c), Copy(entry));
                var details = Details(entry);
                var top = Fill((UIElement?)title ?? details, right: side);
                result.Children.Add(Surface(V(4, top, title is null ? null : details, Actions(entry, includeDismiss: false,
                    skip: QuietCopy(c)?.Id)), PDColor.Soft, PDRadius.Quote, 8, 4));
            }
        }
        return result;
    }

    private FrameworkElement Details(PopupFeed.Entry entry)
    {
        var s = state(entry);
        return new PopupDetails(entry.Content, b => run(entry, b)).Draw(s.Expanded, () => { s.Expanded = !s.Expanded; refresh(); }, s.Picture);
    }

    private FrameworkElement? Actions(PopupFeed.Entry entry, bool includeDismiss, string? skip = null)
    {
        var c = entry.Content;
        var s = state(entry);
        // Keep one primary even when a plugin supplied several.
        var primary = c.Buttons.FirstOrDefault(b => b.Style == PopupButtonStyle.Prominent);
        var buttons = c.Buttons.Where(b => b.Id != skip && (!IsDismiss(b) || includeDismiss))
            .OrderBy(b => IsDismiss(b) ? 2 : ReferenceEquals(b, primary) ? 0 : 1).ToArray();
        if (buttons.Length == 0) return null;
        var other = buttons.Where(b => !IsDismiss(b)).ToArray();
        var hasOverflow = other.Length > 3;
        var shown = hasOverflow && !s.MoreActions ? other.Take(2) : other;
        var controls = shown.Select(b => (UIElement)ActionButton(entry, b, ReferenceEquals(b, primary))).ToList();
        if (hasOverflow)
            controls.Add(new PDButton(s.MoreActions ? "Less" : "More", () => { s.MoreActions = !s.MoreActions; refresh(); },
                "More actions", small: true) { Focusable = false });

        var bar = new PDFlow(6, [.. controls]);
        return buttons.FirstOrDefault(IsDismiss) is { } close
            ? Fill(bar, right: ActionButton(entry, close, ReferenceEquals(close, primary)).Margin(8))
            : bar;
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
        var kind = filled ? PDButtonKind.Filled : b.Style == PopupButtonStyle.Destructive ? PDButtonKind.Danger : PDButtonKind.Quiet;
        var tip = b.SenderHost is { } host ? $"From the message: {host}" : "";
        var button = new PDButton("", run, tip, kind, small: true) { Focusable = keyboard, MaxWidth = 220 };
        SetActionLabel(button, b, b.Label);
        if (filled)
        {
            button.Color(Control.BackgroundProperty, SignalColor(content));
            button.Color(Control.ForegroundProperty, content.Accent == PopupAccent.Success ? PDColor.CircleInk : Theme.OnSignal);
        }
        return button;
    }

    internal static void SetActionLabel(PDButton button, PopupContent.Button b, string label)
    {
        var glyph = b.SenderHost is null ? null : b.Action is Core.PopupAction.Http ? PDGlyph.Refresh : PDGlyph.Open;
        button.Label(label, glyph);
        button.Named(b.SenderHost is { } sender ? $"{label}, {(b.Action is Core.PopupAction.Http ? "request to" : "link to")} {sender}" : label);
    }

    private FrameworkElement? Copy(PopupFeed.Entry entry)
    {
        if (QuietCopy(entry.Content) is not { } button) return null;
        var s = state(entry);
        if (s.FeedbackId == button.Id || s.Running?.Id == button.Id) return ActionButton(entry, button);
        var copy = IconButton(PDGlyph.Copy, "Copy the message", () => run(entry, button));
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

    private static PDButton IconButton(string glyph, string name, Action run)
    {
        var button = PDButton.OnlyIcon(glyph, name, run, PDButtonKind.OnHero, 12)
            .Color(Control.ForegroundProperty, PDColor.SecondaryInk);
        button.Focusable = false;
        button.Width = 24;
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
            if (c.Accent != PopupAccent.Success)
            {
                pill.Color(Border.BackgroundProperty, ink);
                foreach (FrameworkElement child in ((PDStack)pill.Child).Children)
                    child.Color(TextBlock.ForegroundProperty, Theme.OnSignal);
            }
            return pill;
        }
        return H(4, Icon(glyph, 11, ink), Text(word, PDFont.SmallStrong, PDColor.SecondaryInk));
    }

    private static PopupContent.Button? QuietCopy(PopupContent content) =>
        content.Buttons.FirstOrDefault(b => b.Id == "copy" && b.Label == "Copy" && b.Action is Core.PopupAction.Copy);
    private static bool IsDismiss(PopupContent.Button b) => b.Action is Core.PopupAction.Dismiss;
    private static PopupContent.Button? Primary(PopupContent content, bool includeDismiss = true)
    {
        var buttons = content.Buttons.Where(b => includeDismiss || !IsDismiss(b));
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
        PopupAccent.Success => PDColor.RoleCircle(PDRole.Ready),
        _ => Theme.Info,
    };
}
