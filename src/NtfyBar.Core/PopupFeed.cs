namespace NtfyBar.Core;

public enum PopupMode { Empty, Single, Thread, Block }
public enum PopupVisibility { All, OverFullScreen, Hidden }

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
        internal bool Held { get; set; }
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<Entry> _items = [];
    private long _sample;
    private bool _counting;
    private PopupVisibility _visibility;
    private Entry? _clickedOpen;

    public IEnumerable<Entry> AllEntries => _items.Select(entry => entry);
    public IEnumerable<Entry> Items => _items.Where(IsVisible);
    public IEnumerable<Entry> Rows => Items.Where(e => e.Style != AlertStyle.Thread).Reverse();
    public bool HasEntries => _items.Count > 0;
    public IEnumerable<Entry> VisibleRows => Rows.Take(MaxRows);
    public IEnumerable<Entry> HiddenRows => Rows.Skip(MaxRows);
    public int Count => Items.Count();
    public PopupMode Mode => Count switch
    {
        0 => PopupMode.Empty,
        _ when Items.All(e => e.Style == AlertStyle.Thread) => PopupMode.Thread,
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
            existing.Held = false;
            Restart(existing);
            return existing;
        }

        if (_items.Count == 0) Position = content.Position;
        if (_items.Count <= 1) Triaged = false;
        var entry = new Entry(content, style);
        _items.Add(entry);
        if (style != AlertStyle.Thread)
        {
            var rows = _items.Where(e => e.Style != AlertStyle.Thread).Reverse().ToArray();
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
        Triaged = false;
        _counting = false;
    }

    public void SetActivity(bool visible, bool pointerOver)
    {
        Sample();
        _counting = visible && !pointerOver;
    }

    public bool SetVisibility(PopupVisibility visibility)
    {
        if (_visibility == visibility) return false;
        Sample();
        _counting = false;
        _visibility = visibility;
        return true;
    }

    private bool IsVisible(Entry entry) => _visibility == PopupVisibility.All
        || _visibility == PopupVisibility.OverFullScreen && entry.Content.Level == PopupLevel.OverFullScreen;

    public void Hold(Entry entry, bool held)
    {
        Sample();
        entry.Held = held;
    }

    public bool Expire() => Expire(out _);

    public bool Expire(out IReadOnlyList<Entry> ended)
    {
        Sample();
        var expired = Items.Where(e => !e.Held && e.Remaining <= TimeSpan.Zero).ToArray();
        ended = expired;
        if (expired.Length == 0) return false;
        Drop(expired);
        return true;
    }

    /// <summary>Newest topic first, newest message first inside each topic.</summary>
    public IEnumerable<IGrouping<(Guid? TopicId, string? Label), Entry>> Threads() =>
        Items.Reverse().Where(e => e.Style == AlertStyle.Thread)
            .GroupBy(e => (e.Content.TopicId, e.Content.TopicId is null ? e.Content.Header : null));

    private void Drop(Entry[] entries)
    {
        foreach (var entry in entries)
        {
            _items.Remove(entry);
            if (_clickedOpen == entry) _clickedOpen = null;
        }
        var rows = _items.Where(e => e.Style != AlertStyle.Thread).Take(2).ToArray();
        if (rows.Length == 1) rows[0].StartsOpen = true;
        foreach (var level in entries.Where(e => e.Style == AlertStyle.Thread).Select(e => e.Content.Level).Distinct())
            RestartThread(level);
    }

    private void Restart(Entry entry)
    {
        if (entry.Style == AlertStyle.Thread) RestartThread(entry.Content.Level);
        else entry.Remaining = Duration(entry.Content.TimeoutSec);
    }

    private void RestartThread(PopupLevel level)
    {
        var entries = _items.Where(e => e.Style == AlertStyle.Thread && (_visibility == PopupVisibility.All
            || (level == PopupLevel.OverFullScreen) == (e.Content.Level == PopupLevel.OverFullScreen))).ToArray();
        if (entries.Length == 0) return;
        var remaining = Duration(entries.Any(e => e.Content.TimeoutSec <= 0) ? 0 : entries.Max(e => e.Content.TimeoutSec));
        foreach (var entry in entries) entry.Remaining = remaining;
    }

    private static TimeSpan? Duration(int seconds) => seconds <= 0 ? null : TimeSpan.FromSeconds(seconds);

    private void Sample()
    {
        var now = _clock.GetTimestamp();
        if (_counting)
        {
            var elapsed = _clock.GetElapsedTime(_sample, now);
            foreach (var entry in Items.Where(e => !e.Held)) entry.Remaining -= elapsed;
        }
        _sample = now;
    }
}
