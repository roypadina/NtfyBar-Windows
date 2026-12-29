using System.Diagnostics;
using Xunit.Abstractions;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class HistoryPortTests(ITestOutputHelper output)
{
    [Fact]
    public void IdentityReadCountsHiddenTopicsAndTextFilter()
    {
        var (_, topic, other) = CoreCases.Setup();
        var history = new RecentList(Retention.MaxCount, perTopic: true);
        var a = CoreCases.Item(topic, "same", body: "need 100% _", priority: 4);
        var b = CoreCases.Item(other, "same", title: "Needle", priority: 5);
        var c = CoreCases.Item(topic, "c", priority: 4, handling: Handling.OwnEcho);
        Assert.True(history.Insert(a));
        Assert.False(history.Insert(CoreCases.Item(topic, "same")));
        Assert.True(history.Insert(b));
        Assert.True(history.Insert(c));
        Assert.Same(a, history.Find(topic.Id, "same"));
        Assert.Same(b, history.Find(other.Id, "same"));
        Assert.Equal([new UnreadCount(topic.Id, 4, 1), new UnreadCount(other.Id, 5, 1)], history.UnreadByTopicAndPriority());
        Assert.Equal(new[] { a }, history.Search("%"));
        Assert.Equal(new[] { a }, history.Search("_"));
        Assert.Equal(new[] { b, a }, history.Page(new HistoryFilter(UnreadOnly: true, Text: "NEED")));
        var filter = new HistoryFilter(UnreadOnly: true) { Hidden = new HashSet<Guid> { other.Id } };
        Assert.Equal(new[] { a }, history.Page(filter));
        Assert.Equal(new[] { b }, history.Page(filter with { TopicId = other.Id }));
        var undo = history.MarkRead(filter);
        Assert.Equal(new[] { a }, undo);
        Assert.Equal(1, history.Unread);
        history.SetRead(undo, false);
        Assert.Equal(2, history.Unread);
        history.SetRead([b], true);
        Assert.Equal(1, history.Unread);
    }

    [Fact]
    public void PagesContinueThroughTiesAndAfterAnAnchorWasDeleted()
    {
        var (_, topic, other) = CoreCases.Setup();
        var history = new RecentList(Retention.MaxCount, perTopic: true);
        RecentItem Add(string id, long time, TopicConfig target)
        {
            var item = CoreCases.Item(target, id, time: time);
            history.Insert(item);
            return item;
        }
        var a = Add("a", 100, topic);
        var b = Add("b", 200, topic);
        var c = Add("c", 200, other);
        var d = Add("d", 200, topic);
        var e = Add("e", 300, topic);
        var filter = new HistoryFilter();
        Assert.Equal(new[] { e, d }, history.Page(filter, limit: 2));
        Assert.True(history.Delete(d));
        Assert.Equal(new[] { c, b }, history.Page(filter, d, 2));
        Assert.Equal(new[] { a }, history.Page(filter, b, 2));
        Assert.Equal(new[] { b, a }, history.Older(topic.Id, 300, 2));
        Assert.Equal(new[] { e, b }, history.Newer(topic.Id, 100, 2));
        Assert.Equal(new[] { b }, history.Newer(topic.Id, 100, 1));
        Assert.Equal(new[] { a }, history.MarkRead(new HistoryFilter(topic.Id), (100, 201), olderThan: b));
        Assert.Equal(2, history.UnreadMatching(new HistoryFilter(topic.Id)));
        history.Restore(d);
        Assert.Equal(new[] { e, d, c, b, a }, history.Page(filter));
    }

    [Fact]
    public void RetentionKeepsNewestByServerTimeAndAgesDeletionMarkers()
    {
        var (_, topic, other) = CoreCases.Setup();
        var history = new RecentList(20, perTopic: true);
        var old = CoreCases.Item(topic, "old", time: CoreCases.T - 10 * 86_400);
        var a = CoreCases.Item(topic, "a", time: CoreCases.T - 9);
        var b = CoreCases.Item(topic, "b", time: CoreCases.T - 3);
        var c = CoreCases.Item(topic, "c", time: CoreCases.T);
        var outside = CoreCases.Item(other, "outside", time: CoreCases.T - 10 * 86_400);
        foreach (var row in new[] { c, b, a, old, outside }) history.Insert(row);
        history.Purge(topic.Id, keep: 2, days: 2, CoreCases.Now);
        Assert.Equal(new[] { c, b }, history.Recent(topic.Id));
        Assert.Same(outside, history.Find(other.Id, "outside"));
        history.Delete(b);
        history.Purge(topic.Id, keep: 2, days: 2, CoreCases.Now.AddDays(1));
        Assert.False(history.Insert(b));
        history.Purge(topic.Id, keep: 2, days: 2, CoreCases.Now.AddDays(2));
        Assert.True(history.Insert(b));
    }

    [Fact]
    public void TombstonesAndRawJsonSurviveEncryptedReopenAndClear()
    {
        using var dir = new TempDir();
        var (config, topic, other) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path, new XorProtector());
        var history = new RecentList(Retention.MaxCount, perTopic: true);
        var attachment = CoreCases.Item(topic, "text", kind: ClipKind.TextAttachment, attachment: new("clip.txt", "https://example.com/f", "text/plain", 12, null));
        attachment.Text = "invented long text";
        var deleted = CoreCases.Item(topic, "deleted");
        var read = CoreCases.Item(other, "read", handling: Handling.OwnEcho);
        foreach (var row in new[] { deleted, attachment, read }) history.Insert(row);
        history.Delete(deleted);
        var raw = attachment.Raw;
        store.SaveHistory(history.Snapshot().Data);
        Assert.DoesNotContain("invented long text", File.ReadAllText(store.RecentPath));
        var (items, markers) = store.ReadHistory(config)!.Value;
        var reopened = new RecentList(Retention.MaxCount, perTopic: true);
        reopened.Load(items, markers);
        Assert.Equal((raw, attachment.Body, attachment.Priority), (reopened.Find(topic.Id, "text")!.Raw, reopened.Find(topic.Id, "text")!.Body, reopened.Find(topic.Id, "text")!.Priority));
        Assert.True(reopened.Find(other.Id, "read")!.Read);
        Assert.False(reopened.Insert(deleted));
        reopened.Restore(deleted);
        Assert.Same(deleted, reopened.Find(topic.Id, "deleted"));
        reopened.Clear(topic.Id);
        Assert.Equal(1, reopened.Count());
        Assert.False(reopened.Insert(deleted));
        Assert.False(reopened.Insert(attachment));
        reopened.Clear();
        Assert.Equal(0, reopened.Count());
        Assert.False(reopened.Insert(read));
    }

    [Fact]
    public void TenThousandMessagesStayIndexedAndCanBeMarkedAndUndone()
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var history = new RecentList(Retention.MaxCount, perTopic: true);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 10_000; i++)
            Assert.True(history.Insert(CoreCases.Item(topic, i.ToString(), time: CoreCases.T + i)));
        var insert = timer.Elapsed;
        timer.Restart();
        for (var i = 0; i < 10_000; i++)
            Assert.NotNull(history.Find(topic.Id, i.ToString()));
        var lookup = timer.Elapsed;
        timer.Restart();
        var filter = new HistoryFilter(topic.Id);
        var first = history.Page(filter, limit: 50);
        var second = history.Page(filter, before: first[^1], limit: 50);
        var pages = timer.Elapsed;
        Assert.Equal("9999", first[0].Id);
        Assert.Equal("9949", second[0].Id);
        timer.Restart();
        var undo = history.MarkRead(filter);
        Assert.Equal(10_000, undo.Count);
        Assert.Equal(0, history.Unread);
        history.SetRead(undo, false);
        Assert.Equal(10_000, history.Unread);
        var mark = timer.Elapsed;
        timer.Restart();
        var store = new ConfigStore(dir.Path, new XorProtector());
        store.SaveHistory(history.Snapshot().Data);
        var save = timer.Elapsed;
        timer.Restart();
        Assert.Equal(10_000, store.ReadHistory(config)!.Value.Items.Count);
        var load = timer.Elapsed;
        output.WriteLine($"10,000 rows | inserts {insert.TotalMilliseconds:F1} ms | indexed lookups {lookup.TotalMilliseconds:F1} ms | two pages {pages.TotalMilliseconds:F1} ms | mark and undo {mark.TotalMilliseconds:F1} ms | encrypted save {save.TotalMilliseconds:F1} ms | load {load.TotalMilliseconds:F1} ms");
        Assert.True(insert + lookup + pages + mark + save + load < TimeSpan.FromSeconds(5));
    }
}
