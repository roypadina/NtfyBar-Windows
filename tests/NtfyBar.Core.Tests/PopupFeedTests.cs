using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class PopupFeedTests
{
    [Fact]
    public void OnePanelChangesBetweenThreadSingleAndBlock()
    {
        var feed = new PopupFeed();
        var first = Note("one") with { Position = PopupPosition.TopCenter };
        var second = Note("two") with { TopicId = Guid.NewGuid() };
        Assert.Equal(PopupMode.Empty, feed.Mode);
        feed.Add(first, AlertStyle.Thread);
        feed.Add(second, AlertStyle.Thread);
        Assert.Equal(PopupMode.Thread, feed.Mode);
        Assert.Equal(["two", "one"], feed.Threads().Select(g => Assert.Single(g).Content.Key));

        var critical = feed.Add(Note("urgent", 5), AlertStyle.Capsule);
        Assert.Equal(PopupMode.Block, feed.Mode);
        Assert.True(feed.IsOpen(critical));
        Assert.False(feed.Toggle("urgent"));
        feed.Remove("one");
        feed.Remove("two");
        Assert.Equal(PopupMode.Single, feed.Mode);
        Assert.Equal(AlertStyle.Capsule, Assert.Single(feed.Items).Style);
        Assert.Equal(PopupPosition.TopCenter, feed.Position);
        feed.Remove("urgent");
        feed.Add(second, AlertStyle.Hairline);
        Assert.Equal(PopupPosition.TopRight, feed.Position);
    }

    [Fact]
    public void ThreadGroupsByTopicIdAndUsesNewestFirst()
    {
        var feed = new PopupFeed();
        var topic = Guid.NewGuid();
        feed.Add(Note("a") with { TopicId = topic, Header = "Old label" }, AlertStyle.Thread);
        feed.Add(Note("b") with { Header = "Builds" }, AlertStyle.Thread);
        feed.Add(Note("c") with { TopicId = topic, Header = "Builds" }, AlertStyle.Thread);
        feed.Add(Note("d") with { Header = "Builds" }, AlertStyle.Thread);

        Assert.Collection(feed.Threads(),
            group => Assert.Equal(["d", "b"], group.Select(e => e.Content.Key)),
            group => Assert.Equal(["c", "a"], group.Select(e => e.Content.Key)));
    }

    [Fact]
    public void RowsStartOpenWhenUrgentOrAloneAndManualTogglesSurviveArrivals()
    {
        var feed = new PopupFeed();
        var high = feed.Add(Note("high", 4), AlertStyle.Hairline);
        Assert.True(feed.IsOpen(high));
        var urgent = feed.Add(Note("urgent", 5), AlertStyle.Island);
        Assert.False(feed.IsOpen(high));
        Assert.True(feed.IsOpen(urgent));
        Assert.True(feed.Toggle("high"));
        Assert.True(feed.Toggle("urgent"));

        var third = feed.Add(Note("next", 4), AlertStyle.Capsule);
        Assert.True(feed.IsOpen(high));
        Assert.False(feed.IsOpen(urgent));
        Assert.False(feed.IsOpen(third));
        Assert.Equal(["next", "urgent", "high"], feed.Rows.Select(e => e.Content.Key));

        feed.RowMode = GroupRows.AlwaysExpanded;
        Assert.All(feed.Rows, e => Assert.True(feed.IsOpen(e)));
        Assert.False(feed.Toggle("next"));
        feed.RowMode = GroupRows.ClickToExpand;
        Assert.False(feed.IsOpen(third));
        feed.Remove("high", triage: true);
        feed.Remove("urgent");
        Assert.True(feed.Triaged);
        Assert.True(feed.IsOpen(third));
        feed.Add(Note("fresh"), AlertStyle.Thread);
        Assert.False(feed.Triaged);
    }

    [Fact]
    public void ClickingARowClosesThePreviousManualRowAndKeepsTheUrgentOneOpen()
    {
        var feed = new PopupFeed();
        var one = feed.Add(Note("one", 4), AlertStyle.Capsule);
        var two = feed.Add(Note("two", 4), AlertStyle.Capsule);
        var urgent = feed.Add(Note("urgent", 5), AlertStyle.Hairline);

        feed.Toggle("one");
        Assert.True(feed.IsOpen(one));
        feed.Toggle("two");
        Assert.False(feed.IsOpen(one));
        Assert.True(feed.IsOpen(two));
        Assert.True(feed.IsOpen(urgent));
        feed.Toggle("urgent");
        Assert.True(feed.IsOpen(two));
        Assert.False(feed.IsOpen(urgent));
    }

    [Fact]
    public void FiveNewestRowsAreVisibleAndThreadMessagesStayOutOfTheRowCount()
    {
        var feed = new PopupFeed();
        feed.Add(Note("thread"), AlertStyle.Thread);
        for (var i = 1; i <= 7; i++) feed.Add(Note($"row-{i}", i == 1 ? 5 : 4), AlertStyle.Hairline);
        Assert.Equal(["row-7", "row-6", "row-5", "row-4", "row-3"], feed.VisibleRows.Select(e => e.Content.Key));
        Assert.Equal(["row-2", "row-1"], feed.HiddenRows.Select(e => e.Content.Key));
        Assert.Equal(PopupUrgency.Urgent, feed.HiddenRows.Last().Content.Urgency);
    }

    [Fact]
    public void UpdatesKeepTheirEntryStyleOrderAndUserChoices()
    {
        var feed = new PopupFeed();
        var item = Note("flood") with { Title = "1 more message" };
        var entry = feed.Add(item, AlertStyle.Capsule);
        feed.Add(Note("later", 4), AlertStyle.Hairline);
        feed.Toggle("flood");
        var updated = item with { Title = "3 more messages", Position = PopupPosition.TopCenter, Level = PopupLevel.OverFullScreen };
        Assert.Same(entry, feed.Add(updated, AlertStyle.Thread));
        Assert.Equal(updated, entry.Content);
        Assert.Equal(AlertStyle.Capsule, entry.Style);
        Assert.True(feed.IsOpen(entry));
        Assert.Equal(PopupPosition.TopRight, feed.Position);
        Assert.True(feed.OverFullScreen);
        Assert.Equal(["flood", "later"], feed.Items.Select(e => e.Content.Key));
        feed.Remove("flood");
        Assert.False(feed.OverFullScreen);
    }

    [Fact]
    public void TimersWaitForVisibilityAndPauseEveryRowUnderThePointer()
    {
        var clock = new Clock();
        var feed = new PopupFeed(clock);
        feed.Add(Note("sticky"), AlertStyle.Island);
        feed.Add(Note("short", timeout: 3), AlertStyle.Hairline);
        feed.Add(Note("long", timeout: 10), AlertStyle.Capsule);

        clock.Pass(30);
        Assert.False(feed.Expire());
        feed.SetActivity(visible: true, pointerOver: false);
        clock.Pass(2);
        feed.SetActivity(visible: true, pointerOver: true);
        clock.Pass(90);
        Assert.False(feed.Expire());
        feed.SetActivity(visible: true, pointerOver: false);
        clock.Pass(1);
        Assert.True(feed.Expire());
        Assert.Null(feed.Find("short"));
        clock.Pass(7);
        Assert.True(feed.Expire());
        Assert.Equal("sticky", Assert.Single(feed.Items).Content.Key);
    }

    [Fact]
    public void ThreadSharesItsLongestTimeAndRestartsWhenItChanges()
    {
        var clock = new Clock();
        var feed = new PopupFeed(clock);
        feed.Add(Note("short", timeout: 3), AlertStyle.Thread);
        feed.SetActivity(visible: true, pointerOver: false);
        clock.Pass(2);
        feed.Add(Note("long", timeout: 10), AlertStyle.Thread);
        clock.Pass(9);
        Assert.False(feed.Expire());

        feed.Add(Note("sticky"), AlertStyle.Thread);
        feed.Add(Note("row", timeout: 2), AlertStyle.Hairline);
        clock.Pass(40);
        Assert.True(feed.Expire());
        Assert.Equal(PopupMode.Thread, feed.Mode);
        Assert.Equal(3, feed.Count);
        feed.Remove("sticky");
        clock.Pass(9);
        Assert.False(feed.Expire());
        clock.Pass(1);
        Assert.True(feed.Expire());
        Assert.Empty(feed.Items);
    }

    [Fact]
    public void UpdatingARowRestartsItWithTheNewTime()
    {
        var clock = new Clock();
        var feed = new PopupFeed(clock);
        var note = Note("flood", timeout: 4);
        feed.Add(note, AlertStyle.Hairline);
        feed.SetActivity(visible: true, pointerOver: false);
        clock.Pass(3);
        feed.Add(note with { TimeoutSec = 2 }, AlertStyle.Hairline);
        clock.Pass(1);
        Assert.False(feed.Expire());
        clock.Pass(1);
        Assert.True(feed.Expire());
    }

    [Fact]
    public void WindowsDefaultsUseTheClockCornerAndKeepAnExplicitTopCenter()
    {
        Assert.Equal(PopupPosition.TopRight, new PopupSettings().Position);
        Assert.Equal(PopupPosition.TopRight, PopupStyle.ForNewTopic().Position);
        using var empty = JsonDocument.Parse("{}");
        using var explicitCenter = JsonDocument.Parse("""{"position":"topCenter"}""");
        Assert.Equal(PopupPosition.TopCenter, PopupSettings.FromJson(empty.RootElement).Position);
        Assert.Equal(PopupPosition.TopCenter, PopupStyle.FromJson(empty.RootElement).Position);
        Assert.Equal(PopupPosition.TopCenter, PopupStyle.FromJson(explicitCenter.RootElement).Position);
    }

    [Fact]
    public void FullScreenAndLockOnlySpendTimeOnEligibleVisibleMessages()
    {
        var clock = new Clock();
        var feed = new PopupFeed(clock);
        feed.Add(Note("ordinary", timeout: 3), AlertStyle.Hairline);
        feed.Add(Note("allowed", timeout: 3) with { Level = PopupLevel.OverFullScreen }, AlertStyle.Hairline);
        feed.SetVisibility(PopupVisibility.OverFullScreen);
        Assert.Equal("allowed", Assert.Single(feed.Items).Content.Key);
        feed.SetActivity(true, false);
        clock.Pass(2);
        feed.SetVisibility(PopupVisibility.Hidden);
        clock.Pass(60);
        Assert.False(feed.Expire());
        Assert.Empty(feed.Items);
        feed.SetVisibility(PopupVisibility.OverFullScreen);
        feed.SetActivity(true, false);
        clock.Pass(1);
        Assert.True(feed.Expire());
        Assert.Empty(feed.Items);
        feed.SetVisibility(PopupVisibility.All);
        Assert.Equal("ordinary", Assert.Single(feed.Items).Content.Key);
    }

    [Fact]
    public void AFailedButtonHoldsOnlyItsOwnPopupPastTheTimeout()
    {
        var clock = new Clock();
        var feed = new PopupFeed(clock);
        var held = feed.Add(Note("held", timeout: 2), AlertStyle.Hairline);
        feed.Add(Note("ordinary", timeout: 2), AlertStyle.Hairline);
        feed.SetActivity(true, false);
        clock.Pass(1);
        feed.Hold(held, true);
        clock.Pass(5);
        Assert.True(feed.Expire());
        Assert.Same(held, Assert.Single(feed.Items));
        feed.Hold(held, false);
        clock.Pass(1);
        Assert.True(feed.Expire());
        Assert.Empty(feed.Items);
    }

    private static PopupContent Note(string key, int priority = 3, int timeout = 0) =>
        new() { Key = key, Header = "Builds", Icon = "bell.fill", Title = key, Priority = priority, TimeoutSec = timeout };

    private sealed class Clock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _time;
        public void Pass(int seconds) => _time += seconds * TimestampFrequency;
    }
}
