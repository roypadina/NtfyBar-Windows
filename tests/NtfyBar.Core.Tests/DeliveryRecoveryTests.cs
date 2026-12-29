using System.Collections.Concurrent;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class DeliveryRecoveryTests
{
    private const string LongText = ""","attachment":{"name":"clip.txt","type":"text/plain","url":"https://ntfy.example/file/example","size":10}""";
    private const string SendStep = "example.delivery.send";
    private const string HoldStep = "example.delivery.hold";
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ACommandStartsAfterItsClaimCommitsWhileALaterSaveIsBlocked()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("invented command");
        var claim = Signal();
        var later = Signal();
        using var releaseClaim = new ManualResetEventSlim();
        using var releaseLater = new ManualResetEventSlim();
        var protector = new TestProtector
        {
            ProtectHistory = bytes =>
            {
                if (Pending(bytes, "items").Length == 0 || Pending(bytes, "pendingCommands").Length != 0) return;
                var release = claim.TrySetResult() ? releaseClaim : releaseLater;
                if (release == releaseLater) later.TrySetResult();
                if (!release.Wait(TestLimit * 2)) throw new IOException("Write was not released.");
            },
        };
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        var runner = new RecordingRunner();
        using var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner,
            saveDebounce: TimeSpan.FromMinutes(1));
        AttachRunner(engine);
        Assert.True(engine.Start());
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("claimed", CoreCases.T + 1));
        try
        {
            await claim.Task.WaitAsync(TestLimit);
            Assert.Single(store.ReadHistory(config)!.Value.PendingCommands);
            engine.History.SetRead(engine.History.Items, true);
            var writingLater = engine.FlushHistoryAsync(default);
            releaseClaim.Set();
            await later.Task.WaitAsync(TestLimit);
            await runner.First.Task.WaitAsync(TestLimit);
            Assert.False(writingLater.IsCompleted);
            Assert.Empty(store.ReadHistory(config)!.Value.PendingCommands);
            releaseLater.Set();
            await writingLater.WaitAsync(TestLimit);
        }
        finally
        {
            releaseClaim.Set();
            releaseLater.Set();
        }
    }

    [Fact]
    public async Task CanceledShutdownWaitStillLetsTheFinalSavePreventACopyOnRestart()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveState(new Dictionary<Guid, StreamCursor> { [topic.ServerId] = new() { Time = CoreCases.T - 1 } });
        var copies = new ConcurrentQueue<string>();
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        using (var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, saveDebounce: TimeSpan.FromMinutes(1)))
        {
            WatchCopies(engine);
            Assert.True(engine.Start());
            live.Send(Msg.Open(CoreCases.T));
            live.Send(Msg.Line("copied", CoreCases.T, message: "once"));
            Assert.True(await Wait.Until(() => copies.Count == 1));
            Assert.Empty(store.LoadRecent(config));
            try { await engine.PrepareToStopAsync(new CancellationToken(true)); }
            catch (OperationCanceledException) { }
            using var final = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await engine.DisposeAsync(final.Token);
            Assert.Equal("copied", Assert.Single(store.LoadRecent(config)).Id);
            Assert.True(store.LoadState()[topic.ServerId].HasSeen(Msg.Make("copied", CoreCases.T)));
        }

        fake = new FakeNtfy();
        live = fake.NextStream();
        using var restarted = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now);
        WatchCopies(restarted);
        Assert.True(restarted.Start());
        live.Send(Msg.Open(CoreCases.T + 1));
        live.Send(Msg.Line("copied", CoreCases.T, message: "once"));
        live.Send(Msg.Line("next", CoreCases.T + 2, message: "new"));
        Assert.True(await Wait.Until(() => copies.Contains("new")));
        Assert.Equal(["once", "new"], copies);

        void WatchCopies(Engine engine) => engine.OnEffects += batch =>
        {
            foreach (var copy in batch.OfType<Effect.Copy>())
            {
                engine.RememberClipboardOrder(copy.ArrivalOrder);
                copies.Enqueue(copy.Text);
            }
        };
    }

    [Fact]
    public async Task SessionEndingCanFinishTheSaveAfterTheNormalQuitDeadlineExpired()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var entered = Signal();
        using var release = new ManualResetEventSlim();
        var store = new ConfigStore(dir.Path, new TestProtector
        {
            ProtectHistory = _ =>
            {
                if (entered.TrySetResult() && !release.Wait(TestLimit)) throw new IOException("Write was not released.");
            },
        });
        store.SaveConfig(config);
        var liveServer = new FakeNtfy();
        var live = liveServer.NextStream();
        var copied = Signal();
        using var engine = new Engine(store, handler: liveServer.Handler, clock: () => CoreCases.Now,
            saveDebounce: TimeSpan.FromMinutes(1));
        engine.OnEffects += effects => { if (effects.OfType<Effect.Copy>().Any()) copied.TrySetResult(); };
        Assert.True(engine.Start());
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("copied", CoreCases.T + 1));
        await copied.Task.WaitAsync(TestLimit);

        using var normal = new CancellationTokenSource();
        var quit = engine.DisposeAsync(normal.Token);
        try
        {
            await entered.Task.WaitAsync(TestLimit);
            normal.Cancel();
            await quit.WaitAsync(TestLimit);
            release.Set();
            using var session = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await engine.DisposeAsync(session.Token, sessionEnding: true);
            Assert.Equal("copied", Assert.Single(store.LoadRecent(config)).Id);
            Assert.True(store.LoadState()[topic.ServerId].HasSeen(Msg.Make("copied", CoreCases.T + 1)));
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginPublishRequiresADurableMarkerAndRestartSkipsTheHooks(bool refuseWrite)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var protector = new TestProtector
        {
            ProtectHistory = bytes =>
            {
                if (refuseWrite && Pending(bytes, "pendingDispatches").Any(row => row.GetProperty("pluginMayHaveSent").GetBoolean()))
                    throw new IOException("refuse the send marker");
            },
        };
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        store.SaveRules(new()
        {
            Rules = [new Rule { Conditions = [CoreCases.Step("priority")], Actions = [new(SendStep), new(HoldStep)] }],
        });
        var stream = new PushStream();
        var reachedFollowingStep = new TaskCompletionSource<PublishStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var markedWhenPostStarted = Signal();
        var effects = new ConcurrentQueue<Effect>();
        var sends = 0;
        var handler = new FakeHandler(request =>
        {
            if (request.Method != HttpMethod.Post) return FakeHandler.Stream(stream);
            Interlocked.Increment(ref sends);
            var saved = store.ReadHistory(config);
            using var json = JsonDocument.Parse(File.ReadAllBytes(store.RecentPath));
            if (saved?.PendingDispatches.Count == 1
                && json.RootElement.GetProperty("pendingDispatches")[0].GetProperty("pluginMayHaveSent").GetBoolean())
                markedWhenPostStarted.TrySetResult();
            return FakeHandler.Json("""{"id":"response"}""");
        });
        using (var first = new Engine(store, handler: handler, clock: () => CoreCases.Now))
        {
            var status = PublishStatus.InvalidTarget;
            Register(first, SendStep, async (_, _, token) =>
            {
                Task<PublishResult>? send = null;
                await first.OnPluginContext(() =>
                {
                    send = first.PublishPluginAsync(new(topic.Id, "example reply"), "example", token, () => !token.IsCancellationRequested);
                    return PluginBridgeResult.Allow(true);
                }, token);
                status = (await send!).Status;
                return new ActionOutput();
            });
            Register(first, HoldStep, async (_, _, token) =>
            {
                reachedFollowingStep.TrySetResult(status);
                if (!refuseWrite) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new ActionOutput();
            });
            first.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
            Assert.True(first.Start());
            stream.Send(Msg.Open(CoreCases.T));
            stream.Send(Msg.Line("trigger", CoreCases.T + 1, message: "ordinary copy"));
            var result = await reachedFollowingStep.Task.WaitAsync(TestLimit);
            if (refuseWrite)
            {
                Assert.Equal(PublishStatus.Canceled, result);
                await first.WaitForDispatchAsync(default).WaitAsync(TestLimit);
                Assert.Equal(0, Volatile.Read(ref sends));
                Assert.Equal("ordinary copy", Assert.Single(effects.OfType<Effect.Copy>()).Text);
                return;
            }
            await markedWhenPostStarted.Task.WaitAsync(TestLimit);
            Assert.Equal(1, Volatile.Read(ref sends));
            Assert.Empty(effects);
            first.Stop();
        }

        var callsAfterRestart = 0;
        using var restarted = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        foreach (var step in new[] { SendStep, HoldStep }) Register(restarted, step, (_, _, _) =>
        {
            Interlocked.Increment(ref callsAfterRestart);
            return ValueTask.FromResult(new ActionOutput());
        });
        restarted.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        Assert.True(restarted.Start());
        await restarted.WaitForDispatchAsync(default).WaitAsync(TestLimit);
        Assert.Equal(0, Volatile.Read(ref callsAfterRestart));
        Assert.Equal("ordinary copy", Assert.Single(effects.OfType<Effect.Copy>()).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnhandedCommandSurvivesQuitEvenWhenTheClaimWriteStalls(bool deadlineExpires)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("invented command");
        var claimStarted = Signal();
        using var releaseClaim = new ManualResetEventSlim();
        var blocked = 0;
        var protector = new TestProtector
        {
            ProtectHistory = bytes =>
            {
                if (!Pending(bytes, "items").Any(row => row.GetProperty("message").GetProperty("id").GetString() == "claim")
                    || Pending(bytes, "pendingCommands").Any() || Interlocked.Exchange(ref blocked, 1) != 0)
                    return;
                claimStarted.TrySetResult();
                if (!releaseClaim.Wait(TestLimit)) throw new IOException("claim write was not released");
            },
        };
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        var runner = new RecordingRunner();
        using var first = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner);
        AttachRunner(first);
        Assert.True(first.Start());
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("claim", CoreCases.T + 1));
        try
        {
            await claimStarted.Task.WaitAsync(TestLimit);
            Assert.Equal("claim", Assert.Single(store.ReadHistory(config)!.Value.PendingCommands).Message.Message.Id);
            var inFlight = first.FlushHistoryAsync(default);
            using var deadline = new CancellationTokenSource(deadlineExpires ? TimeSpan.FromMilliseconds(250) : TestLimit);
            var quit = first.DisposeAsync(deadline.Token);
            if (deadlineExpires)
            {
                await quit.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(inFlight.IsCompleted);
                Assert.Equal("claim", Assert.Single(store.ReadHistory(config)!.Value.PendingCommands).Message.Message.Id);
                releaseClaim.Set();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight.WaitAsync(TestLimit));
            }
            else
            {
                Assert.True(await Wait.Until(() => first.StreamStates.Count == 0));
                releaseClaim.Set();
                await quit.WaitAsync(TestLimit);
                await inFlight.WaitAsync(TestLimit);
            }
            Assert.Empty(runner.Starts);
            Assert.Equal("claim", Assert.Single(store.ReadHistory(config)!.Value.PendingCommands).Message.Message.Id);
        }
        finally { releaseClaim.Set(); }

        var nextRunner = new RecordingRunner();
        using var next = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now, commandRunner: nextRunner);
        AttachRunner(next);
        Assert.True(next.Start());
        await next.Commands.WaitForIdleAsync(default).WaitAsync(TestLimit);
        Assert.Equal("claim", Assert.Single(nextRunner.Starts));
        next.Stop();
        Assert.Empty(store.ReadHistory(config)!.Value.PendingCommands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQueuedCommandIsRecheckedAfterThePreviousRunnerFinishes(bool rule)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        const string script = "invented command";
        if (!rule) topic.Command = new(script);
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        if (rule) store.SaveRules(new()
        {
            Rules = [new Rule { Conditions = [CoreCases.Step("priority")], Actions = [CoreCases.Step("runCommand", ("command", script))] }],
        });
        var runner = new RecordingRunner(holdFirst: true);
        var fake = new FakeNtfy();
        var stream = fake.NextStream();
        using var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner);
        AttachRunner(engine);
        Assert.True(engine.Start());
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("running", CoreCases.T + 1));
        await runner.First.Task.WaitAsync(TestLimit);
        stream.Send(Msg.Line("queued", CoreCases.T + 2));
        Assert.True(await Wait.Until(() => engine.Commands.Pending(topic.Id) == 1));
        if (rule) engine.EditRules(rules => rules.Rules[0].Actions[0] = CoreCases.Step("runCommand", ("command", "new example command")));
        else engine.UpdateConfig(c => c.Topics[0].Command = null);
        runner.Release.TrySetResult();
        await engine.Commands.WaitForIdleAsync(default).WaitAsync(TestLimit);
        Assert.Equal("running", Assert.Single(runner.Starts));
        engine.FlushHistory();
        Assert.Empty(store.ReadHistory(engine.Config)!.Value.PendingCommands);
    }

    [Fact]
    public async Task RenamingARuleKeepsItsQueuedCommandAuthorized()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRules(new()
        {
            Rules = [new Rule("First name")
            {
                Conditions = [CoreCases.Step("priority")],
                Actions = [CoreCases.Step("runCommand", ("command", "invented command"))],
            }],
        });
        var runner = new RecordingRunner(holdFirst: true);
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        using var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner);
        AttachRunner(engine);
        Assert.True(engine.Start());
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("first", CoreCases.T + 1));
        await runner.First.Task.WaitAsync(TestLimit);
        live.Send(Msg.Line("second", CoreCases.T + 2));
        Assert.True(await Wait.Until(() => engine.Commands.Pending(topic.Id) == 1));
        engine.EditRules(file => file.Rules[0].Name = "Renamed");
        runner.Release.TrySetResult();
        await engine.Commands.WaitForIdleAsync(default).WaitAsync(TestLimit);
        Assert.Equal(["first", "second"], runner.Starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningOffMissedProcessingDropsAWaitingCommand(bool afterClaimStarts)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("invented command");
        topic.ProcessMissed = true;
        var claim = Signal();
        using var releaseClaim = new ManualResetEventSlim();
        var protector = new TestProtector
        {
            ProtectHistory = bytes =>
            {
                if (!afterClaimStarts || Pending(bytes, "pendingCommands").Length != 0 ||
                    !Pending(bytes, "items").Any(row => row.GetProperty("message").GetProperty("id").GetString() == "old")) return;
                if (claim.TrySetResult() && !releaseClaim.Wait(TestLimit)) throw new IOException("Claim was not released.");
            },
        };
        var store = new ConfigStore(dir.Path, protector);
        store.SaveConfig(config);
        var runner = new RecordingRunner(holdFirst: true);
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        using var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner);
        AttachRunner(engine);
        Assert.True(engine.Start());
        live.Send(Msg.Open(CoreCases.T));
        live.Send(Msg.Line("first", CoreCases.T - 501));
        await runner.First.Task.WaitAsync(TestLimit);
        live.Send(Msg.Line("old", CoreCases.T - 500));
        Assert.True(await Wait.Until(() => engine.Commands.Pending(topic.Id) == 1));
        try
        {
            if (afterClaimStarts)
            {
                runner.Release.TrySetResult();
                await claim.Task.WaitAsync(TestLimit);
            }
            engine.UpdateConfig(c => c.Topics[0].ProcessMissed = false);
            runner.Release.TrySetResult();
            releaseClaim.Set();
            await engine.Commands.WaitForIdleAsync(default).WaitAsync(TestLimit);
            Assert.Equal("first", Assert.Single(runner.Starts));
            Assert.Equal(Handling.Missed, engine.History.Find(topic.Id, "old")!.Message.Handling);
        }
        finally { releaseClaim.Set(); }
    }

    [Fact]
    public async Task ARecoveredCommandGetsTheOriginalWireJsonWithoutExpandingTheHistoryRow()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("invented command");
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var runner = new RecordingRunner(holdFirst: true);
        var fake = new FakeNtfy();
        var live = fake.NextStream();
        var line = Msg.Line("waiting", CoreCases.T + 2, extra: ""","extraField":42""");
        using (var engine = new Engine(store, handler: fake.Handler, clock: () => CoreCases.Now, commandRunner: runner))
        {
            AttachRunner(engine);
            Assert.True(engine.Start());
            live.Send(Msg.Open(CoreCases.T));
            live.Send(Msg.Line("first", CoreCases.T + 1));
            await runner.First.Task.WaitAsync(TestLimit);
            live.Send(line);
            Assert.True(await Wait.Until(() => engine.Commands.Pending(topic.Id) == 1));
            engine.Stop();
        }
        Assert.Null(store.LoadRecent(config).Single(row => row.Id == "waiting").Ntfy.RawJson);
        var resumed = new ConcurrentQueue<string>();
        using var next = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now, commandRunner: new RecordingRunner());
        next.OnEffects += effects =>
        {
            foreach (var command in effects.OfType<Effect.RunCommand>())
                resumed.Enqueue(CommandRunner.EnvironmentFor(command.Message, topic)["NTFY_JSON"]);
        };
        Assert.True(next.Start());
        Assert.Equal(line, Assert.Single(resumed));
    }

    [Fact]
    public async Task HistoryListenersStayOnTheCapturedContextAndJournalWritesAreSilent()
    {
        using var context = new ThreadContext();
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.Command = new("invented command");
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var stream = new PushStream();
        var runner = new RecordingRunner(holdFirst: true);
        var fetchStarted = Signal();
        var fetchReply = Signal();
        var handler = new FakeHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)) return FakeHandler.Stream(stream);
            fetchStarted.TrySetResult();
            await fetchReply.Task.WaitAsync(token);
            return FakeHandler.Status(200, "full text");
        });
        using var engine = new Engine(store, handler: handler, clock: () => CoreCases.Now, commandRunner: runner);
        AttachRunner(engine);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => started.TrySetResult(engine.Start()), null);
        Assert.True(await started.Task.WaitAsync(TestLimit));

        var notifications = new ConcurrentQueue<(SynchronizationContext? Context, string? Body)>();
        engine.History.Changed += () => notifications.Enqueue((SynchronizationContext.Current, engine.History.Find(topic.Id, "first")?.Body));
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("first", CoreCases.T + 1, message: "preview", extra: LongText));
        await fetchStarted.Task.WaitAsync(TestLimit);
        fetchReply.TrySetResult();
        await runner.First.Task.WaitAsync(TestLimit);
        stream.Send(Msg.Line("second", CoreCases.T + 2));
        Assert.True(await Wait.Until(() => engine.Commands.Pending(topic.Id) == 1));
        runner.Release.TrySetResult();
        await engine.Commands.WaitForIdleAsync(default).WaitAsync(TestLimit);
        Assert.Equal(["first", "second"], runner.Starts);
        Assert.Equal(["preview", "full text", "full text"], notifications.Select(n => n.Body));
        Assert.All(notifications, n => Assert.Same(context, n.Context));
    }

    [Fact]
    public async Task ThrowingHistoryAndEffectSubscribersDoNotBlockLaterListenersOrTopicHeads()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var fake = new FakeNtfy();
        var stream = fake.NextStream();
        var log = new CapturingLog();
        using var engine = new Engine(store, log, fake.Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        engine.History.Changed += () => throw new InvalidOperationException("history listener");
        var notifications = 0;
        engine.History.Changed += () => Interlocked.Increment(ref notifications);
        engine.OnEffects += _ => throw new InvalidOperationException("effect listener");
        var copies = new ConcurrentQueue<string>();
        engine.OnEffects += batch => { foreach (var copy in batch.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        stream.Send(Msg.Open(CoreCases.T));
        foreach (var id in new[] { "first", "second", "third" }) stream.Send(Msg.Line(id, CoreCases.T + 1, message: id));
        Assert.True(await Wait.Until(() => copies.Contains("third")));
        await engine.WaitForDispatchAsync(default).WaitAsync(TestLimit);
        Assert.Equal(["first", "second", "third"], copies);
        Assert.Equal(3, Volatile.Read(ref notifications));
        Assert.Equal(3, log.Lines.Count(line => line.Contains("history listener failed", StringComparison.Ordinal)));
        Assert.Equal(3, log.Lines.Count(line => line.Contains("effect subscriber failed", StringComparison.Ordinal)));
    }

    private static void Register(Engine engine, string id, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>,
        CancellationToken, ValueTask<ActionOutput>> action) =>
        engine.Dispatcher.Rules.Registry.RegisterPluginAction(new(id, ProviderKind.Action, "Example", "", PackageId: "example.delivery"), action);

    private static void AttachRunner(Engine engine) => engine.OnEffects += batch =>
    {
        foreach (var command in batch.OfType<Effect.RunCommand>()) engine.RunDeliveryCommand(command, _ => { }, _ => { });
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static JsonElement[] Pending(byte[] bytes, string field)
    {
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.TryGetProperty(field, out var rows)
            ? [.. rows.EnumerateArray().Select(row => row.Clone())] : [];
    }

    private sealed class TestProtector : ISecretProtector
    {
        internal required Action<byte[]> ProtectHistory { get; init; }
        public byte[] Protect(byte[] plain) { ProtectHistory(plain); return plain; }
        public byte[] Unprotect(byte[] cipher) => cipher;
    }

    private sealed class RecordingRunner(bool holdFirst = false) : ICommandRunner
    {
        internal ConcurrentQueue<string> Starts { get; } = [];
        internal TaskCompletionSource First { get; } = Signal();
        internal TaskCompletionSource Release { get; } = Signal();

        public async Task<CommandResult> RunAsync(CommandSettings settings, RecentItem item, TopicConfig topic, CancellationToken ct)
        {
            Starts.Enqueue(item.Id);
            if (First.TrySetResult() && holdFirst) await Release.Task.WaitAsync(ct);
            return new(0, false, "", "");
        }
    }

    private sealed class ThreadContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = [];
        private readonly Thread _thread;

        internal ThreadContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _work.GetConsumingEnumerable()) callback(state);
            }) { IsBackground = true };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            // Like a dispatcher that has shut down: a late continuation is dropped, it does not end the process.
            try { _work.Add((callback, state)); }
            catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            _work.CompleteAdding();
            _thread.Join(TestLimit);
            _work.Dispose();
        }
    }
}
