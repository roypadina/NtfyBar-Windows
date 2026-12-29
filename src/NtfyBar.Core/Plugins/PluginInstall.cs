using System.Security.Cryptography;
using System.Text.Json;

namespace NtfyBar.Core;

public sealed partial class PluginManager
{
    private const string ReceiptsKey = "windowsInstallReceipts";
    private const string CleanupKey = "windowsPluginDataCleanup";
    private readonly object _installGate = new();

    private sealed record Receipt(Guid Operation, string Source, string Version, Dictionary<string, string> Files);
    private sealed record InstallOperation(Guid Operation, bool Uninstall, bool HadFiles, string Source);

    private static Dictionary<string, T> Saved<T>(PluginSettings settings, string key)
    {
        try { return settings.Extra?.GetValueOrDefault(key).Deserialize<Dictionary<string, T>>(Json.Compact) ?? []; }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException) { return []; }
    }

    private static void Save<T>(PluginSettings settings, string key, Dictionary<string, T> value)
    {
        if (value.Count == 0) settings.Extra?.Remove(key);
        else (settings.Extra ??= [])[key] = PluginWire.Value(value);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool CheckReceipt(PluginSettings settings, PluginPackage package, PluginManifest manifest,
        byte[] manifestBytes, Func<string, byte[]> read)
    {
        if (!Saved<Receipt>(settings, ReceiptsKey).TryGetValue(package.Id, out var receipt) || receipt is null
            || package.Source != Installed + receipt.Source || receipt.Version != manifest.Version || receipt.Files is null
            || !receipt.Files.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(manifest.Files)
            || manifest.Files.Any(file => !PluginManifest.SafeFileName(file))) return false;
        var total = 0L;
        foreach (var file in manifest.Files)
        {
            var bytes = file == "plugin.json" ? manifestBytes : read(file);
            total += bytes.Length;
            if (total > PluginManifest.MaxPackageBytes || Digest(bytes) != receipt.Files[file]) return false;
            if (file == manifest.Entry) package.Script = bytes;
        }
        return true;
    }

    private void RequireNewer(string id, string version)
    {
        if (!PluginManifest.TryVersion(version, out _)) throw new IOException("Invalid plugin version.");
        var destination = Path.Combine(InstalledDirectory, id);
        if (!Directory.Exists(destination))
        {
            if (_engine.Config.Plugins.InstalledFrom.ContainsKey(id))
                throw new IOException("The installed version could not be read. Uninstall the plugin first.");
            return;
        }
        PluginManifest manifest;
        try { manifest = PluginManifest.Read(PluginFiles.Read(destination, "plugin.json", PluginManifest.MaxFileBytes)); }
        catch (Exception ex) when (PluginFiles.StorageError(ex) || ex is JsonException)
        { throw new IOException("The installed version could not be read. Uninstall the plugin first.", ex); }
        if (manifest.Id != id || !PluginManifest.TryVersion(manifest.Version, out _))
            throw new IOException("The installed version could not be read. Uninstall the plugin first.");
        var receipt = Saved<Receipt>(_engine.Config.Plugins, ReceiptsKey).GetValueOrDefault(id);
        if (PluginManifest.CompareVersions(version, manifest.Version) <= 0
            || receipt is not null && PluginManifest.CompareVersions(version, receipt.Version) <= 0)
            throw new IOException("An update must be newer than the installed plugin.");
    }

    public void Install(PreparedPlugin prepared)
    {
        lock (_installGate)
        {
            var manifest = PluginManifest.Read(prepared.Files["plugin.json"]);
            if (manifest.Id != prepared.Manifest.Id || !manifest.Permissions.SequenceEqual(prepared.Manifest.Permissions))
                throw new IOException("The plugin changed. Review its permissions again.");
            if (InstallConflict(manifest.Id, prepared.Marketplace) is { } conflict) throw new IOException(conflict);
            RequireNewer(manifest.Id, manifest.Version);
            var id = manifest.Id;
            PluginFiles.RequireDirectory(InstalledDirectory);
            Directory.CreateDirectory(InstalledDirectory);
            var destination = Path.Combine(InstalledDirectory, id);
            var stage = InstallPath("staging", id);
            var backup = InstallPath("backup", id);
            RequireCleanOperation(id);
            var operation = new InstallOperation(Guid.NewGuid(), false, Directory.Exists(destination), Installed + prepared.Marketplace);
            try
            {
                Directory.CreateDirectory(stage);
                foreach (var (name, bytes) in prepared.Files)
                    WriteDurable(Path.Combine(stage, name), bytes);
                WriteOperation(id, operation);
                if (operation.HadFiles)
                {
                    PluginFiles.RequireDirectory(destination);
                    Directory.Move(destination, backup);
                }
                Directory.Move(stage, destination);
                Change(settings =>
                {
                    settings.InstalledFrom[id] = prepared.Marketplace;
                    var receipts = Saved<Receipt>(settings, ReceiptsKey);
                    receipts[id] = new(operation.Operation, prepared.Marketplace, manifest.Version,
                        prepared.Files.ToDictionary(pair => pair.Key, pair => Digest(pair.Value), StringComparer.Ordinal));
                    Save(settings, ReceiptsKey, receipts);
                    Grant(settings, manifest, operation.Source);
                });
            }
            finally
            {
                // The durable config decides whether to keep the new files, even if applying it threw.
                if (_engine.Store.LoadConfig() is { } committed)
                    TryRecover(id, operation, committed.Plugins);
            }
        }
    }

    public void Uninstall(PluginPackage package)
    {
        lock (_installGate)
        {
            if (!package.IsInstalled || !Packages.Contains(package) || !PluginManifest.ValidId(package.Id)
                || package.Folder != Path.Combine(InstalledDirectory, package.Id))
                throw new IOException("The installed plugin changed. Reload Plugins and try again.");
            PluginFiles.RequireDirectory(InstalledDirectory);
            Directory.CreateDirectory(InstalledDirectory);
            RequireCleanOperation(package.Id, uninstall: true);
            var operation = new InstallOperation(Guid.NewGuid(), true, Directory.Exists(package.Folder), package.Source);
            WriteOperation(package.Id, operation);
            Change(settings => RevokeInstalled(settings, package.Id));
            Recover(package.Id, operation, _engine.Config.Plugins);
        }
    }

    private static void RevokeInstalled(PluginSettings settings, string id)
    {
        if (settings.Grants.GetValueOrDefault(id)?.Source is { } source
            && (source == "installed" || source.StartsWith(Installed, StringComparison.Ordinal)))
            settings.Grants.Remove(id);
        settings.InstalledFrom.Remove(id);
        settings.DisabledIds.RemoveAll(value => value == id);
        var receipts = Saved<Receipt>(settings, ReceiptsKey);
        if (receipts.Remove(id)) Save(settings, ReceiptsKey, receipts);
    }

    private string InstallPath(string kind, string id) => Path.Combine(InstalledDirectory, "." + kind + "-" + id);

    private void RequireCleanOperation(string id, bool uninstall = false)
    {
        if (File.Exists(InstallPath("operation", id)) || !uninstall && (Directory.Exists(InstallPath("backup", id))
            || Directory.Exists(InstallPath("staging", id))))
            throw new IOException("Plugin file cleanup is pending. Restart NtfyBar and try again.");
    }

    private void WriteOperation(string id, InstallOperation operation)
    {
        var temp = InstallPath("writing", id);
        try
        {
            WriteDurable(temp, JsonSerializer.SerializeToUtf8Bytes(operation, Json.Compact));
            File.Move(temp, InstallPath("operation", id));
        }
        finally { File.Delete(temp); }
    }

    private static void WriteDurable(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private void RecoverInstalls(PluginSettings settings)
    {
        RemoveStorageTemps();
        try
        {
            if (_engine.Store.LoadConfig() is null) return;
            PluginFiles.RequireDirectory(InstalledDirectory);
            if (!Directory.Exists(InstalledDirectory)) return;
            foreach (var path in Directory.EnumerateFiles(InstalledDirectory, ".operation-*"))
            {
                var id = Path.GetFileName(path)[".operation-".Length..];
                if (!PluginManifest.ValidId(id)) continue;
                try
                {
                    var bytes = PluginFiles.Read(InstalledDirectory, Path.GetFileName(path), 8192, 120, engineFile: true);
                    if (JsonSerializer.Deserialize<InstallOperation>(bytes, Json.Compact) is { } operation
                        && operation.Operation != Guid.Empty && operation.Source?.StartsWith(Installed, StringComparison.Ordinal) == true)
                    {
                        if (operation.Uninstall)
                        {
                            RevokeInstalled(settings, id);
                            _engine.SavePluginSettings();
                        }
                        TryRecover(id, operation, settings);
                    }
                }
                catch (Exception ex) when (PluginFiles.StorageError(ex) || ex is JsonException) { }
            }
            foreach (var stage in Directory.EnumerateDirectories(InstalledDirectory, ".staging-*"))
                if (!File.Exists(InstallPath("operation", Path.GetFileName(stage)[".staging-".Length..])))
                    TryDeleteDirectory(stage);
            foreach (var old in Directory.EnumerateDirectories(InstalledDirectory, ".tmp-*")) TryDeleteDirectory(old);
            foreach (var pending in Directory.EnumerateFiles(InstalledDirectory, ".writing-*"))
                try { File.Delete(pending); } catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    private void RemoveStorageTemps()
    {
        try
        {
            PluginFiles.RequireDirectory(DataDirectory);
            if (!Directory.Exists(DataDirectory)) return;
            foreach (var path in Directory.EnumerateFiles(DataDirectory, ".tmp-*"))
                try { File.Delete(path); } catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { DeleteDirectory(path); }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    private static void DeleteDirectory(string path)
    {
        PluginFiles.RequireDirectory(path);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private void TryRecover(string id, InstallOperation operation, PluginSettings settings)
    {
        try { Recover(id, operation, settings); }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
    }

    private void Recover(string id, InstallOperation operation, PluginSettings settings)
    {
        var destination = Path.Combine(InstalledDirectory, id);
        var backup = InstallPath("backup", id);
        var stage = InstallPath("staging", id);
        var journal = InstallPath("operation", id);
        if (!File.Exists(journal))
        {
            DeleteDirectory(stage);
            return;
        }

        if (operation.Uninstall)
        {
            DeleteDirectory(destination);
            DeleteDirectory(backup);
            DeleteDirectory(stage);
            DeleteData(StorageName(id, operation.Source));
            DeleteData(id + ".json");
        }
        else if (Saved<Receipt>(settings, ReceiptsKey).GetValueOrDefault(id)?.Operation == operation.Operation)
        {
            DeleteDirectory(backup);
            DeleteDirectory(stage);
        }
        else
        {
            if (Directory.Exists(backup))
            {
                PluginFiles.RequireDirectory(backup);
                DeleteDirectory(destination);
                Directory.Move(backup, destination);
            }
            else if (!operation.HadFiles) DeleteDirectory(destination);
            DeleteDirectory(stage);
        }
        File.Delete(journal);
    }

    private void DeleteData(string name)
    {
        if (!PluginManifest.SafePathComponent(name, 105)) return;
        lock (_state)
        {
            PluginFiles.RequireDirectory(DataDirectory);
            if (Directory.Exists(DataDirectory)) File.Delete(Path.Combine(DataDirectory, name));
        }
    }

    private static bool RevokeRemovedSources(PluginSettings settings)
    {
        var roots = LocalRoots(settings).ToArray();
        var cleanup = Saved<string>(settings, CleanupKey);
        var changed = false;
        foreach (var (id, grant) in settings.Grants.ToArray())
        {
            if (!PluginManifest.ValidId(id)) continue;
            var source = grant.Source;
            var removed = false;
            if (source.StartsWith("local:", StringComparison.Ordinal))
            {
                var folder = source["local:".Length..];
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                removed = !roots.Any(root => root.Equals(folder, comparison)
                    || root.Equals(Path.GetDirectoryName(folder), comparison));
            }
            else if (source == "installed" || source.StartsWith(Installed, StringComparison.Ordinal))
            {
                var origin = settings.InstalledFrom.GetValueOrDefault(id);
                removed = !settings.Marketplaces.Contains(origin ?? "") || source != Installed + origin;
            }
            if (!removed) continue;
            settings.Grants.Remove(id);
            settings.DisabledIds.RemoveAll(value => value == id);
            cleanup[StorageName(id, source)] = id;
            cleanup[id + ".json"] = id;
            changed = true;
        }
        if (changed) Save(settings, CleanupKey, cleanup);
        return changed;
    }

    private void PruneSources(PluginSettings settings)
    {
        if (RevokeRemovedSources(settings) && !Persist()) return;
        var cleanup = Saved<string>(settings, CleanupKey);
        var changed = false;
        foreach (var name in cleanup.Keys.ToArray())
        {
            try
            {
                DeleteData(name);
                cleanup.Remove(name);
                changed = true;
            }
            catch (Exception ex) when (PluginFiles.StorageError(ex)) { }
        }
        if (changed)
        {
            Save(settings, CleanupKey, cleanup);
            Persist();
        }

        bool Persist()
        {
            try
            {
                _engine.SavePluginSettings();
                return true;
            }
            catch (Exception ex) when (PluginFiles.StorageError(ex)) { return false; }
        }
    }
}
