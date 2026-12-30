using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NtfyBar.Core;

internal static class CliPaths
{
    private static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool Within(string path, string folder) =>
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, Comparison)
        && path.Length > folder.Length;

    internal static string Absolute(string path)
    {
        if (Path.IsPathFullyQualified(path)) return path;
        if (Path.GetPathRoot(path) is { Length: > 0 } root)
            return Path.Combine(Path.GetFullPath(root), path[root.Length..]);
        return Path.Combine(Environment.CurrentDirectory, path);
    }

    internal static string? Real(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        if (!OperatingSystem.IsWindows())
        {
            var result = realpath(path, 0);
            if (result == 0) return null;
            try { return Marshal.PtrToStringUTF8(result); }
            finally { free(result); }
        }

        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            if (path.Length < 7 || !char.IsAsciiLetter(path[4]) || path[5] != ':' || path[6] != '\\') return null;
            path = path[4..];
        }
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
        path = Absolute(path);
        var root = Path.GetPathRoot(path)!;
        if (path[root.Length..].Split('\\').Contains(".."))
        {
            // Resolve each directory before taking its parent, including junctions.
            var parts = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            path = root;
            foreach (var part in parts)
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (!Directory.Exists(path)) return null;
                    path = Path.GetDirectoryName(path) ?? path;
                }
                else if (WindowsReal(Path.Combine(path, part)) is { } resolved) path = resolved;
                else return null;
            }
            return path;
        }
        return WindowsReal(path);
    }

    private static string? WindowsReal(string path)
    {
        using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02000000, 0);
        return handle.IsInvalid ? null : WindowsReal(handle);
    }

    private static string? WindowsReal(SafeFileHandle handle)
    {
        var path = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, path, path.Capacity, 0);
        if (length >= path.Capacity)
        {
            path.EnsureCapacity(length + 1);
            length = GetFinalPathNameByHandle(handle, path, path.Capacity, 0);
        }
        if (length == 0 || length >= path.Capacity) return null;
        var resolved = path.ToString();
        return resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + resolved[8..]
            : resolved.StartsWith(@"\\?\", StringComparison.Ordinal) && resolved.Length > 6 && resolved[5] == ':' ? resolved[4..] : null;
    }

    internal static FileStream? OpenOutside(string path, string data)
    {
        FileStream? file = null;
        try
        {
            if (!Path.IsPathFullyQualified(path) || Real(path) is not { } real || Restricted(real, data)) return null;
            file = File.OpenRead(real);
            var opened = OperatingSystem.IsWindows() ? WindowsReal(file.SafeFileHandle) : Real(real);
            if (opened is not null && !Restricted(opened, data) && file.Length <= Publisher.MaxFileBytes) return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        file?.Dispose();
        return null;
    }

    private static bool Restricted(string path, string data) =>
        path.Equals(data, Comparison) || Within(path, data) || !File.Exists(path);

    [DllImport("libc")] private static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint buffer);
    [DllImport("libc")] private static extern void free(nint pointer);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int size, uint flags);
}
