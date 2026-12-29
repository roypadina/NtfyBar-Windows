namespace NtfyBar.Core;

public sealed partial class RecentList
{
    internal IReadOnlyList<RecentItem> PluginPage(Guid topicId, int limit, bool oldestFirst, Func<RecentItem, bool> matches)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicId, out var rows)) return [];
            return oldestFirst
                ? [.. rows.Where(matches).Take(limit).Reverse()]
                : [.. rows.Reverse().Where(matches).Take(limit)];
        }
    }
}
