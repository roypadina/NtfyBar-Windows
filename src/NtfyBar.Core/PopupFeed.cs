namespace NtfyBar.Core;

public enum PopupMode { Empty, Single, Thread, Block }

/// <summary>The messages in one panel, in arrival order. The caller supplies visibility and pointer changes.</summary>
public sealed class PopupFeed(TimeProvider? clock = null)
{
    public const int MaxRows = 5;

    public sealed class Entry
    {
        internal Entry(PopupContent content, AlertStyle style) => (Content, Style) = (content, style);

        public PopupContent Content { get; internal set; }
        public AlertStyle Style { get; }
        internal TimeSpan? Remaining { get; set; }
        internal bool StartsOpen { get; set; }
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<Entry> _items = [];
    private long _sample;
    private bool _counting;
    private TimeSpan? _threadRemaining;
    private Entry? _clickedOpen;

    public IEnumerable<Entry> Items => _items.AsReadOnly();
    public IEnumerable<Entry> Rows => _items.Where(e => e.Style != AlertStyle.Thread).Reverse();
    public IEnumerable<Entry> VisibleRows => Rows.Take(MaxRows);
    public IEnumerable<Entry> HiddenRows => Rows.Skip(MaxRows);
    public int Count => _items.Count;
    public PopupMode Mode => _items.Count switch
    {
        0 => PopupMode.Empty,
        _ when _items.All(e => e.Style == AlertStyle.Thread) => PopupMode.Thread,
        1 => PopupMode.Single,
        _ => PopupMode.Block,
    };
    public PopupPosition Position { get; private set; }
    public bool OverFullScreen => _items.Any(e => e.Content.Level == PopupLevel.OverFullScreen);
    public GroupRows RowMode { get; set; }
    public bool Triaged { get; private set; }

    /// <summary>An update keeps its position in the feed, style and row expansion.</summary>
    public Entry Add(PopupContent content, AlertStyle style)
    {
        Sample();
        if (Find(content.Key) is { } existing)
        {
            existing.Content = content;
            Restart(existing);
            return existing;
        }

        if (_items.Count == 0) Position = content.Position;
        if (_items.Count <= 1) Triaged = false;
        var entry = new Entry(content, style);
        _items.Add(entry);
        if (style != AlertStyle.Thread)
        {
            var rows = Rows.ToArray();
            if (rows.Length > 1)
            {
                foreach (var row in rows)
                    if (row.Content.Urgency != PopupUrgency.Urgent) row.StartsOpen = false;
            }
            entry.StartsOpen = rows.Length == 1 || content.Urgency == PopupUrgency.Urgent;
        }
        Restart(entry);
        return entry;
    }

    public Entry? Find(string key) => _items.Find(e => e.Content.Key == key);

    public bool IsOpen(Entry entry) => RowMode == GroupRows.AlwaysExpanded || _clickedOpen == entry || entry.StartsOpen || !CanToggle(entry);

    public bool CanToggle(Entry entry) => entry.Style != AlertStyle.Thread && RowMode == GroupRows.ClickToExpand &&
        Rows.Take(2).Count() == 2;

    public bool Toggle(string key)
    {
        if (Find(key) is not { } entry || !CanToggle(entry)) return false;
        if (IsOpen(entry))
        {
            entry.StartsOpen = false;
            if (_clickedOpen == entry) _clickedOpen = null;
        }
        else _clickedOpen = entry;
        return true;
    }

    public bool Remove(string key, bool triage = false)
    {
        if (Find(key) is not { } entry) return false;
        Sample();
        if (triage && Count > 1) Triaged = true;
        Drop([entry]);
        return true;
    }

    public void Clear()
    {
        _items.Clear();
        _clickedOpen = null;
        _threadRemaining = null;
        Triaged = false;
        _counting = false;
    }

    public void SetActivity(bool visible, bool pointerOver)
    {
        Sample();
        _counting = visible && !pointerOver;
    }

    public bool Expire()
    {
        Sample();
        var expired = _items.Where(e => (e.Style == AlertStyle.Thread ? _threadRemaining : e.Remaining) <= TimeSpan.Zero).ToArray();
        if (expired.Length == 0) return false;
        Drop(expired);
        return true;
    }

    /// <summary>Newest topic first, newest message first inside each topic.</summary>
    public IEnumerable<IGrouping<(Guid? TopicId, string? Label), Entry>> Threads() =>
        _items.AsEnumerable().Reverse().Where(e => e.Style == AlertStyle.Thread)
            .GroupBy(e => (e.Content.TopicId, e.Content.TopicId is null ? e.Content.Header : null));

    private void Drop(Entry[] entries)
    {
        foreach (var entry in entries)
        {
            _items.Remove(entry);
            if (_clickedOpen == entry) _clickedOpen = null;
        }
        var rows = Rows.Take(2).ToArray();
        if (rows.Length == 1) rows[0].StartsOpen = true;
        if (entries.Any(e => e.Style == AlertStyle.Thread)) RestartThread();
    }

    private void Restart(Entry entry)
    {
        if (entry.Style == AlertStyle.Thread) RestartThread();
        else entry.Remaining = Duration(entry.Content.TimeoutSec);
    }

    private void RestartThread()
    {
        var times = _items.Where(e => e.Style == AlertStyle.Thread).Select(e => e.Content.TimeoutSec).ToArray();
        _threadRemaining = times.Length == 0 || times.Any(t => t <= 0) ? null : Duration(times.Max());
    }

    private static TimeSpan? Duration(int seconds) => seconds <= 0 ? null : TimeSpan.FromSeconds(seconds);

    private void Sample()
    {
        var now = _clock.GetTimestamp();
        if (_counting)
        {
            var elapsed = _clock.GetElapsedTime(_sample, now);
            _threadRemaining -= elapsed;
            foreach (var entry in _items) entry.Remaining -= elapsed;
        }
        _sample = now;
    }
}
