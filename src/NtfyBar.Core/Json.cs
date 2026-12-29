using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

/// <summary>
/// Shared JSON settings plus tolerant field readers: every field falls back to its own default,
/// so an old, partial or hand-edited file (or an odd field in a server message) never wipes the
/// rest (same pattern as the macOS app).
/// </summary>
internal static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,

        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Raw UTF-8 instead of \uXXXX: Hebrew/emoji text would otherwise triple in size and can
        // push a 4000-byte message over ntfy's JSON body limit.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions ConfigOptions = new(Options)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>Same, without indentation: request bodies count against ntfy's size limits.</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static T Get<T>(this JsonElement o, string name, T fallback)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return fallback;
        try
        {
            return v.Deserialize<T>(Options) ?? fallback;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return fallback;
        }
    }

    public static JsonElement Field(this JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var field) ? field : default;

    public static IEnumerable<JsonProperty> ObjectFields(this JsonElement o) =>
        o.ValueKind == JsonValueKind.Object ? o.EnumerateObject() : [];

    public static Dictionary<string, T> ObjectMap<T>(this JsonElement o, Func<JsonElement, T> read)
    {
        var values = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var property in o.ObjectFields()) values[property.Name] = read(property.Value);
        return values;
    }

    public static Dictionary<string, JsonElement>? Unknown(this JsonElement o, params string[] known)
    {
        Dictionary<string, JsonElement>? extra = null;
        foreach (var property in o.ObjectFields())
            if (!known.Contains(property.Name, StringComparer.Ordinal))
                (extra ??= [])[property.Name] = property.Value.Clone();
        return extra;
    }

    public static T GetEnum<T>(this JsonElement o, string name, T fallback) where T : struct, Enum =>
        ParseEnum<T>(o.Get<string?>(name, null)) ?? fallback;

    public static T? ParseEnum<T>(string? value) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
        && JsonNamingPolicy.CamelCase.ConvertName(parsed.ToString()) == value ? parsed : null;

    public static Dictionary<string, T> ReadMap<T>(this JsonElement o, string name, Func<JsonElement, T> read)
    {
        var field = o.Field(name);
        if (field.ValueKind == JsonValueKind.Undefined) return [];
        if (field.ValueKind != JsonValueKind.Object) throw new JsonException($"{name} must be an object");
        return field.ObjectMap(read);
    }

    public static List<string> ReadStrings(this JsonElement o, string name, List<string> fallback)
    {
        var field = o.Field(name);
        if (field.ValueKind == JsonValueKind.Undefined) return fallback;
        if (field.ValueKind != JsonValueKind.Array || field.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.String))
            throw new JsonException($"{name} must be an array of strings");
        return [.. field.EnumerateArray().Select(i => i.GetString()!)];
    }

    public static void CheckId(this JsonElement o, string name)
    {
        var field = o.Field(name);
        if (field.ValueKind != JsonValueKind.Undefined && (field.ValueKind != JsonValueKind.String || !field.TryGetGuid(out _)))
            throw new JsonException($"{name} must be a GUID");
    }

    public static List<T> ReadObjectList<T>(this JsonElement o, string name, Func<JsonElement, T> read, List<T> fallback)
    {
        var field = o.Field(name);
        if (field.ValueKind == JsonValueKind.Undefined) return fallback;
        if (field.ValueKind != JsonValueKind.Array) throw new JsonException($"{name} must be an array");
        var items = new List<T>();
        foreach (var item in field.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new JsonException($"{name} must contain objects");
            items.Add(read(item));
        }
        return items;
    }

    /// <summary>Array of objects, each read on its own; non-objects are skipped.</summary>
    public static List<T> GetList<T>(this JsonElement o, string name, Func<JsonElement, T?> read, List<T> fallback) where T : class
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return fallback;
        var list = new List<T>();
        foreach (var e in v.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Object && read(e) is { } item)
                list.Add(item);
        return list;
    }
}
