using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public readonly record struct HistoryKey(Guid TopicId, string Id);
public sealed record HistoryFilter(Guid? TopicId = null, bool UnreadOnly = false, [property: JsonIgnore] string Text = "")
{
    [JsonIgnore]
    public bool SearchTopicAndAttachment { get; init; }
    [JsonIgnore]
    public IReadOnlySet<Guid> Hidden { get; init; } = new HashSet<Guid>();
}

public sealed record UnreadCount(Guid TopicId, int Priority, int Count);
internal sealed record DeletedRecent(Guid TopicId, string Id, long Time);
internal sealed record StoredHistory(List<StoredRecent> Items, List<DeletedRecent> Deleted,
    List<StoredCommand>? PendingCommands = null,
    List<StoredAttachment>? PendingAttachments = null, long ClipboardOrder = 0, List<StoredDispatch>? PendingDispatches = null);

internal sealed record StoredDispatch(StoredRecent Message, bool FetchText, bool SkipPlugins, bool DefaultsOnly = false,
    string? PlanKey = null, bool PluginMayHaveSent = false, Guid[]? SuppressedPublishSteps = null);
internal sealed record StoredCommand(Guid Id, CommandSettings Settings, StoredRecent Message, string Label, CommandOutput? Output,
    bool Waiting = false, string? RuleKey = null);
internal sealed record StoredAttachment(Guid Id, StoredRecent Message, double? CopyAfterSec, bool NotifyWhenSaved, bool Silent);

/// <summary>Topic-indexed history. The parameterized constructor retains the old panel's capacity.</summary>
public sealed partial class RecentList(int capacity = 20, bool perTopic = false)
{
    private readonly object _gate = new();
    private readonly Dictionary<HistoryKey, RecentItem> _index = [];
    private readonly Dictionary<Guid, SortedSet<RecentItem>> _topics = [];
    private readonly Dictionary<HistoryKey, long> _deleted = [];
    private static long _order;
    private long _version;
    private static readonly IComparer<RecentItem> ByTime = Comparer<RecentItem>.Create((a, b) =>
    {
        var time = a.Ntfy.Time.CompareTo(b.Ntfy.Time);
        return time != 0 ? time : a.Order.CompareTo(b.Order);
    });

    private readonly SortedSet<RecentItem> _arrivals = new(Comparer<RecentItem>.Create((a, b) =>
    {
        var received = a.ReceivedAt.CompareTo(b.ReceivedAt);
        return received != 0 ? received : a.Order.CompareTo(b.Order);
    }));
    private readonly int _capacity = Math.Clamp(capacity, 1, Retention.MaxCount);

    public IReadOnlyList<RecentItem> Items => Recent();
    public event Action? Changed;
    internal Action<Action>? DispatchChanged { get; set; }
    internal Action<Exception>? LogListenerError { get; set; }
    internal event Action<IReadOnlyList<HistoryKey>>? RowsDeleted;

    // Advanced under the history lock so Engine can detect a change even before Changed is delivered.
    internal long Version { get { lock (_gate) return _version; } }

    public RecentItem Add(IncomingMessage message)
    {
        var item = new RecentItem(message);
        Insert(item, out var stored);
        return stored;
    }

    public bool Insert(RecentItem item) => Insert(item, out _);

    private bool Insert(RecentItem item, out RecentItem stored)
    {
        lock (_gate)
        {
            stored = _index.GetValueOrDefault(item.Key) ?? item;
            if (_index.ContainsKey(item.Key) || _deleted.ContainsKey(item.Key)) return false;
            InsertLocked(item);
            _version++;
        }
        NotifyChanged();
        return true;
    }

    private void InsertLocked(RecentItem item)
    {
        if (!_topics.TryGetValue(item.TopicId, out var topic)) _topics[item.TopicId] = topic = new(ByTime);
        // A restored row keeps its position for existing page cursors.
        if (item.Order == 0) item.Order = Interlocked.Increment(ref _order);
        _index.Add(item.Key, item);
        _arrivals.Add(item);
        topic.Add(item);
        if (perTopic && topic.Count > _capacity) RemoveLocked(topic.Min!);
        if (!perTopic && _arrivals.Count > _capacity) RemoveLocked(_arrivals.Min!);
    }

    private void RemoveLocked(RecentItem item)
    {
        _index.Remove(item.Key);
        _arrivals.Remove(item);
        var topic = _topics[item.TopicId];
        topic.Remove(item);
        if (topic.Count == 0) _topics.Remove(item.TopicId);
    }

    public void Load(IEnumerable<RecentItem> items) => Load(items, []);

    internal void Load(IEnumerable<RecentItem> items, IEnumerable<DeletedRecent> deleted)
    {
        lock (_gate)
        {
            var rows = items.ToArray();
            _index.Clear();
            _topics.Clear();
            _arrivals.Clear();
            _deleted.Clear();
            foreach (var marker in deleted) _deleted[new(marker.TopicId, marker.Id)] = marker.Time;
            foreach (var item in rows.Reverse())
            {
                if (_index.ContainsKey(item.Key) || _deleted.ContainsKey(item.Key)) continue;
                if (item.Order == 0) item.Order = Interlocked.Increment(ref _order);
                InsertLocked(item);
            }
            _version++;
        }
        NotifyChanged();
    }

    internal (long Version, StoredHistory Data) Snapshot()
    {
        lock (_gate)
            return (_version, new([.. _arrivals.Reverse().Select(StoredRecent.From)],
                [.. _deleted.Select(p => new DeletedRecent(p.Key.TopicId, p.Key.Id, p.Value))]));
    }

    internal bool IsDeleted(HistoryKey key)
    {
        lock (_gate) return _deleted.ContainsKey(key);
    }

    public RecentItem? Find(Guid topicId, string id)
    {
        lock (_gate) return _index.GetValueOrDefault(new(topicId, id));
    }

    public RecentItem? Find(string? id)
    {
        lock (_gate) return _index.Values.Where(i => i.Id == id).MaxBy(i => i.Order);
    }

    public int Count(Guid? topicId = null)
    {
        lock (_gate) return topicId is { } id ? _topics.GetValueOrDefault(id)?.Count ?? 0 : _index.Count;
    }

    public int Unread => UnreadMatching(new());

    public IReadOnlyList<UnreadCount> UnreadByTopicAndPriority()
    {
        lock (_gate)
            return [.. _index.Values.Where(i => !i.Read).GroupBy(i => (i.TopicId, i.Priority))
                .Select(g => new UnreadCount(g.Key.TopicId, g.Key.Priority, g.Count()))];
    }

    public int UnreadMatching(HistoryFilter filter, RecentItem? olderThan = null)
    {
        lock (_gate) return Matching(filter, olderThan).Count(i => !i.Read);
    }

    public IReadOnlyList<RecentItem> Recent(Guid? topicId = null, int limit = int.MaxValue)
    {
        lock (_gate)
            return [.. (topicId is { } id ? TopicNewest(id) : _arrivals.Reverse()).Take(limit)];
    }

    public IReadOnlyList<RecentItem> Older(Guid topicId, long before, int limit)
    {
        lock (_gate) return [.. TopicNewest(topicId).Where(i => i.Ntfy.Time < before).Take(limit)];
    }

    public IReadOnlyList<RecentItem> Newer(Guid topicId, long after, int limit)
    {
        lock (_gate)
            return _topics.TryGetValue(topicId, out var rows)
                ? [.. rows.Where(i => i.Ntfy.Time > after).Take(limit).Reverse()] : [];
    }

    public IReadOnlyList<RecentItem> Page(HistoryFilter filter, RecentItem? before = null, int limit = 50)
    {
        lock (_gate)
        {
            var matches = Matching(filter, before);
            return [.. (filter.TopicId.HasValue ? matches : matches.OrderDescending(ByTime)).Take(limit)];
        }
    }

    public IReadOnlyList<RecentItem> Search(string text, Guid? topicId = null, int limit = 50) =>
        Page(new HistoryFilter(topicId, Text: text), limit: limit);

    private IEnumerable<RecentItem> TopicNewest(Guid id) => _topics.TryGetValue(id, out var rows) ? rows.Reverse() : [];

    private IEnumerable<RecentItem> Matching(HistoryFilter filter, RecentItem? before) =>
        (filter.TopicId is { } id ? TopicNewest(id) : _index.Values.Where(i => !filter.Hidden.Contains(i.TopicId)))
            .Where(i => (!filter.UnreadOnly || !i.Read)
                && (filter.SearchTopicAndAttachment ? i.Matches(filter.Text) : filter.Text.Length == 0
                    || i.Title?.Contains(filter.Text, StringComparison.CurrentCultureIgnoreCase) == true
                    || i.Body.Contains(filter.Text, StringComparison.CurrentCultureIgnoreCase))
                && (before is null || ByTime.Compare(i, before) < 0));

    public void SetRead(IEnumerable<RecentItem> items, bool read)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var i in items.ToArray())
            {
                if (!_index.TryGetValue(i.Key, out var current) || current.Read == read) continue;
                current.Read = read;
                changed = true;
            }
            if (!changed) return;
            _version++;
        }
        NotifyChanged();
    }

    public IReadOnlyList<RecentItem> MarkRead(HistoryFilter filter, (long Start, long End)? times = null, RecentItem? olderThan = null)
    {
        RecentItem[] changed;
        lock (_gate)
        {
            changed = Matching(filter with { UnreadOnly = true }, olderThan)
                .Where(i => times is not { } range || i.Ntfy.Time >= range.Start && i.Ntfy.Time < range.End).ToArray();
            if (changed.Length == 0) return changed;
            foreach (var item in changed) item.Read = true;
            _version++;
        }
        NotifyChanged();
        return changed;
    }

    public bool Delete(RecentItem item)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(item.Key, out var current)) return false;
            _deleted[item.Key] = current.Ntfy.Time;
            RemoveLocked(current);
            _version++;
        }
        RowsDeleted?.Invoke([item.Key]);
        NotifyChanged();
        return true;
    }

    public void Restore(RecentItem item)
    {
        lock (_gate)
        {
            if (!_deleted.Remove(item.Key) || _index.ContainsKey(item.Key)) return;
            InsertLocked(item);
            _version++;
        }
        NotifyChanged();
    }

    public void Clear(Guid? topicId = null)
    {
        RecentItem[] rows;
        lock (_gate)
        {
            rows = (topicId is { } id ? TopicNewest(id) : _index.Values).ToArray();
            if (rows.Length == 0) return;
            foreach (var item in rows)
            {
                _deleted[item.Key] = item.Ntfy.Time;
                RemoveLocked(item);
            }
            _version++;
        }
        RowsDeleted?.Invoke(rows.Select(row => row.Key).ToArray());
        NotifyChanged();
    }

    public void RemoveTopic(Guid topicId)
    {
        lock (_gate)
        {
            var rows = TopicNewest(topicId).ToArray();
            foreach (var item in rows) RemoveLocked(item);
            var markers = _deleted.Keys.Where(k => k.TopicId == topicId).ToArray();
            foreach (var key in markers) _deleted.Remove(key);
            if (rows.Length == 0 && markers.Length == 0) return;
            _version++;
        }
        NotifyChanged();
    }

    internal void RebindTopic(TopicConfig topic)
    {
        lock (_gate)
            foreach (var item in TopicNewest(topic.Id)) item.Message = item.Message with { Topic = topic };
    }

    public void Purge(Guid topicId, int keep, int days, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - Math.Max(1, days) * 86_400L;
        PurgeRows(topicId, keep, cutoff);
        lock (_gate)
        {
            var expired = _deleted.Where(p => p.Key.TopicId == topicId && p.Value < cutoff).Select(p => p.Key).ToArray();
            foreach (var key in expired) _deleted.Remove(key);
            if (expired.Length == 0) return;
            _version++;
        }
        NotifyChanged();
    }

    internal void PurgeRows(Guid topicId, int keep, long cutoff)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicId, out var rows)) return;
            var count = rows.Count;
            keep = Math.Clamp(keep, 0, Retention.MaxCount);
            while (rows.Count > 0 && (rows.Count > keep || rows.Min!.Ntfy.Time < cutoff))
                RemoveLocked(rows.Min!);
            if (rows.Count == count) return;
            _version++;
        }
        NotifyChanged();
    }

    public void Touch()
    {
        TouchJournal();
        NotifyChanged();
    }

    internal void TouchJournal()
    {
        lock (_gate) _version++;
    }

    private void NotifyChanged()
    {
        var listeners = Changed;
        if (DispatchChanged is { } dispatch) dispatch(Notify);
        else Notify();

        void Notify()
        {
            if (listeners is null) return;
            foreach (Action listener in listeners.GetInvocationList())
                try { listener(); }
                catch (Exception ex) when (LogListenerError is { } log) { log(ex); }
        }
    }
}
