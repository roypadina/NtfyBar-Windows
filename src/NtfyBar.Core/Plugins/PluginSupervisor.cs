using System.Diagnostics;
using System.Text.Json;

namespace NtfyBar.Core;

internal sealed class PluginSupervisor(PluginLaunch launch, TimeProvider? timeProvider = null) : IDisposable
{
    internal readonly record struct Owner(string Id, string Source, long Revision);

    private sealed class Session(Owner owner, bool preview)
    {
        internal Owner Owner { get; } = owner;
        internal bool Preview { get; } = preview;
        internal bool Busy { get; set; } = true;
        internal bool Retired { get; set; }
        internal bool Loaded { get; set; }
        internal long LastUsed { get; set; }
        internal long IdleGeneration { get; set; }
        internal IPluginProcess? Process { get; set; }
        internal ITimer? Idle { get; set; }
        internal CancellationTokenSource Lifetime { get; } = new();
    }

    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ScriptLimit = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<Session> _sessions = [];
    private TaskCompletionSource _changed = Signal();
    private long _generation;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Notify()
    {
        _changed.TrySetResult();
        _changed = Signal();
    }

    private async Task<Session> Acquire(Owner owner, bool preview, Func<bool> available, CancellationToken token)
    {
        var generation = Volatile.Read(ref _generation);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (generation != _generation || !available()) throw new ProviderException("the plugin is not loaded");
                var existing = preview ? null : _sessions.Find(s => !s.Retired && !s.Preview && s.Owner == owner);
                if (existing is { Busy: false })
                {
                    existing.Idle?.Dispose();
                    existing.Idle = null;
                    existing.Busy = true;
                    return existing;
                }
                if (existing is null)
                {
                    if (_sessions.Count == 4 && _sessions.Where(s => !s.Busy).MinBy(s => s.LastUsed) is { } idle)
                        Retire(idle);
                    if (_sessions.Count < 4)
                    {
                        var session = new Session(owner, preview);
                        _sessions.Add(session);
                        return session;
                    }
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    internal async ValueTask<JsonElement> Run(PluginInvocation invocation, Func<bool> available,
        Func<string, JsonElement, CancellationToken, Task<PluginBridgeResult>> bridge,
        Action<string?, double, bool> report, CancellationToken token)
    {
        var owner = new Owner(invocation.Id, invocation.Source, invocation.Revision);
        var session = await Acquire(owner, invocation.Preview, available, token).ConfigureAwait(false);
        using var scriptDeadline = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, session.Lifetime.Token, scriptDeadline.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        long started = 0;
        long appTicks = 0;
        long waitingSince = 0;
        double Elapsed()
        {
            var began = Volatile.Read(ref started);
            if (began == 0) return 0;
            var waiting = Volatile.Read(ref waitingSince);
            var now = Stopwatch.GetTimestamp();
            return Math.Max(0, now - began - Interlocked.Read(ref appTicks) - (waiting == 0 ? 0 : now - waiting))
                / (double)Stopwatch.Frequency;
        }

        void Report(string? problem, double elapsed, bool strike)
        {
            if (!invocation.Preview && available()) report(problem, elapsed, strike);
        }

        Task<JsonElement>? task = null;
        try
        {
            task = Task.Run(() => Exchange(session, invocation, available, () =>
            {
                Volatile.Write(ref started, Stopwatch.GetTimestamp());
                scriptDeadline.CancelAfter(ScriptLimit);
            }, async (method, args, ct) =>
            {
                scriptDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                Volatile.Write(ref waitingSince, Stopwatch.GetTimestamp());
                try { return await bridge(method, args, ct).ConfigureAwait(false); }
                finally
                {
                    Interlocked.Add(ref appTicks, Stopwatch.GetTimestamp() - Volatile.Read(ref waitingSince));
                    Volatile.Write(ref waitingSince, 0);
                    var remaining = ScriptLimit - TimeSpan.FromSeconds(Elapsed());
                    if (!ct.IsCancellationRequested)
                    {
                        if (remaining <= TimeSpan.Zero) scriptDeadline.Cancel();
                        else scriptDeadline.CancelAfter(remaining);
                    }
                }
            }, deadline.Token), deadline.Token);
            // Closing the job wakes a blocked pipe read. Observe a late failure after cancellation.
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var result = await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!available()) throw new ProviderException("the plugin is not loaded");
            Report(null, Elapsed(), false);
            return result;
        }
        catch (PluginLaunchException ex)
        {
            Report(ex.Message, 0, false);
            throw new ProviderException(ex.Message);
        }
        catch (PluginHookException ex)
        {
            if (ex.Fatal) lock (_gate) Retire(session);
            Report(ex.Message, Elapsed(), ex.Strike);
            throw new ProviderException(ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or
            JsonException or ObjectDisposedException)
        {
            var strike = !session.Lifetime.IsCancellationRequested && !token.IsCancellationRequested
                && (!deadline.IsCancellationRequested || scriptDeadline.IsCancellationRequested);
            lock (_gate) Retire(session);
            if (strike)
                Report(scriptDeadline.IsCancellationRequested ? "took longer than 3 s and was stopped" : "the plugin host stopped unexpectedly",
                    Elapsed(), true);
            throw new ProviderException("the plugin is not loaded");
        }
        finally
        {
            // A cancelled launch still owns its slot until it has closed any process it created.
            if (task is { IsCompleted: false })
                _ = task.ContinueWith(_ => Release(session), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else Release(session);
        }
    }

    private void Release(Session session)
    {
        lock (_gate)
        {
            session.Busy = false;
            if (session.Preview || session.Retired || session.Process is null) Retire(session);
            else
            {
                session.LastUsed = _time.GetTimestamp();
                var idleGeneration = ++session.IdleGeneration;
                session.Idle = _time.CreateTimer(_ =>
                {
                    lock (_gate)
                        if (!session.Busy && session.IdleGeneration == idleGeneration) Retire(session);
                }, null, IdleLimit, Timeout.InfiniteTimeSpan);
            }
            Notify();
        }
    }

    private JsonElement Exchange(Session session, PluginInvocation request, Func<bool> available, Action startBudget,
        Func<string, JsonElement, CancellationToken, Task<PluginBridgeResult>> bridge, CancellationToken token)
    {
        if (!available()) throw new ProviderException("the plugin is not loaded");
        var process = ProcessFor(session, token);
        token.ThrowIfCancellationRequested();
        if (!available()) throw new ProviderException("the plugin is not loaded");
        var script = session.Loaded ? null : request.Script;
        var turn = Guid.NewGuid().ToString("N");
        startBudget();
        PluginWire.Write(process.Input, new
        {
            type = "run", turn, request.Id, request.Revision, script, request.Grants, request.Hook, request.Mode, request.Arguments, request.Preview,
        });
        var seq = 0;
        while (PluginWire.Read(process.Output) is { } frame)
        {
            token.ThrowIfCancellationRequested();
            if (frame.Field("turn").Text() != turn) throw new InvalidDataException("Wrong plugin invocation");
            switch (frame.Field("type").Text())
            {
                case "call" when frame.Fields("type", "turn", "seq", "method", "args")
                    && frame.Field("seq").Number() == ++seq && seq <= PluginWire.MaxCalls
                    && frame.Field("method").Text() is { } method && PluginPermissions.Bridge.ContainsKey(method)
                    && frame.Field("args").ValueKind == JsonValueKind.Array && frame.Field("args").GetArrayLength() == ArgCount(method):
                    var reply = bridge(method, frame.Field("args"), token).GetAwaiter().GetResult();
                    PluginWire.Write(process.Input, new { type = "reply", turn, seq, reply.Ok, reply.Value });
                    break;
                case "result" when frame.Fields("type", "turn", "result"):
                    var result = frame.Field("result");
                    ValidateResult(request.Mode, result);
                    session.Loaded = true;
                    return result;
                case "error" when frame.Fields("type", "turn", "reason"):
                    var reason = frame.Field("reason").Text();
                    if (reason == "timeout") throw new PluginHookException("took longer than 1 s and was stopped", true, true);
                    if (reason == "memory") throw new PluginHookException("used too much memory and was stopped", true, true);
                    if (reason == "load") throw new PluginHookException("script failed to load", true, false);
                    if (reason is "script" or "missing")
                    {
                        session.Loaded = true;
                        throw new PluginHookException(reason == "missing" ? $"function {request.Hook} is not defined"
                            : "script threw or returned an invalid value", false, false);
                    }
                    throw new InvalidDataException("Unknown plugin error");
                default:
                    throw new InvalidDataException("Invalid plugin response");
            }
        }
        throw new EndOfStreamException();
    }

    private static int ArgCount(string method) => method switch
    {
        "topics" => 0,
        "storage.set" => 2,
        _ => 1,
    };

    internal static void ValidateResult(string mode, JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Undefined || System.Text.Encoding.UTF8.GetByteCount(result.GetRawText()) > PluginWire.MaxResult)
            throw new InvalidDataException("Invalid plugin result");
        if (mode == "condition")
        {
            if (result.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid condition result");
            return;
        }
        if (result.ValueKind == JsonValueKind.Null) return;
        if (result.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid action result");
        var popup = result.Field("popup");
        if (popup.ValueKind != JsonValueKind.Undefined)
        {
            try { _ = PluginPopup.Parse(popup); }
            catch (ProviderException ex) { throw new InvalidDataException("Invalid popup result", ex); }
        }
        else if (mode != "button" || result.Field("close").ValueKind != JsonValueKind.True)
            throw new InvalidDataException("Invalid action result");
    }

    private IPluginProcess ProcessFor(Session session, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (session.Process is { } existing) return existing;
        }

        IPluginProcess process;
        try { process = launch(session.Owner.Id, session.Owner.Source, session.Preview); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PluginLaunchException($"The plugin worker couldn't start in its sandbox. {ex.Message} Reload Plugins to retry.");
        }

        lock (_gate)
        {
            if (!token.IsCancellationRequested && !session.Retired) return session.Process = process;
        }
        process.Dispose();
        throw new OperationCanceledException();
    }

    private void Retire(Session session)
    {
        if (!session.Retired)
        {
            session.Retired = true;
            session.Idle?.Dispose();
            session.Lifetime.Cancel();
            session.Process?.Dispose();
        }
        if (!session.Busy && _sessions.Remove(session)) session.Lifetime.Dispose();
        Notify();
    }

    internal void Retain(IReadOnlySet<Owner> active)
    {
        lock (_gate)
        {
            foreach (var session in _sessions.ToArray())
                if (!active.Contains(session.Owner)) Retire(session);
            Notify();
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _generation++;
            foreach (var session in _sessions.ToArray()) Retire(session);
            Notify();
        }
    }

    public void Dispose() => Reset();

    private sealed class PluginLaunchException(string message) : Exception(message);
    private sealed class PluginHookException(string message, bool fatal, bool strike) : Exception(message)
    {
        public bool Fatal { get; } = fatal;
        public bool Strike { get; } = strike;
    }
}
