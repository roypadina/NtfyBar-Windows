using System.Text.Json;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public sealed record CliAnswer([property: JsonPropertyName("out")] string Out = "",
    [property: JsonPropertyName("err")] string Err = "", [property: JsonPropertyName("exit")] int Exit = 0)
{
    [JsonPropertyName("v")]
    public int V => 1;
}

public sealed record CliTopicFacts(int Unread = 0, int Total = 0, DateTimeOffset? LastAt = null);

public sealed record CliStep(ProviderDescriptor Descriptor, bool Available = true, IReadOnlySet<string>? Required = null);

public sealed record CliPlugin(string Id, PluginManifest? Manifest, string Source, PluginState State, IReadOnlyList<string> Errors);

public sealed record CliLive
{
    public IReadOnlyDictionary<Guid, StreamState> Streams { get; init; } = new Dictionary<Guid, StreamState>();
    public IReadOnlyDictionary<Guid, CliTopicFacts> Topics { get; init; } = new Dictionary<Guid, CliTopicFacts>();
    public IReadOnlyList<CliPlugin> Plugins { get; init; } = [];
    public IReadOnlyList<CliStep> Steps { get; init; } = [];
    public Dictionary<string, JsonElement> System { get; init; } = new(StringComparer.Ordinal);
    public IReadOnlyList<string> Sounds { get; init; } = [];
    public IReadOnlySet<Guid> DirtyTopics { get; init; } = new HashSet<Guid>();
    public IReadOnlySet<Guid> DirtyServers { get; init; } = new HashSet<Guid>();
    public IReadOnlySet<Guid> DirtyRules { get; init; } = new HashSet<Guid>();
}

/// <summary>A configuration snapshot. The host holds it stable while the core reads it.</summary>
public sealed record CliState
{
    public CliState(AppConfig Config, IReadOnlyList<Rule>? Rules = null, CliLive? Live = null, DateTimeOffset? SavedAt = null,
        string Version = "", string? Directory = null, IReadOnlySet<Guid>? UnreadableSignIns = null,
        IReadOnlySet<string>? SystemKeys = null)
    {
        this.Config = Config;
        this.Rules = Rules ?? [];
        this.Live = Live;
        this.SavedAt = SavedAt;
        this.Version = Version;
        this.Directory = Directory;
        this.UnreadableSignIns = UnreadableSignIns ?? new HashSet<Guid>();
        this.SystemKeys = SystemKeys;
    }

    public AppConfig Config { get; init; }
    public IReadOnlyList<Rule> Rules { get; init; }
    public CliLive? Live { get; init; }
    public DateTimeOffset? SavedAt { get; init; }
    public string Version { get; init; }
    public string? Directory { get; init; }
    public IReadOnlySet<Guid> UnreadableSignIns { get; init; }
    /// <summary>System settings supported by the host when closed. The live values provide the keys while running.</summary>
    public IReadOnlySet<string>? SystemKeys { get; init; }
    private IReadOnlyList<string> UnreadableSignInWords { get; init; } = [];

    public static CliState Saved(string directory, string version = "", IReadOnlySet<string>? systemKeys = null)
    {
        var configPath = Path.Combine(directory, "config.json");
        var configJson = SavedJson(configPath);
        var config = Decode("config.json", () => AppConfig.FromJson(configJson));
        var savedAt = configJson.ValueKind == JsonValueKind.Undefined ? (DateTimeOffset?)null
            : Decode("config.json", () => new DateTimeOffset(File.GetLastWriteTimeUtc(configPath)));
        var rules = Decode("rules.json", () => RulesFile.FromJson(SavedJson(Path.Combine(directory, "rules.json"))).Rules);
        var state = new CliState(config, rules, SavedAt: savedAt, Version: version, Directory: directory, SystemKeys: systemKeys);
        return configJson.ValueKind == JsonValueKind.Object ? state.InspectSignIns(configJson) : state;
    }

    private static JsonElement SavedJson(string path)
    {
        return Decode(Path.GetFileName(path), () =>
        {
            if (ConfigStore.ReadSettingsBytes(path) is not { } bytes) return default;
            using var doc = ConfigStore.ParseSettings(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            return doc.RootElement.Clone();
        });
    }

    private static T Decode<T>(string file, Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw new CliProblem("failed", $"{file} can't be read.");
        }
    }

    /// <summary>Inspect the same bytes the host decoded. Pass decoded credentials in Config for a live transaction.</summary>
    public CliState InspectSignIns(byte[] configData) => Decode("config.json", () =>
    {
        using var doc = ConfigStore.ParseSettings(configData);
        return InspectSignIns(doc.RootElement);
    });

    private CliState InspectSignIns(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) throw new CliProblem("failed", "config.json can't be read.");
        var ids = UnreadableSignIns.ToHashSet();
        var words = UnreadableSignInWords.ToList();
        if (raw.Field("servers").ValueKind != JsonValueKind.Array) return this;
        foreach (var (stored, server) in raw.Field("servers").EnumerateArray().Zip(Config.Servers))
        {
            var auth = stored.Field("auth");
            var pass = auth.Field("pass").GetStringOrNull();
            var token = auth.Field("token").GetStringOrNull();
            bool ValidSecret(string? value, string? decoded) => value is not null &&
                (!value.StartsWith(ConfigStore.SecretPrefix, StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(decoded) && decoded != value));
            var valid = auth.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || auth.Field("type").GetStringOrNull() switch
            {
                AuthTypes.None => true,
                AuthTypes.Basic => auth.Field("user").ValueKind == JsonValueKind.String && ValidSecret(pass, server.Auth.Pass),
                AuthTypes.Token => ValidSecret(token, server.Auth.Token),
                _ => false
            };
            if (valid) continue;
            ids.Add(server.Id);
            if (pass is not null) words.Add(pass);
            if (token is not null) words.Add(token);
        }
        return this with { UnreadableSignIns = ids, UnreadableSignInWords = words };
    }

    internal CliRedactor Redactor(AppConfig? after = null) =>
        new(after is null ? [Config] : [Config, after], UnreadableSignInWords);
}

public sealed record CliContext(DateTimeOffset Now, TimeZoneInfo TimeZone, Func<Guid> NewId, Func<string> RandomTopicName,
    Func<string, bool> FolderExists, string ComputerName = "Windows", string DefaultDeviceTag = "ntfybar-win");

public abstract record CliOutcome
{
    private CliOutcome() { }
    public sealed record Answer(CliAnswer Value) : CliOutcome;
    public sealed record SaveConfig(AppConfig Config, CliAnswer Reply) : CliOutcome;
    /// <summary>The host replaces Rules in its existing RulesFile for the transaction.</summary>
    public sealed record SaveRules(IReadOnlyList<Rule> Rules, CliAnswer Reply) : CliOutcome;
    public sealed record System(string Key, JsonElement Value, CliAnswer Reply) : CliOutcome;
    public sealed record Work(CliWork Value) : CliOutcome;
}

public abstract record CliWork
{
    private CliWork() { }
    public sealed record Test(ServerConfig Server) : CliWork;
    public sealed record Send(CliSend Request) : CliWork;
    public sealed record Compose(CliSend Request) : CliWork;
    public sealed record Messages(CliMessageQuery Query) : CliWork;
}

public sealed record CliSend(Guid? TopicId, string? Identity, string? Text, string? Title, int Priority,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Files, bool Legacy)
{
    public int Count => Files.Count + (Text is null ? 0 : 1);
}

public sealed record CliMessageQuery(IReadOnlyList<Guid> TopicIds, DateTimeOffset? Since, bool UnreadOnly, int Limit);

/// <param name="Server">The stored address in CLI spelling, or null if unknown.</param>
public sealed record CliMessage(Guid TopicId, string? Server, NtfyMessage Ntfy, bool Unread, bool Sent = false)
{
    public static CliMessage FromRecent(RecentItem item) =>
        new(item.TopicId, item.ServerAddress is { } stored ? ServerConfig.CommandAddressFor(stored) : null,
            item.Ntfy, !item.Read, item.Sent);
}

public abstract record CliWorkResult
{
    private CliWorkResult() { }
    public sealed record Test(ConnectionResult Result) : CliWorkResult;
    public sealed record Send(int Sent, bool Uncertain = false) : CliWorkResult;
    public sealed record Compose(bool Opened) : CliWorkResult;
    public sealed record Messages(IReadOnlyList<CliMessage> Rows, bool More = false) : CliWorkResult;
    public sealed record Refused(CliWorkRefusal Reason) : CliWorkResult;
}

public enum CliWorkRefusal { Busy, Failed, InvalidFiles, RateLimited, TopicChanged, QuietHours, PublishBusy }

public sealed class CliProblem(string code, string message, int exit = 1) : Exception(message)
{
    public string Code { get; } = code;
    public int Exit { get; } = exit;
}
