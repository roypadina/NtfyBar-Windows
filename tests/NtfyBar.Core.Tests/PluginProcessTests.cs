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
        using var supervisor = new PluginSupervisor(() => new PluginTestProcess());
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
        using var supervisor = new PluginSupervisor(() => new PluginTestProcess());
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
        using var supervisor = new PluginSupervisor(() => new PluginTestProcess());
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
        using var supervisor = new PluginSupervisor(() => !forged.Disposed ? forged : new PluginTestProcess());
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
        using var supervisor = new PluginSupervisor(() => new PluginTestProcess(++starts == 1 ? firstChild : PluginHost.Argument));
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
        using var supervisor = new PluginSupervisor(() => new PluginTestProcess());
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
