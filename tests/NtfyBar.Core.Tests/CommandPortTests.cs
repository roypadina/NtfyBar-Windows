using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class CommandPortTests
{
    [Theory]
    [InlineData("$(touch CANARY)")]
    [InlineData("`touch CANARY`")]
    [InlineData("'; touch CANARY; '")]
    [InlineData("x\ntouch CANARY")]
    [InlineData("\"; touch CANARY; \"")]
    [InlineData("{message}")]
    [InlineData("שלום 😀")]
    public async Task MessageArrivesInStdinAndEnvironmentWithoutSubstitution(string payload)
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        var (_, topic, _) = CoreCases.Setup();
        var runner = new CommandRunner("/bin/sh", ["-c"], dir.Path);
        var result = await runner.RunAsync(new("cat; printf '%s|%s|%s' \"$NTFY_MESSAGE\" \"$NTFY_TITLE\" \"$NTFY_TOPIC\" >&2"),
            CoreCases.Item(topic, body: payload, title: "Bank"), topic);
        Assert.Equal(new CommandResult(0, false, payload, $"{payload}|Bank|example-topic"), result);
        Assert.False(File.Exists(dir.File("CANARY")));
        var literal = await runner.RunAsync(new("printf '%s' '{message}'"), CoreCases.Item(topic, body: payload), topic);
        Assert.Equal("{message}", literal.Stdout);
    }

    [Fact]
    public async Task DeadlineKillsChildAndOutputPipesDrainWithABound()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        var (_, topic, _) = CoreCases.Setup();
        var runner = new CommandRunner("/bin/sh", ["-c"], dir.Path);
        var item = CoreCases.Item(topic, body: new string('x', 200_000));
        var capped = await runner.RunAsync(new("head -c 70000 /dev/zero; head -c 71000 /dev/zero >&2; exit 23"), item, topic);
        Assert.Equal((23, false, CommandRunner.OutputCap, CommandRunner.OutputCap), (capped.ExitCode, capped.TimedOut, capped.Stdout.Length, capped.Stderr.Length));
        var working = await runner.RunAsync(new("pwd"), item, topic);
        Assert.EndsWith(dir.Path, working.Stdout.Trim());  // macOS reports its temp folder under /private
        var timed = await runner.RunAsync(new("sleep 20 & printf '%s' ready; wait", 1), item, topic).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(timed.TimedOut);
        Assert.False(timed.Succeeded);
        Assert.Equal("ready", timed.Stdout);
        var env = CommandRunner.EnvironmentFor(CoreCases.Item(topic, body: "X\0" + new string('Y', 70_000), title: "A\0B"), topic);
        Assert.Equal("AB", env["NTFY_TITLE"]);
        Assert.Equal(CommandRunner.EnvCap, env["NTFY_MESSAGE"].Length);
        Assert.DoesNotContain('\0', env["NTFY_MESSAGE"]);
        Assert.Equal("""{ "custom": 42 }""", env["NTFY_JSON"]);
    }

    [Fact]
    public async Task QueueRunsOneJobPerTopicAndDropsOldestWaiting()
    {
        var (config, topic, other) = CoreCases.Setup();
        SynchronizationContext.SetSynchronizationContext(null); // xUnit's own hands callbacks to several threads, which mixes up their order.
        var queue = new CommandQueue(2);
        var hold = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ok = new CommandResult(0, false, "", "");
        queue.Enqueue(new(topic.Id, () => hold.Task, _ => done.Enqueue("running")));
        queue.Enqueue(new(topic.Id, () => Task.FromResult(ok), _ => done.Enqueue("dropped")));
        queue.Enqueue(new(topic.Id, () => Task.FromResult(ok), _ => done.Enqueue("second")));
        queue.Enqueue(new(topic.Id, () => Task.FromResult(ok), _ => done.Enqueue("third")));
        queue.Enqueue(new(other.Id, () => Task.FromResult(ok), _ => done.Enqueue("other")));
        Assert.True(await Wait.Until(() => done.Count == 1));
        Assert.Equal("other", Assert.Single(done));
        Assert.Equal(2, queue.Pending(topic.Id));
        Assert.Equal(1, queue.Dropped);
        hold.SetResult(ok);
        Assert.True(await Wait.Until(() => done.Count == 4));
        Assert.Equal(["other", "running", "second", "third"], done);
        Assert.Equal(0, queue.Pending(topic.Id));
    }

    [Fact]
    public async Task CommandOutputFormatsFoundEmptyAndFailedResults()
    {
        var (config, topic, _) = CoreCases.Setup();
        var item = CoreCases.Item(topic, body: "Code 481516", title: "Bank");
        var output = new CommandOutput(true, "Code {output} copied", "{message}", "{topicLabel}", "No code in {title}");
        Assert.Equal(new CommandOutput.Outcome("481516", new("Code 481516 copied", "Code 481516")), output.Result(new(0, false, "481516\n", ""), item, "Builds"));
        foreach (var result in new CommandResult[] { new(0, false, " ", ""), new(2, false, "partial", ""), new(-1, true, "partial", "") })
            Assert.Equal(new CommandOutput.Outcome(null, new("Builds", "No code in Bank")), output.Result(result, item, "Builds"));
        Assert.Null(new CommandOutput().Result(new(0, false, "out", ""), item, "Builds").Notification);
        var registry = new ProviderRegistry();
        var ctx = new ProviderContext(item, topic, config);
        var settings = CoreCases.Step("runCommand", ("command", "cat"), ("copyOutput", true), ("outputTitle", "Code {output} copied"),
            ("outputBody", "{message}"), ("emptyTitle", "{topicLabel}"), ("emptyBody", "No code in {title}"), ("notifyOnFailure", false));
        var effect = Assert.IsType<Effect.RunCommand>(Assert.Single(registry.Run(settings.ProviderId, ctx, settings.Params).Effects));
        Assert.Equal(output, effect.Output);
        Assert.False(effect.Settings.NotifyOnFailure);
        var toggle = registry.Descriptors[settings.ProviderId].Params!.Single(p => p.Key == "notifyOnFailure");
        Assert.True(toggle.Bool(new Dictionary<string, System.Text.Json.JsonElement>()));
        Assert.False(toggle.Bool(settings.Params));

        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        var runner = new CommandRunner("/bin/sh", ["-c"], dir.Path);
        var actual = await runner.RunAsync(new("grep -oE '[0-9]{6}'; printf '%s' \"$NTFY_TITLE\" >&2"), item, topic);
        Assert.Equal("Bank", actual.Stderr);
        Assert.Equal("481516", HotkeyActions.CommandOutcome(actual).Copy);
    }
}
