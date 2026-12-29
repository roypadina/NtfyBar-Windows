namespace NtfyBar.Core;

/// <summary>Folds legacy priority-band rules into topic plans when the same effects can be represented.</summary>
public static class Migration
{
    public sealed record Outcome(AppConfig Config, RulesFile Rules, IReadOnlyList<string> Notes);
    private sealed record Plan(Dictionary<int, AlertBand> Bands, (PopupLevel Level, PopupPosition Position)? Style, PluginCard? Card);

    /// <summary>
    /// Moves the app-wide Send Clipboard shortcut of the test versions to the topic it sent to. Null when there is none.
    /// One that did not work, because it was no shortcut or a topic had the same, is only dropped.
    /// </summary>
    public static AppConfig? MoveSendShortcut(AppConfig config)
    {
        if (config.Publish.Hotkey is not { } text) return null;
        var output = config.Clone();
        output.Publish.Hotkey = null;
        if (output.Topics.Count == 0 || !Hotkey.TryParse(text, out var hotkey) || new HotkeyPlan(output).Bindings.Any(b => b.Hotkey == hotkey)) return output;
        if (output.SendTopic is { } topic && topic.Hotkey(HotkeyAction.SendClipboard) is null) topic.SendClipboardHotkey = hotkey.Text;
        else output.Publish.UnplacedHotkey = hotkey.Text;
        return output;
    }

    private static readonly HashSet<string> PopupKeys = ["timeoutSec", "level", "position", "buttonLabel", "buttonURL"];

    public static Outcome ToV2(AppConfig config, RulesFile rules, IReadOnlySet<string>? cardProviders = null)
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
            if (priorities.Length == 0 || !TryActions(rule.Actions, cardProviders, out var popup, out var card, out var sound, out var notify)) continue;
            var proposed = new Dictionary<Guid, Plan>();
            foreach (var id in rule.TopicIds.Distinct())
            {
                if (output.Topic(id) is not { } topic || !TryPlan(topic, priorities, plans.GetValueOrDefault(id), popup, card, sound, notify, out var plan))
                    break;
                proposed[id] = plan;
            }
            if (proposed.Count != rule.TopicIds.Distinct().Count()) continue;
            foreach (var (id, plan) in proposed) plans[id] = plan;
            absorbed.Add(rule.Id);
        }

        var applied = new HashSet<Guid>();
        var reverted = output.Topics.Where(topic =>
        {
            if (!plans.TryGetValue(topic.Id, out var plan)) return false;
            var extraEffects = topic.CopyToClipboard || topic.DownloadAttachments || !string.IsNullOrWhiteSpace(topic.Command?.Command);
            var interferes = remaining.Rules.Any(rule => rule.Enabled && !absorbed.Contains(rule.Id)
                && (rule.TopicIds.Count == 0 || rule.TopicIds.Contains(topic.Id))
                && (rule.SkipTopicDefaults || rule.Actions.Any(a => a.ProviderId is "builtin.ignore" or "builtin.popup"
                    || !a.ProviderId.StartsWith("builtin.", StringComparison.Ordinal))));
            return interferes || extraEffects && plan.Bands.Count != 5;
        }).Select(topic => topic.Id).ToHashSet();

        // A card affects every popup on the topic. Keep a multi-topic card rule intact if any of
        // its topics would have to keep the old plan, including another card rule on those topics.
        var cardRules = remaining.Rules.Where(rule => absorbed.Contains(rule.Id)
            && rule.Actions.Any(action => cardProviders?.Contains(action.ProviderId) == true)).ToArray();
        int count;
        do
        {
            count = reverted.Count;
            foreach (var rule in cardRules)
                if (rule.TopicIds.Any(reverted.Contains)) reverted.UnionWith(rule.TopicIds);
        } while (reverted.Count > count);

        foreach (var topic in output.Topics)
        {
            if (!plans.TryGetValue(topic.Id, out var plan) || reverted.Contains(topic.Id)) continue;
            applied.Add(topic.Id);
            foreach (var (p, band) in plan.Bands) topic.Alerts[AlertBand.Key(p)] = band;
            if (plan.Style is { } style)
            {
                topic.Popup.Level = style.Level;
                topic.Popup.Position = style.Position;
            }
            if (plan.Card is { } card) topic.Popup.Card = card;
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

    private static bool TryActions(IEnumerable<RuleStep> actions, IReadOnlySet<string>? cardProviders,
        out RuleStep? popup, out PluginCard? card, out string? sound, out bool notify)
    {
        popup = null;
        card = null;
        sound = null;
        notify = false;
        foreach (var action in actions)
        {
            if (action.Extra?.Count > 0) return false;
            switch (action.ProviderId)
            {
                case "builtin.ignore" when action.Params.Count == 0:
                    break;
                case "builtin.popup" when popup is null && card is null && string.IsNullOrEmpty(action.Params.String("buttonLabel"))
                    && action.Params.Keys.All(PopupKeys.Contains):
                    popup = action;
                    break;
                case "builtin.notify" when !notify && action.Params.Count == 0:
                    notify = true;
                    break;
                case "builtin.playSound" when sound is null && action.Params.Count == 1 && action.Params.String("name") is { } name && !string.IsNullOrWhiteSpace(name):
                    sound = name;
                    break;
                case var id when cardProviders?.Contains(id) == true && card is null && popup is null:
                    card = new PluginCard { ProviderId = id, Params = new(action.Params) };
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryPlan(TopicConfig topic, int[] priorities, Plan? existing, RuleStep? popup, PluginCard? card, string? sound, bool notify, out Plan plan)
    {
        plan = null!;
        if (existing is not null && priorities.Any(existing.Bands.ContainsKey)) return false;
        var style = existing?.Style;
        if (popup is not null)
        {
            if (topic.Popup.Card is not null || existing?.Card is not null) return false;
            var original = (topic.Popup.Level, topic.Popup.Position);
            var proposed = (Json.ParseEnum<PopupLevel>(popup.Params.String("level")) ?? original.Level,
                Json.ParseEnum<PopupPosition>(popup.Params.String("position")) ?? original.Position);
            if (topic.PopsUpSomewhere && proposed != original || style is { } earlier && proposed != earlier) return false;
            style = proposed;
        }
        if (card is not null && (topic.Popup.Card is not null || topic.PopsUpSomewhere || style is not null
            || existing?.Card is { } previous && !SameCard(previous, card))) return false;
        var show = (popup is not null || card is not null, notify) switch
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
            else if (card?.Params.Int("timeoutSec") is { } cardTimeout) timeout = Math.Max(0, cardTimeout);
            bands.Add(priority, band with { Show = show, TimeoutSec = timeout, Sound = sound });
        }
        plan = new(bands, style, card ?? existing?.Card);
        return true;
    }

    private static bool SameCard(PluginCard first, PluginCard second) => first.ProviderId == second.ProviderId
        && first.Params.Count == second.Params.Count && first.Params.All(p =>
            second.Params.TryGetValue(p.Key, out var value) && System.Text.Json.JsonElement.DeepEquals(p.Value, value));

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
