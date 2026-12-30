using System.Diagnostics;
using System.Reflection;
using System.Text;
using NtfyBar.Core;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
#if DEBUG
        const bool debug = true;
#else
        const bool debug = false;
#endif
        Console.OutputEncoding = new UTF8Encoding(false);
        var assembly = typeof(Program).Assembly;
        var version = assembly.GetName().Version?.ToString(3) ?? "";
        var built = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToLookup(item => item.Key, item => item.Value);
        bool Has(string key) => built[key].Any(value => !string.IsNullOrWhiteSpace(value));
        var systemKeys = CliWindows.SystemKeys(Has("KitFeedbackEndpoint"), Has("KitUpdateFeed") && Has("KitUpdateKey"));
        var answer = await CliProgram.Run(args, Environment.GetEnvironmentVariable(CliProgram.HomeVariable), debug, version,
            Console.OpenStandardInput, CliWindows.PipeName, CliWindows.Running, StartApp, systemKeys,
            requireHome: Environment.GetEnvironmentVariable("NTFYBAR_TEST") == "1");
        Console.Out.Write(answer.Out);
        Console.Error.Write(answer.Err);
        return answer.Exit;
    }

    private static void StartApp()
    {
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        var program = Path.Combine(folder, "NtfyBar.exe");
        using var child = Process.Start(new ProcessStartInfo(program, "--background") { WorkingDirectory = folder });
    }
}
