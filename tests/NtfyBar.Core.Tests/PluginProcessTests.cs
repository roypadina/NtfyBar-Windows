using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

[Collection(PluginTestProcess.Alone)]
public sealed class PluginProcessTests
{
    private static PluginInvocation Request(string script, string id = "com.example.test", string hook = "test",
        string mode = "condition", string[]? grants = null)
        => new(id, 1, Encoding.UTF8.GetBytes(script), grants ?? [], hook, mode, PluginWire.Value(new object[] { new { }, new { } }));

    [Theory]
    [InlineData("while (true) {}")]
    [InlineData("try { while (true) {} } catch { return true; }")]
    [InlineData("return /(a+)+$/.test('a'.repeat(60) + 'X');")]
    [InlineData("new ArrayBuffer(268435456); return true;")]
    [InlineData("var a = []; while (true) a.push('X'.repeat(100000));")]
    public async Task LimitsStopTheWorkerAndTheNextPluginRuns(string body)
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var start = Stopwatch.GetTimestamp();
        var strikes = 0;
        await Assert.ThrowsAsync<ProviderException>(() => supervisor.Run(Request($"function test() {{ {body} }}"), () => true,
            Deny, (_, _, strike) => { if (strike) strikes++; }, CancellationToken.None).AsTask());
        Assert.Equal(1, strikes);
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4));
        Assert.True((await Run(supervisor, Request("function test() { return true; }", "com.example.next"))).GetBoolean());
    }

    [Fact]
    public async Task InteropAndStringCompilationAreAbsentAndOldPromiseJobsCannotUseTheNextTrigger()
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var calls = 0;
        var request = Request("""
            var resolve;
            function test() {
                new Promise(r => { resolve = r; }).then(() => ntfy.copy("late"));
                Promise.resolve().then(() => ntfy.copy("also late"));
                for (const compile of [() => eval('1'), () => Function('return 1'), () => ntfy.copy.constructor('return 1')])
                    try { compile(); return false; } catch {}
                return typeof importNamespace === 'undefined' && typeof System === 'undefined'
                    && typeof require === 'undefined' && typeof fetch === 'undefined'
                    && typeof process === 'undefined' && typeof ntfy.copy.GetType === 'undefined';
            }
            function next() { resolve(); return true; }
            """, grants: ["clipboard.write"]);
        Task<PluginBridgeResult> Bridge(string method, JsonElement args, CancellationToken token)
        {
            calls++;
            return Task.FromResult(PluginBridgeResult.Allow(true));
        }
        Assert.True((await Run(supervisor, request, Bridge)).GetBoolean());
        Assert.True((await Run(supervisor, request with { Hook = "next" }, Bridge)).GetBoolean());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FloodOfBridgeCallsIsCappedAndUndefinedStorageValueIsDenied()
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var count = 0;
        var request = Request("""
            function test() {
                try { ntfy.storage.set('x', undefined); return false; } catch {}
                for (var i = 0; i < 200; i++) {
                    try { ntfy.copy('demo'); } catch {}
                }
                return true;
            }
            """, grants: ["clipboard.write", "storage"]);
        Assert.True((await Run(supervisor, request, (method, _, _) =>
        {
            Assert.Equal("copy", method);
            count++;
            return Task.FromResult(PluginBridgeResult.Allow(true));
        })).GetBoolean());
        Assert.InRange(count, 1, PluginWire.MaxCalls);
    }

    [Theory]
    [InlineData("""{"type":"result","result":true,"topicId":"forged"}""")]
    [InlineData("""{"type":"result","result":true,"result":false}""")]
    [InlineData("""{"type":"result","result":"yes"}""")]
    [InlineData("""{"type":"call","seq":2,"method":"copy","args":["demo"]}""")]
    [InlineData("""{"type":"call","seq":1,"method":"runCommand","args":["demo"]}""")]
    [InlineData(null)]
    public async Task ForgedAndOversizedAnswersTerminateTheSession(string? response)
    {
        var forged = new FakeProcess(frame =>
        {
            var turn = frame.Field("turn").Text();
            var raw = response?.Insert(1, JsonSerializer.Serialize(new { turn })[1..^1] + ",");
            var bytes = raw is null ? new byte[4] : new byte[4 + Encoding.UTF8.GetByteCount(raw)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, raw is null ? PluginWire.MaxFrame + 1 : bytes.Length - 4);
            if (raw is not null) Encoding.UTF8.GetBytes(raw, bytes.AsSpan(4));
            return bytes;
        });
        using var supervisor = new PluginSupervisor((_, _, _) => !forged.Disposed ? forged : new PluginTestProcess());
        var strikes = 0;
        var request = Request("function test() { return true; }");
        await Assert.ThrowsAsync<ProviderException>(() => supervisor.Run(request, () => true,
            (_, _, _) => throw new InvalidOperationException("Forged bridge call was accepted"),
            (_, _, strike) => { if (strike) strikes++; }, CancellationToken.None).AsTask());
        Assert.True(forged.Disposed);
        Assert.Equal(1, strikes);
        Assert.True((await Run(supervisor, request)).GetBoolean());
    }

    [Theory]
    [InlineData("--dead-child")]
    [InlineData("--silent-child")]
    public async Task DeadOrSilentChildIsReplacedWithoutBlockingTheCaller(string firstChild)
    {
        var starts = 0;
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess(++starts == 1 ? firstChild : PluginHost.Argument));
        var request = Request("function test() { return true; }");
        var first = Run(supervisor, request).AsTask();
        var next = Run(supervisor, request).AsTask();
        Assert.False(first.IsCompleted);
        await Assert.ThrowsAsync<ProviderException>(() => first);
        Assert.True((await next).GetBoolean());
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task WrongReturnsJavaScriptErrorsAndOversizedPopupsLeaveTheWorkerUsable()
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var request = Request("""
            function test() { return "yes"; }
            function boom() { throw new Error("made up"); }
            function huge() { return {popup:{title:'demo', state:'z'.repeat(70000)}}; }
            function good() { return true; }
            """);
        foreach (var hook in new[] { "test", "boom", "huge", "missing" })
            await Assert.ThrowsAsync<ProviderException>(() => Run(supervisor, request with { Hook = hook, Mode = hook == "huge" ? "action" : "condition" }).AsTask());
        Assert.True((await Run(supervisor, request with { Hook = "good" })).GetBoolean());
    }

    [Fact]
    public async Task FourDifferentPackagesCanRunWhileTheFifthWaits()
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request("function test() { return ntfy.copy('demo'); }", grants: ["clipboard.write"]);

        async Task<PluginBridgeResult> Pause(string method, JsonElement args, CancellationToken token)
        {
            entered.Release();
            await release.Task.WaitAsync(token);
            return PluginBridgeResult.Allow(true);
        }

        var runs = Enumerable.Range(1, 5).Select(i => Run(supervisor, request with { Id = "com.example.demo" + i }, Pause).AsTask()).ToArray();
        try
        {
            for (var i = 0; i < 4; i++) Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.False(await entered.WaitAsync(TimeSpan.FromMilliseconds(100)));
        }
        finally { release.TrySetResult(); }
        Assert.All(await Task.WhenAll(runs), result => Assert.True(result.GetBoolean()));
    }

    [Fact]
    public async Task ASlowBridgeDoesNotSpendTheScriptTimeAndPreviewReportsNothing()
    {
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess());
        var request = Request("function test() { return ntfy.copy('demo'); }", grants: ["clipboard.write"]);
        double elapsed = 0;
        var reports = 0;
        var live = await supervisor.Run(request, () => true, async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(3200), ct);
            return PluginBridgeResult.Allow(true);
        }, (_, seconds, _) => { elapsed = seconds; reports++; }, CancellationToken.None);
        Assert.True(live.GetBoolean());
        Assert.InRange(elapsed, 0, 2.5);
        await supervisor.Run(request with { Preview = true }, () => true, (_, _, _) => Task.FromResult(PluginBridgeResult.Allow(true)),
            (_, _, _) => reports++, CancellationToken.None);
        Assert.Equal(1, reports);
    }

    [Fact]
    public async Task AnIdleWorkerResetsGlobalsAfterTenMinutes()
    {
        var time = new IdleTimerProvider();
        using var supervisor = new PluginSupervisor((_, _, _) => new PluginTestProcess(), time);
        var request = Request("var count = 0; function test() { return ++count === 1; }");
        Assert.True((await Run(supervisor, request)).GetBoolean());
        Assert.False((await Run(supervisor, request)).GetBoolean());
        Assert.Equal(TimeSpan.FromMinutes(10), time.Delay);
        time.Fire();
        Assert.True((await Run(supervisor, request)).GetBoolean());
    }

    private sealed class IdleTimerProvider : TimeProvider
    {
        private Action? _onIdle;
        internal TimeSpan Delay { get; private set; }
        internal void Fire() => _onIdle!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delay = dueTime;
            _onIdle = () => callback(state);
            return new InactiveTimer();
        }

        private sealed class InactiveTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static Task<PluginBridgeResult> Deny(string method, JsonElement args, CancellationToken token) =>
        Task.FromResult(PluginBridgeResult.Deny);

    private static ValueTask<JsonElement> Run(PluginSupervisor supervisor, PluginInvocation request,
        Func<string, JsonElement, CancellationToken, Task<PluginBridgeResult>>? bridge = null)
        => supervisor.Run(request, () => true, bridge ?? Deny, (_, _, _) => { }, CancellationToken.None);

    internal sealed class FakeProcess : IPluginProcess
    {
        private readonly MemoryStream _input = new();
        public Stream Input => _input;
        public Stream Output { get; }
        public bool Disposed { get; private set; }

        internal FakeProcess(Func<JsonElement, byte[]> respond)
        {
            Output = new ScriptedOutput(() =>
            {
                using var request = new MemoryStream(_input.ToArray());
                return respond(PluginWire.Read(request)!.Value);
            });
        }

        public void Dispose() => Disposed = true;

        private sealed class ScriptedOutput(Func<byte[]> respond) : MemoryStream
        {
            private bool _started;

            public override int Read(Span<byte> buffer)
            {
                if (!_started)
                {
                    _started = true;
                    Write(respond());
                    Position = 0;
                }
                return base.Read(buffer);
            }
        }
    }
}
