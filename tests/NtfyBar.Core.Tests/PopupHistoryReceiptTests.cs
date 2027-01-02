using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class PopupHistoryReceiptTests
{
    [Fact]
    public void ExpirationReturnsEachThreadMemberExactlyOnceAndNeverIncludesARemoval()
    {
        var clock = new ManualClock();
        var feed = new PopupFeed(clock);
        var topic = Guid.NewGuid();
        PopupContent Card(string key) => new()
        {
            Key = key, TopicId = topic, Header = "Example topic", Icon = "bell.fill", Title = key, TimeoutSec = 2,
        };

        feed.Add(Card("first"), AlertStyle.Thread);
        feed.Add(Card("dismissed"), AlertStyle.Thread);
        feed.Add(Card("third"), AlertStyle.Thread);
        feed.Remove("dismissed");
        feed.SetActivity(visible: true, pointerOver: false);
        clock.Seconds = 1;
        Assert.False(feed.Expire(out var early));
        Assert.Empty(early);
        clock.Seconds = 2;
        Assert.True(feed.Expire(out var expired));
        Assert.Equal(["first", "third"], expired.Select(entry => entry.Content.Key));
        Assert.False(feed.Expire(out var repeated));
        Assert.Empty(repeated);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}
