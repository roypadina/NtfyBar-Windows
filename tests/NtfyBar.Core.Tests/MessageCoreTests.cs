using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

internal static class CoreCases
{
    public static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    public static readonly long T = Now.ToUnixTimeSeconds();

    public static (AppConfig Config, TopicConfig Topic, TopicConfig Other) Setup()
    {
        var config = new AppConfig();
        config.Servers[0].Url = "https://ntfy.example";
        var topic = new TopicConfig { ServerId = config.Servers[0].Id, Topic = "example-topic", Label = "Builds" };
        var other = new TopicConfig { ServerId = topic.ServerId, Topic = "other-topic", Label = "Other" };
        config.Topics = [topic, other];
        return (config, topic, other);
    }

    public static RecentItem Item(TopicConfig topic, string id = "abc", string body = "body text", string? title = null, int priority = 3,
        long? time = null, Handling handling = Handling.Live, ClipKind kind = ClipKind.Text, NtfyAttachment? attachment = null, string? click = null,
        string[]? tags = null, NtfyAction[]? actions = null, string? contentType = null) =>
        new(new IncomingMessage(topic.ServerId, topic, Msg.Make(id, time ?? T, body, attachment, tags ?? []) with
        {
            Topic = topic.Topic, Title = title, Priority = priority, Click = click, Actions = actions ?? [], ContentType = contentType,
            RawJson = """{ "custom": 42 }""",
        }, kind, handling, handling == Handling.Missed, Now));

    public static RuleStep Step(string name, params (string Key, object? Value)[] parameters) =>
        new("builtin." + name, parameters.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)));
}

public class RuleDispatcherTests
{
    private readonly (AppConfig Config, TopicConfig Topic, TopicConfig Other) _setup = CoreCases.Setup();

    private RuleOutcome Run(RecentItem item, params Rule[] rules) =>
        new RuleEngine(rules).Evaluate(item, _setup.Topic, _setup.Config);

    [Fact]
    public void RulesMatchAnyOrAllRespectScopeAndRunInOrder()
    {
        var item = CoreCases.Item(_setup.Topic, title: "Disk full", priority: 5);
        var rule = new Rule
        {
            Conditions = [CoreCases.Step("titleContains", ("needle", "disk")), CoreCases.Step("priority", ("op", "<="), ("value", 2))],
            Actions = [CoreCases.Step("copy", ("what", "title"))],
        };
        Assert.Empty(Run(item, rule).Effects);
        rule.MatchMode = MatchMode.Any;
        Assert.Equal(new Effect.Copy("Disk full"), Assert.Single(Run(item, rule).Effects));
        rule.Enabled = false;
        Assert.Empty(Run(item, rule).Effects);
        rule.Enabled = true;
        rule.TopicIds = [_setup.Other.Id];
        Assert.Empty(Run(item, rule).Effects);
        rule.TopicIds = [_setup.Topic.Id];
        var other = new Rule { Conditions = [CoreCases.Step("priority")], Actions = [CoreCases.Step("copy")] };
        Assert.Equal<Effect>([new Effect.Copy("Disk full"), new Effect.Copy("body text")], Run(item, rule, other).Effects);
        rule.Conditions.Clear();
        Assert.Empty(Run(item, rule).Effects);
    }

    [Fact]
    public void BrokenProvidersAreIsolated()
    {
        var item = CoreCases.Item(_setup.Topic, title: "x");
        var rule = new Rule
        {
            MatchMode = MatchMode.Any,
            Conditions = [new RuleStep("bad.provider"), CoreCases.Step("titleRegex", ("pattern", "([")), CoreCases.Step("titleContains")],
            Actions = [CoreCases.Step("openURL", ("template", "file:///example.txt")), CoreCases.Step("copy", ("what", "title"))],
        };
        Assert.Empty(Run(item, rule).Effects);
        rule.Conditions.Add(CoreCases.Step("priority"));
        Assert.Equal(new Effect.Copy("x"), Assert.Single(Run(item, rule).Effects));
        Assert.False(SafeRegex.Matches("(a+)+$", new string('a', 8_191) + "!"));
        Assert.True(SafeRegex.Matches(@"^(\w+)\s+\1$", "one one"));
        Assert.False(SafeRegex.Matches("end", new string('x', SafeRegex.MaxText) + "end"));
    }

    [Fact]
    public void BuiltInConditionsUseMacDefaults()
    {
        var item = CoreCases.Item(_setup.Topic, title: "Backup FAILED", priority: 4, body: """{"host":"nas","code":3}""",
            tags: ["Warning", "backup"], click: "https://example.com/x");
        var registry = new ProviderRegistry();
        var context = new ProviderContext(item, _setup.Topic, _setup.Config);
        bool Check(string id, params (string, object?)[] p) => registry.Evaluate("builtin." + id, context, CoreCases.Step(id, p).Params);
        Assert.True(Check("priority", ("op", ">="), ("value", 4)));
        Assert.False(Check("priority", ("op", "=="), ("value", 5)));
        Assert.True(Check("priority", ("op", "<="), ("value", "4")));
        Assert.True(Check("titleContains", ("needle", "failed")));
        Assert.True(Check("titleRegex", ("pattern", "^Backup (OK|FAILED)$")));
        Assert.False(Check("titleRegex", ("pattern", "^OK")));
        Assert.True(Check("messageContains", ("needle", "NAS")));
        Assert.True(Check("messageRegex", ("pattern", @"""code"":\s*3")));
        Assert.True(Check("hasTag", ("tag", "warning")));
        Assert.False(Check("hasTag", ("tag", "skull")));
        Assert.True(Check("hasClick"));
        Assert.False(Check("hasAttachment"));
        Assert.True(Check("isJSON"));
        Assert.False(registry.Evaluate("builtin.isJSON", context with { Message = CoreCases.Item(_setup.Topic, body: "42") }, CoreCases.Step("isJSON").Params));
    }

    [Fact]
    public void BuiltInActionsAndUnavailableShortcut()
    {
        var item = CoreCases.Item(_setup.Topic, title: "Hi & bye", priority: 5, tags: ["a", "b"], click: "https://example.com/c");
        var registry = new ProviderRegistry();
        var context = new ProviderContext(item, _setup.Topic, _setup.Config);
        ActionOutput Act(string id, params (string, object?)[] args) => registry.Run("builtin." + id, context, CoreCases.Step(id, args).Params);
        Assert.Equal(new Effect.Notify(item, "Builds"), Assert.Single(Act("notify").Effects));
        Assert.Equal(new Effect.Copy("body text"), Assert.Single(Act("copy").Effects));
        Assert.Equal(new Effect.Copy("https://example.com/c"), Assert.Single(Act("copy", ("what", "click")).Effects));
        Assert.Equal(new Effect.Copy(item.Raw), Assert.Single(Act("copy", ("what", "json")).Effects));
        Assert.Equal(new Effect.Copy("Builds: Hi & bye (a,b)"), Assert.Single(Act("copy", ("what", "template"), ("template", "{topicLabel}: {title} ({tags})")).Effects));
        Assert.Equal(new Effect.OpenUrl(new Uri("https://example.com/c")), Assert.Single(Act("openClick").Effects));
        Assert.Equal(new Effect.OpenUrl(new Uri("https://example.com/s?q=Hi%20%26%20bye")),
            Assert.Single(Act("openURL", ("template", "https://example.com/s?q={title}")).Effects));
        Assert.Throws<ProviderException>(() => Act("openURL", ("template", "shortcuts://run?x={title}")));
        Assert.Empty(Act("runShortcut", ("name", "A Shortcut")).Effects);
        Assert.False(registry.Descriptors["builtin.runShortcut"].Available);
        var imported = new Rule
        {
            SkipTopicDefaults = true, Conditions = [CoreCases.Step("priority")],
            Actions = [CoreCases.Step("runShortcut", ("name", "A Shortcut")), CoreCases.Step("copy")],
        };
        var engine = new RuleEngine([imported], registry);
        Assert.Equal("Apple Shortcuts are unavailable on this PC.", engine.UnavailableReason(imported));
        Assert.Equal(new Effect.Notify(item, "Builds"), Assert.Single(new MessageDispatcher(engine).Handle(item, _setup.Config, CoreCases.Now)));
        Assert.Equal(new Effect.PlaySound("SystemHand"), Assert.Single(Act("playSound", ("name", "SystemHand")).Effects));
        Assert.True(Act("ignore").SuppressDefaults);
        Assert.Equal(new Effect.RunCommand(new("echo hi", 5), item, "Builds"), Assert.Single(Act("runCommand", ("command", "echo hi"), ("timeoutSec", 5)).Effects));

        _setup.Topic.Alerts["5"] = new AlertBand(AlertShow.Popup, 0);
        var popup = Assert.IsType<Effect.Popup>(Assert.Single(Act("popup").Effects)).Request;
        Assert.Equal(0, popup.Settings.TimeoutSec);
        popup = Assert.IsType<Effect.Popup>(Assert.Single(Act("popup", ("timeoutSec", 7), ("position", "topRight"),
            ("buttonLabel", "Docs"), ("buttonURL", "https://example.com/{id}")).Effects)).Request;
        Assert.Equal((7, PopupPosition.TopRight, "https://example.com/abc"), (popup.Settings.TimeoutSec, popup.Settings.Position, Assert.Single(popup.ExtraButtons!).OpenUrl));

        var publish = Assert.IsType<Effect.Publish>(Assert.Single(Act("publish", ("topicId", _setup.Other.Id), ("title", "Re: {title}"),
            ("message", "seen {id}"), ("priority", 9), ("tags", "eyes, done")).Effects));
        Assert.Equal((_setup.Other.Id, "Re: Hi & bye", "seen abc", 5, "rules"),
            (publish.Request.TopicId, publish.Request.Title, publish.Request.Message, publish.Request.Priority, publish.RateKey));
        Assert.Equal(["eyes", "done"], publish.Request.Tags);
        Assert.Throws<ProviderException>(() => Act("publish", ("topicId", Guid.NewGuid()), ("message", "x")));
    }

    [Fact]
    public void TemplateExpandsOnceAndEscapesUrlValues()
    {
        var item = CoreCases.Item(_setup.Topic, title: "T {message}", body: "a&b=c?d#e/f g+h ü", priority: 4,
            tags: ["x", "y"], click: "https://example.com");
        Assert.Equal("T {message}|a&b=c?d#e/f g+h ü|4|x,y|https://example.com|L|abc|1700000000",
            Template.Render("{title}|{message}|{priority}|{tags}|{click}|{topicLabel}|{id}|{time}", item, "L"));
        Assert.Equal("{nope} {title {", Template.Render("{nope} {title {", item, "L"));
        Assert.Equal("https://x.example/?q=a%26b%3Dc%3Fd%23e%2Ff%20g%2Bh%20%C3%BC",
            Template.Render("https://x.example/?q={message}", item, "L", urlEncode: true));
        item = CoreCases.Item(_setup.Topic, title: "{output}", body: "pay {output} now");
        Assert.Equal("123456|{output}|pay {output} now", Template.Render("{output}|{title}|{message}", item, "L", extra: new Dictionary<string, string> { ["output"] = "123456" }));
        Assert.Equal("{output}", Template.Render("{output}", item, "L"));
    }

    [Fact]
    public void DispatcherChoosesPriorityDefaultsRuleOverridesAndAttachmentGap()
    {
        var (config, topic, _) = _setup;
        topic.CopyToClipboard = topic.CopyAttachment = topic.DownloadAttachments = true;
        topic.Command = new("echo hi");
        topic.Alerts["5"] = new(AlertShow.Both, 0, "SystemHand");
        var item = CoreCases.Item(topic, title: "noise", priority: 5, kind: ClipKind.File,
            attachment: new("file", "https://example.com/file", null, 1, null));
        var dispatcher = new MessageDispatcher();
        var effects = dispatcher.Handle(item, config, CoreCases.Now);
        Assert.Collection(effects, e => Assert.IsType<Effect.Notify>(e),
            e => Assert.Equal(0, Assert.IsType<Effect.Popup>(e).Request.Settings.TimeoutSec),
            e => Assert.Equal(new Effect.PlaySound("SystemHand"), e),
            e => Assert.Equal(new Effect.Copy("body text"), e),
            e => Assert.Equal(new Effect.Attachment(item, 1), e),
            e => Assert.IsType<Effect.RunCommand>(e));

        var rule = new Rule { Conditions = [CoreCases.Step("titleContains", ("needle", "noise"))],
            Actions = [CoreCases.Step("copy", ("what", "title"))], SkipTopicDefaults = true };
        dispatcher.Rules.Rules = [rule];
        Assert.Equal(new Effect.Copy("noise"), Assert.Single(dispatcher.Handle(item, config, CoreCases.Now)));
        rule.SkipTopicDefaults = false;
        rule.Actions = [CoreCases.Step("ignore")];
        Assert.Empty(dispatcher.Handle(item, config, CoreCases.Now));
        topic.Alerts["5"] = new(AlertShow.Nothing, 25);
        dispatcher.Rules.Rules = [];
        Assert.DoesNotContain(dispatcher.Handle(item, config, CoreCases.Now), MessageDispatcher.IsAlert);
    }

    [Fact]
    public void DispatcherMutePauseAndCatchUpKeepTheQuietEffects()
    {
        var (config, topic, _) = _setup;
        var item = CoreCases.Item(topic);
        topic.CopyToClipboard = true;
        topic.Command = new("echo hi");
        var dispatcher = new MessageDispatcher(new RuleEngine([new Rule
        {
            Conditions = [CoreCases.Step("priority")],
            Actions = [CoreCases.Step("notify"), CoreCases.Step("playSound", ("name", "SystemHand")),
                CoreCases.Step("openURL", ("template", "https://example.com")), CoreCases.Step("publish", ("topicId", topic.Id), ("message", "seen"))],
        }]));
        topic.MutedUntil = CoreCases.Now.AddSeconds(1);
        var muted = dispatcher.Handle(item, config, CoreCases.Now);
        Assert.Collection(muted, e => Assert.IsType<Effect.Copy>(e), e => Assert.IsType<Effect.RunCommand>(e), e => Assert.IsType<Effect.Publish>(e));
        config.PausedUntil = MuteTime.Always;
        Assert.Collection(dispatcher.Handle(item, config, CoreCases.Now), e => Assert.IsType<Effect.Copy>(e), e => Assert.IsType<Effect.Publish>(e));
        config.PausedUntil = CoreCases.Now.AddSeconds(-1);
        Assert.Contains(dispatcher.Handle(item, config, CoreCases.Now.AddSeconds(1)), MessageDispatcher.IsAlert);

        var old = CoreCases.Item(topic, time: CoreCases.T - 301, handling: Handling.Missed);
        Assert.Empty(dispatcher.Handle(old, config, CoreCases.Now));
        Assert.Empty(dispatcher.FlushCatchUp(config, CoreCases.Now)); // still muted
        Assert.Empty(dispatcher.Handle(old, config, CoreCases.Now.AddSeconds(1)));
        Assert.Equal(new Effect.SummaryNotification(topic.Id, "Builds", 1), Assert.Single(dispatcher.FlushCatchUp(config, CoreCases.Now.AddSeconds(1))));
        Assert.Empty(dispatcher.FlushCatchUp(config, CoreCases.Now.AddSeconds(1)));
        topic.ProcessMissed = true;
        Assert.Contains(dispatcher.Handle(old, config, CoreCases.Now.AddSeconds(1)), MessageDispatcher.IsAlert);
        Assert.Empty(dispatcher.Handle(CoreCases.Item(topic, handling: Handling.OwnEcho), config, CoreCases.Now));
        Assert.Empty(dispatcher.Handle(CoreCases.Item(new TopicConfig()), config, CoreCases.Now));
    }

    [Fact]
    public void FloodGuardCollapsesOnlyAlertsAndResetsAfterASlidingWindow()
    {
        var (config, topic, _) = _setup;
        topic.CopyToClipboard = true;
        topic.Alerts["3"] = new(AlertShow.Both, Sound: "SystemHand");
        var dispatcher = new MessageDispatcher();
        var item = CoreCases.Item(topic);
        var now = CoreCases.Now;
        for (var i = 0; i < 5; i++) Assert.Equal(4, dispatcher.Handle(item, config, now.AddSeconds(i)).Count);
        Assert.Equal<Effect>([new Effect.Copy("body text"), new Effect.FloodNotification(topic.Id, "Builds"), new Effect.SummaryPopup(topic.Id, "Builds", 1)],
            dispatcher.Handle(item, config, now.AddSeconds(5)));
        Assert.Equal<Effect>([new Effect.Copy("body text"), new Effect.SummaryPopup(topic.Id, "Builds", 2)], dispatcher.Handle(item, config, now.AddSeconds(14)));
        Assert.Equal(4, dispatcher.Handle(item, config, now.AddSeconds(24)).Count);
        var guard = new FloodGuard(2);
        Assert.Null(guard.Record(topic.Id, now));
        Assert.Null(guard.Record(topic.Id, now.AddSeconds(9)));
        Assert.Null(guard.Record(topic.Id, now.AddSeconds(10)));
        Assert.Equal(1, guard.Record(topic.Id, now.AddSeconds(11)));
    }
}
