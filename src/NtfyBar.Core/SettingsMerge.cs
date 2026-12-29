using System.Text.Json;
using System.Text.Json.Nodes;

namespace NtfyBar.Core;

/// <summary>Reapplies the fields changed in a settings draft to a newer stored record.</summary>
public static class SettingsMerge
{
    public static JsonObject Snapshot<T>(T value) => JsonSerializer.SerializeToNode(value, Json.ConfigOptions)!.AsObject();

    public static JsonElement Apply<T>(JsonObject original, T draft, T current, AppConfig? config = null)
    {
        var latest = Snapshot(current);
        var edited = Snapshot(draft);
        MergeObject(original, edited, latest);
        if (draft is Rule rule && current is Rule existing)
        {
            var before = original["topicIds"];
            var scopeEdited = !JsonNode.DeepEquals(before, edited["topicIds"]);
            var selected = scopeEdited ? rule : existing;
            if (!selected.InvalidScope)
            {
                IEnumerable<Guid> scope = selected.TopicIds;
                if (before is JsonArray ids && ids.All(id => Guid.TryParse(id?.ToString(), out _))
                    && !rule.InvalidScope && !existing.InvalidScope)
                {
                    var old = ids.Select(id => Guid.Parse(id!.ToString())).ToHashSet();
                    scope = existing.TopicIds.Except(old.Except(rule.TopicIds)).Union(rule.TopicIds.Except(old));
                }
                var topics = scope.Distinct().Where(id => config is null || config.Topic(id) is not null).ToArray();
                var choseAny = scopeEdited && rule.TopicIds.Count == 0;
                if (topics.Length == 0 && !choseAny && (rule.TopicIds.Count > 0 || existing.TopicIds.Count > 0))
                    throw new IOException("The rule's topics changed elsewhere. Choose the topics again.");
                latest["topicIds"] = JsonSerializer.SerializeToNode(topics, Json.ConfigOptions);
            }
        }
        return JsonSerializer.SerializeToElement(latest, Json.ConfigOptions);
    }

    private static void MergeObject(JsonObject original, JsonObject draft, JsonObject latest, bool providerChanged = false, bool popup = false)
    {
        foreach (var name in original.Select(p => p.Key).Union(draft.Select(p => p.Key)))
        {
            if (providerChanged && name is "providerId" or "params") continue;
            var before = original[name];
            var after = draft[name];
            if (JsonNode.DeepEquals(before, after)) continue;
            if (popup && name == "card")
                latest[name] = MergeProvider(before as JsonObject, after as JsonObject, latest[name] as JsonObject);
            else if (before is JsonObject oldObject && after is JsonObject newObject)
            {
                var currentObject = latest[name] as JsonObject ?? new JsonObject();
                MergeObject(oldObject, newObject, currentObject, popup: name == "popup");
                if (currentObject.Parent is null) latest[name] = currentObject;
            }
            else if (before is JsonArray oldList && after is JsonArray newList && latest[name] is JsonArray currentList
                && name is "conditions" or "actions")
                latest[name] = MergeSteps(oldList, newList, currentList);
            else if (draft.ContainsKey(name)) latest[name] = after?.DeepClone();
            else latest.Remove(name);
        }
    }

    private static JsonObject? MergeProvider(JsonObject? original, JsonObject? draft, JsonObject? latest)
    {
        var draftChanged = !JsonNode.DeepEquals(original?["providerId"], draft?["providerId"]);
        var currentChanged = !JsonNode.DeepEquals(original?["providerId"], latest?["providerId"]);
        if (draftChanged && currentChanged)
            throw new IOException("The provider changed elsewhere. Choose the provider again.");
        if (original is null || draft is null || latest is null)
            return (JsonObject?)(draftChanged ? draft : latest)?.DeepClone();

        var merged = (JsonObject)latest.DeepClone();
        MergeObject(original, draft, merged, providerChanged: draftChanged || currentChanged);
        if (draftChanged)
        {
            merged["providerId"] = draft["providerId"]?.DeepClone();
            merged["params"] = draft["params"]?.DeepClone();
        }
        return merged;
    }

    private static JsonArray MergeSteps(JsonArray original, JsonArray draft, JsonArray latest)
    {
        static string Id(JsonNode? step) => step!["id"]!.GetValue<string>();
        if (new[] { original, draft, latest }.Any(rows => rows.Select(Id).Distinct().Count() != rows.Count))
            throw new IOException("Rule steps must have unique ids before editing the rule.");
        var before = original.ToDictionary(Id);
        var after = draft.ToDictionary(Id);
        var entries = latest.Where(step => !before.ContainsKey(Id(step)) || after.ContainsKey(Id(step)))
            .ToDictionary(Id, step => (JsonObject)step!.DeepClone());
        foreach (var step in draft.Cast<JsonObject>())
        {
            var id = Id(step);
            if (before.GetValueOrDefault(id) is not JsonObject oldStep) entries[id] = (JsonObject)step.DeepClone();
            else if (entries.TryGetValue(id, out var current)) entries[id] = MergeProvider(oldStep, step, current)!;
        }
        var order = original.Select(Id).SequenceEqual(draft.Select(Id))
            ? latest.Select(Id)
            : draft.Select(Id).Concat(latest.Select(Id)).Distinct();
        return new JsonArray([.. order.Where(entries.ContainsKey).Select(id => entries[id])]);
    }
}
