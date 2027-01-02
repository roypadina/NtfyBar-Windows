using System.IO;
using System.Windows.Threading;
using PadinaDesign;
using NtfyBar.Core;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.App;

internal sealed partial class AppModel
{
    internal OwnNoticeList Notices { get; }
    internal event Action? HistoryPresentation;
    private DispatcherOperation? _historyPresentation;
    private Guid? _revealNotice;

    internal void HistoryPresentationChanged()
    {
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(HistoryPresentationChanged);
            return;
        }
        if (_disposed || _historyPresentation is not null) return;
        _historyPresentation = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _historyPresentation = null;
            if (!_disposed) HistoryPresentation?.Invoke();
        });
    }

    internal void Record(RecentItem? item, string what, string who, string? code = null)
    {
        if (item is not null) Engine.Record(new(DateTimeOffset.UtcNow, what, who, code), item);
    }

    internal bool ActionResult(RecentItem? item, bool succeeded, string code)
    {
        if (!succeeded && _ending) return false;  // the quit stopped it, not a fault
        Record(item, succeeded ? Acted : Joined, succeeded ? NoticeWho.You : NoticeWho.App, succeeded ? code : "buttonFailed");
        return succeeded;
    }

    internal void SetRead(RecentItem item, bool read)
    {
        if (Engine.History.Find(item.TopicId, item.Id) is not { } current || current.ReceivedAt != item.ReceivedAt
            || current.Sent || current.Read == read) return;
        Engine.History.SetRead([current], read);
        Record(current, Acted, NoticeWho.You, read ? "read" : "unread");
    }

    internal PopupContent MessagePopup(RecentItem item)
    {
        var topic = Engine.Config.Topic(item.TopicId) ?? item.Message.Topic;
        return PopupContent.ForMessage(new(item, topic.DisplayLabel, topic.Popup.Settings(topic.Band(item.Priority).TimeoutSec)));
    }

    internal RecentItem? PopupMessage(PopupContent content)
    {
        if (content.TopicId is not { } topic || content.MessageId is not { } id) return null;
        var item = Engine.History.Find(topic, id);
        return content.Source is { } source && item?.ReceivedAt != source.ReceivedAt ? null : item;
    }

    internal void Snooze(RecentItem item, TimeSpan delay)
    {
        if (item.Sent || Engine.History.Find(item.TopicId, item.Id) is not { } current || current.ReceivedAt != item.ReceivedAt) return;
        Engine.History.SetRead([current], false);
        var content = MessagePopup(current);
        if (_performer.ReplayFor(content) is not { } replay) return;
        Popups.SnoozeMessage(content, Engine.Config.AlertStyleFor(content.Urgency), replay, delay,
            () => PopupMessage(content) is { } found ? MessagePopup(found) : null);
    }

    internal PDButton SnoozeButton(RecentItem item)
    {
        PDButton button = null!;
        button = new("Snooze", () => PDMenu.Below(button, PDSnooze.Menu(delay => Snooze(item, delay))),
            "Show this pop-up again later", small: true, menu: true);
        return button;
    }

    internal void OpenListLink(RecentItem item, PopupContent.Button button)
    {
        if (button.Action is Core.PopupAction.Open(var url) && SafeOpen.IsAllowed(url))
            ActionResult(item, Browse(url.AbsoluteUri), "link");
    }

    internal static Uri? OwnLink(RecentItem item) => SafeOpen.Url(item.Ntfy.Click);

    /// <summary>Enter in a list: its file or its own link, never a button the sender made. False: there is neither.</summary>
    internal bool OpenListReturn(RecentItem item)
    {
        if (item.Message.Kind is ClipKind.Image or ClipKind.File) Open(item);
        else if (OwnLink(item) is { } link)
        {
            Engine.MarkRead(item);
            if (!ActionResult(item, Browse(link.AbsoluteUri), "opened")) Say(NoBrowser, false);
            else Kit.Handled(item.Message);
        }
        else return false;
        return true;
    }

    internal Task<string?> PerformListAction(PopupContent content, PopupContent.Button button)
    {
        if (!PopupInteraction.CanRunFromList(button) || PopupMessage(content) is not { } item)
            return Task.FromResult<string?>("Failed");
        if (button.Action is Core.PopupAction.Open(var url))
        {
            var ok = SafeOpen.IsAllowed(url) && Browse(url.AbsoluteUri);
            if (ok) Engine.MarkRead(item);
            return Task.FromResult<string?>(ActionResult(item, ok, "opened") ? null : "Failed");
        }
        return PerformPopup(content, button);
    }

    private void RecordPopup(PopupContent content, NoticeStep step)
    {
        if (content.IsPreview) return;
        if (content.NoticeId is { } notice)
        {
            _performer.RecordOwnPopup(content, notice, step);
            return;
        }
        if (PopupMessage(content) is { } item) Engine.Record(step, item);
    }

    private void PopupNotBack(PopupContent content)
    {
        if (PopupMessage(content) is not { Read: false, Sent: false } item || Engine.Config.Topic(item.TopicId) is not { Enabled: true } topic)
            return;
        var now = DateTimeOffset.UtcNow;
        var code = topic.IsMuted(now) ? "muted" : Engine.Config.IsPaused(now) ? "paused" : null;
        if (code is not null) Record(item, NotShown, NoticeWho.App, code);
    }

    internal static NoticeEntry AppNotice(string kind, string title, Guid? topic = null, int? count = null)
    {
        var refs = new Dictionary<string, string>();
        if (topic is { } id) refs["topic"] = id.ToString("D");
        if (count is { } size) refs["count"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (kind == "away" && count is { } missed)
            title = missed == 1 ? "1 message while away" : $"{missed} messages while away";
        return new() { Kind = kind, Title = title, Refs = refs };
    }

    internal static string? FolderRef(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try { return NoticeHistory.Id(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant()).ToString("D"); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal bool IsNoticeFolder(NoticeEntry entry, string? folder) =>
        entry.Refs.TryGetValue("folder", out var key) && FolderRef(folder) is { } hash && key == hash;

    internal void RecordNoticeAction(Guid id, string code) =>
        Engine.OwnNotices.Step(id, new(DateTimeOffset.UtcNow, Acted, NoticeWho.You, code));

    internal void OpenNoticeFolder(NoticeEntry entry)
    {
        var folder = Engine.Config.DownloadDir;
        if (!IsNoticeFolder(entry, folder)) return;
        if (OpenFolder(folder)) RecordNoticeAction(entry.Id, "folder");
        else Engine.OwnNotices.Step(entry.Id, new(DateTimeOffset.UtcNow, Joined, NoticeWho.App, "buttonFailed"));
    }

    private async Task ActivateOwnNotice(Guid id, string? action, string? value)
    {
        // The buttons work from the toast alone. A step for an entry that is gone goes nowhere.
        switch (action)
        {
            case ServersAction:
                ShowSettings("Servers");
                RecordNoticeAction(id, "opened");
                break;
            case SettingsAction:
                ShowSettings();
                RecordNoticeAction(id, "opened");
                break;
            case RevealAction:
                if (!File.Exists(value) ? OpenFolder(Engine.Config.DownloadDir) : RevealPath(value)) RecordNoticeAction(id, "folder");
                break;
            default:
                var entry = Notices.Entries.FirstOrDefault(entry => entry.Id == id)
                    ?? (await Engine.OwnNotices.Load()).Entries.FirstOrDefault(entry => entry.Id == id);
                if (_ending) return;
                if (entry is null) { ShowHistory(); break; }
                RecordNoticeAction(id, "opened");
                _revealNotice = id;
                ShowHistory();
                break;
        }
    }
}

internal sealed class OwnNoticeList : IDisposable
{
    private readonly Engine _engine;
    private readonly Dispatcher _dispatcher;
    private readonly HashSet<Guid> _hidden = [];
    private IReadOnlyList<NoticeEntry> _loaded = [];
    private int _queued, _generation, _editing;
    private bool _disposed, _reading, _again;

    internal OwnNoticeList(Engine engine, Dispatcher dispatcher)
    {
        (_engine, _dispatcher) = (engine, dispatcher);
        engine.OwnNotices.Changed += Request;
        engine.HistoryCleared += Cleared;
        Request();
    }

    internal event Action? Changed;
    internal IReadOnlyList<NoticeEntry> Entries { get; private set; } = [];

    private void Request()
    {
        if (Volatile.Read(ref _editing) != 0 || Interlocked.Exchange(ref _queued, 1) != 0 || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (_disposed) return;
            if (_reading) _again = true;
            else _ = Read();
        });
    }

    private async Task Read()
    {
        _reading = true;
        try
        {
            do
            {
                _again = false;
                var loaded = await _engine.OwnNotices.Load();
                if (!_disposed && !_again && Volatile.Read(ref _editing) == 0 && loaded.Problem is null && !_loaded.SequenceEqual(loaded.Entries))
                {
                    _loaded = loaded.Entries;
                    Publish();
                }
            } while (!_disposed && _again);
        }
        finally { _reading = false; }
    }

    private void Publish()
    {
        Entries = _loaded.Where(entry => !_hidden.Contains(entry.Id)).ToArray();
        Changed?.Invoke();
    }

    private void Cleared(Guid? topic) => Interlocked.Increment(ref _generation);

    internal async Task<bool> Edit(Action<NoticeHistory> edit)
    {
        Interlocked.Increment(ref _editing);
        try { return await _engine.EditOwnNoticesAsync(edit); }
        finally
        {
            if (Interlocked.Decrement(ref _editing) == 0) Request();
        }
    }

    internal void Delete(NoticeEntry entry, UndoOffer undo)
    {
        if (!_hidden.Add(entry.Id)) return;
        var generation = Volatile.Read(ref _generation);
        IReadOnlyList<NoticeEntry> removed = [];
        _ = Remove();
        Publish();
        undo.Show($"Deleted: {HistoryItem.Title(entry)}", "Restore this notice to History", () =>
        {
            if (generation != Volatile.Read(ref _generation)) return;
            _hidden.Remove(entry.Id);
            if (!_loaded.Any(candidate => candidate.Id == entry.Id)) _loaded = [.. _loaded, entry];
            Publish();
            _ = Edit(history =>
            {
                if (generation == Volatile.Read(ref _generation) && removed.Count != 0) history.Restore(removed);
            });
        });

        // Hidden only until the file agrees: the same update can be told again later, and a failed delete shows the row again.
        async Task Remove()
        {
            var saved = await Edit(history => removed = history.Remove(candidate => candidate.Id == entry.Id));
            if (_disposed || !_hidden.Remove(entry.Id)) return;
            if (saved) _loaded = _loaded.Where(candidate => candidate.Id != entry.Id).ToArray();
            Publish();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _engine.OwnNotices.Changed -= Request;
        _engine.HistoryCleared -= Cleared;
    }
}
