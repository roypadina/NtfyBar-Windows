using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NtfyBar.Core;

public static class PluginPermissions
{
    public const string ImplicitConsent = "Read each message that triggers it — title, text, tags, links — and that topic's label. Never your settings; topic names and server addresses are hidden (best-effort).";

    public static IReadOnlyDictionary<string, string> Consent { get; } = new Dictionary<string, string>
    {
        ["history.read"] = "Read earlier messages of the topic that triggered it.",
        ["topics.read"] = "See the labels of all your topics (and, with history access, their messages).",
        ["publish"] = "Send messages to your topics, now or scheduled — at most 10 a minute, capped by quiet hours.",
        ["clipboard.write"] = "Put text on your clipboard.",
        ["openURL"] = "Open web links (http/https) in your browser — a link can carry message text to that site.",
        ["storage"] = "Keep up to 1 MB of its own data on this PC.",
        ["ui"] = "Show its own popups with buttons.",
    };

    internal static IReadOnlyDictionary<string, string?> Bridge { get; } = new Dictionary<string, string?>
    {
        ["history"] = "history.read", ["topics"] = "topics.read", ["publish"] = "publish",
        ["copy"] = "clipboard.write", ["openURL"] = "openURL", ["storage.get"] = "storage",
        ["storage.set"] = "storage", ["storage.remove"] = "storage", ["log"] = null,
    };
}

public sealed record PluginManifest
{
    public sealed record AuthorInfo([property: JsonRequired] string Name, string? Url = null);
    public sealed record PopupInfo([property: JsonRequired] string Engine);
    public sealed record Provider(
        [property: JsonRequired] string Id, [property: JsonRequired] string Kind,
        [property: JsonRequired] string Name, [property: JsonRequired] string Description,
        [property: JsonRequired] string Function, [property: JsonPropertyName("params")] ParamSpec[]? Parameters);

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Description { get; init; }
    public AuthorInfo? Author { get; init; }
    public required int ApiVersion { get; init; }
    public string? MinAppVersion { get; init; }
    public required string Entry { get; init; }
    public required string[] Files { get; init; }
    public required string[] Permissions { get; init; }
    public Dictionary<string, string>? PermissionReasons { get; init; }
    public required Provider[] Providers { get; init; }
    public PopupInfo? Popup { get; init; }

    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxPackageBytes = 10 * 1024 * 1024;
    private static readonly JsonSerializerOptions ManifestOptions = new(Json.ConfigOptions)
    {
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
    };

    internal static PluginManifest Read(byte[] data) =>
        JsonSerializer.Deserialize<PluginManifest>(data, ManifestOptions) ?? throw new JsonException();

    internal static bool Matches(string? value, string pattern) =>
        value is not null && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static bool ValidId(string? value) => SafeFileName(value) && Matches(value, @"\A[a-z0-9-]+(\.[a-z0-9-]+)+\z");
    internal static bool Identifier(string? value) => value is { Length: <= 100 } && Matches(value, @"\A[A-Za-z_$][A-Za-z0-9_$]*\z");
    internal static bool SafeFileName(string? name) => SafePathComponent(name, 100);

    internal static bool SafePathComponent(string? name, int max) => name is { Length: > 0 } && name.Length <= max
        && name[0] != '.' && name[^1] != '.' && Matches(name, @"\A[A-Za-z0-9_.-]+\z")
        && !Regex.IsMatch(name.Split('.')[0], @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool ReservedId(string id) => id == "com.ntfybar" || id.StartsWith("com.ntfybar.", StringComparison.Ordinal);
    internal static bool NestedIds(string first, string second) =>
        first.StartsWith(second + ".", StringComparison.Ordinal) || second.StartsWith(first + ".", StringComparison.Ordinal);

    internal bool Reserved => ReservedId(Id)
        || Name.Contains("ntfybar", StringComparison.OrdinalIgnoreCase)
        || Author?.Name.Contains("ntfybar", StringComparison.OrdinalIgnoreCase) == true;

    internal List<string> Errors(string? folder, IReadOnlyDictionary<string, int>? sizes, string appVersion)
    {
        var errors = new List<string>();
        if (!ValidId(Id)) errors.Add("id must be reverse-DNS, lowercase (e.g. com.example.my-plugin)");
        if (folder is not null && folder != Id) errors.Add("folder name must equal the id");
        if (!RequiredText(Name, 60)) errors.Add("name is required (≤60 characters)");
        if (!TryVersion(Version, out _)) errors.Add("version must contain 2–4 nonnegative integer components");
        if (!RequiredText(Description, 120)) errors.Add("description is required (≤120 characters)");
        if (ApiVersion != 1) errors.Add("apiVersion must be 1");
        if (MinAppVersion is { } min)
        {
            if (!TryVersion(min, out _)) errors.Add("minAppVersion is invalid");
            else if (CompareVersions(min, appVersion) > 0) errors.Add($"needs NtfyBar {min} or later");
        }
        if (Author is { } author && !RequiredText(author.Name, 120)) errors.Add("author.name is required");
        if (!Entry.EndsWith(".js", StringComparison.Ordinal) || !Files.Contains(Entry))
            errors.Add("entry must be a .js file listed in files");
        if (!Files.Contains("plugin.json")) errors.Add("files must list plugin.json");
        if (Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Files.Length) errors.Add("files has duplicates");
        foreach (var file in Files)
        {
            if (!SafeFileName(file)) errors.Add("unsafe file name");
            else if (sizes is not null)
            {
                if (!sizes.TryGetValue(file, out var size)) errors.Add($"missing file: {file}");
                else if (size > MaxFileBytes) errors.Add($"file too large: {file}");
            }
        }
        if (sizes?.Values.Sum(n => (long)n) > MaxPackageBytes) errors.Add("package larger than 10 MB");
        if (Permissions.Distinct().Count() != Permissions.Length) errors.Add("permissions has duplicates");
        foreach (var permission in Permissions)
        {
            if (permission is null || !PluginPermissions.Consent.ContainsKey(permission)) errors.Add("unknown permission");
            else if (!RequiredText(PermissionReasons?.GetValueOrDefault(permission), 120))
                errors.Add($"permissionReasons needs a reason (≤120 characters) for {permission}");
        }
        if (Popup is { Engine: not "declarative" }) errors.Add("unknown popup engine");
        if (Providers.Length == 0) errors.Add("providers is empty");
        return errors;
    }

    internal string? ProviderError(Provider? p)
    {
        if (p is null || !ValidId(p.Id) || !p.Id.StartsWith(Id + ".", StringComparison.Ordinal))
            return $"provider id must start with {Id}.";
        if (p.Kind is not ("condition" or "action")) return "kind must be condition or action";
        if (!RequiredText(p.Name, 60)) return "name is required";
        if (!RequiredText(p.Description, 120)) return "description is required (≤120 characters)";
        if (!Identifier(p.Function)) return "function must be a JavaScript identifier";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var param in p.Parameters ?? [])
        {
            if (param is null || !Identifier(param.Key) || param.Label is null) return "param key must be an identifier";
            if (!keys.Add(param.Key)) return $"duplicate param {param.Key}";
            if (!Enum.IsDefined(param.Kind)) return $"param {param.Key}: unknown kind";
            if (param.Kind == ParamKind.Choice && (param.Choices is not { Count: >= 2 and <= 20 } choices
                || choices.Distinct().Count() != choices.Count || choices.Any(c => !Matches(c, @"\A[A-Za-z0-9_-]{1,40}\z"))))
                return $"param {param.Key}: choice needs 2–20 unique choices made of letters, digits, _ or -";
        }
        return null;
    }

    public static bool TryVersion(string? text, out System.Version version)
    {
        version = null!;
        if (text is not { Length: <= 30 } ||
            !Matches(text, @"\A(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){1,3}\z") ||
            !System.Version.TryParse(text, out var parsed)) return false;
        version = new(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        return true;
    }

    public static int CompareVersions(string a, string b)
    {
        if (!TryVersion(a, out var left) || !TryVersion(b, out var right))
            throw new IOException("Invalid plugin version.");
        return left.CompareTo(right);
    }

    private static bool RequiredText(string? text, int cap) => text is not null && text.Length <= cap && !string.IsNullOrWhiteSpace(text);
}
