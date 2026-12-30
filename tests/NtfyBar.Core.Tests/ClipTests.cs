using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class ClipTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    private static NtfyAttachment Att(string? name, string? type, long? size, long? expires = null) =>
        new(name, "https://ntfy.example/file/x", type, size, expires ?? Now.ToUnixTimeSeconds() + 3600);

    [Fact]
    public void PlainMessageIsText() => Assert.Equal(ClipKind.Text, Clip.Classify(Msg.Make(), Now));

    [Theory]
    [InlineData("clip.txt", "text/plain; charset=utf-8", 10)]
    [InlineData("attachment.txt", "text/plain", 1024 * 1024)]
    [InlineData("clip.txt", "TEXT/PLAIN", 0)]
    public void TreatAsTextRuleMatches(string name, string type, long size) =>
        Assert.Equal(ClipKind.TextAttachment, Clip.Classify(Msg.Make(attachment: Att(name, type, size)), Now));

    [Theory]
    [InlineData("notes.txt", "text/plain", 10L)]               // any other .txt stays a file
    [InlineData("CLIP.TXT", "text/plain", 10L)]                // exact name only
    [InlineData("clip.txt", "text/plain", 1024L * 1024 + 1)]   // over 1 MB
    [InlineData("clip.txt", "application/octet-stream", 10L)]  // wrong type
    [InlineData("clip.txt", "text/html", 10L)]
    [InlineData("clip.txt", null, 10L)]
    [InlineData("clip.txt", "text/plain", null)]              // unknown size (external URL)
    [InlineData("report.pdf", "application/pdf", 10L)]
    public void EverythingElseIsAFile(string name, string? type, long? size) =>
        Assert.Equal(ClipKind.File, Clip.Classify(Msg.Make(attachment: Att(name, type, size)), Now));

    [Fact]
    public void ImageAttachment() =>
        Assert.Equal(ClipKind.Image, Clip.Classify(Msg.Make(attachment: Att("clip.png", "image/png", 2000)), Now));

    [Fact]
    public void ExpiredAttachmentWinsOverKind()
    {
        Assert.Equal(ClipKind.ExpiredAttachment, Clip.Classify(Msg.Make(attachment: Att("clip.txt", "text/plain", 5, Now.ToUnixTimeSeconds() - 1)), Now));
        Assert.Equal(ClipKind.File, Clip.Classify(Msg.Make(attachment: Att("a.bin", null, 5, Now.ToUnixTimeSeconds())), Now));
    }

    [Theory]
    [InlineData(false, 99999, false, false, Handling.Live)]    // live, any age
    [InlineData(true, 300, false, false, Handling.Live)]       // catch-up inside the freshness window
    [InlineData(true, 301, false, false, Handling.Missed)]     // too old
    [InlineData(true, 3600, false, true, Handling.Live)]       // processMissed
    [InlineData(false, 0, true, false, Handling.OwnEcho)]      // own echo wins
    [InlineData(true, 3600, true, true, Handling.OwnEcho)]
    public void DecideHandling(bool catchUp, int ageSec, bool ownEcho, bool processMissed, Handling expected) =>
        Assert.Equal(expected, Clip.Decide(Msg.Make(time: Now.ToUnixTimeSeconds() - ageSec), catchUp, ownEcho, processMissed, Now));

    [Fact]
    public void EchoGuardKnowsAnIdForAWeek()
    {
        var now = Now;
        var guard = new EchoGuard(() => now);
        var server = Guid.NewGuid();
        guard.Complete(guard.Begin(server, "example-topic", null, "sent", []), server, "example-topic", "id1", arrived: true);
        Assert.True(guard.IsOwnEcho(server, Msg.Make(id: "id1"), "ntfybar-win"));
        Assert.True(guard.IsOwnEcho(server, Msg.Make(id: "id1"), "ntfybar-win"));  // a server can send it again
        Assert.False(guard.IsOwnEcho(server, Msg.Make(id: "other"), "ntfybar-win"));
        Assert.False(guard.IsOwnEcho(Guid.NewGuid(), Msg.Make(id: "id1"), "ntfybar-win"));
        now += TimeSpan.FromDays(7);
        Assert.False(guard.IsOwnEcho(server, Msg.Make(id: "id1"), "ntfybar-win"));
    }

    [Theory]
    [InlineData("ntfybar-win", null)]
    [InlineData(null, "another-device")]
    public void EchoGuardRequiresTagsToAgree(string? sentTag, string? otherTag)
    {
        var guard = new EchoGuard(() => Now);
        var server = Guid.NewGuid();
        guard.Begin(server, "example-topic", null, "hello", sentTag is null ? [] : [sentTag]);

        Assert.False(guard.IsOwnEcho(server, Msg.Make(id: "theirs", tags: otherTag is null ? [] : [otherTag]), null));
        Assert.True(guard.IsOwnEcho(server, Msg.Make(id: "ours", tags: sentTag is null ? [] : [sentTag]), null));
    }

    [Theory]
    [InlineData(-3601, false)]
    [InlineData(-3600, false)]
    [InlineData(-3599, true)]
    [InlineData(3599, true)]
    [InlineData(3600, false)]
    public void RecentSendCanMatchOnlyWithinAnHourOfTheMessage(int offset, bool expected)
    {
        var guard = new EchoGuard(() => Now);
        var server = Guid.NewGuid();
        guard.Begin(server, "example-topic", null, "hello", []);

        Assert.Equal(expected, guard.IsOwnEcho(server, Msg.Make(id: "candidate", time: Now.ToUnixTimeSeconds() + offset), null));
        if (!expected)
            Assert.True(guard.IsOwnEcho(server, Msg.Make(id: "ours"), null));
    }

    [Theory]
    [InlineData("hello", "hello", new[] { "", " " }, new string[0])]
    [InlineData("hello", "hello", new[] { "a, b" }, new[] { "a", "b" })]
    [InlineData("one\\ntwo", "one\ntwo", new[] { "ntfybar-win" }, new[] { "ntfybar-win" })]
    public void EchoGuardKnowsWhatTheServerMakesOfAMessage(string sent, string back, string[] tags, string[] tagsBack)
    {
        var guard = new EchoGuard(() => Now);
        var server = Guid.NewGuid();
        guard.Begin(server, "example-topic", null, sent, tags);
        Assert.True(guard.IsOwnEcho(server, Msg.Make(id: "ours", message: back, tags: tagsBack), null));
    }

    [Fact]
    public void EchoGuardMatchesFirstTagOnly()
    {
        var guard = new EchoGuard();
        Assert.True(guard.IsOwnEcho(Guid.Empty, Msg.Make(tags: ["ntfybar-win", "x"]), "ntfybar-win"));
        Assert.False(guard.IsOwnEcho(Guid.Empty, Msg.Make(tags: ["ntfybar-mac", "ntfybar-win"]), "ntfybar-win"));
        Assert.False(guard.IsOwnEcho(Guid.Empty, Msg.Make(), "ntfybar-win"));
        Assert.False(guard.IsOwnEcho(Guid.Empty, Msg.Make(tags: [""]), ""));
    }
}
