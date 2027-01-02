using System.Text.Json;
using System.Text.Json.Serialization;
using PadinaKit;

namespace NtfyBar.Core;

internal sealed record StoredStep(DateTimeOffset At, string What, string Who, string? Code, string? Name, DateTimeOffset? Until)
{
    internal static StoredStep From(NoticeStep step) => new(step.At, step.What, step.Who, step.Code, step.Name, step.Until);
    internal NoticeStep ToStep() => new(At, What, Who, Code, Name, Until);
}

/// <summary>A step is optional even when its JSON can't be read as a step.</summary>
internal sealed class StoredStepsConverter : JsonConverter<StoredStep[]>
{
    public override StoredStep[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        var steps = new List<StoredStep>();
        var count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (++count > RecentItem.StepLimit || reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }
            using var document = JsonDocument.ParseValue(ref reader);
            var value = document.RootElement;
            try
            {
                if (value.Deserialize<StoredStep>(Json.Compact) is { What: not null, Who: not null } step
                    && value.Field("at").ValueKind == JsonValueKind.String)
                    steps.Add(step);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        }
        if (count > RecentItem.StepLimit) return null;
        return steps.Count == 0 ? null : steps.ToArray();
    }

    public override void Write(Utf8JsonWriter writer, StoredStep[] value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
