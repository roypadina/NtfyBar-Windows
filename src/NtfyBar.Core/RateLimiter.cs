namespace NtfyBar.Core;

public sealed class RateLimiter(int limit = 10, TimeSpan? window = null)
{
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(1);

    public bool Allow(string key, DateTimeOffset now)
    {
        lock (_hits)
        {
            if (!_hits.TryGetValue(key, out var hits)) _hits.Add(key, hits = new());
            while (hits.TryPeek(out var at) && now - at >= _window) hits.Dequeue();
            if (hits.Count >= limit) return false;
            hits.Enqueue(now);
            return true;
        }
    }
}
