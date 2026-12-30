using System.Security.Cryptography;
using System.Text;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

/// <summary>What the panel lists: read and unread, delete and undo, across a restart; mute and pause.</summary>
public class RecentTests : IDisposable
{
    /// <summary>A sent message shows the title that was typed. The PC's own name over it says nothing, so its words come first.</summary>
    [Theory]
    [InlineData("Shopping", "Milk\nBread", true, "Shopping")]
    [InlineData("Office PC", "\nMilk\nBread", true, "Milk")]
    [InlineData("Office PC", "", true, "list.txt")]
    [InlineData("Office PC", "Milk", false, "Office PC")]
    [InlineData(null, "Milk", true, null)]
    [InlineData("", "Milk", false, null)]
    public void ATypedTitleStaysOnASentMessage(string? title, string text, bool sent, string? expected)
    {
        var message = Msg.Make(message: text, attachment: text.Length == 0 ? new("list.txt", null, "text/plain", 1, null) : null) with { Title = title };
        var item = new RecentItem(new(Guid.Empty, new TopicConfig(), message, text.Length == 0 ? ClipKind.File : ClipKind.Text, sent ? Handling.OwnEcho : Handling.Live, false, message.Date));
        Assert.Equal(expected, item.DisplayTitle("Office PC"));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("ntfybar-recent").FullName;
    private readonly TopicConfig _topic = new() { Topic = "example-topic", Label = "Garden", ServerId = Guid.NewGuid() };

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Flip : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => [.. plain.Select(b => (byte)~b)];
        public byte[] Unprotect(byte[] cipher) => Protect(cipher);
    }

    private sealed class Refuses : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => plain;
        public byte[] Unprotect(byte[] cipher) => throw new CryptographicException();
    }

    private IncomingMessage In(string id, string? text = "hello", Handling handling = Handling.Live, ClipKind kind = ClipKind.Text, NtfyAttachment? a = null) =>
        new(_topic.ServerId, _topic, Msg.Make(id, message: text, attachment: a), kind, handling, false, DateTimeOffset.UnixEpoch);

    [Fact]
    public void OwnMessagesAreReadAndTheSameMessageComesOnce()
    {
        var list = new RecentList(200);
        list.Add(In("a"));
        list.Add(In("b", handling: Handling.OwnEcho));
        list.Add(In("a"));
        Assert.Equal(["b", "a"], list.Items.Select(i => i.Id));
        Assert.Equal(1, list.Unread);
    }

    [Fact]
    public void DeleteAndUndoKeepThePlace()
    {
        var list = new RecentList();
        foreach (var id in new[] { "a", "b", "c" }) list.Add(In(id));
        var b = list.Find("b")!;
        Assert.True(list.Delete(b));
        Assert.Equal(["c", "a"], list.Items.Select(i => i.Id));
        list.Restore(b);
        list.Restore(b);
        Assert.Equal(["c", "b", "a"], list.Items.Select(i => i.Id));
    }

    [Fact]
    public void ComesBackAfterARestartEncryptedAndWithTheTopicAsItIsNow()
    {
        var store = new ConfigStore(_dir, new Flip());
        var list = new RecentList();
        list.Add(In("a", "שלום secret-words"));
        list.Add(In("clip", "preview", kind: ClipKind.TextAttachment, a: new NtfyAttachment("clip.txt", "https://ntfy.example/file/x.txt", "text/plain", 9, 99)));
        list.Find("clip")!.Text = "the whole text";
        list.SetRead([list.Find("a")!], true);
        store.SaveRecent(list.Items);
        Assert.DoesNotContain("secret-words", Encoding.UTF8.GetString(File.ReadAllBytes(store.RecentPath)));

        var config = new AppConfig { Topics = [new TopicConfig { Id = _topic.Id, ServerId = _topic.ServerId, Topic = "example-topic", Label = "Garden 2" }] };
        var back = store.LoadRecent(config);
        Assert.Equal(["clip", "a"], back.Select(i => i.Id));
        Assert.Equal(("the whole text", false), (back[0].Text, back[0].Read));
        Assert.Equal(("שלום secret-words", true, "Garden 2"), (back[1].Text, back[1].Read, back[1].Message.Topic.Label));
        Assert.Equal("https://ntfy.example/file/x.txt", back[0].Message.Message.Attachment!.Url);
        Assert.Empty(store.LoadRecent(new AppConfig()));                              // its topic is gone
        Assert.Empty(new ConfigStore(_dir, new Refuses()).LoadRecent(config));        // another Windows user's file
    }

    [Fact]
    public void APasswordWrittenByHandIsEncryptedAtTheNextStart()
    {
        var store = new ConfigStore(_dir, new Flip());
        File.WriteAllText(store.ConfigPath, """{"servers":[{"id":"3c9cf849-b38c-4576-a308-851204075503","url":"https://ntfy.example","auth":{"type":"token","token":"tk_by_hand"}}],"topics":[]}""");
        using var engine = new Engine(store);
        Assert.True(engine.Start());
        Assert.DoesNotContain("tk_by_hand", File.ReadAllText(store.ConfigPath));
        Assert.Equal("tk_by_hand", new ConfigStore(_dir, new Flip()).LoadConfig()!.Servers[0].Auth.Token);
        Assert.Equal("tk_by_hand", engine.Config.Servers[0].Auth.Token);
    }

    [Theory]
    [InlineData("https://a.example/x", "https://a.example/x")]
    [InlineData("file:///c:/windows/system32/calc.exe", null)]
    [InlineData("ms-settings:about", null)]
    [InlineData("not a link", null)]
    [InlineData(null, null)]
    public void OnlyWebLinksCanBeOpened(string? click, string? link) =>
        Assert.Equal(link, new RecentItem(In("a") with { Message = Msg.Make("a") with { Click = click } }).Link);

    [Fact]
    public void SearchLooksAtTitleTextFileAndTopic()
    {
        var item = new RecentItem(In("a", "Volume 1 is at 94%"));
        Assert.True(item.Matches("volume"));
        Assert.True(item.Matches("gard"));
        Assert.True(item.Matches(""));
        Assert.False(item.Matches("sails"));
    }

    [Fact]
    public void MuteAndPauseAreKeptAndEnd()
    {
        var now = DateTimeOffset.Now;
        var c = new AppConfig { PausedUntil = now.AddHours(1), Topics = [new TopicConfig { MutedUntil = MuteTime.Always }] }.Clone();
        Assert.True(c.IsPaused(now));
        Assert.False(c.IsPaused(now.AddHours(2)));
        Assert.True(c.Topics[0].IsMuted(now.AddYears(5)));
        Assert.Equal("until you turn it back on", MuteTime.Words(c.Topics[0].MutedUntil!.Value, now));
        Assert.False(new TopicConfig().IsMuted(now));
        Assert.Equal(8, MuteTime.Tomorrow(now).LocalDateTime.Hour);
        Assert.True(TopicConfig.IsValidTopicName(TopicConfig.RandomName()));
    }
}
