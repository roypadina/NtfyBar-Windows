namespace NtfyBar.Core;

internal static class PluginFiles
{
    internal static void RequireDirectory(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
            if (directory.LinkTarget is not null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Plugin folders cannot use links or junctions.");
    }

    internal static long Size(string folder, string name, int nameLimit = 100)
    {
        if (!PluginManifest.SafePathComponent(name, nameLimit)) throw new IOException("Unsafe plugin file name");
        RequireDirectory(folder);
        var file = new FileInfo(Path.Combine(folder, name));
        if (!file.Exists || file.LinkTarget is not null
            || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Plugin file must be a regular file.");
        return file.Length;
    }

    internal static byte[] Read(string folder, string name, int max, int nameLimit = 100)
    {
        if (Size(folder, name, nameLimit) > max) throw new IOException("Plugin file is too large.");
        using var stream = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(stream, max);
    }

    internal static byte[] Read(Stream stream, int max)
    {
        if (stream.Length > max) throw new IOException("Plugin file is too large.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new IOException("Plugin file changed while reading.");
        return data;
    }

    internal static bool StorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
