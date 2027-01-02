using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NtfyBar.Core;

/// <summary>
/// Encrypts secrets at rest. The App implements it with DPAPI (CurrentUser); tests use a fake.
/// May throw <see cref="CryptographicException"/> (e.g. the file came from another Windows user).
/// </summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] cipher);
}

/// <summary>
/// Per-server stream bookmark: the newest message time seen and the ids seen at that second.
/// Reconnects ask for <c>since=&lt;Time&gt;</c>; ntfy returns messages with time ≥ since, so the ids
/// drop the ones we already had.
/// </summary>
public sealed class StreamCursor
{
    public long Time { get; set; }
    public List<string> Ids { get; set; } = [];

    // Old state.json had bare ids. New bookmarks distinguish the wire topic at the same second.
    public List<CursorId>? TopicIds { get; set; }
    public List<string>? LegacyIds { get; set; }
    public sealed record CursorId(string Topic, string Id);

    public bool HasSeen(NtfyMessage m) => m.Time == Time && (TopicIds?.Contains(new(m.Topic, m.Id)) == true
        || (TopicIds is null ? Ids : LegacyIds)?.Contains(m.Id) == true);

    internal StreamCursor Copy() => new()
    {
        Time = Time, Ids = [.. Ids], TopicIds = TopicIds is null ? null : [.. TopicIds],
        LegacyIds = LegacyIds is null ? null : [.. LegacyIds],
    };

    public void Advance(NtfyMessage m)
    {
        if (m.Time > Time)
        {
            Time = m.Time;
            Ids = [m.Id];
            TopicIds = [new(m.Topic, m.Id)];
            LegacyIds = null;
        }
        else if (m.Time == Time)
        {
            if (TopicIds is null)
            {
                if (Ids.Count > 0) LegacyIds = [.. Ids];
                TopicIds = [];
            }
            if (!Ids.Contains(m.Id)) Ids.Add(m.Id);
            var identity = new CursorId(m.Topic, m.Id);
            if (!TopicIds.Contains(identity)) TopicIds.Add(identity);
        }
    }
}

/// <summary>
/// <c>config.json</c> + <c>state.json</c> in one directory (default <c>%APPDATA%\NtfyBar</c>).
/// Writes are atomic (temp file + rename). <c>auth.pass</c> and <c>auth.token</c> are stored as
/// <c>dpapi:2:&lt;base64&gt;</c> when a protector is given, together with the server address they belong to:
/// an address changed in the file gets no sign-in. Plain values and the older <c>dpapi:&lt;base64&gt;</c> are
/// accepted and rewritten on the next save.
/// </summary>
public sealed class ConfigStore(string? directory = null, ISecretProtector? protector = null, ILog? log = null)
{
    public const string SecretPrefix = "dpapi:";
    private const string BoundPrefix = SecretPrefix + "2:";

    private readonly ILog _log = log ?? NullLog.Instance;
    private bool _unreadableRecent, _unreadableState, _unreadDrafts;
    private volatile string? _damagedHistory;

    internal string? DamagedHistory => _damagedHistory;

    public string Directory { get; } = directory ?? DefaultDirectory;
    public string ConfigPath => Path.Combine(Directory, "config.json");
    public string RulesPath => Path.Combine(Directory, "rules.json");
    public string StatePath => Path.Combine(Directory, "state.json");
    /// <summary>The panel's messages, encrypted like the secrets: their text can be anything that was ever on a clipboard.</summary>
    public string RecentPath => Path.Combine(Directory, "recent.dat");

    /// <summary>What this PC sent, to know it again when it comes back.</summary>
    public string SentPath => Path.Combine(Directory, "sent.dat");

    public string DraftsPath => Path.Combine(Directory, "drafts.dat");

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NtfyBar");

    /// <summary>
    /// Missing file → defaults. Unreadable or invalid JSON → null: the caller keeps its last good
    /// config, and the file is left untouched for the user to fix.
    /// </summary>
    public AppConfig? LoadConfig() => ReadSettings(ConfigPath, DecodeConfig);

    internal AppConfig? DecodeConfig(byte[]? bytes)
    {
        PlainSecretFound = SendShortcutMoved = _secretUnread = false;
        if (bytes is null) return new AppConfig();
        AppConfig config;
        try
        {
            using var doc = ParseSettings(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                _log.Error("config.json is not a JSON object; keeping the last good config");
                return null;
            }
            var root = doc.RootElement;
            if (root.Field("servers").ValueKind != JsonValueKind.Array || root.Field("topics").ValueKind != JsonValueKind.Array)
                throw new JsonException("servers and topics must be arrays");
            if (root.Field("servers").EnumerateArray().Concat(root.Field("topics").EnumerateArray())
                .Any(entry => entry.Get("id", Guid.Empty) == Guid.Empty))
                throw new JsonException("Each server and topic needs an id");
            config = AppConfig.FromJson(root);
            if (config.Servers.Any(server => server.BaseUri is null))
                throw new JsonException("A server entry needs a valid HTTP or HTTPS address");
            if (config.Topics.Any(topic => topic.ServerId == Guid.Empty || !TopicConfig.IsValidTopicName(topic.Topic)))
                throw new JsonException("A topic entry needs a valid server id and topic name");
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _log.Error($"config.json unreadable ({e.GetType().Name}); keeping the last good config");
            return null;
        }
        foreach (var s in config.Servers)
        {
            s.Auth.Pass = Reveal(s.Auth.Pass, s.Url);
            s.Auth.Token = Reveal(s.Auth.Token, s.Url);
        }
        // Here, so that no way of reading and saving the file can bypass it.
        if (Migration.MoveSendShortcut(config) is not { } moved) return config;
        SendShortcutMoved = true;
        return moved;
    }

    /// <summary>The last <see cref="LoadConfig"/> met a password or token that is not yet encrypted with its address: save it again soon.</summary>
    public bool PlainSecretFound { get; private set; }

    /// <summary>The last read met the old app-wide Send Clipboard shortcut, see <see cref="Migration.MoveSendShortcut"/>.</summary>
    internal bool SendShortcutMoved { get; private set; }

    /// <summary>What was read should be saved again without the user, unless that would lose a sign-in that cannot be read now.</summary>
    internal bool ShouldSaveAgain => (PlainSecretFound || SendShortcutMoved) && !_secretUnread;
    private bool _secretUnread;
    internal bool UnreadableSecret => _secretUnread;

    public void SaveConfig(AppConfig config, bool preserveInvalid = false) =>
        SaveConfigRevision(config, preserveInvalid, beforeCommit: null);

    internal byte[] SaveConfigRevision(AppConfig config, bool preserveInvalid, Action? beforeCommit)
    {
        var node = JsonSerializer.SerializeToNode(config, Json.ConfigOptions)!;
        foreach (var server in node["servers"]!.AsArray())
        {
            if (server?["auth"] is not JsonObject auth) continue;
            foreach (var key in new[] { "pass", "token" })
                if (auth[key]?.GetValue<string>() is { Length: > 0 } value)
                    auth[key] = Hide(value, server["url"]?.GetValue<string>());
        }
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString(Json.ConfigOptions));
        WriteAtomic(ConfigPath, bytes, preserveInvalid, beforeCommit);
        return bytes;
    }

    /// <summary>Server id → cursor. Damaged entries are skipped.</summary>
    public Dictionary<Guid, StreamCursor> LoadState()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            Dictionary<Guid, StreamCursor> state = [];
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                var value = entry.Value;
                var time = value.Get<long?>("time", null);
                if (!Guid.TryParse(entry.Name, out var id) || id == Guid.Empty || !ValidTime(time)
                    || value.Field("ids").ValueKind != JsonValueKind.Array
                    || value.Field("topicIds").ValueKind is not (JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined))
                    continue;
                var ids = ReadEntries<string>(value.Field("ids"), UsableId);
                var qualified = value.Field("topicIds").ValueKind == JsonValueKind.Array
                    ? ReadEntries<StreamCursor.CursorId>(value.Field("topicIds"), i => TopicConfig.IsValidTopicName(i.Topic) && UsableId(i.Id)) : null;
                var legacy = value.Field("legacyIds").ValueKind == JsonValueKind.Array
                    ? ReadEntries<string>(value.Field("legacyIds"), UsableId)
                    : qualified is null ? [] : ids.Except(qualified.Select(i => i.Id), StringComparer.Ordinal).ToList();
                state[id] = new() { Time = time!.Value, Ids = ids, TopicIds = qualified, LegacyIds = legacy.Count == 0 ? null : legacy };
            }
            return state;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.Warn($"state.json unreadable ({e.GetType().Name}); starting without a since cursor");
            _unreadableState = !TryArchive(StatePath, out _);
        }
        return [];
    }

    public void SaveState(IReadOnlyDictionary<Guid, StreamCursor> state) => SaveState(state, null);

    internal void SaveState(IReadOnlyDictionary<Guid, StreamCursor> state, Action? beforeCommit)
    {
        if (_unreadableState) Archive(StatePath);
        _unreadableState = false;
        WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, Json.Options), beforeCommit: beforeCommit);
    }

    internal void ArchiveDeliveryState()
    {
        if (Size(RecentPath) == 0 && Size(StatePath) == 0) return;
        Archive(RecentPath);
        _unreadableRecent = false;
        Archive(StatePath);

        static long Size(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return 0; }
        }
    }

    private bool TryArchive(string path, out string? name)
    {
        try { name = Archive(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            name = null;
            _log.Warn($"{Path.GetFileName(path)} could not be set aside ({ex.GetType().Name})");
            return false;
        }
    }

    private string? Archive(string path)
    {
        var backup = $"{path}.{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.bak";
        try { File.Move(path, backup); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        var name = Path.GetFileName(backup);
        _log.Warn($"{Path.GetFileName(path)} was set aside as {name}");
        return name;
    }

    public RulesFile? LoadRules() => ReadSettings(RulesPath, DecodeRules);

    internal RulesFile? DecodeRules(byte[]? bytes)
    {
        if (bytes is null) return new();
        try
        {
            using var doc = ParseSettings(bytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? RulesFile.FromJson(doc.RootElement) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _log.Warn($"rules.json unreadable ({ex.GetType().Name}); keeping the last good rules");
            return null;
        }
    }

    internal static JsonDocument ParseSettings(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return JsonDocument.Parse(reader.ReadToEnd());
    }

    internal static byte[]? ReadSettingsBytes(string path)
    {
        try
        {
            // The app looks at both files every second, so it must not be why a script or an editor cannot write them. Half a file
            // is not valid, and the next look gets the rest.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            file.CopyTo(bytes);
            return bytes.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static byte[]? ReadCommandSettingsBytes(string path)
    {
        var bytes = ReadSettingsBytes(path);
        if (bytes is null && (new FileInfo(path).LinkTarget is not null ||
            new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is not null && !System.IO.Directory.Exists(Path.GetDirectoryName(path))))
            throw new IOException("A settings link does not lead to a file.");
        return bytes;
    }

    private T? ReadSettings<T>(string path, Func<byte[]?, T?> decode) where T : class
    {
        try { return decode(ReadSettingsBytes(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{Path.GetFileName(path)} unreadable ({ex.GetType().Name}); keeping the last good settings");
            return null;
        }
    }

    public string BackupPath(string path) => Path.Combine(Directory, Path.GetFileNameWithoutExtension(path) + ".pre-1.4.json");

    internal void Backup(string path, byte[]? bytes)
    {
        if (bytes is null || File.Exists(BackupPath(path))) return;
        WriteAtomic(BackupPath(path), bytes);
    }

    public void SaveRules(RulesFile rules, bool preserveInvalid = false) =>
        SaveRulesRevision(rules, preserveInvalid, beforeCommit: null);

    internal byte[] SaveRulesRevision(RulesFile rules, bool preserveInvalid, Action? beforeCommit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(rules, Json.ConfigOptions);
        WriteAtomic(RulesPath, bytes, preserveInvalid, beforeCommit);
        return bytes;
    }

    /// <summary>Newest first, with current topic labels. Accepts the original recent.dat array.</summary>
    public List<RecentItem> LoadRecent(AppConfig config) => ReadHistory(config)?.Items ?? [];

    internal readonly record struct LoadedHistory(List<RecentItem> Items, List<DeletedRecent> Deleted,
        List<StoredCommand> PendingCommands, List<StoredAttachment> PendingAttachments,
        List<StoredDispatch> PendingDispatches, long ClipboardOrder)
    {
        public void Deconstruct(out List<RecentItem> items, out List<DeletedRecent> deleted) => (items, deleted) = (Items, Deleted);
    }

    // The row and its optional steps have separate validation. A deeply nested invalid step
    // must reach that validation without the JSON reader rejecting the entire file.
    private static readonly JsonSerializerOptions HistoryJson = new(Json.Compact) { MaxDepth = int.MaxValue };

    internal LoadedHistory? ReadHistory(AppConfig config)
    {
        try
        {
            var bytes = File.ReadAllBytes(RecentPath);
            using var doc = JsonDocument.Parse(protector is null ? bytes : protector.Unprotect(bytes),
                new JsonDocumentOptions { MaxDepth = HistoryJson.MaxDepth });
            var root = doc.RootElement;
            var legacy = root.ValueKind == JsonValueKind.Array;
            var items = legacy ? root : root.Field("items");
            var deleted = root.Field("deleted");
            if (items.ValueKind != JsonValueKind.Array || !legacy && deleted.ValueKind != JsonValueKind.Array)
                throw new JsonException();
            return new([.. ReadEntries<StoredRecent>(items, ValidRow, HistoryJson).Select(r => r.ToItem(config)).OfType<RecentItem>()],
                ReadEntries<DeletedRecent>(deleted, d => UsableId(d.Id) && ValidTime(d.Time) && config.Topic(d.TopicId) is not null),
                ReadEntries<StoredCommand>(root.Field("pendingCommands"), c => c.Id != Guid.Empty
                    && !string.IsNullOrWhiteSpace(c.Settings?.Command) && ValidRow(c.Message), HistoryJson)
                    .ConvertAll(c => c.Message.Steps is null ? c : c with { Message = c.Message.WithoutSteps() }),
                ReadEntries<StoredAttachment>(root.Field("pendingAttachments"), a => a.Id != Guid.Empty && ValidRow(a.Message), HistoryJson)
                    .ConvertAll(a => a.Message.Steps is null ? a : a with { Message = a.Message.WithoutSteps() }),
                ReadEntries<StoredDispatch>(root.Field("pendingDispatches"), p => ValidRow(p.Message), HistoryJson)
                    .ConvertAll(p => p.Message.Steps is null ? p : p with { Message = p.Message.WithoutSteps() }), root.Get("clipboardOrder", 0L));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or CryptographicException or NotSupportedException)
        {
            _log.Warn($"recent.dat unreadable ({e.GetType().Name}); starting without earlier messages");
            _unreadableRecent = !TryArchive(RecentPath, out var name);
            if (name is not null) _damagedHistory = name;
            return null;
        }
    }

    private static List<T> ReadEntries<T>(JsonElement array, Func<T, bool> valid, JsonSerializerOptions? options = null) where T : class
        => ReadEntries<T>(array, element => element.Deserialize<T>(options ?? Json.Compact) is { } entry && valid(entry) ? entry : null);

    private static List<T> ReadEntries<T>(JsonElement array, Func<JsonElement, T?> read) where T : class
    {
        var result = new List<T>();
        if (array.ValueKind != JsonValueKind.Array) return result;
        foreach (var element in array.EnumerateArray())
        {
            try
            {
                if (read(element) is { } entry) result.Add(entry);
            }
            catch (JsonException) { }
        }
        return result;
    }

    private static bool UsableId(string? id) => !string.IsNullOrWhiteSpace(id);
    private static bool ValidTime(long? time) => time is >= -62135596800 and <= 253402300799;
    private static bool ValidRow(StoredRecent? row) => row is { TopicId: var topic, ServerId: var server, Message: { } message }
        && topic != Guid.Empty && server != Guid.Empty && UsableId(message.Id) && message.Event == "message"
        && TopicConfig.IsValidTopicName(message.Topic) && ValidTime(message.Time)
        && Enum.IsDefined(row.Kind) && Enum.IsDefined(row.Handling)
        && message.Tags is not null && message.Actions is not null && message.Actions.All(a => a?.Action is not null && a.Label is not null);

    public void SaveRecent(IEnumerable<RecentItem> items) =>
        WriteProtectedHistory(JsonSerializer.SerializeToUtf8Bytes(items.Select(StoredRecent.WithSteps).ToList(), Json.Compact));

    internal void SaveHistory(StoredHistory history, Action? beforeCommit = null)
    {
        if (history.PendingCommands is { } commands && commands.Exists(c => c.Message.Steps is not null))
            history = history with { PendingCommands = commands.ConvertAll(c => c with { Message = c.Message.WithoutSteps() }) };
        if (history.PendingAttachments is { } attachments && attachments.Exists(a => a.Message.Steps is not null))
            history = history with { PendingAttachments = attachments.ConvertAll(a => a with { Message = a.Message.WithoutSteps() }) };
        if (history.PendingDispatches is { } dispatches && dispatches.Exists(p => p.Message.Steps is not null))
            history = history with { PendingDispatches = dispatches.ConvertAll(p => p with { Message = p.Message.WithoutSteps() }) };
        WriteProtectedHistory(JsonSerializer.SerializeToUtf8Bytes(history, Json.Compact), beforeCommit);
    }

    private void WriteProtectedHistory(byte[] bytes, Action? beforeCommit = null)
    {
        if (_unreadableRecent)
        {
            if (Archive(RecentPath) is { } name) _damagedHistory = name;
            _unreadableRecent = false;
        }
        WriteAtomic(RecentPath, protector is null ? bytes : protector.Protect(bytes), beforeCommit: beforeCommit);
    }

    /// <summary>Null: the file cannot be opened now, so ask again later. A damaged one counts as empty.</summary>
    internal List<SentMessage>? LoadSent()
    {
        try
        {
            if (ReadSettingsBytes(SentPath) is not { } bytes) return [];
            using var doc = JsonDocument.Parse(protector is null ? bytes : protector.Unprotect(bytes));
            return ReadEntries<SentMessage>(doc.RootElement, m => m.At != default && m.Tags is not null && (m.Id is null) != (m.Words is null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"sent.dat could not be opened ({e.GetType().Name}); trying again later");
            return null;
        }
        catch (Exception e) when (e is JsonException or CryptographicException or NotSupportedException)
        {
            _log.Warn($"sent.dat unreadable ({e.GetType().Name}); messages sent before this start may come back as new ones");
            return [];
        }
    }

    internal void SaveSent(IReadOnlyList<SentMessage> sent)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(sent, Json.Compact);
        WriteAtomic(SentPath, protector is null ? bytes : protector.Protect(bytes));
    }

    public void SaveDrafts(Drafts drafts)
    {
        drafts = drafts with
        {
            Servers = [.. drafts.Servers.Select(s => s with { Url = SafeDraftAddress(s.Url) })],
            NewMarketplace = SafeDraftAddress(SingleLine(drafts.NewMarketplace)),
        };
        if (drafts.IsEmpty)
        {
            if (!_unreadDrafts) DeleteDrafts();
            return;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(drafts, Json.ConfigOptions);
        WriteAtomic(DraftsPath, protector is null ? bytes : protector.Protect(bytes));
        _unreadDrafts = false;
    }

    public Drafts? TakeDrafts()
    {
        byte[]? bytes;
        try { bytes = ReadSettingsBytes(DraftsPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"drafts.dat could not be opened ({e.GetType().Name}); it stays for the next start");
            _unreadDrafts = true;
            return null;
        }
        if (bytes is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(protector is null ? bytes : protector.Unprotect(bytes));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            var publish = root.Get<PublishDraft?>("publish", null);
            var report = root.Get<ReportDraft?>("report", null);
            var drafts = new Drafts
            {
                Publish = publish is { Message: not null, Title: not null, Tags: not null, Priority: >= 1 and <= 5, Files: not null }
                    && publish.Files.All(path => !string.IsNullOrEmpty(path) && !path.Contains('\0')) ? publish : null,
                Topics = ReadEntries<TopicDraft>(root.Field("topics"), entry =>
                    EditParts(entry) is { } parts && Json.ParseEnum<TopicConfig.PlanShape>(entry.Get<string?>("shape", null)) is { } shape
                    && entry.Get("threshold", 0) is >= 4 and <= 6
                        ? new(parts.Original, TopicConfig.FromJson(parts.Draft), entry.Get("isNew", false), shape, entry.Get("threshold", 6))
                        : null),
                Rules = ReadEntries<RuleDraft>(root.Field("rules"), entry => EditParts(entry) is { } parts
                    && parts.Original.ContainsKey("topicIds") && parts.Draft.Field("topicIds").ValueKind != JsonValueKind.Undefined
                    ? new(parts.Original, Rule.FromJson(parts.Draft), entry.Get("isNew", false)) : null),
                Servers = ReadEntries<ServerDraft>(root.Field("servers"), s => s.Id != Guid.Empty
                    && s.Type is null or AuthTypes.None or AuthTypes.Basic or AuthTypes.Token),
                SelectedTopic = root.Get<Guid?>("selectedTopic", null),
                SelectedRule = root.Get<Guid?>("selectedRule", null),
                SelectedServer = root.Get<Guid?>("selectedServer", null),
                NewMarketplace = SingleLine(root.Get<string?>("newMarketplace", null)),
                Report = report is { Kind: not null, Title: not null, Details: not null } ? report : null,
            };
            return drafts.IsEmpty ? null : drafts;
        }
        catch (Exception e) when (e is JsonException or CryptographicException or NotSupportedException)
        {
            _log.Warn($"drafts.dat unreadable ({e.GetType().Name}); starting without drafts");
            return null;
        }
        finally
        {
            try { DeleteDrafts(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"drafts.dat could not be deleted ({e.GetType().Name})");
            }
        }
    }

    private void DeleteDrafts()
    {
        try { File.Delete(DraftsPath); }
        catch (DirectoryNotFoundException) { }
    }

    private static (JsonObject Original, JsonElement Draft)? EditParts(JsonElement entry)
    {
        var original = entry.Field("original");
        var draft = entry.Field("draft");
        var id = original.Get("id", Guid.Empty);
        return id != Guid.Empty && id == draft.Get("id", Guid.Empty) ? (original.Deserialize<JsonObject>()!, draft) : null;
    }

    private static string? SingleLine(string? value) =>
        !string.IsNullOrEmpty(value) && value == value.ReplaceLineEndings("") ? value : null;

    private static string? SafeDraftAddress(string? value)
    {
        if (value is null) return null;
        var plain = value.IndexOfAny(['@', '?', '#']) < 0;
        // Half typed, "https://name:password" has no @ yet.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            return plain && !value.Replace("://", "", StringComparison.Ordinal).Contains(':') ? value : null;
        return plain ? value : new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
    }

    private string Hide(string plain, string? url) =>
        protector is null || plain.StartsWith(SecretPrefix, StringComparison.Ordinal)
            ? plain
            : BoundPrefix + Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(Origin(url) + "\n" + plain)));

    private string? Reveal(string? stored, string url)
    {
        if (protector is null || string.IsNullOrEmpty(stored)) return stored;
        if (!stored.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            PlainSecretFound = true;
            return stored;
        }
        try
        {
            var bound = stored.StartsWith(BoundPrefix, StringComparison.Ordinal);
            var plain = Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(stored[(bound ? BoundPrefix : SecretPrefix).Length..])));
            if (!bound)
            {
                PlainSecretFound = true;
                return plain;
            }
            var end = plain.IndexOf('\n');
            if (end >= 0 && plain[..end] == Origin(url)) return plain[(end + 1)..];
            _log.Error("a server address changed outside Settings; enter its sign-in again in Settings");
            _secretUnread = true;
            return "";
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            _log.Error($"a stored secret could not be decrypted ({e.GetType().Name}); re-enter it in Settings");
            _secretUnread = true;
            return "";
        }
    }

    private static string Origin(string? url) =>
        ServerConfig.ValidatedUri(url) is { } uri ? $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}" : "";

    private void WriteAtomic(string path, byte[] bytes, bool preserveInvalid = false, Action? beforeCommit = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            beforeCommit?.Invoke();
            if (preserveInvalid && File.Exists(path)) File.Replace(tmp, path, path + ".invalid");
            else File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
