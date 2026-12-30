using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public abstract class ExtensibleConfig
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class CommandLineSettings : ExtensibleConfig
{
    public bool AllowProtected { get; set; }

    internal static CommandLineSettings FromJson(JsonElement o) => new()
    {
        AllowProtected = o.Get("allowProtected", false), Extra = o.Unknown("allowProtected"),
    };
}

public enum AlertShow { Nothing, Notification, Popup, Both }
public enum PopupLevel { Floating, OverFullScreen }
public enum PopupPosition { TopCenter, TopRight }
public enum AlertStyle { Hairline, Capsule, Island, Thread }
public enum GroupRows { ClickToExpand, AlwaysExpanded }
public enum BellOpens { Panel, Menu }

public sealed record AlertBand(AlertShow Show = AlertShow.Notification, int TimeoutSec = 20, string? Sound = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
    [JsonIgnore]
    public bool ShowsNotification => Show is AlertShow.Notification or AlertShow.Both;
    [JsonIgnore]
    public bool ShowsPopup => Show is AlertShow.Popup or AlertShow.Both;
    [JsonIgnore]
    public AlertBand Effective => new(Show, ShowsPopup ? TimeoutSec : 0, Sound);

    internal static AlertBand FromJson(JsonElement o) => new(
        o.GetEnum("show", AlertShow.Notification), Math.Max(0, o.Get("timeoutSec", 20)),
        EmptyToNull(o.Get<string?>("sound", null))) { Extra = o.Unknown("show", "timeoutSec", "sound") };

    public static Dictionary<string, AlertBand> Expand(bool notify, PopupSettings popup, string? soundOverride)
    {
        var show = (notify, popup.Enabled) switch
        {
            (true, true) => AlertShow.Both,
            (true, false) => AlertShow.Notification,
            (false, true) => AlertShow.Popup,
            _ => AlertShow.Nothing,
        };
        return Enumerable.Range(1, 5).ToDictionary(Key, p => new AlertBand(show,
            p == 5 && popup.StickyForUrgent ? 0 : popup.TimeoutSec,
            EmptyToNull(soundOverride ?? (popup.Enabled ? popup.SoundByPriority.GetValueOrDefault(Key(p)) : null))));
    }

    internal static string Key(int priority) => priority.ToString(CultureInfo.InvariantCulture);
    internal static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

public sealed record PopupSettings
{
    public const PopupPosition DefaultPosition = PopupPosition.TopRight;

    public bool Enabled { get; set; }
    public int TimeoutSec { get; set; } = 20;
    public bool StickyForUrgent { get; set; } = true;
    public PopupLevel Level { get; set; }
    public PopupPosition Position { get; set; } = DefaultPosition;
    public Dictionary<string, string> SoundByPriority { get; set; } = DefaultSounds();
    public bool ShowCopy { get; set; } = true;
    public bool ShowOpen { get; set; } = true;

    private static Dictionary<string, string> DefaultSounds() => new() { ["5"] = "SystemHand", ["4"] = "SystemExclamation" };

    internal static PopupSettings FromJson(JsonElement o) => new()
    {
        Enabled = o.Get("enabled", false), TimeoutSec = Math.Max(0, o.Get("timeoutSec", 20)),
        StickyForUrgent = o.Get("stickyForUrgent", true), Level = o.GetEnum("level", PopupLevel.Floating),
        Position = o.GetEnum("position", PopupPosition.TopCenter), SoundByPriority = o.Get("soundByPriority", DefaultSounds()),
        ShowCopy = o.Get("showCopy", true), ShowOpen = o.Get("showOpen", true),
    };
}

public sealed class PopupStyle : ExtensibleConfig
{
    public PopupLevel Level { get; set; }
    public PopupPosition Position { get; set; }
    public bool ShowCopy { get; set; } = true;
    public bool ShowOpen { get; set; } = true;
    public PluginCard? Card { get; set; }

    internal PopupStyle CopyForCli() => (PopupStyle)MemberwiseClone();

    /// <summary>The Windows default when creating a topic. Legacy records without a position still decode at the top.</summary>
    public static PopupStyle ForNewTopic() => new() { Position = PopupSettings.DefaultPosition };

    public PopupSettings Settings(int timeoutSec) => new()
    {
        Enabled = true, TimeoutSec = timeoutSec, StickyForUrgent = false, Level = Level, Position = Position,
        ShowCopy = ShowCopy, ShowOpen = ShowOpen, SoundByPriority = [],
    };

    internal static PopupStyle FromJson(JsonElement o) => new()
    {
        Level = o.GetEnum("level", PopupLevel.Floating), Position = o.GetEnum("position", PopupPosition.TopCenter),
        ShowCopy = o.Get("showCopy", true), ShowOpen = o.Get("showOpen", true),
        Card = o.Field("card").ValueKind == JsonValueKind.Object ? PluginCard.FromJson(o.Field("card")) : null,
        Extra = o.Unknown("level", "position", "showCopy", "showOpen", "card", "enabled", "timeoutSec", "stickyForUrgent", "soundByPriority"),
    };
}

public sealed class PluginCard : ExtensibleConfig
{
    public string ProviderId { get; set; } = "";
    public Dictionary<string, JsonElement> Params { get; set; } = [];
    internal static PluginCard FromJson(JsonElement o) => new()
    {
        ProviderId = o.Get("providerId", ""), Params = o.Get<Dictionary<string, JsonElement>>("params", []),
        Extra = o.Unknown("providerId", "params"),
    };
}

public sealed record CommandSettings(string Command = "", int TimeoutSec = 30, bool NotifyOnFailure = true)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
    internal static CommandSettings FromJson(JsonElement o) => new(o.Get("command", ""),
        Math.Max(1, o.Get("timeoutSec", 30)), o.Get("notifyOnFailure", true))
        { Extra = o.Unknown("command", "timeoutSec", "notifyOnFailure") };
}

public sealed record Retention(int Count = 500, int Days = 30)
{
    // shortcut: at most 10,000 retained messages per topic in the in-memory history.
    public const int MaxCount = 10_000;
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
    internal static Retention FromJson(JsonElement o) => new(Math.Clamp(o.Get("count", 500), 1, MaxCount),
        Math.Max(1, o.Get("days", 30))) { Extra = o.Unknown("count", "days") };
}

public sealed class QuietHours : ExtensibleConfig
{
    public bool Enabled { get; set; } = true;
    public string Start { get; set; } = "20:00";
    public string End { get; set; } = "09:00";
    public int MaxPriority { get; set; } = 4;

    internal QuietHours CopyForCli() => (QuietHours)MemberwiseClone();

    public int Cap(int priority, DateTimeOffset at, TimeZoneInfo? zone = null) =>
        Enabled && Contains(at, zone) ? Math.Min(priority, Math.Clamp(MaxPriority, 1, 5)) : priority;

    public bool Contains(DateTimeOffset date, TimeZoneInfo? zone = null)
    {
        if (!Minutes(Start, out var start) || !Minutes(End, out var end) || start == end) return false;
        var local = TimeZoneInfo.ConvertTime(date, zone ?? TimeZoneInfo.Local);
        var minute = local.Hour * 60 + local.Minute;
        return start < end ? minute >= start && minute < end : minute >= start || minute < end;
    }

    public static bool IsValidTime(string value) => Minutes(value, out _);

    private static bool Minutes(string value, out int minutes)
    {
        minutes = 0;
        var parts = value.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minute)
            || hour is < 0 or > 23 || minute is < 0 or > 59) return false;
        minutes = hour * 60 + minute;
        return true;
    }

    internal static QuietHours FromJson(JsonElement o) => new()
    {
        Enabled = o.Get("enabled", true), Start = o.Get("start", "20:00"), End = o.Get("end", "09:00"),
        MaxPriority = Math.Clamp(o.Get("maxPriority", 4), 1, 5), Extra = o.Unknown("enabled", "start", "end", "maxPriority"),
    };
}

public sealed class PluginGrant : ExtensibleConfig
{
    public List<string> Permissions { get; set; } = [];
    public List<string> Consented { get; set; } = [];
    public string Source { get; set; } = "";

    internal static PluginGrant FromJson(JsonElement o)
    {
        var permissions = o.ReadStrings("permissions", []);
        return new PluginGrant
        {
            Permissions = permissions, Consented = o.ReadStrings("consented", [.. permissions]),
            Source = o.Get("source", ""), Extra = o.Unknown("permissions", "consented", "source"),
        };
    }
}

public sealed class PluginSettings : ExtensibleConfig
{
    public const string OfficialMarketplace = "https://raw.githubusercontent.com/roypadina/NtfyBar-Plugins/main/marketplace.json";
    public List<string> DisabledIds { get; set; } = [];
    public Dictionary<string, PluginGrant> Grants { get; set; } = [];
    public List<string> LocalFolders { get; set; } = [];
    public List<string> Marketplaces { get; set; } = [OfficialMarketplace];
    public Dictionary<string, string> InstalledFrom { get; set; } = [];

    internal PluginSettings CopyForCli()
    {
        var copy = (PluginSettings)MemberwiseClone();
        copy.DisabledIds = [.. DisabledIds];
        return copy;
    }

    internal static PluginSettings FromJson(JsonElement o) => new()
    {
        DisabledIds = o.ReadStrings("disabledIds", []),
        Grants = o.ReadMap("grants", value => value.ValueKind == JsonValueKind.Object
            ? PluginGrant.FromJson(value) : throw new JsonException("A plugin grant must be an object")),
        LocalFolders = o.ReadStrings("localFolders", []), Marketplaces = o.ReadStrings("marketplaces", [OfficialMarketplace]),
        InstalledFrom = o.ReadMap("installedFrom", value => value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new JsonException("A plugin source must be a string")),
        Extra = o.Unknown("disabledIds", "grants", "localFolders", "marketplaces", "installedFrom"),
    };
}
