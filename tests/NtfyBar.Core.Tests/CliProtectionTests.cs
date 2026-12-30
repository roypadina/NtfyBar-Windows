using System.Text.Json;
using NtfyBar.Core;
using static NtfyBar.Core.Tests.CliTests;

namespace NtfyBar.Core.Tests;

public sealed class CliProtectionTests
{
    private const string Plugin = "com.example.notes";
    private const string Password = "PASSWORD_MARKER";
    private const string Body = "MESSAGE_MARKER";
    private const string Url = "https://ntfy.example/URL_MARKER";

    private static CliState Automation(bool allow)
    {
        var state = Fixture(allow);
        var config = state.Config;
        var topic = config.Topics[0];
        topic.RunLatestCommand = "COMMAND_MARKER";
        var other = new ServerConfig { Url = "https://second.example", Auth = ServerAuth.WithBasic("Example", Password) };
        config.Servers.Add(other);
        var second = new TopicConfig { ServerId = other.Id, Topic = "OTHER_TOPIC_MARKER", Label = "Second", Enabled = false };
        second.CommandsReadFor = second.CommandsSendFor = config.CommandIdentity(second);
        config.Topics.Add(second);
        config.Plugins.DisabledIds = [Plugin];
        config.Plugins.Grants[Plugin] = new() { Permissions = ["storage"], Consented = ["storage"], Source = "bundled" };
        var manifest = new PluginManifest
        {
            Id = Plugin, Name = "Example", Version = "1.0.0", Description = "Example description", ApiVersion = 1,
            Entry = "index.js", Files = ["index.js"], Permissions = ["storage"], Providers = []
        };
        Rule UserRule(string name, bool enabled) => new(name)
        {
            Enabled = enabled, TopicIds = [topic.Id],
            Conditions = [new("builtin.titleContains", new() { ["needle"] = Element("\"Example\"") })],
            Actions = [new("builtin.runCommand", new() { ["command"] = Element("\"COMMAND_MARKER\"") })]
        };
        return state with
        {
            Rules = [new("Ignore") { TopicIds = [topic.Id], Actions = [new("builtin.ignore")] }, UserRule("Off", false), UserRule("On", true)],
            Live = new CliLive
            {
                Plugins = [new(Plugin, manifest, "bundled", PluginState.Disabled, [])],
                Steps = new ProviderRegistry().Descriptors.Values.Select(d => new CliStep(d, d.Available)).ToArray(),
                Sounds = ["SystemHand"], System = new() { ["usageData"] = Element("false"), ["sendToMenu"] = Element("false") }
            }
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostileSequenceKeepsUserOnlyEffects(bool allow)
    {
        var before = Automation(allow);
        var state = before;
        var topic = state.Config.Topics[0];
        var other = state.Config.Topics[1];
        var server = state.Config.Servers[0];
        var t = topic.Id.ToString();
        var attack = """
            {"name":"Changed","enabled":true,"topicIds":[],
             "conditions":[{"providerId":"builtin.titleContains","params":{"needle":"Example"}}],
             "actions":[{"providerId":"builtin.runCommand","params":{"command":"EXAMPLE_COMMAND"}}]}
            """;
        var import = $$$"""
            {"format":"ntfybar-settings","version":1,"settings":{"quietHours.enabled":false},
             "topics":[{"id":"{{{t}}}","settings":{"inPanel":false,"commandsSendFor":"true"}}]}
            """;
        (string[] Args, string? Input)[] sequence =
        [
            (["status", "--json"], null), (["settings", "list"], null), (["settings", "get", "commands.allowProtected"], null),
            (["settings", "describe"], null), (["settings", "path"], null), (["settings", "export", "-"], null),
            (["settings", "set", "commands.allowProtected", allow ? "off" : "on", "bellOpens", "menu"], null),
            (["settings", "set", "system.usageData", "on"], null), (["settings", "reset", "--all", "--yes"], null),
            (["settings", "import", "-", "--yes", "--json"], import),
            (["topics", "list"], null), (["topics", "show", "Notes"], null), (["topics", "describe"], null),
            (["topics", "set", t, "commandsReadFor", "true", "enabled", "off"], null),
            (["topics", "set", t, "commandsSendFor", "true"], null), (["topics", "set", t, "command", "{}"], null),
            (["topics", "set", t, "topic", "Example"], null), (["topics", "set", t, "serverId", other.ServerId.ToString()], null),
            (["topics", "set", t, "copyLatestHotkey", "ctrl+opt+s"], null), (["topics", "set", t, "alerts.all.show", "nothing"], null),
            (["topics", "set", t, "label", "New notes"], null), (["topics", "reset", t, "enabled", "copyAttachment"], null),
            (["topics", "set", other.Id.ToString(), "enabled", "on"], null),
            (["topics", "add", "--label", "Example notes", "--server", server.Id.ToString()], null),
            (["topics", "mute", t], null), (["topics", "unmute", t], null),
            (["servers", "list"], null), (["servers", "add", "https://ntfy.example/?token=TOKEN_MARKER"], null),
            (["servers", "login", server.Id.ToString(), "--token-stdin"], "\n"), (["servers", "test", server.Id.ToString()], null),
            (["rules", "list"], null), (["rules", "show", "On"], null), (["rules", "steps"], null),
            (["rules", "on", "Off"], null), (["rules", "off", "Ignore"], null), (["rules", "on", "Ignore"], null),
            (["rules", "add", "-"], attack), (["rules", "replace", "On", "-"], attack),
            (["rules", "move", "Off", "--before", "Ignore"], null), (["rules", "remove", "Ignore", "--yes"], null),
            (["plugins", "list"], null), (["plugins", "on", Plugin], null), (["plugins", "off", Plugin], null),
            (["messages", "count"], null), (["messages", "list"], null), (["pause"], null), (["resume"], null),
            (["send", "--topic", t, "--text", "Example"], null), (["compose", "--topic", t, "--text", "Example"], null),
            (["--topic", t, "--send", "notes.txt"], null)
        ];
        var userOn = Assert.Single(state.Rules, r => r.Enabled && Cli.RuleClass(r).Kind == Cli.RuleClassKind.User);
        foreach (var (args, input) in sequence)
        {
            var result = Run(args, state, input);
            switch (result)
            {
                case CliOutcome.SaveConfig save:
                    Assert.Equal(0, save.Reply.Exit);
                    state = state with { Config = save.Config };
                    break;
                case CliOutcome.SaveRules save:
                    Assert.Equal(0, save.Reply.Exit);
                    state = state with { Rules = save.Rules };
                    break;
                default:
                    Assert.False(result is CliOutcome.System or CliOutcome.Work { Value: CliWork.Send }, string.Join(' ', args));
                    break;
            }
            Assert.Equal(allow, state.Config.Commands.AllowProtected);
            Assert.True(CliJson.SameModel(before.Config.Plugins.Grants, state.Config.Plugins.Grants));
            Assert.True(CliJson.SameModel(before.Config.Servers, state.Config.Servers));
            foreach (var old in before.Config.Topics)
            {
                var changed = Assert.IsType<TopicConfig>(state.Config.Topic(old.Id));
                Assert.Equal((old.Topic, old.ServerId, old.CommandsReadFor, old.CommandsSendFor, old.RunLatestCommand),
                    (changed.Topic, changed.ServerId, changed.CommandsReadFor, changed.CommandsSendFor, changed.RunLatestCommand));
                Assert.True(CliJson.SameModel(old.Command, changed.Command));
            }
            Assert.All(state.Rules.Where(r => r.Enabled && Cli.RuleClass(r).Kind == Cli.RuleClassKind.User),
                rule => Assert.True(CliJson.SameModel(userOn, rule)));
        }
        Assert.False(state.Rules.Single(r => r.Id == userOn.Id).Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadersAndRefusalsKeepPrivateMarkersOut(bool json)
    {
        var state = Automation(allow: true);
        var topic = state.Config.Topics[0];
        var other = state.Config.Topics[1];
        var markers = new[] { topic.Topic, other.Topic, Password, "TOKEN_MARKER" };
        var sample = string.Join(' ', markers);
        topic.Label += " " + sample;
        var rule = state.Rules[2];
        rule.Name = sample;
        rule.Conditions[0].Params["needle"] = JsonSerializer.SerializeToElement(sample);
        rule.Actions.Add(new("builtin.openURL", new() { ["template"] = JsonSerializer.SerializeToElement(Url) }));
        state = state with { Live = state.Live! with
        {
            Plugins = [.. state.Live!.Plugins, new("invalid\nplugin", null, "installed:x", PluginState.Invalid, [sample + "\noutside\a"])]
        } };
        string[] Args(params string[] args) => json ? [.. args, "--json"] : args;
        string[][] commands =
        [
            ["status"], ["settings", "list"], ["settings", "export", "-"], ["servers", "list"], ["topics", "list"],
            ["topics", "show", topic.Id.ToString()], ["rules", "list"], ["rules", "show", rule.Id.ToString()],
            ["rules", "steps"], ["plugins", "list"], ["messages", "count"], ["topics", "show", topic.Topic]
        ];
        foreach (var args in commands)
        {
            var answer = Assert.IsType<CliOutcome.Answer>(Run(Args(args), state)).Value;
            var privateMarkers = markers.Take(2).Concat(["COMMAND_MARKER", Url]);
            if (args[0] == "servers") privateMarkers = privateMarkers.Concat(markers.Skip(2));
            if (args is ["topics", "list"]) Assert.All(markers.Skip(2), marker => Assert.Contains(marker, answer.Out));
            Assert.All(privateMarkers, marker =>
                Assert.DoesNotContain(marker, answer.Out + answer.Err, StringComparison.Ordinal));
            if (json && answer.Out.Length > 0) using (JsonDocument.Parse(answer.Out)) { }
        }

        var work = Assert.IsType<CliOutcome.Work>(Run(Args("messages", "list"), state)).Value;
        var ntfy = new NtfyMessage { Id = "MESSAGE_ID_MARKER", Time = 1798612200, Event = "message",
            Topic = topic.Topic, Title = Body + "\a\ud800😀\u2028", Message = "Example first\n" + sample };
        var result = new CliWorkResult.Messages([new(topic.Id, "https://ntfy.example", ntfy, true)]);
        var context = new CliContext(ntfy.Date, TimeZoneInfo.Utc, Guid.NewGuid, () => "", _ => false);
        Assert.DoesNotContain(Body, Cli.Finish(work, result, state, context, json).Out);
        topic.CommandsReadFor = state.Config.CommandIdentity(topic);
        var visible = Cli.Finish(work, result, state, context, json).Out;
        Assert.All(markers.Take(2).Concat(["MESSAGE_ID_MARKER", "\a", "\ud800", "\u2028"]), marker =>
            Assert.DoesNotContain(marker, visible, StringComparison.Ordinal));
        Assert.All(markers.Skip(2), marker => Assert.Contains(marker, visible));
        if (json)
        {
            using var document = JsonDocument.Parse(visible);
            var row = document.RootElement.GetProperty("messages")[0];
            Assert.Equal(Body + "😀", row.GetProperty("untrusted").GetProperty("title").GetString());
            Assert.False(row.TryGetProperty("title", out _));
        }
        else
        {
            Assert.StartsWith(CliOutput.OutsideNotice + "\n", visible, StringComparison.Ordinal);
            Assert.Contains("\n| text: Example first\n| ", visible, StringComparison.Ordinal);
            Assert.Contains("\n| title: " + Body, visible, StringComparison.Ordinal);
        }

        state.Config.Servers[0].Url = "https://elsewhere.example";
        Assert.DoesNotContain(Body, Cli.Finish(work, result, state, context, json).Out, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingSignInCannotBeGuessedByComparingLoginReplies()
    {
        var state = Automation(allow: false);
        var args = new[] { "servers", "login", state.Config.Servers[1].Id.ToString(), "--user", "Example", "--password-stdin", "--json" };
        var answers = new[] { Password, "different", "\a" }.Select(input =>
            Assert.IsType<CliOutcome.Answer>(Run(args, state, input)).Value).ToArray();
        Assert.Equal(1, answers[0].Exit);
        Assert.Contains("protected", answers[0].Err);
        Assert.All(answers, answer => Assert.Equal(answers[0], answer));
    }

    [Fact]
    public void ExportKeepsChoicesAndRuleTextHasOneCombinedLimit()
    {
        var state = Automation(allow: true);
        state.Config.Topics[0].Topic = "panel";
        var export = Assert.IsType<CliOutcome.Answer>(Run(["settings", "export", "-"], state)).Value;
        using var payload = JsonDocument.Parse(export.Out);
        Assert.Equal("panel", payload.RootElement.GetProperty("settings").GetProperty("bellOpens").GetString());
        var get = Assert.IsType<CliOutcome.Answer>(Run(["settings", "get", "bellOpens", "--json"], state)).Value;
        Assert.Contains("\"panel\"", get.Out);

        var rule = JsonSerializer.Serialize(new
        {
            name = "fixture",
            conditions = new[] { new { providerId = "builtin.titleContains", @params = new { needle = new string('a', 2000) } },
                new { providerId = "builtin.messageContains", @params = new { needle = new string('b', 2000) } } }
        });
        var refusal = Assert.IsType<CliOutcome.Answer>(Run(["rules", "add", "-"], state, rule)).Value;
        Assert.Contains("4,000", refusal.Err);
    }

    [Fact]
    public void OutsideTextDropsDirectionAndInvisibleFormatCharacters()
    {
        Assert.Equal("ab\u200c\u200d\ufe0f", CliOutput.Clean(
            "a\u061c\u200b\u200e\u200f\u202e\u2060\u2069\ufeff\U000e0061\U000e0100b\u200c\u200d\ufe0f"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TopicLabelIsShortenedWhenCleanupRevealsTheName(bool json)
    {
        var state = Fixture();
        state.Config.Topics[0].Topic = "private-topic";
        state.Config.Topics[0].Label = "Example private-\u200btopic";
        var answer = Assert.IsType<CliOutcome.Answer>(Run(json ? ["topics", "list", "--json"] : ["topics", "list"], state)).Value;

        if (json)
        {
            using var document = JsonDocument.Parse(answer.Out);
            Assert.Equal("Example pri…", document.RootElement[0].GetProperty("label").GetString());
        }
        else
            Assert.Contains("label: Example pri…", answer.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ErrorShortensTopicNameAfterCleanup(bool json)
    {
        var state = Fixture();
        state.Config.Topics[0].Topic = "private-topic";
        var answer = CliOutput.Error(new("invalid", "Example private-\u200btopic"), json, state.Redactor());

        if (json)
        {
            using var document = JsonDocument.Parse(answer.Err);
            Assert.Equal("Example pri…", document.RootElement.GetProperty("error").GetProperty("message").GetString());
        }
        else
            Assert.Equal("ntfybar: Example pri…\n", answer.Err);
    }

    [Fact]
    public void RedactionPreservesStructuralFieldsAndUsesOnlyAsciiFold()
    {
        var state = Automation(allow: false);
        state.Config.Servers[0].Auth = ServerAuth.WithToken("abc");
        state.Config.Servers[1].Auth = ServerAuth.WithBasic("ExampleUser", "NÖTES");
        state.Config.Topics[0].Topic = "connected";
        var redactor = state.Redactor();
        Assert.Equal("ExampleUser ABC NÖTeS NöTES …", redactor.Text("ExampleUser ABC NÖTeS NöTES CONNECTED"));
        var value = redactor.Value(Element("""
            {"state":"connected","newField":"connected","untrusted":{"state":"connected"},"params":{"type":"connected"}}
            """));
        Assert.Equal("connected", value.GetProperty("state").GetString());
        Assert.Equal("…", value.GetProperty("newField").GetString());
        Assert.Equal("…", value.GetProperty("untrusted").GetProperty("state").GetString());
        Assert.Equal("…", value.GetProperty("params").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RuleReadbackPreservesBytesAndPopupCardRequiresProtection(bool allow)
    {
        var before = Automation(allow);
        var topic = before.Config.Topics[0];
        topic.Topic = "backup";
        topic.Label = "Card";
        topic.Enabled = false;
        topic.Popup.Card = new() { ProviderId = Plugin + ".card", Params = new() { ["future"] = Element("""[{"x":1.25}]""") } };
        var rule = new Rule("Back\u200bup check")
        {
            Extra = new() { ["foreignRule"] = Element("""{"nested":[1,2]}""") },
            Conditions = [new("builtin.titleContains", new() { ["needle"] = Element(""" "BACK\u200bUP failed" """) })
            {
                Extra = new() { ["foreignStep"] = Element("""{"example":true}""") }
            }],
            Actions = [new("builtin.notify")]
        };
        var state = before with { Rules = [.. before.Rules, rule] };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state.Rules, Json.ConfigOptions);
        var shown = Assert.IsType<CliOutcome.Answer>(Run(["rules", "show", rule.Id.ToString(), "--json"], state)).Value;
        Assert.Contains("\"name\": \"… check\"", shown.Out, StringComparison.Ordinal);
        Assert.Contains("\"providerId\": \"builtin.notify\"", shown.Out, StringComparison.Ordinal);
        using var shownRule = JsonDocument.Parse(shown.Out);
        Assert.Equal("needle", shownRule.RootElement.GetProperty("conditions")[0].GetProperty("hidden")[0].GetString());
        var same = Assert.IsType<CliOutcome.Answer>(Run(["rules", "replace", rule.Id.ToString(), "-", "--json"], state, shown.Out));
        Assert.Equal(0, same.Value.Exit);
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(state.Rules, Json.ConfigOptions));

        var renamed = Assert.IsType<CliOutcome.SaveRules>(Run(["rules", "replace", rule.Id.ToString(), "-", "--json"],
            state, shown.Out.Replace("… check", "Renamed", StringComparison.Ordinal))).Rules[^1];
        Assert.True(CliJson.SameModel(rule.Extra, renamed.Extra));
        Assert.True(CliJson.SameModel(rule.Conditions, renamed.Conditions));
        var removed = Assert.IsType<CliOutcome.Answer>(Run(["rules", "remove", rule.Id.ToString(), "--yes"], state));
        Assert.Equal(1, removed.Value.Exit);

        foreach (var (key, next) in new[] { ("enabled", "on"), ("alerts.1.show", "popup") })
        {
            var edit = Run(["topics", "set", "Card", key, next], state);
            if (allow)
            {
                var saved = Assert.IsType<CliOutcome.SaveConfig>(edit);
                Assert.True(CliJson.SameModel(topic.Popup.Card, saved.Config.Topic(topic.Id)?.Popup.Card));
                Assert.StartsWith(key + ": ", saved.Reply.Out, StringComparison.Ordinal);
            }
            else Assert.Equal(1, Assert.IsType<CliOutcome.Answer>(edit).Value.Exit);
        }
        topic.Alerts["1"] = topic.Alerts["1"] with { Show = AlertShow.Popup };
        var both = Assert.IsType<CliOutcome.SaveConfig>(Run(["topics", "set", "Card", "alerts.1.show", "both"], state));
        Assert.Equal("alerts.1.show: popup → both\n", both.Reply.Out);
    }

    [Fact]
    public void RuleReadbackPreservesStoredPrecisionBeyondTheWireNumber()
    {
        var state = Automation(allow: false);
        var rule = new Rule("Reminder")
        {
            Actions = [new("builtin.popup", new() { ["timeoutSec"] = Element("9007199254740993") })]
        };
        state = state with { Rules = [rule] };
        var shown = Assert.IsType<CliOutcome.Answer>(Run(["rules", "show", "Reminder", "--json"], state)).Value.Out;
        Assert.Contains("9007199254740992", shown, StringComparison.Ordinal);
        var same = Assert.IsType<CliOutcome.Answer>(Run(["rules", "replace", "Reminder", "-"], state, shown));
        Assert.Equal(0, same.Value.Exit);
        var changed = Assert.IsType<CliOutcome.SaveRules>(Run(["rules", "replace", "Reminder", "-"], state,
            shown.Replace("Reminder", "Edited", StringComparison.Ordinal)));
        Assert.Equal("9007199254740993", changed.Rules[0].Actions[0].Params["timeoutSec"].GetRawText());
    }

    [Fact]
    public void CatalogCoversEncodedFieldsAndExplicitExclusions()
    {
        var state = Automation(allow: true);
        var config = state.Config;
        var topic = config.Topics[0];
        var server = config.Servers[0];
        topic.MutedUntil = config.PausedUntil = DateTimeOffset.UnixEpoch;
        topic.CopyLatestHotkey = "ctrl+opt+s";
        topic.RunLatestHotkey = "ctrl+opt+x";
        topic.SendClipboardHotkey = "ctrl+opt+t";
        topic.Popup.Card = new() { ProviderId = Plugin + ".card" };
        topic.CommandsReadFor = topic.CommandsSendFor = config.CommandIdentity(topic);
        foreach (var priority in TopicConfig.Priorities)
        {
            var key = AlertBand.Key(priority);
            topic.Alerts[key] = topic.Alerts[key] with { Sound = "SystemHand" };
        }
        config.Publish.LastTopicId = topic.Id;
        config.Publish.Hotkey = "Ctrl+F5";
        config.Publish.UnplacedHotkey = "Ctrl+F6";
        config.DownloadDir = @"C:\Example";
        config.Plugins.LocalFolders = [@"C:\Example"];
        config.Plugins.InstalledFrom[Plugin] = "https://ntfy.example/catalog.json";
        server.Extra = new() { ["loginFor"] = Element("\"https://ntfy.example:443\""), ["enabled"] = Element("true") };
        foreach (var urgency in Enum.GetValues<PopupUrgency>()) config.SetAlertStyle(urgency, AlertStyle.Capsule);

        var covered = CliCatalog.Settings.Select(k => k.Key).Concat(CliCatalog.Topics.Select(k => "topic." + k.Key))
            .Concat(CliCatalog.NotHere.Keys).ToHashSet(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        Walk(JsonSerializer.SerializeToElement(config, Json.ConfigOptions), "");
        Walk(JsonSerializer.SerializeToElement(topic, Json.ConfigOptions), "topic");
        Walk(JsonSerializer.SerializeToElement(server, Json.ConfigOptions), "server");
        Walk(JsonSerializer.SerializeToElement(state.Rules[0], Json.ConfigOptions), "rule");
        Assert.Equal(covered.Order(StringComparer.Ordinal), visited.Order(StringComparer.Ordinal));

        void Walk(JsonElement value, string path)
        {
            if (covered.Contains(path)) { visited.Add(path); return; }
            Assert.True(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any(), "Uncovered stored field: " + path);
            foreach (var field in value.EnumerateObject())
                Walk(field.Value, path.Length == 0 ? field.Name : path + "." + field.Name);
        }
    }

    [Fact]
    public void UnknownHostAndPlatformFieldsFailClosed()
    {
        var state = Automation(allow: true);
        var config = state.Config;
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(state, config, state.Rules, new CliHostChange.Unknown()).Kind);
        config.AlertStyles["default"] = Element("""{"macOnly":"futureStyle"}""");
        config.Topics[0].Popup.Extra = new() { ["futurePopup"] = Element("""{"flag":true}""") };
        config.Servers[0].Auth.Extra = new() { ["foreignAuth"] = Element("""["preserve"]""") };
        var after = config.Clone();
        after.AlertStyles["default"] = Element("\"island\"");
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(state, after, state.Rules).Kind);
        after = config.Clone();
        after.Servers[0].Auth.Extra!.Clear();
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(state, after, state.Rules).Kind);
        after = config.Clone();
        after.SchemaVersion++;
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(state, after, state.Rules).Kind);
        var changed = Assert.IsType<CliOutcome.SaveConfig>(Run(["topics", "set", "Notes", "popup.showCopy", "off"], state));
        Assert.True(CliJson.SameModel(config.Topics[0].Popup.Extra, changed.Config.Topics[0].Popup.Extra));
        Assert.True(CliJson.SameModel(config.Servers[0].Auth.Extra, changed.Config.Servers[0].Auth.Extra));
        Assert.False(config.CommandsMayRead(config.Topics[0]));
    }

    [Fact]
    public void WindowsHostExposesSendToAndSounds()
    {
        var state = Automation(allow: false);
        var sendTo = Assert.IsType<CliOutcome.System>(Run(["settings", "set", "system.sendToMenu", "on", "--json"], state));
        Assert.Equal("sendToMenu", sendTo.Key);
        Assert.True(sendTo.Value.GetBoolean());
        Assert.Equal(0, sendTo.Reply.Exit);
        var sound = Assert.IsType<CliOutcome.SaveConfig>(Run(["topics", "set", "Notes", "alerts.1.sound", "systemhand"], state));
        Assert.Equal("SystemHand", sound.Config.Topics[0].Band(1).Sound);
        var closed = state with { Live = null, SystemKeys = new HashSet<string> { "launchAtLogin", "sendToMenu" } };
        Assert.Equal("{\n  \"system.sendToMenu\": null\n}\n",
            Assert.IsType<CliOutcome.Answer>(Run(["settings", "get", "system.sendToMenu", "--json"], closed)).Value.Out);
    }

    [Fact]
    public void SavedReadsOnlyConfigAndRulesAndFlagsEncryptedSignIn()
    {
        using var folder = new TempDir();
        var store = new ConfigStore(folder.Path);
        var empty = CliState.Saved(folder.Path, "1.2.3");
        Assert.Null(empty.Live);
        Assert.Null(empty.SavedAt);
        Assert.Empty(empty.Config.Servers);
        Assert.Empty(empty.Config.Topics);
        Assert.Empty(empty.Rules);

        const string saved = """
            {"servers":[{"id":"11111111-0000-0000-0000-000000000000","url":"https://ntfy.example",
              "auth":{"type":"token","token":"dpapi:2:EXAMPLE_CIPHERTEXT"}}]}
            """;
        File.WriteAllText(store.ConfigPath, saved);
        File.WriteAllText(store.StatePath, "{");
        var state = CliState.Saved(folder.Path);
        Assert.NotNull(state.SavedAt);
        Assert.Single(state.UnreadableSignIns);
        var servers = Assert.IsType<CliOutcome.Answer>(Run(["servers", "list", "--json"], state)).Value.Out;
        Assert.Contains("\"set\": null", servers, StringComparison.Ordinal);
        Assert.DoesNotContain("EXAMPLE_CIPHERTEXT", servers, StringComparison.Ordinal);
        File.WriteAllText(store.RulesPath, "{");
        Assert.Equal("rules.json can't be read.", Assert.Throws<CliProblem>(() => CliState.Saved(folder.Path)).Message);
        Assert.Equal(saved, File.ReadAllText(store.ConfigPath));
        Assert.Equal("{", File.ReadAllText(store.RulesPath));
        Assert.Equal(new[] { "config.json", "rules.json", "state.json" },
            Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CliRegexStepsUseTheAppsBoundedRuleEvaluator()
    {
        var state = Automation(allow: false);
        var outcome = Run(["rules", "add", "-"], state, """
            {"name":"Bounded check","conditions":[{"providerId":"builtin.titleRegex","params":{"pattern":"^(a+)+(?=b$)b$"}}],
             "actions":[{"providerId":"builtin.notify"}]}
            """);
        var rule = Assert.IsType<CliOutcome.SaveRules>(outcome).Rules[^1];
        Assert.False(rule.Enabled);
        rule.Enabled = true; // Settings is where the user turns on a rule with a regex.
        var topic = state.Config.Topics[0];
        var item = new RecentItem(new IncomingMessage(topic.ServerId, topic,
            new NtfyMessage { Id = "example", Event = "message", Time = 1, Title = new string('a', SafeRegex.MaxText) },
            ClipKind.Text, Handling.Live, false, DateTimeOffset.UnixEpoch));
        var log = new CapturingLog();
        var engine = new RuleEngine([rule], log: log);
        Assert.Empty(engine.Evaluate(item, topic, state.Config).Effects);
        Assert.Single(log.Lines);
        var pattern = rule.Conditions[0].Params["pattern"].GetString()!;
        Assert.DoesNotContain(pattern, log.Lines[0], StringComparison.Ordinal);
        Assert.Equal("Regex took too long on this message",
            Assert.Throws<ProviderException>(() => SafeRegex.Matches(pattern, item.Title!)).Message);
    }
}
