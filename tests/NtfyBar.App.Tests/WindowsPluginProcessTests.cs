using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NtfyBar.Core;
using PadinaKit;
using Xunit.Abstractions;

namespace NtfyBar.App.Tests;

public sealed class WindowsPluginProcessTests(ITestOutputHelper output) : IDisposable
{
    private const int AccessDenied = 5;
    private const int FileNotFound = 2;
    private const string Source = "https://plugins.example.invalid/marketplace.json";
    private static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);
    // CI also runs the host test against a published copy in the user's Programs folder.
    private static readonly string Host = Path.Combine(
        Environment.GetEnvironmentVariable("NTFYBAR_PROGRAM") ?? AppContext.BaseDirectory, "NtfyBar.exe");
    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "NtfyBar.App.Tests.exe");
    private readonly DirectoryInfo _profile = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"NtfyBar-Sandbox-Test-{Guid.NewGuid():N}"));
    private readonly string _package = $"com.example.demo-{Guid.NewGuid():N}";
    private string Settings => Path.Combine(_profile.FullName, "AppData", "Roaming", "NtfyBar");
    private string Downloads => Path.Combine(_profile.FullName, "Downloads", "NtfyBar");

    [Fact]
    public async Task ThePackagedHostAnswersInItsJobAndClosesWhenTheJobCloses()
    {
        Assert.True(File.Exists(Host), Host);
        var startup = Stopwatch.StartNew();
        using var child = Start(Host, PluginHost.Argument);
        var limits = child.InspectJob();
        Assert.True(limits.Assigned);
        Assert.Equal(0x2208u, limits.Flags & 0x2208u);
        Assert.Equal(1u, limits.Active);
        Assert.Equal((nuint)(256 * 1024 * 1024), limits.Memory);
        Assert.Equal(0xFFu, limits.Ui);

        try
        {
            await Task.Run(() =>
            {
                var turn = Guid.NewGuid().ToString("N");
                var script = Convert.ToBase64String(Encoding.UTF8.GetBytes("function demo() { return true; }"));
                var request = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "run", turn, id = "com.example.demo", script, revision = 1, preview = false, grants = Array.Empty<string>(),
                    hook = "demo", mode = "condition", arguments = new object[] { new { }, new { } },
                });
                Span<byte> length = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, request.Length);
                child.Input.Write(length);
                child.Input.Write(request);
                child.Input.Flush();
                child.Output.ReadExactly(length);
                var size = BinaryPrimitives.ReadInt32LittleEndian(length);
                Assert.InRange(size, 1, 1024);
                var response = new byte[size];
                child.Output.ReadExactly(response);
                using var result = JsonDocument.Parse(response);
                Assert.Equal(turn, result.RootElement.GetProperty("turn").GetString());
                Assert.True(result.RootElement.GetProperty("result").GetBoolean());
            }).WaitAsync(HostTimeout);
        }
        finally
        {
            output.WriteLine($"Fresh host start and first response attempt: {startup.Elapsed.TotalMilliseconds:F0} ms, {Status(child.ExitCode)}");
        }

        Assert.Null(child.ExitCode);
        using var process = Process.GetProcessById((int)child.Id);
        _ = process.SafeHandle;
        child.Dispose();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AnOversizedFrameEndsTheActualHost()
    {
        using var child = Start(Host, PluginHost.Argument, preview: true);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, int.MaxValue);
        child.Input.Write(prefix);
        child.Input.Flush();
        Assert.True(await Task.Run(() => child.WaitForExit((uint)HostTimeout.TotalMilliseconds)));
        var exitCode = child.ExitCode;
        Assert.True(exitCode == 2, Status(exitCode));
    }

    [Fact]
    public async Task AppContainerDeniesUserFilesProgramWritesLoopbackAndProcessAndPipeAccess()
    {
        var profileFile = Path.Combine(_profile.FullName, "user.txt");
        var settingsFile = Path.Combine(Settings, "config.json");
        var downloadFile = Path.Combine(Downloads, "attachment.txt");
        Directory.CreateDirectory(Settings);
        Directory.CreateDirectory(Downloads);
        foreach (var file in new[] { profileFile, settingsFile, downloadFile }) File.WriteAllText(file, "probe");

        var instanceName = $"NtfyBar-Sandbox-Test-{Guid.NewGuid():N}";
        var programFile = Path.Combine(AppContext.BaseDirectory, instanceName);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        // Exercise the same server and ACL as NtfyBar's start requests with a unique test instance.
        var pipeReceived = Channel.CreateUnbounded<string>();
        using var server = SingleInstance.Claim(instanceName, "control", message => pipeReceived.Writer.TryWrite(message));
        Assert.NotNull(server);
        var pipeName = (string)typeof(SingleInstance).GetMethod("PipeName", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [$"{instanceName}-{WindowsIdentity.GetCurrent().User}"])!;
        // Keep a worker for a distinct package alive for both runs.
        using var first = Start(Host, PluginHost.Argument);
        var args = new[] { "--sandbox-probe", profileFile, settingsFile, downloadFile, programFile, port,
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture), first.Id.ToString(CultureInfo.InvariantCulture), pipeName };
        try
        {
            var info = new ProcessStartInfo(Probe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using (var control = Process.Start(info)!)
            {
                try
                {
                    var read = control.StandardOutput.ReadToEndAsync();
                    var error = control.StandardError.ReadToEndAsync();
                    await control.WaitForExitAsync().WaitAsync(ProbeTimeout);
                    var report = ReadReport(await read, unchecked((uint)control.ExitCode), "Outside the container", await error);
                    Assert.False(report.AppContainer);
                    Assert.Equal(new ProbeReport(false, 0, 0, 0, 0, 0, 0, 0, 0), report);
                }
                finally
                {
                    if (!control.HasExited) control.Kill();
                }
            }
            using (await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(1))) { }
            Assert.Equal("probe", await pipeReceived.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal("probe", File.ReadAllText(programFile));
            File.Delete(programFile);
            Assert.Null(first.ExitCode);

            var command = string.Join(" ", args.Select(arg => $"\"{arg}\""));
            using var child = Start(Probe, command, id: _package + "-other");
            using var reader = new StreamReader(child.Output);
            var readProbe = Task.Run(reader.ReadToEnd);
            Assert.True(await Task.Run(() => child.WaitForExit((uint)ProbeTimeout.TotalMilliseconds)));
            var blocked = ReadReport(await readProbe.WaitAsync(TimeSpan.FromSeconds(1)), child.ExitCode, "Inside the container");
            Assert.True(blocked.AppContainer);
            Assert.Equal(AccessDenied, blocked.Profile);
            Assert.Equal(AccessDenied, blocked.Settings);
            Assert.Equal(AccessDenied, blocked.Downloads);
            Assert.Equal(AccessDenied, blocked.ProgramWrite);
            Assert.False(File.Exists(programFile));
            Assert.Contains(blocked.Loopback, new[] { (int)SocketError.AccessDenied, (int)SocketError.ConnectionRefused, (int)SocketError.TimedOut });
            Assert.False(listener.Pending());
            Assert.Equal(AccessDenied, blocked.Parent);
            Assert.Equal(AccessDenied, blocked.Package);
            Assert.Contains(blocked.Pipe, new[] { FileNotFound, AccessDenied });
            Assert.Null(first.ExitCode);

            // Verify the live pipe server still accepts a full-trust client after the denial.
            using var after = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            await after.ConnectAsync(1_000);
            after.Write("after\n"u8);
            Assert.Equal("after", await pipeReceived.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { File.Delete(programFile); }
    }

    [Fact]
    public void RefusesToStartIfSettingsAreExposedToAppContainers()
    {
        Directory.CreateDirectory(Settings);
        var dir = new DirectoryInfo(Settings);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"),
            FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        dir.SetAccessControl(acl);
        var error = Assert.Throws<IOException>(() =>
        {
            using var child = Start(Host, PluginHost.Argument);
        });
        Assert.Contains("AppContainer access on the settings folder", error.Message);
    }

    public void Dispose()
    {
        try
        {
            PluginAppContainer.RemovePackage(_package, Source);
            PluginAppContainer.RemovePackage(_package + "-other", Source);
        }
        finally { _profile.Delete(recursive: true); }
    }

    private WindowsPluginProcess Start(string executable, string arguments, bool preview = false, string? id = null) =>
        WindowsPluginProcess.Start(executable, arguments, id ?? _package, Source, preview, Downloads, Settings);

    private ProbeReport ReadReport(string result, uint? exitCode, string stage, string error = "")
    {
        output.WriteLine($"{stage} ({Status(exitCode)}): {result}{error}");
        Assert.True(exitCode == 0, $"{stage}: {Status(exitCode)}\n{result}\n{error}");
        return JsonSerializer.Deserialize<ProbeReport>(result)!;
    }

    private static string Status(uint? code) => code.HasValue ? $"exit 0x{code:X8}" : "still running";

    private sealed record ProbeReport(bool AppContainer, int Profile, int Settings, int Downloads, int ProgramWrite,
        int Loopback, int Parent, int Package, int Pipe);
}
