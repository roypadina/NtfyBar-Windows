using NtfyBar.Core;
using static NtfyBar.Core.Tests.CoreCases;

namespace NtfyBar.Core.Tests;

public sealed class SettingsRuleRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingAStepKeepsOnlyItsNewProviderParameters(bool changeInDraft)
    {
        var file = new RulesFile { Rules = [new Rule { Actions = [Step("copy")] }] };
        var current = file.Rules[0];
        var draft = file.Clone().Rules[0];
        var original = SettingsMerge.Snapshot(current);
        var replacement = changeInDraft ? draft : current;
        var oldProvider = changeInDraft ? current : draft;
        replacement.Actions[0].ProviderId = "builtin.playSound";
        replacement.Actions[0].Params = Step("playSound", ("name", "Example")).Params;
        oldProvider.Actions[0].Params = Step("copy", ("what", "title")).Params;

        var merged = Rule.FromJson(SettingsMerge.Apply(original, draft, current));
        var action = Assert.Single(merged.Actions);
        Assert.Equal("builtin.playSound", action.ProviderId);
        Assert.Equal("Example", action.Params.String("name"));
        Assert.Single(action.Params);
    }

    [Fact]
    public void ConcurrentStepProviderChoicesConflict()
    {
        var file = new RulesFile { Rules = [new Rule { Conditions = [Step("priority")] }] };
        var current = file.Rules[0];
        var draft = file.Clone().Rules[0];
        var original = SettingsMerge.Snapshot(current);
        draft.Conditions[0].ProviderId = "builtin.titleContains";
        current.Conditions[0].ProviderId = "builtin.hasTag";

        Assert.Contains("provider changed elsewhere", Assert.Throws<IOException>(
            () => SettingsMerge.Apply(original, draft, current)).Message);
    }

    [Fact]
    public void ReplacingAndRemovingACardKeepTheProviderChoiceAtomic()
    {
        var current = new TopicConfig { Popup = new() { Card = new() { ProviderId = "example.first" } } };
        var draft = current.Copy();
        var original = SettingsMerge.Snapshot(current);
        draft.Popup.Card!.ProviderId = "example.second";
        draft.Popup.Card.Params = Step("copy", ("what", "title")).Params;
        current.Popup.Card!.Params = Step("copy", ("template", "external value")).Params;

        var merged = TopicConfig.FromJson(SettingsMerge.Apply(original, draft, current));
        Assert.Equal("example.second", merged.Popup.Card!.ProviderId);
        Assert.Equal("title", merged.Popup.Card.Params.String("what"));
        Assert.Single(merged.Popup.Card.Params);

        current.Popup.Card = null;
        Assert.Throws<IOException>(() => SettingsMerge.Apply(original, draft, current));
    }

    [Fact]
    public void ScopeMergesMembershipAndDropsDeletedTopics()
    {
        var (config, a, b) = Setup();
        var c = new TopicConfig();
        var d = new TopicConfig();
        var deleted = new TopicConfig();
        config.Topics.AddRange([c, d]);
        var file = new RulesFile { Rules = [new Rule { TopicIds = [a.Id, b.Id] }] };
        var current = file.Rules[0];
        var draft = file.Clone().Rules[0];
        var original = SettingsMerge.Snapshot(current);
        draft.TopicIds = [a.Id, c.Id, deleted.Id];
        current.TopicIds = [b.Id, d.Id];

        var merged = Rule.FromJson(SettingsMerge.Apply(original, draft, current, config));
        Assert.Equal(new[] { d.Id, c.Id }, merged.TopicIds);
    }

    [Fact]
    public void ScopeCannotBecomeAnyTopicByMergingTwoRemovals()
    {
        var (config, a, b) = Setup();
        var file = new RulesFile { Rules = [new Rule { TopicIds = [a.Id, b.Id] }] };
        var current = file.Rules[0];
        var draft = file.Clone().Rules[0];
        var original = SettingsMerge.Snapshot(current);
        draft.TopicIds.Remove(a.Id);
        current.TopicIds.Remove(b.Id);
        Assert.Contains("topics changed elsewhere", Assert.Throws<IOException>(
            () => SettingsMerge.Apply(original, draft, current, config)).Message);

        draft.TopicIds.Clear();
        Assert.Empty(Rule.FromJson(SettingsMerge.Apply(original, draft, current, config)).TopicIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenamingARuleKeepsItsStoredScopeWhenTheTopicIsGone(bool removedWhileEditing)
    {
        var (config, _, removed) = Setup();
        config.Topics.Remove(removed);
        var draft = new Rule { TopicIds = removedWhileEditing ? [removed.Id, Guid.NewGuid()] : [removed.Id] };
        var original = SettingsMerge.Snapshot(draft);
        var current = new Rule(draft.Name) { Id = draft.Id, TopicIds = [removed.Id] };
        draft.Name = "Revised";

        var merged = Rule.FromJson(SettingsMerge.Apply(original, draft, current, config));
        Assert.Equal("Revised", merged.Name);
        Assert.Equal([removed.Id], merged.TopicIds);
    }

    [Fact]
    public void TryAsksForTopicsWhenNoneOfTheStoredIdsExist()
    {
        var (config, topic, removed) = Setup();
        config.Topics.Remove(removed);
        var rule = new Rule { Enabled = false, TopicIds = [removed.Id], Conditions = [Step("priority")] };
        var preview = SettingsRules.Try(rule, Item(topic), topic, config, new ProviderRegistry());
        Assert.False(preview.Matched);
        Assert.Equal("Choose the topics this rule should use.", preview.Reason);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("missing topic")]
    [InlineData("missing server")]
    [InlineData("invalid address")]
    public void TryKeepsTheTopicPlanForAnUnavailablePublish(string failure)
    {
        var (config, topic, target) = Setup();
        var otherServer = new ServerConfig { Url = "https://outgoing.example" };
        target.ServerId = otherServer.Id;
        config.Servers.Add(otherServer);
        switch (failure)
        {
            case "off": target.Enabled = false; break;
            case "missing topic": config.Topics.Remove(target); break;
            case "missing server": config.Servers.Remove(otherServer); break;
            case "invalid address": otherServer.Url = "invalid address"; break;
        }
        var rule = new Rule
        {
            SkipTopicDefaults = true, Conditions = [Step("priority")],
            Actions = [Step("publish", ("topicId", target.Id), ("message", "Example"))],
        };
        var preview = SettingsRules.Try(rule, Item(topic), topic, config, new ProviderRegistry());
        Assert.True(preview.Matched);
        Assert.False(preview.SkipTopicPlan);
        var action = Assert.Single(preview.Actions);
        Assert.Empty(action.Effects);
        Assert.NotNull(action.Problem);
    }

    [Fact]
    public void TryCountsWorkingActionsAndSkipsUnavailableSiblings()
    {
        var (config, topic, _) = Setup();
        var registry = new ProviderRegistry();
        var calls = 0;
        registry.RegisterPluginAction(new("example.action", ProviderKind.Action, "Example", "", PackageId: "example"),
            (_, _, _) => { calls++; return ValueTask.FromResult(new ActionOutput([new Effect.Copy("plugin")])); });
        registry.SetPluginProblem("example", "Plugin unavailable");
        var rule = new Rule
        {
            SkipTopicDefaults = true, Conditions = [Step("priority")],
            Actions = [new("example.action"), Step("openClick")],
        };
        var item = Item(topic);
        var preview = SettingsRules.Try(rule, item, topic, config, registry);
        Assert.True(preview.Matched);
        Assert.False(preview.SkipTopicPlan);
        Assert.Equal("Plugin unavailable", preview.Actions[0].Problem);

        rule.Actions.Add(Step("copy"));
        preview = SettingsRules.Try(rule, item, topic, config, registry);
        Assert.True(preview.SkipTopicPlan);
        Assert.IsType<Effect.Copy>(Assert.Single(preview.Actions.SelectMany(action => action.Effects)));

        registry.RegisterPluginAction(new("example.action", ProviderKind.Action, "Example", "", PackageId: "example"),
            (_, _, _) => { calls++; return ValueTask.FromResult(new ActionOutput([new Effect.Copy("plugin")])); });
        Assert.Equal("Preview unavailable.", SettingsRules.Try(rule, item, topic, config, registry).Actions[0].Problem);
        Assert.Equal(0, calls);
    }
}
