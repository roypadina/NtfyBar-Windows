using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

/// <summary>Tag display for messages in Recent.</summary>
public class EmojiTests
{
    [Fact]
    public void SplitKeepsTheOrderOfEmojiAndPlainTags()
    {
        var (emoji, otherTags) = Emoji.Split(["warning", "backup", "white_check_mark", "nightly", "warning"]);
        Assert.Equal(["⚠️", "✅", "⚠️"], emoji);
        Assert.Equal(["backup", "nightly"], otherTags);
    }

    [Fact]
    public void ShortcodesMustMatchExactly()
    {
        var (emoji, otherTags) = Emoji.Split(["Warning", "WARNING", ":warning:", " warning", "warning"]);
        Assert.Equal(["⚠️"], emoji);
        Assert.Equal(["Warning", "WARNING", ":warning:", " warning"], otherTags);
    }

    [Fact]
    public void NoTagsMeansNoEmojiOrWords()
    {
        var (emoji, otherTags) = Emoji.Split([]);
        Assert.Empty(emoji);
        Assert.Empty(otherTags);
        var item = Recent(Msg.Make());
        Assert.Equal("", item.Emoji);
        Assert.Empty(item.OtherTags);
    }

    [Theory]
    [InlineData("ntfybar-win")]
    [InlineData("ntfybar-mac")]
    [InlineData("maccyplus")]
    public void OnlyTheFirstTagCanBeTheSender(string sender)
    {
        var item = Recent(Msg.Make(tags: [sender, "warning", "backup", sender]));
        Assert.Equal("⚠️", item.Emoji);
        Assert.Equal(["backup", sender], item.OtherTags);
    }

    [Fact]
    public void AnEmojiFirstDoesNotMakeTheNextTagASender()
    {
        var item = Recent(Msg.Make(tags: ["warning", "ntfybar-win", "maccyplus"]));
        Assert.Equal(["ntfybar-win", "maccyplus"], item.OtherTags);
    }

    [Fact]
    public void AttachmentsUseTheSameTags()
    {
        var item = Recent(Msg.Make(attachment: new NtfyAttachment("report.pdf", null, "application/pdf", 42, null),
            tags: ["ntfybar-win", "white_check_mark", "backup", "warning"]));
        Assert.Equal(ClipKind.File, item.Message.Kind);
        Assert.Equal("✅ ⚠️", item.Emoji);
        Assert.Equal(["backup"], item.OtherTags);
    }

    private static RecentItem Recent(NtfyMessage message)
    {
        var now = message.Date;
        return new RecentItem(new IncomingMessage(Guid.Empty, new TopicConfig(), message, Clip.Classify(message, now), Handling.Live, false, now));
    }
}
