namespace NtfyBar.Core;

public sealed class RateLimiter(int limit = 10, TimeSpan? window = null)
{
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(1);

    public bool Allow(string key, DateTimeOffset now, int count = 1)
    {
        lock (_hits)
        {
            if (!_hits.TryGetValue(key, out var hits)) _hits.Add(key, hits = new());
            while (hits.TryPeek(out var at) && now - at >= _window) hits.Dequeue();
            if (count < 1 || count > limit - hits.Count) return false;
            for (var i = 0; i < count; i++) hits.Enqueue(now);
            return true;
        }
    }
}
