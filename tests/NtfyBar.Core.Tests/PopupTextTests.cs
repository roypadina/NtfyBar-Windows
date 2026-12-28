using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class PopupTextTests
{
    [Fact]
    public void ParsesMessageFormattingAndKeepsVisibleWords()
    {
        var parts = PopupText.Parse(new("First **bold _and italic_**.`code` [Open log](https://example.com/log(2))", true));
        Assert.Equal("First bold and italic.code Open log", string.Concat(parts.Select(p => p.Text)));
        Assert.Equal(PopupText.Style.Bold, Assert.Single(parts, p => p.Text == "bold ").Style);
        Assert.Equal(PopupText.Style.Bold | PopupText.Style.Italic, Assert.Single(parts, p => p.Text == "and italic").Style);
        Assert.Equal(PopupText.Style.Code, Assert.Single(parts, p => p.Text == "code").Style);
        Assert.Equal("https://example.com/log(2)", Assert.Single(parts, p => p.Link is not null).Link!.AbsoluteUri);
    }

    [Theory]
    [InlineData("file:///C:/example.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("custom://example.com")]
    [InlineData("//example.com")]
    [InlineData("/notes")]
    public void DisallowedLinksBecomePlainWords(string url)
    {
        var link = Assert.Single(PopupText.Parse(new($"[Read]({url})", true)));
        Assert.Equal("Read", link.Text);
        Assert.Null(link.Link);
    }

    [Fact]
    public void PlainTextIsKeptAndCodeDoesNotBecomeALink()
    {
        const string link = "[Read](https://example.com)";
        Assert.Equal(new PopupText.Part(link), Assert.Single(PopupText.Parse(new(link))));
        Assert.Equal(new PopupText.Part(link, PopupText.Style.Code), Assert.Single(PopupText.Parse(new($"`{link}`", true))));
    }
}
