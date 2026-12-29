using System.Diagnostics;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

internal static class PluginTestEntry
{
    public static int Main(string[] args) => args switch
    {
        [PluginHost.Argument] => PluginHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput()),
        ["--silent-child"] => Console.OpenStandardInput().ReadByte() == -1 ? 0 : WaitForParent(),
        ["--dead-child"] => 2,
        ["--steady-child"] => SteadyChild(),
        _ => 1,
    };

    private static int SteadyChild()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        while (PluginWire.Read(input) is { } frame)
        {
            Thread.Sleep(575);
            PluginWire.Write(output, new { type = "result", turn = frame.Field("turn").Text(), result = true });
        }
        return 0;
    }

    private static int WaitForParent()
    {
        using var input = Console.OpenStandardInput();
        var buffer = new byte[4096];
        while (input.Read(buffer) > 0) { }
        return 0;
    }
}

/// <summary>Tests with child processes run by themselves: they would starve the tests that measure time.</summary>
[CollectionDefinition(PluginTestProcess.Alone, DisableParallelization = true)]
public sealed class PluginProcessCollection;

internal sealed class PluginTestProcess : IPluginProcess
{
    internal const string Alone = "Plugin processes";

    private readonly Process _process;
    private int _disposed;

    internal PluginTestProcess(string mode = PluginHost.Argument)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var root = Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
        var dotnet = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var info = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment.Clear();
        info.Environment["DOTNET_GCHeapHardLimit"] = "8000000";
        info.Environment["DOTNET_EnableDiagnostics"] = "0";
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.ArgumentList.Add(typeof(PluginTestEntry).Assembly.Location);
        info.ArgumentList.Add(mode);
        _process = Process.Start(info) ?? throw new InvalidOperationException("Child didn't start");
        Input = _process.StandardInput.BaseStream;
        Output = _process.StandardOutput.BaseStream;
        // A real process may emit a fatal allocation diagnostic. Drain only its own stderr.
        _process.BeginErrorReadLine();
    }

    public Stream Input { get; }
    public Stream Output { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (!_process.HasExited) _process.Kill(); }
        catch (InvalidOperationException) { }
        _process.WaitForExit(1000);
        _process.Dispose();
    }
}
