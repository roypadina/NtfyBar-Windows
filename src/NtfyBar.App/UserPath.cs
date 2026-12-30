using System.Runtime.InteropServices;
using Microsoft.Win32;
using NtfyBar.Core;

namespace NtfyBar.App;

internal static class UserPath
{
    private const string Key = "Environment", Name = "Path";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{30F07E26-988D-42D2-9E1F-D135E224BC57}_is1";

    internal static string? InstalledBin
    {
        get
        {
            using var installed = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (installed?.GetValue("InstallLocation") is not string { Length: > 0 } folder ||
                Path.GetDirectoryName(Environment.ProcessPath) is not { } current ||
                CliProgram.DirectoryKey(folder) != CliProgram.DirectoryKey(current)) return null;
            return Path.Combine(Path.TrimEndingDirectorySeparator(folder), "bin");
        }
    }

    internal static bool CommandOnPath
    {
        get
        {
            try
            {
                if (Path.GetDirectoryName(Environment.ProcessPath) is not { } directory) return false;
                var bin = Path.Combine(directory, "bin");
                if (!File.Exists(Path.Combine(bin, "ntfybar.exe"))) return false;
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                var system = Environment.GetEnvironmentVariable(Name, EnvironmentVariableTarget.Machine) ?? "";
                return Entries(Read(key) + ";" + system).Any(entry => IsFolder(entry, bin));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
        }
    }

    internal static bool Add(string folder, RegistryKey? root = null)
    {
        if (folder.Contains(';')) return false;
        using var key = (root ?? Registry.CurrentUser).CreateSubKey(Key);
        var value = Read(key);
        if (Entries(value).Any(entry => IsFolder(entry, folder))) return false;
        var kind = key.GetValueNames().Contains(Name, StringComparer.OrdinalIgnoreCase) ? key.GetValueKind(Name) : RegistryValueKind.ExpandString;
        key.SetValue(Name, value.Length == 0 ? folder : value.EndsWith(';') ? $"{value}{folder};" : $"{value};{folder}", kind);
        if (root is null) Tell();
        return true;
    }

    internal static void Remove(string folder, RegistryKey? root = null)
    {
        using var key = (root ?? Registry.CurrentUser).OpenSubKey(Key, writable: true);
        if (key is null || Read(key) is not { Length: > 0 } value) return;
        var entries = Entries(value).ToList();
        var index = entries.FindIndex(entry => entry.Equals(folder, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        entries.RemoveAt(index);
        var rest = string.Join(';', entries);
        if (rest.Length > 0) key.SetValue(Name, rest, key.GetValueKind(Name));
        else key.DeleteValue(Name);
        if (root is null) Tell();
    }

    private static bool IsFolder(string entry, string folder) =>
        Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')))
            .Equals(folder, StringComparison.OrdinalIgnoreCase);

    private static string Read(RegistryKey? key) => key?.GetValue(Name, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    private static string[] Entries(string value) => value.Split(';');

    private static void Tell()
    {
        // Explorer rereads the value for new terminals.
        SendMessageTimeout(0xffff, 0x1a, 0, "Environment", 2, 1000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}
