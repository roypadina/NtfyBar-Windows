using NtfyBar.Core;
using static NtfyBar.Core.Tests.CoreCases;

namespace NtfyBar.Core.Tests;

/// <summary>What this PC sent is known again after a quit or a crash, however late its echo comes.</summary>
public sealed class OwnEchoTests : IDisposable
{
    private const string Tag = "ntfybar-win";
    private readonly TempDir _dir = new();
    private readonly List<Engine> _engines = [];
    private readonly TopicConfig _topic;
    private DateTimeOffset _now = Now;

    public OwnEchoTests()
    {
        var (config, topic, _) = Setup();
        config.Topics = [_topic = topic];
        topic.ProcessMissed = true;
        Store(_dir.File("first")).SaveConfig(config);
    }

    private static ConfigStore Store(string folder) => new(folder, new XorProtector());

    /// <summary>A second engine on the same folder is what a restart is.</summary>
    private (Engine Engine, List<string> Notified, FakeHandler Server) Launch(string folder, Func<int, CancellationToken, Task<HttpResponseMessage>> publish, params string[] lines)
    {
        var sent = 0;
        var server = new FakeHandler((request, ct) =>
        {
            if (request.Method != HttpMethod.Get) return publish(Interlocked.Increment(ref sent), ct);
            var body = new PushStream();
            body.Send(Msg.Open(T));
            foreach (var line in lines) body.Send(line);
            return Task.FromResult(FakeHandler.Stream(body));
        });
        var engine = new Engine(Store(folder), handler: server, clock: () => _now, saveDebounce: TimeSpan.FromMilliseconds(20));
        List<string> notified = [];
        engine.OnEffects += effects =>
        {
            lock (notified) notified.AddRange(effects.OfType<Effect.Notify>().Select(e => e.Message.Id));
            foreach (var publishing in effects.OfType<Effect.Publish>()) _ = engine.PublishDeliveryAsync(publishing, CancellationToken.None);
        };
        _engines.Add(engine);
        Assert.True(engine.Start());
        return (engine, notified, server);
    }

    /// <summary>The files as they are now: nothing the running engine does later gets in.</summary>
    private string Crash()
    {
        var copy = _dir.File("crashed");
        Directory.CreateDirectory(copy);
        foreach (var file in Directory.GetFiles(_dir.File("first")).Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))) File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        return copy;
    }

    private static string Line(string id, string message, string? tag = Tag, string? title = "Office PC", long after = 1) =>
        Msg.Line(id, T + after, message: message, extra: (title is null ? "" : $",\"title\":\"{title}\"") + (tag is null ? "" : $",\"tags\":[\"{tag}\"]"));

    private static Task<HttpResponseMessage> Id(int n) => Task.FromResult(FakeHandler.Json($$"""{"id":"own{{n}}"}"""));
    private static Task<HttpResponseMessage> Refuse(int n, CancellationToken ct) => Task.FromResult(FakeHandler.Status(403));
    private static string[] Sent(Engine engine) => [.. engine.History.Items.Where(i => i.Sent).Select(i => i.Id).Order(StringComparer.Ordinal)];

    /// <summary>The sender tag is not what tells: another PC can have the same, and rules and plugins send none.</summary>
    private Task<SendOutcome> Send(Engine engine, string? text, params string[] files) => engine.SendAsync(_topic.Id, text, null, files, "Office PC");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatWasSentIsKnownAfterARestartAndACrash(bool crash)
    {
        var (engine, _, _) = Launch(_dir.File("first"), (n, _) => Id(n));
        foreach (var name in new[] { "a.txt", "b.txt" }) File.WriteAllText(_dir.File(name), "An example");
        Assert.True((await engine.PublishAsync(new PublishRequest(_topic.Id, "one"))).Ok);
        Assert.True((await Send(engine, null, _dir.File("a.txt"), _dir.File("b.txt"))).Ok);
        var folder = _dir.File("first");
        if (crash) folder = Crash(); else engine.Dispose();
        _now += TimeSpan.FromHours(11);  // offline over night

        var (again, notified, _) = Launch(folder, Refuse, Line("own1", "one", tag: null, title: null), Line("own2", "a.txt", tag: "changed"), Line("own3", "b.txt", tag: "changed"),
            Line("theirs", "one", tag: null, title: null), Line("other", "a.txt", tag: "ntfybar-mac"));
        Assert.True(await Wait.Until(() => again.History.Items.Count == 5 && notified.Count == 2));
        Assert.Equal(["own1", "own2", "own3"], Sent(again));
        Assert.Equal(["theirs", "other"], notified);
        Assert.Equal(2, again.UnreadCount);
    }

    /// <summary>The app ends while the upload runs: the server has the message, the id never arrived.</summary>
    [Fact]
    public async Task ASendCutOffInTheMiddleIsKnownByItsWordsTagsAndTime()
    {
        using var stop = new CancellationTokenSource();
        var folder = "";
        var (engine, _, server) = Launch(_dir.File("first"), async (n, ct) =>
        {
            if (n == 1) return await Id(n);
            folder = Crash();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        Assert.True((await engine.PublishAsync(new PublishRequest(_topic.Id, "one", "Office PC", Tags: ["work"]))).Ok);
        var sending = engine.PublishAsync(new PublishRequest(_topic.Id, "two", "Office PC", Tags: ["work"]), ct: stop.Token);
        Assert.True(await Wait.Until(() => folder.Length > 0));
        _now += TimeSpan.FromHours(1);
        var (again, notified, _) = Launch(folder, Refuse, Line("own1", "one", "work"), Line("own2", "two", "work"), Line("theirs", "two", "ntfybar-mac"),
            Line("later", "two", "work", after: 3600), Line("again", "two", "work", after: 2), Line("never", "three", "work"));
        Assert.True(await Wait.Until(() => again.History.Items.Count == 6 && notified.Count == 4));
        Assert.Equal(["own1", "own2"], Sent(again));
        stop.Cancel();
        await sending;
    }

    /// <summary>Several files in one send, cut off in the second: both are ours, the same file from another device is not.</summary>
    [Fact]
    public async Task FilesOfOneSendAreKnownAfterACrashInTheMiddle()
    {
        using var stop = new CancellationTokenSource();
        var folder = "";
        var (engine, _, _) = Launch(_dir.File("first"), async (n, ct) =>
        {
            if (n == 1) return await Id(n);
            folder = Crash();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        var files = new[] { "a.txt", "b.txt", "c.txt" }.Select(_dir.File).ToArray();
        foreach (var file in files) File.WriteAllText(file, "An example");
        var sending = engine.SendAsync(_topic.Id, null, null, files, "Office PC", ct: stop.Token);
        Assert.True(await Wait.Until(() => folder.Length > 0));
        _now += TimeSpan.FromHours(1);
        var (again, notified, _) = Launch(folder, Refuse, Line("own1", "a.txt"), Line("own2", "b.txt"),
            Line("theirs", "b.txt", "ntfybar-mac"), Line("never", "c.txt", "ntfybar-mac"));
        Assert.True(await Wait.Until(() => again.History.Items.Count == 4 && notified.Count == 2));
        Assert.Equal(["own1", "own2"], Sent(again));
        stop.Cancel();
        await sending;
    }

    /// <summary>A rule that sends to a topic it listens to must not answer itself after a restart, over and over.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARuleDoesNotRunOnWhatItSentBeforeTheRestart(bool crash)
    {
        Store(_dir.File("first")).SaveRules(new() { Rules = [new Rule("forward") { TopicIds = [_topic.Id], Conditions = [Step("priority", ("op", "<="), ("value", 5))], Actions = [Step("publish", ("topicId", _topic.Id), ("message", "seen: {message}"))], MatchMode = MatchMode.All }] });
        var (engine, _, server) = Launch(_dir.File("first"), (n, _) => Id(n), Line("start", "hello", "script"));
        Assert.True(await Wait.Until(() => server.Requests.Any(r => r.Method == HttpMethod.Post)));
        Assert.True(await Wait.Until(() => new EchoGuard(() => _now, Store(_dir.File("first"))).IsOwnEcho(_topic.ServerId, Msg.Make("own1"), null)));
        await engine.FlushHistoryAsync(CancellationToken.None);
        var folder = _dir.File("first");
        if (crash) folder = Crash(); else engine.Dispose();
        _now += TimeSpan.FromMinutes(3);

        var (again, _, second) = Launch(folder, (n, _) => Id(n + 10), Line("own1", "seen: hello", tag: null, title: null, after: 2), Line("next", "world", "script", after: 3));
        Assert.True(await Wait.Until(() => second.Requests.Any(r => r.Method == HttpMethod.Post)));
        Assert.Equal("seen: world", System.Text.Json.JsonDocument.Parse(Assert.Single(second.Requests, r => r.Method == HttpMethod.Post).BodyText).RootElement.GetProperty("message").GetString());
        Assert.Contains("own1", Sent(again));
    }

    /// <summary>The app can end after an echo was seen and before History is on disk. Then the server sends it again.</summary>
    [Fact]
    public async Task AnEchoSeenTwiceStaysOurs()
    {
        var (engine, _, _) = Launch(_dir.File("first"), (n, _) => Id(n));
        Assert.True((await engine.PublishAsync(new PublishRequest(_topic.Id, "one"))).Ok);
        var guard = new EchoGuard(() => _now, Store(_dir.File("first")));
        Assert.True(guard.IsOwnEcho(_topic.ServerId, Msg.Make("own1", message: "one"), null));
        Assert.True(new EchoGuard(() => _now, Store(_dir.File("first"))).IsOwnEcho(_topic.ServerId, Msg.Make("own1", message: "one"), null));
    }

    /// <summary>Two rules send the same words at once, and the echoes come in another order than the answers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualSendsAtTheSameMomentAreBothOurs(bool firstAnswersFirst)
    {
        var server = Guid.NewGuid();
        var guard = new EchoGuard(() => _now, Store(_dir.File("first")));
        bool Ours(string id) => guard.IsOwnEcho(server, Msg.Make(id, T, "same"), null);
        var first = guard.Begin(server, "example-topic", null, "same", []);
        var second = guard.Begin(server, "example-topic", null, "same", []);
        Assert.True(Ours("second"));
        if (firstAnswersFirst) guard.Complete(first, server, "example-topic", "first", arrived: true);
        guard.Complete(second, server, "example-topic", "second", arrived: true);
        Assert.True(Ours("first"));
        guard.Complete(first, server, "example-topic", "first", arrived: true);
        Assert.False(Ours("theirs"));
        Assert.Equal(2, guard.Count);
    }

    /// <summary>A virus scanner can hold the file at the start. What it says must not be lost to the next send.</summary>
    [Fact]
    public void AFileThatCannotBeReadAtTheStartIsReadLater()
    {
        var server = Guid.NewGuid();
        var store = Store(_dir.File("first"));
        var before = new EchoGuard(() => _now, store);
        before.Complete(before.Begin(server, "example-topic", null, "one", []), server, "example-topic", "own1", arrived: true);
        var bytes = File.ReadAllBytes(store.SentPath);
        File.Delete(store.SentPath);
        Directory.CreateDirectory(store.SentPath);  // cannot be opened, on every system
        var guard = new EchoGuard(() => _now, store);
        guard.Begin(server, "example-topic", null, "two", []);
        Directory.Delete(store.SentPath);
        File.WriteAllBytes(store.SentPath, bytes);
        guard.Begin(server, "example-topic", null, "three", []);
        Assert.True(guard.IsOwnEcho(server, Msg.Make("own1", T, "one"), null));
        Assert.Equal(3, new EchoGuard(() => _now, store).Count);
    }

    /// <summary>No answer, or a gateway's, does not say that nothing arrived; a refusal does.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(504)]
    public async Task ALostAnswerKeepsWaitingAndARefusalDoesNot(int answer)
    {
        var (engine, _, _) = Launch(_dir.File("first"), (n, ct) => n > 1 ? Refuse(n, ct)
            : answer == 0 ? throw new HttpRequestException("lost") : Task.FromResult(FakeHandler.Status(answer)));
        foreach (var text in new[] { "lost", "refused" })
            Assert.False((await engine.PublishAsync(new PublishRequest(_topic.Id, text))).Ok);
        engine.Dispose();
        var (again, notified, _) = Launch(_dir.File("first"), Refuse, Line("own1", "lost", null, null), Line("theirs", "refused", null, null));
        Assert.True(await Wait.Until(() => again.History.Items.Count == 2 && notified.Count == 1));
        Assert.Equal(["own1"], Sent(again));
        Assert.Equal(["theirs"], notified);
    }

    [Fact]
    public async Task TheFileHoldsNoTextAndForgetsAfterAWeek()
    {
        var (engine, _, _) = Launch(_dir.File("first"), (_, _) => throw new HttpRequestException("lost"));
        await engine.PublishAsync(new PublishRequest(_topic.Id, "a private text", "Private title", Tags: ["private-tag"]));
        var bytes = File.ReadAllBytes(Path.Combine(_dir.File("first"), "sent.dat"));
        foreach (var text in new[] { bytes, new XorProtector().Unprotect(bytes) }.Select(System.Text.Encoding.UTF8.GetString))
        {
            Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_topic.Topic, text);
        }
        Assert.Equal(1, new EchoGuard(() => _now, Store(_dir.File("first"))).Count);
        _now += TimeSpan.FromDays(8);
        Assert.Equal(0, new EchoGuard(() => _now, Store(_dir.File("first"))).Count);
        File.WriteAllBytes(Path.Combine(_dir.File("first"), "sent.dat"), new XorProtector().Protect("""[7,{"id":"x"},"y"]"""u8.ToArray()));
        Assert.Equal(0, new EchoGuard(() => _now, Store(_dir.File("first"))).Count);
    }

    public void Dispose()
    {
        foreach (var engine in _engines) engine.Dispose();
        _dir.Dispose();
    }
}
