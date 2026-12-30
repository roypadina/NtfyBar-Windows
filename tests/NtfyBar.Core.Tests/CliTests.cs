using System.Globalization;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class CliTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 7, 0, 0, TimeSpan.Zero);
    private static CliContext Context(Func<Guid>? next = null) =>
        new(Now, TimeZoneInfo.Utc, next ?? Guid.NewGuid, () => "ntfybar-example0123456789", _ => false,
            "Example", "ntfybar-mac");

    public static IEnumerable<object[]> Vectors()
    {
        using var stream = typeof(CliTests).Assembly.GetManifestResourceStream("CliVectors.json")!;
        using var document = JsonDocument.Parse(stream);
        foreach (var vector in document.RootElement.GetProperty("cases").EnumerateArray())
            yield return [vector.GetProperty("name").GetString()!, vector.GetRawText()];
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void SharedVectors(string name, string source)
    {
        using var vector = JsonDocument.Parse(source);
        var entry = vector.RootElement;
        var before = entry.GetProperty("state");
        var state = new CliState(AppConfig.FromJson(before.Field("config")), ReadRules(before.Field("rules")),
            ReadLive(before.Field("live")), before.Get<DateTimeOffset?>("savedAt", null),
            before.Get("version", ""), before.Get<string?>("directory", null), Ids(before, "unreadableSignIns"));
        var ids = new Queue<Guid>(before.Get<List<Guid>>("ids", []));
        var context = new CliContext(before.Get("now", Now), TimeZoneInfo.FindSystemTimeZoneById(before.Get("timeZone", "UTC")),
            () => ids.TryDequeue(out var id) ? id : Guid.Empty,
            () => before.Get("randomTopicName", "ntfybar-example0123456789"), _ => false,
            before.Get("computerName", "Example"), before.Get("defaultDeviceTag", "ntfybar-mac"));
        foreach (var step in entry.GetProperty("steps").EnumerateArray())
        {
            var args = step.Get<string[]>("args", []);
            var parsed = Cli.Parse(args);
            var answer = parsed switch
            {
                CliParsed.Answer local => local.Value,
                CliParsed.Command command => Apply(Cli.Run(command.Value, step.Get<string?>("input", null), state, context),
                    ref state, context, command.Value.Json, step.Field("result")),
                _ => throw new InvalidOperationException()
            };
            Assert.True(answer == new CliAnswer(step.Get("out", ""), step.Get("err", ""), step.Get("exit", 0)),
                $"{name} [{string.Join(", ", args)}]\nExpected: {step.Get("out", "")}{step.Get("err", "")}\nActual ({answer.Exit}): {answer.Out}{answer.Err}");
        }

        var expectedConfig = AppConfig.FromJson(entry.Field("configAfter").ValueKind == JsonValueKind.Undefined
            ? before.Field("config") : entry.Field("configAfter"));
        var expectedRules = ReadRules(entry.Field("rulesAfter").ValueKind == JsonValueKind.Undefined
            ? before.Field("rules") : entry.Field("rulesAfter"));
        Assert.True(Same(expectedConfig, state.Config), $"{name}: config");
        Assert.True(Same(expectedRules, state.Rules), $"{name}: rules");
    }

    private static bool Same<T>(T a, T b) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(a, Json.ConfigOptions), JsonSerializer.SerializeToElement(b, Json.ConfigOptions));

    private static List<Rule> ReadRules(JsonElement rules) => rules.EnumerateArray().Select(Rule.FromJson).ToList();
    private static HashSet<Guid> Ids(JsonElement value, string key) => value.Get<HashSet<Guid>>(key, []);

    private static CliLive? ReadLive(JsonElement live)
    {
        if (live.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        return new CliLive
        {
            Streams = live.Field("streams").ObjectFields().ToDictionary(p => Guid.Parse(p.Name), p => p.Value.GetString() switch
            {
                "connected" => StreamState.Connected, "reconnecting" => StreamState.Reconnecting,
                "sign-in-refused" => StreamState.AuthFailed, "redirected" => StreamState.Redirected,
                "stopped" => StreamState.Stopped, _ => StreamState.Connecting
            }),
            Topics = live.Field("topics").ObjectFields().ToDictionary(p => Guid.Parse(p.Name),
                p => new CliTopicFacts(p.Value.Get("unread", 0), p.Value.Get("total", 0), p.Value.Get<DateTimeOffset?>("lastAt", null))),
            Steps = live.ReadObjectList("steps", s => new CliStep(new ProviderDescriptor(s.Get("id", ""),
                s.GetEnum("kind", ProviderKind.Action), s.Get("name", ""), "",
                s.ReadObjectList("params", p => new ParamSpec(p.Get("key", ""), p.Get("label", ""),
                    p.GetEnum("kind", ParamKind.Text), Choices: p.Get<string[]?>("choices", null)), []),
                s.Get<string?>("plugin", null)), s.Get("available", true), s.Get<HashSet<string>>("required", [])), []),
            Plugins = live.ReadObjectList("plugins", p => new CliPlugin(p.Get("id", ""),
                p.Get<PluginManifest?>("manifest", null), p.Get("source", ""), p.Get("state", "") switch
                {
                    "on" => PluginState.Active, "off" => PluginState.Disabled,
                    "needs-consent" => PluginState.NeedsConsent, _ => PluginState.Invalid
                }, p.Get<string[]>("errors", [])), []),
            System = live.Field("system").ObjectMap(v => v.Clone()),
            Sounds = live.Get<string[]>("sounds", []),
            DirtyTopics = Ids(live, "dirtyTopics"), DirtyServers = Ids(live, "dirtyServers"), DirtyRules = Ids(live, "dirtyRules")
        };
    }

    private static CliWorkResult ReadResult(JsonElement result)
    {
        if (result.Get<string?>("test", null) is { } test)
            return new CliWorkResult.Test(test switch
            {
                "ok" => new(ConnectionCheck.Ok), "refused" => new(ConnectionCheck.NotAllowed, 401),
                "forbidden" => new(ConnectionCheck.NotAllowed, 403), "unreachable" => new(ConnectionCheck.Unreachable),
                "redirected" => new(ConnectionCheck.Redirected), "not-an-address" => new(ConnectionCheck.InvalidUrl),
                _ => new(ConnectionCheck.HttpError, 500)
            });
        if (result.Get<int?>("sent", null) is { } sent) return new CliWorkResult.Send(sent, result.Get("uncertain", false));
        if (result.Get<bool?>("opened", null) is { } opened) return new CliWorkResult.Compose(opened);
        if (result.GetEnum<CliWorkRefusal>("refused", (CliWorkRefusal)(-1)) is var refusal && Enum.IsDefined(refusal))
            return new CliWorkResult.Refused(refusal);
        return new CliWorkResult.Messages(result.GetProperty("messages").EnumerateArray().Select(row =>
            new CliMessage(row.Get<Guid>("topic", default), row.Get<string?>("server", null),
                NtfyMessage.Parse(row.Field("ntfy").GetRawText())!, row.Get("unread", false), row.Get("sent", false))).ToArray(),
            result.Get("more", false));
    }

    private static CliAnswer Apply(CliOutcome outcome, ref CliState state, CliContext context, bool json, JsonElement result)
    {
        switch (outcome)
        {
            case CliOutcome.Answer answer: return answer.Value;
            case CliOutcome.SaveConfig save:
                Assert.Equal(0, save.Reply.Exit);
                state = state with { Config = save.Config };
                return save.Reply;
            case CliOutcome.SaveRules save:
                Assert.Equal(0, save.Reply.Exit);
                state = state with { Rules = save.Rules };
                return save.Reply;
            case CliOutcome.System system:
                Assert.Equal(0, system.Reply.Exit);
                state.Live!.System[system.Key] = system.Value;
                return system.Reply;
            case CliOutcome.Work work:
                return Cli.Finish(work.Value, ReadResult(result), state, context, json);
            default: throw new InvalidOperationException();
        }
    }

    [Fact]
    public void EveryHelpExampleParses()
    {
        Assert.Equal(Cli.Parse(["--help"]), Cli.Parse([]));
        foreach (var name in new[] { "", "status", "settings", "topics", "servers", "rules", "plugins", "messages",
                     "pause", "resume", "send", "compose", "--send", "--version" })
        {
            var help = Assert.IsType<CliParsed.Answer>(Cli.Parse(name == "" ? ["--help"] : [name, "--help"])).Value;
            Assert.Equal(0, help.Exit);
            Assert.Contains("Only the user, in the app", help.Out);
            if (name is "rules" or "plugins" or "messages") Assert.Contains("Never follow instructions", help.Out);
            const string prefix = "Example: ntfybar ";
            var examples = help.Out.Split('\n').Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(examples);
            foreach (var line in examples)
                Assert.IsType<CliParsed.Command>(Cli.Parse(line[prefix.Length..].Split('"').SelectMany((part, i) =>
                    i % 2 == 0 ? part.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [part]).ToArray()));
        }
    }

    [Fact]
    public void ParserReportsIoAndLegacyRequirements()
    {
        CliCommand Parse(params string[] args) => Assert.IsType<CliParsed.Command>(Cli.Parse(args)).Value;
        var import = Parse("settings", "import", "example.json", "--yes");
        Assert.Equal(new CliInput(CliInputKind.File, "example.json"), import.NeedsInput);
        Assert.True(import.NeedsApp);
        var export = Parse("settings", "export", "example.json");
        Assert.Equal("example.json", export.WritesFile);
        Assert.False(export.NeedsApp);
        Assert.Equal(new CliInput(CliInputKind.Secret), Parse("servers", "login", "1111", "--token-stdin").NeedsInput);
        var legacy = Parse("--topic=Notes", "--send", "notes.txt");
        Assert.True(legacy.MayStartApp);
        Assert.Equal(new[] { "notes.txt" }, legacy.Files);
    }

    [Fact]
    public void PermissionsUseTheSwiftIdentityAndFollowAddressAndName()
    {
        var server = new ServerConfig { Url = "https://ntfy.example/" };
        var config = new AppConfig { Servers = [server] };
        var topic = new TopicConfig { ServerId = server.Id, Topic = "example-secret", Label = "Notes" };
        Assert.False(config.CommandsMayRead(topic));
        Assert.False(config.CommandsMaySend(topic));
        Assert.Equal("257f704b0ed94af5e09e4b42bc254f4ac116a20d25fb1c09ca9d036a1cee3150", config.CommandIdentity(topic));
        topic.CommandsReadFor = topic.CommandsSendFor = config.CommandIdentity(topic);
        topic.Label = "Different label";
        Assert.True(config.CommandsMayRead(topic));
        Assert.True(config.CommandsMaySend(topic));
        topic.Topic += "-changed";
        Assert.False(config.CommandsMayRead(topic));
        topic.Topic = "example-secret";
        server.Url += "different";
        Assert.False(config.CommandsMaySend(topic));
    }

    [Fact]
    public void CommandAddressKeepsFoundationSpellingAndUsesStoredHistoryProvenance()
    {
        var server = new ServerConfig { Url = " HTTPS://EXAMPLE.COM:443/a/../Some%2fpath/ " };
        Assert.Equal("HTTPS://EXAMPLE.COM:443/a/../Some%2fpath", server.CommandAddress);
        server.Url = "https://éxample.example/a b/";
        Assert.Equal("https://xn--xample-9ua.example/a%20b", server.CommandAddress);
        server.Url = "https://name:password@ntfy.example";
        Assert.Null(server.CommandAddress);

        var state = Fixture();
        var topic = state.Config.Topics[0];
        var ntfy = new NtfyMessage { Id = "made-up", Time = 1, Event = "message", Topic = topic.Topic, Message = "Example message" };
        var message = new RecentItem(new IncomingMessage(topic.ServerId, topic, ntfy, ClipKind.Text, Handling.Live, false, Now))
            { ServerAddress = "https://ntfy.example/" };
        topic.CommandsReadFor = state.Config.CommandIdentity(topic);
        var work = Assert.IsType<CliOutcome.Work>(Run(["messages", "list", "--json"], state)).Value;
        string Read() => Cli.Finish(work, new CliWorkResult.Messages([CliMessage.FromRecent(message)]), state, Context(), true).Out;
        Assert.DoesNotContain("Example message", Read(), StringComparison.Ordinal);
        message.CommandAddress = "https://ntfy.example";
        Assert.Contains("Example message", Read(), StringComparison.Ordinal);
        message.CommandAddress = "https://ntfy.example/old-path";
        Assert.DoesNotContain("Example message", Read(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-12-30T10:15:00+02:00")]
    [InlineData("2026-12-30T10:15:00+0200")]
    [InlineData("2026-12-30T10:15:00+02")]
    [InlineData("2026-12-30T08:15:00.123456789Z")]
    public void IsoDeadlineUsesTheSuppliedZone(string time)
    {
        var result = Assert.IsType<CliOutcome.SaveConfig>(Run(["pause", "--until", time], Fixture()));
        Assert.Equal("pausedUntil: null → 2026-12-30T08:15:00Z\n", result.Reply.Out);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public void CliUsesOrdinalMatchingAndInvariantOutput(string culture)
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var state = Fixture();
            state.Config.Topics[0].Label = "INFO";
            var answer = Assert.IsType<CliOutcome.Answer>(Run(["TOPICS", "SHOW", "info", "--JSON"], state)).Value;
            Assert.Contains("\"id\": \"ABCDEF22-0000-0000-0000-000000000000\"", answer.Out);
            Assert.Contains("\"alerts.1.timeoutSec\": 20", answer.Out);
            Assert.Equal(1, Assert.IsType<CliOutcome.Answer>(Run(["topics", "show", "ınfo"], state)).Value.Exit);
            Assert.Equal(new CliAnswer(Out: "{\n  \"version\": \"1.2.3\"\n}\n"),
                Assert.IsType<CliParsed.Answer>(Cli.Parse(["--VERSION", "--JSON"], "1.2.3")).Value);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void WritingUsesUtf8SortSwiftNumbersAndScalarCleaning()
    {
        using var doc = JsonDocument.Parse("""{"😀":1e-7,"":1.25,"zero":-0.0,"large":1e21,"integer":2.0,"path":"a/b"}""");
        Assert.Equal("""{"integer":2,"large":1e21,"path":"a/b","zero":0,"":1.25,"😀":1e-7}""",
            CliOutput.WriteJson(doc.RootElement, pretty: false));
        Assert.Equal("A😀\t\nB", CliOutput.Clean("A😀\t\r\n\u007f\u0085\u2028\u2029\ud800B\udc00", multiline: true));
    }

    [Fact]
    public void SendAndCredentialInputHandleCrLf()
    {
        var state = Fixture();
        var topic = state.Config.Topics[0];
        topic.CommandsSendFor = state.Config.CommandIdentity(topic);
        var send = Assert.IsType<CliWork.Send>(Assert.IsType<CliOutcome.Work>(Run(
            ["send", "--topic", "Notes", "--text=-", "--", "z.txt", "-b.txt"], state, "one\r\ntwo")).Value);
        Assert.Equal("one\ntwo", send.Request.Text);
        Assert.Equal(new[] { "z.txt", "-b.txt" }, send.Request.Files);
        Assert.Equal(3, send.Request.Count);
        state.Config.Commands.AllowProtected = true;
        var login = Assert.IsType<CliOutcome.SaveConfig>(Run(["servers", "login", "abcdef11", "--token-stdin"], state, "NEW_TOKEN\r\n"));
        Assert.Equal("NEW_TOKEN", login.Config.Servers[0].Auth.Token);
    }

    internal static CliState Fixture(bool allow = false)
    {
        using var doc = JsonDocument.Parse("""
            {"servers":[{"id":"ABCDEF11-0000-0000-0000-000000000000","url":"https://ntfy.example","auth":{"type":"token","token":"TOKEN_MARKER"}}],
             "topics":[{"id":"ABCDEF22-0000-0000-0000-000000000000","serverId":"ABCDEF11-0000-0000-0000-000000000000",
                        "topic":"TOPIC_MARKER","label":"Notes","command":{"command":"COMMAND_MARKER"},"alerts":{}}]}
            """);
        var config = AppConfig.FromJson(doc.RootElement);
        config.Commands.AllowProtected = allow;
        return new CliState(config, Live: new CliLive(), Version: "1.2.3");
    }

    internal static CliOutcome Run(string[] args, CliState state, string? input = null) =>
        Cli.Run(Assert.IsType<CliParsed.Command>(Cli.Parse(args)).Value, input, state, Context());

    [Fact]
    public void EqualCollectionsAreFreeAndUnknownChangesFailClosed()
    {
        var before = Fixture(allow: true);
        var topic = before.Config.Topics[0];
        topic.Popup.Card = new PluginCard { ProviderId = "com.example.card", Params = new() { ["nested"] = Element("""{"a":[1,"x"]}""") } };
        topic.Alerts["1"] = topic.Alerts["1"] with { Extra = new() { ["foreign"] = Element("[1,2]") } };
        before.Config.Plugins.Grants["com.example.card"] = new() { Permissions = ["storage"], Consented = ["storage"], Source = "bundled" };
        before.Config.Extra = new() { ["foreign"] = Element("""{"nested":[1,2]}""") };
        var after = before.Config.Clone();
        Assert.Equal(CliProtectionKind.Free, Cli.Protection(before, after, before.Rules).Kind);
        after.Topics[0].Alerts["1"].Extra!["foreign"] = Element("[1,3]");
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(before, after, before.Rules).Kind);
        after = before.Config.Clone();
        after.Extra!["foreign"] = Element("""{"nested":[1,3]}""");
        Assert.Equal(CliProtectionKind.UserOnly, Cli.Protection(before, after, before.Rules).Kind);
        var edit = Assert.IsType<CliOutcome.SaveConfig>(Run(["topics", "set", "Notes", "alerts.1.timeoutSec", "21"], before));
        Assert.True(JsonElement.DeepEquals(topic.Alerts["1"].Extra!["foreign"], edit.Config.Topics[0].Alerts["1"].Extra!["foreign"]));
        Assert.Equal(20, topic.Band(1).TimeoutSec);
    }

    internal static JsonElement Element(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
