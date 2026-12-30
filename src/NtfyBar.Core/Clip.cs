namespace NtfyBar.Core;

public enum ClipKind
{
    /// <summary>No attachment: <see cref="NtfyMessage.Message"/> is the payload.</summary>
    Text,
    /// <summary>Long text sent as <c>clip.txt</c>/<c>attachment.txt</c>: download, decode UTF-8, handle as text.</summary>
    TextAttachment,
    /// <summary><c>image/*</c> attachment: paste as a picture.</summary>
    Image,
    File,
    /// <summary>Attachment past its <c>expires</c>: nothing to download.</summary>
    ExpiredAttachment,
}

public enum Handling
{
    /// <summary>Act on it: copy / download / toast per topic settings.</summary>
    Live,
    /// <summary>Replayed from the server cache and too old: list it in Recent and count it in the summary; no auto-copy.</summary>
    Missed,
    /// <summary>Our own publish coming back: keep it in Recent as read, run nothing.</summary>
    OwnEcho,
}

/// <summary>The message format's rules (docs/PROTOCOL.md): what a message is and whether to act on it.</summary>
public static class Clip
{
    public const long MaxTextAttachmentBytes = 1024 * 1024;
    /// <summary>A catch-up message at most this old at receipt still counts as live ("copied on the phone, opened the laptop").</summary>
    public static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(300);

    private static readonly string[] TextAttachmentNames = ["clip.txt", "attachment.txt"];

    public static ClipKind Classify(NtfyMessage m, DateTimeOffset now)
    {
        if (m.Attachment is not { } a) return ClipKind.Text;
        if (a.Expires is { } expires && expires < now.ToUnixTimeSeconds()) return ClipKind.ExpiredAttachment;
        if (IsTextAttachment(a)) return ClipKind.TextAttachment;
        if (a.Type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) return ClipKind.Image;
        return ClipKind.File;
    }

    /// <summary>Treat-as-text rule: <c>text/plain*</c>, ≤ 1 MB, named exactly <c>clip.txt</c> or <c>attachment.txt</c>.</summary>
    public static bool IsTextAttachment(NtfyAttachment a) =>
        a.Type?.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase) == true
        && a.Size is >= 0 and <= MaxTextAttachmentBytes
        && TextAttachmentNames.Contains(a.Name, StringComparer.Ordinal);

    public static Handling Decide(NtfyMessage m, bool isCatchUp, bool ownEcho, bool processMissed, DateTimeOffset now)
    {
        if (ownEcho) return Handling.OwnEcho;
        if (!isCatchUp || processMissed) return Handling.Live;
        return now - m.Date <= FreshWindow ? Handling.Live : Handling.Missed;
    }
}

/// <summary>
/// Recognises our own publishes coming back on the stream: ids returned by our publishes (2-minute
/// TTL) or a first tag equal to our device tag (covers a restart between publish and echo).
/// Thread-safe.
/// </summary>
public sealed class EchoGuard(Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Server, string Topic, string Id), DateTimeOffset> _ids = [];
    private readonly Dictionary<long, (Guid Server, string Topic, string Title, string Text, string[] Tags, DateTimeOffset At)> _pending = [];
    private long _sequence;

    public void Register(string id) => Complete(null, Guid.Empty, "", id);

    internal long Begin(Guid server, string topic, string? title, string text, IEnumerable<string> tags)
    {
        lock (_gate)
        {
            Prune();
            if (_pending.Count >= 1000) _pending.Remove(_pending.Keys.First());
            var id = ++_sequence;
            _pending[id] = (server, topic, title?.Trim() ?? "", text.Trim(), [.. tags], _clock());
            return id;
        }
    }

    internal void Complete(long? pending, Guid server, string topic, string? id, bool sent = false)
    {
        lock (_gate)
        {
            Prune();
            if (pending is { } ticket && (!sent || id is not null)) _pending.Remove(ticket);
            if (id is null) return;
            if (_ids.Count >= 1000) _ids.Remove(_ids.Keys.First());
            _ids[(server, topic, id)] = _clock();
        }
    }

    public bool IsOwnEcho(NtfyMessage m, string? deviceTag) => IsOwnEcho(Guid.Empty, m, deviceTag);

    internal bool IsOwnEcho(Guid server, NtfyMessage m, string? deviceTag)
    {
        lock (_gate)
        {
            Prune();
            var id = (server, m.Topic, m.Id);
            if (_ids.Remove(id) || _ids.Remove((Guid.Empty, "", m.Id))) return true;
            if (server == Guid.Empty)
            {
                var any = _ids.Keys.FirstOrDefault(key => key.Id == m.Id);
                if (any.Id is not null && _ids.Remove(any)) return true;
            }
            var title = m.Title?.Trim() ?? "";
            var text = m.Message?.Trim() ?? "";
            var hit = _pending.FirstOrDefault(p => p.Value.Server == server && p.Value.Topic == m.Topic
                && p.Value.Title == title && p.Value.Text == text
                && (m.Tags.Count == 0 || p.Value.Tags.All(m.Tags.Contains)));  // The same words from another device carry its tag, not ours.
            if (hit.Key != 0)
            {
                _pending.Remove(hit.Key);
                return true;
            }
        }
        return !string.IsNullOrEmpty(deviceTag) && m.Tags.Count > 0 && m.Tags[0] == deviceTag;
    }

    private void Prune()
    {
        var cutoff = _clock() - Ttl;
        if (_ids.Count > 0 && _ids.First().Value <= cutoff)
            foreach (var key in _ids.Where(p => p.Value <= cutoff).Select(p => p.Key).ToArray()) _ids.Remove(key);
        if (_pending.Count > 0 && _pending.First().Value.At <= cutoff)
            foreach (var key in _pending.Where(p => p.Value.At <= cutoff).Select(p => p.Key).ToArray()) _pending.Remove(key);
    }
}

/// <summary>
/// Counts saved files that arrive close together, so a multi-file send collapses into one
/// "N files saved" toast. A file more than <paramref name="window"/> after the previous one starts a new burst.
/// </summary>
public sealed class FileBurst(TimeSpan window)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(5);

    private DateTimeOffset? _last;

    /// <summary>Files in the current burst, this one included: 1 = a new burst.</summary>
    public int Count { get; private set; }

    public int Add(DateTimeOffset now)
    {
        Count = _last is { } last && now - last <= window ? Count + 1 : 1;
        _last = now;
        return Count;
    }
}
