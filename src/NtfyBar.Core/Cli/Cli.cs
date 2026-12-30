using System.Globalization;
using System.Text;
using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public static partial class Cli
{
    public static CliOutcome Run(CliCommand command, string? input, CliState state, CliContext context)
    {
        try
        {
            if (command.NeedsApp && state.Live is null)
                throw new CliProblem("not-running", "NtfyBar is not running. Open it and try again.", 3);
            if (command is { Verb: "topics", Subcommand: "add" } && command.Options.ContainsKey("name-stdin") &&
                !state.Config.Commands.AllowProtected) throw Protected("topic name");
            if (input is not null && Encoding.UTF8.GetByteCount(input) > 2_000_000)
                throw new CliProblem("failed", "The input is too large");
            if (command.NeedsInput is not null && input is null) throw new CliProblem("invalid", "Input is required.");
            return command.Verb switch
            {
                "--version" => new CliOutcome.Answer(VersionAnswer(state.Version, command.Json)),
                "status" => Answer(Status(state, context), command, state),
                "settings" => Settings(command, input, state, context),
                "topics" => Topics(command, input, state, context),
                "servers" => Servers(command, input, state, context),
                "rules" => Rules(command, input, state, context),
                "plugins" => Plugins(command, state),
                "messages" => Messages(command, state, context),
                "send" or "compose" or "--send" => Send(command, input, state),
                "pause" or "resume" => Pause(command, state, context),
                _ => throw Usage(null)
            };
        }
        catch (CliProblem problem)
        {
            return new CliOutcome.Answer(CliOutput.Error(problem, command.Json, state.Redactor()));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            return new CliOutcome.Answer(CliOutput.Error(new("failed", "The command failed."), command.Json, state.Redactor()));
        }
    }

    private static CliOutcome Pause(CliCommand command, CliState state, CliContext context)
    {
        var config = state.Config.CopyForCli();
        config.PausedUntil = command.Verb == "resume" ? null : Deadline(command, context);
        return Change(command, state, [new("pausedUntil", PauseValue(state.Config.PausedUntil), PauseValue(config.PausedUntil))], config);
    }

    private sealed record Edit(string Key, JsonElement Old, JsonElement New);

    private static CliOutcome Change(CliCommand command, CliState state, IEnumerable<Edit> changes,
        AppConfig? config = null, IReadOnlyList<Rule>? rules = null, CliHostChange? host = null,
        IEnumerable<string>? notes = null, bool dryRun = false)
    {
        var nextConfig = config ?? state.Config;
        var nextRules = rules ?? state.Rules;
        var configChanged = !SameModel(state.Config, nextConfig);
        var rulesChanged = !SameModel(state.Rules, nextRules);
        var remarks = notes?.ToList() ?? [];
        var protection = Protection(state, nextConfig, nextRules, host);
        if (protection.Kind == CliProtectionKind.UserOnly)
            throw new CliProblem("protected", string.Join(' ', protection.Reasons));
        if (protection.Kind == CliProtectionKind.Protected)
        {
            var messages = protection.Reasons.Select(key =>
                $"{key} is protected. The user can allow this in Settings › General › Let commands change protected settings.");
            if (dryRun) remarks.AddRange(messages);
            else if (!state.Config.Commands.AllowProtected) throw new CliProblem("protected", string.Join(' ', messages));
        }
        if (!dryRun && configChanged && state.UnreadableSignIns.Count > 0)
            throw new CliProblem("failed", "A sign-in can't be read. Check Settings › Servers.");

        var payload = Value(new { changes = changes.Where(c => !Equal(c.Old, c.New)), notes = remarks });
        var answer = CliOutput.Done(payload, command.Json, state.Redactor(nextConfig), safe =>
        {
            var lines = safe.GetProperty("changes").EnumerateArray().Select(row =>
                $"{row.Field("key").GetString()}: {CliOutput.Inline(row.Field("old"))} → {CliOutput.Inline(row.Field("new"))}").ToList();
            if (lines.Count == 0) lines.Add("no changes");
            lines.AddRange(safe.GetProperty("notes").EnumerateArray().Select(note => "Note: " + CliOutput.Inline(note)));
            return string.Join('\n', lines);
        });
        if (answer.Exit != 0 || dryRun) return new CliOutcome.Answer(answer);
        if (configChanged) return new CliOutcome.SaveConfig(nextConfig, answer);
        if (rulesChanged) return new CliOutcome.SaveRules(nextRules, answer);
        if (host is CliHostChange.System system && !Equal(state.Live?.System.GetValueOrDefault(system.Key) ?? Null, system.Value))
            return new CliOutcome.System(system.Key, system.Value, answer);
        return new CliOutcome.Answer(answer);
    }

    private static CliOutcome Answer(JsonElement value, CliCommand command, CliState state, bool forceJson = false,
        Func<JsonElement, string>? text = null) =>
        new CliOutcome.Answer(CliOutput.Done(value, forceJson || command.Json, state.Redactor(), text));

    private static CliProblem Protected(string key) => new("protected",
        $"{key} is protected. The user can allow this in Settings › General › Let commands change protected settings.");

    private const string MissingTopic = "No topic with that id or label. See: ntfybar topics list";
    private const string MissingRule = "No rule with that id or name. See: ntfybar rules list";

    private static TopicConfig Topic(string token, CliState state)
    {
        var names = state.Config.Topics.Select(t => AsciiLower(t.Topic)).ToHashSet(StringComparer.Ordinal);
        return Resolve(token, state.Config.Topics, t => t.Id, t => names.Contains(AsciiLower(t.Label)) ? "" : t.Label, MissingTopic, "topic");
    }

    private static ServerConfig Server(string token, CliState state) =>
        Resolve(token, state.Config.Servers, s => s.Id, s => s.CommandAddress ?? "",
            "No server with that id or address. See: ntfybar servers list", "server");

    private static Rule RuleNamed(string token, CliState state) =>
        Resolve(token, state.Rules, r => r.Id, r => r.Name, MissingRule, "rule");

    private static T Resolve<T>(string token, IReadOnlyList<T> items, Func<T, Guid> id, Func<T, string> name, string missing, string kind)
    {
        var key = AsciiLower(token);
        if (key.Length == 0) throw new CliProblem("unknown", missing);
        if (TryId(key, out var fullId))
            foreach (var item in items)
                if (id(item) == fullId) return item;
        var matches = items.Where(item =>
            (Encoding.UTF8.GetByteCount(key) >= 4 && AsciiLower(Id(id(item))).StartsWith(key, StringComparison.Ordinal)) ||
            AsciiLower(name(item)) == key).ToArray();
        return matches.Length switch
        {
            0 => throw new CliProblem("unknown", missing),
            1 => matches[0],
            _ => throw new CliProblem("ambiguous", $"More than one {kind} matches. Use an id: " + string.Join(", ", matches.Select(item => Id(id(item)))))
        };
    }

    private static void CleanEdit(Guid id, string type, CliState state)
    {
        var ids = type switch
        {
            "topic" => state.Live?.DirtyTopics,
            "server" => state.Live?.DirtyServers,
            _ => state.Live?.DirtyRules
        };
        if (ids?.Contains(id) == true)
            throw new CliProblem("busy", $"Settings has an unsaved edit of this {type}. Save or discard it first.");
    }

    private static JsonElement PauseValue(DateTimeOffset? date) => Value(date == MuteTime.Always ? "indefinite" : CliOutput.Date(date));

    internal static bool IsClockTime(string text) => text.Length == 5 && text[2] == ':' &&
        char.IsAsciiDigit(text[0]) && char.IsAsciiDigit(text[1]) && char.IsAsciiDigit(text[3]) && char.IsAsciiDigit(text[4]) &&
        QuietHours.IsValidTime(text);

    private static TimeSpan? Duration(string text)
    {
        if (text.Length < 2 || !TryInt(text[..^1], out var n) || n <= 0) return null;
        var factor = text[^1] switch { 'm' => 60, 'h' => 3600, 'd' => 86400, _ => 0 };
        return factor > 0 && n <= 365 * 86400 / factor ? TimeSpan.FromSeconds(n * factor) : null;
    }

    private static DateTimeOffset? Time(string text, CliContext context, bool previous = false)
    {
        if (IsClockTime(text))
        {
            var local = TimeZoneInfo.ConvertTime(context.Now, context.TimeZone);
            var clock = TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture);
            var date = local.Date;
            for (var i = 0; i < 3; i++, date = date.AddDays(previous ? -1 : 1))
            {
                var wall = date + clock.ToTimeSpan();
                // Match Foundation's next-time policy across daylight-saving gaps.
                while (context.TimeZone.IsInvalidTime(wall)) wall = wall.AddMinutes(1);
                var offset = context.TimeZone.IsAmbiguousTime(wall) ? context.TimeZone.GetAmbiguousTimeOffsets(wall).Max()
                    : context.TimeZone.GetUtcOffset(wall);
                var candidate = new DateTimeOffset(wall, offset);
                if (previous ? candidate < context.Now : candidate > context.Now) return candidate;
            }
            return null;
        }
        if (!text.EndsWith('Z'))
        {
            var zone = text.LastIndexOfAny(['+', '-']);
            if (zone < 19) return null;
            text = (text.Length - zone) switch
            {
                3 => text + ":00", 5 => text.Insert(text.Length - 2, ":"), _ => text
            };
            if (text.Length - zone != 6 || text[^3] != ':') return null;
        }
        // Foundation's ISO formatter retains milliseconds from the fractional part.
        if (text.Length > 23 && text[19] == '.')
        {
            var end = 20;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end > 23) text = text[..23] + text[end..];
        }
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFK"];
        return DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result : null;
    }

    private static DateTimeOffset Deadline(CliCommand command, CliContext context)
    {
        if (command.Options.TryGetValue("for", out var duration))
            return Duration(duration) is { } interval ? context.Now + interval
                : throw new CliProblem("invalid", "Use a duration such as 15m, 2h or 3d, up to 365d.");
        if (command.Options.TryGetValue("until", out var time))
            return Time(time, context) is { } date && date > context.Now ? date
                : throw new CliProblem("invalid", "Use a future time in HH:MM or ISO 8601 with a time zone.");
        return MuteTime.Always;
    }

    private static JsonElement ReadJson(string? input)
    {
        if (input is null) throw new CliProblem("invalid", "Input is required.");
        if (HasUnpairedSurrogate(input)) throw new CliProblem("invalid", "Use valid JSON with no repeated keys.");
        try { return CliJson.Parse(input); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new CliProblem("invalid", "Use valid JSON with no repeated keys.");
        }
    }
}
