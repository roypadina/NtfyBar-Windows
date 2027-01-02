using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using PadinaKit;
using static PadinaKit.NoticeWhat;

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
    private readonly Dictionary<HistoryKey, Tombstone> _deleted = [];
    private readonly record struct Tombstone(long Time, long? UndoOrder = null, bool Cleared = false);
    private sealed class ReadBatch(RecentItem[] items, NoticeStep step) : ReadOnlyCollection<RecentItem>(items)
    {
        public NoticeStep Step { get; } = step;
    }
    private int _stepChangedQueued;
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
    /// <summary>Timeline-only changes, coalesced and delivered on the engine's context when available.</summary>
    public event Action? StepsChanged;
    internal Action<Action?>? DispatchChanged { get; set; }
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
            foreach (var marker in deleted) _deleted[new(marker.TopicId, marker.Id)] = new(marker.Time);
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
            return (_version, new([.. _arrivals.Reverse().Select(StoredRecent.WithSteps)],
                [.. _deleted.Select(p => new DeletedRecent(p.Key.TopicId, p.Key.Id, p.Value.Time))]));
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

    public IReadOnlyList<RecentItem> MarkRead(HistoryFilter filter, (long Start, long End)? times = null, RecentItem? olderThan = null) =>
        MarkRead(filter, times, olderThan, DateTimeOffset.UtcNow);

    internal IReadOnlyList<RecentItem> MarkRead(HistoryFilter filter, (long Start, long End)? times, RecentItem? olderThan, DateTimeOffset now)
    {
        RecentItem[] changed;
        var step = new NoticeStep(now, Acted, NoticeWho.You, "read");
        lock (_gate)
        {
            changed = Matching(filter with { UnreadOnly = true }, olderThan)
                .Where(i => times is not { } range || i.Ntfy.Time >= range.Start && i.Ntfy.Time < range.End).ToArray();
            if (changed.Length == 0) return changed;
            foreach (var item in changed)
            {
                item.Read = true;
                item.ReadUndoRoom = item.Steps.Count < RecentItem.StepLimit ? null : item.Steps[1];
                AppendStep(item, step);
                item.ReadUndoStep = step;
            }
            _version++;
        }
        NotifyChanged();
        return new ReadBatch(changed, step);
    }

    internal bool UndoMarkRead(IEnumerable<RecentItem> items)
    {
        if (items is not ReadBatch batch) return false;
        lock (_gate)
        {
            var changed = false;
            foreach (var item in batch)
            {
                if (!ReferenceEquals(_index.GetValueOrDefault(item.Key), item) || !ReferenceEquals(item.ReadUndoStep, batch.Step))
                    continue;
                item.Read = false;
                item.ReadUndoStep = null;
                if (ReferenceEquals(item.Steps.LastOrDefault(), batch.Step))
                {
                    var steps = item.Steps.Take(item.Steps.Count - 1).ToList();
                    if (item.ReadUndoRoom is { } room) steps.Insert(1, room);
                    item.Steps = Array.AsReadOnly(steps.ToArray());
                }
                changed = true;
            }
            if (!changed) return true;
            _version++;
        }
        NotifyChanged();
        return true;
    }

    public void AddStep(HistoryKey key, NoticeStep step, RecentItem? expected = null)
    {
        if (step is not { What: not null, Who: not null }) return;
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var item) || expected is not null && item.ReceivedAt != expected.ReceivedAt) return;
            AppendStep(item, step);
            _version++;
        }
        NotifyStepChanged();
    }

    private static void AppendStep(RecentItem item, NoticeStep step)
    {
        var steps = item.Steps;
        var next = steps.Count < RecentItem.StepLimit
            ? steps.Append(step)
            : steps.Take(1).Concat(steps.Skip(2)).Append(step);
        item.Steps = Array.AsReadOnly(next.ToArray());
    }

    public void InterruptOpen(DateTimeOffset now)
    {
        lock (_gate)
        {
            var step = new NoticeStep(now, Interrupted, NoticeWho.App, "quit");
            var changed = false;
            foreach (var item in _index.Values)
            {
                if (!WasOpen(item.Steps)) continue;
                AppendStep(item, step);
                changed = true;
            }
            if (!changed) return;
            _version++;
        }
        NotifyStepChanged();

        static bool WasOpen(IReadOnlyList<NoticeStep> steps)
        {
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                var last = steps[i];
                if (last.What is Interrupted or TimedOut or Dismissed or Closed or Acted or NotShown) return false;
                if (last is { What: Shown, Code: "popup" } or { What: ShownAgain or Snoozed }) return true;
            }
            return false;
        }
    }

    private void NotifyStepChanged()
    {
        if (Interlocked.Exchange(ref _stepChangedQueued, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _stepChangedQueued, 0);
            try { NotifyListeners(StepsChanged); }
            catch (Exception) { } // A history listener cannot affect the action being recorded.
        });
    }

    public bool Delete(RecentItem item)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(item.Key, out var current)) return false;
            _deleted[item.Key] = new(current.Ntfy.Time, current.Order);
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
            if (!_deleted.TryGetValue(item.Key, out var marker) || marker.Cleared || marker.Time != item.Ntfy.Time
                || marker.UndoOrder is { } order && order != item.Order || _index.ContainsKey(item.Key)) return;
            _deleted.Remove(item.Key);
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
            foreach (var key in _deleted.Keys.Where(key => topicId is null || key.TopicId == topicId).ToArray())
                _deleted[key] = _deleted[key] with { Cleared = true };
            if (rows.Length == 0) return;
            foreach (var item in rows)
            {
                item.ReadUndoStep = null;
                _deleted[item.Key] = new(item.Ntfy.Time, Cleared: true);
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
            var expired = _deleted.Where(p => p.Key.TopicId == topicId && p.Value.Time < cutoff).Select(p => p.Key).ToArray();
            foreach (var key in expired) _deleted.Remove(key);
            if (expired.Length == 0) return;
            _version++;
        }
        NotifyChanged();
    }

    public int PurgeCount(Guid topicId, int keep, int days, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - Math.Max(1, days) * 86_400L;
        lock (_gate)
            return _topics.TryGetValue(topicId, out var rows) ? RowsToPurge(rows, keep, cutoff).Count() : 0;
    }

    private static IEnumerable<RecentItem> RowsToPurge(SortedSet<RecentItem> rows, int keep, long cutoff)
    {
        var excess = rows.Count - Math.Clamp(keep, 0, Retention.MaxCount);
        return rows.TakeWhile((item, index) => index < excess || item.Ntfy.Time < cutoff);
    }

    internal void PurgeRows(Guid topicId, int keep, long cutoff)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicId, out var rows)) return;
            var expired = RowsToPurge(rows, keep, cutoff).ToArray();
            if (expired.Length == 0) return;
            foreach (var item in expired) RemoveLocked(item);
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

    private void NotifyChanged() => NotifyListeners(Changed);

    private void NotifyListeners(Action? listeners)
    {
        Action? notify = listeners is null ? null : () => Notify(listeners);
        if (DispatchChanged is { } dispatch) dispatch(notify);
        else notify?.Invoke();

        void Notify(Action subscribers)
        {
            foreach (Action listener in subscribers.GetInvocationList())
                try { listener(); }
                catch (Exception ex) when (LogListenerError is { } log) { log(ex); }
        }
    }
}
