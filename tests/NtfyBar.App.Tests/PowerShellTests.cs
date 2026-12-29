using NtfyBar.Core;

namespace NtfyBar.App.Tests;

public class PowerShellTests
{
    [Fact]
    public async Task EncodedPowerShellKeepsStdinAsDataAndPreservesUnicodeAndExitCode()
    {
        var topic = new TopicConfig { Topic = "example-topic" };
        var message = SettingsRules.Example(topic, "Test", "'plain sample text'", 3);
        var runner = new CommandRunner(workingDirectory: AppContext.BaseDirectory);
        var sentinel = await runner.RunAsync(new("-"), message, topic);
        Assert.False(sentinel.Succeeded);
        Assert.DoesNotContain("plain sample text", sentinel.Stdout);
        var result = await runner.RunAsync(new("""
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            [Console]::Out.Write("שלום " + [Console]::In.ReadToEnd())
            Write-Error $env:NTFY_TOPIC
            exit 23
            """), message, topic);
        Assert.Equal(23, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal("שלום 'plain sample text'", result.Stdout);
        Assert.Contains("example-topic", result.Stderr);
        Assert.DoesNotContain("CLIXML", result.Stderr);
        Assert.DoesNotContain("<Objs", result.Stderr);
    }
}
