using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class RuleRegexReviewTests
{
    [Fact]
    public async Task SlowRegexesAndPluginsLeaveLaterRulesAlone()
    {
        var config = new AppConfig();
        var topic = new TopicConfig();
        var words = new string('a', 4000) + "!z";
        var message = new RecentItem(new(topic.ServerId, topic,
            new() { Id = "long", Event = "message", Time = 1, Title = words, Message = words, Priority = 3 }, ClipKind.Text, Handling.Live, false, DateTimeOffset.UtcNow));
        var registry = new ProviderRegistry();
        var pluginActions = 0;
        registry.RegisterPluginCondition(new("example.slow", ProviderKind.Condition, "Slow", ""), async (_, _, token) =>
        {
            await Task.Delay(110, token);
            return true;
        });
        registry.RegisterPluginAction(new("example.action", ProviderKind.Action, "Slow", ""), async (_, _, token) =>
        {
            await Task.Delay(110, token);
            pluginActions++;
            return new();
        });
        RuleStep Step(string id, string key, object value) => new(id, new() { [key] = JsonSerializer.SerializeToElement(value) });
        var regex = new Rule("Slow regexes")
        {
            MatchMode = MatchMode.Any,
            Conditions = [.. Enumerable.Range(1, 4).Select(i => Step("builtin.titleRegex", "pattern", $@"^(a+)+\1z$(?#{i})"))],
            Actions = [new("builtin.notify")]
        };
        var plugin = new Rule("Plugin") { Conditions = [new("example.slow")], Actions = [new("example.action")] };
        var plan = new Rule("Skip") { Conditions = [Step("builtin.priority", "value", 3)], Actions = [new("builtin.ignore")] };
        var sound = new Rule("Sound") { Conditions = [Step("builtin.priority", "value", 3)], Actions = [Step("builtin.playSound", "name", "SystemHand")] };
        var engine = new RuleEngine([regex, plugin, plan, sound], registry);
        for (var i = 0; i < 3; i++)
        {
            var result = await engine.EvaluateAsync(message, topic, config, CancellationToken.None, engine.Rules, null, null);
            Assert.True(result.SkipTopicDefaults);
            Assert.Contains(result.Effects, effect => effect is Effect.PlaySound);
        }
        Assert.Equal(3, pluginActions);
        var limited = Assert.Single(regex.Conditions.Take(1)).Params["pattern"].GetString()!;
        // A pattern that timed out on three messages still works on a later message.
        var shortMessage = new RecentItem(new(topic.ServerId, topic, new() { Id = "short", Event = "message", Time = 2, Title = "aaz" }, ClipKind.Text, Handling.Live, false, DateTimeOffset.UtcNow));
        var probe = new Rule("Probe") { Conditions = [Step("builtin.titleRegex", "pattern", limited)], Actions = [new("builtin.ignore")] };
        engine.Rules = [probe];
        Assert.True(engine.Evaluate(shortMessage, topic, config).SkipTopicDefaults);
    }
}
