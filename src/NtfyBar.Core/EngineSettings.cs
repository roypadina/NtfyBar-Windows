namespace NtfyBar.Core;

public sealed partial class Engine
{
    private bool ReloadSettings<T>(string path, Func<byte[]?, T?> decode, bool force, ref byte[]? revision,
        Action<T> apply, bool reloadMissing = true) where T : class
    {
        try
        {
            var bytes = ConfigStore.ReadSettingsBytes(path);
            if (bytes is null && !reloadMissing || !force && SameBytes(bytes, revision)) return true;
            if (decode(bytes) is not { } loaded) return false;
            revision = bytes;
            apply(loaded);
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"{Path.GetFileName(path)} could not be reloaded ({ex.GetType().Name})");
            return false;
        }
    }

    private T? ReadSettings<T>(string path, Func<byte[]?, T?> decode, out byte[]? revision) where T : class
    {
        revision = null;
        try
        {
            revision = ConfigStore.ReadSettingsBytes(path);
            return decode(revision);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _log.Warn($"{Path.GetFileName(path)} could not be loaded ({ex.GetType().Name})");
            return null;
        }
    }

    private sealed class SettingsRevisionChanged : IOException;

    private static byte[] WriteSettings<T>(string path, byte[]? revision, Func<byte[]?, T?> decode, T current,
        Func<T, T> edit, Func<T, bool, Action?, byte[]> save, bool repairInvalid, bool replace, out T result,
        bool missingUsesCurrent = false) where T : class
    {
        var name = Path.GetFileName(path);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var bytes = ConfigStore.ReadSettingsBytes(path);
            var useCurrent = bytes is null && missingUsesCurrent;
            var onDisk = useCurrent ? current : decode(bytes);
            var invalid = onDisk is null;
            if (invalid && !repairInvalid) throw new IOException($"{name} contains an invalid external edit");
            var changed = !SameBytes(bytes, revision);
            if (replace && changed && !invalid && !useCurrent) throw new IOException($"{name} changed externally");
            result = edit((changed ? onDisk : current) ?? current);
            try
            {
                return save(result, invalid, () =>
                {
                    if (!SameBytes(bytes, ConfigStore.ReadSettingsBytes(path))) throw new SettingsRevisionChanged();
                });
            }
            catch (SettingsRevisionChanged) { }
        }
        throw new IOException($"{name} kept changing while saving");
    }
}
