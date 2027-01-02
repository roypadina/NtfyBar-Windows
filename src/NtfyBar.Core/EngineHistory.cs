using PadinaKit;

namespace NtfyBar.Core;

public sealed partial class Engine
{
    public NoticeHistory OwnNotices { get; }

    /// <summary>Raised before the specified topic, or all topics, are cleared.</summary>
    public event Action<Guid?>? HistoryCleared;

    private Task _noticeEdits = Task.CompletedTask;
    private DateTimeOffset _lastNoticeTrim;
    private int? _noticeDays;

    public void Record(NoticeStep step, RecentItem item)
    {
        if (item is null) return;
        try { History.AddStep(item.Key, step, item); }
        catch (Exception) { } // Recording must not affect the caller's action.
    }

    private void RecordMessage(RecentItem item, string what, string who, string code)
    {
        try { Record(new(_clock(), what, who, code), item); }
        catch (Exception) { }
    }

    private Task<CommandResult> RunRecordedCommandAsync(
        CommandSettings settings, RecentItem item, TopicConfig topic, CancellationToken token)
    {
        RecordMessage(item, NoticeWhat.RunStarted, NoticeWho.Rule, "command");
        return Run();

        async Task<CommandResult> Run()
        {
            CommandResult result;
            try { result = await _commandRunner.RunAsync(settings, item, topic, token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                RecordMessage(item, NoticeWhat.RunFailed, NoticeWho.Rule, "command");
                throw;
            }
            if (!result.Succeeded)
                RecordMessage(item, NoticeWhat.RunFailed, NoticeWho.Rule, result.TimedOut ? "timeout" : "command");
            return result;
        }
    }

    public void ClearHistory(Guid? topicId = null) => _ = ClearHistoryAsync(topicId);

    public Task<bool> ClearHistoryAsync(Guid? topicId = null)
    {
        lock (_gate)
        {
            NotifyHistoryCleared(topicId);
            History.Clear(topicId);
            var notices = ClearOwnNotices(topicId);
            return Task.Run(async () =>
            {
                var saved = true;
                try { await FlushHistoryAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) when (IsStorageError(error) || error is OperationCanceledException)
                {
                    saved = false;
                }
                return await notices.ConfigureAwait(false) && saved;
            });
        }
    }

    private void NotifyHistoryCleared(Guid? topicId)
    {
        if (HistoryCleared is not { } listeners) return;
        foreach (Action<Guid?> listener in listeners.GetInvocationList())
            try { listener(topicId); }
            catch (Exception) { }
    }

    private Task<bool> ClearOwnNotices(Guid? topicId)
    {
        if (_lifetime is null) return Task.FromResult(true);
        // What is shown after this moment stays, also when an earlier edit still holds up the file.
        if (topicId is not { } id)
        {
            var clearing = OwnNotices.ClearAsync();
            return QueueNoticeEdit(() => clearing);
        }
        var asked = DateTimeOffset.UtcNow;
        return QueueNoticeEdit(() =>
        {
            OwnNotices.Remove(entry => entry.Refs.TryGetValue("topic", out var topic) && Guid.TryParse(topic, out var found) && found == id
                && !(entry.LastShown > asked));
            return Task.CompletedTask;
        });
    }

    /// <summary>Serializes edits of app notices with clear, retention and shutdown.</summary>
    public Task<bool> EditOwnNoticesAsync(Action<NoticeHistory> edit)
    {
        lock (_gate)
            return QueueNoticeEdit(() => { edit(OwnNotices); return Task.CompletedTask; });
    }

    private void MaintainOwnNotices(DateTimeOffset now, bool starting = false)
    {
        if (_lifetime is null || !_validConfig) return;
        var days = Config.Topics.Select(topic => topic.Retention.Days).DefaultIfEmpty(30).Max();
        var trim = starting || _noticeDays is null || days < _noticeDays || now - _lastNoticeTrim >= TimeSpan.FromDays(1);
        _noticeDays = days;
        if (!trim) return;
        _lastNoticeTrim = now;
        _ = QueueNoticeEdit(() =>
        {
            try { OwnNotices.Trim(days, now); }
            finally
            {
                if (starting)
                    OwnNotices.InterruptOpen(entry => entry.OutcomeStep is { } last && last.At < now
                        && last.Code != "banner" && last is not { What: NoticeWhat.Snoozed, Until: not null }, now);
            }
            return Task.CompletedTask;
        });
    }

    // Called under the engine lock. The kit's synchronous whole-file edits run on a worker.
    private Task<bool> QueueNoticeEdit(Func<Task> edit)
    {
        var previous = _noticeEdits;
        var next = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                await edit().ConfigureAwait(false);
                return true;
            }
            catch (Exception) // One failed edit must not stop the next one, nor the quit that waits for it.
            {
                return false;
            }
        });
        _noticeEdits = next;
        return next;
    }

    private async Task FlushOwnNoticesAsync(Task edits, CancellationToken deadline)
    {
        await edits.WaitAsync(deadline).ConfigureAwait(false);
        await Task.Run(() => OwnNotices.Flush(Timeout.InfiniteTimeSpan), deadline).WaitAsync(deadline).ConfigureAwait(false);
    }
}
