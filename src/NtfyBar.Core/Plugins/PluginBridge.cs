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
            foreach (var (key, value) in obj) result[Redact(key)] = Redact(value);
            return result;
        }
        if (node is JsonArray array) return new JsonArray(array.Select(Redact).ToArray());
        return node is JsonValue text && text.TryGetValue<string>(out var str) ? JsonValue.Create(Redact(str)) : node?.DeepClone();
    }

    public object Topic(TopicConfig topic) => new { topic.Id, label = Redact(topic.DisplayLabel) };

    public JsonNode? Message(RecentItem item)
    {
        var n = item.Ntfy;
        // Keep the wire's field names even if they contain part of a topic's name.
        var message = (JsonObject)JsonSerializer.SerializeToNode(new
        {
            item.Id, n.Time, message = n.Message ?? "", item.Priority, item.Tags, item.IsCatchUp, n.Title, n.Click, n.Icon,
            n.ContentType, actions = n.Actions.Count == 0 ? null : n.Actions, n.Attachment,
        }, Json.Compact)!;
        var redacted = new JsonObject();
        foreach (var (key, value) in message) redacted[key] = Redact(value);
        return redacted;
    }
}

public sealed partial class PluginManager
{
    private const int StorageCap = 1024 * 1024;

    private PluginBridgeResult Bridge(PluginPackage package, Guid trigger, string method, JsonElement args, bool preview)
    {
        if (!_engine.PluginCallsAllowed || !Active(package) || !preview && _engine.Config.Topic(trigger) is not { Enabled: true }
            || !PluginPermissions.Bridge.TryGetValue(method, out var permission)
            || permission is not null && !Allowed(package, permission)) return PluginBridgeResult.Deny;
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
                var topicId = Guid.TryParse(arg.Field("topicId").Text(), out var requested) ? requested : trigger;
                if (topicId != trigger && (!Allowed(package, "topics.read") || config.Topic(topicId) is null))
                    return PluginBridgeResult.Deny;
                var limit = Math.Clamp(Integer(arg.Field("limit")) ?? 50, 1, 200);
                var before = Integer(arg.Field("before"));
                var after = before is null ? Integer(arg.Field("after")) : null;
                var redactor = new PluginRedactor(config);
                var rows = _engine.History.Recent(topicId).Where(m => (before is null || m.Ntfy.Time < before)
                    && (after is null || m.Ntfy.Time > after));
                if (after is not null) rows = rows.Reverse().Take((int)limit).Reverse();
                var history = new List<JsonNode?>();
                var bytes = 0;
                foreach (var row in rows.Take((int)limit))
                {
                    var value = redactor.Message(row);
                    bytes += Encoding.UTF8.GetByteCount(value!.ToJsonString(Json.Compact));
                    if (bytes > 2 * StorageCap) break;
                    history.Add(value);
                }
                return PluginBridgeResult.Allow(history);
            case "topics":
                var topics = new PluginRedactor(config);
                return PluginBridgeResult.Allow(config.Topics.Select(topics.Topic).ToArray());
            case "publish":
                if (!Guid.TryParse(arg.Field("topicId").Text(), out var target) || config.Topic(target) is null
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
                _engine.EmitPluginEffect(new Effect.Publish(request, package.Id));
                return PluginBridgeResult.Allow(true);
            case "copy":
                if (arg.Text() is not { } text || Encoding.UTF8.GetByteCount(text) > StorageCap) return PluginBridgeResult.Deny;
                _engine.EmitPluginEffect(new Effect.Copy(text));
                return PluginBridgeResult.Allow(true);
            case "openURL":
                if (arg.Text() is not { Length: <= 8192 } address || SafeOpen.Url(address) is not { } url
                    || !_open.Allow(package.Id, _engine.PluginNow)) return PluginBridgeResult.Deny;
                if (!config.IsPaused(_engine.PluginNow)) _engine.EmitPluginEffect(new Effect.OpenUrl(url));
                return PluginBridgeResult.Allow(true);
            case "log":
                if (arg.Text() is not { Length: <= 1024 }) return PluginBridgeResult.Deny;
                // JS can put trigger data in its log string. Keep only the event and package id.
                _engine.LogPluginActivity(package.Id);
                return PluginBridgeResult.Allow(true);
            default:
                return Storage(package.Id, method, arg, args);
        }
    }

    private PluginBridgeResult Storage(string id, string method, JsonElement arg, JsonElement args)
    {
        if (arg.Text() is not { Length: > 0 and <= 200 } key) return PluginBridgeResult.Deny;
        try
        {
            var name = id + ".json";
            var path = Path.Combine(DataDirectory, name);
            PluginFiles.RequireDirectory(DataDirectory);
            var values = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(PluginFiles.Read(DataDirectory, name, StorageCap, nameLimit: 105), Json.Compact) ?? []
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
                File.Move(tmp, path, overwrite: true);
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
