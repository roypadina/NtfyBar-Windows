using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class NoticeDecisionTests
{
    private static readonly DateTimeOffset Now = CoreCases.Now;

    [Fact]
    public void DecisionsPreserveEffectsAndCatchUpCounters()
    {
        var (config, topic, _) = CoreCases.Setup();
        topic.Alerts["3"] = new(AlertShow.Both);
        var message = CoreCases.Item(topic);
        var missed = CoreCases.Item(topic, handling: Handling.Missed);
        var sent = CoreCases.Item(topic, handling: Handling.OwnEcho);
        var missing = CoreCases.Item(new TopicConfig { Topic = "missing-example" });
        Check(message, null, typeof(Effect.Notify), typeof(Effect.Popup));
        Check(missed, "away");
        Check(missing, null);
        Check(sent, null);
        topic.Enabled = false;
        Check(missed, null);
        topic.Enabled = true;
        topic.ProcessMissed = true;
        Check(missed, null, typeof(Effect.Notify), typeof(Effect.Popup));
        topic.CopyToClipboard = true;
        topic.Command = new("echo example");
        topic.MutedUntil = Now.AddMinutes(1);
        Check(message, "muted", typeof(Effect.Copy), typeof(Effect.RunCommand));
        config.PausedUntil = Now.AddMinutes(1);
        Check(message, "muted", typeof(Effect.Copy));
        topic.MutedUntil = null;
        Check(message, "paused", typeof(Effect.Copy));
        config.PausedUntil = Now.AddMinutes(-1);
        Check(message, null, typeof(Effect.Notify), typeof(Effect.Popup), typeof(Effect.Copy), typeof(Effect.RunCommand));
        topic.Alerts["3"] = new(AlertShow.Notification);
        Check(message, null, typeof(Effect.Notify), typeof(Effect.Copy), typeof(Effect.RunCommand));
        topic.Alerts["3"] = new(AlertShow.Popup);
        Check(message, null, typeof(Effect.Popup), typeof(Effect.Copy), typeof(Effect.RunCommand));
        topic.Alerts["3"] = new(AlertShow.Nothing, Sound: "Example");
        Check(message, "off", typeof(Effect.PlaySound), typeof(Effect.Copy), typeof(Effect.RunCommand));

        void Check(RecentItem item, string? code, params Type[] effects)
        {
            var dispatch = new MessageDispatcher();
            var compat = new MessageDispatcher();
            var decision = dispatch.Decide(item, config, Now);
            Assert.Equal(code, decision.NotShown);
            Assert.Equal(effects, decision.Effects.Select(effect => effect.GetType()));
            AssertEffects(compat.Handle(item, config, Now), decision.Effects);
            Assert.Equal(compat.FlushCatchUp(config, Now), dispatch.FlushCatchUp(config, Now));
        }
    }

    [Fact]
    public void RulesAndPluginCardsCountOnlyAlertsLeftForTheMessage()
    {
        var (config, topic, _) = CoreCases.Setup();
        topic.Alerts["3"] = new(AlertShow.Both);
        var item = CoreCases.Item(topic, title: "Example");
        var rule = new Rule
        {
            Conditions = [CoreCases.Step("titleContains", ("needle", "Example"))],
            Actions = [CoreCases.Step("copy", ("what", "title"))],
            SkipTopicDefaults = true,
        };
        var dispatch = new MessageDispatcher(new RuleEngine([rule]));
        Assert.Equal("off", dispatch.Decide(item, config, Now).NotShown);
        Assert.IsType<Effect.Copy>(Assert.Single(dispatch.Handle(item, config, Now)));
        var content = PopupContent.ForMessage(new(item, topic.Label, topic.Popup.Settings(20)));
        Assert.Null(dispatch.CompleteDecision(item, config, Now, [new Effect.PluginPopup(content)]).NotShown);
        config.PausedUntil = Now.AddMinutes(1);
        Assert.Equal("paused", dispatch.CompleteDecision(item, config, Now, [new Effect.PluginPopup(content)]).NotShown);
        Assert.Equal("off", dispatch.CompleteDecision(item, config, Now, []).NotShown);
    }

    [Fact]
    public void FloodKeepsCountsAndAnIdAcrossMuteAndPauseUntilSilence()
    {
        var (config, topic, other) = CoreCases.Setup();
        topic.Alerts["3"] = other.Alerts["3"] = new(AlertShow.Both);
        var dispatch = new MessageDispatcher(flood: new(1));
        var compat = new MessageDispatcher(flood: new(1));
        var cases = new (int Offset, bool Muted, bool Paused, string? Code, int Effects)[]
        {
            (0, false, false, null, 2), (1, false, false, "flood", 2), (2, false, false, "flood", 1),
            (3, true, false, "muted", 0), (4, false, true, "paused", 0), (5, true, true, "muted", 0),
            (6, false, false, "flood", 1), (16, false, false, null, 2),
        };
        Guid? burst = null;
        foreach (var (offset, muted, paused, code, effects) in cases)
        {
            var at = Now.AddSeconds(offset);
            topic.MutedUntil = muted ? at.AddSeconds(1) : null;
            config.PausedUntil = paused ? at.AddSeconds(1) : null;
            var item = CoreCases.Item(topic, $"message-{offset}");
            var decision = dispatch.Decide(item, config, at);
            Assert.Equal(code, decision.NotShown);
            Assert.Equal(effects, decision.Effects.Count);
            AssertEffects(compat.Handle(item, config, at), decision.Effects);
            if (offset == 1)
            {
                burst = dispatch.FloodId(topic.Id);
                Assert.NotNull(burst);
                Assert.IsType<Effect.FloodNotification>(decision.Effects[0]);
            }
            Assert.Equal(offset is >= 1 and <= 6 ? burst : null, dispatch.FloodId(topic.Id));
            if (offset == 6) Assert.Equal(6, Assert.IsType<Effect.SummaryPopup>(Assert.Single(decision.Effects)).Count);
            Assert.Null(dispatch.FloodId(other.Id));
        }
        var another = dispatch.Decide(CoreCases.Item(topic), config, Now.AddSeconds(17));
        Assert.Equal("flood", another.NotShown);
        Assert.NotEqual(burst, dispatch.FloodId(topic.Id));
    }

    private static void AssertEffects(IReadOnlyList<Effect> expected, IReadOnlyList<Effect> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i] is Effect.Popup popup)
            {
                var request = Assert.IsType<Effect.Popup>(actual[i]).Request;
                Assert.Same(popup.Request.Message, request.Message);
                Assert.Equal(popup.Request.Label, request.Label);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(popup.Request.Settings),
                    System.Text.Json.JsonSerializer.Serialize(request.Settings));
            }
            else Assert.Equal(expected[i], actual[i]);
        }
    }
}
