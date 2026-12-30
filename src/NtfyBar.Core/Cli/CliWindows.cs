using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using System.Security.Principal;
using System.Text;

namespace NtfyBar.Core;

[SupportedOSPlatform("windows")]
public static class CliWindows
{
    public const string Instance = "NtfyBar";

    public static string InstanceName(string? home) => home is null ? Instance : $"{Instance}-test-{CliProgram.DirectoryKey(home)}";

    // Pipes are machine-wide, but the single-instance mutex belongs to the session.
    public static string PipeName(string directory)
    {
        using var process = Process.GetCurrentProcess();
        return $"{Instance}-commands-{UserSid()}-{CliProgram.DirectoryKey(directory)}-{process.SessionId}";
    }

    public static bool Running(string? home)
    {
        if (!Mutex.TryOpenExisting($@"Local\{InstanceName(home)}-{UserSid()}", out var mutex)) return false;
        mutex.Dispose();
        return true;
    }

    public static IReadOnlySet<string> SystemKeys(bool usage, bool updates)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "launchAtLogin", "sendToMenu" };
        if (usage) keys.Add("usageData");
        if (updates) keys.UnionWith(["updateCheck", "updateInstall"]);
        return keys;
    }

    internal static bool IsLocal(NamedPipeServerStream pipe)
    {
        const int pipeLocal = 229;
        var computer = new StringBuilder(512);
        return !GetNamedPipeClientComputerName(pipe.SafePipeHandle, computer, computer.Capacity) &&
            Marshal.GetLastPInvokeError() == pipeLocal;
    }

    /// <summary>The app of this user. <c>CurrentUserOnly</c> compares with the caller's default owner instead, which is another one in
    /// Git Bash and in a shell started as administrator.</summary>
    internal static bool IsOurs(NamedPipeClientStream pipe)
    {
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
            (owner == user.User || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
    }

    [DllImport("kernel32.dll", EntryPoint = "GetNamedPipeClientComputerNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientComputerName(SafePipeHandle pipe, StringBuilder name, int size);

    internal static void AllowForeground(NamedPipeClientStream pipe)
    {
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var process)) AllowSetForegroundWindow(process);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint process);

    private static string UserSid()
    {
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return user.User?.Value ?? throw new InvalidOperationException("The Windows user has no SID.");
    }
}
