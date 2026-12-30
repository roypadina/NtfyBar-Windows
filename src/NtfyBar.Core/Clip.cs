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

/// <summary>One message that this PC sent. Hashes only: neither its words nor its topic are on disk.</summary>
/// <param name="Id">Server, topic and message id, once the id is known.</param>
/// <param name="Words">Until then: server, topic, title and text. Each tag is hashed on its own.</param>
internal sealed record SentMessage(DateTimeOffset At, string? Id, string? Words, string[] Tags);

/// <summary>
/// Recognises our own publishes coming back on the stream, also after a restart or a crash: by the id the server gave, by
/// words, tags and time while the id is unknown, or by a first tag equal to our device tag. Thread-safe.
/// </summary>
public sealed class EchoGuard
{
    /// <summary>An echo comes as late as the next connection, and a server keeps messages for hours or days.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    private const int Most = 1000;

    private readonly Func<DateTimeOffset> _clock;
    private readonly ConfigStore? _store;
    private readonly ILog _log;
    private readonly object _gate = new();
    private readonly List<SentMessage> _sent = [];  // oldest first
    private bool _loaded;

    public EchoGuard(Func<DateTimeOffset>? clock = null, ConfigStore? store = null, ILog? log = null)
    {
        (_clock, _store, _log) = (clock ?? (() => DateTimeOffset.UtcNow), store, log ?? NullLog.Instance);
        Prune();
    }

    internal int Count { get { lock (_gate) return _sent.Count; } }

    /// <summary>Before the upload: the stream may bring it back before the answer is here, and the app may end in between.</summary>
    internal SentMessage Begin(Guid server, string topic, string? title, string text, IEnumerable<string> tags)
    {
        lock (_gate)
        {
            Prune();
            if (_sent.Count >= Most) _sent.RemoveRange(0, _sent.Count - Most + 1);
            var own = new SentMessage(_clock(), null, Words(server, topic, title, text),
                // As the server gives them back: split at commas, trimmed, no empty ones.
                [.. tags.SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Select(t => Hash(t))]);
            _sent.Add(own);
            Save();
            return own;
        }
    }

    /// <param name="arrived">False: the server refused it. Null: no answer, so it may have arrived all the same.</param>
    internal void Complete(SentMessage own, Guid server, string topic, string? id, bool? arrived)
    {
        lock (_gate)
        {
            var at = _sent.FindIndex(m => ReferenceEquals(m, own));  // -1: its echo came first.
            if (id is not null)
            {
                var known = Known(own, Hash($"{server}", topic, id));
                // Its echo came first. If that took the entry of another send with the same words, ours stays for that one.
                if (_sent.Exists(m => m.Id == known.Id)) return;
                if (at < 0) at = _sent.FindIndex(m => m.Words == own.Words && m.Tags.SequenceEqual(own.Tags));
                if (at < 0) _sent.Add(known);
                else _sent[at] = known;
            }
            else if (at < 0 || arrived == true) return;
            else if (arrived == false) _sent.RemoveAt(at);
            else _sent[at] = own with { At = _clock() };
            Save();
        }
    }

    public bool IsOwnEcho(Guid server, NtfyMessage m, string? deviceTag)
    {
        lock (_gate)
        {
            Prune();
            if (_sent.Count > 0)
            {
                // An id stays after its echo: when the app ends before History is on disk, the server sends the message again.
                var id = Hash($"{server}", m.Topic, m.Id);
                if (_sent.Exists(own => own.Id == id)) return true;
                var words = Words(server, m.Topic, m.Title, m.Message);
                var at = _sent.FindIndex(own => own.Words == words && SameTags(own.Tags, m.Tags) && SameTime(own.At, m.Date));
                if (at >= 0)
                {
                    _sent[at] = Known(_sent[at], id);
                    Save();
                    return true;
                }
            }
        }
        return !string.IsNullOrEmpty(deviceTag) && m.Tags.Count > 0 && m.Tags[0] == deviceTag;
    }

    /// <summary>The same words from another device carry its tag, not ours.</summary>
    private static bool SameTags(string[] ours, IReadOnlyList<string> theirs) =>
        ours.Length == 0 ? theirs.Count == 0 : ours.All(theirs.Select(t => Hash(t)).Contains);

    /// <summary>Just sent, or by the server's clock from the time of the send. The same words an hour later are a new message.</summary>
    private bool SameTime(DateTimeOffset sent, DateTimeOffset message)
    {
        var difference = message - sent;
        return (_clock() - sent < TimeSpan.FromMinutes(2) && difference.Duration() < TimeSpan.FromHours(1))
            || (difference >= TimeSpan.FromMinutes(-2) && difference <= TimeSpan.FromMinutes(10));
    }

    private static SentMessage Known(SentMessage own, string id) => own with { Id = id, Words = null, Tags = [] };

    // ntfy trims the message, so a clipboard text ending in "\n" must still match its echo.
    private static string Words(Guid server, string topic, string? title, string? text) =>
        Hash($"{server}", topic, title?.Trim() ?? "", text?.Replace("\\n", "\n").Trim() ?? "");  // it makes a line break of a written "\n"

    private static string Hash(params string[] parts) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\u001f', parts))));

    private void Prune()
    {
        if (!_loaded && (_store is null ? [] : _store.LoadSent()) is { } kept)
        {
            _sent.InsertRange(0, kept);
            _loaded = true;
        }
        var cutoff = _clock() - Keep;
        _sent.RemoveAll(m => m.At <= cutoff);
    }

    /// <summary>A send goes out even when the disk is full: then only a restart in the wrong moment forgets it.</summary>
    private void Save()
    {
        if (!_loaded) return;  // the file holds more than we know: read it first
        try { _store?.SaveSent(_sent); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            _log.Warn($"sent.dat could not be saved ({e.GetType().Name})");
        }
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
