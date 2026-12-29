using System.Text;
using System.Text.Json.Nodes;

namespace NtfyBar.Core.Tests;

public class DraftPersistenceTests
{
    [Fact]
    public void DraftsRoundTripThroughProtectedStorageAndAreTakenOnce()
    {
        using var dir = new TempDir();
        var protector = new XorProtector();
        var store = new ConfigStore(dir.Path, protector);
        var topic = new TopicConfig { Topic = "example", ServerId = Guid.NewGuid() };
        var original = SettingsMerge.Snapshot(topic);
        topic.Label = "New label";
        var rule = new Rule("Example") { MatchMode = MatchMode.Any, TopicIds = [topic.Id] };
        var drafts = new Drafts
        {
            Publish = new("A private message", ["missing.txt"], "A title", "a, b", 5, topic.Id),
            Topics = [new(original, topic, true, TopicConfig.PlanShape.Custom, 4)],
            Rules = [new(SettingsMerge.Snapshot(rule), rule, false)],
            Servers = [new(topic.ServerId, false, "https://relay.example", AuthTypes.Basic, "reader", true)],
            SelectedTopic = topic.Id,
            SelectedRule = rule.Id,
            SelectedServer = topic.ServerId,
            NewMarketplace = "https://catalog.example",
            Report = new("Bug", "Example report", "Draft details", true),
        };

        store.SaveDrafts(drafts);
        var bytes = File.ReadAllBytes(store.DraftsPath);
        Assert.DoesNotContain("A private message", Encoding.UTF8.GetString(bytes));
        Assert.Contains("A private message", Encoding.UTF8.GetString(protector.Unprotect(bytes)));

        var restored = Assert.IsType<Drafts>(store.TakeDrafts());
        Assert.Equal(drafts.Publish with { Files = restored.Publish!.Files }, restored.Publish);
        Assert.Equal(drafts.Publish.Files, restored.Publish.Files);
        var edit = Assert.Single(restored.Topics);
        Assert.True(JsonNode.DeepEquals(original, edit.Original));
        Assert.Equal("New label", edit.Draft.Label);
        Assert.True(edit.IsNew);
        Assert.Equal(TopicConfig.PlanShape.Custom, edit.Shape);
        Assert.Equal(4, edit.Threshold);
        Assert.Equal(rule.TopicIds, Assert.Single(restored.Rules).Draft.TopicIds);
        Assert.Equal(MatchMode.Any, restored.Rules[0].Draft.MatchMode);
        Assert.Equal(drafts.Servers, restored.Servers);
        Assert.Equal(drafts.SelectedTopic, restored.SelectedTopic);
        Assert.Equal(drafts.SelectedRule, restored.SelectedRule);
        Assert.Equal(drafts.SelectedServer, restored.SelectedServer);
        Assert.Equal(drafts.NewMarketplace, restored.NewMarketplace);
        Assert.Equal(drafts.Report, restored.Report);
        Assert.False(File.Exists(store.DraftsPath));
        Assert.Null(store.TakeDrafts());
    }

    [Theory]
    [InlineData("https://reader:made-up-pass@relay.example/path?token=made-up-token#made-up-fragment", "https://relay.example/path")]
    [InlineData("broken @ made-up-pass ? made-up-token # made-up-fragment", null)]
    [InlineData("https://relay.example/path", "https://relay.example/path")]
    [InlineData("https://reader:made-up-pass", null)]
    [InlineData("reader:made-up-pass", null)]
    [InlineData("https://relay.example:8443", "https://relay.example:8443")]
    [InlineData("relay.exam", "relay.exam")]
    public void DraftAddressCannotStoreEmbeddedCredentials(string address, string? expected)
    {
        using var dir = new TempDir();
        var protector = new XorProtector();
        var store = new ConfigStore(dir.Path, protector);
        store.SaveDrafts(new() { Servers = [new(Guid.NewGuid(), true, address, AuthTypes.Basic, "reader", true)], NewMarketplace = address });

        var plain = Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(store.DraftsPath)));
        Assert.DoesNotContain("made-up-pass", plain);
        Assert.DoesNotContain("made-up-token", plain);
        Assert.DoesNotContain("made-up-fragment", plain);
        var drafts = store.TakeDrafts()!;
        Assert.Equal(expected, Assert.Single(drafts.Servers).Url);
        Assert.Equal(expected, drafts.NewMarketplace);
    }

    [Fact]
    public void EmptyDraftsDeleteTheFile()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveDrafts(new() { Report = new("Bug", "Example report", "", true) });
        Assert.True(File.Exists(store.DraftsPath));
        store.SaveDrafts(new() { SelectedTopic = Guid.NewGuid() });
        Assert.False(File.Exists(store.DraftsPath));
    }

    [Fact]
    public void ALockedFileStaysForTheNextStart()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.SaveDrafts(new() { Report = new("Bug", "Example report", "", true) });
        var locked = new ConfigStore(dir.Path);
        using (File.Open(store.DraftsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(locked.TakeDrafts());
        locked.SaveDrafts(new());
        Assert.Equal("Example report", new ConfigStore(dir.Path).TakeDrafts()!.Report!.Title);
    }

    [Fact]
    public void EditsWithoutTheirSafeguardsAreSkipped()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var rule = new Rule("Example") { TopicIds = [Guid.NewGuid()] };
        store.SaveDrafts(new()
        {
            Rules = [new(SettingsMerge.Snapshot(rule), rule, false)],
            Servers = [new(Guid.NewGuid(), false, null, null, "reader", true)],
            Report = new("Bug", "Example report", "", true),
        });
        var json = JsonNode.Parse(File.ReadAllBytes(store.DraftsPath))!.AsObject();
        json["rules"]![0]!["draft"]!.AsObject().Remove("topicIds");
        json["servers"]![0]!.AsObject().Remove("secretTyped");
        File.WriteAllText(store.DraftsPath, json.ToJsonString());

        var restored = store.TakeDrafts()!;
        Assert.Empty(restored.Rules);
        Assert.Empty(restored.Servers);
        Assert.NotNull(restored.Report);
    }

    [Fact]
    public void AReportWithoutAStoredChoiceDoesNotAttachDetails()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(store.DraftsPath, """{"report":{"kind":"Bug","title":"Example report","details":""}}""");
        Assert.False(store.TakeDrafts()!.Report!.IncludeDetails);
    }

    [Fact]
    public void DamagedEntriesAreSkippedIndependently()
    {
        using var dir = new TempDir();
        var protector = new XorProtector();
        var store = new ConfigStore(dir.Path, protector);
        var topic = new TopicConfig { Topic = "example", ServerId = Guid.NewGuid() };
        store.SaveDrafts(new()
        {
            Publish = new("Keep this", [], "", "", 3, topic.Id),
            Topics = [new(SettingsMerge.Snapshot(topic), topic, false, TopicConfig.PlanShape.Same, 6)],
            Report = new("Feature", "Example report", "", true),
        });
        var json = JsonNode.Parse(protector.Unprotect(File.ReadAllBytes(store.DraftsPath)))!.AsObject();
        json["topics"]!.AsArray().Insert(0, JsonNode.Parse("""{"original": {}, "draft": true}"""));
        json["report"] = 42;
        File.WriteAllBytes(store.DraftsPath, protector.Protect(Encoding.UTF8.GetBytes(json.ToJsonString())));

        var restored = store.TakeDrafts()!;
        Assert.Equal(topic.Id, Assert.Single(restored.Topics).Draft.Id);
        Assert.Equal("Keep this", restored.Publish!.Message);
        Assert.Null(restored.Report);
    }

    [Fact]
    public void UnreadableDraftIsDeletedAndLoggedWithoutContent()
    {
        using var dir = new TempDir();
        var log = new CapturingLog();
        var protector = new XorProtector();
        var store = new ConfigStore(dir.Path, protector, log);
        File.WriteAllBytes(store.DraftsPath, protector.Protect(Encoding.UTF8.GetBytes("private draft")));
        Assert.Null(store.TakeDrafts());
        Assert.False(File.Exists(store.DraftsPath));
        var line = Assert.Single(log.Lines);
        Assert.Contains("drafts.dat", line);
        Assert.DoesNotContain("private draft", line);
    }

    [Fact]
    public async Task SendReportsEachConfirmedPartBeforeStartingTheNext()
    {
        using var dir = new TempDir();
        var server = new ServerConfig { Url = "https://relay.example" };
        var topic = new TopicConfig { ServerId = server.Id, Topic = "example" };
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(new AppConfig { Servers = [server], Topics = [topic] });
        var observedBeforeRequest = new List<SendProgress?>();
        var reported = new List<SendProgress>();
        using var handler = new FakeHandler(request =>
        {
            if (request.Method == HttpMethod.Get) return FakeHandler.Stream(new PushStream());
            observedBeforeRequest.Add(reported.LastOrDefault());
            return observedBeforeRequest.Count == 4 ? FakeHandler.Status(403) : FakeHandler.Json("""{"id":"example"}""");
        });
        using var engine = new Engine(store, handler: handler);
        Assert.True(engine.Start());
        var files = new[] { dir.File("one.txt"), dir.File("two.txt") };
        foreach (var file in files) File.WriteAllText(file, "Example file");

        var result = await engine.SendAsync(topic.Id, "Example text", [1], files, onSent: reported.Add);
        Assert.False(result.Ok);
        Assert.Equal(new SendProgress(true, true, 1), result.Progress);
        Assert.Equal([new(true), new(true, true), new(true, true, 1)], reported);
        Assert.Equal(new SendProgress?[] { null, new(true), new(true, true), new(true, true, 1) },
            observedBeforeRequest);
    }
}
