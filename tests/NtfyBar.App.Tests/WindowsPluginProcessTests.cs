using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using NtfyBar.App;
using NtfyBar.Core;

namespace NtfyBar.App.Tests;

public sealed class WindowsPluginProcessTests
{
    [Fact]
    public async Task ThePackagedExecutableStartsInTheJobAndClosesWhenTheJobCloses()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "NtfyBar.exe");
        Assert.True(File.Exists(exe));
        using var child = WindowsPluginProcess.Start(exe, PluginHost.Argument);
        using var process = Process.GetProcessById((int)child.Id);
        var limits = child.InspectJob();
        Assert.True(limits.Assigned);
        Assert.Equal(0x2208u, limits.Flags & 0x2208u);
        Assert.Equal(1u, limits.Active);
        Assert.Equal((nuint)(256 * 1024 * 1024), limits.Memory);
        Assert.Equal(0xFFu, limits.Ui);

        await Task.Run(() =>
        {
            const string turn = "879e64df1b7846fdac4491eb09e6028ad";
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
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(process.HasExited);
        child.Dispose();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnOversizedFrameEndsTheActualHost()
    {
        using var child = WindowsPluginProcess.Start(Path.Combine(AppContext.BaseDirectory, "NtfyBar.exe"), PluginHost.Argument);
        using var process = Process.GetProcessById((int)child.Id);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, int.MaxValue);
        child.Input.Write(prefix);
        child.Input.Flush();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, process.ExitCode);
    }
}
