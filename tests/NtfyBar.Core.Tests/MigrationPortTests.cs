using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class MigrationPortTests
{
    private static Rule Band(TopicConfig topic, string name = "high", string comparison = ">=", int value = 4,
        int? timeout = 0, string position = "topRight") => new(name)
    {
        TopicIds = [topic.Id], SkipTopicDefaults = true,
        Conditions = [CoreCases.Step("priority", ("op", comparison), ("value", value))],
        Actions = [CoreCases.Step("popup", ("timeoutSec", timeout), ("position", position)), CoreCases.Step("playSound", ("name", "SystemHand"))],
    };

    private static void Legacy(TopicConfig topic, bool popup = false, int timeout = 20) =>
        topic.Alerts = AlertBand.Expand(true, new PopupSettings { Enabled = popup, TimeoutSec = timeout }, null);

    /// <summary>The app-wide Send Clipboard shortcut of the test versions goes to the topic it sent to, once, and nobody loses one in silence.</summary>
    [Theory]
    [InlineData("the last topic", "Ctrl+Alt+Shift+C", null)]
    [InlineData("the only topic", "Ctrl+Alt+Shift+C", null)]
    [InlineData("no topic yet", null, "Ctrl+Alt+Shift+C")]
    [InlineData("the last topic is off", null, "Ctrl+Alt+Shift+C")]
    [InlineData("the topic has another", "Ctrl+Alt+S", "Ctrl+Alt+Shift+C")]
    [InlineData("a topic has the same", null, null)]
    [InlineData("not a shortcut", null, null)]
    [InlineData("no topics", null, null)]
    public void TheOldSendShortcutMovesToItsTopic(string setup, string? moved, string? unplaced)
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        config.Publish = new() { Hotkey = "ctrl+shift+alt+c", LastTopicId = topic.Id };
        switch (setup)
        {
            case "the only topic": (config.Publish.LastTopicId, other.Enabled) = (null, false); break;
            case "no topic yet": config.Publish.LastTopicId = null; break;
            case "the last topic is off":
                topic.Enabled = false;
                config.Topics.Add(new() { ServerId = topic.ServerId, Topic = "third-topic", Label = "Third" });
                break;
            case "the topic has another": topic.SendClipboardHotkey = "Ctrl+Alt+S"; break;
            case "a topic has the same": other.CopyLatestHotkey = "Ctrl+Alt+Shift+C"; break;
            case "not a shortcut": config.Publish.Hotkey = ""; break;
            case "no topics": config.Topics.Clear(); break;
        }
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);

        for (var start = 1; start <= 2; start++)
        {
            using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
            Assert.True(engine.Start());
            Assert.Equal(start == 1 && unplaced is not null, engine.SendShortcutUnplaced);
            Assert.DoesNotContain("\"hotkey\"", File.ReadAllText(store.ConfigPath));
            foreach (var now in new[] { engine.Config, store.LoadConfig()! })
            {
                Assert.Equal((null, unplaced), (now.Publish.Hotkey, now.Publish.UnplacedHotkey));
                Assert.Equal(moved, now.Topic(topic.Id)?.SendClipboardHotkey);
                Assert.All(now.Topics, t => Assert.True(t.Id == topic.Id || t.SendClipboardHotkey is null));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldSettingsFilePutBackWhileTheAppRunsMovesItsShortcutToo(bool saveFirst)
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        config.Publish = new() { Hotkey = "Ctrl+Alt+Shift+C", LastTopicId = topic.Id };
        store.SaveConfig(config);
        if (saveFirst) engine.UpdateConfig(c => c.Publish.LastTopicId = other.Id); // Before the app noticed the file.
        else Assert.True(engine.ReloadFromDisk());
        Assert.Equal("Ctrl+Alt+Shift+C", engine.Config.Topic(topic.Id)!.SendClipboardHotkey);
        Assert.DoesNotContain("\"hotkey\"", File.ReadAllText(store.ConfigPath));
    }

    /// <summary>Windows can refuse to decrypt for a while. Saving then would replace the sign-in by nothing.</summary>
    [Fact]
    public void MovingTheShortcutDoesNotCostASignInThatCannotBeRead()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        config.Servers[0].Auth = ServerAuth.WithBasic("someone", "example-saved");
        config.Publish = new() { Hotkey = "Ctrl+Alt+Shift+C", LastTopicId = topic.Id };
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);
        var before = File.ReadAllBytes(store.ConfigPath);
        using (var engine = new Engine(new ConfigStore(dir.Path, new SettingsRecoveryTests.ProtectOnly()), handler: new FakeNtfy().Handler, clock: () => CoreCases.Now))
        {
            Assert.True(engine.Start());
            Assert.Equal("Ctrl+Alt+Shift+C", engine.Config.Topic(topic.Id)!.SendClipboardHotkey);
        }
        Assert.Equal(before, File.ReadAllBytes(store.ConfigPath));
        Assert.Equal("example-saved", store.LoadConfig()!.Servers[0].Auth.Pass);
    }

    [Fact]
    public void MigratesOnlyEquivalentPlansAndNarrowsMultiTopicRules()
    {
        var (config, topic, other) = CoreCases.Setup();
        Legacy(topic);
        Legacy(other);
        topic.CopyToClipboard = true;
        var rule = Band(topic);
        rule.TopicIds.Add(other.Id);
        var rules = new RulesFile { Rules = [rule] };
        var migrated = Migration.ToV2(config, rules);
        Assert.Equal([topic.Id], Assert.Single(migrated.Rules.Rules).TopicIds);
        Assert.Equal(["absorbed rule 'high' into Other", "rule 'high' kept for 1 topic(s)"], migrated.Notes);
        Assert.Equal(new AlertBand(AlertShow.Popup, 0, "SystemHand"), migrated.Config.Topic(other.Id)!.Band(4));
        Assert.Equal((TopicConfig.PlanShape.Important, (int?)4), migrated.Config.Topic(other.Id)!.Plan);
        Assert.True(migrated.Config.Topic(topic.Id)!.CopyToClipboard);
        Assert.Equal(2, rule.TopicIds.Count);

        foreach (var original in config.Topics)
        {
            for (var priority = 1; priority <= 5; priority++)
            {
                var message = CoreCases.Item(original, priority: priority);
                var before = new MessageDispatcher(new RuleEngine(rules.Rules)).Handle(message, config, CoreCases.Now);
                var after = new MessageDispatcher(new RuleEngine(migrated.Rules.Rules)).Handle(message, migrated.Config, CoreCases.Now);
                Assert.Equal(before.Select(Semantics), after.Select(Semantics));
            }
        }
        Assert.Empty(Migration.ToV2(migrated.Config, migrated.Rules).Notes);
    }

    private static string Semantics(Effect effect) => effect is Effect.Popup(var request)
        ? $"{request.Settings.Position}/{request.Settings.Level}/{request.Settings.TimeoutSec}" : effect.GetType().Name;

    [Theory]
    [InlineData("additive")]
    [InlineData("non-priority")]
    [InlineData("disabled")]
    [InlineData("extra-button")]
    [InlineData("unknown-topic")]
    [InlineData("overlap")]
    [InlineData("conflicting-styles")]
    [InlineData("topic-style")]
    [InlineData("unknown-urgent-sticky")]
    [InlineData("plugin-card")]
    [InlineData("interfering-rule")]
    public void LeavesRulesThatCannotBeExpressedAsBands(string variant)
    {
        var (config, topic, _) = CoreCases.Setup();
        Legacy(topic);
        var rule = Band(topic);
        var rules = new RulesFile { Rules = [rule] };
        switch (variant)
        {
            case "additive": rule.SkipTopicDefaults = false; break;
            case "non-priority": rule.Conditions.Add(CoreCases.Step("hasClick")); break;
            case "disabled": rule.Enabled = false; break;
            case "extra-button": rule.Actions[0] = CoreCases.Step("popup", ("buttonLabel", "Docs"), ("buttonURL", "https://example.com/{id}")); break;
            case "unknown-topic": rule.TopicIds.Add(Guid.NewGuid()); break;
            case "overlap": rules.Rules.Add(Band(topic, "second", value: 3)); break;
            case "conflicting-styles": rules.Rules.Add(Band(topic, "second", "<=", 3, 10, "topCenter")); break;
            case "topic-style": Legacy(topic, popup: true); break;
            case "unknown-urgent-sticky": Legacy(topic, timeout: 0); rules.Rules[0] = Band(topic, value: 1, timeout: 10); break;
            case "plugin-card": rule.Actions = [new RuleStep("example.card")]; break;
            case "interfering-rule":
                rules.Rules.Add(new Rule("mute") { Conditions = [CoreCases.Step("hasTag", ("tag", "maccyplus"))], Actions = [CoreCases.Step("ignore")] });
                break;
        }

        var migrated = Migration.ToV2(config, rules);
        Assert.Equal(rules.Rules.Select(r => r.Id), migrated.Rules.Rules.Select(r => r.Id));
        Assert.Empty(migrated.Notes);
    }

    [Fact]
    public void FullCoverageClearsUnreachableFlagsAndCompatibleTopicPopupMigrates()
    {
        var (config, topic, other) = CoreCases.Setup();
        Legacy(topic);
        Legacy(other, popup: true);
        topic.CopyToClipboard = topic.DownloadAttachments = topic.CopyAttachment = true;
        topic.Command = new("echo hi");
        var low = Band(topic, "low", "<=", 3);
        low.Actions = [CoreCases.Step("notify")];
        var migrated = Migration.ToV2(config, new RulesFile { Rules = [Band(topic), low, Band(other, position: "topCenter")] });
        Assert.Empty(migrated.Rules.Rules);
        var t = migrated.Config.Topic(topic.Id)!;
        Assert.False(t.CopyToClipboard || t.DownloadAttachments || t.CopyAttachment);
        Assert.Null(t.Command);
        Assert.Contains("Builds: copyToClipboard was never reached; set to false", migrated.Notes);
        Assert.Equal(new AlertBand(AlertShow.Notification, 20), t.Band(2));
        Assert.Equal(AlertShow.Both, migrated.Config.Topic(other.Id)!.Band(3).Show);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EngineUpgradesLegacyFilesOnceAndBacksUpOnlyWhenFolding(bool legacy, bool hasRule)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        if (legacy)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.ConfigPath))!.AsObject();
            node.Remove("schemaVersion");
            var t = node["topics"]![0]!.AsObject();
            t.Remove("alerts");
            t["notify"] = true;
            File.WriteAllText(store.ConfigPath, node.ToJsonString());
        }
        if (hasRule) store.SaveRules(new RulesFile { Rules = [Band(topic)] });
        var original = File.ReadAllText(store.ConfigPath);
        var ruleText = hasRule ? File.ReadAllText(store.RulesPath) : null;
        using (var engine = new Engine(store, handler: new FakeNtfy().Handler))
        {
            Assert.True(engine.Start());
            Assert.Equal(2, engine.Config.SchemaVersion);
            Assert.Equal(legacy && hasRule ? 1 : 0, engine.MigrationNotes.Count);
            Assert.Equal(!legacy && hasRule ? 1 : 0, engine.Rules.Rules.Count);
        }
        Assert.Equal(2, store.LoadConfig()!.SchemaVersion);
        Assert.Equal(legacy && hasRule, File.Exists(store.BackupPath(store.ConfigPath)));
        if (legacy && hasRule)
        {
            Assert.Equal(original, File.ReadAllText(store.BackupPath(store.ConfigPath)));
            Assert.Equal(ruleText, File.ReadAllText(store.BackupPath(store.RulesPath)));
            Assert.Equal(new AlertBand(AlertShow.Popup, 0, "SystemHand"), store.LoadConfig()!.Topic(topic.Id)!.Band(5));
        }
        if (!hasRule) Assert.False(File.Exists(store.RulesPath));
        var after = File.ReadAllText(store.ConfigPath);
        using var again = new Engine(store, handler: new FakeNtfy().Handler);
        again.Start();
        Assert.Empty(again.MigrationNotes);
        Assert.Equal(after, File.ReadAllText(store.ConfigPath));
    }
}
