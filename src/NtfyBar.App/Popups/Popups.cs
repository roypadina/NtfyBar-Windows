using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;

namespace NtfyBar.App;

internal sealed class Popups : IPopups
{
    private readonly PopupFeed _feed = new();
    private readonly PopupInteraction _interaction;
    private readonly Action _openHistory;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Dictionary<PopupFeed.Entry, PopupMessageViewState> _states = [];
    private readonly List<(PopupFeed.Entry Entry, PopupContent Content)> _announcements = [];
    private PopupFeed? _preview;
    private PopupFeed? _drawnFeed;
    private PopupView? _view;
    private PDPopup? _window;
    private Rect _room;
    private PopupPosition _shownPosition;
    private bool _override, _hoverOpen, _pinned, _sessionLocked;
    private DispatcherOperation? _drawing;

    public Popups(PopupAction perform, Action openHistory)
    {
        (_interaction, _openHistory) = (new PopupInteraction(perform), openHistory);
        _tick.Tick += (_, _) =>
        {
            if (_feed.SetVisibility(CurrentVisibility())) { DrawSoon(); return; }
            Activity();
            if (_feed.Expire() || _room != PDScreen.Room()) DrawSoon();
        };
    }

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

    private PopupVisibility CurrentVisibility()
    {
        if (_sessionLocked) return PopupVisibility.Hidden;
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

    public void Show(PopupContent content, AlertStyle style, GroupRows rows)
    {
        _dispatcher.VerifyAccess();
        _preview = null;
        var old = _feed.Find(content.Key)?.Content;
        _feed.RowMode = rows;
        var entry = _feed.Add(content, style);
        if (old is null) _announcements.Add((entry, content));
        var state = State(entry);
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
        _preview = new();
        var sample = PopupFixtures.Content(urgency);
        _preview.Add(sample with { Key = "preview", IsPreview = true, TimeoutSec = 0, Position = PopupPosition.TopCenter,
            Buttons = [.. sample.Buttons.Where(b => b.Action is not Core.PopupAction.CopyForAgent)] }, style);
        DrawSoon();
    }

    public bool Contains(PopupContent content) => ReferenceEquals(_feed.Find(content.Key)?.Content, content);

    public void Dismiss(string key)
    {
        _dispatcher.VerifyAccess();
        if (_preview?.Find(key) is not null) _preview = null;
        else if (!_feed.Remove(key)) return;
        DrawSoon();
    }

    public void DismissAll()
    {
        _dispatcher.VerifyAccess();
        _preview = null;
        _feed.Clear();
        DrawSoon();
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
        var displayed = _preview ?? _feed;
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
        _room = PDScreen.Room();
        // The kit exposes its non-activating window without the notification hold through Preview.
        var bypass = _preview is not null || visibility == PopupVisibility.OverFullScreen;
        var fresh = _window is null || _drawnFeed != displayed || _override != bypass || _shownPosition != displayed.Position;
        if (fresh)
        {
            CloseWindow();
            (_drawnFeed, _override, _shownPosition) = (displayed, bypass, displayed.Position);
            var newView = new PopupView(State, (entry, button) => _ = Run(entry, button), DismissFromCard, DismissFromBlock,
                _openHistory, DrawSoon, () => { _pinned = !_pinned; DrawSoon(); });
            _view = newView;
            PDLook.Changed += DrawSoon;
            newView.Loaded += (_, _) => { if (_view == newView) Activity(); };
            newView.IsVisibleChanged += (_, _) => { if (_view == newView) Activity(); };
            newView.MouseEnter += (_, _) => { if (_view == newView) Activity(); };
            newView.MouseLeave += (_, _) => { if (_view == newView) Activity(); };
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
        else _window = bypass ? PDPopup.Preview(envelope, 0) : PDPopup.Show(envelope, closed: _ =>
        {
            if (_view != view) return;
            CloseWindow();
            DrawSoon();
        });
        Activity();
    }

    private void Activity()
    {
        var visible = _drawnFeed == _feed && _view is { IsLoaded: true, IsVisible: true };
        _feed.SetActivity(visible, _view?.IsMouseOver == true);
        if (!visible || _announcements.Count == 0) return;
        var displayed = _feed.Items.ToHashSet();
        foreach (var (entry, content) in _announcements)
            if (displayed.Contains(entry)) _view!.Announce(content);
        _announcements.RemoveAll(a => displayed.Contains(a.Entry) || !Contains(_feed, a.Entry));
    }

    private void CloseWindow()
    {
        var window = _window;
        _feed.SetActivity(visible: false, pointerOver: false);
        if (_view is not null) PDLook.Changed -= DrawSoon;
        (_window, _view, _drawnFeed) = (null, null, null);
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
        if (Contains(_preview, entry))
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
            _feed.Remove(content.Key, triage: button.Action is Core.PopupAction.Dismiss);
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
        if (Contains(_preview, entry))
        {
            Dismiss(entry.Content.Key);
            return;
        }
        if (!Contains(_feed, entry)) return;
        _feed.Remove(entry.Content.Key, triage: true);
        NotifyDismissed(entry);
        DrawSoon();
    }

    private void DismissFromBlock()
    {
        foreach (var entry in _feed.Items.ToArray())
        {
            _feed.Remove(entry.Content.Key);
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
