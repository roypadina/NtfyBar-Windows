using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NtfyBar.Core;

public sealed class RuleStep : ExtensibleConfig
{
    public RuleStep(string providerId = "", Dictionary<string, JsonElement>? parameters = null)
        : this(Guid.NewGuid(), providerId, parameters) { }

    internal RuleStep(Guid id, string providerId, Dictionary<string, JsonElement>? parameters = null) =>
        (Id, ProviderId, Params) = (id, providerId, parameters ?? []);

    public Guid Id { get; set; }
    public string ProviderId { get; set; }
    public Dictionary<string, JsonElement> Params { get; set; }

    internal static RuleStep FromJson(JsonElement o) => new(o.Get("providerId", ""), ReadParams(o.Field("params")))
    {
        Id = o.Get("id", Guid.NewGuid()), Extra = o.Unknown("id", "providerId", "params"),
    };

    private static Dictionary<string, JsonElement> ReadParams(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined => [],
        JsonValueKind.Object => element.Deserialize<Dictionary<string, JsonElement>>(Json.Options)!,
        _ => throw new JsonException("Rule step params must be an object"),
    };
}

public enum MatchMode { All, Any }

public sealed class Rule : ExtensibleConfig
{
    public Rule(string name = "Untitled rule") : this(Guid.NewGuid(), name) { }
    internal Rule(Guid id, string name) => (Id, Name) = (id, name);

    public Guid Id { get; set; }
    public string Name { get; set; }
    private bool _enabled = true;
    private JsonElement? _invalidScope;

    public bool Enabled { get => _enabled && _invalidScope is null; set => _enabled = value; }
    [JsonIgnore] public bool InvalidScope => _invalidScope is not null;
    [JsonIgnore] public List<Guid> TopicIds { get; set; } = [];
    [JsonPropertyName("topicIds")] public object StoredTopicIds => _invalidScope is { } raw ? raw : TopicIds;

    public void ReplaceInvalidScope()
    {
        if (!InvalidScope) return;
        _invalidScope = null;
        _enabled = false;
    }
    public MatchMode MatchMode { get; set; }
    public List<RuleStep> Conditions { get; set; } = [];
    public List<RuleStep> Actions { get; set; } = [];
    public bool SkipTopicDefaults { get; set; }

    internal Rule CopyForCli() => (Rule)MemberwiseClone();

    public static Rule FromJson(JsonElement o)
    {
        var topicIds = o.Get<List<Guid>?>("topicIds", null);
        var rawScope = o.Field("topicIds");
        return new Rule(o.Get("name", "Untitled rule"))
        {
            Id = o.Get("id", Guid.NewGuid()), Enabled = o.Get("enabled", true), TopicIds = topicIds ?? [],
            _invalidScope = topicIds is null && rawScope.ValueKind != JsonValueKind.Undefined ? rawScope.Clone() : null,
            MatchMode = o.GetEnum("matchMode", MatchMode.All), Conditions = o.ReadObjectList("conditions", RuleStep.FromJson, []),
            Actions = o.ReadObjectList("actions", RuleStep.FromJson, []), SkipTopicDefaults = o.Get("skipTopicDefaults", false),
            Extra = o.Unknown("id", "name", "enabled", "topicIds", "matchMode", "conditions", "actions", "skipTopicDefaults"),
        };
    }
}

public sealed class RulesFile : ExtensibleConfig
{
    public int SchemaVersion { get; set; } = 1;
    public List<Rule> Rules { get; set; } = [];

    public RulesFile Clone() => FromJson(JsonSerializer.SerializeToElement(this, Json.ConfigOptions));

    public static RulesFile FromJson(JsonElement o) => new()
    {
        SchemaVersion = o.Get("schemaVersion", 1), Rules = o.ReadObjectList("rules", Rule.FromJson, []),
        Extra = o.Unknown("schemaVersion", "rules"),
    };

    public static bool DetachTopic(Guid id, IEnumerable<Rule> rules)
    {
        var changed = false;
        foreach (var rule in rules)
        {
            if (!rule.TopicIds.Contains(id)) continue;
            changed = true;
            // An empty scope would match every topic if this rule were switched on again.
            if (rule.TopicIds.All(t => t == id)) rule.Enabled = false;
            else rule.TopicIds.RemoveAll(t => t == id);
        }
        return changed;
    }
}

public enum ProviderKind { Condition, Action }
public enum ParamKind { Text, Number, Bool, Topic, Choice }
public sealed record ParamSpec(string Key, string Label, ParamKind Kind = ParamKind.Text, string? Placeholder = null,
    IReadOnlyList<string>? Choices = null, bool? BoolDefault = null)
{
    public bool Bool(IReadOnlyDictionary<string, JsonElement> parameters) => parameters.Bool(Key) ?? BoolDefault ?? false;
}

public sealed record ProviderDescriptor(string Id, ProviderKind Kind, string Name, string Description,
    IReadOnlyList<ParamSpec>? Params = null, string? PackageId = null, string? UnavailableReason = null, bool IsPluginCard = false)
{
    public bool Available => UnavailableReason is null;
}

public sealed record ProviderContext(RecentItem Message, TopicConfig Topic, AppConfig Config, bool Preview = false)
{
    public string Label => Topic.DisplayLabel;
    internal bool DeclaredParametersOnly { get; init; }
}

public sealed record ActionOutput(IReadOnlyList<Effect> Effects, bool SuppressDefaults = false)
{
    public ActionOutput() : this([]) { }
}

public sealed class ProviderException(string message) : Exception(message);

public sealed class ProviderRegistry
{
    private readonly ConcurrentDictionary<string, ProviderDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, bool>> _conditions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, ActionOutput>> _actions = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, CancellationToken, ValueTask<bool>>> _pluginConditions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, CancellationToken, ValueTask<ActionOutput>>> _pluginActions = new(StringComparer.Ordinal);

    public ProviderRegistry(bool builtins = true)
    {
        if (builtins) BuiltinProviders.Register(this);
    }

    public IReadOnlyDictionary<string, ProviderDescriptor> Descriptors => _descriptors;

    public void RegisterCondition(ProviderDescriptor descriptor, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, bool> condition)
    {
        _descriptors[descriptor.Id] = descriptor with { Kind = ProviderKind.Condition };
        _actions.TryRemove(descriptor.Id, out _);
        _conditions[descriptor.Id] = condition;
    }

    public void RegisterAction(ProviderDescriptor descriptor, Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, ActionOutput> action)
    {
        _descriptors[descriptor.Id] = descriptor with { Kind = ProviderKind.Action };
        _conditions.TryRemove(descriptor.Id, out _);
        _actions[descriptor.Id] = action;
    }

    internal void RegisterPluginCondition(ProviderDescriptor descriptor,
        Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, CancellationToken, ValueTask<bool>> condition)
    {
        _descriptors[descriptor.Id] = descriptor;
        _pluginConditions[descriptor.Id] = condition;
    }

    internal void RegisterPluginAction(ProviderDescriptor descriptor,
        Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, CancellationToken, ValueTask<ActionOutput>> action)
    {
        _descriptors[descriptor.Id] = descriptor;
        _pluginActions[descriptor.Id] = action;
    }

    internal ValueTask<bool> EvaluateAsync(string id, ProviderContext context, IReadOnlyDictionary<string, JsonElement> parameters,
        CancellationToken token) => _pluginConditions.TryGetValue(id, out var condition)
            ? IsAvailable(id) ? condition(context, context.DeclaredParametersOnly ? ScriptParams(id, parameters) : parameters, token) : throw new ProviderException("Plugin unavailable")
            : ValueTask.FromResult(Evaluate(id, context, parameters));

    internal ValueTask<ActionOutput> RunAsync(string id, ProviderContext context, IReadOnlyDictionary<string, JsonElement> parameters,
        CancellationToken token) => _pluginActions.TryGetValue(id, out var action)
            ? IsAvailable(id) ? action(context, context.DeclaredParametersOnly ? ScriptParams(id, parameters) : parameters, token) : throw new ProviderException("Plugin unavailable")
            : ValueTask.FromResult(Run(id, context, parameters));

    private IReadOnlyDictionary<string, JsonElement> ScriptParams(string id, IReadOnlyDictionary<string, JsonElement> parameters)
    {
        var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var spec in _descriptors.GetValueOrDefault(id)?.Params ?? [])
        {
            if (!parameters.TryGetValue(spec.Key, out var value)) continue;
            var valid = spec.Kind switch
            {
                ParamKind.Number => value.ValueKind == JsonValueKind.Number,
                ParamKind.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                ParamKind.Topic => value.ValueKind == JsonValueKind.String && value.TryGetGuid(out _),
                ParamKind.Choice => value.ValueKind == JsonValueKind.String && spec.Choices?.Contains(value.GetString()!) == true,
                _ => value.ValueKind == JsonValueKind.String,
            };
            if (valid) filtered[spec.Key] = value;
        }
        return filtered;
    }

    private bool IsAvailable(string id) => _descriptors.TryGetValue(id, out var descriptor) && descriptor.Available;

    public void RemovePluginProviders()
    {
        foreach (var provider in _descriptors.Values.Where(d => d.PackageId is not null).ToArray())
        {
            _descriptors.TryRemove(provider.Id, out _);
            _conditions.TryRemove(provider.Id, out _);
            _actions.TryRemove(provider.Id, out _);
            _pluginConditions.TryRemove(provider.Id, out _);
            _pluginActions.TryRemove(provider.Id, out _);
        }
    }

    internal void SetPluginProblem(string pluginId, string problem, string? providerId = null)
    {
        foreach (var descriptor in _descriptors.Values.Where(d => d.PackageId == pluginId && (providerId is null || d.Id == providerId)))
            _descriptors.TryUpdate(descriptor.Id, descriptor with { UnavailableReason = problem }, descriptor);
    }

    public bool Evaluate(string id, ProviderContext context, IReadOnlyDictionary<string, JsonElement> parameters) =>
        _conditions.TryGetValue(id, out var condition) ? condition(context, parameters) : throw new ProviderException("Unknown condition provider");

    public ActionOutput Run(string id, ProviderContext context, IReadOnlyDictionary<string, JsonElement> parameters) =>
        _actions.TryGetValue(id, out var action) ? action(context, parameters) : throw new ProviderException("Unknown action provider");

    public IReadOnlyList<ProviderDescriptor> Catalog(ProviderKind kind) => [.. _descriptors.Values.Where(d => d.Kind == kind)
        .OrderBy(d => d.PackageId, StringComparer.Ordinal).ThenBy(d => d.Name, StringComparer.CurrentCulture)];
}

public sealed record RuleOutcome(IReadOnlyList<Effect> Effects, bool SkipTopicDefaults);

public sealed class RuleEngine(IEnumerable<Rule>? rules = null, ProviderRegistry? registry = null, ILog? log = null)
{
    public IReadOnlyList<Rule> Rules { get; set; } = rules?.ToArray() ?? [];
    public ProviderRegistry Registry { get; } = registry ?? new();

    public string? UnavailableReason(Rule rule) => rule.Actions
        .Select(step => Registry.Descriptors.GetValueOrDefault(step.ProviderId)?.UnavailableReason)
        .FirstOrDefault(reason => reason is not null);

    public RuleOutcome Evaluate(RecentItem message, TopicConfig topic, AppConfig config) =>
        Evaluate(message, topic, config, null);

    internal RuleOutcome Evaluate(RecentItem message, TopicConfig topic, AppConfig config, IReadOnlySet<Guid>? suppressedPublishSteps) =>
        EvaluateCore(message, topic, config, plugins: false, CancellationToken.None, Rules, null, null, suppressedPublishSteps)
            .GetAwaiter().GetResult();

    internal ValueTask<RuleOutcome> EvaluateAsync(RecentItem message, TopicConfig topic, AppConfig config, CancellationToken token,
        IReadOnlyList<Rule> rules, Func<int>? bridgeSendCount, Action<List<Effect>>? drainBridgeEffects) =>
        EvaluateCore(message, topic, config, plugins: true, token, rules, bridgeSendCount, drainBridgeEffects);

    private async ValueTask<RuleOutcome> EvaluateCore(RecentItem message, TopicConfig topic, AppConfig config, bool plugins,
        CancellationToken token, IReadOnlyList<Rule> rules, Func<int>? bridgeSendCount, Action<List<Effect>>? drainBridgeEffects,
        IReadOnlySet<Guid>? suppressedPublishSteps = null)
    {
        var context = new ProviderContext(message, topic, config) { DeclaredParametersOnly = true };
        var skip = false;
        var effects = new List<Effect>();

        foreach (var rule in rules)
        {
            token.ThrowIfCancellationRequested();
            if (!rule.Enabled || rule.TopicIds.Count > 0 && !rule.TopicIds.Contains(topic.Id) || rule.Conditions.Count == 0
                || rule.Actions.Any(step => step.ProviderId == "builtin.runShortcut")) continue;
            var all = rule.MatchMode == MatchMode.All;
            var matched = all;
            foreach (var step in rule.Conditions)
            {
                bool condition;
                try
                {
                    condition = plugins ? await Registry.EvaluateAsync(step.ProviderId, context, step.Params, token).ConfigureAwait(false)
                        : Registry.Evaluate(step.ProviderId, context, step.Params);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log?.Warn($"Rule condition skipped ({ex.GetType().Name})");
                    condition = false;
                }
                finally { drainBridgeEffects?.Invoke(effects); }
                if (condition == all) continue;
                matched = !all;
                break;
            }
            if (!matched) continue;
            // "Instead" without actions silences the topic. With actions, at least one has to work.
            skip |= rule.SkipTopicDefaults && rule.Actions.Count == 0;
            foreach (var step in rule.Actions)
            {
                token.ThrowIfCancellationRequested();
                if (step.ProviderId == "builtin.publish" && suppressedPublishSteps?.Contains(step.Id) == true) continue;
                var before = effects.Count;
                var sends = bridgeSendCount?.Invoke() ?? 0;
                ActionOutput? result = null;
                try
                {
                    result = plugins ? await Registry.RunAsync(step.ProviderId, context, step.Params, token).ConfigureAwait(false)
                        : Registry.Run(step.ProviderId, context, step.Params);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                { log?.Warn($"Rule action skipped ({ex.GetType().Name})"); }
                finally { drainBridgeEffects?.Invoke(effects); }

                if (result is null) continue;
                foreach (var effect in result.Effects)
                    effects.Add(effect is Effect.RunCommand command ? command with { RuleKey = PlanKey(rule) } : effect);
                var worked = effects.Count > before || (bridgeSendCount?.Invoke() ?? 0) > sends;
                skip |= result.SuppressDefaults || rule.SkipTopicDefaults && worked;
            }
        }
        return new(effects, skip);
    }

    internal static string PlanKey(Rule rule)
    {
        var plan = JsonSerializer.SerializeToNode(rule, Json.Compact)!.AsObject();
        plan.Remove("name");
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, Json.Compact)));
    }
}

public static class RuleParams
{
    public static void ArchiveUnknown(ExtensibleConfig owner, string providerId, IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyList<ParamSpec>? declared)
    {
        var unknown = values.Where(pair => declared?.Any(spec => spec.Key == pair.Key) != true).ToArray();
        if (unknown.Length == 0) return;
        const string key = "paramsByProvider";
        owner.Extra ??= [];
        var archive = owner.Extra.GetValueOrDefault(key).ValueKind == JsonValueKind.Object
            ? owner.Extra[key].EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value) : [];
        var old = archive.GetValueOrDefault(providerId);
        var kept = old.ValueKind == JsonValueKind.Object
            ? old.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value) : [];
        foreach (var (name, value) in unknown) kept[name] = value;
        archive[providerId] = JsonSerializer.SerializeToElement(kept);
        owner.Extra[key] = JsonSerializer.SerializeToElement(archive);
    }

    public static string? String(this IReadOnlyDictionary<string, JsonElement> p, string key)
    {
        var value = p.GetValueOrDefault(key);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetDouble(out var number) => number.ToString("G", CultureInfo.InvariantCulture),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    public static int? Int(this IReadOnlyDictionary<string, JsonElement> p, string key)
    {
        var value = p.GetValueOrDefault(key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && n is >= int.MinValue and <= int.MaxValue)
            return (int)n;
        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
            ? i : null;
    }

    public static bool? Bool(this IReadOnlyDictionary<string, JsonElement> p, string key)
    {
        var value = p.GetValueOrDefault(key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n)) return n != 0;
        return p.String(key)?.ToLowerInvariant() switch
        {
            "true" or "yes" or "1" => true,
            "false" or "no" or "0" => false,
            _ => null,
        };
    }

    internal static string Required(this IReadOnlyDictionary<string, JsonElement> p, string key) =>
        p.String(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ProviderException($"{key} is required");
}

public static class SafeOpen
{
    public static Uri? Url(string? text) => Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var url) && IsAllowed(url) ? url : null;
    public static bool IsAllowed(Uri url) => url.IsAbsoluteUri && (url.Scheme is "http" or "https") && url.Host.Length > 0;
}

public static class SafeRegex
{
    public const int MaxText = 8 * 1024;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    public static bool Matches(string pattern, string text)
    {
        if (pattern.Length is 0 or > MaxText) throw new ProviderException("Invalid regex");
        var input = text.AsSpan(0, Math.Min(MaxText, text.Length));
        try
        {
            try { return new Regex(pattern, RegexOptions.NonBacktracking, MatchTimeout).IsMatch(input); }
            catch (NotSupportedException) { return new Regex(pattern, RegexOptions.None, MatchTimeout).IsMatch(input); }
        }
        catch (ArgumentException) { throw new ProviderException("Invalid regex"); }
        catch (RegexMatchTimeoutException) { throw new ProviderException("Regex took too long on this message"); }
    }
}

public static partial class Template
{
    public static IReadOnlyList<string> Placeholders { get; } = Array.AsReadOnly(new[] { "title", "message", "priority", "tags", "click", "topicLabel", "id", "time" });

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Tokens();

    public static string Render(string template, RecentItem message, string topicLabel, bool urlEncode = false, IReadOnlyDictionary<string, string>? extra = null) =>
        Tokens().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            var value = key switch
            {
                "title" => message.Title ?? "",
                "message" => message.Body,
                "priority" => message.Priority.ToString(CultureInfo.InvariantCulture),
                "tags" => string.Join(',', message.Tags),
                "click" => message.Ntfy.Click ?? "",
                "topicLabel" => topicLabel,
                "id" => message.Id,
                "time" => message.Ntfy.Time.ToString(CultureInfo.InvariantCulture),
                _ => extra?.GetValueOrDefault(key),
            };
            return value is null ? match.Value : urlEncode ? PercentEncode(value) : value;
        });

    public static string PercentEncode(string text) => Uri.EscapeDataString(text);
}
