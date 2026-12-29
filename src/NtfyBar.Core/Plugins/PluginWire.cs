using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

internal static class PluginWire
{
    internal const int MaxFrame = 4 * 1024 * 1024;
    internal const int MaxResult = 512 * 1024;
    internal const int MaxCalls = 64;

    internal static readonly JsonSerializerOptions Options = new(Json.Compact)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 48,
    };

    internal static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    internal static string? Text(this JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static bool Null(this JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    internal static JsonElement? Read(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[4];
        if (stream.Read(prefix[..1]) == 0) return null;
        stream.ReadExactly(prefix[1..]);
        var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size is <= 0 or > MaxFrame) throw new InvalidDataException("Invalid plugin frame length");
        var data = new byte[size];
        stream.ReadExactly(data);
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = Options.MaxDepth });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid plugin frame");
        ValidateJson(root);
        return root.Clone();
    }

    internal static void ValidateJson(JsonElement value)
    {
        try
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in value.EnumerateObject())
                    {
                        if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate plugin frame property");
                        ValidateJson(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray()) ValidateJson(item);
                    break;
                case JsonValueKind.String:
                    _ = value.GetString();
                    break;
            }
        }
        catch (InvalidOperationException ex) { throw new InvalidDataException("Invalid plugin JSON string", ex); }
    }

    internal static void Write<T>(Stream stream, T message)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (data.Length > MaxFrame) throw new InvalidDataException("Plugin frame too large");
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, data.Length);
        stream.Write(prefix);
        stream.Write(data);
        stream.Flush();
    }

    internal static bool Fields(this JsonElement value, params string[] allowed)
        => value.EnumerateObject().All(p => allowed.Contains(p.Name, StringComparer.Ordinal));

    internal static int Number(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;
}

/// <summary>Starts a worker that serves only this plugin of this source.</summary>
public delegate IPluginProcess PluginLaunch(string id, string source, bool preview);

public interface IPluginProcess : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
}

internal sealed record PluginInvocation(string Id, long Revision, byte[] Script, string[] Grants, string Hook, string Mode, JsonElement Arguments, bool Preview = false, string Source = "");
internal sealed record PluginBridgeResult(bool Ok, JsonElement? Value = null)
{
    public static PluginBridgeResult Allow<T>(T value) => new(true, PluginWire.Value(value));
    public static PluginBridgeResult Deny { get; } = new(false);
}
