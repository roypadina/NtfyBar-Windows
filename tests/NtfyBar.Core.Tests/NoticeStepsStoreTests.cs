using System.Text.Json;
using System.Text.Json.Nodes;
using NtfyBar.Core;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.Core.Tests;

public class NoticeStepsStoreTests
{
    private static readonly DateTimeOffset Now = CoreCases.Now;
    private static NoticeStep Step(string what, string? code = null) => new(Now, what, NoticeWho.App, code);
    private static RecentList List() => new(Retention.MaxCount, perTopic: true);

    [Theory]
    [InlineData("history-v1.17.1.json")]
    [InlineData("history-legacy-array.json")]
    public void UpgradePreservesEveryLegacyFieldAndJournalEntry(string fixture)
    {
        using var dir = new TempDir();
        using var original = Fixture(fixture);
        var array = original.RootElement.ValueKind == JsonValueKind.Array;
        var expected = array ? original.RootElement : original.RootElement.GetProperty("items");
        var config = FixtureConfig(expected);
        var protector = new XorProtector();
        var store = new ConfigStore(dir.Path, protector);
        File.WriteAllBytes(store.RecentPath, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(original)));
        var future = new NoticeStep(Now, "future-action", "future-person", "future-code", "example name", Now.AddHours(1));

        for (var pass = 0; pass < 3; pass++)
        {
            var loaded = store.ReadHistory(config)!.Value;
            Assert.Null(store.DamagedHistory);
            Assert.Equal(6, loaded.Items.Count);
            Assert.Equal(array ? 0 : 2, loaded.Deleted.Count);
            Assert.Equal(array ? 0 : 1, loaded.PendingCommands.Count);
            Assert.Equal(array ? 0 : 1, loaded.PendingAttachments.Count);
            Assert.Equal(array ? 0 : 1, loaded.PendingDispatches.Count);
            Assert.Equal(array ? 0 : 17, loaded.ClipboardOrder);

            var list = List();
            list.Load(loaded.Items, loaded.Deleted);
            foreach (var item in list.Items)
            {
                if (pass < 2) Assert.Empty(item.Steps);
                else Assert.Equal(future, Assert.Single(item.Steps));
                if (pass == 1) list.AddStep(item.Key, future);
            }
            Save(store, list, loaded);
            var disk = JsonNode.Parse(protector.Unprotect(File.ReadAllBytes(store.RecentPath)))!.AsObject();
            foreach (var row in disk["items"]!.AsArray())
            {
                Assert.Equal(pass > 0, row!.AsObject().Remove("steps"));
            }
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), disk["items"]));
            if (array) continue;
            var old = JsonNode.Parse(original.RootElement.GetRawText());
            Assert.True(JsonNode.DeepEquals(old, disk));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("{}")]
    [InlineData("[null,42,[],{}, {\"at\":\"later\",\"what\":\"shown\",\"who\":\"app\"}]")]
    [InlineData("[{\"at\":null,\"what\":\"shown\",\"who\":\"app\"}]")]
    [InlineData("[{\"at\":\"2026-01-01T00:00:00Z\",\"what\":{},\"who\":\"app\"}]")]
    [InlineData("[{\"at\":\"2026-01-01T00:00:00Z\",\"what\":\"shown\",\"who\":null}]")]
    [InlineData("[{\"at\":\"2026-01-01T00:00:00Z\",\"what\":\"shown\",\"who\":\"app\",\"code\":[]}]")]
    [InlineData("[{\"at\":\"2026-01-01T00:00:00Z\",\"what\":\"shown\",\"who\":\"app\",\"name\":{}}]")]
    [InlineData("[{\"at\":\"2026-01-01T00:00:00Z\",\"what\":\"shown\",\"who\":\"app\",\"until\":42}]")]
    [InlineData("deep")]
    [InlineData("deepObject")]
    [InlineData("huge")]
    public void MalformedStepsNeverDamageAHistoryOrItsPendingRows(string value)
    {
        const string good = """{"at":"2026-01-01T00:00:00Z","what":"shown","who":"app"}""";
        value = value switch
        {
            "deep" => new string('[', 150) + "1" + new string(']', 150),
            "deepObject" => "[{\"at\":" + new string('[', 150) + "1" + new string(']', 150) + "}]",
            "huge" => "[" + string.Join(",", Enumerable.Repeat(good, 1000)) + "]",
            _ => value,
        };
        using var dir = new TempDir();
        using var fixture = Fixture("history-v1.17.1.json");
        var config = FixtureConfig(fixture.RootElement.GetProperty("items"));
        var store = new ConfigStore(dir.Path);
        var disk = fixture.RootElement.GetRawText().Replace("\"serverId\":", $"\"steps\":{value},\"serverId\":");
        File.WriteAllText(store.RecentPath, disk);
        var loaded = store.ReadHistory(config)!.Value;
        Assert.Null(store.DamagedHistory);
        Assert.Equal(6, loaded.Items.Count);
        Assert.All(loaded.Items, row => Assert.Empty(row.Steps));
        Assert.Null(Assert.Single(loaded.PendingCommands).Message.Steps);
        Assert.Null(Assert.Single(loaded.PendingAttachments).Message.Steps);
        Assert.Null(Assert.Single(loaded.PendingDispatches).Message.Steps);
    }

    [Fact]
    public void GoodStepsBesideBadOnesSurviveASave()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        var row = CoreCases.Item(topic);
        store.SaveRecent([row]);
        const string steps = """
            "steps":[null,{"at":"2026-01-01T00:00:00Z","what":"future","who":"who","code":"code"},{"at":"bad"}],
            """;
        File.WriteAllText(store.RecentPath, File.ReadAllText(store.RecentPath).Insert(2, steps));
        var loaded = Assert.Single(store.LoadRecent(config));
        var step = Assert.Single(loaded.Steps);
        Assert.Equal(("future", "who", "code"), (step.What, step.Who, step.Code));
        store.SaveRecent([loaded]);
        using var saved = JsonDocument.Parse(File.ReadAllBytes(store.RecentPath));
        Assert.Equal("future", saved.RootElement[0].GetProperty("steps")[0].GetProperty("what").GetString());
    }

    [Fact]
    public void PendingCopiesNeverWriteSteps()
    {
        using var dir = new TempDir();
        var (_, topic, _) = CoreCases.Setup();
        var list = List();
        var item = CoreCases.Item(topic);
        list.Insert(item);
        list.AddStep(item.Key, Step(Shown, "popup"));
        var row = StoredRecent.WithSteps(item);
        var store = new ConfigStore(dir.Path);
        store.SaveHistory(new([row], [],
            [new(Guid.NewGuid(), new("echo example"), row, "Example", null, Waiting: true)],
            [new(Guid.NewGuid(), row, null, false, true)],
            PendingDispatches: [new(row, false, true)]));
        using var json = JsonDocument.Parse(File.ReadAllBytes(store.RecentPath));
        Assert.True(json.RootElement.GetProperty("items")[0].TryGetProperty("steps", out _));
        foreach (var field in new[] { "pendingCommands", "pendingAttachments", "pendingDispatches" })
            Assert.False(json.RootElement.GetProperty(field)[0].GetProperty("message").TryGetProperty("steps", out _));
    }

    [Fact]
    public void StepLimitKeepsFirstAndMostRecentAndRejectsReusedId()
    {
        var (_, topic, _) = CoreCases.Setup();
        var list = List();
        var item = CoreCases.Item(topic);
        Assert.True(list.Insert(item));
        var before = list.Version;
        for (var i = 0; i < 53; i++) list.AddStep(item.Key, Step(Shown, i.ToString()), item);
        var oldView = item.Steps;
        Assert.Equal(before + 53, list.Version);
        Assert.Equal(50, oldView.Count);
        Assert.Equal(new[] { "0" }.Concat(Enumerable.Range(4, 49).Select(i => i.ToString())), oldView.Select(s => s.Code));
        list.AddStep(item.Key, Step(Acted));
        Assert.Equal("52", oldView[^1].Code);

        var later = new RecentItem(item.Message with { ReceivedAt = Now.AddMinutes(1) });
        list.Load([later]);
        list.AddStep(item.Key, Step(Shown), item);
        list.AddStep(new(topic.Id, "missing"), Step(Shown));
        Assert.Empty(later.Steps);
        var separateCopy = new RecentItem(later.Message);
        list.AddStep(later.Key, Step(Shown), separateCopy);
        Assert.Single(later.Steps);
    }

    [Fact]
    public void UndoOfMarkReadGivesAFullTimelineItsDisplacedStepBack()
    {
        var (_, topic, _) = CoreCases.Setup();
        var list = List();
        var item = CoreCases.Item(topic);
        Assert.True(list.Insert(item));
        for (var i = 0; i < 50; i++) list.AddStep(item.Key, Step(Shown, i.ToString()), item);
        var full = item.Steps.ToArray();
        var marked = list.MarkRead(new());
        Assert.Equal(50, item.Steps.Count);
        Assert.True(list.UndoMarkRead(marked));
        Assert.Equal(full, item.Steps);
    }

    [Fact]
    public void DeleteUndoRestoresStepsButClearInvalidatesTheUndo()
    {
        var (_, topic, other) = CoreCases.Setup();
        var list = List();
        var first = CoreCases.Item(topic);
        var second = CoreCases.Item(other);
        list.Load([first, second]);
        var shown = Step(Shown, "popup");
        list.AddStep(first.Key, shown);
        Assert.True(list.Delete(first));
        list.Restore(first);
        Assert.Equal(shown, Assert.Single(list.Find(first.TopicId, first.Id)!.Steps));
        Assert.True(list.Delete(first));
        Assert.True(list.Delete(second));
        list.Clear(topic.Id); // The topic contains only the deletion marker.
        list.Restore(first);
        list.Restore(second);
        Assert.Null(list.Find(first.TopicId, first.Id));
        Assert.False(list.Insert(first)); // Clearing must leave replay protection in place.
        Assert.Same(second, list.Find(second.TopicId, second.Id));
    }

    [Fact]
    public void InterruptFollowsTheLastRelevantStepAndChangesTheVersionOnce()
    {
        var (_, topic, _) = CoreCases.Setup();
        var popup = Step(Shown, "popup");
        var banner = Step(Shown, "banner");
        var interrupted = Step(Interrupted, "quit");
        var joined = Step(Joined);
        var cases = new (NoticeStep[] Steps, bool Open)[]
        {
            ([popup, banner, joined], true), ([banner], false), ([Step(ShownAgain)], true),
            ([Step(Snoozed)], true), ([popup, Step(NotShown)], false),
            ([popup, Step(TimedOut), joined], false), ([popup, Step(Acted)], false),
            ([popup, Step(Closed)], false), ([popup, Step(Dismissed)], false),
            ([popup, interrupted, joined], false), ([interrupted, popup], true), ([], false),
        };
        var list = List();
        var rows = cases.Select((_, i) => CoreCases.Item(topic, i.ToString())).ToArray();
        list.Load(rows);
        for (var i = 0; i < rows.Length; i++)
            foreach (var step in cases[i].Steps) list.AddStep(rows[i].Key, step);
        var version = list.Version;
        var at = Now.AddHours(1);
        list.InterruptOpen(at);
        for (var i = 0; i < rows.Length; i++)
            Assert.Equal(cases[i].Open ? cases[i].Steps.Append(interrupted with { At = at }) : cases[i].Steps, rows[i].Steps);
        Assert.Equal(version + 1, list.Version);
        list.InterruptOpen(at.AddSeconds(1));
        Assert.Equal(version + 1, list.Version);
    }

    [Theory]
    [InlineData(0, 3, 6)]
    [InlineData(5, 3, 3)]
    [InlineData(2, 3, 4)]
    [InlineData(10, 10, 0)]
    public void PurgeCountAndPurgeUseTheSameBoundary(int keep, int days, int expected)
    {
        var (_, topic, _) = CoreCases.Setup();
        var list = List();
        for (var day = 0; day < 6; day++)
            list.Insert(CoreCases.Item(topic, $"day-{day}", time: Now.AddDays(-day - 1).ToUnixTimeSeconds()));
        Assert.Equal(expected, list.PurgeCount(topic.Id, keep, days, Now));
        list.Purge(topic.Id, keep, days, Now);
        Assert.Equal(6 - expected, list.Count());
    }

    [Fact]
    public void FailedAtomicWriteAndUnwritableDestinationKeepThePreviousBytes()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, new XorProtector());
        var list = List();
        var item = CoreCases.Item(topic);
        list.Insert(item);
        store.SaveHistory(list.Snapshot().Data);
        var old = File.ReadAllBytes(store.RecentPath);
        list.AddStep(item.Key, Step(Shown, "popup"));
        var pending = list.Snapshot().Data;
        Assert.Throws<IOException>(() => store.SaveHistory(pending, () => throw new IOException("test checkpoint")));
        Assert.Equal(old, File.ReadAllBytes(store.RecentPath));
        Assert.Empty(Assert.Single(store.LoadRecent(config)).Steps);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));

        var backup = dir.File("previous.dat");
        File.Move(store.RecentPath, backup);
        Directory.CreateDirectory(store.RecentPath);
        Assert.True(Record.Exception(() => store.SaveHistory(pending)) is IOException or UnauthorizedAccessException);
        Assert.Equal(old, File.ReadAllBytes(backup));
        Directory.Delete(store.RecentPath);
        File.Move(backup, store.RecentPath);
        store.SaveHistory(pending);
        Assert.Equal("popup", Assert.Single(Assert.Single(store.LoadRecent(config)).Steps).Code);
    }

    internal static void Save(ConfigStore store, RecentList list, ConfigStore.LoadedHistory loaded)
    {
        store.SaveHistory(list.Snapshot().Data with
        {
            PendingCommands = loaded.PendingCommands.Count == 0 ? null : loaded.PendingCommands,
            PendingAttachments = loaded.PendingAttachments.Count == 0 ? null : loaded.PendingAttachments,
            PendingDispatches = loaded.PendingDispatches.Count == 0 ? null : loaded.PendingDispatches,
            ClipboardOrder = loaded.ClipboardOrder,
        });
    }

    private static JsonDocument Fixture(string file)
    {
        using var stream = typeof(NoticeStepsStoreTests).Assembly.GetManifestResourceStream(file)!;
        return JsonDocument.Parse(stream);
    }

    private static AppConfig FixtureConfig(JsonElement rows)
    {
        var topics = rows.EnumerateArray().Select(row => new TopicConfig
        {
            Id = row.GetProperty("topicId").GetGuid(),
            Topic = row.GetProperty("message").GetProperty("topic").GetString()!,
            ServerId = row.GetProperty("serverId").GetGuid(),
        }).DistinctBy(topic => topic.Id).ToList();
        return new AppConfig { Topics = topics };
    }
}
