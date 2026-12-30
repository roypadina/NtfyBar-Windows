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
        var server = Reply();
        var answer = await CliPipeClient.Send(name, ["status"], null, () => true, timeout: TimeSpan.FromSeconds(5));
        await server;
        Assert.Equal("late but complete\n", answer.Out);

        async Task Reply()
        {
            await first.WaitForConnectionAsync(limit.Token);
            await CliWire.Read(first, limit.Token);
            using var second = Listener();
            await CliWire.Write(first, CliWire.Accepted, limit.Token);
            await second.WaitForConnectionAsync(limit.Token);
            await CliWire.Read(second, limit.Token);
            using var third = Listener();
            await CliWire.Write(second, Encoding.UTF8.GetBytes("not JSON"), limit.Token);
            await third.WaitForConnectionAsync(limit.Token);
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
