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
    private sealed record Index([property: JsonRequired] MarketplaceEntry[] Plugins);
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
        return await Fetch(client, address, token);
    }

    internal static async Task<IReadOnlyList<MarketplaceEntry>> Fetch(HttpClient client, string address, CancellationToken token)
    {
        if (!Address(address, out var uri)) throw new IOException("marketplaces must use https");
        var bytes = await Download(client, uri, 1024 * 1024, token);
        try
        {
            var entries = JsonSerializer.Deserialize<Index>(bytes, Options)?.Plugins ?? throw new JsonException();
            var valid = new List<MarketplaceEntry>();
            foreach (var entry in entries.OfType<MarketplaceEntry>())
            {
                try { Validate(entry); }
                catch (IOException) { continue; }
                valid.Add(entry);
            }
            return valid;
        }
        catch (JsonException ex) { throw new IOException("not a marketplace index", ex); }
    }

    internal static void Validate(MarketplaceEntry entry)
    {
        if (!PluginManifest.ValidId(entry.Id)) throw new IOException("invalid marketplace entry: id");
        if (entry.Source.Type != "github") throw new IOException("invalid marketplace entry: source.type must be github");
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
        if (!Address(source, out _) || entry.Id.StartsWith("com.ntfybar.", StringComparison.Ordinal) && source != PluginSettings.OfficialMarketplace)
            throw new IOException("com.ntfybar.* plugins come only from the official marketplace");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (file, expected) in entry.Files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var path = entry.Source.Path.Length == 0 ? "" : entry.Source.Path.TrimEnd('/') + "/";
            var uri = new Uri($"{RawBase}{entry.Source.Repo}/{entry.Source.Ref}/{path}{file}");
            var data = await Download(client, uri, PluginManifest.MaxFileBytes, token);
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
        foreach (var package in Packages.Where(p => p.Id == id && p.Manifest is not null))
        {
            if (package.Source == Bundled) return "Conflicts with a bundled plugin";
            if (package.Source.StartsWith("local:", StringComparison.Ordinal)) return "Conflicts with a plugin in a local folder";
            if (_engine.Config.Plugins.InstalledFrom.GetValueOrDefault(id) != source) return "Installed from a different marketplace";
        }
        if (id.StartsWith("com.ntfybar.", StringComparison.Ordinal) && source != PluginSettings.OfficialMarketplace)
            return "com.ntfybar.* plugins come only from the official marketplace";
        if (!_engine.Config.Plugins.Marketplaces.Contains(source)) return "Marketplace was removed";
        return null;
    }

    public async Task<PreparedPlugin> PrepareInstall(MarketplaceEntry entry, string source, CancellationToken token = default)
    {
        if (InstallConflict(entry.Id, source) is { } conflict) throw new IOException(conflict);
        using var client = Marketplace.Client();
        return await Marketplace.Prepare(client, entry, source, Version, token);
    }

    public void Install(PreparedPlugin prepared)
    {
        var manifest = prepared.Manifest;
        if (InstallConflict(manifest.Id, prepared.Marketplace) is { } conflict) throw new IOException(conflict);
        PluginFiles.RequireDirectory(InstalledDirectory);
        Directory.CreateDirectory(InstalledDirectory);
        var destination = Path.Combine(InstalledDirectory, manifest.Id);
        var staging = Path.Combine(InstalledDirectory, ".tmp-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(InstalledDirectory, ".backup-" + manifest.Id);
        var moved = false;
        var installed = false;
        try
        {
            Directory.CreateDirectory(staging);
            // Use the verified manifest bytes even if a caller has modified its public display model.
            var verified = PluginManifest.Read(prepared.Files["plugin.json"]);
            if (verified.Id != manifest.Id || !verified.Permissions.SequenceEqual(manifest.Permissions))
                throw new IOException("The plugin changed. Review its permissions again.");
            foreach (var (name, bytes) in prepared.Files)
                File.WriteAllBytes(Path.Combine(staging, name), bytes);
            if (Directory.Exists(destination))
            {
                PluginFiles.RequireDirectory(destination);
                Directory.Move(destination, backup);
                moved = true;
            }
            Directory.Move(staging, destination);
            installed = true;
            Change(settings =>
            {
                settings.InstalledFrom[verified.Id] = prepared.Marketplace;
                Grant(settings, verified, Installed);
            });
        }
        catch
        {
            if (installed) Directory.Delete(destination, recursive: true);
            if (moved) Directory.Move(backup, destination);
            throw;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        if (moved) RemoveBackup(backup);
        // An update with identical grants can leave the settings snapshot unchanged.
        _engine.ReloadPlugins();
    }

    private void RecoverInstalls()
    {
        try
        {
            PluginFiles.RequireDirectory(InstalledDirectory);
            if (!Directory.Exists(InstalledDirectory)) return;
            foreach (var backup in Directory.EnumerateDirectories(InstalledDirectory, ".backup-*"))
            {
                var id = Path.GetFileName(backup)[".backup-".Length..];
                if (!PluginManifest.ValidId(id)) continue;
                PluginFiles.RequireDirectory(backup);
                var destination = Path.Combine(InstalledDirectory, id);
                if (!Directory.Exists(destination)) Directory.Move(backup, destination);
                else RemoveBackup(backup);
            }
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    private static void RemoveBackup(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    public void Uninstall(PluginPackage package)
    {
        if (package.Source != Installed || !Packages.Contains(package) || !PluginManifest.ValidId(package.Id)
            || Path.GetFileName(package.Folder) != package.Id)
            throw new IOException("The installed plugin changed. Reload Plugins and try again.");
        var folder = package.Folder;
        PluginFiles.RequireDirectory(folder);
        var staging = Path.Combine(InstalledDirectory, ".tmp-" + Guid.NewGuid().ToString("N"));
        Directory.Move(folder, staging);
        try
        {
            Change(settings =>
            {
                settings.Grants.Remove(package.Id);
                settings.InstalledFrom.Remove(package.Id);
                settings.DisabledIds.RemoveAll(id => id == package.Id);
            });
        }
        catch
        {
            Directory.Move(staging, folder);
            throw;
        }
        _engine.ReloadPlugins();
        Directory.Delete(staging, recursive: true);
        PluginFiles.RequireDirectory(DataDirectory);
        if (Directory.Exists(DataDirectory)) File.Delete(Path.Combine(DataDirectory, package.Id + ".json"));
    }
}
