using System.Text.RegularExpressions;

namespace NtfyBar.Core;

/// <summary>The inline markup supported in message pop-ups.</summary>
public static partial class PopupText
{
    [Flags]
    public enum Style { Plain = 0, Bold = 1, Italic = 2, Code = 4 }

    public sealed record Part(string Text, Style Style = Style.Plain, Uri? Link = null);

    [GeneratedRegex("""\\(?<escaped>[\\*`_\[\]])|`(?<code>[^`\r\n]+)`|\[(?<label>[^\]\r\n]+)\]\((?<url>(?:[^()\s]|\([^()\s]*\))+)\)|\*\*(?<bold>[^\r\n]+?)\*\*|__(?<bold>[^\r\n]+?)__|\*(?<italic>[^*\r\n]+)\*|(?<!\w)_(?<italic>[^_\r\n]+)_(?!\w)""",
        RegexOptions.CultureInvariant, 100)]
    private static partial Regex Inline();

    public static IReadOnlyList<Part> Parse(PopupContent.TextBlock block)
    {
        if (!block.Markdown) return [new(block.Text)];
        var parts = new List<Part>();
        try { Parse(block.Text, Style.Plain, null, 0, parts); }
        catch (RegexMatchTimeoutException) { return [new(block.Text)]; }
        return parts;
    }

    private static void Parse(string text, Style style, Uri? link, int depth, List<Part> parts)
    {
        if (depth == 4)
        {
            parts.Add(new(text, style, link));
            return;
        }

        var start = 0;
        foreach (Match match in Inline().Matches(text))
        {
            Add(text[start..match.Index]);
            if (match.Groups["escaped"] is { Success: true } escaped) Add(escaped.Value);
            else if (match.Groups["code"] is { Success: true } code) parts.Add(new(code.Value, style | Style.Code, link));
            else if (match.Groups["label"] is { Success: true } label)
                Parse(label.Value, style, link ?? SafeOpen.Url(match.Groups["url"].Value), depth + 1, parts);
            else if (match.Groups["bold"] is { Success: true } bold)
                Parse(bold.Value, style | Style.Bold, link, depth + 1, parts);
            else Parse(match.Groups["italic"].Value, style | Style.Italic, link, depth + 1, parts);
            start = match.Index + match.Length;
        }
        Add(text[start..]);

        void Add(string value)
        {
            if (value.Length > 0) parts.Add(new(value, style, link));
        }
    }
}
