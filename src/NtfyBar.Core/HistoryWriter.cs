namespace NtfyBar.Core;

/// <summary>One writer for encrypted history and its bookmarks. New requests replace the waiting snapshot.</summary>
internal sealed class HistoryWriter(ConfigStore store)
{
    internal sealed record Saved(long HistoryVersion, long CursorVersion, Dictionary<Guid, StreamCursor> Cursors);
    internal sealed record Snapshot(long HistoryVersion, StoredHistory? History, long CursorVersion,
        Dictionary<Guid, StreamCursor> Cursors, Dictionary<Guid, StreamCursor> Baselines);

    private readonly object _gate = new();
    private Snapshot? _waiting;
    private Task? _worker;
    private readonly List<(long History, long Cursor, TaskCompletionSource Done)> _requests = [];
    private volatile Saved _saved = new(0, 0, []);
    private CancellationToken _deadline;
    private long _epoch, _finalHistoryVersion;

    public Saved Durable => _saved;

    public void Restore(long historyVersion, long cursorVersion, Dictionary<Guid, StreamCursor> cursors)
    {
        lock (_gate)
        {
            _epoch++;
            _deadline = default;
            _finalHistoryVersion = 0;
            _waiting = null;
            foreach (var request in _requests) request.Done.TrySetCanceled();
            _requests.Clear();
            _saved = new(historyVersion, cursorVersion, cursors);
        }
    }

    public void StopAt(CancellationToken deadline, bool replace)
    {
        lock (_gate)
            if (replace || !_deadline.CanBeCanceled) _deadline = deadline;
    }

    public Task Queue(Snapshot snapshot, bool final = false)
    {
        lock (_gate)
        {
            if (final) _finalHistoryVersion = snapshot.HistoryVersion;
            if (snapshot.HistoryVersion <= _saved.HistoryVersion && snapshot.CursorVersion <= _saved.CursorVersion)
                return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _requests.Add((snapshot.HistoryVersion, snapshot.CursorVersion, done));
            _waiting = snapshot;
            _worker ??= Task.Run(Write);
            return done.Task;
        }
    }

    private void Write()
    {
        while (true)
        {
            Snapshot snapshot;
            long epoch;
            lock (_gate)
            {
                if (_waiting is not { } queued)
                {
                    _worker = null;
                    return;
                }
                snapshot = queued;
                _waiting = null;
                epoch = _epoch;
            }

            try
            {
                BeforeCommit();
                var saved = _saved;
                // A new subscription needs a starting point even if writing its first history batch fails.
                if (snapshot.Baselines.Keys.Any(id => !saved.Cursors.ContainsKey(id)))
                {
                    var baseline = new Dictionary<Guid, StreamCursor>(saved.Cursors);
                    foreach (var (id, cursor) in snapshot.Baselines) baseline.TryAdd(id, cursor);
                    store.SaveState(baseline, BeforeCommit);
                    RecordSaved(saved = saved with { Cursors = baseline });
                }
                if (snapshot.HistoryVersion > saved.HistoryVersion && snapshot.History is { } history)
                {
                    store.SaveHistory(history, BeforeCommit);
                    RecordSaved(saved = saved with { HistoryVersion = snapshot.HistoryVersion });
                }
                if (snapshot.CursorVersion > saved.CursorVersion)
                {
                    store.SaveState(snapshot.Cursors, BeforeCommit);
                    RecordSaved(saved with { CursorVersion = snapshot.CursorVersion, Cursors = snapshot.Cursors });
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (_waiting is not null) continue;
                    foreach (var request in _requests)
                    {
                        if (error is OperationCanceledException) request.Done.TrySetCanceled();
                        else request.Done.TrySetException(error);
                    }
                    _requests.Clear();
                    _worker = null;
                }
                return;
            }

            void BeforeCommit()
            {
                lock (_gate)
                {
                    _deadline.ThrowIfCancellationRequested();
                    if (epoch != _epoch || snapshot.HistoryVersion < _finalHistoryVersion)
                        throw new OperationCanceledException();
                }
            }

            void RecordSaved(Saved saved)
            {
                lock (_gate)
                {
                    if (epoch != _epoch) return;
                    _saved = saved;
                    _requests.RemoveAll(request =>
                    {
                        if (request.History > saved.HistoryVersion || request.Cursor > saved.CursorVersion) return false;
                        request.Done.TrySetResult();
                        return true;
                    });
                }
            }
        }
    }
}
