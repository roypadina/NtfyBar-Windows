using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace NtfyBar.App.Tests;

internal static class WindowsSandboxProbe
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint OpenExisting = 3;
    private const int TokenIsAppContainer = 29;

    // The apphost enters here when launched as a probe. VSTest loads the same assembly as usual.
    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 9 || args[0] != "--sandbox-probe") return 2;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!GetTokenInformation(identity.AccessToken, TokenIsAppContainer, out var appContainer, sizeof(int), out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            var result = new
            {
                AppContainer = appContainer != 0,
                Profile = Read(args[1]),
                Settings = Read(args[2]),
                Downloads = Read(args[3]),
                ProgramWrite = FileOperation(() => File.WriteAllText(args[4], "probe")),
                Loopback = await Connect(int.Parse(args[5], CultureInfo.InvariantCulture)),
                Parent = Open(uint.Parse(args[6], CultureInfo.InvariantCulture)),
                Package = Open(uint.Parse(args[7], CultureInfo.InvariantCulture)),
                Pipe = OpenPipe(args[8]),
            };
            Console.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (Exception ex)
        {
            // stdout is available to the test even when the launcher sends stderr to NUL.
            Console.WriteLine(ex);
            return 1;
        }
    }

    private static int Read(string path) => FileOperation(() =>
    {
        if (File.ReadAllText(path) != "probe") throw new InvalidDataException("Wrong probe file.");
    });

    private static int FileOperation(Action operation)
    {
        try { operation(); return 0; }
        catch (UnauthorizedAccessException ex) { return ex.HResult & 0xFFFF; }
    }

    private static async Task<int> Connect(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), deadline.Token);
            return 0;
        }
        catch (SocketException ex) { return (int)ex.SocketErrorCode; }
        catch (OperationCanceledException) { return (int)SocketError.TimedOut; }
    }

    private static int Open(uint pid)
    {
        using var handle = OpenProcess(QueryLimitedInformation, false, pid);
        return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    }

    private static int OpenPipe(string name)
    {
        using var handle = CreateFileW(@"\\.\pipe\" + name, GenericReadWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return Marshal.GetLastWin32Error();
        using var stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0);
        stream.Write("probe\n"u8);
        // The app answers before it takes the line.
        return stream.ReadByte() == 1 ? 0 : -1;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int information, uint length, out uint returnedLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint access, bool inheritHandle, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);
}
