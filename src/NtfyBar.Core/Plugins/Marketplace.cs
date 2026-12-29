using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public sealed record MarketplaceEntry(
    [property: JsonRequired] string Id, [property: JsonRequired] string Name, [property: JsonRequired] string Version,
    [property: JsonRequired] string Description, [property: JsonRequired] string[] Permissions,
    [property: JsonRequired] MarketplaceEntry.PackageSource Source, [property: JsonRequired] Dictionary<string, string> Files)
{
    public sealed record PackageSource(string Type, string Repo, string Ref, string Path);
}

public sealed class PreparedPlugin
{
    internal PreparedPlugin(PluginManifest manifest, Dictionary<string, byte[]> files, string marketplace)
        => (Manifest, Files, Marketplace) = (manifest, files, marketplace);

    public PluginManifest Manifest { get; }
    internal Dictionary<string, byte[]> Files { get; }
    public string Marketplace { get; }
}

public static class Marketplace
{
    private sealed record Index([property: JsonRequired] JsonElement[] Plugins);
    private const string RawBase = "https://raw.githubusercontent.com/";
    private static readonly JsonSerializerOptions Options = new(Json.Compact)
    {
        PropertyNameCaseInsensitive = false, RespectNullableAnnotations = true,
    };

    public static bool Address(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var candidate) && candidate.Scheme == "https"
            && candidate.Host.Length > 0 && candidate.UserInfo.Length == 0)
        {
            uri = candidate;
            return true;
        }
        uri = null!;
        return false;
    }

    internal static HttpClient Client() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null,
    });

    public static async Task<IReadOnlyList<MarketplaceEntry>> Fetch(string address, CancellationToken token = default)
    {
        using var client = Client();
        return await Fetch(client, address, token).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<MarketplaceEntry>> Fetch(HttpClient client, string address, CancellationToken token)
    {
        if (!Address(address, out var uri)) throw new IOException("marketplaces must use https");
        var bytes = await Download(client, uri, 1024 * 1024, token).ConfigureAwait(false);
        try
        {
            var entries = JsonSerializer.Deserialize<Index>(bytes, Options)?.Plugins ?? throw new JsonException();
            var valid = new List<MarketplaceEntry>();
            foreach (var row in entries)
            {
                try
                {
                    var entry = row.Deserialize<MarketplaceEntry>(Options) ?? throw new JsonException();
                    Validate(entry);
                    valid.Add(entry);
                }
                catch (Exception ex) when (ex is IOException or JsonException) { }
            }
            return valid.GroupBy(entry => entry.Id, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        }
        catch (JsonException ex) { throw new IOException("not a marketplace index", ex); }
    }

    internal static void Validate(MarketplaceEntry entry)
    {
        if (!PluginManifest.ValidId(entry.Id)) throw new IOException("invalid marketplace entry: id");
        if (!PluginManifest.TryVersion(entry.Version, out _) || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 60
            || string.IsNullOrWhiteSpace(entry.Description) || entry.Description.Length > 120)
            throw new IOException("invalid marketplace entry: name, description or version");
        if (entry.Source?.Type != "github") throw new IOException("invalid marketplace entry: source.type must be github");
        if (!PluginManifest.Matches(entry.Source.Repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")
            || entry.Source.Repo.Split('/').Any(s => s is "." or ".."))
            throw new IOException("invalid marketplace entry: source.repo");
        foreach (var path in new[] { entry.Source.Ref, entry.Source.Path })
            if (!PluginManifest.Matches(path, @"\A[A-Za-z0-9_./-]{0,500}\z") || path.Contains("..")
                || path.StartsWith('/') || path.Split('/').Contains("."))
                throw new IOException("invalid marketplace entry: source.ref / source.path");
        if (entry.Source.Ref.Length == 0 || entry.Files.Count is 0 or > 50
            || entry.Files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entry.Files.Count)
            throw new IOException("invalid marketplace entry: files");
        foreach (var (name, hash) in entry.Files)
            if (!PluginManifest.SafeFileName(name) || !PluginManifest.Matches(hash, @"\A[0-9a-fA-F]{64}\z"))
                throw new IOException("invalid marketplace entry: file name or sha256");
        if (entry.Permissions.Any(p => p is null || !PluginPermissions.Consent.ContainsKey(p)))
            throw new IOException("invalid marketplace entry: unknown permission");
    }

    internal static async Task<PreparedPlugin> Prepare(HttpClient client, MarketplaceEntry entry, string source,
        string version, CancellationToken token)
    {
        Validate(entry);
        if (!Address(source, out _) || PluginManifest.ReservedId(entry.Id) && source != PluginSettings.OfficialMarketplace)
            throw new IOException("com.ntfybar.* plugins come only from the official marketplace");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (file, expected) in entry.Files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var path = entry.Source.Path.Length == 0 ? "" : entry.Source.Path.TrimEnd('/') + "/";
            var uri = new Uri($"{RawBase}{entry.Source.Repo}/{entry.Source.Ref}/{path}{file}");
            var data = await Download(client, uri, PluginManifest.MaxFileBytes, deadline.Token).ConfigureAwait(false);
            total += data.Length;
            if (total > PluginManifest.MaxPackageBytes) throw new IOException("package larger than 10 MB");
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{file} doesn't match its checksum — refused");
            files.Add(file, data);
        }

        PluginManifest manifest;
        try { manifest = PluginManifest.Read(files["plugin.json"]); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            throw new IOException("plugin.json missing or invalid", ex);
        }

        var errors = manifest.Errors(entry.Id, files.ToDictionary(p => p.Key, p => p.Value.Length), version);
        if (manifest.Version != entry.Version || manifest.Name != entry.Name || manifest.Description != entry.Description)
            errors.Add("manifest name, description or version differs from the marketplace entry");
        if (!manifest.Permissions.ToHashSet().SetEquals(entry.Permissions)) errors.Add("manifest permissions differ from the marketplace entry");
        if (!manifest.Files.ToHashSet().SetEquals(files.Keys)) errors.Add("manifest files differ from the marketplace entry");
        if (manifest.Reserved && source != PluginSettings.OfficialMarketplace)
            errors.Add("the NtfyBar name and com.ntfybar.* ids are reserved for official plugins");
        if (errors.Count > 0) throw new IOException(string.Join(Environment.NewLine, errors));
        return new(manifest, files, source);
    }

    private static async Task<byte[]> Download(HttpClient client, Uri uri, int cap, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode != HttpStatusCode.OK) throw new IOException($"download failed: HTTP {(int)response.StatusCode}");
        if (response.Content.Headers.ContentLength > cap) throw new IOException("download is too large");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, deadline.Token)) != 0)
        {
            if (data.Length + read > cap) throw new IOException("download is too large");
            data.Write(buffer, 0, read);
        }
        return data.ToArray();
    }
}

public sealed partial class PluginManager
{
    public string? InstallConflict(string id, string source)
    {
        if (!PluginManifest.ValidId(id)) return "invalid marketplace entry: id";
        var settings = _engine.Config.Plugins;
        if (settings.InstalledFrom.TryGetValue(id, out var origin) && origin != source)
            return "Installed from a different marketplace";
        foreach (var package in Packages)
        {
            if (package.Id == id)
            {
                if (package.Source == Bundled) return "Conflicts with a bundled plugin";
                if (!package.IsInstalled && package.InitialState != PluginState.Invalid) return "Conflicts with a plugin in a local folder";
                if (package.IsInstalled && origin != source) return "Installed from a different marketplace";
            }
            if (package.Manifest is not null && PluginManifest.NestedIds(id, package.Id)
                && (package.IsInstalled || package.InitialState != PluginState.Invalid))
                return "Conflicts with an installed plugin id";
        }
        if (PluginManifest.ReservedId(id) && source != PluginSettings.OfficialMarketplace)
            return "com.ntfybar.* plugins come only from the official marketplace";
        if (!settings.Marketplaces.Contains(source)) return "Marketplace was removed";
        return null;
    }

    public async Task<PreparedPlugin> PrepareInstall(MarketplaceEntry entry, string source, CancellationToken token = default)
    {
        if (InstallConflict(entry.Id, source) is { } conflict) throw new IOException(conflict);
        RequireNewer(entry.Id, entry.Version);
        using var client = Marketplace.Client();
        return await Marketplace.Prepare(client, entry, source, Version, token).ConfigureAwait(false);
    }
}
