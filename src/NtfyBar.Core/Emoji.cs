namespace NtfyBar.Core;

/// <summary>Emoji shortcodes recognised by ntfy.</summary>
public static class Emoji
{
    private static readonly Lazy<Dictionary<string, string>> Map = new(Load);

    /// <summary>Matches shortcodes exactly and preserves tag order in both lists.</summary>
    public static (IReadOnlyList<string> Emoji, IReadOnlyList<string> OtherTags) Split(IReadOnlyList<string> tags)
    {
        if (tags is not { Count: > 0 }) return ([], []);
        var map = Map.Value;
        var emoji = new List<string>();
        var otherTags = new List<string>();
        foreach (var tag in tags)
        {
            // A JSON tag array can contain nulls even when its element type is string.
            if (tag is null) continue;
            if (map.TryGetValue(tag, out var glyph)) emoji.Add(glyph);
            else otherTags.Add(tag);
        }
        return (emoji, otherTags);
    }

    private static Dictionary<string, string> Load()
    {
        using var stream = typeof(Emoji).Assembly.GetManifestResourceStream("NtfyBar.Core.Resources.emoji.txt")
            ?? throw new InvalidOperationException("The embedded emoji table is missing.");
        using var reader = new StreamReader(stream);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            var tab = line.IndexOf('\t');
            if (tab > 0) map[line[..tab]] = line[(tab + 1)..];
        }
        return map;
    }
}
