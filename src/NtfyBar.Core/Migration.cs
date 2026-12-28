namespace NtfyBar.Core;

/// <summary>Folds legacy priority-band rules into topic plans when the same effects can be represented.</summary>
public static class Migration
{
    public sealed record Outcome(AppConfig Config, RulesFile Rules, IReadOnlyList<string> Notes);
    private sealed record Plan(Dictionary<int, AlertBand> Bands, (PopupLevel Level, PopupPosition Position)? Style);
    private static readonly HashSet<string> PopupKeys = ["timeoutSec", "level", "position", "buttonLabel", "buttonURL"];

    public static Outcome ToV2(AppConfig config, RulesFile rules)
    {
        var output = config.Clone();
        var remaining = rules.Clone();
        var plans = new Dictionary<Guid, Plan>();
        var absorbed = new HashSet<Guid>();
        var notes = new List<string>();

        foreach (var rule in remaining.Rules)
        {
            if (!rule.Enabled || !rule.SkipTopicDefaults || rule.TopicIds.Count == 0 ||
                rule.Conditions is not [{ ProviderId: "builtin.priority" } condition] || rule.Extra?.Count > 0
                || condition.Extra?.Count > 0 || condition.Params.Keys.Any(key => key is not ("op" or "value"))) continue;
            var priorities = Priorities(condition);
            if (priorities.Length == 0 || !TryActions(rule.Actions, out var popup, out var sound, out var notify)) continue;
            var proposed = new Dictionary<Guid, Plan>();
            foreach (var id in rule.TopicIds.Distinct())
            {
                if (output.Topic(id) is not { } topic || !TryPlan(topic, priorities, plans.GetValueOrDefault(id), popup, sound, notify, out var plan))
                    break;
                proposed[id] = plan;
            }
            if (proposed.Count != rule.TopicIds.Distinct().Count()) continue;
            foreach (var (id, plan) in proposed) plans[id] = plan;
            absorbed.Add(rule.Id);
        }

        var applied = new HashSet<Guid>();
        foreach (var topic in output.Topics)
        {
            if (!plans.TryGetValue(topic.Id, out var plan)) continue;
            var extraEffects = topic.CopyToClipboard || topic.DownloadAttachments || !string.IsNullOrWhiteSpace(topic.Command?.Command);
            var interferes = remaining.Rules.Any(rule => rule.Enabled && !absorbed.Contains(rule.Id)
                && (rule.TopicIds.Count == 0 || rule.TopicIds.Contains(topic.Id))
                && (rule.SkipTopicDefaults || rule.Actions.Any(a => a.ProviderId is "builtin.ignore" or "builtin.popup"
                    || !a.ProviderId.StartsWith("builtin.", StringComparison.Ordinal))));
            if (interferes || extraEffects && plan.Bands.Count != 5) continue;

            applied.Add(topic.Id);
            foreach (var (p, band) in plan.Bands) topic.Alerts[AlertBand.Key(p)] = band;
            if (plan.Style is { } style)
            {
                topic.Popup.Level = style.Level;
                topic.Popup.Position = style.Position;
            }
            if (plan.Bands.Count == 5) RemoveUnreachable(topic, notes);
        }

        foreach (var rule in remaining.Rules.ToArray())
        {
            if (!absorbed.Contains(rule.Id)) continue;
            var into = rule.TopicIds.Where(applied.Contains).Select(id => output.Topic(id)!.DisplayLabel).Distinct().ToArray();
            if (into.Length == 0) continue;
            notes.Add($"absorbed rule '{rule.Name}' into {string.Join(", ", into)}");
            rule.TopicIds.RemoveAll(applied.Contains);
            if (rule.TopicIds.Count == 0) remaining.Rules.Remove(rule);
            else notes.Add($"rule '{rule.Name}' kept for {rule.TopicIds.Count} topic(s)");
        }
        return new(output, remaining, notes);
    }

    private static int[] Priorities(RuleStep step)
    {
        var value = step.Params.Int("value") ?? 3;
        return [.. TopicConfig.Priorities.Where(p => step.Params.String("op") switch
        {
            "==" => p == value,
            "<=" => p <= value,
            _ => p >= value,
        })];
    }

    private static bool TryActions(IEnumerable<RuleStep> actions, out RuleStep? popup, out string? sound, out bool notify)
    {
        popup = null;
        sound = null;
        notify = false;
        foreach (var action in actions)
        {
            if (action.Extra?.Count > 0) return false;
            switch (action.ProviderId)
            {
                case "builtin.ignore" when action.Params.Count == 0:
                    break;
                case "builtin.popup" when popup is null && string.IsNullOrEmpty(action.Params.String("buttonLabel"))
                    && action.Params.Keys.All(PopupKeys.Contains):
                    popup = action;
                    break;
                case "builtin.notify" when !notify && action.Params.Count == 0:
                    notify = true;
                    break;
                case "builtin.playSound" when sound is null && action.Params.Count == 1 && action.Params.String("name") is { } name && !string.IsNullOrWhiteSpace(name):
                    sound = name;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryPlan(TopicConfig topic, int[] priorities, Plan? existing, RuleStep? popup, string? sound, bool notify, out Plan plan)
    {
        plan = null!;
        if (existing is not null && priorities.Any(existing.Bands.ContainsKey)) return false;
        var style = existing?.Style;
        if (popup is not null)
        {
            if (topic.Popup.Card is not null) return false;
            var original = (topic.Popup.Level, topic.Popup.Position);
            var proposed = (Json.ParseEnum<PopupLevel>(popup.Params.String("level")) ?? original.Level,
                Json.ParseEnum<PopupPosition>(popup.Params.String("position")) ?? original.Position);
            if (topic.PopsUpSomewhere && proposed != original || style is { } earlier && proposed != earlier) return false;
            style = proposed;
        }
        var show = (popup is not null, notify) switch
        {
            (true, true) => AlertShow.Both, (true, false) => AlertShow.Popup,
            (false, true) => AlertShow.Notification, _ => AlertShow.Nothing,
        };
        var bands = existing is null ? [] : new Dictionary<int, AlertBand>(existing.Bands);
        foreach (var priority in priorities)
        {
            var band = topic.Band(priority);
            var timeout = band.TimeoutSec;
            if (popup?.Params.Int("timeoutSec") is { } explicitTimeout)
            {
                timeout = Math.Max(0, explicitTimeout);
                if (priority == 5 && timeout > 0 && band.TimeoutSec == 0)
                {
                    if (topic.Band(4).TimeoutSec == 0) return false;
                    timeout = 0;
                }
            }
            bands.Add(priority, band with { Show = show, TimeoutSec = timeout, Sound = sound });
        }
        plan = new(bands, style);
        return true;
    }

    private static void RemoveUnreachable(TopicConfig topic, List<string> notes)
    {
        var label = topic.DisplayLabel;
        if (topic.CopyToClipboard) notes.Add($"{label}: copyToClipboard was never reached; set to false");
        if (topic.DownloadAttachments) notes.Add($"{label}: downloadAttachments was never reached; set to false");
        if (topic.CopyAttachment) notes.Add($"{label}: copyAttachment was never reached; set to false");
        if (topic.Command is not null) notes.Add($"{label}: command was never reached; removed");
        topic.CopyToClipboard = topic.DownloadAttachments = topic.CopyAttachment = false;
        topic.Command = null;
    }
}
