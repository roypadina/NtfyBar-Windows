using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PadinaKit;
using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>Explorer, autostart and Send To integration. Everything is per user (HKCU, %APPDATA%): no admin rights.</summary>
internal static class Shell
{
    internal const string SendToKey = "sendTo", AutostartKey = "restoreAutostart";
    private static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("no process path");

    public static string SendToShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "NtfyBar.lnk");

    internal static SignInStart SignIn => new("NtfyBar", ExePath, "--background");
    public static bool StartsWithWindows => SignIn.State == SignInState.On;

    public static void FollowAutostart(bool configured)
    {
        var legacy = new SignInStart("NtfyBar", ExePath);
        if (configured || legacy.State != SignInState.Off) SignIn.TurnOn();
    }

    public static void SetAutostart(bool on)
    {
        if (on) SignIn.TurnOn();
        else SignIn.TurnOff();
    }

    internal static bool RestoreAutostart(KitStore store, Action<bool> set)
    {
        if (store.Flag(AutostartKey) != true) return false;
        set(true);
        store.Remove(AutostartKey);
        return true;
    }

    public static bool SendToExists => File.Exists(SendToShortcut);

    internal static void RestoreSendTo(KitStore store, string shortcut, ILog log)
    {
        if (store.Node(SendToKey) is null) return;
        try { SetSendTo(true, shortcut); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Warn($"Send To shortcut could not be restored ({e.GetType().Name})");
            return;
        }
        store.Remove(SendToKey);
    }

    /// <summary>
    /// Creates or removes <c>SendTo\NtfyBar.lnk</c> → <c>NtfyBar.exe --send</c>; Explorer appends the
    /// selected files. WScript.Shell COM writes the .lnk (fewer lines than IShellLink interop).
    /// </summary>
    public static void SetSendTo(bool on, string? shortcut = null)
    {
        shortcut ??= SendToShortcut;
        if (!on)
        {
            File.Delete(shortcut);
            return;
        }
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new COMException("WScript.Shell is not available");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(shortcut);
            try
            {
                link.TargetPath = ExePath;
                link.Arguments = CommandLine.Send;
                link.IconLocation = ExePath + ",0";
                link.Description = "Open Publish in NtfyBar with the files";
                link.Save();
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Opens a file with its default app. False when Windows has no app for it.</summary>
    public static bool Open(string path) => Start(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>Explorer with the file selected.</summary>
    public static bool Reveal(string path) => Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));

    /// <summary>A web page in the browser. The address was checked (<see cref="RecentItem.Link"/>): only http(s) gets here.</summary>
    public static bool Browse(string url) => Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static bool OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            return Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Mark of the Web (Zone.Identifier, Internet zone) on a downloaded file, like a browser does:
    /// SmartScreen asks before running a received .exe and Office opens documents in Protected View.
    /// Silently skipped where alternate data streams don't exist (FAT32/exFAT drives).
    /// </summary>
    public static void MarkFromInternet(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    private static bool Start(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }
}
