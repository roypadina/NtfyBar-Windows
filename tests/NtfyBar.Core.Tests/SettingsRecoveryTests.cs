using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class SettingsRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableHistoryReportsTheKeptFileAndSavesNewMessages(bool encrypted)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, encrypted ? new ProtectOnly() : null);
        store.SaveConfig(config);
        if (encrypted) store.SaveRecent([CoreCases.Item(topic)]);
        else File.WriteAllText(store.RecentPath, "{");
        var oldBytes = File.ReadAllBytes(store.RecentPath);

        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        Assert.Empty(engine.History.Items);
        AssertBackup(dir, engine, oldBytes);

        engine.History.Add(CoreCases.Item(topic, "new").Message);
        engine.FlushHistory();
        var reader = new ConfigStore(dir.Path, encrypted ? new XorProtector() : null);
        Assert.Equal("new", Assert.Single(reader.LoadRecent(config)).Id);
        AssertBackup(dir, engine, oldBytes);
    }

    [Fact]
    public async Task FailedHistoryArchiveIsReportedWhenTheFirstSaveKeepsTheFile()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        File.WriteAllText(store.RecentPath, "{");
        var oldBytes = File.ReadAllBytes(store.RecentPath);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now,
            reloadInterval: TimeSpan.FromMilliseconds(40));
        var reported = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DamagedHistoryChanged += () => reported.TrySetResult(engine.DamagedHistory);

        if (OperatingSystem.IsWindows())
        {
            using var file = File.Open(store.RecentPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            StartWithArchiveBlocked();
        }
        else
        {
            var mode = File.GetUnixFileMode(dir.Path);
            File.SetUnixFileMode(dir.Path, mode & ~UnixFileMode.UserWrite);
            try { StartWithArchiveBlocked(); }
            finally { File.SetUnixFileMode(dir.Path, mode); }
        }

        engine.History.Add(CoreCases.Item(topic, "new").Message);
        engine.FlushHistory();
        AssertBackup(dir, engine, oldBytes);
        Assert.Equal("new", Assert.Single(store.LoadRecent(config)).Id);
        Assert.Equal(engine.DamagedHistory, await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        void StartWithArchiveBlocked()
        {
            Assert.True(engine.Start());
            Assert.Null(engine.DamagedHistory);
            Assert.False(reported.Task.IsCompleted);
            Assert.Empty(Directory.GetFiles(dir.Path, "recent.dat.*.bak"));
            Assert.Equal(oldBytes, File.ReadAllBytes(store.RecentPath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrHealthyHistoryDoesNotReportDamageEvenWithDamagedState(bool healthy)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        if (healthy) store.SaveRecent([CoreCases.Item(topic)]);
        File.WriteAllText(store.StatePath, "{");
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        Assert.Null(engine.DamagedHistory);
        Assert.Empty(Directory.GetFiles(dir.Path, "recent.dat.*.bak"));
        Assert.Single(Directory.GetFiles(dir.Path, "state.json.*.bak"));
        Assert.Equal(healthy ? 1 : 0, engine.History.Items.Count);
    }

    private static void AssertBackup(TempDir dir, Engine engine, byte[] oldBytes)
    {
        var backup = Assert.Single(Directory.GetFiles(dir.Path, "recent.dat.*.bak"));
        Assert.Equal(Path.GetFileName(backup), engine.DamagedHistory);
        Assert.Equal(oldBytes, File.ReadAllBytes(backup));
    }

    internal sealed class ProtectOnly : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => new XorProtector().Protect(plain);
        public byte[] Unprotect(byte[] cipher) => throw new CryptographicException();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("\"ftp://ntfy.example\"")]
    [InlineData("\"ntfy.example\"")]
    public void InvalidServerAddressNeverReplacesTheAuthenticatedSubscription(string? url)
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        config.Servers[0].Auth = ServerAuth.WithToken("example-token");
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveConfig(config);
        var server = new FakeNtfy();
        using var engine = new Engine(store, handler: server.Handler);
        Assert.True(engine.Start());
        var settings = JsonNode.Parse(File.ReadAllText(store.ConfigPath))!;
        var diskServer = settings["servers"]![0]!.AsObject();
        if (url is null) diskServer.Remove("url");
        else diskServer["url"] = JsonNode.Parse(url);
        File.WriteAllText(store.ConfigPath, settings.ToJsonString());
        Assert.False(engine.ReloadFromDisk());
        var request = Assert.Single(server.StreamRequests);
        Assert.Equal("ntfy.example", request.Uri.Host);
        Assert.Equal("Bearer example-token", request.Header("Authorization"));
    }

    [Theory]
    [InlineData(null, "[]")]
    [InlineData("[]", null)]
    [InlineData("{}", "[]")]
    [InlineData("[]", "{}")]
    [InlineData("[{\"label\":\"Example\"}]", "[]")]
    [InlineData("[{\"topic\":4}]", "[]")]
    [InlineData("[{\"topic\":\"example-topic\"}]", "[]")]
    public void IncompleteCollectionsKeepTheLastGoodSettings(string? topics, string? servers)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRecent([CoreCases.Item(topic)]);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        var partial = new JsonObject();
        if (topics is not null) partial["topics"] = JsonNode.Parse(topics);
        if (servers is not null) partial["servers"] = JsonNode.Parse(servers);
        File.WriteAllText(store.ConfigPath, partial.ToJsonString());
        Assert.False(engine.ReloadFromDisk());
        Assert.Equal("abc", Assert.Single(engine.History.Items).Id);
        Assert.Equal(topic.Id, engine.Config.Topics[0].Id);
    }

    [Theory]
    [InlineData("servers")]
    [InlineData("topics")]
    public void AValidAddressOrTopicNameCannotSubstituteForItsStoredId(string collection)
    {
        using var dir = new TempDir();
        var (config, _, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var settings = JsonNode.Parse(File.ReadAllText(store.ConfigPath))!;
        settings[collection]![0]!.AsObject().Remove("id");
        File.WriteAllText(store.ConfigPath, settings.ToJsonString());
        Assert.Null(store.LoadConfig());
    }

    [Fact]
    public void DeletingConfigWhileRunningKeepsSubscriptionsUntilAnExplicitEmptyTopicsList()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRecent([CoreCases.Item(topic)]);
        SaveCursor(store, topic);
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        File.Delete(store.ConfigPath);
        Assert.True(engine.ReloadFromDisk());
        engine.UpdateConfig(c => c.PausedUntil = MuteTime.Always);
        var saved = Assert.IsType<AppConfig>(store.LoadConfig());
        Assert.Equal(config.Topics.Select(t => t.Id), saved.Topics.Select(t => t.Id));
        Assert.Equal(MuteTime.Always, saved.PausedUntil);
        Assert.Single(engine.History.Items);
        Assert.Single(store.LoadState());

        saved.Topics.Clear();
        store.SaveConfig(saved);
        Assert.True(engine.ReloadFromDisk());
        engine.FlushHistory();
        Assert.Empty(engine.History.Items);
        Assert.Empty(store.LoadState());
        Assert.Empty(Directory.GetFiles(dir.Path, "*.bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultsArchiveBothDeliveryFilesAndNeverOverwriteTheBackups(bool repair)
    {
        using var dir = new TempDir();
        var (_, topic, _) = CoreCases.Setup();
        var log = new CapturingLog();
        var store = new ConfigStore(dir.Path, new XorProtector(), log);

        for (var i = 1; i <= 2; i++)
        {
            store.SaveRecent([CoreCases.Item(topic, $"example-{i}")]);
            SaveCursor(store, topic, CoreCases.T + i);
            var recent = File.ReadAllBytes(store.RecentPath);
            var state = File.ReadAllBytes(store.StatePath);
            if (repair) File.WriteAllText(store.ConfigPath, "{");
            using (var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now))
            {
                Assert.Equal(!repair, engine.Start());
                if (repair) engine.UpdateConfig(c => c.PausedUntil = MuteTime.Always, repairInvalid: true);
                Assert.Null(engine.DamagedHistory);
                Assert.Empty(engine.Config.Topics);
                Assert.Empty(engine.History.Items);
                engine.FlushHistory();
            }
            var recentBackups = Directory.GetFiles(dir.Path, "recent.dat.*.bak");
            var stateBackups = Directory.GetFiles(dir.Path, "state.json.*.bak");
            Assert.Equal(i, recentBackups.Length);
            Assert.Equal(i, stateBackups.Length);
            Assert.Single(recentBackups, path => File.ReadAllBytes(path).SequenceEqual(recent));
            Assert.Single(stateBackups, path => File.ReadAllBytes(path).SequenceEqual(state));
        }
        Assert.Equal(4, log.Lines.Count(line => line.Contains("was set aside", StringComparison.Ordinal)));
    }

    [Fact]
    public void NullAndDamagedEntriesDoNotHideValidHistoryAndBookmarks()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        var good = JsonSerializer.SerializeToNode(StoredRecent.From(CoreCases.Item(topic)), Json.Compact)!;
        var broken = good.DeepClone();
        broken["message"]!["tags"] = null;
        File.WriteAllText(store.RecentPath, new JsonObject
        {
            ["items"] = new JsonArray(null, new JsonObject { ["topicId"] = 42 }, broken, good),
            ["deleted"] = new JsonArray(null, new JsonObject { ["id"] = "bad", ["topicId"] = 42 }),
        }.ToJsonString());
        File.WriteAllText(store.StatePath, $$"""
            {
              "{{Guid.NewGuid()}}":null,
              "{{Guid.NewGuid()}}":{"time":"bad","ids":[]},
              "{{topic.ServerId}}":{"time":{{CoreCases.T}},"ids":["abc",null,42],
                "topicIds":[null,{},{"topic":99},{"topic":"{{topic.Topic}}","id":"abc"}]}
            }
            """);
        var server = new FakeNtfy();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        Assert.Equal("abc", Assert.Single(engine.History.Items).Id);
        Assert.Null(engine.DamagedHistory);
        Assert.Equal(CoreCases.T.ToString(), Assert.Single(server.StreamRequests).Query["since"]);
        var cursor = Assert.Single(store.LoadState()).Value;
        Assert.Equal(["abc"], cursor.Ids);
        Assert.Equal(new StreamCursor.CursorId(topic.Topic, "abc"), Assert.Single(cursor.TopicIds!));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.bak"));
    }

    [Theory]
    [InlineData("recent.dat")]
    [InlineData("state.json")]
    public async Task UnreadableWholeFileIsArchivedBeforeNewDataIsWritten(string name)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var log = new CapturingLog();
        var store = new ConfigStore(dir.Path, log: log);
        store.SaveConfig(config);
        File.WriteAllText(dir.File(name), "{truncated");
        var server = new FakeNtfy();
        var stream = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        Assert.True(engine.Start());
        var backup = Assert.Single(Directory.GetFiles(dir.Path, name + ".*.bak"));
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("new", CoreCases.T + 1));
        Assert.True(await Wait.Until(() => engine.History.Find(topic.Id, "new") is not null));
        engine.FlushHistory();
        Assert.Equal("{truncated", File.ReadAllText(backup));
        Assert.Equal("new", Assert.Single(store.LoadRecent(config)).Id);
        Assert.Equal(CoreCases.T + 1, store.LoadState()[topic.ServerId].Time);
        Assert.Contains(log.Lines, line => line.Contains(name + " was set aside", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BareBookmarkIdsAtTheSameSecondStaySeenEvenAfterHistoryEviction(bool partiallyQualified)
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        topic.CopyToClipboard = topic.ProcessMissed = true;
        other.CopyToClipboard = other.ProcessMissed = true;
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRecent([CoreCases.Item(topic, "retained")]);
        store.SaveState(new Dictionary<Guid, StreamCursor>
        {
            [topic.ServerId] = new()
            {
                Time = CoreCases.T, Ids = ["retained", "evicted"],
                TopicIds = partiallyQualified ? [new(topic.Topic, "retained")] : null,
            },
        });
        var server = new FakeNtfy();
        var stream = server.NextStream();
        using var engine = new Engine(store, handler: server.Handler, clock: () => CoreCases.Now);
        var copies = new ConcurrentQueue<string>();
        engine.OnEffects += effects => { foreach (var copy in effects.OfType<Effect.Copy>()) copies.Enqueue(copy.Text); };
        Assert.True(engine.Start());
        stream.Send(Msg.Open(CoreCases.T));
        stream.Send(Msg.Line("new", CoreCases.T, message: "first topic"));
        stream.Send(Msg.Line("evicted", CoreCases.T, message: "never copy this"));
        stream.Send(Msg.Line("new", CoreCases.T, other.Topic, message: "second topic"));
        Assert.True(await Wait.Until(() => copies.Contains("second topic")));
        Assert.Equal(["first topic", "second topic"], copies);
        Assert.Null(engine.History.Find(topic.Id, "evicted"));
        engine.FlushHistory();
        Assert.True(store.LoadState()[topic.ServerId].HasSeen(Msg.Make("evicted", CoreCases.T)));
    }

    private static void SaveCursor(ConfigStore store, TopicConfig topic, long? time = null) =>
        store.SaveState(new Dictionary<Guid, StreamCursor> { [topic.ServerId] = new() { Time = time ?? CoreCases.T, Ids = ["abc"] } });
}
