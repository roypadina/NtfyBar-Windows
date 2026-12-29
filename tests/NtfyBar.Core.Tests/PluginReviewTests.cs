using System.Text.Json.Nodes;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

[Collection(PluginTestProcess.Alone)]
public sealed class PluginReviewTests
{
    private const string Id = "com.example.demo";
    private const string Test = Id + ".test";

    [Fact]
    public async Task PackagesAndPreviewsEachGetTheirOwnWorker()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Allow("com.ntfybar.ack-button", "com.ntfybar.alert-card");
        var item = app.Message();
        await app.Popup("com.ntfybar.ack-button.show", item);
        await app.Popup("com.ntfybar.alert-card.show", item);
        var topic = app.Engine.Config.Topic(item.TopicId)!.Copy();
        topic.Popup.Card = new PluginCard { ProviderId = "com.ntfybar.ack-button.show" };
        topic.Alerts[AlertBand.Key(item.Priority)] = new(AlertShow.Popup, 0);
        Assert.NotNull(await app.Engine.Dispatcher.PlanCard(item, topic, app.Engine.Config, preview: true));
        Assert.Equal([("com.ntfybar.ack-button", "bundled", false), ("com.ntfybar.alert-card", "bundled", false),
            ("com.ntfybar.ack-button", "bundled", true)], app.Launches);
    }

    [Fact]
    public void ReservedRootAndNestedPackageOwnersCannotRegisterProviders()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.LocalPackage("com.ntfybar", "function test() { return true; }", []);
        Assert.Contains(app.Plugins.Packages, p => p.Id == "com.ntfybar" && p.State == PluginState.Invalid);
        app.LocalPackage(Id, "function test() { return true; }", []);
        var child = app.LocalPackage(Id + ".child", "function test() { return true; }", []);
        Assert.Contains(app.Plugins.Packages, p => p.Id == Id + ".child" && p.State == PluginState.Invalid);
    }

    [Fact]
    public async Task TriggerAndHistoryOmitPrivateActionFieldsAndLocalUrls()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function test(ctx) {
                return [ctx.message, ...ntfy.history({})].every(m =>
                    !('headers' in m.actions[0]) && !('body' in m.actions[0]) &&
                    !('value' in m.actions[0]) && !m.attachment.url && m.click === 'https://example.org/result');
            }
            """, ["history.read"]));
        var item = app.Message(change: m => m with
        {
            Click = "https://example.org/result",
            Actions = [new("http", "Send", "https://example.org/send", "example-value")
                { Headers = new() { ["X-Test"] = "example-header" }, Body = "example-body" }],
            Attachment = new("example.txt", "file:///example.txt", null, null, null),
        });
        app.Engine.History.Insert(item);
        Assert.True(await app.Condition(Test, item));
    }

    [Fact]
    public async Task APreviousSubscriptionCannotSendItsMessageToTheWorker()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("function test() { return true; }", []));
        var item = app.Message();
        app.Engine.History.Insert(item);
        app.Plugins.CaptureArrival(item, app.Engine.Config);
        var config = app.Engine.Config.Clone();
        config.Server(app.Topic.ServerId)!.Url = "https://other.example";
        Assert.False(app.Plugins.IsCurrentArrival(item, config));
        app.Engine.UpdateConfig(config);
        await Assert.ThrowsAsync<ProviderException>(() => app.Condition(Test, item).AsTask());
        Assert.Equal(0, app.Starts);
    }

    [Fact]
    public async Task RemovingALocalSourceRevokesItsGrantAndErasesItsData()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("function test() { return ntfy.storage.set('key', 42); }", ["storage"]);
        app.Plugins.Consent(package);
        Assert.True(await app.Condition(Test, app.Message()));
        app.Plugins.Change(settings => settings.LocalFolders.Remove(package.Folder));
        Assert.DoesNotContain(Id, app.Engine.Config.Plugins.Grants.Keys);
        Assert.Empty(Directory.GetFiles(Path.Combine(app.DirectoryPath, "PluginData")));
        app.Plugins.Change(settings => settings.LocalFolders.Add(package.Folder));
        Assert.Equal(PluginState.NeedsConsent, app.Plugins.Package(Id)!.State);
    }

    [Fact]
    public async Task HistoryDoesNotReadLaterArrivalsEvenWithAnEarlierServerTime()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("function test() { return ntfy.history({limit:1})[0].id === 'trigger'; }", ["history.read"]));
        var trigger = app.Message("trigger");
        app.Engine.History.Insert(trigger);
        app.Engine.History.Insert(app.Message("late-tie"));
        app.Engine.History.Insert(app.Message("late-backdated", time: trigger.Ntfy.Time - 1));
        Assert.True(await app.Condition(Test, trigger));
    }

    [Fact]
    public async Task HistoryKeepsStoredServerOwnershipAfterRestart()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var engine = app.Engine;
        app.Plugins.Consent(app.Local("""
            function test() { return ntfy.history({}).map(m => m.id).sort().join(',') === 'current,trigger'; }
            """, ["history.read"]));
        var previous = app.Message("previous");
        engine.History.Insert(previous);
        app.Plugins.CaptureArrival(previous, engine.Config);
        engine.UpdateConfig(c => c.Servers[0].Url = "https://demo.invalid/another-relay");
        var unknown = app.Message("unknown");
        unknown.ServerAddress = null;
        engine.History.Insert(unknown);
        engine.History.Insert(app.Message("current"));
        var trigger = app.Message("trigger");
        engine.History.Insert(trigger);
        Assert.True(await app.Condition(Test, trigger));

        engine.Stop();
        Assert.True(engine.Start());
        Assert.True(await app.Condition(Test, engine.History.Find(app.Topic.Id, "trigger")!));
    }

    [Fact]
    public async Task RestoredEvictedTriggerUsesItsStoredArrivalOrder()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var engine = app.Engine;
        app.Plugins.Consent(app.Local("""
            function test() { return ntfy.history({}).map(m => m.id).join(',') === 'older'; }
            """, ["history.read"]));
        engine.UpdateRules(new RulesFile { Rules = [new Rule { Conditions = [new(Test)], Actions = [new("builtin.copy")] }] });
        var older = app.Message("older");
        var trigger = app.Message("trigger", body: "matched the older row");
        var later = app.Message("later");
        (older.ArrivalOrder, trigger.ArrivalOrder, later.ArrivalOrder) = (1, 2, 3);
        engine.Stop();
        engine.Store.SaveHistory(new([StoredRecent.From(later), StoredRecent.From(older)], [],
            PendingDispatches: [new(StoredRecent.From(trigger), false, false)]));
        Assert.True(engine.Start());
        await engine.WaitForDispatchAsync(default).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("matched the older row", Assert.Single(app.Effects.OfType<Effect.Copy>()).Text);
    }

    [Fact]
    public async Task TriggerWithoutAnArrivalOrderCannotReadOtherRowsInItsSecond()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function test() { return ntfy.history({}).map(m => m.id).join(',') === 'older'; }
            """, ["history.read"]));
        var trigger = app.Message("trigger");
        app.Engine.History.Insert(app.Message("older", time: trigger.Ntfy.Time - 1));
        app.Engine.History.Insert(app.Message("same-second"));
        Assert.True(await app.Condition(Test, trigger));
    }

    [Fact]
    public async Task OfflineSourceKeepsItsGrantAndStorageUntilRemoved()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("""
            function test() { return ntfy.storage.get('sample') === 'saved' || ntfy.storage.set('sample', 'saved'); }
            """, ["storage"]);
        app.Plugins.Consent(package);
        Assert.True(await app.Condition(Test, app.Message()));
        var data = Path.Combine(app.DirectoryPath, "PluginData", package.StorageName);
        var offline = package.Folder + "-offline";

        Directory.Move(package.Folder, offline);
        app.Engine.ReloadPlugins();
        Assert.Null(app.Plugins.Package(Id));
        Assert.True(File.Exists(data));
        Assert.Contains("storage", app.Engine.Store.LoadConfig()!.Plugins.Grants[Id].Permissions);

        Directory.Move(offline, package.Folder);
        app.Engine.ReloadPlugins();
        Assert.Equal(PluginState.Active, app.Plugins.Package(Id)!.State);
        Assert.True(await app.Condition(Test, app.Message()));

        Directory.Move(package.Folder, offline);
        app.Plugins.Change(settings => settings.LocalFolders.Remove(package.Folder));
        Assert.DoesNotContain(Id, app.Engine.Store.LoadConfig()!.Plugins.Grants.Keys);
        Assert.False(File.Exists(data));
    }

    [Fact]
    public async Task AProviderReceivesOnlyDeclaredParametersOfTheRightType()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("""
            function test(ctx, p) { return p.choice === "first" && p.flag === true && !("unknown" in p) && !("number" in p); }
            """, []);
        EditManifest(package, m => m["providers"]![0]!["params"] = JsonNode.Parse("""
            [{"key":"choice","label":"Choice","kind":"choice","choices":["first","second"]},
             {"key":"flag","label":"Flag","kind":"bool"},{"key":"number","label":"Number","kind":"number"}]
            """));
        app.Engine.ReloadPlugins();
        app.Allow(Id);
        Assert.True(await app.Condition(Test, app.Message(), PluginIntegrationTests.Params(
            ("unknown", "keep in settings"), ("choice", "first"), ("flag", true), ("number", "not a number"))));
    }

    [Fact]
    public void MalformedAuthorIsAPackageErrorAndHealthyNeighborsLoad()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("function test() { return true; }", []);
        EditManifest(package, m => m["author"] = new JsonObject());
        app.Engine.ReloadPlugins();
        Assert.Contains(app.Plugins.Packages, p => p.Folder == package.Folder && p.State == PluginState.Invalid);
        Assert.NotNull(app.Plugins.Package("com.ntfybar.ack-button"));
    }

    [Fact]
    public async Task PreviewLinksAndButtonsAreInert()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function popup() { return {popup:{title:"Preview",blocks:[{text:"[Details](https://example.org)"}],buttons:[{id:"next",label:"Next"}]}}; }
            """, ["ui"], popup: true));
        var item = app.Message();
        var topic = app.Engine.Config.Topic(item.TopicId)!.Copy();
        topic.Popup.Card = new PluginCard { ProviderId = Id + ".popup" };
        topic.Alerts[AlertBand.Key(item.Priority)] = new(AlertShow.Popup, 0);
        var preview = await app.Engine.Dispatcher.PlanCard(item, topic, app.Engine.Config, preview: true);
        var text = Assert.IsType<PopupContent.TextBlock>(Assert.Single(preview!.Content.Blocks));
        Assert.Equal("Details", text.Text);
        Assert.False(text.Markdown);
        Assert.All(preview.Content.Buttons, button => Assert.IsType<PopupAction.Dismiss>(button.Action));
    }

    [Fact]
    public async Task RefusedPublishReturnsFalseToTheScript()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function test(ctx) {
                return !ntfy.publish({topicId:ntfy.topics().find(t => t.label === "Ops").id,message:"demo"});
            }
            """, ["topics.read", "publish"]));
        var config = app.Engine.Config.Clone();
        config.Topic(app.Other.Id)!.Enabled = false;
        app.Engine.UpdateConfig(config);
        Assert.True(await app.Condition(Test, app.Message()));
        Assert.Empty(app.Effects);
    }

    [Fact]
    public void MigrationKeepsRulesForCardsWithoutUiPermission()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("function popup() { return {popup:{title:'Demo'}}; }", ["ui"], popup: true);
        app.Plugins.Consent(package);
        app.Plugins.SetPermission(app.Plugins.Package(Id)!, "ui", false);
        Assert.DoesNotContain(app.Plugins.Cards, card => card.Id == Id + ".popup");
    }

    [Fact]
    public async Task PopupButtonsDistinguishFailureCloseAndReplacement()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function popup() {
              return {popup:{title:'Demo',buttons:[{id:'close',label:'Close'},{id:'next',label:'Next'},{id:'fail',label:'Fail'}]}};
            }
            function onPopupAction(ctx, id) {
              if (id === 'close') return {close:true};
              if (id === 'next') return {popup:{title:'Next'}};
              throw new Error('example');
            }
            """, ["ui"], popup: true));
        var item = app.Message();
        var content = await app.Popup(Id + ".popup", item);
        var context = new ProviderContext(item, app.Engine.Config.Topic(item.TopicId)!, app.Engine.Config);
        var replaced = await app.Plugins.RunPopupAction(content, "next", context, CancellationToken.None);
        Assert.Equal(PluginButtonOutcome.Replace, replaced.Outcome);
        Assert.Equal(content.Key, replaced.Content!.Key);
        Assert.Equal(PluginButtonOutcome.Close, (await app.Plugins.RunPopupAction(content, "close", context, CancellationToken.None)).Outcome);
        Assert.Equal(PluginButtonOutcome.Failed, (await app.Plugins.RunPopupAction(content, "fail", context, CancellationToken.None)).Outcome);
        Assert.Equal(PluginButtonOutcome.Failed, (await app.Plugins.RunPopupAction(content, "missing", context, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task APluginGetsFalseAtItsPublishRateLimit()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("""
            function test(ctx) { return ntfy.publish({topicId:ctx.topic.id,message:'demo'}); }
            """, ["publish"]));
        var item = app.Message();
        for (var i = 0; i < 10; i++) Assert.True(await app.Condition(Test, item));
        Assert.False(await app.Condition(Test, item));
        Assert.Equal(10, app.Published.Count);
    }

    [Fact]
    public void StartupKeepsTheLegacyRuleWhenTheCardHookIsMissing()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Consent(app.Local("function test() { return true; }", ["ui"], popup: true));
        var config = app.Engine.Config.Clone();
        config.SchemaVersion = 1;
        app.Engine.UpdateConfig(config);
        app.Engine.UpdateRules(new()
        {
            Rules = [new Rule("Example")
            {
                TopicIds = [app.Topic.Id], SkipTopicDefaults = true,
                Conditions = [new("builtin.priority", PluginIntegrationTests.Params(("op", ">="), ("value", 4)))],
                Actions = [new(Id + ".popup")],
            }],
        });
        app.Engine.Stop();
        Assert.True(app.Engine.Start());
        Assert.Single(app.Engine.Rules.Rules);
        Assert.Null(app.Engine.Config.Topic(app.Topic.Id)!.Popup.Card);
    }

    [Fact]
    public async Task RevokingAnotherPackageKeepsTheCurrentWorkersGlobals()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Local("var count = 0; function test() { return ++count === 1; }", []);
        const string other = "com.example.other";
        app.LocalPackage(other, "function test() { return ntfy.copy('demo'); }", ["clipboard.write"]);
        app.Allow(Id, other);
        Assert.True(await app.Condition(Test, app.Message()));
        Assert.True(await app.Condition(other + ".test", app.Message()));
        Assert.Equal(2, app.Starts);
        app.Plugins.SetPermission(app.Plugins.Package(other)!, "clipboard.write", false);
        Assert.False(await app.Condition(Test, app.Message()));
        Assert.Equal(2, app.Starts);
    }

    private static void EditManifest(PluginPackage package, Action<JsonNode> edit)
    {
        var path = Path.Combine(package.Folder, "plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        edit(manifest);
        File.WriteAllText(path, manifest.ToJsonString());
    }
}
