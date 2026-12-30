using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public enum CliProtectionKind { Free, Protected, UserOnly }
public sealed record CliProtection(CliProtectionKind Kind, IReadOnlyList<string> Reasons);

public abstract record CliHostChange
{
    private CliHostChange() { }
    public sealed record None : CliHostChange;
    public sealed record System(string Key, JsonElement Value) : CliHostChange;
    public sealed record GeneratedTopic(Guid Id, string Name) : CliHostChange;
    public sealed record Unknown : CliHostChange;
}

public static partial class Cli
{
    public static CliProtection Protection(CliState before, AppConfig configAfter, IReadOnlyList<Rule> rulesAfter, CliHostChange? host = null)
    {
        var user = new List<string>();
        var guarded = new List<string>();
        var config = before.Config;
        var after = configAfter;

        switch (host)
        {
            case null or CliHostChange.None or CliHostChange.GeneratedTopic: break;
            case CliHostChange.System(var key, var value):
                var setting = CliCatalog.System(before).FirstOrDefault(entry => entry.Key == "system." + key);
                if (setting is null || !value.IsBool() || !SameModel(config, after) || !SameModel(before.Rules, rulesAfter))
                    return new(CliProtectionKind.UserOnly, ["Make this change in Settings › General."]);
                var old = setting.Read(config);
                if (!Equal(old, value))
                {
                    if (key == "usageData" && value.ValueKind == JsonValueKind.True)
                        user.Add("Only the user can turn on usage data in Settings › General.");
                    else if (setting.Protection == "off" && value.ValueKind == JsonValueKind.False) guarded.Add(setting.Key);
                }
                break;
            default:
                user.Add("Make this change in Settings.");
                break;
        }

        var remaining = config.CopyForCli();
        foreach (var key in CliCatalog.Settings.Where(k => k.Write is not null))
        {
            if (Direction(key.Protection, key.Read(config), key.Read(after))) guarded.Add(key.Key);
            key.Copy(remaining, after);
        }
        remaining.PausedUntil = after.PausedUntil;
        if (config.Commands.AllowProtected != after.Commands.AllowProtected)
            user.Add("Change commands.allowProtected in Settings › General.");
        remaining.Commands = new CommandLineSettings { AllowProtected = after.Commands.AllowProtected, Extra = config.Commands.Extra };

        var plugins = remaining.Plugins;
        if (!plugins.DisabledIds.SequenceEqual(after.Plugins.DisabledIds, StringComparer.Ordinal))
        {
            var changed = plugins.DisabledIds.ToHashSet(StringComparer.Ordinal);
            changed.SymmetricExceptWith(after.Plugins.DisabledIds);
            if (changed.Count == 0 || after.Plugins.DisabledIds.Distinct(StringComparer.Ordinal).Count() != after.Plugins.DisabledIds.Count)
                user.Add("Manage plugins in Settings › Plugins.");
            foreach (var id in changed.Order(Utf8))
            {
                var package = before.Live?.Plugins.FirstOrDefault(p => p.Id == id && p.State != PluginState.Invalid);
                if (package?.Manifest is not { } manifest || !PluginManifest.ValidId(id))
                {
                    user.Add("Manage this plugin in Settings › Plugins.");
                    continue;
                }
                if (!after.Plugins.DisabledIds.Contains(id, StringComparer.Ordinal) && !Consented(package, manifest, config))
                    user.Add("Allow this plugin in Settings › Plugins before turning it on.");
                guarded.Add("plugins");
            }
            plugins.DisabledIds = after.Plugins.DisabledIds;
        }
        if (!SameModel(plugins, after.Plugins)) user.Add("Change plugin consent, permissions and sources in Settings › Plugins.");
        remaining.Plugins = after.Plugins;

        CheckServers(before, after, user, guarded);
        remaining.Servers = after.Servers;
        CheckTopics(before, after, rulesAfter, host, user, guarded);
        remaining.Topics = after.Topics;
        if (!SameModel(remaining, after)) user.Add("Make this change in Settings.");
        CheckRules(before, after, rulesAfter, user, guarded);

        if (user.Count > 0) return new(CliProtectionKind.UserOnly, user.Distinct(StringComparer.Ordinal).ToArray());
        if (guarded.Count > 0) return new(CliProtectionKind.Protected, guarded.Distinct(StringComparer.Ordinal).ToArray());
        return new(CliProtectionKind.Free, []);
    }

    private static void CheckServers(CliState before, AppConfig after, List<string> user, List<string> guarded)
    {
        var config = before.Config;
        if (!ValidIds(config.Servers.Select(s => s.Id), after.Servers.Select(s => s.Id)))
            user.Add("Remove or reorder servers in Settings › Servers.");
        foreach (var server in after.Servers)
        {
            var old = config.Server(server.Id);
            if (old is null)
            {
                if (server.Id == Guid.Empty || server.CommandAddress is null || !ValidAuth(server.Auth) || server.Auth.Extra is { Count: > 0 }
                    || !SameModel(server, new ServerConfig(server.Id) { Url = server.Url, Auth = server.Auth })
                    || config.Topics.Any(t => t.ServerId == server.Id))
                    user.Add("Add this server in Settings › Servers.");
                continue;
            }
            if (old.Url != server.Url) user.Add("Change the server address in Settings › Servers.");
            if (!SameModel(old.Auth, server.Auth))
            {
                if (!ValidAuth(server.Auth)) user.Add("Change this server in Settings › Servers.");
                else if (server.Auth.Type == AuthTypes.None) user.Add("Sign out in Settings › Servers.");
                else if (old.Auth.Type != AuthTypes.None || before.UnreadableSignIns.Contains(server.Id)
                    || after.Topics.Any(t => t.ServerId == server.Id)) guarded.Add("sign-in");
            }
            var checkedServer = old.CopyForCli();
            checkedServer.Url = server.Url;
            if (SameModel(old.Auth.Extra, server.Auth.Extra)) checkedServer.Auth = server.Auth;
            if (!SameModel(checkedServer, server)) user.Add("Change this server in Settings › Servers.");
        }
    }

    private static bool ValidAuth(ServerAuth auth) => auth.Type switch
    {
        AuthTypes.None => auth.User is null && auth.Pass is null && auth.Token is null,
        AuthTypes.Basic => auth.User is not null && auth.Pass is not null && auth.Token is null,
        AuthTypes.Token => auth.User is null && auth.Pass is null && auth.Token is not null,
        _ => false
    };

    private static void CheckTopics(CliState before, AppConfig after, IReadOnlyList<Rule> rules, CliHostChange? host,
        List<string> user, List<string> guarded)
    {
        var config = before.Config;
        if (!ValidIds(config.Topics.Select(t => t.Id), after.Topics.Select(t => t.Id)))
            user.Add("Remove or reorder topics in Settings › Topics.");
        foreach (var topic in after.Topics)
        {
            var old = config.Topic(topic.Id);
            if (old is null)
            {
                if (topic.Id == Guid.Empty || !SameModel(topic, NewTopic(topic.Id, topic.ServerId, topic.Topic, topic.Label))
                    || !TopicConfig.IsValidTopicName(topic.Topic) || after.Server(topic.ServerId)?.CommandAddress is null)
                    user.Add("Add this topic in Settings › Topics.");
                if (host is not CliHostChange.GeneratedTopic generated || generated.Id != topic.Id || generated.Name != topic.Topic)
                    guarded.Add("topic name");
                if (rules.Any(r => Applies(r, topic.Id) && Automates(r))) guarded.Add("topic automation");
                continue;
            }

            var checkedTopic = old.CopyForCli();
            foreach (var key in CliCatalog.Topics)
            {
                key.Copy(checkedTopic, topic);
                var previous = key.Read(old);
                var next = key.Read(topic);
                if (Equal(previous, next)) continue;
                switch (key.Key)
                {
                    case "copyToClipboard" or "copyAttachment" or "downloadAttachments" or "copyLatestHotkey":
                        if (!next.IsNull() && next.ValueKind != JsonValueKind.False &&
                            (!config.CommandsMayRead(old) || !after.CommandsMayRead(topic)))
                            user.Add($"{key.Key} needs permission to read this topic in Settings › Topics.");
                        break;
                    case "sendClipboardHotkey":
                        if (next.IsNull()) guarded.Add(key.Key);
                        else user.Add("Set sendClipboardHotkey in Settings › Topics.");
                        break;
                    case "enabled":
                        if (!topic.Enabled || topic.CopyToClipboard || topic.CopyAttachment || topic.DownloadAttachments || topic.Command is not null || topic.RunLatestCommand is not null || topic.Popup.Card is not null
                            || Enum.GetValues<HotkeyAction>().Any(action => topic.Hotkey(action) is not null) ||
                            rules.Any(r => Applies(r, topic.Id) && Automates(r))) guarded.Add("enabled");
                        break;
                    case var name when name.EndsWith(".show", StringComparison.Ordinal):
                        if (next.GetStringOrNull() == "nothing" || topic.Popup.Card is not null &&
                            previous.GetStringOrNull() is not ("popup" or "both") && next.GetStringOrNull() is "popup" or "both")
                            guarded.Add(name);
                        break;
                    default:
                        if (Direction(key.Protection, previous, next)) guarded.Add(key.Key);
                        break;
                }
            }

            foreach (var priority in TopicConfig.Priorities)
            {
                var key = AlertBand.Key(priority);
                if (!topic.Alerts.ContainsKey(key) && old.Band(priority).Extra is not { Count: > 0 }) checkedTopic.Alerts.Remove(key);
            }
            checkedTopic.MutedUntil = topic.MutedUntil;
            if (old.Topic != topic.Topic || old.ServerId != topic.ServerId) user.Add("Change a topic's name or server in Settings › Topics.");
            if (old.CommandsReadFor != topic.CommandsReadFor || old.CommandsSendFor != topic.CommandsSendFor)
                user.Add("Change command permissions in Settings › Topics.");
            if (!SameModel(old.Command, topic.Command) || old.RunLatestCommand != topic.RunLatestCommand)
                user.Add("Change topic commands in Settings › Topics.");
            if (!SameModel(old.Popup.Card, topic.Popup.Card)) user.Add("Change the popup card in Settings › Topics.");
            checkedTopic.Topic = topic.Topic;
            checkedTopic.ServerId = topic.ServerId;
            checkedTopic.CommandsReadFor = topic.CommandsReadFor;
            checkedTopic.CommandsSendFor = topic.CommandsSendFor;
            checkedTopic.Command = topic.Command;
            checkedTopic.RunLatestCommand = topic.RunLatestCommand;
            checkedTopic.Popup.Card = topic.Popup.Card;
            if (!SameModel(checkedTopic, topic)) user.Add("Change this topic in Settings › Topics.");
        }
    }

    private static void CheckRules(CliState before, AppConfig after, IReadOnlyList<Rule> rules, List<string> user, List<string> guarded)
    {
        if (rules.Select(r => r.Id).Distinct().Count() != rules.Count || rules.Any(r => r.Id == Guid.Empty)
            || !SameModel(before.Config, after) && !SameModel(before.Rules, rules))
            user.Add("Make these changes separately in Settings.");
        var oldRules = before.Rules.ToLookup(r => r.Id);
        var ids = rules.Select(r => r.Id).ToHashSet();
        foreach (var removed in before.Rules.Where(old => !ids.Contains(old.Id)))
        {
            guarded.Add("removing a rule");
            if (removed.Extra is { Count: > 0 } || Steps(removed).Any(s => s.Extra is { Count: > 0 }) || removed.InvalidScope)
                user.Add("Edit this rule in Settings › Rules.");
        }

        foreach (var rule in rules)
        {
            var old = oldRules[rule.Id].FirstOrDefault();
            if (SameModel(old, rule)) continue;
            if (rule.Enabled && (RuleClass(rule).Kind == RuleClassKind.User || old is not null && RuleClass(old).Kind == RuleClassKind.User))
                user.Add("Switch on a rule with a user step in Settings › Rules.");
            if (old is { Enabled: true } && SkipsPlan(old) || rule.Enabled && SkipsPlan(rule))
                guarded.Add("skipping the topic's plan");

            var checkedRule = old?.CopyForCli() ?? new Rule(rule.Id, rule.Name);
            checkedRule.Name = rule.Name;
            checkedRule.TopicIds = rule.TopicIds;
            checkedRule.MatchMode = rule.MatchMode;
            checkedRule.Conditions = rule.Conditions;
            checkedRule.Actions = rule.Actions;
            checkedRule.SkipTopicDefaults = rule.SkipTopicDefaults;
            checkedRule.Enabled = rule.Enabled;
            if (rule.InvalidScope || !SameModel(checkedRule, rule)
                || !SameModel(StepExtras(old?.Conditions ?? []), StepExtras(rule.Conditions))
                || !SameModel(StepExtras(old?.Actions ?? []), StepExtras(rule.Actions)))
                user.Add("Edit this rule in Settings › Rules.");
        }

        static IEnumerable<RuleStep> Steps(Rule rule) => rule.Conditions.Concat(rule.Actions);
        static object StepExtras(IEnumerable<RuleStep> steps) => steps.Where(s => s.Extra is { Count: > 0 })
            .OrderBy(s => s.Id).Select(s => new { s.Id, s.ProviderId, s.Extra });
    }

    private static bool Direction(string word, JsonElement old, JsonElement next)
    {
        if (Equal(old, next)) return false;
        return word switch
        {
            "yes" => true, "on" => next.ValueKind == JsonValueKind.True, "off" => next.ValueKind == JsonValueKind.False,
            "up" or "down" when old.ValueKind == JsonValueKind.Number && next.ValueKind == JsonValueKind.Number =>
                word == "up" ? next.GetDouble() > old.GetDouble() : next.GetDouble() < old.GetDouble(),
            "up" or "down" => true, _ => false
        };
    }

    private static bool ValidIds(IEnumerable<Guid> old, IEnumerable<Guid> next)
    {
        var nextIds = next.ToArray();
        var oldIds = old.ToArray();
        return nextIds.Distinct().Count() == nextIds.Length && nextIds.Take(oldIds.Length).SequenceEqual(oldIds);
    }

    private static bool Consented(CliPlugin package, PluginManifest manifest, AppConfig config) =>
        config.Plugins.Grants.TryGetValue(manifest.Id, out var grant) && grant.Source == package.Source &&
        manifest.Permissions.All(permission => grant.Consented.Contains(permission, StringComparer.Ordinal));

    private static bool Applies(Rule rule, Guid id) => rule.Enabled && (rule.TopicIds.Count == 0 || rule.TopicIds.Contains(id));
    private static bool Automates(Rule rule) =>
        rule.Conditions.Any(step => step.ProviderId is not ("builtin.titleRegex" or "builtin.messageRegex") &&
            StepClass(step, ProviderKind.Condition).Kind == RuleClassKind.User) ||
        rule.Actions.Any(step => StepClass(step, ProviderKind.Action).Kind == RuleClassKind.User);

    private static bool SkipsPlan(Rule rule) => rule.SkipTopicDefaults || rule.Actions.Any(s => s.ProviderId == "builtin.ignore");

    internal enum RuleClassKind { Free, Protected, User }

    private static (RuleClassKind Kind, string? Reason) StepClass(RuleStep step, ProviderKind kind)
    {
        return (kind, step.ProviderId) switch
        {
            (ProviderKind.Condition, "builtin.priority" or "builtin.titleContains" or "builtin.messageContains" or
                "builtin.hasTag" or "builtin.hasClick" or "builtin.hasAttachment" or "builtin.isJSON") or
            (ProviderKind.Action, "builtin.notify" or "builtin.playSound") => (RuleClassKind.Free, null),
            (ProviderKind.Condition, "builtin.titleRegex" or "builtin.messageRegex") => (RuleClassKind.User, "has a regular expression"),
            (ProviderKind.Action, "builtin.popup") when !step.Params.ContainsKey("buttonLabel") && !step.Params.ContainsKey("buttonURL")
                => (RuleClassKind.Free, null),
            (ProviderKind.Action, "builtin.ignore") => (RuleClassKind.Protected, "skips the topic's plan"),
            (ProviderKind.Action, "builtin.runCommand" or "builtin.runShortcut") => (RuleClassKind.User, "runs a command"),
            (ProviderKind.Action, "builtin.openClick" or "builtin.openURL" or "builtin.popup") => (RuleClassKind.User, "opens a URL"),
            (ProviderKind.Action, "builtin.publish") => (RuleClassKind.User, "sends a message"),
            (ProviderKind.Action, "builtin.copy") => (RuleClassKind.User, "copies to the clipboard"),
            _ => (RuleClassKind.User, "has a plugin or unknown step")
        };
    }

    internal static (RuleClassKind Kind, string[] Why) RuleClass(Rule rule)
    {
        var classes = rule.Conditions.Select(step => StepClass(step, ProviderKind.Condition))
            .Concat(rule.Actions.Select(step => StepClass(step, ProviderKind.Action))).ToArray();
        var kind = classes.Any(c => c.Kind == RuleClassKind.User) ? RuleClassKind.User
            : SkipsPlan(rule) ? RuleClassKind.Protected : RuleClassKind.Free;
        var reasons = classes.Select(c => c.Reason).OfType<string>()
            .Concat(rule.SkipTopicDefaults ? ["skips the topic's plan"] : []).Distinct(StringComparer.Ordinal);
        return (kind, reasons.ToArray());
    }
}
