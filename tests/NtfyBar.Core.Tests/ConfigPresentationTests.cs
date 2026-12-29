using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class ConfigPresentationTests
{
    [Fact]
    public void SchemaFallsBackPerFieldAndKeepsUnknownFields()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path, new XorProtector());
        File.WriteAllText(store.ConfigPath, """
            {
              "appFuture":{"nested":[1,true]}, "launchAtLogin":"bad", "publish":{"hotkey":"Win+F5","future":1},
              "servers":[{"id":"3c9cf849-b38c-4576-a308-851204075503","url":"https://ntfy.example"}],
              "topics":[{"id":"7af4a61e-3425-451c-a34e-17b6f8f41a34","serverId":"3c9cf849-b38c-4576-a308-851204075503","topic":"example-topic","label":"Builds","enabled":"no","inPanel":false,"copyLatestHotkey":42,"runLatestHotkey":"banana",
                "retention":{"count":-3,"days":"bad","future":2},"command":{"command":"echo test","timeoutSec":0,"notifyOnFailure":false,"future":true},
                "alerts":{"4":{"show":"popup","timeoutSec":0,"sound":"SystemHand","future":"kept"},"5":{"show":17,"sound":""},"extra":[12]},
                "popup":{"level":"overFullScreen","position":0,"showCopy":false,"card":{"providerId":"example.card","params":{"n":2}},"future":3},
                "futureTopic":true}],
              "quietHours":{"start":"21:00","end":9,"maxPriority":0},"groupRows":"alwaysExpanded","bellOpens":"menu",
              "alertStyles":{"low":"capsule","high":"classic","default":"island","other":42},
              "plugins":{"grants":{"example":{"permissions":["popup"],"source":"local","extra":2}},"future":3}
            }
            """);
        var config = store.LoadConfig()!;
        var topic = Assert.Single(config.Topics);
        Assert.Equal(1, config.SchemaVersion);
        Assert.True(config.LaunchAtLogin);
        Assert.Equal(("Win+F5", GroupRows.AlwaysExpanded, BellOpens.Menu, BellOpens.Panel),
            (topic.SendClipboardHotkey, config.GroupRows, config.BellOpens, config.OpenBell(true)));
        Assert.Equal((true, false, "Builds", null, "banana"), (topic.Enabled, topic.InPanel, topic.Label, topic.CopyLatestHotkey, topic.RunLatestHotkey));
        Assert.Equal((1, 30, 1, false), (topic.Retention.Count, topic.Retention.Days, topic.Command!.TimeoutSec, topic.Command.NotifyOnFailure));
        Assert.Equal((AlertShow.Popup, 0, "SystemHand"), (topic.Band(4).Show, topic.Band(4).TimeoutSec, topic.Band(4).Sound));
        Assert.Equal(new AlertBand(), topic.Band(5));
        Assert.Equal(5, topic.Alerts.Count);
        Assert.Equal((PopupLevel.OverFullScreen, PopupPosition.TopCenter, false), (topic.Popup.Level, topic.Popup.Position, topic.Popup.ShowCopy));
        Assert.Equal("example.card", topic.Popup.Card!.ProviderId);
        Assert.Equal(("21:00", "09:00", 1), (config.QuietHours.Start, config.QuietHours.End, config.QuietHours.MaxPriority));
        Assert.Equal((AlertStyle.Capsule, AlertStyle.Island, AlertStyle.Hairline, AlertStyle.Hairline),
            (config.AlertStyleFor(PopupUrgency.Low), config.AlertStyleFor(PopupUrgency.Normal), config.AlertStyleFor(PopupUrgency.High), config.AlertStyleFor(PopupUrgency.Urgent)));
        Assert.Equal(["popup"], config.Plugins.Grants["example"].Consented);

        store.SaveConfig(config.Clone());
        using var json = JsonDocument.Parse(File.ReadAllText(store.ConfigPath));
        var root = json.RootElement;
        var saved = root.GetProperty("topics")[0];
        Assert.True(root.GetProperty("appFuture").GetProperty("nested")[1].GetBoolean());
        Assert.Equal(1, root.GetProperty("publish").GetProperty("future").GetInt32());
        Assert.Equal(2, saved.GetProperty("retention").GetProperty("future").GetInt32());
        Assert.Equal(3, saved.GetProperty("popup").GetProperty("future").GetInt32());
        Assert.True(saved.GetProperty("command").GetProperty("future").GetBoolean());
        Assert.True(saved.GetProperty("futureTopic").GetBoolean());
        Assert.Equal("kept", saved.GetProperty("alerts").GetProperty("4").GetProperty("future").GetString());
        Assert.Equal(2, root.GetProperty("plugins").GetProperty("grants").GetProperty("example").GetProperty("extra").GetInt32());
        Assert.Equal(42, root.GetProperty("alertStyles").GetProperty("other").GetInt32());
        Assert.Equal(12, saved.GetProperty("alerts").GetProperty("extra")[0].GetInt32());
        Assert.Equal("alwaysExpanded", root.GetProperty("groupRows").GetString());
        Assert.False(saved.TryGetProperty("notify", out _));
        Assert.False(saved.TryGetProperty("copyLatestHotkey", out _));
    }

    [Theory]
    [InlineData(true, true, null, AlertShow.Both, "SystemHand", "SystemExclamation")]
    [InlineData(false, true, "SystemAsterisk", AlertShow.Popup, "SystemAsterisk", "SystemAsterisk")]
    [InlineData(true, false, null, AlertShow.Notification, null, null)]
    [InlineData(false, false, "", AlertShow.Nothing, null, null)]
    public void LegacyTopicExpandsItsFiveBands(bool notify, bool popup, string? soundOverride, AlertShow show, string? urgent, string? high)
    {
        var topic = TopicConfig.FromJson(JsonSerializer.SerializeToElement(new
        {
            label = "Builds", notify, soundOverride, popup = new { enabled = popup, timeoutSec = 12, position = "topRight" },
        }));
        Assert.Equal(5, topic.Alerts.Count);
        Assert.All(topic.Alerts.Values, b => Assert.Equal(show, b.Show));
        Assert.Equal((0, 12, urgent, high), (topic.Band(5).TimeoutSec, topic.Band(4).TimeoutSec, topic.Band(5).Sound, topic.Band(4).Sound));
        Assert.Equal(PopupPosition.TopRight, topic.Popup.Position);
        Assert.Equal(notify, topic.Notify);
        topic.Notify = !notify;
        Assert.Equal(!notify, topic.Notify);
        Assert.Equal(popup, topic.PopsUpSomewhere);
    }

    [Fact]
    public void PlanShapeAndQuietHourBoundaries()
    {
        var (_, topic, _) = CoreCases.Setup();
        topic.Alerts["5"] = new(AlertShow.Notification, 0);
        Assert.Equal((TopicConfig.PlanShape.Same, (int?)null), topic.Plan);
        topic.Alerts["5"] = new(AlertShow.Popup, 0);
        Assert.Equal((TopicConfig.PlanShape.Important, (int?)5), topic.Plan);
        topic.Alerts["4"] = topic.Alerts["5"];
        Assert.Equal((TopicConfig.PlanShape.Important, (int?)4), topic.Plan);
        topic.Alerts["4"] = new(AlertShow.Nothing, 8, "SystemHand");
        Assert.Equal((TopicConfig.PlanShape.Custom, (int?)null), topic.Plan);
        Assert.Equal(new AlertBand(AlertShow.Nothing, 0, "SystemHand"), topic.Band(4).Effective);
        var quiet = new QuietHours();
        var day = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(5, quiet.Cap(5, day.AddHours(19).AddMinutes(59), TimeZoneInfo.Utc));
        Assert.Equal(4, quiet.Cap(5, day.AddHours(20), TimeZoneInfo.Utc));
        Assert.Equal(4, quiet.Cap(5, day.AddHours(8.5), TimeZoneInfo.Utc));
        Assert.Equal(5, quiet.Cap(5, day.AddHours(9), TimeZoneInfo.Utc));
        Assert.Equal(2, quiet.Cap(2, day, TimeZoneInfo.Utc));
        quiet.End = quiet.Start;
        Assert.Equal(5, quiet.Cap(5, day, TimeZoneInfo.Utc));
        quiet.Start = "garbage";
        Assert.False(quiet.Contains(day, TimeZoneInfo.Utc));
    }

    [Fact]
    public void RulesRoundTripAndRemovingOneTopicCannotWidenTheRule()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var (_, topic, other) = CoreCases.Setup();
        File.WriteAllText(store.RulesPath, $$$"""
            {"future":true,"rules":[
              {"name":"half","matchMode":"sometimes","topicIds":["{{{topic.Id}}}"],"conditions":[{"providerId":"builtin.hasClick","newField":17}],
               "actions":[{"providerId":"builtin.runShortcut","params":{"name":"Example"}}]},
              {"topicIds":["{{{topic.Id}}}","{{{other.Id}}}"],"matchMode":"any","skipTopicDefaults":true},
              {"name":"global"}]}
            """);
        var rules = store.LoadRules()!;
        Assert.Equal(1, rules.SchemaVersion);
        Assert.Equal(MatchMode.All, rules.Rules[0].MatchMode);
        Assert.Single(rules.Rules[0].Conditions);
        Assert.True(RulesFile.DetachTopic(topic.Id, rules.Rules));
        Assert.False(rules.Rules[0].Enabled);
        Assert.Equal([other.Id], rules.Rules[1].TopicIds);
        Assert.True(rules.Rules[1].Enabled);
        Assert.True(rules.Rules[2].Enabled);
        store.SaveRules(rules);
        var back = store.LoadRules()!;
        Assert.Equal("Example", Assert.Single(back.Rules[0].Actions).Params.String("name"));
        Assert.True(back.Extra!["future"].GetBoolean());
        Assert.Equal(17, back.Rules[0].Conditions[0].Extra!["newField"].GetInt32());
    }

    [Fact]
    public void HotkeyPlanTakesTheFirstEnabledBindingAndUsesTheNewestMessageByServerTime()
    {
        var (config, topic, other) = CoreCases.Setup();
        Assert.True(HotkeySpec.TryParse(" Shift + Command + Option + Control + S ", out var mods, out var key));
        Assert.Equal((HotkeySpec.Control | HotkeySpec.Alt | HotkeySpec.Shift | HotkeySpec.Win, (uint)'S'), (mods, key));
        Assert.True(Hotkey.TryParse("alt+f5", out var keyValue));
        Assert.Equal("Alt+F5", keyValue.Text);
        foreach (var bad in new[] { "", "s", "shift+s", "ctrl+", "ctrl+ss", "hyper+s", "ctrl+opt", "ctrl+s+x", "ctrl++s", "ctrl+;" })
            Assert.False(HotkeySpec.TryParse(bad, out _, out _));
        topic.CopyLatestHotkey = "Ctrl+Alt+Shift+Win+S";
        topic.RunLatestHotkey = "Ctrl+Win+C";
        other.CopyLatestHotkey = "cmd+opt+ctrl+shift+S";
        other.RunLatestHotkey = "nope";
        other.SendClipboardHotkey = "Win+V";
        config.Topics.Add(new TopicConfig { Enabled = false, CopyLatestHotkey = topic.CopyLatestHotkey });
        var plan = new HotkeyPlan(config.Clone());
        Assert.Equal([new HotkeySlot(topic.Id, HotkeyAction.CopyLatest), new HotkeySlot(other.Id, HotkeyAction.SendClipboard)], plan.Bindings.Select(b => b.Slot));
        Assert.Equal(3, plan.Problems.Count);
        Assert.Equal("Add a command to run.", plan.Problems[new(topic.Id, HotkeyAction.RunLatest)]);
        Assert.Contains("already used for Copy latest message in Builds", plan.Problems[new(other.Id, HotkeyAction.CopyLatest)]);
        topic.CopyLatestHotkey = null;
        Assert.Contains(new HotkeyPlan(config).Bindings, b => b.Slot == new HotkeySlot(other.Id, HotkeyAction.CopyLatest));

        var history = new RecentList();
        Assert.Equal(new HotkeyActions.Outcome(null, "No messages yet in Builds"), HotkeyActions.CopyOutcome(null, "Builds"));
        history.Insert(CoreCases.Item(topic, "new", "Code 481516", "+972 50", time: 300));
        history.Insert(CoreCases.Item(topic, "old", "Code 111111", "Bank", time: 100));
        history.Insert(CoreCases.Item(other, "x", time: 900));
        Assert.Equal(new HotkeyActions.Outcome("Code 481516", "Copied: +972 50"), HotkeyActions.CopyOutcome(history.Recent(topic.Id, 1)[0], "Builds"));
        Assert.Equal(new HotkeyActions.Outcome("Only a title", "Copied: Only a title"),
            HotkeyActions.CopyOutcome(CoreCases.Item(topic, body: "", title: "Only a title"), "L"));
        Assert.Equal(new HotkeyActions.Outcome("Code 1234", "Copied: L"), HotkeyActions.CopyOutcome(CoreCases.Item(topic, body: "Code 1234"), "L"));
        Assert.Equal(new HotkeyActions.Outcome(null, "Nothing to copy in L"), HotkeyActions.CopyOutcome(CoreCases.Item(topic, body: ""), "L"));
        Assert.Equal(new HotkeyActions.Outcome("481516", "Copied (6 characters)"), HotkeyActions.CommandOutcome(new(0, false, "481516\n", "")));
        Assert.Equal(new HotkeyActions.Outcome(null, "no digits in message"), HotkeyActions.CommandOutcome(new(1, false, "", "\n  no digits in message \nsecond line")));
        Assert.Equal(new HotkeyActions.Outcome(null, "No code found"), HotkeyActions.CommandOutcome(new(2, false, "partial", "")));
        Assert.Equal(new HotkeyActions.Outcome(null, "The command timed out"), HotkeyActions.CommandOutcome(new(15, true, "", "")));
    }
}
