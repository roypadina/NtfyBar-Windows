using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

internal enum CliSettingKind { Flag, Number, Choice, Text, Sound, Hotkey, Time, Folder, Tag }

internal sealed record CliSettingType(CliSettingKind Kind, int Min = 0, int Max = 0, string[]? Choices = null, string? Description = null)
{
    internal static readonly CliSettingType Flag = new(CliSettingKind.Flag), Sound = new(CliSettingKind.Sound),
        Hotkey = new(CliSettingKind.Hotkey), Time = new(CliSettingKind.Time), Folder = new(CliSettingKind.Folder),
        Tag = new(CliSettingKind.Tag);
    internal static CliSettingType Number(int min, int max) => new(CliSettingKind.Number, min, max);
    internal static CliSettingType Choice(string[] choices) => new(CliSettingKind.Choice, Choices: choices);
    internal static CliSettingType Text(string allowed) => new(CliSettingKind.Text, Description: allowed);

    internal bool Structured => Kind is not (CliSettingKind.Text or CliSettingKind.Folder or CliSettingKind.Tag);

    internal string Label => Kind switch
    {
        CliSettingKind.Flag => "switch", CliSettingKind.Number => "number",
        CliSettingKind.Choice or CliSettingKind.Sound => "choice", _ => "text"
    };

    internal object? Allowed(CliState state) => Kind switch
    {
        CliSettingKind.Flag => new[] { true, false },
        CliSettingKind.Number => new { min = Min, max = Max },
        CliSettingKind.Choice => Choices,
        CliSettingKind.Text => Description,
        CliSettingKind.Sound => new string?[] { null }.Concat(state.Live?.Sounds ?? []),
        CliSettingKind.Hotkey => "A shortcut such as ctrl+opt+s, or null.",
        CliSettingKind.Time => "HH:MM in local time.",
        CliSettingKind.Folder => "A folder below your profile or on another drive, or null. Hidden and system folders, AppData and the app data folder are excluded.",
        CliSettingKind.Tag => "Nonempty text without spaces or commas.",
        _ => null
    };

    internal JsonElement? Check(JsonElement value, CliState state, CliContext context)
    {
        var text = value.GetStringOrNull();
        var trimmed = text?.Trim();
        var lower = text is null ? null : Cli.AsciiLower(text);

        static JsonElement? Choose(string? input, IEnumerable<string> choices) =>
            input is not null && choices.FirstOrDefault(choice => Cli.AsciiLower(choice) == input) is { } match ? Value(match) : null;

        return Kind switch
        {
            CliSettingKind.Flag when value.IsBool() => value,
            CliSettingKind.Flag when lower is "on" or "true" => Value(true),
            CliSettingKind.Flag when lower is "off" or "false" => Value(false),
            CliSettingKind.Number when value.ValueKind == JsonValueKind.Number && value.GetDouble() is var n &&
                n >= Min && n <= Max && Math.Truncate(n) == n => Value((int)n),
            CliSettingKind.Choice => Choose(lower, Choices ?? []),
            CliSettingKind.Text when trimmed is not null && CliOutput.Clean(trimmed) == trimmed => Value(trimmed),
            CliSettingKind.Sound when value.IsNull() => Null,
            CliSettingKind.Sound => Choose(lower, state.Live?.Sounds ?? []),
            CliSettingKind.Hotkey when value.IsNull() => Null,
            CliSettingKind.Hotkey when Shortcut(lower) is { } shortcut => Value(shortcut),
            CliSettingKind.Time when text is not null && Cli.IsClockTime(text) => value,
            CliSettingKind.Folder when value.IsNull() => Null,
            CliSettingKind.Folder when text is not null && IsAbsoluteFolder(text) &&
                CliOutput.Clean(text) == text && context.DownloadDirectory(text) is { } path && CliOutput.Clean(path) == path => Value(path),
            CliSettingKind.Tag when text is { Length: > 0 } && !text.Contains(',') &&
                !text.Any(char.IsWhiteSpace) && CliOutput.Clean(text) == text => value,
            _ => null
        };
    }

    private static bool IsAbsoluteFolder(string path) => path.StartsWith('/') ||
        path.StartsWith("\\\\", StringComparison.Ordinal) ||
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';

    private static string? Shortcut(string? text)
    {
        if (text is null || text.Any(c => !char.IsAscii(c) || char.IsControl(c)) ||
            !Core.Hotkey.TryParse(text, out var shortcut)) return null;
        return Cli.AsciiLower(shortcut.Text).Replace("alt+", "opt+", StringComparison.Ordinal)
            .Replace("win+", "cmd+", StringComparison.Ordinal);
    }
}

internal sealed record CliKey<T>(string Key, CliSettingType Type, string Help, Func<CliContext, JsonElement> Default,
    string Protection, string? Needs, Func<T, JsonElement> Read, Action<T, JsonElement, CliContext>? Write, Action<T, T> Copy)
{
    internal JsonElement Describe(JsonElement value, CliState state, CliContext context) =>
        Value(new { value, @default = Default(context), allowed = Type.Allowed(state), type = Type.Label,
            help = Help, @protected = Protection, writable = Write is not null || Key.StartsWith("system.", StringComparison.Ordinal), needs = Needs });

    internal JsonElement Checked(JsonElement value, CliState state, CliContext context) => Type.Check(value, state, context)
        ?? throw new CliProblem("invalid", $"Invalid value for {Key}. See describe for allowed values.");
}

internal static class CliCatalog
{
    private static CliKey<T> Field<T, V>(string key, CliSettingType type, V initial, string help,
        Func<T, V> read, Action<T, V> set, Func<JsonElement, CliContext, V> decode,
        string protection = "no", string? needs = null, Func<CliContext, V>? defaultValue = null) =>
        new(key, type, help, ctx => Value(defaultValue is null ? initial : defaultValue(ctx)), protection, needs,
            root => Value(read(root)), (root, next, ctx) => set(root, decode(next, ctx)), (root, from) => set(root, read(from)));

    private static CliKey<T> Flag<T>(string key, bool initial, string help, Func<T, bool> read, Action<T, bool> set,
        string protection = "no", string? needs = null) =>
        Field(key, CliSettingType.Flag, initial, help, read, set, (v, _) => v.GetBoolean(), protection, needs);

    private static CliKey<T> Number<T>(string key, int initial, int min, int max, string help, Func<T, int> read, Action<T, int> set,
        string protection = "no") =>
        Field(key, CliSettingType.Number(min, max), initial, help, read, set, (v, _) => v.GetInt32(), protection);

    private static CliKey<T> Choice<T, V>(string key, V initial, string help, Func<T, V> read, Action<T, V> set,
        string protection = "no", string? needs = null) where V : struct, Enum =>
        Field(key, CliSettingType.Choice(Enum.GetValues<V>().Select(Word).ToArray()), initial, help, read, set,
            (v, _) => Json.ParseEnum<V>(v.GetString()) ?? initial, protection, needs);

    private static CliKey<T> Optional<T>(string key, CliSettingType type, string help, Func<T, string?> read, Action<T, string?> set,
        string protection = "no", string? needs = null) =>
        Field(key, type, null, help, read, set, (v, _) => v.GetStringOrNull(), protection, needs);

    internal static readonly IReadOnlyList<CliKey<AppConfig>> Settings =
    [
        Choice<AppConfig, BellOpens>("bellOpens", BellOpens.Panel, "What clicking the bell opens.", c => c.BellOpens, (c, v) => c.BellOpens = v),
        Choice<AppConfig, GroupRows>("groupRows", GroupRows.ClickToExpand, "How rows open in grouped popups.", c => c.GroupRows, (c, v) => c.GroupRows = v),
        .. Enum.GetValues<PopupUrgency>().Select(Style),
        Flag<AppConfig>("quietHours.enabled", true, "Cap sending priority during quiet hours.", c => c.QuietHours.Enabled, (c, v) => c.QuietHours.Enabled = v, "off"),
        Field<AppConfig, string>("quietHours.start", CliSettingType.Time, "20:00", "Start of quiet hours.", c => c.QuietHours.Start, (c, v) => c.QuietHours.Start = v, (v, _) => v.GetString()!, "yes"),
        Field<AppConfig, string>("quietHours.end", CliSettingType.Time, "09:00", "End of quiet hours.", c => c.QuietHours.End, (c, v) => c.QuietHours.End = v, (v, _) => v.GetString()!, "yes"),
        Number<AppConfig>("quietHours.maxPriority", 4, 1, 5, "Maximum sending priority during quiet hours.", c => c.QuietHours.MaxPriority, (c, v) => c.QuietHours.MaxPriority = v, "up"),
        Field<AppConfig, string>("publish.title", CliSettingType.Text("Text. Empty uses this computer's name."), "", "Default title for publishing.",
            c => c.Publish.Title, (c, v) => c.Publish.Title = v, (v, ctx) => v.GetString() is { Length: > 0 } title ? title : ctx.ComputerName,
            defaultValue: ctx => ctx.ComputerName),
        Field<AppConfig, string>("publish.deviceTag", CliSettingType.Tag, "", "Tag that identifies your own messages.",
            c => c.Publish.DeviceTag, (c, v) => c.Publish.DeviceTag = v, (v, ctx) => v.GetString() ?? ctx.DefaultDeviceTag, "yes",
            defaultValue: ctx => ctx.DefaultDeviceTag),
        Optional<AppConfig>("downloadDir", CliSettingType.Folder, "Attachment download folder. Null uses Downloads/NtfyBar.",
            c => c.StoredDownloadDir, (c, v) => c.StoredDownloadDir = v, "yes"),
        new("commands.allowProtected", CliSettingType.Flag, "Whether commands may make protected changes.", _ => Value(false), "yes",
            "Change this in Settings › General.", c => Value(c.Commands.AllowProtected), null, (_, _) => {})
    ];

    private static CliKey<AppConfig> Style(PopupUrgency urgency)
    {
        var name = urgency.Key();
        var initial = urgency.DefaultStyle();
        return new("alertStyles." + name, CliSettingType.Choice(Enum.GetValues<AlertStyle>().Select(Word).ToArray()),
            "Popup style for this priority.", _ => Value(initial), "no", null, c => Value(c.AlertStyleFor(urgency)),
            (c, v, _) =>
            {
                if (Json.ParseEnum<AlertStyle>(v.GetString()) is { } style && style != c.AlertStyleFor(urgency))
                    c.SetAlertStyle(urgency, style == initial ? null : style);
            },
            (c, from) =>
            {
                if (c.AlertStyles.TryGetValue(name, out var previous) &&
                    Json.ParseEnum<AlertStyle>(previous.GetStringOrNull()) is null) return;
                if (from.AlertStyles.TryGetValue(name, out var value) && value.GetStringOrNull() is { } raw &&
                    Json.ParseEnum<AlertStyle>(raw) is not null) c.AlertStyles[name] = value;
                else c.AlertStyles.Remove(name);
            });
    }

    private static readonly (string Key, bool Initial, string Help, string Protection, string? Needs)[] SystemDefinitions =
    [
        ("launchAtLogin", false, "Open NtfyBar at login.", "no", null),
        ("sendToMenu", false, "Show NtfyBar in the Send to menu.", "no", null),
        ("usageData", true, "Share anonymous usage data.", "on", "Only the user can turn this on in Settings › General."),
        ("updateCheck", true, "Check for new versions every day.", "off", null),
        ("updateInstall", false, "Install updates automatically.", "off", null)
    ];

    internal static IEnumerable<CliKey<AppConfig>> System(CliState state)
    {
        foreach (var (key, initial, help, protection, needs) in SystemDefinitions)
        {
            var available = state.Live?.System.Keys.Contains(key, StringComparer.Ordinal)
                ?? state.SystemKeys?.Any(name => name == key) ?? true;
            if (available)
                yield return new("system." + key, CliSettingType.Flag, help, _ => Value(initial), protection, needs,
                    _ => state.Live?.System.GetValueOrDefault(key, Null) ?? Null, null, (_, _) => {});
        }
    }

    private const string ReadNeeded = "Commands must be allowed to read messages for this topic in Settings › Topics.";

    internal static readonly IReadOnlyList<CliKey<TopicConfig>> Topics =
    [
        Field<TopicConfig, string>("label", CliSettingType.Text("Text."), "", "Label shown in the app.",
            t => t.Label, (t, v) => t.Label = v, (v, _) => v.GetString()!, "yes"),
        Flag<TopicConfig>("enabled", true, "Subscribe to this topic.", t => t.Enabled, (t, v) => t.Enabled = v, "off",
            "Turning on a topic that copies, downloads or runs automation is also protected."),
        .. TopicConfig.Priorities.SelectMany(Bands),
        Choice<TopicConfig, PopupLevel>("popup.level", PopupLevel.Floating, "Which windows the popup appears over.", t => t.Popup.Level, (t, v) => t.Popup.Level = v),
        Choice<TopicConfig, PopupPosition>("popup.position", PopupPosition.TopCenter, "Where the popup appears.", t => t.Popup.Position, (t, v) => t.Popup.Position = v),
        Flag<TopicConfig>("popup.showCopy", true, "Show the Copy button.", t => t.Popup.ShowCopy, (t, v) => t.Popup.ShowCopy = v),
        Flag<TopicConfig>("popup.showOpen", true, "Show the Open button.", t => t.Popup.ShowOpen, (t, v) => t.Popup.ShowOpen = v),
        Flag<TopicConfig>("copyToClipboard", false, "Copy message text to the clipboard.", t => t.CopyToClipboard, (t, v) => t.CopyToClipboard = v, "on", ReadNeeded),
        Flag<TopicConfig>("copyAttachment", false, "Copy attachments.", t => t.CopyAttachment, (t, v) => t.CopyAttachment = v, "on", ReadNeeded),
        Flag<TopicConfig>("downloadAttachments", false, "Download attachments.", t => t.DownloadAttachments, (t, v) => t.DownloadAttachments = v, "on", ReadNeeded),
        Optional<TopicConfig>("copyLatestHotkey", CliSettingType.Hotkey, "Shortcut that copies the latest message.", t => t.CopyLatestHotkey, (t, v) => t.CopyLatestHotkey = v, "on", ReadNeeded),
        Flag<TopicConfig>("processMissed", false, "Process missed messages.", t => t.ProcessMissed, (t, v) => t.ProcessMissed = v, "on"),
        Flag<TopicConfig>("inPanel", true, "Include this topic in the panel.", t => t.InPanel, (t, v) => t.InPanel = v),
        Number<TopicConfig>("retention.count", 500, 10, 10000, "How many messages to keep.", t => t.Retention.Count, (t, v) => t.Retention = t.Retention with { Count = v }, "down"),
        Number<TopicConfig>("retention.days", 30, 1, 365, "How many days to keep messages.", t => t.Retention.Days, (t, v) => t.Retention = t.Retention with { Days = v }, "down"),
        Optional<TopicConfig>("runLatestHotkey", CliSettingType.Hotkey, "Shortcut that runs the command on the latest message.", t => t.RunLatestHotkey, (t, v) => t.RunLatestHotkey = v, "yes"),
        Optional<TopicConfig>("sendClipboardHotkey", CliSettingType.Hotkey, "Shortcut that sends the clipboard.", t => t.SendClipboardHotkey, (t, v) => t.SendClipboardHotkey = v, "yes",
            "Set it in Settings › Topics. Commands may clear it with the protected switch.")
    ];

    private static IEnumerable<CliKey<TopicConfig>> Bands(int priority)
    {
        var band = AlertBand.Key(priority);
        var path = "alerts." + band + ".";
        return
        [
            Choice<TopicConfig, AlertShow>(path + "show", AlertShow.Notification, "What to show for this priority.",
                t => t.Band(priority).Show, (t, v) => t.Alerts[band] = t.Band(priority) with { Show = v },
                "off", "Changing to nothing or newly showing a popup with a plugin card is protected."),
            Number<TopicConfig>(path + "timeoutSec", 20, 0, 3600, "Popup timeout in seconds. Zero stays open.",
                t => t.Band(priority).TimeoutSec, (t, v) => t.Alerts[band] = t.Band(priority) with { TimeoutSec = v }),
            Optional<TopicConfig>(path + "sound", CliSettingType.Sound, "Sound to play for this priority.",
                t => t.Band(priority).Sound, (t, v) => t.Alerts[band] = t.Band(priority) with { Sound = v })
        ];
    }

    internal static readonly HashSet<string> StructuralSettings = Settings.Where(k => k.Type.Structured).Select(k => k.Key)
        .Concat(Topics.Where(k => k.Type.Structured).Select(k => k.Key)).ToHashSet(StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, string> NotHere = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["servers"] = "Settings › Servers", ["topics"] = "Settings › Topics", ["pausedUntil"] = "pause and resume",
        ["plugins.disabledIds"] = "plugins on and off", ["plugins.grants"] = "Settings › Plugins › Permissions",
        ["plugins.localFolders"] = "Settings › Plugins › Local folders", ["plugins.marketplaces"] = "Settings › Plugins › Marketplaces",
        ["plugins.installedFrom"] = "Plugin installation records", ["launchAtLogin"] = "Login item backing setting and migration",
        ["didRegisterLoginItem"] = "Login item migration", ["publish.lastTopicId"] = "Publish window remembers the last topic",
        ["publish.hotkey"] = "Migrated to a topic’s send shortcut", ["publish.unplacedHotkey"] = "Pending shortcut migration in the panel",
        ["schemaVersion"] = "Settings file migration", ["topic.id"] = "Topic identity",
        ["topic.serverId"] = "Settings › Topics › Server", ["topic.topic"] = "Settings › Topics › Topic name",
        ["topic.commandsReadFor"] = "Settings › Topics › Command line", ["topic.commandsSendFor"] = "Settings › Topics › Command line",
        ["topic.mutedUntil"] = "topics mute and unmute", ["topic.command"] = "Settings › Topics › Command",
        ["topic.runLatestCommand"] = "Settings › Topics › Run command on latest message",
        ["topic.popup.card"] = "Settings › Topics › Popup card", ["server.id"] = "Server identity",
        ["server.url"] = "Settings › Servers › Address", ["server.auth"] = "Settings › Servers › Sign-in",
        ["server.loginFor"] = "The server origin of the sign-in", ["server.enabled"] = "Legacy server subscription flag",
        ["rule.id"] = "Rule identity", ["rule.name"] = "Settings › Rules › Name", ["rule.enabled"] = "rules on and off",
        ["rule.topicIds"] = "Settings › Rules › Topics", ["rule.matchMode"] = "Settings › Rules › Match",
        ["rule.conditions"] = "Settings › Rules › Conditions", ["rule.actions"] = "Settings › Rules › Actions",
        ["rule.skipTopicDefaults"] = "Settings › Rules › Topic plan"
    };
}
