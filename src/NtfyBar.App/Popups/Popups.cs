using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;

namespace NtfyBar.App;

internal sealed class Popups : IPopups
{
    private readonly PopupFeed _feed = new();
    private readonly PDSnoozes _snoozes = new();
    private readonly PopupInteraction _interaction;
    private readonly Action _openHistory;
    private readonly Func<PopupVisibility> _systemVisibility;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Dictionary<PopupFeed.Entry, PopupMessageViewState> _states = [];
    private readonly List<(PopupFeed.Entry Entry, PopupContent Content)> _announcements = [];
    private (PopupFeed Feed, PDPopupSpot Spot)? _preview;
    private PopupFeed? _drawnFeed;
    private PDPopupSpot? _feedSpot, _drawnSpot;
    private PopupView? _view;
    private PDPopup? _window;
    private Rect _room;
    private PopupPosition _shownPosition;
    private bool _override, _hoverOpen, _pinned, _sessionLocked, _deferDraw;
    private DispatcherOperation? _drawing;

    public Popups(PopupAction perform, Action openHistory, Func<PopupVisibility>? systemVisibility = null)
    {
        (_interaction, _openHistory) = (new PopupInteraction(perform), openHistory);
        _systemVisibility = systemVisibility ?? SystemVisibility;
        _tick.Tick += (_, _) =>
        {
            if (_feed.SetVisibility(CurrentVisibility())) { DrawSoon(); return; }
            Activity();
            if (Holding) return;
            var dropped = DropIneligibleReplays();
            var expired = _feed.Expire();
            if (expired) EndEmptyFeed();
            if (expired || dropped || _deferDraw || _room != CurrentRoom() ||
                _feed.Items.Any(entry => State(entry).Snoozable != (State(entry).Replay?.IsUnread() == true)))
                DrawSoon();
        };
    }

    private bool Holding => _window?.MenuIsOpen == true || _drawnSpot?.IsDragging == true;

    private Rect CurrentRoom(PDPopupSpot? spot = null) =>
        (spot ?? _drawnSpot)?.Room ?? PDScreen.Room(_view is null ? null : Window.GetWindow(_view));

    public int Count => !_feed.HasEntries && _preview is null ? 0 : 1;

    public void SetSessionLocked(bool locked)
    {
        _dispatcher.VerifyAccess();
        _sessionLocked = locked;
        if (locked)
        {
            _feed.SetVisibility(PopupVisibility.Hidden);
            CloseWindow();
        }
        DrawSoon();
    }

    private PopupVisibility CurrentVisibility() => _sessionLocked ? PopupVisibility.Hidden : _systemVisibility();

    private static PopupVisibility SystemVisibility()
    {
        if (SHQueryUserNotificationState(out var state) < 0) return PopupVisibility.All;
        return state switch
        {
            1 => PopupVisibility.Hidden,
            3 or 4 => PopupVisibility.OverFullScreen,
            _ => PopupVisibility.All,
        };
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    public void Show(PopupContent content, AlertStyle style, GroupRows rows, PopupReplay? replay = null, bool reopening = false)
    {
        _dispatcher.VerifyAccess();
        if (reopening) _snoozes.Cancel(content.Key);
        if (_snoozes.Contains(content.Key)) return;
        _preview = null;
        _feedSpot ??= new();
        var old = _feed.Find(content.Key)?.Content;
        _feed.RowMode = rows;
        var entry = _feed.Add(content, style);
        if (old is null) _announcements.Add((entry, content));
        var state = State(entry);
        state.Replay = replay;
        state.WaitingForReplay = false;
        if (old != content)
        {
            state.FeedbackId = null;
            state.Feedback = null;
        }
        if (old?.Attachment?.LocalPath != content.Attachment?.LocalPath || state.Picture is { IsCompletedSuccessfully: true, Result: null })
            state.Picture = null;
        LoadPicture(entry, state);
        DrawSoon();
    }

    public void ShowPreview(PopupUrgency urgency, AlertStyle style)
    {
        _dispatcher.VerifyAccess();
        var preview = new PopupFeed();
        _preview = (preview, new());
        var sample = PopupFixtures.Content(urgency);
        preview.Add(sample with { Key = "preview", IsPreview = true, TimeoutSec = 0, Position = PopupPosition.TopCenter,
            Buttons = [.. sample.Buttons.Where(b => b.Action is not Core.PopupAction.CopyForAgent)] }, style);
        DrawSoon();
    }

    public bool Contains(PopupContent content) => ReferenceEquals(_feed.Find(content.Key)?.Content, content);

    public void Dismiss(string key)
    {
        _dispatcher.VerifyAccess();
        if (_preview?.Feed.Find(key) is not null) _preview = null;
        else if (!Remove(key)) return;
        DrawSoon();
    }

    public void DismissAll()
    {
        _dispatcher.VerifyAccess();
        _preview = null;
        _feed.Clear();
        EndEmptyFeed();
        DrawSoon();
    }

    public void Stop()
    {
        _snoozes.CancelAll();
        DismissAll();
        CloseWindow();
        _tick.Stop();
    }

    private bool Remove(string key, bool triage = false)
    {
        if (!_feed.Remove(key, triage)) return false;
        EndEmptyFeed();
        return true;
    }

    private void EndEmptyFeed()
    {
        if (!_feed.HasEntries) _feedSpot = null;
    }

    internal void Snooze(string key, TimeSpan delay)
    {
        _dispatcher.VerifyAccess();
        if (_feed.Find(key) is not { } entry || State(entry).Replay is not { } replay || !replay.IsUnread()) return;
        var (content, style) = (entry.Content, entry.Style);
        // shortcut: snoozing only hides this card. The timer and the original card live in memory.
        _snoozes.Later(key, delay, () =>
        {
            if (!replay.IsUnread() || !replay.CanReplay()) return;
            Show(content, style, _feed.RowMode, replay);
            if (_feed.Find(key) is { } returned) State(returned).WaitingForReplay = true;
        });
        Dismiss(key);
    }

    // Windows can hold the card back after it wakes. Check again before it becomes visible.
    private bool DropIneligibleReplays()
    {
        var dropped = false;
        foreach (var entry in _feed.Items.ToArray())
        {
            var state = State(entry);
            if (state.WaitingForReplay && state.Replay is { } replay && (!replay.IsUnread() || !replay.CanReplay()))
                dropped |= Remove(entry.Content.Key);
        }
        return dropped;
    }

    /// <summary>The same message and actions for an expanded row in Recent, with ordinary keyboard focus.</summary>
    internal FrameworkElement PanelContent(PopupContent content)
    {
        _dispatcher.VerifyAccess();
        var busy = false;
        var primary = content.Buttons.FirstOrDefault(b => b.Style == PopupButtonStyle.Prominent);
        var actions = new PDFlow(6);
        foreach (var action in content.Buttons)
        {
            PDButton control = null!;
            control = PopupView.MakeActionButton(content, action, () => _ = Activate(action, control),
                ReferenceEquals(action, primary), keyboard: true);
            actions.Children.Add(control);
        }
        return PD.V(7, new PopupDetails(content, button => _ = Activate(button, null), keyboard: true).Draw(expanded: true), actions);

        async Task Activate(PopupContent.Button button, PDButton? control)
        {
            if (busy) return;
            busy = true;
            if (control is not null)
            {
                control.Tag = null;
                PopupView.SetActionLabel(control, button, "…");
            }
            var result = await _interaction.Run(content, button);
            busy = false;
            if (result.Close) Dismiss(content.Key);
            if (control is null) return;
            PopupView.SetActionLabel(control, button, result.Label ?? button.Label);
            if (result.Failed || result.Label is null) return;
            control.Tag = result;
            await Task.Delay(PopupInteraction.FeedbackTime(button));
            if (ReferenceEquals(control.Tag, result)) PopupView.SetActionLabel(control, button, button.Label);
        }
    }

    private void DrawSoon()
    {
        if (_drawing is not null || _dispatcher.HasShutdownStarted) return;
        _drawing = _dispatcher.InvokeAsync(Draw, DispatcherPriority.Background);
    }

    private void Draw()
    {
        _drawing = null;
        var visibility = CurrentVisibility();
        _feed.SetVisibility(visibility);
        if (visibility != PopupVisibility.Hidden && Holding)
        {
            _deferDraw = true;
            return;
        }
        _deferDraw = false;
        DropIneligibleReplays();
        var displayed = _preview?.Feed ?? _feed;
        foreach (var entry in _states.Keys.ToArray())
            if (!Contains(displayed, entry) && !Contains(_feed, entry)) _states.Remove(entry);

        if (visibility == PopupVisibility.Hidden || displayed.Count == 0)
        {
            CloseWindow();
            if (!_feed.HasEntries && _preview is null) _announcements.Clear();
            if (_sessionLocked || (!_feed.HasEntries && _preview is null)) _tick.Stop();
            else _tick.Start();
            return;
        }

        _tick.Start();
        var spot = _preview?.Spot ?? _feedSpot;
        var bypass = _preview is not null || visibility == PopupVisibility.OverFullScreen;
        var fresh = _window is null || _drawnFeed != displayed || _drawnSpot != spot ||
            _override != bypass || _shownPosition != displayed.Position;
        if (fresh)
        {
            CloseWindow();
            (_drawnFeed, _drawnSpot, _override, _shownPosition) = (displayed, spot, bypass, displayed.Position);
            var newView = new PopupView(State, (entry, button) => _ = Run(entry, button), DismissFromCard, DismissFromBlock,
                _openHistory, DrawSoon, () => { _pinned = !_pinned; DrawSoon(); },
                (entry, delay) => Snooze(entry.Content.Key, delay), OpenMenu);
            _view = newView;
            PDLook.Changed += DrawSoon;
            newView.Loaded += (_, _) => { if (_view == newView) Activity(); };
            newView.IsVisibleChanged += (_, _) => { if (_view == newView) Activity(); };
            newView.MouseEnter += (_, _) => { if (_view == newView) Activity(); };
            newView.MouseLeave += (_, _) => { if (_view == newView) Activity(); };
        }

        _room = CurrentRoom(spot);
        foreach (var entry in displayed.Items)
        {
            var state = State(entry);
            state.Snoozable = state.Replay?.IsUnread() == true;
        }
        var view = _view!;
        var lead = State(displayed.Items.Last());
        view.Draw(displayed, _room.Width - 26, Math.Min(590, _room.Height - 28),
            _hoverOpen || _pinned || lead.Running is not null || lead.Feedback is not null);
        var envelope = new PDPopupContent(new PDSign(PDRole.News, PDGlyph.Bell, 24), "")
        {
            Look = PDPopupLook.Own,
            Place = displayed.Position == PopupPosition.TopCenter ? PDPopupPlace.Top : PDPopupPlace.Corner,
            Body = view,
            Opened = open =>
            {
                if (_view != view || _hoverOpen == open) return;
                _hoverOpen = open;
                if (_drawnFeed is { Mode: PopupMode.Single } && _drawnFeed.Items.Last().Style is AlertStyle.Capsule or AlertStyle.Island)
                    DrawSoon();
            },
        };

        if (_window is { } current) current.Update(envelope, now: true);
        else _window = bypass ? PDPopup.Preview(envelope, 0, spot: spot) : PDPopup.Show(envelope, closed: _ =>
        {
            if (_view != view) return;
            CloseWindow();
            DrawSoon();
        }, spot: spot);
        Activity();
    }

    private void OpenMenu(FrameworkElement from, IReadOnlyList<PDMenuEntry?> items)
    {
        if (_window is not { } popup) return;
        popup.OpenMenu(from, items, closed: () =>
        {
            if (_window != popup) return;
            Activity();
            DrawSoon();
        });
        if (popup.MenuIsOpen) Activity();
    }

    private void Activity()
    {
        var visible = _drawnFeed == _feed && _view is { IsLoaded: true, IsVisible: true };
        _feed.SetActivity(visible, Holding || _view?.IsMouseOver == true);
        if (!visible || Holding || _drawing is not null || _deferDraw || _announcements.Count == 0) return;
        if (DropIneligibleReplays()) DrawSoon();
        var displayed = _feed.Items.ToHashSet();
        foreach (var (entry, content) in _announcements)
            if (displayed.Contains(entry))
            {
                State(entry).WaitingForReplay = false;
                _view!.Announce(content);
            }
        _announcements.RemoveAll(a => displayed.Contains(a.Entry) || !Contains(_feed, a.Entry));
    }

    private void CloseWindow()
    {
        var window = _window;
        _feed.SetActivity(visible: false, pointerOver: false);
        if (_view is not null) PDLook.Changed -= DrawSoon;
        (_window, _view, _drawnFeed, _drawnSpot) = (null, null, null, null);
        (_pinned, _hoverOpen) = (false, false);
        window?.Close();
    }

    private PopupMessageViewState State(PopupFeed.Entry entry)
    {
        if (!_states.TryGetValue(entry, out var state)) _states[entry] = state = new();
        return state;
    }

    private void LoadPicture(PopupFeed.Entry entry, PopupMessageViewState state)
    {
        if (state.Picture is not null || entry.Content.Attachment?.LocalPath is not { Length: > 0 } path) return;
        var loading = state.Picture = PopupImage.Load(path);
        _ = UpdateWhenReady();

        async Task UpdateWhenReady()
        {
            if (await loading.ConfigureAwait(false) is null || _dispatcher.HasShutdownStarted) return;
            await _dispatcher.InvokeAsync(() =>
            {
                if (state.Picture == loading && Contains(_feed, entry)) DrawSoon();
            });
        }
    }

    private static bool Contains(PopupFeed? feed, PopupFeed.Entry entry) => feed?.Find(entry.Content.Key) == entry;

    private async Task Run(PopupFeed.Entry entry, PopupContent.Button button)
    {
        if (Contains(_preview?.Feed, entry))
        {
            if (button.Action is Core.PopupAction.Open) return;
            Dismiss(entry.Content.Key);
            return;
        }
        if (!Contains(_feed, entry)) return;
        var state = State(entry);
        if (state.Running is not null)
        {
            if (button.Action is Core.PopupAction.Dismiss) DismissFromCard(entry);
            return;
        }

        var content = entry.Content;
        var pluginButton = button.Action is Core.PopupAction.Plugin;
        if (pluginButton) _feed.Hold(entry, held: true);
        state.Running = button;
        state.Feedback = null;
        DrawSoon();
        var result = await _interaction.Run(content, button);
        if (!Contains(_feed, entry)) return;
        state.Running = null;
        if (pluginButton && !result.Failed) _feed.Hold(entry, held: false);
        var stillPresent = entry.Content == content || entry.Content.Buttons.Contains(button);
        if (result.Close && (stillPresent || button.Clears))
        {
            Remove(content.Key, triage: button.Action is Core.PopupAction.Dismiss);
            DrawSoon();
            return;
        }
        if (stillPresent && content.Buttons.Contains(button))
        {
            state.FeedbackId = button.Id;
            state.Feedback = result;
            if (button.Action is Core.PopupAction.CopyForAgent && !result.Failed)
                _view?.Announce(AppModel.AgentCopied, content.Key);
        }
        DrawSoon();
        if (result.Failed || state.Feedback != result) return;
        await Task.Delay(PopupInteraction.FeedbackTime(button));
        if (!Contains(_feed, entry) || !ReferenceEquals(state.Feedback, result)) return;
        state.Feedback = null;
        state.FeedbackId = null;
        DrawSoon();
    }

    private void DismissFromCard(PopupFeed.Entry entry)
    {
        if (Contains(_preview?.Feed, entry))
        {
            Dismiss(entry.Content.Key);
            return;
        }
        if (!Contains(_feed, entry)) return;
        Remove(entry.Content.Key, triage: true);
        NotifyDismissed(entry);
        DrawSoon();
    }

    private void DismissFromBlock()
    {
        foreach (var entry in _feed.Items.ToArray())
        {
            Remove(entry.Content.Key);
            NotifyDismissed(entry);
        }
        DrawSoon();
    }

    private void NotifyDismissed(PopupFeed.Entry entry)
    {
        if (entry.Content.Buttons.FirstOrDefault(b => b.Action is Core.PopupAction.Dismiss) is { } button)
            _ = _interaction.Run(entry.Content, button);
    }
}
