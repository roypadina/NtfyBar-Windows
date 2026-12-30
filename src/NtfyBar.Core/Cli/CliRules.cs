using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public static partial class Cli
{
    private static CliOutcome Rules(CliCommand command, string? input, CliState state, CliContext context)
    {
        switch (command.Subcommand)
        {
            case "list":
                return Answer(Value(state.Rules.Select(rule => RuleRow(rule, false, state))), command, state);
            case "show":
                return Answer(RuleRow(RuleNamed(command.Operands[0], state), true, state), command, state);
            case "steps":
                return Answer(Value((state.Live?.Steps ?? []).Select(StepDescriptor)), command, state);
            case "add":
                var document = ReadJson(input);
                var entries = document.ValueKind == JsonValueKind.Array ? document.EnumerateArray().ToArray() : [document];
                if (entries.Length == 0) throw new CliProblem("invalid", "Give at least one rule.");
                if (entries.Length > 200 - state.Rules.Count)
                    throw new CliProblem("invalid", "Commands can add rules up to 200 in total.");
                var updated = state.Rules.ToList();
                var notes = new List<string>();
                var changes = new List<Edit>();
                foreach (var entry in entries)
                {
                    var id = context.NewId();
                    if (id == Guid.Empty || updated.Any(r => r.Id == id)) throw new CliProblem("failed", "Couldn't make a new rule id.");
                    var rule = ReadRule(entry, id, null, state, context, notes);
                    updated.Add(rule);
                    changes.Add(new("rules." + Id(id), Null, RuleRow(rule, false, state)));
                }
                return Change(command, state, changes, rules: updated, notes: notes);
            case "replace" or "on" or "off" or "move" or "remove":
                return EditRule(command, input, state, context);
            default: throw Usage("rules");
        }
    }

    private static CliOutcome EditRule(CliCommand command, string? input, CliState state, CliContext context)
    {
        var old = RuleNamed(command.Operands[0], state);
        CleanEdit(old.Id, "rule", state);
        var updated = state.Rules.ToList();
        var index = updated.FindIndex(r => r.Id == old.Id);
        var key = "rules." + Id(old.Id);
        var notes = new List<string>();
        Edit edit;
        switch (command.Subcommand)
        {
            case "replace":
                var replacement = ReadRule(ReadJson(input), old.Id, old, state, context, notes);
                updated[index] = replacement;
                var before = RuleRow(old, true, state);
                var after = RuleRow(replacement, true, state);
                edit = new(key, before, after);
                if (Equal(before, after) && !SameModel(old, replacement)) notes.Add("Rule updated.");
                break;
            case "on" or "off":
                var enable = command.Subcommand == "on";
                if (enable && old.InvalidScope) throw new CliProblem("protected", "Edit this rule in Settings › Rules.");
                var toggled = old.CopyForCli();
                toggled.Enabled = enable;
                updated[index] = toggled;
                edit = new(key + ".enabled", Value(old.Enabled), Value(enable));
                break;
            case "remove":
                updated.RemoveAt(index);
                edit = new(key, RuleRow(old, false, state), Null);
                break;
            default:
                updated.RemoveAt(index);
                int destination;
                if (command.Options.TryGetValue("to", out var raw) && TryInt(raw, out var position))
                {
                    if (position > state.Rules.Count) throw new CliProblem("invalid", "The rule position is out of range.");
                    destination = position - 1;
                }
                else if ((command.Options.GetValueOrDefault("before") ?? command.Options.GetValueOrDefault("after")) is { } reference)
                {
                    var anchor = RuleNamed(reference, state);
                    destination = anchor.Id == old.Id ? index :
                        updated.FindIndex(r => r.Id == anchor.Id) + (command.Options.ContainsKey("after") ? 1 : 0);
                }
                else throw new CliProblem("invalid", "Give the rule a new position.");
                updated.Insert(destination, old);
                edit = new(key + ".position", Value(index + 1), Value(destination + 1));
                break;
        }
        return Change(command, state, [edit], rules: updated, notes: notes);
    }

    private static JsonElement RuleRow(Rule rule, bool details, CliState state)
    {
        var classification = RuleClass(rule);
        var redactor = details ? state.Redactor() : null;
        return Value(new
        {
            id = Id(rule.Id), name = rule.Name, enabled = rule.Enabled, topicIds = rule.TopicIds.Select(Id),
            matchMode = Word(rule.MatchMode),
            conditions = redactor is null ? Value(rule.Conditions.Count) : Value(rule.Conditions.Select(step => StepRow(step, redactor))),
            actions = redactor is null ? Value(rule.Actions.Count) : Value(rule.Actions.Select(step => StepRow(step, redactor))),
            skipTopicDefaults = rule.SkipTopicDefaults, @class = Word(classification.Kind), why = classification.Why
        });
    }

    private static bool HidesParam(string key, JsonElement value, string provider)
    {
        bool ContainsUrl(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.String => node.GetString()!.Contains("://", StringComparison.Ordinal),
            JsonValueKind.Array => node.EnumerateArray().Any(ContainsUrl),
            JsonValueKind.Object => node.EnumerateObject().Any(p => HidesParam(p.Name, p.Value, provider)),
            _ => false
        };
        return key is "command" or "buttonURL" || key == "template" && provider == "builtin.openURL"
            || key.Contains("://", StringComparison.Ordinal) || ContainsUrl(value);
    }

    private static JsonElement StepRow(RuleStep step, CliRedactor redactor)
    {
        var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var hidden = new List<string>();
        foreach (var (key, value) in step.Params.OrderBy(p => p.Key, Utf8))
        {
            if (HidesParam(key, value, step.ProviderId) || redactor.ChangesParam(value)) hidden.Add(key);
            else parameters.Add(key, value);
        }
        return Value(new { id = Id(step.Id), providerId = step.ProviderId, @params = parameters, hidden });
    }

    private static JsonElement StepDescriptor(CliStep entry)
    {
        var step = entry.Descriptor;
        var plugin = step.PackageId is not (null or "builtin");
        var parameters = step.Params ?? [];
        var required = RequiredKeys(step.Id).Concat(entry.Required ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.Ordinal);
        var validId = !plugin || PluginManifest.ValidId(step.Id);
        var pluginId = plugin && PluginManifest.ValidId(step.PackageId) ? step.PackageId : null;
        var outside = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (plugin)
        {
            outside["name"] = CliOutput.Clean(step.Name, multiline: true);
            if (!validId) outside["id"] = CliOutput.Clean(step.Id, multiline: true);
            if (pluginId is null) outside["plugin"] = CliOutput.Clean(step.PackageId!, multiline: true);
            if (parameters.Any(p => !PluginKey(p.Key)))
                outside["keys"] = parameters.Select(p => PluginKey(p.Key) ? null : Outside(p.Key));
            if (parameters.Any(p => p.Choices is not null))
                outside["choices"] = parameters.Select(p => p.Choices?.Select(choice => CliOutput.Clean(choice, multiline: true)));
        }
        return Value(new
        {
            id = validId ? step.Id : null, kind = Word(step.Kind), name = plugin ? null : BuiltinName(step.Id) ?? step.Name,
            @class = plugin ? "user" : Word(StepClass(new RuleStep(Guid.Empty, step.Id), step.Kind).Kind),
            available = entry.Available, plugin = pluginId,
            @params = parameters.Select(p => new { key = !plugin || PluginKey(p.Key) ? p.Key : null, type = Word(p.Kind), choices = plugin ? null : p.Choices, required = required.Contains(p.Key) }),
            untrusted = outside
        });
    }

    private static bool PluginKey(string key) =>
        key.Length is >= 1 and <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static string? BuiltinName(string id) => id switch
    {
        "builtin.priority" => "Priority", "builtin.titleContains" => "Title contains", "builtin.titleRegex" => "Title matches regex",
        "builtin.messageContains" => "Message contains", "builtin.messageRegex" => "Message matches regex",
        "builtin.hasTag" => "Has tag", "builtin.hasClick" => "Has click URL", "builtin.hasAttachment" => "Has attachment",
        "builtin.isJSON" => "Message is JSON", "builtin.notify" => "Show notification", "builtin.popup" => "Show popup",
        "builtin.copy" => "Copy to clipboard", "builtin.runCommand" => "Run command", "builtin.openClick" => "Open click URL",
        "builtin.openURL" => "Open URL", "builtin.publish" => "Publish message", "builtin.runShortcut" => "Run Shortcut",
        "builtin.playSound" => "Play sound", "builtin.ignore" => "Skip the topic's plan", _ => null
    };

    private static readonly JsonElement EmptyArray = Value(Array.Empty<JsonElement>());
    private static readonly JsonElement EmptyObject = Value(new { });

    private static Rule ReadRule(JsonElement json, Guid id, Rule? old, CliState state, CliContext context, List<string> notes)
    {
        var redactor = state.Redactor();
        if (old is not null && SameRuleOutput(json, redactor.Value(RuleRow(old, true, state)))) return old;
        var bad = new CliProblem("invalid", "Use a rule object as shown by ntfybar rules show --json.");
        if (!OnlyFields(json, "id", "name", "enabled", "topicIds", "matchMode", "conditions", "actions", "skipTopicDefaults", "class", "why") ||
            json.Field("name").GetStringOrNull() is not { } name || string.IsNullOrWhiteSpace(name) || CliOutput.Clean(name) != name)
            throw bad;
        var scope = json.Field("topicIds").Or(EmptyArray);
        if (scope.ValueKind != JsonValueKind.Array) throw bad;
        var topics = scope.EnumerateArray().Select(entry =>
        {
            if (!TryId(entry.GetStringOrNull(), out var topicId) || topicId == Guid.Empty || state.Config.Topic(topicId) is null)
                throw new CliProblem("invalid", "The rule refers to an unknown topic id. See: ntfybar topics list");
            return topicId;
        }).ToList();
        var mode = Json.ParseEnum<MatchMode>(json.Field("matchMode").Or(Value("all")).GetStringOrNull());
        var enabled = json.Field("enabled").Or(Value(true));
        var skip = json.Field("skipTopicDefaults").Or(Value(false));
        var conditions = json.Field("conditions").Or(EmptyArray);
        var actions = json.Field("actions").Or(EmptyArray);
        if (topics.Distinct().Count() != topics.Count || mode is null || !enabled.IsBool() || !skip.IsBool() ||
            conditions.ValueKind != JsonValueKind.Array || actions.ValueKind != JsonValueKind.Array) throw bad;

        if (conditions.GetArrayLength() + actions.GetArrayLength() > Math.Max(20,
            (old?.Conditions.Count ?? 0) + (old?.Actions.Count ?? 0)))
            throw new CliProblem("invalid", "Use at most 20 steps per rule.");

        var inputIds = new HashSet<Guid>();
        var finalIds = new HashSet<Guid>();
        var when = ReadSteps(conditions, old?.Conditions ?? []);
        var then = ReadSteps(actions, old?.Actions ?? []);
        var storedName = old is not null && redactor.Text(old.Name) == name ? old.Name : name;
        if (storedName != old?.Name && CliOutput.TextLength(storedName) > 200)
            throw new CliProblem("invalid", "Use at most 200 characters for the rule name.");
        var rule = new Rule(id, storedName)
        {
            TopicIds = topics, MatchMode = mode.Value, Enabled = enabled.GetBoolean(), SkipTopicDefaults = skip.GetBoolean(),
            Conditions = when, Actions = then, Extra = old?.Extra
        };
        if (SameModel(rule, old)) return rule;
        var text = RuleText(rule);
        if (text.Sum(CliOutput.TextLength) > 4_000 && (old is null || !text.SequenceEqual(RuleText(old))))
            throw new CliProblem("invalid", "Use at most 4,000 characters for the rule name and text parameters.");
        var classification = RuleClass(rule);
        var oldClass = old is null ? ((RuleClassKind Kind, string[] Why)?)null : RuleClass(old);
        var userRule = classification.Kind == RuleClassKind.User || oldClass?.Kind == RuleClassKind.User;
        var guardedAdd = old is null && classification.Kind == RuleClassKind.Protected && !state.Config.Commands.AllowProtected;
        if (userRule || guardedAdd)
        {
            if (rule.Enabled || old?.Enabled == true)
            {
                var reason = classification.Why.FirstOrDefault() ?? oldClass?.Why.FirstOrDefault() ?? "has a user step";
                notes.Add($"Saved switched off: it {reason}. The user can switch it on in Settings › Rules.");
            }
            rule.Enabled = false;
        }
        ValidateSteps(when, ProviderKind.Condition, old?.Conditions ?? [], rule.Enabled, state);
        ValidateSteps(then, ProviderKind.Action, old?.Actions ?? [], rule.Enabled, state);
        if (when.Count == 0) notes.Add("It has no condition, so it never runs.");
        if (topics.Count == 0) notes.Add("This rule applies to every topic.");
        return rule;

        List<RuleStep> ReadSteps(JsonElement values, IReadOnlyList<RuleStep> oldSteps) =>
            values.EnumerateArray().Select(entry =>
            {
                var step = ReadStep(entry, oldSteps, old is not null, context, inputIds);
                if (!finalIds.Add(step.Id)) throw new CliProblem("invalid", "A step id appears more than once.");
                return step;
            }).ToList();
    }

    private static string[] RuleText(Rule rule) => [rule.Name, .. rule.Conditions.Concat(rule.Actions)
        .SelectMany(step => step.Params.OrderBy(param => param.Key, Utf8).Select(param => param.Value.GetStringOrNull()).OfType<string>())];

    private static RuleStep ReadStep(JsonElement json, IReadOnlyList<RuleStep> old, bool replace, CliContext context, HashSet<Guid> inputIds)
    {
        var bad = new CliProblem("invalid", "Each step needs a provider id and parameter object.");
        var parameters = json.Field("params").Or(EmptyObject);
        var hidden = json.Field("hidden").Or(EmptyArray);
        if (!OnlyFields(json, "id", "providerId", "params", "hidden") ||
            json.Field("providerId").GetStringOrNull() is not { Length: > 0 } provider ||
            parameters.ValueKind != JsonValueKind.Object || hidden.ValueKind != JsonValueKind.Array) throw bad;
        Guid? retained = null;
        if (json.TryGetProperty("id", out var raw))
        {
            if (!TryId(raw.GetStringOrNull(), out var supplied) || supplied == Guid.Empty) throw bad;
            if (!inputIds.Add(supplied)) throw new CliProblem("invalid", "A step id appears more than once.");
            if (replace) retained = supplied;
        }
        var original = old.FirstOrDefault(s => s.Id == retained && s.ProviderId == provider);
        var values = parameters.ObjectMap(v => v.Clone());
        if (original is not null)
            foreach (var (key, stored) in original.Params)
                if (values.TryGetValue(key, out var supplied) && SameRuleOutput(stored, supplied)) values[key] = stored;
        foreach (var item in hidden.EnumerateArray())
        {
            if (item.GetStringOrNull() is not { } key || original?.Params.TryGetValue(key, out var saved) != true ||
                !values.TryAdd(key, saved))
                throw new CliProblem("invalid", "Hidden parameters need the same step id and provider in the rule being replaced.");
        }
        foreach (var (key, value) in values)
            if (value.GetStringOrNull() is { } text && CliOutput.TextLength(text) > 2_000 &&
                !Equal(value, original?.Params.GetValueOrDefault(key) ?? default))
                throw new CliProblem("invalid", "Use at most 2,000 characters for a rule step's text parameter.");
        var id = retained ?? context.NewId();
        if (id == Guid.Empty) throw new CliProblem("failed", "Couldn't make a new step id.");
        return new RuleStep(id, provider, values) { Extra = original?.Extra };
    }

    // The wire uses Swift's Double spelling. Readback of a rounded number keeps the stored value.
    private static bool SameRuleOutput(JsonElement a, JsonElement b) =>
        Equal(a, b) || CliOutput.WriteJson(a, pretty: false) == CliOutput.WriteJson(b, pretty: false);

    private static string[] RequiredKeys(string provider) => provider switch
    {
        "builtin.titleContains" or "builtin.messageContains" => ["needle"],
        "builtin.titleRegex" or "builtin.messageRegex" => ["pattern"],
        "builtin.hasTag" => ["tag"], "builtin.runCommand" => ["command"], "builtin.openURL" => ["template"],
        "builtin.publish" => ["topicId", "message"], "builtin.runShortcut" or "builtin.playSound" => ["name"], _ => []
    };

    private static void ValidateSteps(IEnumerable<RuleStep> steps, ProviderKind kind, IReadOnlyList<RuleStep> old, bool enabled, CliState state)
    {
        foreach (var step in steps)
        {
            var entry = state.Live?.Steps.FirstOrDefault(s => s.Descriptor.Id == step.ProviderId && s.Descriptor.Kind == kind && s.Available);
            if (entry is null)
            {
                if (!enabled && old.Any(s => SameModel(s, step))) continue;
                throw new CliProblem("invalid", "A rule step is unavailable. See: ntfybar rules steps");
            }
            var required = RequiredKeys(step.ProviderId).Concat(entry.Required ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.Ordinal);
            if (step.ProviderId == "builtin.copy" && step.Params.GetValueOrDefault("what").GetStringOrNull() == "template")
                required.Add("template");
            if (required.Any(key => !step.Params.TryGetValue(key, out var value) || value.IsNull() ||
                value.GetStringOrNull() is { } text && string.IsNullOrWhiteSpace(text)))
                throw new CliProblem("invalid", "A rule step is missing a required parameter. See: ntfybar rules steps");
            foreach (var (key, value) in step.Params)
            {
                var spec = entry.Descriptor.Params?.FirstOrDefault(p => p.Key == key);
                if (spec is null || !ValidParam(value, spec, state))
                    throw new CliProblem("invalid", "A rule step has an invalid parameter. See: ntfybar rules steps");
            }
        }
    }

    private static bool ValidParam(JsonElement value, ParamSpec spec, CliState state) => spec.Kind switch
    {
        ParamKind.Text => value.ValueKind == JsonValueKind.String,
        ParamKind.Number => value.ValueKind == JsonValueKind.Number && value.GetDouble() is var n
            && n >= long.MinValue && n < 9223372036854775808d && Math.Truncate(n) == n,
        ParamKind.Bool => value.IsBool(),
        ParamKind.Choice => value.GetStringOrNull() is { } word && spec.Choices?.Contains(word, StringComparer.Ordinal) == true,
        ParamKind.Topic => TryId(value.GetStringOrNull(), out var id) && state.Config.Topic(id) is not null,
        _ => false
    };

    private static CliOutcome Plugins(CliCommand command, CliState state)
    {
        var packages = state.Live?.Plugins ?? [];
        if (command.Subcommand == "list")
            return Answer(Value(packages.Select(package =>
            {
                var manifest = package.Manifest;
                var valid = PluginManifest.ValidId(package.Id);
                var source = package.Source switch
                {
                    "bundled" => "bundled", "installed" => "installed",
                    var key when key.StartsWith("installed:", StringComparison.Ordinal) => "installed", _ => "local"
                };
                var status = package.State switch
                {
                    PluginState.Active => "on", PluginState.NeedsConsent => "needs-consent",
                    PluginState.Disabled => "off", _ => "broken"
                };
                var asked = (manifest?.Permissions ?? []).Where(PluginPermissions.Consent.ContainsKey).ToArray();
                var grant = state.Config.Plugins.Grants.GetValueOrDefault(package.Id);
                var allowed = grant?.Source == package.Source ? grant.Permissions.Intersect(asked, StringComparer.Ordinal).Order(Utf8).ToArray() : [];
                var outside = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = Outside(manifest?.Name), ["description"] = Outside(manifest?.Description),
                    ["errors"] = package.Errors.Select(Outside)
                };
                if (!valid) outside["id"] = Outside(package.Id);
                var version = manifest?.Version;
                var validVersion = package.State != PluginState.Invalid && version is { Length: >= 1 and <= 30 } &&
                    version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-');
                if (!validVersion && version is not null) outside["version"] = Outside(version);
                return new { id = valid ? package.Id : null, version = validVersion ? version : null,
                    state = status, source, permissions = new { asked, allowed }, untrusted = outside };
            })), command, state);

        var id = AsciiLower(command.Operands[0]);
        var selected = packages.FirstOrDefault(p => p.Id == id && p.State != PluginState.Invalid);
        if (!PluginManifest.ValidId(id) || selected?.Manifest is not { } selectedManifest)
            throw new CliProblem("unknown", "No usable plugin with that id. See: ntfybar plugins list");
        var enable = command.Subcommand == "on";
        if (enable && !Consented(selected, selectedManifest, state.Config))
            throw new CliProblem("protected", "Allow this plugin in Settings › Plugins before turning it on.");
        var config = state.Config.CopyForCli();
        var old = !config.Plugins.DisabledIds.Contains(id, StringComparer.Ordinal);
        if (enable) config.Plugins.DisabledIds.RemoveAll(value => value == id);
        else if (old) config.Plugins.DisabledIds.Add(id);
        return Change(command, state, [new("plugins." + id + ".enabled", Value(old), Value(enable))], config);
    }

    private static string? Outside(string? text) => text is null ? null : CliOutput.Clean(text, multiline: true);
}
