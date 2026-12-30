using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public sealed class CliIntegrationTests
{
    private static readonly CliContext Context = new(DateTimeOffset.UtcNow, TimeZoneInfo.Utc,
        Guid.NewGuid, TopicConfig.RandomName, Directory.Exists);

    private static CliCommand Parse(params string[] args) => Assert.IsType<CliParsed.Command>(Cli.Parse(args)).Value;

    [Fact]
    public async Task PipeServesConcurrentCallsWithAnIdleClientAndRepeatsAreOnlyRunOnce()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        var runs = 0;
        using var host = new CliPipeHost(name, async (_, _, stop) =>
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(50, stop);
            return new("done\n");
        });
        using var idle = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await idle.ConnectAsync(5000);
        var id = Guid.NewGuid();
        var calls = Enumerable.Range(0, 12).Select(_ =>
            CliPipeClient.Send(name, ["status"], null, () => true, id: id));
        Assert.All(await Task.WhenAll(calls), reply => Assert.Equal("done\n", reply.Out));
        Assert.Equal(1, runs);
        Assert.Equal("done\n", (await CliPipeClient.Send(name, ["status"], null, () => true, id: id)).Out);
        Assert.Equal(1, runs);
        var separate = Enumerable.Range(0, 12).Select(_ => CliPipeClient.Send(name, ["status"], null, () => true));
        Assert.All(await Task.WhenAll(separate), reply => Assert.Equal("done\n", reply.Out));
        Assert.Equal(13, runs);
    }

    [Fact]
    public async Task PipeReportsClosedBusyTooLargeAndVersionWithoutRunningACommand()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(3, (await CliPipeClient.Send(name, ["status"], null, () => false)).Exit);
        Assert.Contains("busy", (await CliPipeClient.Send(name, ["status"], null, () => true,
            timeout: TimeSpan.FromMilliseconds(300))).Err);
        using var host = new CliPipeHost(name, (_, _, _) => throw new InvalidOperationException());
        Assert.Contains("too large", (await CliPipeClient.Send(name, ["status"], new string('a', 4_000_001), () => true)).Err);
        Assert.Contains("Restart NtfyBar.", (await CliPipeClient.Send(name, ["status"], null, () => true, version: 2)).Err);
        Assert.Contains("busy", (await CliPipeClient.Send(name, ["status"], null, () => true,
            expires: DateTimeOffset.UnixEpoch)).Err);
    }

    [Fact]
    public async Task AcceptedCommandWithNoAnswerEndsWithTheAcceptedTimeout()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        using var host = new CliPipeHost(name, async (_, _, stop) =>
        {
            await Task.Delay(Timeout.Infinite, stop);
            return new();
        });
        Assert.Contains("took this and did not answer", (await CliPipeClient.Send(name, ["status"], null, () => true,
            timeout: TimeSpan.FromSeconds(1))).Err);
    }

    [Fact]
    public async Task MalformedAndOversizedFramesEndOnlyTheirOwnCalls()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        using var host = new CliPipeHost(name, (_, _, _) => Task.FromResult(new CliAnswer("done\n")));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var invalid = await Raw(Encoding.UTF8.GetBytes("not a request"), 13);
        Assert.Contains("Invalid command request.", invalid);
        var oversized = await Raw([], CliWire.MaxBytes + 1);
        Assert.Contains("The input is too large", oversized);
        Assert.Equal("done\n", (await CliPipeClient.Send(name, ["status"], null, () => true)).Out);

        async Task<string> Raw(byte[] bytes, int size)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(stop.Token);
            await CliWire.Read(pipe, stop.Token);
            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, size);
            await pipe.WriteAsync(header, stop.Token);
            await pipe.WriteAsync(bytes, stop.Token);
            return Encoding.UTF8.GetString(await CliWire.Read(pipe, stop.Token));
        }
    }

    [Fact]
    public async Task AFailedPollAfterAcceptanceIsRetried()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        NamedPipeServerStream Listener() => new(name, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using var first = Listener();
        var instance = Guid.NewGuid();
        var hello = CliWire.Encode(new CliWire.Hello(1, instance));
        var server = Reply();
        var answer = await CliPipeClient.Send(name, ["status"], null, () => true, timeout: TimeSpan.FromSeconds(5));
        await server;
        Assert.Equal("late but complete\n", answer.Out);

        async Task Reply()
        {
            await first.WaitForConnectionAsync(limit.Token);
            await CliWire.Write(first, hello, limit.Token);
            await CliWire.Read(first, limit.Token);
            using var second = Listener();
            await CliWire.Write(first, CliWire.Acceptance(instance), limit.Token);
            await second.WaitForConnectionAsync(limit.Token);
            await CliWire.Write(second, hello, limit.Token);
            await CliWire.Read(second, limit.Token);
            using var third = Listener();
            await CliWire.Write(second, Encoding.UTF8.GetBytes("not JSON"), limit.Token);
            await third.WaitForConnectionAsync(limit.Token);
            await CliWire.Write(third, hello, limit.Token);
            var bytes = await CliWire.Read(third, limit.Token);
            Assert.Null(JsonSerializer.Deserialize<CliWire.Request>(bytes, CliWire.Json)!.Args);
            await CliWire.Write(third, CliWire.Encode(new CliAnswer("late but complete\n")), limit.Token);
        }
    }

    [Fact]
    public void MadeUpHomeAndSendFilesResolveLinksBeforeTakingTheParent()
    {
        if (OperatingSystem.IsWindows()) return;  // Directory links need privileges that not every runner has.
        using var temp = new TempDir();
        var data = Directory.CreateDirectory(Path.Combine(temp.Path, "data")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(data, "nested")).FullName;
        var link = Path.Combine(temp.Path, "link");
        Directory.CreateSymbolicLink(link, child);
        var file = Path.Combine(data, "private.txt");
        File.WriteAllText(file, "private");
        Assert.Equal(CliPaths.Real(data), CliProgram.Home(Path.Combine(link, ".."), debug: true));
        Assert.False(Engine.CommandFiles([Path.Combine(link, "..", "private.txt")], data));
        Directory.CreateSymbolicLink(Path.Combine(temp.Path, "escape"), Path.GetTempPath());
        Assert.Throws<CliProblem>(() => CliProgram.Home(Path.Combine(temp.Path, "escape"), debug: true));
    }

    [Fact]
    public async Task AReplyLostAfterSubmissionIsUncertain()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        using var listener = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var call = CliPipeClient.Send(name, ["status"], null, () => true, timeout: TimeSpan.FromSeconds(1));
        await listener.WaitForConnectionAsync(limit.Token);
        await CliWire.Write(listener, CliWire.Encode(new CliWire.Hello(1, Guid.NewGuid())), limit.Token);
        await CliWire.Read(listener, limit.Token);
        listener.Dispose();
        Assert.Contains("took this and did not answer", (await call).Err);
    }

    [Fact]
    public async Task AnUncertainRequestIsNeverSubmittedToAnotherStart()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        using var first = new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var call = CliPipeClient.Send(name, ["status"], null, () => true, timeout: TimeSpan.FromSeconds(4));
        await first.WaitForConnectionAsync(limit.Token);
        var initialHello = CliWire.Encode(new CliWire.Hello(1, Guid.NewGuid()));
        await CliWire.Write(first, initialHello, limit.Token);
        await CliWire.Read(first, limit.Token);

        using var next = new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        first.Dispose();
        await next.WaitForConnectionAsync(limit.Token);
        await CliWire.Write(next, CliWire.Encode(new CliWire.Hello(1, Guid.NewGuid())), limit.Token);
        Assert.Contains("took this and did not answer", (await call).Err);
        Assert.Equal(0, await next.ReadAsync(new byte[1], limit.Token));
    }

    [Fact]
    public async Task EvictingAnAnswerDoesNotForgetItsId()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        var runs = 0;
        using var host = new CliPipeHost(name, (_, _, _) => Task.FromResult(new CliAnswer($"{Interlocked.Increment(ref runs)}")));
        var first = Guid.NewGuid();
        Assert.Equal("1", (await CliPipeClient.Send(name, ["status"], null, () => true, id: first)).Out);
        var newer = Enumerable.Range(0, 50).Select(_ => CliPipeClient.Send(name, ["status"], null, () => true));
        Assert.All(await Task.WhenAll(newer), answer => Assert.Equal(0, answer.Exit));
        var repeated = await CliPipeClient.Send(name, ["status"], null, () => true, id: first, timeout: TimeSpan.FromSeconds(1));
        Assert.Contains("took this and did not answer", repeated.Err);
        Assert.Equal(51, runs);
    }

    [Fact]
    public async Task AtMostOneHundredCommandsArePending()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        var started = 0;
        using var allStarted = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new CliPipeHost(name, async (_, _, stop) =>
        {
            if (Interlocked.Increment(ref started) == 100) allStarted.Release();
            await release.Task.WaitAsync(stop);
            return new("done");
        });
        // A send may take minutes, so a slow machine does not end the first ones before the last arrives.
        var batch = Enumerable.Range(0, 100).Select(_ =>
            CliPipeClient.Send(name, ["send", "--topic", "Notes", "--text", "x"], null, () => true)).ToArray();
        try
        {
            Assert.True(await allStarted.WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.Contains("busy", (await CliPipeClient.Send(name, ["status"], null, () => true,
                timeout: TimeSpan.FromMilliseconds(600))).Err);
            Assert.Equal(100, started);
        }
        finally { release.TrySetResult(); await Task.WhenAll(batch); }
    }

    [Theory]
    [InlineData("config.json")]
    [InlineData("rules.json")]
    public void LosingAKnownSettingsFileRefusesTheTransaction(string name)
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        store.SaveConfig(new AppConfig { Servers = [] });
        store.SaveRules(new());
        using var engine = new Engine(store);
        Assert.True(engine.Start());
        var path = Path.Combine(temp.Path, name);
        File.Delete(path);
        Assert.True(engine.ReloadIfChangedOnDisk());
        var error = Assert.Throws<CliProblem>(() => engine.CommandChange(state =>
            Cli.Run(Parse("settings", "set", "publish.title", "changed"), null, state with { Live = new() }, Context)));
        Assert.Equal($"{name} can't be read.", error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ARuleWithoutAnIdKeepsItsRunningId()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        File.WriteAllText(store.RulesPath, """{"rules":[{"name":"fixture","conditions":[{"providerId":"builtin.priority","params":{"value":3}}]}]}""");
        using var engine = new Engine(store);
        Assert.True(engine.Start());
        var id = Assert.Single(engine.Rules.Rules).Id;
        engine.CommandChange(state =>
        {
            Assert.Equal(id, Assert.Single(state.Rules).Id);
            return new CliOutcome.Answer(new());
        });
    }

    [Fact]
    public void DanglingSettingsLinksAreUnreadable()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        File.CreateSymbolicLink(store.ConfigPath, Path.Combine(temp.Path, "missing.json"));
        Assert.Equal("config.json can't be read.", Assert.Throws<CliProblem>(() => CliState.Saved(temp.Path)).Message);
        using var engine = new Engine(store);
        Assert.Equal("config.json can't be read.", Assert.Throws<CliProblem>(() =>
            engine.CommandChange(_ => new CliOutcome.Answer(new()))).Message);
    }

    [Fact]
    public void ADataFolderLinkProtectsItsTargetOutsideTheFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var data = Directory.CreateDirectory(Path.Combine(temp.Path, "data")).FullName;
        var target = Path.Combine(temp.Path, "private.json");
        File.WriteAllText(target, "synthetic");
        File.CreateSymbolicLink(Path.Combine(data, "config.json"), target);
        Assert.False(Engine.CommandFiles([target], data));
    }

    [Fact]
    public void CommandTransactionRechecksBothFilesAndKeepsAnUnreadableFile()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        store.SaveConfig(new());
        using var engine = new Engine(store);
        CliOutcome Change(CliState state) => Cli.Run(Parse("settings", "set", "publish.title", "new"), null, state with { Live = new() }, Context);
        var original = File.ReadAllBytes(store.ConfigPath);

        Assert.Equal("busy", Assert.Throws<CliProblem>(() => engine.CommandChange(state =>
        {
            File.WriteAllText(store.RulesPath, "{}");
            return Change(state);
        })).Code);
        Assert.Equal(original, File.ReadAllBytes(store.ConfigPath));
        File.WriteAllText(store.RulesPath, "{ broken");
        Assert.Equal("rules.json can't be read.", Assert.Throws<CliProblem>(() => engine.CommandChange(Change)).Message);
        Assert.Equal("{ broken", File.ReadAllText(store.RulesPath));
        Assert.Equal(original, File.ReadAllBytes(store.ConfigPath));

        store.SaveRules(new());
        Assert.IsType<CliOutcome.SaveConfig>(engine.CommandChange(Change));
        Assert.Equal("new", engine.Config.Publish.Title);
        Assert.Equal("new", store.LoadConfig()!.Publish.Title);
    }

    [Fact]
    public async Task ProgramReadsUtf8OnlyWhenRequestedAndExportsToANewFile()
    {
        using var temp = new TempDir();
        var content = "Two \"quotes\" שלום 中文\n";
        using var input = new MemoryStream([0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes(content)]);
        Assert.Null(await CliProgram.ReadInput(null, () => throw new InvalidOperationException()));
        Assert.Equal(content, await CliProgram.ReadInput(new(CliInputKind.Stdin), () => input));
        var oversized = await Assert.ThrowsAsync<CliProblem>(() =>
            CliProgram.ReadInput(new(CliInputKind.Stdin), () => new MemoryStream(new byte[2_000_001])));
        Assert.Equal("The input is too large", oversized.Message);
        var invalid = await Assert.ThrowsAsync<CliProblem>(() =>
            CliProgram.ReadInput(new(CliInputKind.Stdin), () => new MemoryStream([0xff])));
        Assert.Equal("The input must be UTF-8.", invalid.Message);
        Assert.Throws<CliProblem>(() => CliProgram.Home(Path.GetTempPath(), debug: true));
        Assert.Equal(CliPaths.Real(temp.Path), CliProgram.Home(temp.Path, debug: true));
        var export = Path.Combine(temp.Path, "export.json");
        CliProgram.Export(content, export);
        Assert.Equal(Encoding.UTF8.GetBytes(content), File.ReadAllBytes(export));
        Assert.Throws<CliProblem>(() => CliProgram.Export("overwrite", export));
        Assert.Equal(content, File.ReadAllText(export));
    }

    [Fact]
    public void DownloadPolicyUsesTheResolvedFolderAndExcludesPrivateLocations()
    {
        using var temp = new TempDir();
        var profile = Directory.CreateDirectory(Path.Combine(temp.Path, "profile")).FullName;
        var downloads = Directory.CreateDirectory(Path.Combine(profile, "Downloads")).FullName;
        var hidden = Directory.CreateDirectory(Path.Combine(profile, ".private", "received")).FullName;
        var appData = Directory.CreateDirectory(Path.Combine(profile, "AppData", "received")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(profile, "app", "received")).FullName;
        string? Check(string path) => CliPaths.DownloadDirectory(path, profile, Path.GetPathRoot(profile)!,
            [Path.Combine(profile, "AppData"), Path.Combine(profile, "app")]);
        Assert.Equal(CliPaths.Real(downloads), Check(downloads));
        Assert.Null(Check(profile));
        Assert.Null(Check(temp.Path));
        Assert.Null(Check(hidden));
        Assert.Null(Check(appData));
        Assert.Null(Check(data));
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(downloads, File.GetAttributes(downloads) | FileAttributes.System);
            try { Assert.Null(Check(downloads)); }
            finally { File.SetAttributes(downloads, File.GetAttributes(downloads) & ~FileAttributes.System); }
        }
        else
        {
            var alias = Path.Combine(profile, "incoming");
            Directory.CreateSymbolicLink(alias, appData);
            Assert.Null(Check(alias));
        }
    }

    [Fact]
    public async Task TestModeAndMadeUpCommandsNeverLookForTheRealApp()
    {
        using var temp = new TempDir();
        string NoName(string _) => throw new InvalidOperationException();
        bool NoLookup(string? _) => throw new InvalidOperationException();
        var noHome = await CliProgram.Run(["--version"], null, false, "1.0", () => Stream.Null, NoName, NoLookup, requireHome: true);
        Assert.Equal(2, noHome.Exit);
        Assert.Contains("NTFYBAR_TEST=1 needs NTFYBAR_HOME.", noHome.Err);
        foreach (var action in new[] { "--background", "--cleanup", "--quit", "--plugin-host", "unrecognized" })
        {
            var isolated = await CliProgram.Run([action], temp.Path, false, "1.0", () => Stream.Null, NoName, NoLookup);
            Assert.Equal(2, isolated.Exit);
        }
    }

    [Fact]
    public void AFailedStartupRulesRevisionCannotBeReusedByACommand()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        store.SaveConfig(new AppConfig { Servers = [] });
        const string invalid = """{"rules":{}}""";
        File.WriteAllText(store.RulesPath, invalid);
        using var engine = new Engine(store);
        Assert.True(engine.Start());
        var command = Parse("rules", "add", "-");
        var error = Assert.Throws<CliProblem>(() => engine.CommandChange(state => Cli.Run(command,
            """{"name":"Example","enabled":false}""", state with { Live = new() }, Context)));
        Assert.Equal("rules.json can't be read.", error.Message);
        Assert.Equal(invalid, File.ReadAllText(store.RulesPath));
        Assert.Empty(engine.Rules.Rules);
    }

    [Fact]
    public void ACommandAppliesAnExternalTopicRemovalBeforeSaving()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        var config = new AppConfig();
        var removed = new TopicConfig { ServerId = config.Servers[0].Id, Topic = "fixture", Enabled = false };
        config.Topics.Add(removed);
        store.SaveConfig(config);
        store.SaveRules(new RulesFile
        {
            Rules = [new Rule("Example") { TopicIds = [removed.Id], Enabled = true }],
        });
        using var engine = new Engine(store, reloadInterval: TimeSpan.FromMinutes(1));
        Assert.True(engine.Start());

        config.Topics.Clear();
        store.SaveConfig(config);
        var command = Parse("settings", "set", "publish.title", "After removal");
        Assert.IsType<CliOutcome.SaveConfig>(engine.CommandChange(snapshot =>
            Cli.Run(command, null, snapshot with { Live = new() }, Context)));

        var saved = Assert.Single(store.LoadRules()!.Rules);
        Assert.Equal([removed.Id], saved.TopicIds);
        Assert.False(saved.Enabled);
        Assert.Equal("After removal", engine.Config.Publish.Title);
    }

    [Fact]
    public async Task ARunningAppWithoutAPipeReturnsBusyBeforeTheSendDeadline()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var answer = await CliPipeClient.Send(name, ["--send", "fixture.txt"], null, () => true, timeout: TimeSpan.FromSeconds(8));
        Assert.Contains("busy", answer.Err);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(7), $"Waited {clock.Elapsed} for the first connection.");
    }

    [Fact]
    public async Task AnAppStartedByTheClientCanTakeMoreThanFiveSeconds()
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = CliPipeClient.Send(name, ["--send", "fixture.txt"], null, () => false, () => launched.TrySetResult(),
            timeout: TimeSpan.FromSeconds(8));
        await launched.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromSeconds(5.1));
        using var host = new CliPipeHost(name, (_, _, _) => Task.FromResult(new CliAnswer("ready")));
        Assert.Equal("ready", (await call).Out);
    }

    [Fact]
    public async Task ProgramUsesOnlySavedFilesInAMadeUpHome()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "config.json"), """{"servers":[],"topics":[]}""");
        var answer = await CliProgram.Run(["status", "--json"], temp.Path, true, "1.0", () => Stream.Null,
            _ => Guid.NewGuid().ToString("N")[..10], _ => false);
        using var status = JsonDocument.Parse(answer.Out);
        Assert.False(status.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal(3, (await CliProgram.Run(["--send", "fixture.txt"], temp.Path, true, "1.0", () => Stream.Null,
            _ => Guid.NewGuid().ToString("N")[..10], _ => false, () => throw new InvalidOperationException())).Exit);
    }

    [Fact]
    public async Task AReservedBatchChecksPermissionsAgainBeforeSendingTheNextFile()
    {
        using var temp = new TempDir();
        var folder = Path.Combine(temp.Path, "data");
        var store = new ConfigStore(folder);
        var config = new AppConfig();
        var topic = new TopicConfig { ServerId = config.Servers[0].Id, Topic = "fixture-private-topic", Label = "Fixture" };
        config.Topics.Add(topic);
        topic.CommandsSendFor = config.CommandIdentity(topic);
        store.SaveConfig(config);
        var file = Path.Combine(temp.Path, "fixture.txt");
        File.WriteAllText(file, "file");
        var handler = new FakeHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var changed = config.Clone();
                changed.Topics[0].CommandsSendFor = null;
                store.SaveConfig(changed);
            }
            return FakeHandler.Json("""{"id":"fixture"}""");
        });
        using var engine = new Engine(store, handler: handler);
        var batch = new CliSend(topic.Id, topic.CommandsSendFor, "ready", null, 3, [], [file], false);
        var oversized = batch with { Text = null, Files = Enumerable.Repeat(file, 11).ToArray() };
        Assert.Equal(CliWorkRefusal.RateLimited, Assert.IsType<CliWorkResult.Send>(
            await engine.SendCommand(oversized, CancellationToken.None)).Reason);
        Assert.Empty(handler.Requests);

        var sent = Assert.IsType<CliWorkResult.Send>(await engine.SendCommand(batch, CancellationToken.None));
        Assert.Equal((1, CliWorkRefusal.TopicChanged), (sent.Sent, sent.Reason));
        Assert.Equal(HttpMethod.Post, Assert.Single(handler.Requests).Method);
        Assert.False(Engine.CommandFiles([store.ConfigPath], folder));
    }

    [Fact]
    public async Task SendDoesNotStartAnotherMessageAfterItsDeadline()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(Path.Combine(temp.Path, "data"));
        var config = new AppConfig();
        var topic = new TopicConfig { ServerId = config.Servers[0].Id, Topic = "fixture", Label = "Notes" };
        config.Topics.Add(topic);
        topic.CommandsSendFor = config.CommandIdentity(topic);
        store.SaveConfig(config);
        var file = Path.Combine(temp.Path, "fixture.txt");
        File.WriteAllText(file, "fixture");
        var now = DateTimeOffset.UtcNow;
        var handler = new FakeHandler(_ => { now += TimeSpan.FromMinutes(10); return FakeHandler.Json("""{"id":"fixture"}"""); });
        using var engine = new Engine(store, handler: handler, clock: () => now);
        var batch = new CliSend(topic.Id, topic.CommandsSendFor, "ready", null, 3, [], [file], false);
        var sent = Assert.IsType<CliWorkResult.Send>(await engine.SendCommand(batch, CancellationToken.None));
        Assert.Equal((1, CliWorkRefusal.Failed), (sent.Sent, sent.Reason));
        Assert.Equal(HttpMethod.Post, Assert.Single(handler.Requests).Method);
    }

    [Fact]
    public void AFailedSaveAndUnreadableSignInLeaveBothFilesIntact()
    {
        using var temp = new TempDir();
        var raw = new ConfigStore(temp.Path);
        var store = new ConfigStore(temp.Path, new BrokenProtector());
        using var engine = new Engine(store);
        var config = new AppConfig();
        var original = config.Publish.Title;
        config.Servers[0].Auth = new() { Type = AuthTypes.Token, Token = "fixture-secret" };
        raw.SaveConfig(config);
        raw.SaveRules(new());
        var rules = File.ReadAllBytes(raw.RulesPath);
        CliOutcome Change(CliState state) => Cli.Run(Parse("settings", "set", "publish.title", "changed"),
            null, state with { Live = new() }, Context);

        var bytes = File.ReadAllBytes(raw.ConfigPath);
        Assert.Equal("Couldn't save NtfyBar's settings.", Assert.Throws<CliProblem>(() => engine.CommandChange(Change)).Message);
        Assert.Equal(bytes, File.ReadAllBytes(raw.ConfigPath));
        Assert.Equal(rules, File.ReadAllBytes(raw.RulesPath));
        Assert.Equal(original, raw.LoadConfig()!.Publish.Title);

        config.Servers[0].Auth.Token = "dpapi:fixture";
        raw.SaveConfig(config);
        bytes = File.ReadAllBytes(raw.ConfigPath);
        var refusal = Assert.IsType<CliOutcome.Answer>(engine.CommandChange(Change)).Value;
        Assert.Contains("A sign-in can't be read", refusal.Err);
        Assert.DoesNotContain("dpapi:fixture", refusal.Err);
        Assert.Equal(bytes, File.ReadAllBytes(raw.ConfigPath));
        Assert.Equal(rules, File.ReadAllBytes(raw.RulesPath));
    }

    [Fact]
    public void HistoryRoundTripsCommandSpellingWithoutGrantingItToOldRows()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Path);
        var config = new AppConfig();
        var server = config.Servers[0];
        server.Url = "HTTPS://EXAMPLE.COM:443/";
        var topic = new TopicConfig { ServerId = server.Id, Topic = "fixture", Label = "Fixture" };
        config.Topics.Add(topic);
        var message = new NtfyMessage { Event = "message", Id = "fixture", Topic = "fixture", Time = 1 };
        var incoming = new IncomingMessage(server.Id, topic, message, ClipKind.Text, Handling.Live, false, DateTimeOffset.UtcNow);
        var old = new RecentItem(incoming with { Message = message with { Id = "old" } }) { ServerAddress = "https://example.com/" };
        var fresh = new RecentItem(incoming) { ServerAddress = old.ServerAddress, CommandAddress = server.CommandAddress };
        store.SaveRecent([old, fresh]);
        var rows = store.LoadRecent(config).ToDictionary(row => row.Id);
        Assert.Null(CliMessage.FromRecent(rows["old"]).Server);
        Assert.Equal("HTTPS://EXAMPLE.COM:443", CliMessage.FromRecent(rows["fixture"]).Server);
    }

    private sealed class BrokenProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => throw new System.Security.Cryptography.CryptographicException();
        public byte[] Unprotect(byte[] sealedBytes) => throw new System.Security.Cryptography.CryptographicException();
    }
}
