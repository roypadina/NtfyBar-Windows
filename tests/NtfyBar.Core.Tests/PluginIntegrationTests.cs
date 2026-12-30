using System.Collections.Concurrent;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

[Collection(PluginTestProcess.Alone)]
public sealed class PluginIntegrationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private const string LocalId = "com.example.demo";
    private const string Ack = "com.ntfybar.ack-button", Alert = "com.ntfybar.alert-card", Fields = "com.ntfybar.json-fields";
    private const string Extract = "com.ntfybar.extract", History = "com.ntfybar.history-conditions";

    [Fact]
    public async Task OriginalAckAndAlertCardRenderAndTheirButtonsUseTheRealAppBridge()
    {
        using var app = new Fixture();
        Assert.Equal(5, app.Plugins.Packages.Count);
        Assert.All(app.Plugins.Packages, p => Assert.Equal(PluginState.NeedsConsent, p.State));
        Assert.Equal(0, app.Starts);
        app.Allow(Ack, Alert);
        Assert.Equal(0, app.Starts);
        var item = app.Message("a1", "94%", priority: 4);
        app.Engine.History.Insert(item);
        var ack = await app.Popup(Ack + ".show", item, Params(("reply", "Got {title}")));
        Assert.Equal("Disk full", ack.Title);
        Assert.Equal(["ack", "dismiss"], ack.Buttons.Select(b => b.Id));
        Assert.IsType<PopupAction.Plugin>(ack.Buttons[0].Action);
        Assert.Equal(PopupButtonStyle.Prominent, ack.Buttons[0].Style);
        Assert.Null(await app.Engine.PluginPopupAction(ack, "ack"));
        Assert.Equal("Got Disk full", Assert.Single(app.Published).Field("message").Text());
        bool Ours(string id) => new EchoGuard(() => Now, app.Engine.Store).IsOwnEcho(app.Topic.ServerId, Msg.Make(id) with { Topic = app.Topic.Topic }, null);
        Assert.True(Ours("published-1"), "after a restart too");
        var again = await app.Popup(Ack + ".show", item);
        Assert.Contains(new PopupContent.BadgeBlock("Already acknowledged"), again.Blocks);
        Assert.Null(await app.Engine.PluginPopupAction(ack, "forged"));
        Assert.Single(app.Published);
        Assert.Equal(1, app.Starts);

        var values = Params(("timeoutSec", 30), ("position", "topRight"), ("level", "overFullScreen"),
            ("snoozeMin", 15), ("countToday", true));
        var alert = await app.Popup(Alert + ".show", item, values);
        Assert.Equal(30, alert.TimeoutSec);
        Assert.Equal(PopupPosition.TopRight, alert.Position);
        Assert.Equal(PopupLevel.OverFullScreen, alert.Level);
        Assert.Equal(PopupAccent.Warning, alert.Accent);
        Assert.Equal(["Acknowledge", "Snooze 15 min", "Dismiss"], alert.Buttons.Select(b => b.Label));
        var urgent = await app.Popup(Alert + ".show", app.Message("a2", "94%", priority: 5), values);
        Assert.Equal(0, urgent.TimeoutSec);
        Assert.Equal(PopupAccent.Critical, urgent.Accent);
        Assert.Contains(new PopupContent.BadgeBlock("2nd time today"), urgent.Blocks);
        Assert.Null(await app.Engine.PluginPopupAction(alert, "snooze"));
        var snooze = app.Published.Last();
        Assert.Equal("900s", snooze.Field("delay").Text());
        Assert.False(Ours("published-2"), "a snoozed message is meant to come back and run rules");
        Assert.Equal(4, snooze.Field("priority").GetInt32());
        Assert.Contains("ntfybar-snoozed", snooze.Field("tags").EnumerateArray().Select(tag => tag.Text()));
        var back = await app.Popup(Alert + ".show", app.Message("a4", "94%", tags: ["ntfybar-snoozed"]), values);
        Assert.Contains(new PopupContent.BadgeBlock("Snoozed"), back.Blocks);
        app.Plugins.SetPermission(app.Plugins.Package(Alert)!, "publish", false);
        var limited = await app.Popup(Alert + ".show", item, values);
        Assert.DoesNotContain(limited.Buttons, b => b.Id == "snooze");
        Assert.Null(await app.Engine.PluginPopupAction(alert, "snooze"));
        Assert.Equal(2, app.Published.Count);
    }

    [Fact]
    public async Task OriginalJsonFieldsHistoryConditionsAndExtractRunAgainstWindowsData()
    {
        using var app = new Fixture();
        app.Allow(Fields, History, Extract);
        var now = app.Message("j2", """{"state":"red"}""");
        var before = app.Message("j1", """{"state":"green"}""", time: Now.ToUnixTimeSeconds() - 600);
        app.Engine.History.Insert(before);
        app.Engine.History.Insert(now);
        Assert.True(await app.Condition(Fields + ".equals", now, Params(("field", "state"), ("value", "red"))));
        Assert.False(await app.Condition(Fields + ".equals", now, Params(("field", "state"), ("value", "blue"))));
        Assert.True(await app.Condition(Fields + ".changed", now, Params(("field", "state"))));
        var table = await app.Popup(Fields + ".table", now, Params(("field", "state")));
        Assert.Contains(("state before", "green"), table.Blocks.OfType<PopupContent.KeyValueBlock>().Last().Rows);
        Assert.Equal(PopupButtonStyle.Prominent, Assert.Single(table.Buttons).Style);
        Assert.False(await app.Condition(History + ".quiet-for", now, Params(("minutes", 30))));
        Assert.True(await app.Condition(History + ".quiet-for", now, Params(("minutes", 5))));
        Assert.True(await app.Condition(History + ".burst", now, Params(("count", 2), ("minutes", 15))));
        Assert.False(await app.Condition(History + ".burst", now, Params(("count", 3), ("minutes", 15))));

        var login = app.Message("e1", "Code: 482193. Review PR #57 (fix & test).");
        await app.Action(Extract + ".copy", login, Params(("pattern", @"Code: (\d{6})")));
        await app.Action(Extract + ".copy", login, Params(("pattern", @"\((.*)\)"), ("group", 0)));
        await app.Action(Extract + ".open", login, Params(("pattern", @"\((.*)\)"), ("template", "https://example.com/q?s={match}")));
        Assert.Equal(["482193", "(fix & test)"], app.Effects.OfType<Effect.Copy>().Select(e => e.Text));
        Assert.Equal("https://example.com/q?s=fix%20%26%20test", Assert.Single(app.Effects.OfType<Effect.OpenUrl>()).Url.AbsoluteUri);
        await Assert.ThrowsAsync<ProviderException>(() => app.Action(Extract + ".open", login,
            Params(("pattern", @"#(\d+)"), ("template", "file:///{match}"))).AsTask());
        Assert.Single(app.Effects.OfType<Effect.OpenUrl>());
    }

    [Fact]
    public async Task BridgeUsesTheLatestGrantAndRejectsAFormerPopupWhenReloaded()
    {
        var process = new FakeRevokedProcess();
        using var app = new Fixture(() => process);
        var package = app.Local("""
            function test() { return ntfy.copy("demo"); }
            """, ["clipboard.write"]);
        app.Plugins.Consent(package);
        var task = app.Condition(LocalId + ".test", app.Message()).AsTask();
        await process.Reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        app.Plugins.SetPermission(app.Plugins.Package(LocalId)!, "clipboard.write", false);
        process.Release.Set();
        await Assert.ThrowsAsync<ProviderException>(() => task);
        Assert.Empty(app.Effects);
    }

    [Fact]
    public async Task GrantsGateMethodsHistoryPopupAndUrlOpening()
    {
        using var app = new Fixture();
        var package = app.Local("""
            function test(ctx, p) {
                if (p.probe === 'absent') return typeof ntfy.topics === 'undefined' && typeof ntfy.copy === 'undefined';
                if (p.probe === 'other') return ntfy.history({topicId:p.other}).length === 1;
                if (p.probe === 'own') return ntfy.history({limit:500}).length === 200 && ntfy.history({}).length === 50;
                if (p.probe === 'open') return ntfy.openURL(p.url);
                return false;
            }
            function popup() { return {popup:{title:'demo'}}; }
            """, ["history.read", "topics.read", "clipboard.write", "openURL", "ui"], popup: true,
            parameters: [new("probe", "Probe"), new("other", "Other", ParamKind.Topic), new("url", "URL")]);
        app.Plugins.Consent(package);
        var item = app.Message();
        for (var i = 0; i < 210; i++) app.Engine.History.Insert(app.Message($"x{i}"));
        app.Engine.History.Insert(app.Message("other", topic: app.Other));
        app.Engine.History.Insert(item);
        var test = LocalId + ".test";
        Assert.True(await app.Condition(test, item, Params(("probe", "own"))));
        Assert.True(await app.Condition(test, item, Params(("probe", "other"), ("other", app.Other.Id))));
        app.Plugins.SetPermission(app.Plugins.Package(LocalId)!, "topics.read", false);
        app.Plugins.SetPermission(app.Plugins.Package(LocalId)!, "clipboard.write", false);
        Assert.True(await app.Condition(test, item, Params(("probe", "absent"))));
        await Assert.ThrowsAsync<ProviderException>(() => app.Condition(test, item, Params(("probe", "other"), ("other", app.Other.Id))).AsTask());
        var popup = await app.Popup(LocalId + ".popup", item);
        app.Plugins.SetPermission(app.Plugins.Package(LocalId)!, "ui", false);
        Assert.False(app.Plugins.CanShow(popup));
        await Assert.ThrowsAsync<ProviderException>(() => app.Action(LocalId + ".popup", item).AsTask());
        foreach (var scheme in new[] { "file:///example.txt", "shortcuts://demo" })
            await Assert.ThrowsAsync<ProviderException>(() => app.Condition(test, item, Params(("probe", "open"), ("url", scheme))).AsTask());
        for (var i = 0; i < 10; i++)
            Assert.True(await app.Condition(test, item, Params(("probe", "open"), ("url", "https://example.com/x"))));
        await Assert.ThrowsAsync<ProviderException>(() => app.Condition(test, item, Params(("probe", "open"), ("url", "https://example.com/x"))).AsTask());
        Assert.Equal(10, app.Effects.OfType<Effect.OpenUrl>().Count());
    }

    [Fact]
    public async Task StorageIsPersistentScopedAndCappedAndTheBridgeSnapshotsHostileArgumentsOnce()
    {
        using var app = new Fixture();
        var package = app.Local("""
            function test(ctx,p) {
                if (p.probe === 'keep') return ntfy.storage.set('key', {n:9});
                if (p.probe === 'read') return ntfy.storage.get('key').n === 9;
                if (p.probe === 'big') return ntfy.storage.set('key','x'.repeat(1048576));
                if (p.probe === 'rm') return ntfy.storage.remove('key') && ntfy.storage.get('key') === undefined;
                if (p.probe === 'delay') return ntfy.publish({topicId:ctx.topic.id,message:'demo',delay:p.delay});
                if (p.probe === 'invalid') return ntfy.publish({topicId:'00000000-0000-0000-0000-000000000000',message:'demo'});
                if (p.probe === 'circular') { const obj = {}; obj.self = obj; return ntfy.storage.set('key', obj); }
                if (p.probe === 'flip') {
                    var calls = 0;
                    return ntfy.publish({get topicId(){return ++calls === 1 ? ctx.topic.id : 'invalid';},message:'demo'}) && calls === 1;
                }
                return false;
            }
            """, ["storage", "publish"], parameters: [new("probe", "Probe"), new("delay", "Delay", ParamKind.Number)]);
        app.Plugins.Consent(package);
        var item = app.Message();
        foreach (var probe in new[] { "keep", "read", "flip" })
            Assert.True(await app.Condition(LocalId + ".test", item, Params(("probe", probe))));
        app.Engine.ReloadPlugins();
        Assert.True(await app.Condition(LocalId + ".test", item, Params(("probe", "read"))));
        Assert.False(await app.Condition(LocalId + ".test", item, Params(("probe", "invalid"))));
        foreach (var probe in new[] { "big", "circular" })
            await Assert.ThrowsAsync<ProviderException>(() => app.Condition(LocalId + ".test", item, Params(("probe", probe))).AsTask());
        Assert.True(await app.Condition(LocalId + ".test", item, Params(("probe", "rm"))));
        Assert.True(await app.Condition(LocalId + ".test", item, Params(("probe", "delay"), ("delay", 600))));
        await Assert.ThrowsAsync<ProviderException>(() => app.Condition(LocalId + ".test", item, Params(("probe", "delay"), ("delay", 5))).AsTask());
        Assert.Equal(2, app.Published.Count);
        Assert.All(app.Published, e => Assert.Equal(app.Topic.Topic, e.Field("topic").Text()));
        Assert.Equal("600s", app.Published[^1].Field("delay").Text());
    }

    [Fact]
    public async Task BothContextAndHistoryRedactConfiguredTopicNamesAndServerHosts()
    {
        using var app = new Fixture();
        var package = app.Local("""
            function test(ctx,p) {
                const text = JSON.stringify([ctx,ntfy.history({}),ntfy.topics()]);
                return text.includes('safe-id') && !text.includes(p.topic) && !text.includes(p.host)
                    && !text.includes(p.other) && !('topic' in ctx.message);
            }
            """, ["history.read", "topics.read"], parameters: [new("topic", "Topic"), new("host", "Host"), new("other", "Other")]);
        app.Plugins.Consent(package);
        var item = app.Message("safe-id", $"one {app.Topic.Topic} two {app.Other.Topic}", ntfy => ntfy with
        {
            Title = app.Topic.Topic, Icon = "https://demo.invalid/hello.png", Click = $"https://demo.invalid/{app.Topic.Topic}",
            Actions = [new("http", $"Send {app.Other.Topic}", "https://demo.invalid/ack", null) { Headers = new() { [app.Topic.Topic] = app.Other.Topic }, Body = app.Topic.Topic }],
            Attachment = new("example.txt", $"https://demo.invalid/{app.Topic.Topic}.txt", null, null, null),
        });
        app.Engine.History.Insert(item);
        Assert.True(await app.Condition(LocalId + ".test", item, Params(("topic", app.Topic.Topic), ("other", app.Other.Topic), ("host", "demo.invalid"))));
    }

    [Fact]
    public async Task ThreeStrikesSwitchThePluginOffAndReloadRestoresIt()
    {
        using var app = new Fixture();
        var package = app.Local("function test() { while (true) {} }", []);
        app.Plugins.Consent(package);
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<ProviderException>(() => app.Condition(LocalId + ".test", app.Message()).AsTask());
        Assert.Equal(PluginState.Disabled, app.Plugins.Package(LocalId)!.State);
        Assert.Equal(3, app.Starts);
        app.Engine.ReloadPlugins();
        Assert.Equal(PluginState.Active, app.Plugins.Package(LocalId)!.State);
        Assert.Equal(3, app.Starts);
    }

    [Fact]
    public async Task IncomingEffectsForOneTopicStayInArrivalOrderWhileTheWorkerIsBusy()
    {
        var fake = new FakeNtfy();
        var stream = fake.NextStream();
        using var app = new Fixture(() => new PluginTestProcess("--steady-child"), fake);
        app.Plugins.Consent(app.Local("function test() { return true; }", []));
        app.Engine.UpdateRules(new() { Rules = [new Rule("Demo") { Conditions = [new(LocalId + ".test")], Actions = [new("builtin.notify")] }] });
        stream.Send(Msg.Open(Now.ToUnixTimeSeconds(), app.Topic.Topic));
        stream.Send(Msg.Line("first", Now.ToUnixTimeSeconds(), app.Topic.Topic));
        Assert.True(await Wait.Until(() => Volatile.Read(ref app.Starts) == 1));
        stream.Send(Msg.Line("second", Now.ToUnixTimeSeconds(), app.Topic.Topic));
        Assert.True(await Wait.Until(() => app.Effects.OfType<Effect.Notify>().Count() == 2),
            $"Received {app.Engine.History.Count(app.Topic.Id)} messages. {string.Join(Environment.NewLine, app.Log.Lines)}");
        Assert.Equal(["first", "second"], app.Effects.OfType<Effect.Notify>().Select(n => n.Message.Id));
    }

    [Fact]
    public async Task PopupCanReplaceInPlaceAndPreviewUsesDisposableJavaScriptState()
    {
        using var app = new Fixture();
        app.Plugins.Consent(app.Local("""
            var count = 0;
            function popup(ctx) {
                ntfy.copy('demo');
                return {popup:{title:'Card ' + ++count, buttons:[{id:'next',label:'Next'}], state:{n:count}}};
            }
            function onPopupAction(ctx, id, state) {
                return {popup:{title:'Next ' + state.n, blocks:[{text:'Demo **text**'}]}};
            }
            """, ["clipboard.write", "ui"], popup: true));
        var item = app.Message();
        app.Engine.History.Insert(item);
        var popup = await app.Popup(LocalId + ".popup", item);
        Assert.Equal("Card 1", popup.Title);
        var replaced = await app.Engine.PluginPopupAction(popup, "next");
        Assert.NotNull(replaced);
        Assert.Equal("Next 1", replaced.Title);
        Assert.Equal(popup.Key, replaced.Key);
        Assert.Contains(new PopupContent.TextBlock("Demo **text**", true), replaced.Blocks);

        var topic = app.Engine.Config.Topic(app.Topic.Id)!.Copy();
        topic.Popup.Card = new PluginCard { ProviderId = LocalId + ".popup" };
        topic.Alerts[AlertBand.Key(item.Priority)] = new(AlertShow.Popup, 0);
        var preview = await app.Engine.Dispatcher.PlanCard(item, topic, app.Engine.Config, preview: true);
        Assert.Equal("Card 1", preview?.Content.Title);
        Assert.Single(app.Effects.OfType<Effect.Copy>());
        Assert.Equal("Card 2", (await app.Popup(LocalId + ".popup", item)).Title);
        Assert.Equal(2, app.Starts);
    }

    [Fact]
    public async Task RollingBudgetSwitchesOffAPluginEvenWhenEachCallCompletes()
    {
        using var app = new Fixture(() => new PluginTestProcess("--steady-child"));
        app.Plugins.Consent(app.Local("function test() { return true; }", []));
        var completed = 0;
        for (var i = 0; i < 12 && app.Plugins.Package(LocalId)!.State == PluginState.Active; i++)
        {
            Assert.True(await app.Condition(LocalId + ".test", app.Message()));
            completed++;
        }
        Assert.InRange(completed, 4, 10);
        Assert.Equal(PluginState.Disabled, app.Plugins.Package(LocalId)!.State);
        Assert.Equal(0, app.Plugins.Package(LocalId)!.Strikes);
    }

    [Fact]
    public async Task JobCreationFailureKeepsPluginsOffAndReportsTheReason()
    {
        using var app = new Fixture(() => throw new System.ComponentModel.Win32Exception(5));
        app.Allow(Ack);
        Assert.Null(app.Plugins.HostProblem);
        await Assert.ThrowsAsync<ProviderException>(() => app.Action(Ack + ".show", app.Message()).AsTask());
        Assert.False(app.Plugins.HasActive);
        Assert.Contains("sandbox", app.Plugins.HostProblem);
        Assert.Empty(app.Effects);
        Assert.Empty(app.Plugins.Cards);
        Assert.Equal(1, app.Starts);
        app.Engine.ReloadPlugins();
        Assert.Null(app.Plugins.HostProblem);
        Assert.Equal(1, app.Starts);
    }

    [Fact]
    public void LegacyPriorityCardMigratesOnlyWhenItsProviderIsActiveAndTheTopicHasRoom()
    {
        using var app = new Fixture();
        app.Allow(Alert);
        var config = app.Engine.Config.Clone();
        var card = Alert + ".show";
        var rules = new RulesFile
        {
            Rules = [new Rule("Alerts")
            {
                TopicIds = [app.Topic.Id], SkipTopicDefaults = true,
                Conditions = [new("builtin.priority", Params(("op", ">="), ("value", 4)))],
                Actions = [new(card, Params(("timeoutSec", 30)))],
            }],
        };
        Assert.Single(Migration.ToV2(config, rules).Rules.Rules);
        var migrated = Migration.ToV2(config, rules, app.Plugins.Cards.Select(p => p.Id).ToHashSet());
        var topic = migrated.Config.Topic(app.Topic.Id)!;
        Assert.Empty(migrated.Rules.Rules);
        Assert.Equal(card, topic.Popup.Card?.ProviderId);
        Assert.Equal(30, topic.Popup.Card?.Params.Int("timeoutSec"));
        Assert.Equal(AlertShow.Popup, topic.Band(4).Show);
        Assert.Equal(AlertShow.Nothing, topic.Band(3).Show);

        config.Topic(app.Topic.Id)!.Alerts[AlertBand.Key(3)] = new(AlertShow.Popup, 20);
        Assert.Single(Migration.ToV2(config, rules, new HashSet<string> { card }).Rules.Rules);
    }

    internal static Dictionary<string, JsonElement> Params(params (string Key, object Value)[] values) =>
        values.ToDictionary(pair => pair.Key, pair => PluginWire.Value(pair.Value));

    internal sealed class Fixture : IDisposable
    {
        private readonly TempDir _temp = new();
        internal string DirectoryPath => _temp.Path;
        internal Engine Engine { get; }
        internal PluginManager Plugins => Engine.Plugins!;
        internal TopicConfig Topic { get; } = new() { Label = "Builds", Topic = "random-demo-topic73" };
        internal TopicConfig Other { get; } = new() { Label = "Ops", Topic = "other-demo-topic47" };
        internal ConcurrentQueue<Effect> Effects { get; } = [];
        internal CapturingLog Log { get; } = new();
        private readonly FakeNtfy _fake;
        internal IReadOnlyList<JsonElement> Published => _fake.Handler.Requests.Where(r => r.Method == HttpMethod.Post)
            .Select(r => JsonSerializer.Deserialize<JsonElement>(r.BodyText)).ToArray();
        internal int Starts;
        internal ConcurrentQueue<(string Id, string Source, bool Preview)> Launches { get; } = [];

        internal Fixture(Func<IPluginProcess>? start = null, FakeNtfy? fake = null)
        {
            var store = new ConfigStore(_temp.Path);
            var server = new ServerConfig { Url = "https://demo.invalid/" };
            Topic.ServerId = Other.ServerId = server.Id;
            _fake = fake ?? new FakeNtfy();
            var config = new AppConfig { SchemaVersion = 2, Servers = [server], Topics = [Topic, Other] };
            foreach (var topic in config.Topics)
                foreach (var priority in TopicConfig.Priorities)
                    topic.Alerts[AlertBand.Key(priority)] = new(AlertShow.Nothing, 0);
            store.SaveConfig(config);
            Engine = new Engine(store, log: Log, handler: _fake.Handler, clock: () => Now,
                pluginProcess: (id, source, preview) =>
                {
                    Launches.Enqueue((id, source, preview));
                    Interlocked.Increment(ref Starts);
                    return start?.Invoke() ?? new PluginTestProcess();
                });
            Engine.OnEffects += effects => { foreach (var effect in effects) Effects.Enqueue(effect); };
            Assert.True(Engine.Start());
        }

        internal void Allow(params string[] ids)
        {
            foreach (var id in ids) Plugins.Consent(Plugins.Package(id)!);
        }

        internal PluginPackage Local(string script, string[] permissions, bool popup = false, ParamSpec[]? parameters = null) =>
            LocalPackage(LocalId, script, permissions, popup, parameters);

        internal PluginPackage LocalPackage(string id, string script, string[] permissions, bool popup = false, ParamSpec[]? parameters = null)
        {
            var folder = Path.Combine(_temp.Path, "local", id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "main.js"), script);
            File.WriteAllBytes(Path.Combine(folder, "plugin.json"), JsonSerializer.SerializeToUtf8Bytes(new PluginManifest
            {
                Id = id, Name = "Demo", Version = "1.0.0", Description = "Example plugin", ApiVersion = 1,
                Entry = "main.js", Files = ["plugin.json", "main.js"], Permissions = permissions,
                PermissionReasons = permissions.ToDictionary(p => p, _ => "Demonstrate this feature."),
                Providers = [new(id + ".test", "condition", "Test", "Tests this message", "test", parameters),
                    new(id + ".popup", "action", "Popup", "Shows a demo popup", "popup", null)],
                Popup = popup ? new("declarative") : null,
            }, Json.ConfigOptions));
            Plugins.Change(settings => { if (!settings.LocalFolders.Contains(folder)) settings.LocalFolders.Add(folder); });
            Engine.ReloadPlugins();
            return Plugins.Package(id)!;
        }

        internal RecentItem Message(string id = "made-up", string body = "Demo text", Func<NtfyMessage, NtfyMessage>? change = null,
            int priority = 3, long? time = null, string[]? tags = null, TopicConfig? topic = null)
        {
            topic ??= Topic;
            var ntfy = new NtfyMessage
            {
                Id = id, Time = time ?? Now.ToUnixTimeSeconds(), Event = "message", Topic = topic.Topic, Title = "Disk full",
                Message = body, Priority = priority, Tags = tags ?? [],
            };
            return new(new(topic.ServerId, topic, change?.Invoke(ntfy) ?? ntfy, ClipKind.Text, Handling.Live, false, Now))
            {
                ServerAddress = Engine.Config.Server(topic.ServerId)?.BaseUri?.AbsoluteUri,
            };
        }

        private ProviderContext Context(RecentItem item) => new(item, Engine.Config.Topic(item.TopicId)!, Engine.Config);

        internal ValueTask<bool> Condition(string id, RecentItem item, Dictionary<string, JsonElement>? parameters = null) =>
            Engine.Dispatcher.Rules.Registry.EvaluateAsync(id, Context(item), parameters ?? [], CancellationToken.None);

        internal ValueTask<ActionOutput> Action(string id, RecentItem item, Dictionary<string, JsonElement>? parameters = null) =>
            Engine.Dispatcher.Rules.Registry.RunAsync(id, Context(item), parameters ?? [], CancellationToken.None);

        internal async Task<PopupContent> Popup(string id, RecentItem item, Dictionary<string, JsonElement>? parameters = null) =>
            Assert.IsType<Effect.PluginPopup>(Assert.Single((await Action(id, item, parameters)).Effects)).Content;

        public void Dispose()
        {
            Engine.Dispose();
            _temp.Dispose();
        }
    }

    private sealed class FakeRevokedProcess : IPluginProcess
    {
        private readonly PluginProcessTests.FakeProcess _inner;
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();
        public Stream Input => _inner.Input;
        public Stream Output => _inner.Output;

        internal FakeRevokedProcess()
        {
            _inner = new PluginProcessTests.FakeProcess(frame =>
            {
                var turn = frame.Field("turn").Text();
                Reached.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(4))) return [];
                using var stream = new MemoryStream();
                PluginWire.Write(stream, new { type = "call", turn, seq = 1, method = "copy", args = new[] { "demo" } });
                PluginWire.Write(stream, new { type = "result", turn, result = true });
                return stream.ToArray();
            });
        }

        public void Dispose() => _inner.Dispose();
    }
}
