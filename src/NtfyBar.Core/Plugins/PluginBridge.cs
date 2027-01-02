using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NtfyBar.Core;

internal sealed class PluginRedactor(AppConfig config)
{
    private readonly (string Value, string Replacement)[] _values = config.Topics
        .Where(t => !string.IsNullOrEmpty(t.Topic)).Select(t => (t.Topic, "[topic]"))
        .Concat(config.Servers.Where(s => s.BaseUri is not null).SelectMany(s => new[]
        {
            (s.BaseUri!.AbsoluteUri.TrimEnd('/'), "[server]"), (s.BaseUri!.Host, "[server]"),
        })).Where(p => p.Item1.Length > 0).Distinct().OrderByDescending(p => p.Item1.Length).ToArray();

    private string Redact(string text)
    {
        foreach (var (value, replacement) in _values) text = text.Replace(value, replacement, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private JsonNode? Redact(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (key, value) in obj) result[key] = Redact(value);
            return result;
        }
        if (node is JsonArray array) return new JsonArray(array.Select(Redact).ToArray());
        return node is JsonValue text && text.TryGetValue<string>(out var str) ? JsonValue.Create(Redact(str)) : node?.DeepClone();
    }

    public object Topic(TopicConfig topic) => new { topic.Id, label = Redact(topic.DisplayLabel) };

    public JsonNode? Message(RecentItem item)
    {
        var n = item.Ntfy;
        // Keep documented web links and the display fields of actions and attachments.
        var message = (JsonObject)JsonSerializer.SerializeToNode(new
        {
            item.Id, n.Time, message = n.Message ?? "", item.Priority, item.Tags, item.IsCatchUp, n.Title, click = WebLink(n.Click), icon = WebLink(n.Icon),
            n.ContentType,
            actions = n.Actions.Count == 0 ? null : n.Actions.Select(a => new { a.Id, a.Action, a.Label, url = WebLink(a.Url), a.Method, a.Clear }),
            attachment = n.Attachment is { } a ? new { a.Name, url = WebLink(a.Url), a.Type, a.Size, a.Expires } : null,
        }, Json.Compact)!;
        var redacted = new JsonObject();
        foreach (var (key, value) in message) redacted[key] = Redact(value);
        return redacted;
    }

    private static string? WebLink(string? value) => SafeOpen.Url(value) is not null ? value : null;
}

public sealed partial class PluginManager
{
    private const int StorageCap = 1024 * 1024;

    private async Task<PluginBridgeResult> Bridge(PluginPackage package, PluginTrigger trigger, RecentItem message, string method,
        JsonElement args, bool preview, CancellationToken token)
    {
        Func<PluginBridgeResult>? offThread = null;
        Task<PublishResult>? sending = null;
        var reply = await _engine.OnPluginContext(() =>
        {
            if (!CanBridge()) return PluginBridgeResult.Deny;
            return PrepareBridge(package, trigger, message, method, args, preview, token,
                work => offThread = work, send => sending = send, CanBridge);
        }, token).ConfigureAwait(false);
        if (sending is not null)
        {
            var sent = (await sending.WaitAsync(token).ConfigureAwait(false)).Ok;
            if (sent) _engine.CountPluginSend();
            return PluginBridgeResult.Allow(sent);
        }
        if (offThread is null) return reply;
        return CanBridge() ? offThread() : PluginBridgeResult.Deny;

        bool CanBridge() => !token.IsCancellationRequested && _engine.PluginCallsAllowed && Active(package)
            && (preview || Current(trigger, message))
            && PluginPermissions.Bridge.TryGetValue(method, out var permission)
            && (permission is null || Allowed(package, permission));
    }

    private PluginBridgeResult PrepareBridge(PluginPackage package, PluginTrigger trigger, RecentItem message, string method, JsonElement args,
        bool preview, CancellationToken token, Action<Func<PluginBridgeResult>> offThread, Action<Task<PublishResult>> send, Func<bool> canCommit)
    {
        if (preview)
            return method switch
            {
                "history" or "topics" => PluginBridgeResult.Allow(Array.Empty<object>()),
                "storage.get" => new(true),
                _ => PluginBridgeResult.Allow(true),
            };
        var config = _engine.Config;
        var arg = args.GetArrayLength() > 0 ? args[0] : default;
        switch (method)
        {
            case "history":
                var topicId = Guid.TryParse(arg.Field("topicId").Text(), out var requested) ? requested : trigger.Id;
                Func<RecentItem, bool> owned = trigger.Includes;
                if (topicId != trigger.Id)
                {
                    if (!Allowed(package, "topics.read") || config.Topic(topicId) is not { } other
                        || config.Server(other.ServerId)?.BaseUri is not { } otherAddress) return PluginBridgeResult.Deny;
                    owned = row => row.Ntfy.Topic == other.Topic && Equals(ServerConfig.ValidatedUri(row.ServerAddress), otherAddress)
                        && trigger.Reached(row);
                }
                var limit = Math.Clamp(Integer(arg.Field("limit")) ?? 50, 1, 200);
                var before = Integer(arg.Field("before"));
                var after = before is null ? Integer(arg.Field("after")) : null;
                var rows = _engine.History.PluginPage(topicId, (int)limit, after is not null,
                    m => owned(m) && (before is null || m.Ntfy.Time < before)
                        && (after is null || m.Ntfy.Time > after));
                offThread(() => History(config, rows));
                return new(true);
            case "topics":
                var topics = new PluginRedactor(config);
                return PluginBridgeResult.Allow(config.Topics.Select(topics.Topic).ToArray());
            case "publish":
                if (!Guid.TryParse(arg.Field("topicId").Text(), out var target)
                    || arg.Field("message").Text() is not { Length: > 0 and <= 4096 } body) return PluginBridgeResult.Deny;
                var delay = Integer(arg.Field("delay"));
                if (arg.Field("delay").ValueKind != JsonValueKind.Undefined && delay is not (>= 10 and <= 259_200))
                    return PluginBridgeResult.Deny;
                var tags = arg.Field("tags");
                var tagList = tags.ValueKind == JsonValueKind.Array
                    ? tags.EnumerateArray().Select(t => t.Text()).OfType<string>().Take(10).Select(t => Shorten(t, 64)!).ToArray() : [];
                var request = new PublishRequest(target, body, Shorten(arg.Field("title").Text(), 256),
                    (int)Math.Clamp(Integer(arg.Field("priority")) ?? 3, 1, 5), tagList,
                    SafeOpen.Url(arg.Field("click").Text())?.AbsoluteUri, (int?)delay);
                if (config.Topic(target) is not { Enabled: true }) return PluginBridgeResult.Allow(false);
                send(_engine.PublishPluginAsync(request, package.StorageName, token, canCommit));
                return new(true);
            case "copy":
                if (arg.Text() is not { } text || Encoding.UTF8.GetByteCount(text) > StorageCap) return PluginBridgeResult.Deny;
                _engine.EmitPluginEffect(new Effect.Copy(text) { Source = message });
                return PluginBridgeResult.Allow(true);
            case "openURL":
                if (arg.Text() is not { Length: <= 8192 } address || SafeOpen.Url(address) is not { } url
                    || !_open.Allow(package.Id, _engine.PluginNow)) return PluginBridgeResult.Deny;
                if (!config.IsPaused(_engine.PluginNow)) _engine.EmitPluginEffect(new Effect.OpenUrl(url) { Source = message });
                return PluginBridgeResult.Allow(true);
            case "log":
                if (arg.Text() is not { Length: <= 1024 }) return PluginBridgeResult.Deny;
                // JS can put trigger data in its log string. Keep only the event and package id.
                _engine.LogPluginActivity(package.Id);
                return PluginBridgeResult.Allow(true);
            default:
                offThread(() => Storage(package, method, arg, args, canCommit));
                return new(true);
        }
    }

    private static PluginBridgeResult History(AppConfig config, IReadOnlyList<RecentItem> rows)
    {
        var redactor = new PluginRedactor(config);
        var history = new List<JsonNode?>();
        var bytes = 0;
        foreach (var row in rows)
        {
            var value = redactor.Message(row);
            bytes += Encoding.UTF8.GetByteCount(value!.ToJsonString(Json.Compact));
            if (bytes > 2 * StorageCap) break;
            history.Add(value);
        }
        return PluginBridgeResult.Allow(history);
    }

    internal static string StorageName(string id, string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "\0" + source))) + ".json";

    private PluginBridgeResult Storage(PluginPackage package, string method, JsonElement arg, JsonElement args, Func<bool> canCommit)
    {
        if (arg.Text() is not { Length: > 0 and <= 200 } key) return PluginBridgeResult.Deny;
        try
        {
            var name = package.StorageName;
            var path = Path.Combine(DataDirectory, name);
            PluginFiles.RequireDirectory(DataDirectory);
            // A bundled id has always belonged to the app, so its old id-only data has a known owner.
            var legacy = package.Source == Bundled && !File.Exists(path) && File.Exists(Path.Combine(DataDirectory, package.Id + ".json"));
            var dataName = legacy ? package.Id + ".json" : name;
            var values = legacy || File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(PluginFiles.Read(DataDirectory, dataName, StorageCap, nameLimit: 105), Json.Compact) ?? []
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (method == "storage.get") return values.TryGetValue(key, out var value) ? new(true, value) : new(true);
            if (method == "storage.set") values[key] = args[1];
            else values.Remove(key);
            var data = JsonSerializer.SerializeToUtf8Bytes(values, Json.Compact);
            if (data.Length > StorageCap) return PluginBridgeResult.Deny;
            Directory.CreateDirectory(DataDirectory);
            var tmp = Path.Combine(DataDirectory, ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(data);
                    file.Flush(flushToDisk: true);
                }
                lock (_state)
                {
                    if (!canCommit()) return PluginBridgeResult.Deny;
                    File.Move(tmp, path, overwrite: true);
                    if (legacy)
                        try { File.Delete(Path.Combine(DataDirectory, dataName)); }
                        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
                }
            }
            finally { File.Delete(tmp); }
            return PluginBridgeResult.Allow(true);
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex) || ex is JsonException) { return PluginBridgeResult.Deny; }
    }

    private static long? Integer(JsonElement value) => value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number) && number is >= long.MinValue and < (double)long.MaxValue ? (long)number : null;

    private static string? Shorten(string? text, int length) => text is not null && text.Length > length ? text[..length] : text;
}
