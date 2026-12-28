using System.Diagnostics;
using System.Text.Json;

namespace NtfyBar.Core;

internal sealed class PluginSupervisor(Func<IPluginProcess> launch) : IDisposable
{
    private sealed class Session(IPluginProcess process)
    {
        internal IPluginProcess Process { get; } = process;
        internal Dictionary<string, long> Loaded { get; } = new(StringComparer.Ordinal);
    }

    private readonly SemaphoreSlim _turn = new(1);
    private readonly object _gate = new();
    private Session? _session;
    private long _generation;

    internal async ValueTask<JsonElement> Run(PluginInvocation invocation, Func<bool> available,
        Func<string, JsonElement, CancellationToken, Task<PluginBridgeResult>> bridge,
        Action<string?, double, bool> report, CancellationToken token)
    {
        var generation = Volatile.Read(ref _generation);
        await _turn.WaitAsync(token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (!available() || generation != Volatile.Read(ref _generation)) throw new ProviderException("the plugin is not loaded");
            var task = Task.Run(() => Exchange(generation, invocation, bridge, deadline.Token), deadline.Token);
            // The pipe may use synchronous OS handles. Closing the job wakes a blocked read.
            // Observe any late failure after the deadline has won.
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var result = await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!available() || generation != Volatile.Read(ref _generation)) throw new ProviderException("the plugin is not loaded");
            report(null, Stopwatch.GetElapsedTime(started).TotalSeconds, false);
            return result;
        }
        catch (PluginLaunchException ex)
        {
            report(ex.Message, 0, false);
            throw new ProviderException(ex.Message);
        }
        catch (PluginHookException ex)
        {
            if (ex.Fatal) ResetIfCurrent(generation);
            report(ex.Message, Stopwatch.GetElapsedTime(started).TotalSeconds, ex.Strike);
            throw new ProviderException(ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or
            JsonException or ObjectDisposedException)
        {
            var current = generation == Volatile.Read(ref _generation);
            ResetIfCurrent(generation);
            if (current && !token.IsCancellationRequested)
                report(deadline.IsCancellationRequested ? "took longer than 3 s and was stopped" : "the plugin host stopped unexpectedly",
                    Stopwatch.GetElapsedTime(started).TotalSeconds, true);
            throw new ProviderException("the plugin is not loaded");
        }
        finally { _turn.Release(); }
    }

    private JsonElement Exchange(long generation, PluginInvocation request,
        Func<string, JsonElement, CancellationToken, Task<PluginBridgeResult>> bridge, CancellationToken token)
    {
        var session = SessionFor(generation, token);
        var script = !request.Preview && session.Loaded.TryGetValue(request.Id, out var revision) && revision == request.Revision
            ? null : request.Script;
        var turn = Guid.NewGuid().ToString("N");
        PluginWire.Write(session.Process.Input, new
        {
            type = "run", turn, request.Id, request.Revision, script, request.Grants, request.Hook, request.Mode, request.Arguments, request.Preview,
        });
        var seq = 0;
        while (PluginWire.Read(session.Process.Output) is { } frame)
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
                    PluginWire.Write(session.Process.Input, new { type = "reply", turn, seq, reply.Ok, reply.Value });
                    break;
                case "result" when frame.Fields("type", "turn", "result"):
                    var result = frame.Field("result");
                    ValidateResult(request.Mode, result);
                    if (!request.Preview) session.Loaded[request.Id] = request.Revision;
                    return result;
                case "error" when frame.Fields("type", "turn", "reason"):
                    var reason = frame.Field("reason").Text();
                    if (reason == "timeout") throw new PluginHookException("took longer than 1 s and was stopped", true, true);
                    if (reason == "memory") throw new PluginHookException("used too much memory and was stopped", true, true);
                    if (reason == "load") throw new PluginHookException("script failed to load", true, false);
                    if (reason is "script" or "missing")
                    {
                        if (!request.Preview) session.Loaded[request.Id] = request.Revision;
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

    private Session SessionFor(long generation, CancellationToken token)
    {
        lock (_gate)
        {
            if (_generation != generation) throw new OperationCanceledException();
            if (_session is { } existing) return existing;
        }

        IPluginProcess process;
        try { process = launch(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            var detail = ex is System.ComponentModel.Win32Exception win32 ? $" (Windows error {win32.NativeErrorCode})" : "";
            throw new PluginLaunchException($"Plugin host couldn't start in its Windows job{detail}. Reload Plugins to retry.");
        }

        lock (_gate)
        {
            if (!token.IsCancellationRequested && _generation == generation) return _session = new(process);
        }
        process.Dispose();
        throw new OperationCanceledException();
    }

    private void ResetIfCurrent(long? expected)
    {
        Session? session;
        lock (_gate)
        {
            if (expected is { } generation && _generation != generation) return;
            if (expected is null) _generation++;
            session = _session;
            _session = null;
        }
        session?.Process.Dispose();
    }

    internal void Reset() => ResetIfCurrent(null);
    public void Dispose() => Reset();

    private sealed class PluginLaunchException(string message) : Exception(message);
    private sealed class PluginHookException(string message, bool fatal, bool strike) : Exception(message)
    {
        public bool Fatal { get; } = fatal;
        public bool Strike { get; } = strike;
    }
}
