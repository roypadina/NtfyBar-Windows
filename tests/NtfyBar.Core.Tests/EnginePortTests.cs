using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class EnginePortTests
{
    private sealed class SwitchableProtector : ISecretProtector
    {
        private readonly XorProtector _inner = new();
        public volatile bool Fail;
        public int Attempts;
        public byte[] Protect(byte[] plain)
        {
            Interlocked.Increment(ref Attempts);
            return Fail ? throw new CryptographicException() : _inner.Protect(plain);
        }

        public byte[] Unprotect(byte[] cipher) => _inner.Unprotect(cipher);
    }

    [Fact]
    public async Task FailedHistorySavesHoldBookmarkThroughReconnectConfigEditAndStop()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var protector = new SwitchableProtector();
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var t = CoreCases.T;
        store.SaveRecent([CoreCases.Item(topic, "stored", time: t - 10)]);
        store.SaveState(new Dictionary<Guid, StreamCursor> { [topic.ServerId] = new() { Time = t - 10, Ids = ["stored"] } });
        var server = new FakeNtfy();
        var first = server.NextStream();
        var second = server.NextStream();
        var third = server.NextStream();
        var notices = new ConcurrentQueue<string>();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMilliseconds(35));
        engine.OnEffects += effects =>
        {
            foreach (var notice in effects.OfType<Effect.Notify>()) notices.Enqueue(notice.Message.Id);
        };
        engine.Start();
        protector.Fail = true;

        first.Send(Msg.Open(t));
        first.Send(Msg.Line("a", t + 1));
        first.Send(Msg.Line("b", t + 5));
        Assert.True(await Wait.Until(() => protector.Attempts >= 2));
        Assert.Equal(t - 10, store.LoadState()[topic.ServerId].Time);
        Assert.Equal(["stored"], store.LoadRecent(config).Select(i => i.Id));

        engine.ReconnectAll();
        Assert.True(await Wait.Until(() => server.StreamRequests.Count >= 2));
        Assert.Equal((t - 10).ToString(CultureInfo.InvariantCulture), server.StreamRequests[1].Query["since"]);
        second.Send(Msg.Open(t + 10));
        second.Send(Msg.Line("a", t + 1));
        second.Send(Msg.Line("b", t + 5));
        second.Send(Msg.Line("c", t + 10));
        Assert.True(await Wait.Until(() => engine.History.Count() == 4));
        var edited = engine.Config.Clone();
        edited.Servers[0].Url = "https://changed.example";
        engine.UpdateConfig(edited);
        Assert.True(await Wait.Until(() => server.StreamRequests.Count >= 3));
        Assert.Equal((t - 10).ToString(CultureInfo.InvariantCulture), server.StreamRequests[2].Query["since"]);
        third.Send(Msg.Open(t + 11));
        third.Send(Msg.Line("b", t + 5));
        third.Send(Msg.Line("d", t + 12));
        Assert.True(await Wait.Until(() => notices.Contains("d")));
        Assert.Single(notices, id => id == "a");
        Assert.Single(notices, id => id == "b");
        engine.Stop();
        Assert.Equal(t - 10, store.LoadState()[topic.ServerId].Time);

        protector.Fail = false;
        var replay = new FakeNtfy();
        var body = replay.NextStream();
        using var again = new Engine(store, handler: replay.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromSeconds(30));
        again.Start();
        Assert.Equal((t - 10).ToString(CultureInfo.InvariantCulture), Assert.Single(replay.StreamRequests).Query["since"]);
        body.Send(Msg.Open(t + 13));
        foreach (var (id, offset) in new[] { ("a", 1), ("b", 5), ("c", 10), ("d", 12) })
            body.Send(Msg.Line(id, t + offset));
        Assert.True(await Wait.Until(() => again.History.Count() == 5));
        Assert.Equal(t - 10, store.LoadState()[topic.ServerId].Time);
        again.Stop();
        Assert.Equal(t + 12, store.LoadState()[topic.ServerId].Time);
        Assert.Equal(5, store.LoadRecent(edited).Count);
    }

    [Fact]
    public async Task NoBookmarkAndDeleteClearReopenKeepDeliveryConsistent()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var first = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromSeconds(30));
        engine.Start();
        // Not everything the server still holds: old clips must not arrive on a new PC.
        Assert.False(Assert.Single(server.StreamRequests).Query.ContainsKey("since"));
        first.Send(Msg.Open(CoreCases.T));
        first.Send(Msg.Line("same", CoreCases.T + 1));
        first.Send(Msg.Line("same", CoreCases.T + 1, topic: other.Topic));
        first.Send(Msg.Line("clear", CoreCases.T + 2));
        Assert.True(await Wait.Until(() => engine.History.Count() == 3));
        Assert.True(engine.Delete(engine.History.Find(topic.Id, "same")!));
        engine.ClearHistory(topic.Id);
        Assert.Equal(1, engine.UnreadCount);
        engine.Stop();

        var replay = new FakeNtfy();
        var next = replay.NextStream();
        using var again = new Engine(store, handler: replay.Handler, clock: () => CoreCases.Now);
        again.Start();
        next.Send(Msg.Open(CoreCases.T + 9));
        next.Send(Msg.Line("same", CoreCases.T + 1));
        next.Send(Msg.Line("clear", CoreCases.T + 2));
        next.Send(Msg.Line("new", CoreCases.T + 10));
        Assert.True(await Wait.Until(() => again.History.Find(topic.Id, "new") is not null));
        Assert.Null(again.History.Find(topic.Id, "same"));
        Assert.Null(again.History.Find(topic.Id, "clear"));
        Assert.NotNull(again.History.Find(other.Id, "same"));
    }

    [Fact]
    public async Task FirstUnsavedBatchReplaysAfterRestartAndSaveRetriesWhenStorageHeals()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var protector = new SwitchableProtector { Fail = true };
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var first = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMilliseconds(35));
        engine.Start();
        first.Send(Msg.Open(CoreCases.T));
        first.Send(Msg.Line("first", CoreCases.T + 1));
        Assert.True(await Wait.Until(() => protector.Attempts > 0));
        engine.Stop();
        Assert.Equal(CoreCases.T, store.LoadState()[topic.ServerId].Time);

        var replay = new FakeNtfy();
        var second = replay.NextStream();
        using var again = new Engine(store, handler: replay.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMilliseconds(35));
        again.Start();
        Assert.Equal(CoreCases.T.ToString(), Assert.Single(replay.StreamRequests).Query["since"]);
        second.Send(Msg.Open(CoreCases.T + 8));
        second.Send(Msg.Line("first", CoreCases.T + 1));
        Assert.True(await Wait.Until(() => again.History.Find(topic.Id, "first") is not null));
        Assert.Equal(CoreCases.T, store.LoadState()[topic.ServerId].Time);
        protector.Fail = false;
        Assert.True(await Wait.Until(() => store.LoadState().GetValueOrDefault(topic.ServerId)?.Time == CoreCases.T + 1));
        Assert.Equal("first", Assert.Single(store.LoadRecent(config)).Id);
    }

    [Fact]
    public async Task EffectsSuppressOldEventsFetchLongTextAndCountPanelUnread()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        topic.Notify = false;
        topic.CopyToClipboard = true;
        other.InPanel = false;
        other.Notify = false;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var body = new PushStream();
        var handler = new FakeHandler(q => q.RequestUri!.AbsolutePath.EndsWith("/json") ? FakeHandler.Stream(body) : FakeHandler.Status(200, "whole text"));
        var got = new ConcurrentQueue<Effect>();
        var old = new ConcurrentQueue<string>();
        using var engine = new Engine(store, handler: handler, clock: () => CoreCases.Now, missedDebounce: TimeSpan.FromMilliseconds(35));
        engine.MessageReceived += incoming => old.Enqueue(incoming.Message.Id);
        engine.MissedSummaryReady += _ => old.Enqueue("legacy summary");
        engine.OnEffects += effects => { foreach (var e in effects) got.Enqueue(e); };
        engine.Start();
        var t = CoreCases.T;
        body.Send(Msg.Open(t));
        body.Send(Msg.Line("away", t - 301));
        body.Send(Msg.Line("fresh", t - 300, message: "recent"));
        body.Send(Msg.Line("own", t + 1, extra: ""","tags":["ntfybar-win"]"""));
        body.Send(Msg.Line("clip", t + 2, message: "preview",
            extra: ""","attachment":{"name":"clip.txt","type":"text/plain","url":"https://ntfy.example/file/clip","size":10}"""));
        body.Send(Msg.Line("hidden", t + 3, topic: other.Topic));
        Assert.True(await Wait.Until(() => got.Count >= 3 && engine.History.Count() == 5));
        Assert.Empty(old);
        Assert.Equal(["recent", "whole text"], got.OfType<Effect.Copy>().Select(e => e.Text));
        Assert.Equal(new Effect.SummaryNotification(topic.Id, "Builds", 1), Assert.Single(got.OfType<Effect.SummaryNotification>()));
        Assert.Equal((4, 3), (engine.UnreadCount, engine.PanelUnreadCount));
        Assert.True(engine.History.Find(topic.Id, "own")!.Read);
        Assert.Equal("whole text", engine.History.Find(topic.Id, "clip")!.Body);
        Assert.Contains("preview", engine.History.Find(topic.Id, "clip")!.Raw);
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.StartsWith("/file/"));
    }

    [Fact]
    public async Task OutsideEditsApplyAndMalformedFilesAreLeftAlone()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var body = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, reloadInterval: TimeSpan.FromMilliseconds(40));
        var rules = new RulesFile { Rules = [new Rule("only") { TopicIds = [other.Id], Conditions = [CoreCases.Step("priority")], Actions = [CoreCases.Step("notify")] }] };
        engine.Start();
        store.SaveRules(rules);
        config.Topics[0].Label = "Edited";
        store.SaveConfig(config);
        Assert.True(await Wait.Until(() => engine.Config.Topic(topic.Id)?.Label == "Edited" && engine.Rules.Rules.Count == 1, 1800));
        Assert.Single(server.StreamRequests);
        File.WriteAllText(store.ConfigPath, "{ broken");
        File.WriteAllText(store.RulesPath, "[ broken");
        Assert.False(engine.ReloadFromDisk());
        Assert.Equal("Edited", engine.Config.Topic(topic.Id)!.Label);
        Assert.Single(engine.Rules.Rules);
        Assert.Throws<IOException>(() => engine.UpdateConfig(config));
        Assert.Throws<IOException>(() => engine.UpdateRules(rules));
        Assert.Equal("{ broken", File.ReadAllText(store.ConfigPath));
        Assert.Equal("[ broken", File.ReadAllText(store.RulesPath));
        store.SaveRules(rules);
        Assert.True(engine.ReloadIfChangedOnDisk());
        config.Topics.Remove(other);
        store.SaveConfig(config);
        Assert.True(await Wait.Until(() => engine.Config.Topics.Count == 1 && engine.Rules.Rules[0].Enabled == false, 1800));
        var detached = Assert.Single(store.LoadRules()!.Rules);
        Assert.Empty(detached.TopicIds);
        Assert.False(detached.Enabled);
        body.End();
    }

    [Fact]
    public async Task RulePublishCapsAtArrivalLimitsPerKeyAndStopsEarlyEcho()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var wall = new DateTime(2025, 12, 12, 19, 59, 0);
        var now = new DateTimeOffset(wall, TimeZoneInfo.Local.GetUtcOffset(wall));
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var body = new PushStream();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (q, ct) =>
        {
            if (q.RequestUri!.AbsolutePath.EndsWith("/json")) return FakeHandler.Stream(body);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return FakeHandler.Json("""{"id":"early"}""");
        });
        var effects = new ConcurrentQueue<Effect>();
        using var engine = new Engine(store, handler: handler, clock: () => now);
        engine.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        engine.Start();
        body.Send(Msg.Open(now.ToUnixTimeSeconds()));
        var publish = engine.PublishAsync(new PublishRequest(topic.Id, "echo", "Title", 5), "rules");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        body.Send(Msg.Line("early", now.ToUnixTimeSeconds() + 1, message: "echo", extra: ""","title":"Title" """));
        Assert.True(await Wait.Until(() => engine.History.Find(topic.Id, "early") is not null));
        Assert.True(engine.History.Find(topic.Id, "early")!.Read);
        Assert.Empty(effects);
        release.SetResult();
        Assert.True((await publish).Ok);

        var scheduled = new PublishRequest(topic.Id, "snoozed", Priority: 5, Delay: 60);
        for (var i = 0; i < 9; i++) Assert.True((await engine.PublishAsync(scheduled, "rules")).Ok);
        Assert.Equal(PublishStatus.RateLimited, (await engine.PublishAsync(scheduled, "rules")).Status);
        Assert.True((await engine.PublishAsync(scheduled, "plugin.example")).Ok);
        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        var json = JsonDocument.Parse(posts[0].Body!).RootElement;
        Assert.Equal(5, json.GetProperty("priority").GetInt32());
        json = JsonDocument.Parse(posts[^1].Body!).RootElement;
        Assert.Equal((4, "60s"), (json.GetProperty("priority").GetInt32(), json.GetProperty("delay").GetString()));
        body.Send(Msg.Line("scheduled", now.ToUnixTimeSeconds() + 60, message: "snoozed"));
        Assert.True(await Wait.Until(() => effects.OfType<Effect.Notify>().Any(e => e.Message.Id == "scheduled")));
    }

    [Fact]
    public async Task PartialSendReportsOnlyConfirmedPartsAndRetriesTheRest()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var files = new[] { dir.File("first.txt"), dir.File("second.txt"), dir.File("third.txt") };
        foreach (var path in files) File.WriteAllText(path, Path.GetFileName(path));
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var shouldFail = true;
        var handler = new FakeHandler(q => q.Method == HttpMethod.Get ? FakeHandler.Stream(new PushStream())
            : shouldFail && q.RequestUri!.Query.Contains("second.txt") ? FakeHandler.Status(403) : FakeHandler.Json("{}"));
        using var engine = new Engine(store, handler: handler);
        engine.Start();
        var sent = await engine.SendAsync(topic.Id, "hello", [1], files);
        Assert.False(sent.Ok);
        Assert.Equal(new SendProgress(true, true, 1), sent.Progress);
        Assert.Contains("(3 of 5 went out)", sent.Text);
        var remaining = sent.Progress.Remaining("hello", [1], files);
        Assert.Equal((null, null), (remaining.Text, remaining.Image));
        Assert.Equal(files[1..], remaining.Files);
        shouldFail = false;
        var retry = await engine.SendAsync(topic.Id, remaining.Text, remaining.Image, remaining.Files);
        Assert.True(retry.Ok);
        Assert.Equal(new SendProgress(FilesSent: 2), retry.Progress);
        Assert.Equal(["clip.png", "first.txt", "second.txt", "second.txt", "third.txt"],
            handler.Requests.Where(r => r.Method == HttpMethod.Put).Select(r => r.Query["filename"]));
    }

    [Fact]
    public async Task ReconnectBurstHasLeadingAndTrailingRetryAndAuthBudget()
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        for (var i = 0; i < 7; i++) server.NextStatus(401);
        var now = CoreCases.Now;
        using var engine = new Engine(store, handler: server.Handler, clock: () => now);
        engine.Start();
        Assert.True(await Wait.Until(() => engine.OverallStatus?.State == StreamState.AuthFailed));
        engine.ReconnectAll();
        for (var i = 0; i < 8; i++) engine.ReconnectAll();
        Assert.Equal(2, server.StreamRequests.Count);
        Assert.True(await Wait.Until(() => server.StreamRequests.Count == 3, 1800));
        for (var i = 0; i < 5; i++)
        {
            now = now.AddSeconds(2);
            engine.ReconnectAll();
        }
        Assert.Equal(6, server.StreamRequests.Count);
        Assert.Equal(StreamState.AuthFailed, engine.OverallStatus?.State);
    }

    [Fact]
    public async Task DirectReconnectCancelsTrailingAndHealthyStreamsCanAlwaysReconnect()
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var now = CoreCases.Now;
        var bodies = Enumerable.Range(0, 9).Select(_ => server.NextStream()).ToArray();
        using var engine = new Engine(store, handler: server.Handler, clock: () => now);
        engine.Start();
        bodies[0].Send(Msg.Open(CoreCases.T));
        Assert.True(await Wait.Until(() => engine.OverallStatus?.State == StreamState.Connected));
        engine.ReconnectAll();
        engine.ReconnectAll();
        Assert.Equal(2, server.StreamRequests.Count);
        now = now.AddSeconds(2);
        engine.ReconnectAll();
        Assert.Equal(3, server.StreamRequests.Count);
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        Assert.Equal(3, server.StreamRequests.Count);
        for (var i = 3; i < bodies.Length; i++)
        {
            bodies[i - 1].Send(Msg.Open(now.ToUnixTimeSeconds()));
            Assert.True(await Wait.Until(() => engine.OverallStatus?.State == StreamState.Connected));
            now = now.AddSeconds(2);
            engine.ReconnectAll();
        }
        Assert.Equal(9, server.StreamRequests.Count);
    }

    [Fact]
    public async Task SlowAuthRetriesUseBudgetUntilAnOpenRecoversTheStream()
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var now = CoreCases.Now;
        var healthy = new PushStream();
        var count = 0;
        var handler = new FakeHandler(async (_, ct) =>
        {
            var request = Interlocked.Increment(ref count);
            if (request == 1) return FakeHandler.Status(401);
            if (request == 7) return FakeHandler.Stream(healthy);
            if (request > 7) return FakeHandler.Stream(new PushStream());
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return FakeHandler.Status(401);
        });
        using var engine = new Engine(store, handler: handler, clock: () => now);
        engine.Start();
        Assert.True(await Wait.Until(() => engine.OverallStatus?.State == StreamState.AuthFailed));
        for (var i = 0; i < 7; i++)
        {
            engine.ReconnectAll();
            now = now.AddSeconds(2);
        }
        Assert.Equal(6, handler.Requests.Count);
        Assert.Equal(StreamState.Connecting, engine.OverallStatus?.State);
        now = now.AddMinutes(10);
        engine.ReconnectAll();
        healthy.Send(Msg.Open(now.ToUnixTimeSeconds()));
        Assert.True(await Wait.Until(() => engine.OverallStatus?.State == StreamState.Connected));
        for (var i = 0; i < 7; i++)
        {
            now = now.AddSeconds(2);
            engine.ReconnectAll();
        }
        Assert.Equal(14, handler.Requests.Count);
    }

    [Fact]
    public async Task LegacyPanelDeleteAndUndoReachEngineHistory()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var body = server.NextStream();
        var panel = new RecentList(200);
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        engine.MessageReceived += message => panel.Add(message);
        engine.Start();
        body.Send(Msg.Open(CoreCases.T));
        body.Send(Msg.Line("legacy", CoreCases.T + 1));
        Assert.True(await Wait.Until(() => panel.Find("legacy") is not null));
        var item = panel.Find("legacy")!;
        var position = panel.Remove(item);
        Assert.Null(engine.History.Find(topic.Id, "legacy"));
        panel.Restore(item, position);
        Assert.NotNull(engine.History.Find(topic.Id, "legacy"));
        panel.Remove(item);
        engine.Stop();
        Assert.Empty(store.LoadRecent(config));
        Assert.Single(store.ReadHistory(config)!.Value.Deleted);
    }

}
