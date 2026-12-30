using System.Text;
using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public static partial class Cli
{
    public static CliAnswer Failure(CliProblem problem, bool json) => CliOutput.Error(problem, json);

    public static CliAnswer FinishSystem(CliOutcome.System change, JsonElement reported, CliCommand command, CliState state)
    {
        if (Equal(change.Value, reported)) return change.Reply;
        var redactor = state.Redactor();
        var failure = CliOutput.Error(new("failed", "The system didn't change this setting."), command.Json, redactor);
        return CliOutput.Done(Value(new Dictionary<string, JsonElement> { ["system." + change.Key] = reported.Or(Null) }),
            command.Json, redactor, exit: failure.Exit) with { Err = failure.Err };
    }

    private static CliOutcome Settings(CliCommand command, string? input, CliState state, CliContext context)
    {
        var stored = CliCatalog.Settings;
        var catalog = stored.Concat(CliCatalog.System(state)).ToArray();
        var args = command.Operands;
        switch (command.Subcommand)
        {
            case "list":
                return Answer(SettingValues(catalog, state.Config), command, state, text: safe =>
                {
                    (string Title, string[] Prefixes)[] groups =
                    [
                        ("General", ["bellOpens", "groupRows", "downloadDir"]), ("Popup styles", ["alertStyles"]),
                        ("Quiet hours", ["quietHours"]), ("Publishing", ["publish"]), ("System", ["system"]),
                        ("Command line", ["commands"])
                    ];
                    var sections = new List<string>();
                    foreach (var (title, prefixes) in groups)
                    {
                        var keys = catalog.Where(k => prefixes.Any(p => k.Key == p || k.Key.StartsWith(p + ".", StringComparison.Ordinal))).ToArray();
                        if (keys.Length == 0) continue;
                        sections.Add(string.Join('\n', new[] { title }.Concat(keys.Select(key =>
                        {
                            var value = key.Read(state.Config);
                            var mark = !value.IsNull() && !Equal(value, key.Default(context)) ? " *" : "";
                            return $"{key.Key} = {CliOutput.Inline(safe.Field(key.Key))}{mark}";
                        }))));
                    }
                    return string.Join("\n\n", sections);
                });
            case "describe":
                return Answer(Describe(args.Count == 0 ? catalog : [Setting(args[0], catalog)], state.Config, state, context), command, state);
            case "get":
                var key = Setting(args[0], catalog);
                return Answer(Value(new Dictionary<string, JsonElement> { [key.Key] = key.Read(state.Config) }), command, state,
                    text: safe => CliOutput.Text(safe.Field(key.Key)));
            case "path":
                return Answer(Value(new { path = state.Directory }), command, state, text: safe => CliOutput.Inline(safe.Field("path")));
            case "export":
                var redactor = state.Redactor();
                var notes = new List<string>();
                var fields = new Dictionary<string, object?>
                {
                    ["format"] = "ntfybar-settings", ["version"] = 1,
                    ["settings"] = ExportValues(stored.Where(key => key.Write is not null), state.Config, ""),
                    ["topics"] = state.Config.Topics.Select(topic => new
                    {
                        id = Id(topic.Id),
                        settings = ExportValues(CliCatalog.Topics.Where(key => key.Key != "label"), topic, $"topics.{Id(topic.Id)}.")
                    }).ToArray()
                };
                if (notes.Count > 0) fields["notes"] = notes;
                return new CliOutcome.Answer(CliOutput.Done(Value(fields), json: true));

                Dictionary<string, JsonElement> ExportValues<T>(IEnumerable<CliKey<T>> keys, T root, string prefix)
                {
                    var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var key in keys)
                    {
                        var value = key.Read(root);
                        if (!key.Type.Structured && redactor.ChangesParam(value))
                            notes.Add($"Skipped {prefix}{key.Key} because its value is private.");
                        else values.Add(key.Key, value);
                    }
                    return values;
                }
            case "import":
                return ImportSettings(command, input, state, context);
            case "set" or "reset":
                var edits = command.Subcommand == "set"
                    ? Enumerable.Range(0, args.Count / 2).Select(i => (Setting(args[i * 2], catalog), ArgumentValue(args[i * 2 + 1]))).ToArray()
                    : (command.Options.ContainsKey("all") ? stored.Where(k => k.Write is not null) : args.Select(arg => Setting(arg, catalog)))
                        .Select(k => (k, k.Default(context))).ToArray();
                RejectRepeated(edits.Select(edit => edit.Item1.Key));
                if (edits.FirstOrDefault(edit => edit.Item1.Key.StartsWith("system.", StringComparison.Ordinal)) is (not null, _) system)
                {
                    if (edits.Length != 1) throw new CliProblem("invalid", "Change one system setting at a time.");
                    var item = system.Item1;
                    var value = item.Checked(system.Item2, state, context);
                    return Change(command, state, [new(item.Key, item.Read(state.Config), value)],
                        host: new CliHostChange.System(item.Key[7..], value));
                }
                var config = state.Config.CopyForCli();
                return Change(command, state, Apply(edits, config, state, context), config);
            default: throw Usage("settings");
        }
    }

    private static CliKey<T> Setting<T>(string key, IEnumerable<CliKey<T>> catalog, bool topic = false)
    {
        var lower = AsciiLower(key);
        var match = catalog.FirstOrDefault(entry => AsciiLower(entry.Key) == lower);
        if (match is not null) return match;
        var full = topic ? "topic." + lower : lower;
        var excluded = CliCatalog.NotHere.FirstOrDefault(entry => AsciiLower(entry.Key) == full).Value;
        if (excluded?.StartsWith("Settings ›", StringComparison.Ordinal) == true)
            throw new CliProblem("protected", $"Change this in {excluded}.");
        var nearest = catalog.Select(entry => entry.Key).OrderBy(name => SpellingDistance(lower, AsciiLower(name)))
            .ThenBy(name => name, Utf8).FirstOrDefault();
        throw new CliProblem("unknown", nearest is null ? "Unknown setting." : $"Unknown setting. Did you mean {nearest}?");
    }

    private static int SpellingDistance(string a, string b)
    {
        var input = Encoding.UTF8.GetBytes(a);
        var key = Encoding.UTF8.GetBytes(b);
        var row = Enumerable.Range(0, key.Length + 1).ToArray();
        for (var i = 0; i < Math.Min(input.Length, 128); i++)
        {
            var next = new int[row.Length];
            next[0] = i + 1;
            for (var j = 0; j < key.Length; j++)
                next[j + 1] = Math.Min(Math.Min(next[j] + 1, row[j + 1] + 1), row[j] + (input[i] == key[j] ? 0 : 1));
            row = next;
        }
        return row[^1];
    }

    private static JsonElement SettingValues<T>(IEnumerable<CliKey<T>> catalog, T root) =>
        Value(catalog.ToDictionary(key => key.Key, key => key.Read(root), StringComparer.Ordinal));

    private static JsonElement Describe<T>(IEnumerable<CliKey<T>> catalog, T? root, CliState state, CliContext context) where T : class =>
        Value(catalog.ToDictionary(key => key.Key, key => key.Describe(root is null ? key.Default(context) : key.Read(root), state, context),
            StringComparer.Ordinal));

    private static JsonElement ArgumentValue(string text)
    {
        if (HasUnpairedSurrogate(text)) throw new CliProblem("invalid", "Use valid Unicode text.");
        try { return CliJson.Parse(text); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            return Value(text);
        }
    }

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(text[i])) return true;
        }
        return false;
    }

    private static List<Edit> Apply<T>(IReadOnlyList<(CliKey<T> Key, JsonElement Value)> edits, T root,
        CliState state, CliContext context, string prefix = "")
    {
        RejectRepeated(edits.Select(edit => edit.Key.Key));
        var changes = new List<Edit>();
        foreach (var (key, value) in edits)
        {
            var write = key.Write ?? throw new CliProblem("protected", $"Change {key.Key} in Settings › General.");
            var old = key.Read(root);
            write(root, key.Checked(value, state, context), context);
            var next = key.Read(root);
            if (key.Key is "label" or "publish.title" && !Equal(old, next) &&
                next.GetStringOrNull() is { } text && CliOutput.TextLength(text) > 200)
                throw new CliProblem("invalid", $"Use at most 200 characters for the {(key.Key == "label" ? "topic label" : "publish title")}.");
            changes.Add(new(prefix + key.Key, old, next));
        }
        return changes;
    }

    private static void RejectRepeated(IEnumerable<string> keys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (keys.Any(key => !seen.Add(key))) throw new CliProblem("invalid", "A setting or topic appears more than once.");
    }

    private static CliOutcome ImportSettings(CliCommand command, string? input, CliState state, CliContext context)
    {
        var payload = ReadJson(input);
        var bad = new CliProblem("invalid", "Use an ntfybar-settings file with version 1.");
        if (!OnlyFields(payload, "format", "version", "settings", "topics", "notes") ||
            payload.Field("format").GetStringOrNull() != "ntfybar-settings" || !Equal(payload.Field("version"), Value(1))) throw bad;
        if (payload.TryGetProperty("notes", out var metadata) &&
            (metadata.ValueKind != JsonValueKind.Array || metadata.EnumerateArray().Any(note => note.ValueKind != JsonValueKind.String)))
            throw bad;
        var settings = payload.Field("settings").Or(Value(new { }));
        var topics = payload.Field("topics").Or(Value(Array.Empty<JsonElement>()));
        if (settings.ValueKind != JsonValueKind.Object || topics.ValueKind != JsonValueKind.Array) throw bad;
        var config = state.Config.CopyForCli();
        var changes = Apply(settings.EnumerateObject().OrderBy(p => p.Name, Utf8)
            .Select(p => (Setting(p.Name, CliCatalog.Settings), p.Value)).ToArray(), config, state, context);
        var seen = new HashSet<Guid>();
        var notes = new List<string>();
        var keys = CliCatalog.Topics.Where(k => k.Key != "label").ToArray();
        foreach (var entry in topics.EnumerateArray())
        {
            if (!OnlyFields(entry, "id", "settings") || !TryId(entry.Field("id").GetStringOrNull(), out var id) ||
                entry.Field("settings").ValueKind != JsonValueKind.Object) throw bad;
            if (!seen.Add(id)) throw new CliProblem("invalid", "A topic appears more than once.");
            var edits = entry.Field("settings").EnumerateObject().OrderBy(p => p.Name, Utf8)
                .Select(p => (Setting(p.Name, keys, topic: true), p.Value)).ToArray();
            RejectRepeated(edits.Select(edit => edit.Item1.Key));
            var index = config.Topics.FindIndex(t => t.Id == id);
            if (index < 0)
            {
                notes.Add($"Skipped missing topic {Id(id)}.");
                continue;
            }
            CleanEdit(id, "topic", state);
            var topic = config.Topics[index].CopyForCli();
            changes.AddRange(Apply(edits, topic, state, context, "topics." + Id(id) + "."));
            config.Topics[index] = topic;
        }
        return Change(command, state, changes, config, notes: notes, dryRun: command.Options.ContainsKey("dry-run"));
    }

    private static bool OnlyFields(JsonElement value, params string[] fields) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().All(p => fields.Contains(p.Name, StringComparer.Ordinal));
}
