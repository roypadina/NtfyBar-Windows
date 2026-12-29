using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class ReviewRegressionTests
{
    [Fact]
    public async Task OversizePowerShellScriptIsRefusedWithAnExplanation()
    {
        var (_, topic, _) = CoreCases.Setup();
        var runner = new CommandRunner("nonexistent-powershell-for-test");
        var result = await runner.RunAsync(new(new string('"', 16_400)), CoreCases.Item(topic), topic);
        Assert.False(result.Succeeded);
        Assert.Contains("too long", result.Stderr);
    }

    [Theory]
    [InlineData("[\"typo\"]")]
    [InlineData("{}")]
    [InlineData("null")]
    public void InvalidRuleScopeStaysDisabledAndSurvivesAWrite(string scope)
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(store.RulesPath, $$"""
            {"rules":[{"topicIds":{{scope}},"conditions":[{"providerId":"builtin.priority"}],"actions":[{"providerId":"builtin.copy"}]}]}
            """);
        var rules = store.LoadRules()!;
        var rule = Assert.Single(rules.Rules);
        Assert.False(rule.Enabled);
        var (config, topic, _) = CoreCases.Setup();
        Assert.Empty(new RuleEngine(rules.Rules).Evaluate(CoreCases.Item(topic), topic, config).Effects);
        store.SaveRules(rules.Clone());
        using var saved = JsonDocument.Parse(File.ReadAllText(store.RulesPath));
        Assert.Equal(scope, saved.RootElement.GetProperty("rules")[0].GetProperty("topicIds").GetRawText().ReplaceLineEndings("").Replace(" ", ""));
    }

    [Theory]
    [InlineData("{\"topics\":{}}")]
    [InlineData("{\"topics\":[null]}")]
    [InlineData("{\"servers\":[42]}")]
    public void InvalidConfigurationCollectionsAreRefused(string file)
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(store.ConfigPath, file);
        Assert.Null(store.LoadConfig());
    }

    [Fact]
    public void InvalidRuleCollectionKeepsRulesUntilFileIsDeleted()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.SaveRules(new RulesFile { Rules = [new Rule("Example")] });
        using var engine = new Engine(store);
        engine.Start();
        File.WriteAllText(store.RulesPath, """{"rules":{}}""");
        Assert.False(engine.ReloadFromDisk());
        Assert.Equal("Example", Assert.Single(engine.Rules.Rules).Name);
        File.Delete(store.RulesPath);
        Assert.True(engine.ReloadFromDisk());
        Assert.Empty(engine.Rules.Rules);
    }

    [Fact]
    public void StaleReplacementCannotOverwriteAnExternalConfigEdit()
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler);
        engine.Start();
        var draft = engine.Config.Clone();
        config.Topics[0].Label = "External";
        store.SaveConfig(config);
        draft.LaunchAtLogin = false;
        Assert.Throws<IOException>(() => engine.UpdateConfig(draft));
        Assert.Equal("External", store.LoadConfig()!.Topics[0].Label);
    }

    [Fact]
    public void RepairLoadsHistoryAndBookmarkBeforeFirstSubscription()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveRecent([CoreCases.Item(topic, id: "saved", time: CoreCases.T - 10)]);
        store.SaveState(new Dictionary<Guid, StreamCursor> { [topic.ServerId] = new() { Time = CoreCases.T - 10, Ids = ["saved"] } });
        File.WriteAllText(store.ConfigPath, "{ broken");
        var server = new FakeNtfy();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        Assert.False(engine.Start());
        store.SaveConfig(config);
        Assert.True(engine.ReloadFromDisk());
        Assert.NotNull(engine.History.Find(topic.Id, "saved"));
        Assert.Equal((CoreCases.T - 10).ToString(), Assert.Single(server.StreamRequests).Query["since"]);
    }

    [Fact]
    public async Task ReconnectDoesNotDispatchEvictedMessagesFromAnUnwrittenBookmark()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        topic.Retention = new(1, 30);
        topic.ProcessMissed = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var live = server.NextStream();
        var replay = server.NextStream();
        var copies = new ConcurrentQueue<string>();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMinutes(1));
        engine.OnEffects += effects => { foreach (var copy in effects.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        engine.Start();
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("one", CoreCases.T + 1, message: "one"));
        live.Send(Msg.Line("two", CoreCases.T + 2, message: "two"));
        Assert.True(await Wait.Until(() => copies.Count == 2));
        engine.ReconnectAll();
        replay.Send(Msg.Open(CoreCases.T + 3));
        replay.Send(Msg.Line("one", CoreCases.T + 1, message: "one"));
        replay.Send(Msg.Line("two", CoreCases.T + 2, message: "two"));
        replay.Send(Msg.Line("three", CoreCases.T + 4, message: "three"));
        Assert.True(await Wait.Until(() => copies.Contains("three")));
        Assert.Equal(["one", "two", "three"], copies);
    }

    [Fact]
    public async Task ReplayUsesServerTimeEvenWhenTheServerClockIsAhead()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var live = server.NextStream();
        var copies = new ConcurrentQueue<string>();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        engine.OnEffects += effects => { foreach (var copy in effects.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        engine.Start();
        live.Send(Msg.Open(CoreCases.T + 600));
        live.Send(Msg.Line("old", CoreCases.T + 1, message: "old"));
        live.Send(Msg.Line("new", CoreCases.T + 600, message: "new"));
        Assert.True(await Wait.Until(() => copies.Contains("new")));
        Assert.Equal("new", Assert.Single(copies));
    }

    [Fact]
    public async Task SuccessfulPublishWithoutIdStillSuppressesItsEcho()
    {
        var server = new ServerConfig { Id = Guid.Empty, Url = "https://relay.example" };
        using var client = new HttpClient(new FakeHandler(_ => FakeHandler.Status(200, "")));
        var guard = new EchoGuard();
        var publisher = new Publisher(client, guard);
        Assert.True((await publisher.PublishAsync(server, "example-topic", new(Guid.NewGuid(), "hello"))).Ok);
        var message = NtfyMessage.Parse(Msg.Line("echo", CoreCases.T, message: "hello"))!;
        Assert.True(guard.IsOwnEcho(message, null));
        Assert.False(guard.IsOwnEcho(message, null));
    }

    [Fact]
    public async Task RemovingTopicErasesItsWireNameFromBookmark()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var stream = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("one", CoreCases.T + 1));
        Assert.True(await Wait.Until(() => engine.History.Find(topic.Id, "one") is not null));
        engine.FlushHistory();
        Assert.Contains(topic.Topic, File.ReadAllText(store.StatePath));
        engine.UpdateConfig(c => c.Topics.RemoveAll(t => t.Id == topic.Id));
        engine.FlushHistory();
        Assert.DoesNotContain(topic.Topic, File.ReadAllText(store.StatePath));
    }

    private const string LongText = ""","attachment":{"name":"clip.txt","type":"text/plain","url":"https://ntfy.example/file/clip","size":10}""";

    [Fact]
    public async Task DownloadOnlyTopicRunsRulesOnTheFullText()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.DownloadAttachments = true;
        topic.CopyToClipboard = false;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRules(new RulesFile { Rules = [new Rule {
            Conditions = [CoreCases.Step("messageContains", ("needle", "full"))], Actions = [new("builtin.copy")],
        }] });
        var stream = new PushStream();
        var handler = new FakeHandler(q => q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)
            ? FakeHandler.Stream(stream) : FakeHandler.Status(200, "full text"));
        var effects = new ConcurrentQueue<Effect>();
        using var engine = new Engine(store, handler: handler, clock: () => CoreCases.Now);
        engine.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("clip", CoreCases.T + 1, message: "preview", extra: LongText));
        Assert.True(await Wait.Until(() => effects.Count > 0));
        Assert.Equal("full text", Assert.Single(effects.OfType<Effect.Copy>()).Text);
        Assert.Empty(effects.OfType<Effect.Attachment>());
    }

    [Fact]
    public async Task InterruptedLongTextIsRetriedAfterRestart()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var stream = new PushStream();
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (q, ct) =>
        {
            if (q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)) return FakeHandler.Stream(stream);
            fetching.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FakeHandler.Status(200, "full text");
        });
        using (var first = new Engine(store, handler: handler, clock: () => CoreCases.Now))
        {
            first.Start();
            stream.Send(Msg.Open(CoreCases.T));
            stream.Send(Msg.Line("clip", CoreCases.T + 1, message: "preview", extra: LongText));
            await fetching.Task.WaitAsync(TimeSpan.FromSeconds(3));
            first.Stop();
        }
        var replay = new PushStream();
        var retry = new FakeHandler(q => q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)
            ? FakeHandler.Stream(replay) : FakeHandler.Status(200, "full text"));
        var copies = new ConcurrentQueue<string>();
        using var next = new Engine(store, handler: retry, clock: () => CoreCases.Now);
        next.OnEffects += batch => { foreach (var copy in batch.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        next.Start();
        replay.Send(Msg.Open(CoreCases.T + 20));
        replay.Send(Msg.Line("clip", CoreCases.T + 1, message: "preview", extra: LongText));
        Assert.True(await Wait.Until(() => copies.Contains("full text")));
        next.Stop();
        Assert.Equal("full text", Assert.Single(copies));
        Assert.Equal("full text", Assert.Single(store.LoadRecent(config)).Text);
    }

    [Fact]
    public async Task OlderLongTextCannotReplaceNewerAutomaticCopy()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        topic.CopyToClipboard = other.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var stream = new PushStream();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (q, ct) =>
        {
            if (q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)) return FakeHandler.Stream(stream);
            await release.Task.WaitAsync(ct);
            return FakeHandler.Status(200, "older");
        });
        var effects = new ConcurrentQueue<Effect>();
        using var engine = new Engine(store, handler: handler, clock: () => CoreCases.Now);
        engine.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("clip", CoreCases.T + 1, message: "preview", extra: LongText));
        stream.Send(Msg.Line("new", CoreCases.T + 2, topic: other.Topic, message: "newer"));
        Assert.True(await Wait.Until(() => effects.OfType<Effect.Copy>().Any(e => e.Text == "newer")));
        release.SetResult();
        await engine.WaitForDispatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(effects.OfType<Effect.Notify>(), e => e.Message.Id == "clip");
        Assert.Equal("newer", Assert.Single(effects.OfType<Effect.Copy>()).Text);
    }

    [Fact]
    public void MutedAlertsCountTowardFloodAndSoundOnlyHasNoCatchUpNotice()
    {
        var (config, topic, _) = CoreCases.Setup();
        var dispatch = new MessageDispatcher();
        topic.MutedUntil = CoreCases.Now.AddMinutes(1);
        for (var i = 0; i < 5; i++) Assert.Empty(dispatch.Handle(CoreCases.Item(topic), config, CoreCases.Now));
        topic.MutedUntil = null;
        Assert.IsType<Effect.FloodNotification>(Assert.Single(dispatch.Handle(CoreCases.Item(topic), config, CoreCases.Now)));
        topic.Alerts = AlertBand.Expand(false, new PopupSettings(), "example-sound");
        dispatch.Handle(CoreCases.Item(topic, handling: Handling.Missed), config, CoreCases.Now);
        Assert.Empty(dispatch.FlushCatchUp(config, CoreCases.Now));
    }

    [Fact]
    public void TopicShortcutCannotTakeTheGlobalClipboardShortcut()
    {
        var (config, topic, _) = CoreCases.Setup();
        config.Publish.Hotkey = "Ctrl+Alt+C";
        var draft = topic.Copy();
        draft.SendClipboardHotkey = "Alt+Ctrl+C";
        Assert.Contains("Send Clipboard shortcut", SettingsTopicPlan.Hotkeys(config, draft).Problems[new(topic.Id, HotkeyAction.SendClipboard)]);
    }

    [Fact]
    public async Task HistoryEncryptionDoesNotHoldUpNewMessages()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var protector = new BlockingProtector();
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var server = new FakeNtfy();
        var stream = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMilliseconds(30));
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("one", CoreCases.T + 1));
        try
        {
            await protector.Writing.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stream.Send(Msg.Line("two", CoreCases.T + 2));
            Assert.True(await Wait.Until(() => engine.History.Find(topic.Id, "two") is not null));
            Assert.Equal(CoreCases.T, store.LoadState()[topic.ServerId].Time);
        }
        finally { protector.Release.Set(); }
        engine.Stop();
        Assert.Equal(CoreCases.T + 2, store.LoadState()[topic.ServerId].Time);
        Assert.Equal(2, store.LoadRecent(config).Count);
    }

    [Fact]
    public void ConfigMutationReappliesToTheNewestRevisionBeforeCommit()
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler);
        engine.Start();
        var calls = 0;
        engine.UpdateConfig(c =>
        {
            if (calls++ == 0)
            {
                config.Topics[0].Label = "External";
                store.SaveConfig(config);
            }
            c.PausedUntil = CoreCases.Now.AddMinutes(4);
        });
        var saved = store.LoadConfig()!;
        Assert.Equal("External", saved.Topics[0].Label);
        Assert.Equal(CoreCases.Now.AddMinutes(4), saved.PausedUntil);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void UnreadableRulesAreKeptAndExplicitEmptyRulesAreApplied()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.SaveRules(new RulesFile { Rules = [new Rule("Example")] });
        using var engine = new Engine(store);
        engine.Start();
        File.Delete(store.RulesPath);
        Directory.CreateDirectory(store.RulesPath);
        Assert.False(engine.ReloadFromDisk());
        Assert.Equal("Example", Assert.Single(engine.Rules.Rules).Name);
        Directory.Delete(store.RulesPath);
        File.WriteAllText(store.RulesPath, """{"rules":[]}""");
        Assert.True(engine.ReloadFromDisk());
        Assert.Empty(engine.Rules.Rules);
    }

    [Fact]
    public async Task QuitStopsIntakeAndDrainsAcceptedLongText()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var stream = new PushStream();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (q, ct) =>
        {
            if (q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)) return FakeHandler.Stream(stream);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return FakeHandler.Status(200, "accepted text");
        });
        var copies = new ConcurrentQueue<string>();
        using var engine = new Engine(store, handler: handler, clock: () => CoreCases.Now);
        engine.OnEffects += effects => { foreach (var copy in effects.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        engine.Start();
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("accepted", CoreCases.T + 1, message: "preview", extra: LongText));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        engine.StopReceiving();
        var drain = engine.WaitForDispatchAsync(CancellationToken.None);
        Assert.False(drain.IsCompleted);
        stream.Send(Msg.Line("late", CoreCases.T + 2, message: "late"));
        release.TrySetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(3));
        engine.Stop();
        Assert.Equal("accepted text", Assert.Single(copies));
        Assert.Equal("accepted", Assert.Single(store.LoadRecent(config)).Id);
        Assert.Equal(CoreCases.T + 1, store.LoadState()[topic.ServerId].Time);
    }

    [Fact]
    public async Task RestartResumesTheWaitingCommandAndNeverRerunsTheStartedCommand()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("made-up command");
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var firstServer = new FakeNtfy();
        var firstStream = firstServer.NextStream();
        var firstRunner = new HeldCommand();
        using (var first = new Engine(store, handler: firstServer.Handler, clock: () => CoreCases.Now, commandRunner: firstRunner))
        {
            RunCommands(first);
            first.Start();
            firstStream.Send(Msg.Open(CoreCases.T));
            firstStream.Send(Msg.Line("one", CoreCases.T + 1));
            Assert.Equal("one", await firstRunner.Running.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            firstStream.Send(Msg.Line("two", CoreCases.T + 2));
            Assert.True(await Wait.Until(() => first.Commands.Pending(topic.Id) == 1));
            first.Stop();
        }
        var nextRunner = new HeldCommand();
        using (var next = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now, commandRunner: nextRunner))
        {
            RunCommands(next);
            next.Start();
            Assert.Equal("two", await nextRunner.Running.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            nextRunner.Release.TrySetResult();
            await next.Commands.WaitForIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            next.Stop();
        }

        using var final = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        var unexpected = new ConcurrentQueue<Effect>();
        final.OnEffects += batch => { foreach (var effect in batch) unexpected.Enqueue(effect); };
        final.Start();
        Assert.Empty(unexpected);

        static void RunCommands(Engine engine) => engine.OnEffects += batch =>
        {
            foreach (var command in batch.OfType<Effect.RunCommand>())
                engine.RunDeliveryCommand(command, _ => { }, _ => { });
        };
    }

    private sealed class HeldCommand : ICommandRunner
    {
        internal TaskCompletionSource<string> Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CommandResult> RunAsync(CommandSettings settings, RecentItem item, TopicConfig topic, CancellationToken ct)
        {
            Running.TrySetResult(item.Id);
            await Release.Task.WaitAsync(ct);
            return new(0, false, "", "");
        }
    }

    private sealed class BlockingProtector : ISecretProtector
    {
        internal TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();
        public byte[] Protect(byte[] plain)
        {
            Writing.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(12))) throw new CryptographicException("test writer did not resume");
            return plain;
        }
        public byte[] Unprotect(byte[] cipher) => cipher;
    }
}
