using System.Globalization;
using System.Text.Json;

namespace NtfyBar.Core;

/// <summary>Validation and effect previews for the rule editor.</summary>
public static class SettingsRules
{
    private static readonly ProviderRegistry Builtins = new();

    public sealed record ConditionResult(string Name, bool Matched, string? Problem);
    public sealed record ActionResult(string Name, IReadOnlyList<Effect> Effects, string? Problem);
    public sealed record Preview(IReadOnlyList<ConditionResult> Conditions, IReadOnlyList<ActionResult> Actions,
        bool Matched, bool SkipTopicPlan, string? Reason);

    public static bool IsTemplate(ProviderDescriptor provider, ParamSpec spec) =>
        spec.Label.Contains("template", StringComparison.OrdinalIgnoreCase)
        || provider.Id == "builtin.runCommand" && spec.Key is "outputTitle" or "outputBody" or "emptyTitle" or "emptyBody";

    public static JsonElement Number(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? JsonSerializer.SerializeToElement(value) : JsonSerializer.SerializeToElement(text);

    public static string? ParameterProblem(ProviderDescriptor provider, ParamSpec spec, RuleStep step, AppConfig config)
    {
        var value = step.Params.String(spec.Key);
        if (spec.Kind == ParamKind.Topic)
            return Guid.TryParse(value, out var id) && config.Topic(id) is not null ? null : "Choose one of your topics.";
        if (string.IsNullOrWhiteSpace(value)) return IsRequired(provider, spec, step) ? "Enter a value." : null;

        if (spec.Kind == ParamKind.Number && (Number(value).ValueKind != JsonValueKind.Number
            || provider.Id.StartsWith("builtin.", StringComparison.Ordinal) && step.Params.Int(spec.Key) is null))
            return "Enter a number.";
        if (spec.Kind == ParamKind.Choice && spec.Choices?.Contains(value) == false)
            return "Choose one of the listed values.";
        if (spec.Key == "pattern" && provider.Id is "builtin.titleRegex" or "builtin.messageRegex")
        {
            try { SafeRegex.Matches(value, ""); }
            catch (ProviderException ex) { return ex.Message; }
        }

        if ((provider.Id, spec.Key) is ("builtin.openURL", "template") or ("builtin.popup", "buttonURL"))
        {
            var sample = value;
            foreach (var placeholder in Template.Placeholders) sample = sample.Replace("{" + placeholder + "}", "example", StringComparison.Ordinal);
            if (SafeOpen.Url(sample) is null) return "Enter an HTTP or HTTPS address.";
        }
        return null;
    }

    private static bool IsRequired(ProviderDescriptor provider, ParamSpec spec, RuleStep step) =>
        (provider.Id, spec.Key) is
            ("builtin.titleContains" or "builtin.messageContains", "needle") or
            ("builtin.titleRegex" or "builtin.messageRegex", "pattern") or ("builtin.hasTag", "tag") or
            ("builtin.openURL", "template") or ("builtin.runCommand", "command") or ("builtin.publish", "message") or
            ("builtin.playSound", "name") ||
        provider.Id == "builtin.copy" && spec.Key == "template" && step.Params.String("what") == "template";

    public static RecentItem Example(TopicConfig topic, string? title, string text, int priority)
    {
        var now = DateTimeOffset.Now;
        var message = new NtfyMessage
        {
            Id = "ntfybar-local-test", Event = "message", Time = now.ToUnixTimeSeconds(), Topic = topic.Topic,
            Title = title, Message = text, Priority = Math.Clamp(priority, 1, 5),
        };
        return new RecentItem(new IncomingMessage(topic.ServerId, topic, message, ClipKind.Text, Handling.Live, false, now));
    }

    /// <summary>Only built-ins are previewed. They return effect data, and the editor never dispatches it.</summary>
    public static Preview Try(Rule rule, RecentItem message, TopicConfig topic, AppConfig config, ProviderRegistry available)
    {
        var context = new ProviderContext(message, topic, config);
        var conditions = rule.Conditions.Select(Condition).ToArray();
        var reason = rule.InvalidScope ? "This rule has an invalid topic scope."
            : !rule.Enabled ? "This rule is off."
            : rule.TopicIds.Count > 0 && !rule.TopicIds.Contains(topic.Id) ? "This rule does not apply to this topic."
            : conditions.Length == 0 ? "No conditions — this rule never runs. To change what a topic always does, edit its plan in Topics."
            : rule.Actions.Any(step => step.ProviderId == "builtin.runShortcut")
                ? Builtins.Descriptors["builtin.runShortcut"].UnavailableReason : null;
        var matched = reason is null && (rule.MatchMode == MatchMode.All ? conditions.All(c => c.Matched) : conditions.Any(c => c.Matched));
        if (!matched) return new(conditions, [], false, false, reason);

        var skip = rule.SkipTopicDefaults && rule.Actions.Count == 0;
        var actions = rule.Actions.Select(Action).ToArray();
        return new(conditions, actions, true, skip, null);

        ConditionResult Condition(RuleStep step)
        {
            var name = Name(step);
            if (Problem(step, ProviderKind.Condition) is { } problem) return new(name, false, problem);
            try { return new(name, Builtins.Evaluate(step.ProviderId, context, step.Params), null); }
            catch (ProviderException ex) { return new(name, false, ex.Message); }
        }

        ActionResult Action(RuleStep step)
        {
            var name = Name(step);
            if (Problem(step, ProviderKind.Action) is { } problem) return new(name, [], problem);
            try
            {
                var result = Builtins.Run(step.ProviderId, context, step.Params);
                if (result.Effects.OfType<Effect.Publish>().Any(publish =>
                    config.Topic(publish.Request.TopicId) is not { Enabled: true } target
                    || config.Server(target.ServerId)?.BaseUri is null))
                    return new(name, [], "The publish topic or its server is unavailable.");
                skip |= result.SuppressDefaults || rule.SkipTopicDefaults && result.Effects.Count > 0;
                return new(name, result.Effects, null);
            }
            catch (ProviderException ex) { return new(name, [], ex.Message); }
        }

        string Name(RuleStep step) => available.Descriptors.GetValueOrDefault(step.ProviderId)?.Name ?? step.ProviderId;

        string? Problem(RuleStep step, ProviderKind kind)
        {
            if (!available.Descriptors.TryGetValue(step.ProviderId, out var descriptor) || descriptor.Kind != kind)
                return "Provider unavailable.";
            if (descriptor.UnavailableReason is { } problem) return problem;
            return Builtins.Descriptors.ContainsKey(step.ProviderId) && descriptor.PackageId is null ? null : "Preview unavailable.";
        }
    }
}
