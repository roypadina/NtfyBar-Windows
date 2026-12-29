using System.Collections.Concurrent;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class DispatchRegressionTests
{
    private const string Condition = "example.dispatch.condition";
    private const string Card = "example.dispatch.card";
    private const string LongText = ""","attachment":{"name":"clip.txt","type":"text/plain","url":"https://ntfy.example/file/clip","size":10}""";

    [Fact]
    public async Task ATextDownloadKeepsItsPlaceAcrossPluginEnableAndDisable()
    {
        var textStarted = Signal();
        var releaseText = Signal();
        using var rig = new Rig(async (_, token) =>
        {
            textStarted.TrySetResult();
            await releaseText.Task.WaitAsync(token);
            return FakeHandler.Status(200, "first text");
        });
        rig.Configure(config => config.Topic(rig.Topic.Id)!.CopyToClipboard = true);
        rig.Send("first", attachment: LongText);
        await textStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.RegisterCondition((_, _, _) => ValueTask.FromResult(true));
        rig.EnableCondition(new("builtin.playSound", CoreCases.Step("playSound", ("name", "example")).Params));
        rig.Send("second");
        await rig.WaitForReceipt("second");
        rig.Engine.Dispatcher.Rules.Registry.RemovePluginProviders();
        rig.Send("third");
        await rig.WaitForReceipt("third");
        Assert.Empty(rig.Effects);
        releaseText.TrySetResult();
        await rig.Drain();
        Assert.Equal(["first", "second", "third"], rig.Effects.OfType<Effect.Notify>().Select(n => n.Message.Id));
        Assert.Equal(["first text", "second", "third"], rig.Effects.OfType<Effect.Copy>().Select(c => c.Text));
    }

    [Fact]
    public async Task PluginBridgeCopyCannotOverwriteANewerCopyFromAnotherTopic()
    {
        using var rig = new Rig();
        rig.Configure(config => config.Topics.ForEach(t => t.CopyToClipboard = true));
        var entered = Signal();
        var release = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await rig.Engine.OnPluginContext(() =>
            {
                rig.Engine.EmitPluginEffect(new Effect.Copy("older script copy"));
                return PluginBridgeResult.Allow(true);
            }, token);
            return true;
        });
        rig.EnableCondition(new("builtin.notify"));
        rig.Send("older");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Send("newer", rig.Other);
        Assert.True(await Wait.Until(() => rig.Effects.OfType<Effect.Copy>().Any(c => c.Text == "newer")));
        release.TrySetResult();
        await rig.Drain();
        var copy = Assert.Single(rig.Effects.OfType<Effect.Copy>());
        Assert.Equal("newer", copy.Text);
        Assert.True(copy.ArrivalOrder > 0);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("rename")]
    [InlineData("move")]
    [InlineData("address")]
    [InlineData("delete")]
    [InlineData("rule removed")]
    [InlineData("rule changed")]
    public async Task ObsoletePluginWorkCannotSendQueuedInputOrUseALateResult(string edit)
    {
        using var rig = new Rig();
        var entered = Signal();
        var canceled = Signal();
        var release = Signal();
        var calls = new ConcurrentQueue<string>();
        rig.RegisterCondition(async (context, _, token) =>
        {
            calls.Enqueue(context.Message.Id);
            using var notice = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return true;
        });
        rig.EnableCondition(new("builtin.copy"));
        rig.Send("running");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Send("queued");
        await rig.WaitForReceipt("queued");

        switch (edit)
        {
            case "off": rig.Configure(config => config.Topic(rig.Topic.Id)!.Enabled = false); break;
            case "rename": rig.Configure(config => config.Topic(rig.Topic.Id)!.Topic = "renamed-example"); break;
            case "move": rig.Configure(config =>
            {
                var server = new ServerConfig { Url = "https://second.example" };
                config.Servers.Add(server);
                config.Topic(rig.Topic.Id)!.ServerId = server.Id;
            }); break;
            case "address": rig.Configure(config => config.Servers[0].Url = "https://second.example"); break;
            case "delete": rig.Engine.ClearHistory(rig.Topic.Id); break;
            case "rule removed": rig.Engine.UpdateRules(new RulesFile()); break;
            case "rule changed": rig.Engine.EditRules(file => file.Rules[0].Actions.Add(new("builtin.notify"))); break;
        }

        try
        {
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await rig.Drain();
            Assert.Equal(["running"], calls);
            Assert.Empty(rig.Effects.OfType<Effect.Copy>());
            if (!edit.StartsWith("rule", StringComparison.Ordinal)) Assert.Empty(rig.Effects);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false, 1, 201)]
    [InlineData(true, 6, 167)]
    public async Task PluginAdmissionRejectsNewWorkAtEitherLimitAndQuitDrainsAcceptedDispatches(bool globalLimit, int topics, int perTopic)
    {
        using var rig = new Rig(initial: config =>
        {
            config.Topics = Enumerable.Range(0, topics).Select(index => new TopicConfig
            {
                Topic = $"example-{index}", ServerId = config.Servers[0].Id, Retention = new(500, 30),
            }).ToList();
        });
        var entered = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        });
        rig.EnableCondition(new("builtin.ignore"), allTopics: true);
        var subscribed = rig.Engine.Config.Topics.ToArray();
        rig.StartStream();
        for (var i = 0; i < subscribed.Length; i++)
        {
            for (var j = 0; j < perTopic; j++) rig.Send($"item-{i}-{j}", subscribed[i]);
            if (i == 0) await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await rig.WaitForReceipt($"item-{topics - 1}-{perTopic - 1}", subscribed[^1]);
        var pendingLimit = globalLimit ? 1000 : 200;
        rig.Engine.FlushHistory();
        var pending = rig.Store.ReadHistory(rig.Engine.Config)!.Value.PendingDispatches;
        Assert.Equal(pendingLimit, pending.Count);
        Assert.Equal("item-0-0", pending[0].Message.Message.Id);
        var overflow = subscribed.Length * perTopic - pendingLimit;
        Assert.Equal(overflow, rig.Engine.History.Items.Count(i => i.Message.Handling == Handling.Missed));
        Assert.Empty(rig.Effects);
        rig.Engine.StopReceiving();
        rig.Engine.StopPlugins();
        await rig.Drain();
        Assert.Equal(5 * topics, rig.Effects.OfType<Effect.Notify>().Count());
        Assert.Equal(topics, rig.Effects.OfType<Effect.FloodNotification>().Count());
    }

    [Fact]
    public async Task MessagesWithoutTheirOwnHookCountWhileTheyWaitBehindACard()
    {
        using var rig = new Rig();
        rig.Configure(config =>
        {
            var topic = config.Topic(rig.Topic.Id)!;
            topic.Popup.Card = new() { ProviderId = Card };
            topic.Alerts["5"] = new(AlertShow.Popup, 10);
        });
        var entered = Signal();
        var release = Signal();
        rig.Engine.Dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "",
            PackageId: "example", IsPluginCard: true), async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            throw new ProviderException("use the fallback card");
        });
        rig.Send("card", attachment: ""","priority":5""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 200; i++) rig.Send($"ordinary-{i}");
        await rig.WaitForReceipt("ordinary-199");
        rig.Engine.FlushHistory();
        Assert.Equal(Handling.Missed, rig.Engine.History.Find(rig.Topic.Id, "ordinary-199")!.Message.Handling);
        Assert.Equal(200, rig.Store.ReadHistory(rig.Engine.Config)!.Value.PendingDispatches.Count);
        Assert.Empty(rig.Effects);
        release.TrySetResult();
        await rig.Drain();
        Assert.Equal("card", Assert.Single(rig.Effects.OfType<Effect.Popup>()).Request.Message.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistedTextDispatchOnlyFillsHistoryUnlessTheTopicProcessesMissedMessages(bool processMissed)
    {
        var entered = Signal();
        using var rig = new Rig(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return FakeHandler.Status(200);
        });
        rig.Configure(config =>
        {
            var topic = config.Topic(rig.Topic.Id)!;
            topic.CopyToClipboard = true;
            topic.ProcessMissed = processMissed;
        });
        rig.Send("waiting", attachment: LongText);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Engine.Stop();

        var effects = new ConcurrentQueue<Effect>();
        using var next = new Engine(rig.Store, handler: new FakeHandler(q => q.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)
            ? FakeHandler.Stream(new PushStream()) : FakeHandler.Status(200, "week-old full text")),
            clock: () => CoreCases.Now.AddDays(7), missedDebounce: TimeSpan.Zero);
        next.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        Assert.True(next.Start());
        await next.WaitForDispatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("week-old full text", next.History.Find(rig.Topic.Id, "waiting")!.Body);
        if (processMissed)
            Assert.Equal("week-old full text", Assert.Single(effects.OfType<Effect.Copy>()).Text);
        else
        {
            Assert.True(await Wait.Until(() => effects.OfType<Effect.SummaryNotification>().Any()));
            Assert.Equal(1, Assert.Single(effects.OfType<Effect.SummaryNotification>()).Count);
            Assert.Empty(effects.OfType<Effect.Copy>());
        }
    }

    [Fact]
    public async Task PendingPluginWorkSurvivesRestartAndPrecedesTheQueuedMessage()
    {
        using var rig = new Rig();
        var entered = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        });
        rig.EnableCondition(new("builtin.copy"));
        rig.Send("waiting");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Send("queued");
        await rig.WaitForReceipt("queued");
        rig.Engine.Stop();

        var effects = new ConcurrentQueue<Effect>();
        var dispatch = new MessageDispatcher();
        dispatch.Rules.Registry.RegisterPluginCondition(new(Condition, ProviderKind.Condition, "Test", "", PackageId: "example.dispatch"),
            (_, _, _) => ValueTask.FromResult(true));
        using var next = new Engine(rig.Store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now, dispatcher: dispatch);
        next.OnEffects += batch => { foreach (var effect in batch) effects.Enqueue(effect); };
        Assert.True(next.Start());
        await next.WaitForDispatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["waiting", "queued"], effects.OfType<Effect.Copy>().Select(c => c.Text));
    }

    [Fact]
    public async Task APostCanceledAfterReachingTheServerIsNeverReplayed()
    {
        var posted = Signal();
        var stream = new PushStream();
        var handler = new FakeHandler(async (request, token) =>
        {
            if (request.Method != HttpMethod.Post) return FakeHandler.Stream(stream);
            posted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return FakeHandler.Status(200);
        });
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRules(new RulesFile
        {
            Rules = [new Rule { Conditions = [CoreCases.Step("priority")], Actions =
                [CoreCases.Step("publish", ("topicId", topic.Id), ("message", "demo publish"))] }],
        });
        using var cancel = new CancellationTokenSource();
        using (var first = new Engine(store, handler: handler, clock: () => CoreCases.Now))
        {
            Task<PublishResult>? sending = null;
            first.OnEffects += effects => sending = first.PublishDeliveryAsync(Assert.Single(effects.OfType<Effect.Publish>()), cancel.Token);
            first.Start();
            stream.Send(Msg.Open(CoreCases.T));
            stream.Send(Msg.Line("trigger", CoreCases.T + 1));
            await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            Assert.Equal(PublishStatus.Canceled, (await sending!.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            first.Stop();
        }
        var batches = new ConcurrentQueue<Effect>();
        using var next = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        next.OnEffects += effects => { foreach (var effect in effects) batches.Enqueue(effect); };
        Assert.True(next.Start());
        await next.WaitForDispatchAsync(CancellationToken.None);
        Assert.Empty(batches.OfType<Effect.Publish>());
        Assert.Equal("trigger", Assert.Single(store.LoadRecent(config)).Id);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("off")]
    [InlineData("error")]
    [InlineData("nothing")]
    public async Task TopicCardFallsBackOnFailureAndRespectsSuccessfulEmptyResult(string state)
    {
        var (config, topic, _) = CoreCases.Setup();
        topic.Popup.Card = new() { ProviderId = Card };
        topic.Alerts["3"] = new(AlertShow.Popup, 12);
        var item = CoreCases.Item(topic);
        var dispatcher = new MessageDispatcher();
        if (state != "missing")
            dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "", PackageId: "example",
                UnavailableReason: state == "off" ? "disabled" : null, IsPluginCard: true), (_, _, _) =>
                state == "error" ? throw new ProviderException("failed") : ValueTask.FromResult(new ActionOutput()));

        var livePlan = await dispatcher.SelectAsync(item, topic, config, [], CancellationToken.None, _ => true);
        var previewPlan = await dispatcher.PlanPreviewAsync(item, topic, config);
        if (state == "nothing")
        {
            Assert.Empty(livePlan);
            Assert.Empty(previewPlan);
        }
        else
        {
            Assert.Equal(12, Assert.IsType<Effect.Popup>(Assert.Single(livePlan)).Request.Settings.TimeoutSec);
            Assert.IsType<Effect.Popup>(Assert.Single(previewPlan));
        }
    }

    [Fact]
    public async Task InsteadWithoutActionsSilencesTheTopicAlsoInTry()
    {
        var (config, topic, _) = CoreCases.Setup();
        var rule = new Rule { Conditions = [CoreCases.Step("priority")], SkipTopicDefaults = true };
        var item = CoreCases.Item(topic);
        Assert.Empty(await new MessageDispatcher().SelectAsync(item, topic, config, [rule], CancellationToken.None, _ => true));
        var tried = SettingsRules.Try(rule, item, topic, config, new ProviderRegistry());
        Assert.True(tried.Matched);
        Assert.True(tried.SkipTopicPlan);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("time")]
    public void ATopicNamedLikeAFieldLeavesTheMessageForPluginsWhole(string name)
    {
        var (config, topic, _) = CoreCases.Setup();
        topic.Topic = name;
        var message = new PluginRedactor(config).Message(CoreCases.Item(topic))!.AsObject();
        Assert.True(message.ContainsKey("id"));
        Assert.True(message.ContainsKey("time"));
    }

    [Fact]
    public async Task InsteadRequiresAWorkingActionAndOneBrokenStepKeepsItsHealthySibling()
    {
        var (config, topic, _) = CoreCases.Setup();
        var dispatcher = new MessageDispatcher();
        var rule = new Rule { Conditions = [CoreCases.Step("priority")], SkipTopicDefaults = true };
        dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "", PackageId: "example",
            UnavailableReason: "off"), (_, _, _) => throw new InvalidOperationException());
        dispatcher.Rules.Registry.RegisterPluginAction(new("example.noop", ProviderKind.Action, "No-op", "", PackageId: "example"),
            (_, _, _) => ValueTask.FromResult(new ActionOutput()));
        rule.Actions = [new(Card), new("example.missing"), new("example.noop")];
        var item = CoreCases.Item(topic);
        Assert.IsType<Effect.Notify>(Assert.Single(await dispatcher.SelectAsync(item, topic, config, [rule], CancellationToken.None, _ => true)));
        rule.Actions.Add(new("builtin.copy"));
        Assert.IsType<Effect.Copy>(Assert.Single(await dispatcher.SelectAsync(item, topic, config, [rule], CancellationToken.None, _ => true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APluginThatOnlySendsReplacesTheTopicsPlanWhenItsSendWentOut(bool sent)
    {
        using var rig = new Rig();
        rig.Engine.Dispatcher.Rules.Registry.RegisterPluginAction(new("example.send", ProviderKind.Action, "Send", "", PackageId: "example.dispatch"),
            async (_, _, _) =>
            {
                await Task.Yield();
                if (sent) rig.Engine.CountPluginSend();
                return new ActionOutput();
            });
        rig.Engine.UpdateRules(new RulesFile
        {
            Rules = [new Rule { Conditions = [CoreCases.Step("priority")], Actions = [new("example.send")], SkipTopicDefaults = true }],
        });
        rig.Send("one");
        await rig.WaitForReceipt("one");
        await rig.Drain();
        Assert.Equal(!sent, rig.Effects.Any(e => e is Effect.Notify));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginPlansCountMutedAndPausedAlertsTowardFlood(bool pause)
    {
        var (config, topic, _) = CoreCases.Setup();
        var dispatch = new MessageDispatcher();
        dispatch.Rules.Registry.RegisterPluginCondition(new(Condition, ProviderKind.Condition, "Example", "", PackageId: "example"),
            (_, _, _) => ValueTask.FromResult(true));
        var rule = new Rule { Conditions = [new(Condition)], Actions = [new("builtin.notify")], SkipTopicDefaults = true };
        if (pause) config.PausedUntil = MuteTime.Always;
        else topic.MutedUntil = MuteTime.Always;
        for (var i = 0; i < 6; i++)
        {
            if (i == 5) (config.PausedUntil, topic.MutedUntil) = (null, null);
            var item = CoreCases.Item(topic);
            var effects = dispatch.Complete(item, config, CoreCases.Now,
                await dispatch.SelectAsync(item, topic, config, [rule], CancellationToken.None, _ => true));
            if (i == 5) Assert.IsType<Effect.FloodNotification>(Assert.Single(effects));
            else Assert.Empty(effects);
        }
    }

    [Fact]
    public async Task UndeclaredParametersStayWithTheirProviderAndNeverReachTheSelectedScript()
    {
        var (config, topic, _) = CoreCases.Setup();
        var step = new RuleStep("example.old", new Dictionary<string, JsonElement>
        {
            ["known"] = JsonSerializer.SerializeToElement("old declared value"),
            ["opaque"] = JsonSerializer.SerializeToElement("old opaque value"),
        });
        RuleParams.ArchiveUnknown(step, step.ProviderId, step.Params, [new("known", "Known")]);
        step.ProviderId = Card;
        step.Params = new()
        {
            ["text"] = JsonSerializer.SerializeToElement("new declared value"),
            ["number"] = JsonSerializer.SerializeToElement("wrong type"),
            ["opaque"] = JsonSerializer.SerializeToElement("other opaque value"),
        };
        var rule = new Rule { Conditions = [CoreCases.Step("priority")], Actions = [step] };
        var saved = new RulesFile { Rules = [rule] }.Clone();
        Assert.Equal("old opaque value", saved.Rules[0].Actions[0].Extra!["paramsByProvider"]
            .GetProperty("example.old").GetProperty("opaque").GetString());
        var dispatcher = new MessageDispatcher();
        dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "",
            [new("text", "Text"), new("number", "Number", ParamKind.Number)], PackageId: "example"),
            (_, parameters, _) =>
            {
                Assert.Equal("new declared value", Assert.Single(parameters).Value.GetString());
                return ValueTask.FromResult(new ActionOutput([new Effect.Copy("ok")]));
            });
        Assert.Equal("ok", Assert.Single((await dispatcher.SelectAsync(CoreCases.Item(topic), topic, config, saved.Rules,
            CancellationToken.None, _ => true)).OfType<Effect.Copy>()).Text);
    }

    [Fact]
    public async Task FailedButtonKeepsItsMessageUnreadAndAnOldCardCannotActOnARenamedTopic()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("""
            function popup() {
                return { popup: { title: "Example", buttons: [{ id: "fail", label: "Fail" }, { id: "close", label: "Close" }] } };
            }
            function onPopupAction(context, button) {
                if (button === "fail") throw Error("failure");
                return { close: true };
            }
            """, ["ui"], popup: true);
        app.Plugins.Consent(package);
        var item = app.Message();
        app.Engine.History.Insert(item);
        var popup = await app.Popup(package.Id + ".popup", item);
        Assert.False((await app.Engine.PerformPluginButton(popup, "fail")).Succeeded);
        Assert.False(item.Read);
        Assert.True((await app.Engine.PerformPluginButton(popup, "close")).Succeeded);
        app.Engine.UpdateConfig(config => config.Topic(item.TopicId)!.Topic = "renamed-example");
        Assert.False((await app.Engine.PerformPluginButton(popup, "close")).Succeeded);
        Assert.False(item.Read);
    }

    [Fact]
    public async Task NonPluginTextQueueAlsoDropsNewWorkAndPersistsTheBookmark()
    {
        var started = Signal();
        using var rig = new Rig(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return FakeHandler.Status(200);
        }, config =>
        {
            config.Topics[0].CopyToClipboard = true;
            config.Topics[0].ProcessMissed = true;
            config.Topics[0].Retention = new(1, 30);
        });
        rig.Send("held", attachment: LongText);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 1; i <= 225; i++) rig.Send($"example-{i}");
        await rig.WaitForReceipt("example-225");
        rig.Engine.FlushHistory();
        Assert.Empty(rig.Effects);
        var history = rig.Store.ReadHistory(rig.Engine.Config)!.Value;
        Assert.Equal(Handling.Missed, Assert.Single(history.Items).Message.Handling);
        Assert.Equal(200, history.PendingDispatches.Count);
        Assert.True(rig.Store.LoadState()[rig.Topic.ServerId].HasSeen(Msg.Make("example-225", CoreCases.T + 1)));
    }

    [Fact]
    public async Task TextAtTheHeadTimesOutAfterSixtySecondsAndBothMessagesProceed()
    {
        var time = new ManualTextTimer();
        var canceled = Signal();
        using var rig = new Rig(async (_, token) =>
        {
            using var registration = token.Register(() => canceled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return FakeHandler.Status(200);
        }, config =>
        {
            config.Topics[0].CopyToClipboard = true;
            config.Topics[0].DownloadAttachments = true;
        }, timeProvider: time);
        rig.Send("preview", attachment: LongText);
        var expiry = await time.Expiry.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Send("following");
        await rig.WaitForReceipt("following");
        Assert.Empty(rig.Effects);
        Assert.Equal(TimeSpan.FromSeconds(60), expiry.Delay);
        expiry.Fire();
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Drain();
        Assert.Equal(["preview", "following"], rig.Effects.OfType<Effect.Copy>().Select(copy => copy.Text));
        Assert.Empty(rig.Effects.OfType<Effect.Attachment>());
    }

    [Fact]
    public async Task InFlightSelectionUsesCurrentTopicEffectsWithoutRunningTheHookAgain()
    {
        using var rig = new Rig();
        rig.Configure(config =>
        {
            var topic = config.Topics[0];
            topic.CopyToClipboard = topic.DownloadAttachments = true;
            topic.Command = new("example command");
        });
        var calls = 0;
        var entered = Signal();
        var release = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return false;
        });
        rig.EnableCondition(new("builtin.copy"));
        rig.Send("waiting", attachment: ""","attachment":{"name":"example.bin","url":"https://ntfy.example/file/bin","size":20}""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Configure(config =>
        {
            var topic = config.Topics[0];
            topic.CopyToClipboard = topic.DownloadAttachments = topic.Notify = false;
            topic.Command = null;
        });
        release.TrySetResult();
        await rig.Drain();
        Assert.Empty(rig.Effects);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData("changed subscription")]
    [InlineData("disabled subscription")]
    [InlineData("edited rule")]
    public async Task AChangedPublishTargetDropsOnlyThatStepAndTheStalePluginResults(string edit)
    {
        using var rig = new Rig();
        var entered = Signal();
        var done = Signal();
        var release = Signal();
        var calls = 0;
        rig.RegisterCondition(async (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            done.TrySetResult();
            return true;
        });
        rig.Engine.Dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "",
            PackageId: "example.dispatch"), (_, _, _) => ValueTask.FromResult(new ActionOutput([new Effect.Copy("stale")])));
        rig.Engine.UpdateRules(new()
        {
            Rules =
            [
                new Rule
                {
                    Conditions = [CoreCases.Step("priority")],
                    Actions = [new(Card), CoreCases.Step("publish", ("topicId", rig.Other.Id), ("message", "drop")),
                        CoreCases.Step("publish", ("topicId", rig.Topic.Id), ("message", "keep"))],
                },
                new Rule { Conditions = [new(Condition)], Actions = [CoreCases.Step("copy")] },
                new Rule { Conditions = [CoreCases.Step("priority")], Actions = [CoreCases.Step("runCommand", ("command", "invented"))] },
            ],
        });
        rig.Send("waiting");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            if (edit == "edited rule")
            {
                rig.Engine.EditRules(file =>
                {
                    file.Rules[0].Actions[1].Params["topicId"] = JsonSerializer.SerializeToElement(rig.Topic.Id);
                    file.Rules[2].Actions[0].Params["command"] = JsonSerializer.SerializeToElement("updated command");
                });
            }
            else
            {
                rig.Configure(config =>
                {
                    var target = config.Topic(rig.Other.Id)!;
                    if (edit == "disabled subscription") target.Enabled = false;
                    else target.Topic = "reassigned-target";
                });
            }
            await rig.Drain();
            Assert.Equal(edit == "edited rule" ? "updated command" : "invented",
                Assert.Single(rig.Effects.OfType<Effect.RunCommand>()).Settings.Command);
            var publish = Assert.Single(rig.Effects.OfType<Effect.Publish>());
            Assert.Equal(rig.Topic.Id, publish.Request.TopicId);
            Assert.Equal("keep", publish.Request.Message);
            Assert.Empty(rig.Effects.OfType<Effect.Copy>());
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.TrySetResult(); }
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TurningOffMissedProcessingBeforeDispatchFinishesPreventsCopy()
    {
        using var rig = new Rig(initial: config => config.Topics[0].CopyToClipboard = config.Topics[0].ProcessMissed = true);
        var entered = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return false;
        });
        rig.EnableCondition(new("builtin.copy"));
        rig.Send("old", time: CoreCases.T - 500);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Configure(config => config.Topics[0].ProcessMissed = false);
        await rig.Drain();
        Assert.Equal(Handling.Missed, rig.Engine.History.Find(rig.Topic.Id, "old")!.Message.Handling);
        Assert.Empty(rig.Effects.OfType<Effect.Copy>());
        Assert.True(await Wait.Until(() => rig.Effects.OfType<Effect.SummaryNotification>().Any()));
        Assert.Equal(1, Assert.Single(rig.Effects.OfType<Effect.SummaryNotification>()).Count);
    }

    [Theory]
    [InlineData("disabled topic")]
    [InlineData("missing topic")]
    [InlineData("missing server")]
    [InlineData("disabled server")]
    public async Task UnavailablePublishDoesNotSuppressTheTopicNotification(string reason)
    {
        using var rig = new Rig(initial: config =>
        {
            var target = config.Topics[1];
            switch (reason)
            {
                case "disabled topic": target.Enabled = false; break;
                case "missing topic": config.Topics.Remove(target); break;
                case "missing server": target.ServerId = Guid.NewGuid(); break;
                case "disabled server":
                    var server = new ServerConfig { Url = "https://disabled.example", Extra = new() { ["enabled"] = JsonSerializer.SerializeToElement(false) } };
                    config.Servers.Add(server);
                    target.ServerId = server.Id;
                    break;
            }
        });
        rig.Engine.UpdateRules(new()
        {
            Rules = [new Rule
            {
                SkipTopicDefaults = true, Conditions = [CoreCases.Step("priority")],
                Actions = [CoreCases.Step("publish", ("topicId", rig.Other.Id), ("message", "example"))],
            }],
        });
        rig.Send("trigger");
        await rig.WaitForReceipt("trigger");
        await rig.Drain();
        Assert.Equal("trigger", Assert.IsType<Effect.Notify>(Assert.Single(rig.Effects)).Message.Id);
    }

    [Fact]
    public async Task PluginBridgeEffectsKeepTheirPlaceAmongRuleActions()
    {
        using var rig = new Rig();
        rig.Engine.Dispatcher.Rules.Registry.RegisterPluginAction(new(Card, ProviderKind.Action, "Example", "",
            PackageId: "example"), async (_, _, token) =>
        {
            await rig.Engine.OnPluginContext(() =>
            {
                rig.Engine.EmitPluginEffect(new Effect.Copy("second"));
                rig.Engine.EmitPluginEffect(new Effect.Copy("third"));
                return PluginBridgeResult.Allow(true);
            }, token);
            return new ActionOutput();
        });
        rig.Engine.UpdateRules(new()
        {
            Rules = [new Rule
            {
                SkipTopicDefaults = true, Conditions = [CoreCases.Step("priority")],
                Actions = [CoreCases.Step("copy", ("what", "template"), ("template", "first")), new(Card),
                    CoreCases.Step("copy", ("what", "template"), ("template", "fourth"))],
            }],
        });
        rig.Send("trigger");
        await rig.WaitForReceipt("trigger");
        await rig.Drain();
        Assert.Equal(["first", "second", "third", "fourth"], rig.Effects.Select(e => Assert.IsType<Effect.Copy>(e).Text));
    }

    [Fact]
    public void RawWireJsonIsSavedOnlyAfterItIsRead()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        var item = CoreCases.Item(topic);
        store.SaveRecent([item]);
        Assert.DoesNotContain("custom", File.ReadAllText(store.RecentPath));
        Assert.Equal("""{ "custom": 42 }""", item.Raw);
        store.SaveRecent([item]);
        Assert.Equal(item.Raw, Assert.Single(store.LoadRecent(config)).Raw);
    }

    [Fact]
    public void TheUnreleasedPendingTextFieldIsIgnored()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        topic.CopyToClipboard = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var row = StoredRecent.From(CoreCases.Item(topic, kind: ClipKind.TextAttachment));
        File.WriteAllBytes(store.RecentPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            Items = new[] { row }, Deleted = Array.Empty<object>(), PendingText = new[] { row },
        }, Json.Compact));
        var server = new FakeNtfy();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        Assert.Single(engine.History.Items);
        Assert.False(engine.IsHandlingMessage);
        Assert.Single(server.Handler.Requests);
    }

    [Fact]
    public async Task PluginOnlyWaitUsesTheMessageHandlingUpdateReason()
    {
        using var rig = new Rig();
        var entered = Signal();
        var release = Signal();
        rig.RegisterCondition(async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return false;
        });
        rig.EnableCondition(new("builtin.copy"));
        rig.Send("trigger");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(rig.Engine.IsDownloadingText);
        Assert.Equal("a message is still being handled", UpdateActivity.BusyWith(0, 0, false,
            handlingMessage: rig.Engine.IsHandlingMessage));
        release.TrySetResult();
        await rig.Drain();
        Assert.False(rig.Engine.IsHandlingMessage);
    }

    private sealed class ManualTextTimer : TimeProvider
    {
        internal TaskCompletionSource<(TimeSpan Delay, Action Fire)> Expiry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Expiry.TrySetResult((dueTime, () => callback(state)));
            return new IdleTimer();
        }

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Rig : IDisposable
    {
        private readonly TempDir _temp = new();
        private readonly PushStream _stream = new();
        private bool _started;
        internal Engine Engine { get; }
        internal ConfigStore Store { get; }
        internal TopicConfig Topic { get; }
        internal TopicConfig Other { get; }
        internal ConcurrentQueue<Effect> Effects { get; } = [];

        internal Rig(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? text = null,
            Action<AppConfig>? initial = null, TimeProvider? timeProvider = null)
        {
            var (config, topic, other) = CoreCases.Setup();
            (Topic, Other) = (topic, other);
            Store = new(_temp.Path);
            initial?.Invoke(config);
            Store.SaveConfig(config);
            var opened = false;
            var handler = new FakeHandler((request, token) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/json", StringComparison.Ordinal))
                    return text?.Invoke(request, token) ?? Task.FromResult(FakeHandler.Status(404));
                if (opened) return Task.FromResult(FakeHandler.Stream(new PushStream()));
                opened = true;
                return Task.FromResult(FakeHandler.Stream(_stream));
            });
            Engine = new(Store, handler: handler, clock: () => CoreCases.Now, timeProvider: timeProvider);
            Engine.OnEffects += batch => { foreach (var effect in batch) Effects.Enqueue(effect); };
            Assert.True(Engine.Start());
        }

        internal void Configure(Action<AppConfig> change) => Engine.UpdateConfig(change);

        internal void RegisterCondition(Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, CancellationToken,
            ValueTask<bool>> test) =>
            Engine.Dispatcher.Rules.Registry.RegisterPluginCondition(new(Condition, ProviderKind.Condition, "Test", "",
                PackageId: "example.dispatch"), test);

        internal void EnableCondition(RuleStep action, bool allTopics = false) => Engine.UpdateRules(new RulesFile
        {
            Rules = [new Rule
            {
                TopicIds = allTopics ? [] : [Topic.Id],
                Conditions = [new(Condition)], Actions = [action],
            }],
        });

        internal void StartStream()
        {
            if (_started) return;
            _started = true;
            _stream.Send(Msg.Open(CoreCases.T, Engine.Config.Topics[0].Topic));
        }

        internal void Send(string id, TopicConfig? topic = null, string? attachment = null, long? time = null)
        {
            StartStream();
            _stream.Send(Msg.Line(id, time ?? CoreCases.T + 1, topic?.Topic ?? Topic.Topic, message: id, extra: attachment));
        }

        internal async Task WaitForReceipt(string id, TopicConfig? topic = null) =>
            Assert.True(await Wait.Until(() => Engine.History.Find((topic ?? Topic).Id, id) is not null));

        internal Task Drain() => Engine.WaitForDispatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        public void Dispose()
        {
            Engine.Dispose();
            _temp.Dispose();
        }
    }
}
