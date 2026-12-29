using System.Text;
using System.Text.Json;

namespace NtfyBar.Core;

internal sealed record PluginPopup(string Title, string Icon, PopupAccent Accent, int Timeout,
    PopupPosition? Position, PopupLevel? Level, List<PopupContent.Block> Blocks, List<PopupContent.Button> Buttons,
    JsonElement State)
{
    internal static PluginPopup Parse(JsonElement value)
    {
        static ProviderException Invalid(string reason) => new($"invalid popup: {reason}");
        static string Required(JsonElement element, int max, string field, bool empty = false) =>
            element.Text() is { } text && text.Length <= max && (empty || text.Length > 0)
                ? text : throw Invalid($"{field} must be a string up to {max} characters");
        static T? Optional<T>(JsonElement element, string field) where T : struct, Enum =>
            element.ValueKind == JsonValueKind.Undefined ? null
                : Json.ParseEnum<T>(element.Text()) ?? throw Invalid($"unknown {field}");
        static IEnumerable<JsonElement> Items(JsonElement element, int max, string field)
        {
            if (element.ValueKind == JsonValueKind.Undefined) return [];
            if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > max)
                throw Invalid($"{field} must be an array of up to {max} items");
            return element.EnumerateArray();
        }

        if (value.ValueKind != JsonValueKind.Object) throw Invalid("popup must be an object");
        var title = Required(value.Field("title"), 200, "title");
        var icon = value.Field("icon");
        var iconName = icon.ValueKind == JsonValueKind.Undefined ? "puzzlepiece.extension.fill" : Required(icon, 60, "icon");
        if (!PluginManifest.Matches(iconName, @"\A[a-z0-9.]+\z")) throw Invalid("icon must be a symbol name");
        var accent = Optional<PopupAccent>(value.Field("accent"), "accent") ?? PopupAccent.Info;
        var position = Optional<PopupPosition>(value.Field("position"), "position");
        var level = Optional<PopupLevel>(value.Field("level"), "level");
        var timeoutValue = value.Field("timeoutSec");
        var timeout = timeoutValue.ValueKind == JsonValueKind.Undefined ? 0 : timeoutValue.Number();
        if (timeout is < 0 or > 600) throw Invalid("timeoutSec must be 0…600");

        var blocks = new List<PopupContent.Block>();
        foreach (var block in Items(value.Field("blocks"), 20, "blocks"))
        {
            if (block.ValueKind != JsonValueKind.Object) throw Invalid("each block must be an object");
            if (block.Field("text") is { ValueKind: not JsonValueKind.Undefined } text)
                blocks.Add(new PopupContent.TextBlock(Required(text, 4096, "text", empty: true), Markdown: true));
            else if (block.Field("kv") is { ValueKind: not JsonValueKind.Undefined } kv)
            {
                var rows = Items(kv, 50, "kv").Select(row =>
                {
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2)
                        throw Invalid("kv rows must be [key, value] strings");
                    return (Required(row[0], 200, "key", empty: true), Required(row[1], 1000, "value", empty: true));
                }).ToArray();
                blocks.Add(new PopupContent.KeyValueBlock(rows));
            }
            else if (block.Field("progress") is { ValueKind: not JsonValueKind.Undefined } progress)
            {
                if (progress.ValueKind != JsonValueKind.Number || !progress.TryGetDouble(out var number) || number is < 0 or > 1)
                    throw Invalid("progress must be 0…1");
                var label = block.Field("label").Text();
                blocks.Add(new PopupContent.ProgressBlock(number, label is { Length: > 200 } ? label[..200] : label));
            }
            else if (block.Field("badge") is { ValueKind: not JsonValueKind.Undefined } badge)
                blocks.Add(new PopupContent.BadgeBlock(Required(badge, 40, "badge")));
        }

        var buttons = new List<PopupContent.Button>();
        foreach (var button in Items(value.Field("buttons"), 3, "buttons"))
        {
            var id = Required(button.Field("id"), 40, "button id");
            if (!PluginManifest.Matches(id, @"\A[A-Za-z0-9_-]+\z") || buttons.Any(b => b.Id == id))
                throw Invalid("invalid or duplicate button id");
            var label = Required(button.Field("label"), 40, "button label");
            var style = Optional<PopupButtonStyle>(button.Field("style"), "button style") ?? PopupButtonStyle.Default;
            buttons.Add(new(id, label, new PopupAction.Plugin(id), style));
        }

        var state = value.Field("state");
        if (state.ValueKind == JsonValueKind.Undefined) state = PluginWire.Value<object?>(null);
        if (Encoding.UTF8.GetByteCount(state.GetRawText()) > 64 * 1024) throw Invalid("state larger than 64 KB");
        return new(title, iconName, accent, timeout, position, level, blocks, buttons, state);
    }

    internal PopupContent Content(string pluginId, string name, long revision, ProviderContext context, string? key = null)
    {
        var buttons = new List<PopupContent.Button>(Buttons)
        {
            new(Buttons.Any(b => b.Id == "dismiss") ? "ntfybar-dismiss" : "dismiss", "Dismiss", new PopupAction.Dismiss(),
                Buttons.Any(b => b.Style == PopupButtonStyle.Prominent) ? PopupButtonStyle.Default : PopupButtonStyle.Prominent,
                Clears: true),
        };
        return new()
        {
            Key = key ?? $"plugin-{pluginId}-{context.Topic.Id}-{context.Message.Id}",
            Header = $"{context.Label} · {name}", Date = DateTimeOffset.UtcNow, Title = Title, Icon = Icon, Accent = Accent,
            Blocks = context.Preview ? Blocks.Select(b => b is PopupContent.TextBlock text
                ? text with { Text = string.Concat(PopupText.Parse(text).Select(part => part.Text)), Markdown = false } : b).ToArray() : Blocks,
            Buttons = context.Preview ? buttons.Select(b => b with { Action = new PopupAction.Dismiss() }).ToArray() : buttons, TimeoutSec = Timeout, Position = Position ?? context.Topic.Popup.Position,
            Level = Level ?? context.Topic.Popup.Level, TopicId = context.Topic.Id, MessageId = context.Message.Id,
            Plugin = new(pluginId, State, revision),
        };
    }
}
