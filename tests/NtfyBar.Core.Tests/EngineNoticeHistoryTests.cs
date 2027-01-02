using System.Collections.Concurrent;
using System.Text.Json;
using NtfyBar.Core;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.Core.Tests;

public class EngineNoticeHistoryTests
{
    private static readonly DateTimeOffset Now = CoreCases.Now;

    [Fact]
    public async Task MarkReadUndoRemovesOnlyItsOwnNewestStepAndClearInvalidatesOldBatches()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = NewEngine(store);
        engine.Start();
        var first = CoreCases.Item(topic, "first");
        var second = CoreCases.Item(topic, "second");
        var outside = CoreCases.Item(other, "outside");
        foreach (var row in new[] { first, second, outside }) engine.History.Insert(row);

        var done = engine.MarkRead(new HistoryFilter(topic.Id));
        Assert.Equal(2, done.Count);
        Assert.All(done, row => Assert.Equal(new NoticeStep(Now, Acted, NoticeWho.You, "read"), Assert.Single(row.Steps)));
        Assert.Empty(outside.Steps);
        engine.MarkUnread(second);
        engine.MarkRead(second);
        var laterRead = new NoticeStep(Now, Acted, NoticeWho.You, "read");
        engine.Record(laterRead, second);
        engine.MarkUnread(done);
        Assert.False(first.Read);
        Assert.Empty(first.Steps);
        Assert.False(second.Read);
        Assert.Equal(2, second.Steps.Count);
        Assert.Same(laterRead, second.Steps[^1]);
        engine.MarkRead(outside);
        Assert.Empty(outside.Steps);
        engine.MarkUnread(outside);

        var markAll = engine.MarkRead(new HistoryFilter());
        Assert.Equal(3, markAll.Count);
        Assert.True(await engine.ClearHistoryAsync());
        // Even if the same key and receive time reappear, Undo belongs to the original objects.
        engine.History.Load([new RecentItem(first.Message) { Read = true }, CoreCases.Item(topic, "new")]);
        engine.MarkUnread(markAll);
        Assert.True(engine.History.Find(topic.Id, first.Id)!.Read);
        Assert.False(engine.History.Find(topic.Id, "new")!.Read);
        Assert.All(engine.History.Items, row => Assert.Empty(row.Steps));
    }

    [Fact]
    public async Task ClearRaisesTheEventBeforeDeletingBothKindsAndHandlesTopicRemoval()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = NewEngine(store);
        engine.Start();
        var first = CoreCases.Item(topic, "first");
        var second = CoreCases.Item(other, "second");
        engine.History.Insert(first);
        engine.History.Insert(second);
        var clears = new List<(Guid? Topic, int Before)>();
        engine.HistoryCleared += id => clears.Add((id, engine.History.Count(id)));
        engine.OwnNotices.Begin(Entry("first", Now, topic.Id));
        engine.OwnNotices.Begin(Entry("second", Now, other.Id));
        engine.OwnNotices.Begin(Entry("unscoped", Now));

        Assert.True(await engine.ClearHistoryAsync(topic.Id));
        Assert.Same(second, Assert.Single(engine.History.Items));
        Assert.Equal(["second", "unscoped"], (await engine.OwnNotices.Load()).Entries.Select(e => e.Title).Order());
        engine.UpdateConfig(next => next.Topics.RemoveAll(t => t.Id == other.Id));
        Assert.Empty(engine.History.Items);
        Assert.True(await Wait.Until(() => engine.OwnNotices.LoadNow().Entries.All(e => e.Title != "second")));
        engine.History.Insert(CoreCases.Item(topic, "new"));
        Assert.True(await engine.ClearHistoryAsync());
        Assert.Empty(engine.History.Items);
        Assert.Empty((await engine.OwnNotices.Load()).Entries);
        Assert.Equal(new (Guid?, int)[] { (topic.Id, 1), (other.Id, 1), (null, 1) }, clears);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearSparesWhatIsShownAfterItWasConfirmed(bool all)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = NewEngine(store);
        engine.Start();
        NoticeEntry Notice() => new() { Kind = "server", Title = "Example", Refs = new Dictionary<string, string> { ["topic"] = topic.Id.ToString("D") } };
        var (before, after) = (Notice(), Notice());
        engine.OwnNotices.PresentNow(before);
        using var gate = new ManualResetEventSlim();
        var earlier = engine.EditOwnNoticesAsync(_ => gate.Wait(TimeSpan.FromSeconds(20)));
        var clear = engine.ClearHistoryAsync(all ? null : topic.Id);
        engine.OwnNotices.Present(after, at: DateTimeOffset.UtcNow.AddSeconds(1));
        gate.Set();
        Assert.True(await earlier);
        Assert.True(await clear);
        Assert.Equal(after.Id, Assert.Single(engine.OwnNotices.LoadNow().Entries).Id);
    }

    [Fact]
    public async Task OwnNoticeClearFailureIsReportedAndMessageClearStillSaves()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var path = dir.File("notices.jsonl");
        File.WriteAllText(path, """{"notices":987654}""" + "\n");
        using var engine = NewEngine(store);
        engine.Start();
        engine.History.Insert(CoreCases.Item(topic));
        Assert.False(await engine.ClearHistoryAsync());
        Assert.Empty(store.LoadRecent(config));
        Assert.Equal("""{"notices":987654}""" + "\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task StartInterruptsMessagesBeforeResumingAndOnlyOldOpenOwnNotices()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        topic.Retention = new(Days: 2);
        other.Retention = new(Days: 9);
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var item = CoreCases.Item(topic);
        var list = new RecentList();
        list.Insert(item);
        list.AddStep(item.Key, new(Now.AddMinutes(-1), Shown, NoticeWho.App, "popup"));
        store.SaveHistory(list.Snapshot().Data with
        {
            PendingDispatches = [new(StoredRecent.From(item), false, true)],
        });

        using var engine = NewEngine(store);
        var entries = new[]
        {
            Entry("old", Now.AddDays(-10)),
            Entry("retained", Now.AddDays(-8), shownAs: "banner"),
            Entry("popup", Now.AddMinutes(-5)),
            Entry("banner", Now.AddMinutes(-5), shownAs: "banner"),
            Entry("dated", Now.AddMinutes(-5)) with
            {
                Steps = [new(Now.AddMinutes(-5), Snoozed, NoticeWho.You, Until: Now.AddMinutes(5))],
            },
            Entry("undated", Now.AddMinutes(-5)) with { Steps = [new(Now.AddMinutes(-5), Snoozed, NoticeWho.You)] },
            Entry("closed", Now.AddMinutes(-5)) with { Steps = [new(Now.AddMinutes(-5), Closed, NoticeWho.You)] },
            Entry("fresh", Now),
        };
        foreach (var entry in entries) engine.OwnNotices.Begin(entry);
        var delivered = new TaskCompletionSource<NoticeStep[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnEffects += _ => delivered.TrySetResult(engine.History.Find(topic.Id, item.Id)!.Steps.ToArray());
        engine.Start();
        var onDispatch = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Interrupted, onDispatch[^1].What);
        Assert.True(await Wait.Until(() => engine.OwnNotices.LoadNow().Entries.Any(e => e.Title == "popup" && e.Steps[^1].What == Interrupted)));
        var loaded = (await engine.OwnNotices.Load()).Entries.ToDictionary(e => e.Title);
        Assert.DoesNotContain("old", loaded.Keys);
        Assert.Contains("retained", loaded.Keys);
        Assert.Equal(["popup", "undated"], loaded.Values.Where(e => e.Steps[^1].What == Interrupted).Select(e => e.Title).Order());
        engine.UpdateConfig(next => next.Topic(other.Id)!.Retention = new(Days: 3));
        Assert.True(await Wait.Until(() => engine.OwnNotices.LoadNow().Entries.All(e => e.Title != "retained")));

        // Both queues are drained on the existing quit deadline, including immediately preceding records.
        engine.Record(new(Now, Acted, NoticeWho.You, "opened"), item);
        engine.OwnNotices.Begin(Entry("at-quit", Now));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await engine.DisposeAsync(limit.Token);
        Assert.Equal("opened", Assert.Single(store.LoadRecent(config)).Steps[^1].Code);
        Assert.Contains(new NoticeHistory(dir.File("notices.jsonl")).LoadNow().Entries, e => e.Title == "at-quit");
    }

    [Fact]
    public async Task OwnNoticeRetentionRunsDailyAndDefaultsToThirtyDays()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(new AppConfig());
        var seconds = Now.ToUnixTimeSeconds();
        using var engine = new Engine(store, handler: new FakeNtfy().Handler,
            clock: () => DateTimeOffset.FromUnixTimeSeconds(Interlocked.Read(ref seconds)), reloadInterval: TimeSpan.FromMilliseconds(25));
        engine.OwnNotices.Begin(Entry("expires", Now.AddDays(-29.5), shownAs: "banner"));
        engine.OwnNotices.Begin(Entry("expired", Now.AddDays(-30.5)));
        engine.Start();
        Assert.True(await Wait.Until(() => engine.OwnNotices.LoadNow().Entries.Count == 1));
        Assert.Equal("expires", Assert.Single((await engine.OwnNotices.Load()).Entries).Title);
        Interlocked.Add(ref seconds, 86_400);
        Assert.True(await Wait.Until(() => engine.OwnNotices.LoadNow().Entries.Count == 0));
    }

    [Fact]
    public async Task DispatchAndCommandHistoryContainsCodesWithoutPrivateFields()
    {
        const string marker = "private-history-example-marker";
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        config.Servers[0].Url = $"https://ntfy.example/{marker}";
        topic.Alerts["3"] = new(AlertShow.Nothing);
        topic.CopyToClipboard = true;
        topic.Command = new(marker, NotifyOnFailure: false);
        var server = new PushStream();
        var posts = 0;
        var http = new FakeHandler(request => request.Method == HttpMethod.Get ? FakeHandler.Stream(server) :
            Interlocked.Increment(ref posts) == 1 ? FakeHandler.Status(403) : FakeHandler.Json("""{"id":"example-published"}"""));
        var log = new CapturingLog();
        var store = new ConfigStore(dir.Path, new XorProtector(), log);
        store.SaveConfig(config);
        store.SaveRules(new RulesFile
        {
            Rules = [new Rule
            {
                TopicIds = [topic.Id], Conditions = [CoreCases.Step("titleContains", ("needle", marker))],
                Actions = [CoreCases.Step("openClick"), CoreCases.Step("publish", ("topicId", other.Id), ("message", "example forward"))],
            }],
        });
        var runner = new TestRunner(new(-1, true, marker, marker));
        using var engine = new Engine(store, log, http, clock: () => Now, commandRunner: runner);
        var publishing = new ConcurrentQueue<Task<PublishResult>>();
        var failureNotices = 0;
        engine.OnEffects += effects =>
        {
            foreach (var effect in effects)
            {
                if (effect is Effect.Publish publish) publishing.Enqueue(engine.PublishDeliveryAsync(publish, CancellationToken.None));
                if (effect is Effect.RunCommand command)
                    engine.RunDeliveryCommand(command, _ => Interlocked.Increment(ref failureNotices), _ => { });
            }
        };
        engine.Start();
        engine.OwnNotices.Begin(Entry("A safe summary", Now, topic.Id));

        for (var i = 0; i < 2; i++)
        {
            var id = $"{marker}-{i}";
            var payload = new NtfyMessage
            {
                Id = id, Time = Now.ToUnixTimeSeconds(), Event = "message", Topic = topic.Topic, Title = marker, Message = marker,
                Click = $"https://example.test/{marker}", Actions = [new("http", marker, $"https://example.test/{marker}", marker)],
                Attachment = new(marker, $"https://example.test/{marker}", "application/octet-stream", 50, null),
            };
            server.Send(JsonSerializer.Serialize(payload, Json.Compact));
            Assert.True(await Wait.Until(() => publishing.Count > i));
            Assert.Equal(i == 1, (await publishing.ToArray()[i]).Ok);
            Assert.True(await Wait.Until(() => engine.History.Find(topic.Id, id)?.Steps.Any(s => s.What == RunFailed) == true));
            var steps = engine.History.Find(topic.Id, id)!.Steps;
            Assert.Equal("off", Assert.Single(steps, s => s.What == NotShown).Code);
            Assert.DoesNotContain(steps, step => step.Code is "copied" or "opened");
            Assert.Contains(new NoticeStep(Now, RunStarted, NoticeWho.Rule, "command"), steps);
            Assert.Contains(new NoticeStep(Now, RunFailed, NoticeWho.Rule, "timeout"), steps);
            Assert.Equal(i == 1, steps.Any(s => s.Code == "forwarded"));
            Assert.DoesNotContain(marker, JsonSerializer.Serialize(steps));
        }
        Assert.Equal(0, failureNotices);
        await engine.FlushHistoryAsync(CancellationToken.None);
        _ = await engine.OwnNotices.Load();
        Assert.DoesNotContain(marker, File.ReadAllText(dir.File("notices.jsonl")));
        Assert.DoesNotContain(marker, string.Join("\n", log.Lines));
        Assert.All(store.LoadRecent(config), row => Assert.DoesNotContain(marker, JsonSerializer.Serialize(row.Steps)));
    }

    [Fact]
    public async Task ACopySupersededDuringAFileFetchLeavesNoCopiedStep()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        topic.Alerts["3"] = other.Alerts["3"] = new(AlertShow.Nothing);
        topic.CopyToClipboard = other.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var stream = new PushStream();
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)) return FakeHandler.Stream(stream);
            fetching.TrySetResult();
            await release.Task.WaitAsync(token);
            return FakeHandler.Status(200, "the old full text");
        });
        using var engine = new Engine(store, handler: handler, clock: () => Now);
        var copies = new ConcurrentQueue<string>();
        engine.OnEffects += effects =>
        {
            foreach (var effect in effects.OfType<Effect.Copy>()) copies.Enqueue(effect.Text);
        };
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("old-example", CoreCases.T + 1, topic.Topic, "old preview",
            extra: ""","attachment":{"name":"clip.txt","type":"text/plain","url":"https://ntfy.example/file/example","size":17}"""));
        await fetching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Send(Msg.Line("new-example", CoreCases.T + 2, other.Topic, "new example"));
        Assert.True(await Wait.Until(() => copies.Count != 0));
        release.TrySetResult();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await engine.WaitForDispatchAsync(limit.Token);
        Assert.Equal("new example", Assert.Single(copies));
        var old = engine.History.Find(topic.Id, "old-example")!;
        Assert.Equal((NotShown, "off"), (Assert.Single(old.Steps).What, old.Steps[0].Code));
        Assert.DoesNotContain(engine.History.Find(other.Id, "new-example")!.Steps, step => step.Code == "copied");
    }

    [Fact]
    public async Task ResumedCommandsRecordOnlyWhenTheRunnerIsCalled()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("echo test", NotifyOnFailure: false);
        var item = CoreCases.Item(topic);
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var message = StoredRecent.From(item);
        store.SaveHistory(new([message], [],
            [new(Guid.NewGuid(), topic.Command, message, "Example command", null, Waiting: true)]));
        var runner = new TestRunner(new(-1, false, "example output", "example error"));
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => Now, commandRunner: runner);
        var done = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failureNotices = 0;
        engine.OnEffects += effects =>
        {
            foreach (var command in effects.OfType<Effect.RunCommand>())
                engine.RunDeliveryCommand(command, _ => Interlocked.Increment(ref failureNotices), result => done.TrySetResult(result));
        };
        engine.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var steps = Assert.Single(engine.History.Items).Steps;
        Assert.Equal(new (string, string?)[] { (RunStarted, "command"), (RunFailed, "command") }, steps.Select(s => (s.What, s.Code)));
        Assert.Equal(0, failureNotices);
    }

    [Fact]
    public async Task AStepAloneNotifiesAndSchedulesTheDelayedSave()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = NewEngine(store);
        engine.Start();
        var item = CoreCases.Item(topic);
        engine.History.Insert(item);
        await engine.FlushHistoryAsync(CancellationToken.None);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rowChanges = 0;
        engine.History.Changed += () => Interlocked.Increment(ref rowChanges);
        engine.History.StepsChanged += () => changed.TrySetResult();
        engine.Record(new(Now, Shown, NoticeWho.App, "popup"), item);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await Wait.Until(() => store.LoadRecent(config).SingleOrDefault()?.Steps.Count == 1));
        Assert.Equal(0, Volatile.Read(ref rowChanges));
    }

    [Fact]
    public async Task TwoThreadsCanRecordWithoutWaitingForAnInFlightSave()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        using var protector = new PausedProtector();
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        using var engine = NewEngine(store);
        engine.Start();
        var item = CoreCases.Item(topic);
        engine.History.Insert(item);
        protector.Pause = true;
        var save = engine.FlushHistoryAsync(CancellationToken.None);
        try
        {
            await protector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var first = Task.Run(() => Add("left"));
            var second = Task.Run(() => Add("right"));
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(40, item.Steps.Count);
            Assert.False(save.IsCompleted);
        }
        finally { protector.Resume.Set(); }
        await save;
        await engine.FlushHistoryAsync(CancellationToken.None);
        var saved = Assert.Single(store.LoadRecent(config)).Steps;
        Assert.Equal(40, saved.Select(s => s.Code).Distinct().Count());
        Assert.Equal(item.Steps.Select(s => s.Code), saved.Select(s => s.Code));

        void Add(string side)
        {
            for (var i = 0; i < 20; i++) engine.Record(new(Now, Acted, NoticeWho.App, $"{side}-{i}"), item);
        }
    }

    private static Engine NewEngine(ConfigStore store) => new(store, handler: new FakeNtfy().Handler, clock: () => Now);

    private static NoticeEntry Entry(string title, DateTimeOffset at, Guid? topic = null, string shownAs = "popup") => new()
    {
        Kind = "flood", Title = title,
        Refs = topic is { } id ? new Dictionary<string, string> { ["topic"] = id.ToString("D").ToUpperInvariant() } : new Dictionary<string, string>(),
        Steps = [new(at, Shown, NoticeWho.App, shownAs)],
    };

    private sealed class TestRunner(CommandResult result) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSettings settings, RecentItem message, TopicConfig topic, CancellationToken ct = default) =>
            Task.FromResult(result);
    }

    private sealed class PausedProtector : ISecretProtector, IDisposable
    {
        internal volatile bool Pause;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Resume = new();
        public byte[] Protect(byte[] plain)
        {
            if (Pause)
            {
                Entered.TrySetResult();
                if (!Resume.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Test did not release the writer.");
            }
            return new XorProtector().Protect(plain);
        }
        public byte[] Unprotect(byte[] cipher) => new XorProtector().Unprotect(cipher);
        public void Dispose() => Resume.Dispose();
    }
}
