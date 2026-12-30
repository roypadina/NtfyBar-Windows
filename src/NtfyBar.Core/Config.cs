using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NtfyBar.Core;

/// <summary>
/// <c>config.json</c>: the macOS NtfyBar schema with Windows settings, so knowledge and
/// hand-edited snippets transfer. Secrets are plain text in memory; <see cref="ConfigStore"/>
/// stores them as <c>dpapi:&lt;base64&gt;</c> on disk.
/// </summary>
public sealed class AppConfig : ExtensibleConfig
{
    public AppConfig() : this([new ServerConfig()], new PublishSettings()) { }

    private AppConfig(List<ServerConfig> servers, PublishSettings publish) => (Servers, Publish) = (servers, publish);

    public List<ServerConfig> Servers { get; set; }
    public List<TopicConfig> Topics { get; set; } = [];
    public PublishSettings Publish { get; set; }
    /// <summary>Where received files go. Default <c>%USERPROFILE%\Downloads\NtfyBar</c>.</summary>
    [JsonIgnore]
    public string DownloadDir
    {
        get => StoredDownloadDir ?? DefaultDownloadDir;
        set => StoredDownloadDir = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [JsonInclude, JsonPropertyName("downloadDir")]
    internal string? StoredDownloadDir { get; set; }
    /// <summary>Off until the user turns it on. A file without the key is from someone who had it on.</summary>
    public bool LaunchAtLogin { get; set; }
    public bool DidRegisterLoginItem { get; set; }
    public QuietHours QuietHours { get; set; } = new();
    public PluginSettings Plugins { get; set; } = new();
    public CommandLineSettings Commands { get; set; } = new();
    public Dictionary<string, JsonElement> AlertStyles { get; set; } = [];
    public GroupRows GroupRows { get; set; }
    public BellOpens BellOpens { get; set; }
    public int SchemaVersion { get; set; } = 2;

    public AlertStyle AlertStyleFor(PopupUrgency urgency)
    {
        var style = AlertStyles.GetValueOrDefault(urgency.Key());
        return (style.ValueKind == JsonValueKind.String ? Json.ParseEnum<AlertStyle>(style.GetString()) : null) ?? urgency.DefaultStyle();
    }

    public void SetAlertStyle(PopupUrgency urgency, AlertStyle? style)
    {
        if (style is { } value) AlertStyles[urgency.Key()] = JsonSerializer.SerializeToElement(value, Json.ConfigOptions);
        else AlertStyles.Remove(urgency.Key());
    }

    public BellOpens OpenBell(bool secondary) => !secondary ? BellOpens
        : BellOpens == BellOpens.Panel ? BellOpens.Menu : BellOpens.Panel;
    /// <summary>No notifications until then, for every topic; <see cref="MuteTime.Always"/> = until resumed. Copying and saving go on.</summary>
    public DateTimeOffset? PausedUntil { get; set; }

    public bool IsPaused(DateTimeOffset now) => PausedUntil > now;

    public static string DefaultDownloadDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "NtfyBar");

    public ServerConfig? Server(Guid id) => Servers.FirstOrDefault(s => s.Id == id);
    public TopicConfig? Topic(Guid id) => Topics.FirstOrDefault(t => t.Id == id);

    public string? CommandIdentity(TopicConfig topic) =>
        TopicConfig.IsValidTopicName(topic.Topic) && Server(topic.ServerId)?.CommandAddress is { } address
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address + "\n" + topic.Topic))) : null;

    public bool CommandsMayRead(TopicConfig topic) =>
        topic.CommandsReadFor is { } identity && identity == CommandIdentity(topic);

    public bool CommandsMaySend(TopicConfig topic) =>
        topic.CommandsSendFor is { } identity && identity == CommandIdentity(topic);

    internal AppConfig CopyForCli()
    {
        var copy = (AppConfig)MemberwiseClone();
        copy.Servers = [.. Servers];
        copy.Topics = [.. Topics];
        copy.QuietHours = QuietHours.CopyForCli();
        copy.Publish = Publish.CopyForCli();
        copy.Plugins = Plugins.CopyForCli();
        copy.AlertStyles = new(AlertStyles, StringComparer.Ordinal);
        return copy;
    }

    internal TopicConfig? EnabledTarget(Guid id) => Topic(id) is { Enabled: true } topic && TopicConfig.IsValidTopicName(topic.Topic)
        && Server(topic.ServerId) is { BaseUri: not null } server && server.Extra?.GetValueOrDefault("enabled").ValueKind != JsonValueKind.False
        ? topic : null;

    /// <summary>Deep copy for editing (Settings form): change the copy, then pass it to <see cref="Engine.UpdateConfig"/>.</summary>
    public AppConfig Clone() => FromJson(JsonSerializer.SerializeToElement(this, Json.ConfigOptions));

    /// <summary>The topics that are on and have this label or name.</summary>
    public IReadOnlyList<TopicConfig> TopicsCalled(string name) =>
        [.. Topics.Where(t => t.Enabled && (t.Topic == name || t.DisplayLabel.Equals(name, StringComparison.CurrentCultureIgnoreCase)))];

    /// <summary>The topic Publish starts with: the one of the last send while it is on, else the only one that is on.</summary>
    [JsonIgnore]
    public TopicConfig? SendTopic => Publish.LastTopicId is { } id && Topic(id) is { Enabled: true } last ? last
        : Topics.Where(t => t.Enabled).Take(2).ToArray() is [var only] ? only : null;

    public static AppConfig FromJson(JsonElement o)
    {
        var dir = o.Get("downloadDir", "");
        var servers = o.ReadObjectList("servers", s =>
        {
            s.CheckId("id");
            return ServerConfig.FromJson(s);
        }, []);
        var topics = o.ReadObjectList("topics", t =>
        {
            t.CheckId("id");
            t.CheckId("serverId");
            if (t.Field("id").ValueKind == JsonValueKind.Undefined && t.Field("topic").ValueKind == JsonValueKind.Undefined
                && t.Field("label").ValueKind == JsonValueKind.Undefined) throw new JsonException("A topic entry needs an id, name or label");
            return TopicConfig.FromJson(t);
        }, []);
        if (servers.Select(s => s.Id).Distinct().Count() != servers.Count || topics.Select(t => t.Id).Distinct().Count() != topics.Count)
            throw new JsonException("Server and topic ids must be unique");
        return new AppConfig(servers, PublishSettings.FromJson(o.Field("publish")))
        {
            Topics = topics,
            DownloadDir = dir,
            LaunchAtLogin = o.Get("launchAtLogin", true),
            DidRegisterLoginItem = o.Get("didRegisterLoginItem", false),
            QuietHours = QuietHours.FromJson(o.Field("quietHours")),
            Plugins = PluginSettings.FromJson(o.Field("plugins")),
            Commands = CommandLineSettings.FromJson(o.Field("commands")),
            AlertStyles = o.ReadMap("alertStyles", v => v.Clone()),
            GroupRows = o.GetEnum("groupRows", GroupRows.ClickToExpand),
            BellOpens = o.GetEnum("bellOpens", BellOpens.Panel),
            SchemaVersion = o.Get("schemaVersion", 1),
            Extra = o.Unknown("servers", "topics", "publish", "downloadDir", "launchAtLogin", "didRegisterLoginItem",
                "quietHours", "plugins", "commands", "alertStyles", "groupRows", "bellOpens", "schemaVersion", "pausedUntil"),
            PausedUntil = o.Get<DateTimeOffset?>("pausedUntil", null),
        };
    }
}

public sealed class ServerConfig : ExtensibleConfig
{
    public ServerConfig() : this(Guid.NewGuid()) { }
    internal ServerConfig(Guid id) => Id = id;
    public Guid Id { get; set; }
    public string Url { get; set; } = "https://ntfy.sh";
    public ServerAuth Auth { get; set; } = new();

    /// <summary>
    /// Base URL without a trailing slash, or null when invalid: http/https with a host, and no
    /// user info, query or fragment (they would leak into or break every request built on it).
    /// </summary>
    [JsonIgnore]
    public Uri? BaseUri => ValidatedUri(Url);

    /// <summary>Address spelling used for CLI permissions and history identity.</summary>
    [JsonIgnore]
    public string? CommandAddress => CommandAddressFor(Url);

    internal static string? CommandAddressFor(string text)
    {
        // Uri's normalized spelling adds a slash and drops an explicit default port.
        // Keep the spelling Foundation used to bind existing command permissions.
        var trimmed = text.Trim().TrimEnd('/');
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0 || ValidatedUri(trimmed) is not { } uri) return null;
        var authorityStart = schemeEnd + 3;
        var pathStart = trimmed.IndexOf('/', authorityStart);
        if (pathStart < 0) pathStart = trimmed.Length;
        var authority = trimmed[authorityStart..pathStart];
        if (authority.Length == 0 || authority.Any(c => c is '@' or '?' or '#' or '\\' || char.IsWhiteSpace(c))) return null;
        var host = authority;
        var colon = authority.IndexOf(':');
        if (!authority.StartsWith('[') && colon >= 0) host = authority[..colon];
        if (host.Any(c => !char.IsAscii(c))) authority = uri.IdnHost + authority[host.Length..];
        var path = new StringBuilder();
        var raw = trimmed.AsSpan(pathStart);
        for (var i = 0; i < raw.Length;)
        {
            if (Rune.DecodeFromUtf16(raw[i..], out var scalar, out var consumed) != System.Buffers.OperationStatus.Done) return null;
            var c = scalar.Value;
            if (c < 128 && (char.IsAsciiLetterOrDigit((char)c) || "-._~!$&'()*+,;=:@/".Contains((char)c)
                || c == '%' && i + 2 < raw.Length && char.IsAsciiHexDigit(raw[i + 1]) && char.IsAsciiHexDigit(raw[i + 2])))
                path.Append((char)c);
            else
                path.Append(Uri.EscapeDataString(scalar.ToString()));
            i += consumed;
        }
        return trimmed[..authorityStart] + authority + path;
    }

    public static Uri? ValidatedUri(string? text)
    {
        var trimmed = (text ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return null;
        if (u.Host.Length == 0 || u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        return u;
    }

    internal ServerConfig CopyForCli() => (ServerConfig)MemberwiseClone();

    public static ServerConfig FromJson(JsonElement o) => new(o.Get<Guid?>("id", null) ?? Guid.NewGuid())
    {
        Url = o.Get("url", ""),
        Auth = ServerAuth.FromJson(o.Field("auth")),
        Extra = o.Unknown("id", "url", "auth"),
    };
}

public static class AuthTypes
{
    public const string None = "none", Basic = "basic", Token = "token";
}

/// <summary><c>{type:"none"}</c>, <c>{type:"basic",user,pass}</c> or <c>{type:"token",token}</c>.</summary>
public sealed class ServerAuth : ExtensibleConfig
{
    /// <summary>One of <see cref="AuthTypes"/>.</summary>
    public string Type { get; set; } = AuthTypes.None;
    public string? User { get; set; }
    public string? Pass { get; set; }
    public string? Token { get; set; }

    public static ServerAuth WithBasic(string user, string pass) => new() { Type = AuthTypes.Basic, User = user, Pass = pass };
    public static ServerAuth WithToken(string token) => new() { Type = AuthTypes.Token, Token = token };

    /// <summary>Value for the <c>Authorization</c> header, null when the server needs none.</summary>
    [JsonIgnore]
    public string? HeaderValue => Type switch
    {
        AuthTypes.Basic => string.IsNullOrEmpty(Pass) ? null : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Pass}")),
        AuthTypes.Token => string.IsNullOrEmpty(Token) ? null : "Bearer " + Token,
        _ => null,
    };

    public static ServerAuth FromJson(JsonElement o)
    {
        var auth = o.Get("type", AuthTypes.None) switch
        {
            AuthTypes.Basic => WithBasic(o.Get("user", ""), o.Get("pass", "")),
            AuthTypes.Token => WithToken(o.Get("token", "")),
            _ => new ServerAuth(),
        };
        auth.Extra = o.Unknown("type", "user", "pass", "token");
        return auth;
    }
}

public sealed partial class TopicConfig : ExtensibleConfig
{
    public TopicConfig() : this(Guid.NewGuid()) { }
    internal TopicConfig(Guid id) => Id = id;
    public Guid Id { get; set; }
    public Guid ServerId { get; set; }
    /// <summary>The raw topic name: a capability. Never log it.</summary>
    public string Topic { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    [JsonIgnore]
    public Dictionary<string, AlertBand> Alerts { get; set; } = AlertBand.Expand(true, new PopupSettings { StickyForUrgent = false }, null);
    private Dictionary<string, JsonElement> UnrecognizedAlerts { get; init; } = [];

    [JsonInclude, JsonPropertyName("alerts")]
    internal Dictionary<string, JsonElement> SerializedAlerts
    {
        get
        {
            var alerts = new Dictionary<string, JsonElement>(UnrecognizedAlerts);
            foreach (var (priority, band) in Alerts)
                alerts[priority] = JsonSerializer.SerializeToElement(band, Json.ConfigOptions);
            return alerts;
        }
    }

    public PopupStyle Popup { get; set; } = new();
    public CommandSettings? Command { get; set; }
    public Retention Retention { get; set; } = new();
    public string? CopyLatestHotkey { get; set; }
    public string? RunLatestHotkey { get; set; }
    public string? SendClipboardHotkey { get; set; }
    public string? RunLatestCommand { get; set; }
    public string? CommandsReadFor { get; set; }
    public string? CommandsSendFor { get; set; }
    public bool InPanel { get; set; } = true;

    // Compatibility for the old Settings form. The five alert bands own the state.
    [JsonIgnore]
    public bool Notify
    {
        get => NotifiesSomewhere;
        set
        {
            foreach (var priority in Priorities)
            {
                var band = Band(priority);
                Alerts[AlertBand.Key(priority)] = band with { Show = (value, band.ShowsPopup) switch
                {
                    (true, true) => AlertShow.Both,
                    (true, false) => AlertShow.Notification,
                    (false, true) => AlertShow.Popup,
                    _ => AlertShow.Nothing,
                } };
            }
        }
    }

    public static IReadOnlyList<int> Priorities { get; } = Array.AsReadOnly(new[] { 5, 4, 3, 2, 1 });
    public AlertBand Band(int priority) => Alerts.GetValueOrDefault(AlertBand.Key(Math.Clamp(priority, 1, 5))) ?? new();
    [JsonIgnore]
    public bool NotifiesSomewhere => Priorities.Any(p => Band(p).ShowsNotification);
    [JsonIgnore]
    public bool PopsUpSomewhere => Priorities.Any(p => Band(p).ShowsPopup);
    [JsonIgnore]
    public (PlanShape Shape, int? MinPriority) Plan
    {
        get
        {
            var bands = Enumerable.Range(1, 5).Select(p => Band(p).Effective).ToArray();
            if (bands.All(b => b == bands[0])) return (PlanShape.Same, null);
            foreach (var threshold in new[] { 4, 5 })
                if (bands.Take(threshold - 1).All(b => b == bands[0]) && bands.Skip(threshold - 1).All(b => b == bands[4]))
                    return (PlanShape.Important, threshold);
            return (PlanShape.Custom, null);
        }
    }

    public enum PlanShape { Same, Important, Custom }
    public bool CopyToClipboard { get; set; }
    public bool DownloadAttachments { get; set; }
    public bool CopyAttachment { get; set; }
    /// <summary>Catch-up messages (older than the freshness window) act like live ones.</summary>
    public bool ProcessMissed { get; set; }
    /// <summary>No notifications from this topic until then; copying and saving go on.</summary>
    public DateTimeOffset? MutedUntil { get; set; }

    public bool IsMuted(DateTimeOffset now) => MutedUntil > now;

    public TopicConfig Copy() => FromJson(JsonSerializer.SerializeToElement(this, Json.ConfigOptions));

    internal TopicConfig CopyForCli()
    {
        var copy = (TopicConfig)MemberwiseClone();
        copy.Alerts = new(Alerts, StringComparer.Ordinal);
        copy.Popup = Popup.CopyForCli();
        return copy;
    }

    [JsonIgnore]
    public string DisplayLabel => Label.Length == 0 ? "Untitled topic" : Label;

    /// <summary>ntfy topic names: a comma would subscribe a second topic, <c>/</c> or <c>?</c> would inject into the URL.</summary>
    public static bool IsValidTopicName(string? name) => name is not null && TopicName().IsMatch(name);

    /// <summary>A name nobody can guess: on a public server the name is all that protects a topic.</summary>
    public static string RandomName() => "ntfybar-" + System.Security.Cryptography.RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789", 20);

    [GeneratedRegex("\\A[-_A-Za-z0-9]{1,64}\\z")]
    private static partial Regex TopicName();

    public static TopicConfig FromJson(JsonElement o)
    {
        var popup = o.Field("popup");
        var alerts = o.Field("alerts");
        if (alerts.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object)
            || alerts.ObjectFields().Any(p => p.Name is "1" or "2" or "3" or "4" or "5" && p.Value.ValueKind != JsonValueKind.Object))
            throw new JsonException("The priority alert bands must be objects");
        var bands = alerts.ValueKind == JsonValueKind.Undefined
            ? AlertBand.Expand(o.Get("notify", true), PopupSettings.FromJson(popup), o.Get<string?>("soundOverride", null))
            : alerts.ObjectMap(AlertBand.FromJson);
        var unrecognized = new Dictionary<string, JsonElement>();
        foreach (var property in alerts.ObjectFields())
            if (property.Name is not ("1" or "2" or "3" or "4" or "5"))
            {
                unrecognized[property.Name] = property.Value.Clone();
                bands.Remove(property.Name);
            }
        foreach (var priority in Priorities) bands.TryAdd(AlertBand.Key(priority), new());
        return new TopicConfig(o.Get<Guid?>("id", null) ?? Guid.NewGuid())
        {
            ServerId = o.Get("serverId", Guid.Empty),
            Topic = o.Get("topic", ""),
            Label = o.Get("label", ""),
            Enabled = o.Get("enabled", true),
            Alerts = bands, UnrecognizedAlerts = unrecognized, Popup = PopupStyle.FromJson(popup),
            Command = o.Field("command").ValueKind == JsonValueKind.Object ? CommandSettings.FromJson(o.Field("command")) : null,
            Retention = Retention.FromJson(o.Field("retention")),
            InPanel = o.Get("inPanel", true),
            CopyLatestHotkey = o.Get<string?>("copyLatestHotkey", null),
            RunLatestHotkey = o.Get<string?>("runLatestHotkey", null),
            SendClipboardHotkey = o.Get<string?>("sendClipboardHotkey", null),
            RunLatestCommand = o.Get<string?>("runLatestCommand", null),
            CommandsReadFor = o.Get<string?>("commandsReadFor", null),
            CommandsSendFor = o.Get<string?>("commandsSendFor", null),
            Extra = o.Unknown("id", "serverId", "topic", "label", "enabled", "alerts", "popup", "command", "retention", "inPanel",
                "copyLatestHotkey", "runLatestHotkey", "sendClipboardHotkey", "runLatestCommand", "copyToClipboard",
                "downloadAttachments", "copyAttachment", "processMissed", "mutedUntil", "notify", "soundOverride",
                "commandsReadFor", "commandsSendFor"),
            CopyToClipboard = o.Get("copyToClipboard", false),
            DownloadAttachments = o.Get("downloadAttachments", false),
            CopyAttachment = o.Get("copyAttachment", false),
            ProcessMissed = o.Get("processMissed", false),
            MutedUntil = o.Get<DateTimeOffset?>("mutedUntil", null),
        };
    }
}

public sealed class PublishSettings : ExtensibleConfig
{
    /// <summary>Sender id, always the first tag of everything this app publishes.</summary>
    public string DeviceTag { get; set; } = "ntfybar-win";
    /// <summary>Default title of published messages (the device name).</summary>
    public string Title { get; set; } = Environment.MachineName;
    public Guid? LastTopicId { get; set; }
    /// <summary>From test versions: a shortcut that sent the clipboard to the last topic. <see cref="Migration.MoveSendShortcut"/> gives it to that topic.</summary>
    public string? Hotkey { get; set; }
    /// <summary>That shortcut when no topic could take it. The panel says so until the user answers.</summary>
    public string? UnplacedHotkey { get; set; }

    internal PublishSettings CopyForCli() => (PublishSettings)MemberwiseClone();

    public static PublishSettings FromJson(JsonElement o)
    {
        var d = new PublishSettings();
        return new PublishSettings
        {
            DeviceTag = o.Get("deviceTag", d.DeviceTag),
            Title = o.Get("title", d.Title),
            LastTopicId = o.Get<Guid?>("lastTopicId", null),
            Hotkey = o.Get<string?>("hotkey", null),
            UnplacedHotkey = o.Get<string?>("unplacedHotkey", null),
            Extra = o.Unknown("deviceTag", "title", "lastTopicId", "hotkey", "unplacedHotkey"),
        };
    }
}
