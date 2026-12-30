using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NtfyBar.Core;

internal static class CliWire
{
    internal const int MaxBytes = 4_000_000;
    internal const int MaxInput = 2_000_000;
    internal static readonly TimeSpan ExchangeTime = TimeSpan.FromSeconds(1);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal sealed record Request(int V, Guid Id, string[]? Args, string? Input, DateTimeOffset Expires);
    internal static readonly byte[] Accepted = Encode(new { v = 1, accepted = true });

    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    internal static CliAnswer Busy(bool json) => Fail("busy", "NtfyBar is busy. Try again.", json);
    internal static CliAnswer Fail(string code, string message, bool json, int exit = 1) =>
        CliOutput.Error(new(code, message, exit), json);

    // Each connection carries one length-prefixed request and one reply. Partial reads are normal on byte pipes.
    internal static async Task<byte[]> Read(Stream pipe, CancellationToken stop)
    {
        var header = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(header, stop);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0) throw new IOException();
        if (size > MaxBytes) throw new TooLarge();
        var bytes = new byte[size];
        await pipe.ReadExactlyAsync(bytes, stop);
        return bytes;
    }

    internal static async Task Write(Stream pipe, byte[] bytes, CancellationToken stop)
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, stop);
        await pipe.WriteAsync(bytes, stop);
    }

    internal sealed class TooLarge : IOException;
}

public sealed class CliPipeHost : IDisposable
{
    private readonly CancellationTokenSource _closing = new();
    private readonly Dictionary<Guid, Ticket> _tickets = [];
    private readonly Func<CliCommand, string?, CancellationToken, Task<CliAnswer>> _run;
    private readonly Func<bool> _ready;

    private sealed class Ticket
    {
        public byte[]? Answer { get; set; }
        public DateTimeOffset KeepUntil { get; set; } = DateTimeOffset.MaxValue;
    }

    public CliPipeHost(string name, Func<CliCommand, string?, CancellationToken, Task<CliAnswer>> run, Func<bool>? ready = null)
    {
        _run = run;
        _ready = ready ?? (() => true);
        var first = Create(first: true);
        _ = Serve(first, _closing.Token);

        NamedPipeServerStream Create(bool first = false) => new(name, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly |
            (first && OperatingSystem.IsWindows() ? PipeOptions.FirstPipeInstance : PipeOptions.None));

        async Task Serve(NamedPipeServerStream? listener, CancellationToken stop)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        listener ??= Create();
                        await listener.WaitForConnectionAsync(stop).ConfigureAwait(false);
                        var connected = listener;
                        listener = null;
                        try { listener = Create(); }
                        finally { _ = Handle(connected, stop); }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        listener?.Dispose();
                        listener = null;
                        await Task.Delay(100, stop).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally { listener?.Dispose(); }
        }
    }

    private async Task Handle(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using (pipe)
        using (var exchange = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            if (OperatingSystem.IsWindows() && !CliWindows.IsLocal(pipe)) return;
            exchange.CancelAfter(CliWire.ExchangeTime);
            Ticket? start = null;
            CliCommand? command = null;
            string? input = null;
            var json = false;
            try
            {
                byte[] reply;
                try
                {
                    var data = await CliWire.Read(pipe, exchange.Token).ConfigureAwait(false);
                    var request = JsonSerializer.Deserialize<CliWire.Request>(data, CliWire.Json);
                    if (request is null || request.Id == Guid.Empty || request.Args?.Any(arg => arg is null) == true)
                        throw new JsonException();
                    json = request.Args is { } args && CliProgram.WantsJson(args);
                    input = request.Input;
                    if (request.V != 1) reply = CliWire.Encode(CliWire.Fail("failed", "Restart NtfyBar.", json));
                    else if (input is not null && System.Text.Encoding.UTF8.GetByteCount(input) > CliWire.MaxInput)
                        reply = CliWire.Encode(CliWire.Fail("failed", "The input is too large", json));
                    else
                    {
                        lock (_tickets)
                        {
                            var now = DateTimeOffset.UtcNow;
                            foreach (var id in _tickets.Where(pair => pair.Value.KeepUntil <= now).Select(pair => pair.Key).ToArray())
                                _tickets.Remove(id);
                            if (_tickets.TryGetValue(request.Id, out var ticket)) reply = ticket.Answer ?? CliWire.Accepted;
                            else if (request.Args is null) reply = CliWire.Accepted;
                            else if (request.Expires <= now) reply = CliWire.Encode(CliWire.Busy(json));
                            else if (!_ready()) reply = CliWire.Encode(new { v = 1, starting = true });
                            else if (Cli.Parse(request.Args) is var parsed && parsed is CliParsed.Command parsedCommand)
                            {
                                command = parsedCommand.Value;
                                start = new Ticket();
                                _tickets.Add(request.Id, start);
                                reply = CliWire.Accepted;
                            }
                            else
                            {
                                var answer = ((CliParsed.Answer)parsed).Value;
                                reply = CliWire.Encode(answer);
                                _tickets.Add(request.Id, new Ticket { Answer = reply, KeepUntil = now.AddMinutes(10) });
                            }
                        }
                    }
                }
                catch (CliWire.TooLarge) { reply = CliWire.Encode(CliWire.Fail("failed", "The input is too large", json)); }
                catch (JsonException) { reply = CliWire.Encode(CliWire.Fail("failed", "Invalid command request.", json)); }

                await CliWire.Write(pipe, reply, exchange.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                if (start is not null && command is not null)
                    _ = Task.Run(() => Work(start, command, input, stop));
            }
        }
    }

    private async Task Work(Ticket ticket, CliCommand command, string? input, CancellationToken stop)
    {
        CliAnswer answer;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(CliPipeClient.CommandTime(command));
        try { answer = await _run(command, input, limit.Token).ConfigureAwait(false); }
        catch (Exception) { answer = CliWire.Fail("failed", "The command failed.", command.Json); }
        var bytes = CliWire.Encode(answer);
        if (bytes.Length > CliWire.MaxBytes)
            bytes = CliWire.Encode(CliWire.Fail("failed", "The answer is too large. Use --limit", command.Json));
        lock (_tickets)
        {
            ticket.Answer = bytes;
            ticket.KeepUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        }
    }

    public void Dispose() => _closing.Cancel();
}

public static class CliPipeClient
{
    internal static TimeSpan CommandTime(CliCommand? command) => TimeSpan.FromSeconds(command switch
    {
        { Verb: "send" or "--send" or "compose" } => 600,
        { Verb: "servers", Subcommand: "test" } => 20,
        _ => 10,
    });

    public static async Task<CliAnswer> Send(string name, string[] args, string? input, Func<bool> running,
        Action? launch = null, TimeSpan? timeout = null, Guid? id = null, int version = 1, DateTimeOffset? expires = null)
    {
        var json = CliProgram.WantsJson(args);
        var command = Cli.Parse(args) is CliParsed.Command parsed ? parsed.Value : null;
        var wait = timeout ?? CommandTime(command);
        var watch = Stopwatch.StartNew();
        var request = new CliWire.Request(version, id ?? Guid.NewGuid(), args, input, expires ?? DateTimeOffset.UtcNow + wait);
        var submit = CliWire.Encode(request);
        if (submit.Length > CliWire.MaxBytes || input is not null && System.Text.Encoding.UTF8.GetByteCount(input) > CliWire.MaxInput)
            return CliWire.Fail("failed", "The input is too large", json);
        var poll = CliWire.Encode(request with { Args = null, Input = null });
        var accepted = false;
        var started = false;
        var contacted = false;
        while (watch.Elapsed < wait)
        {
            var left = wait - watch.Elapsed;
            var limit = left < CliWire.ExchangeTime ? left : CliWire.ExchangeTime;
            var (connected, reply) = await Exchange(name, accepted ? poll : submit, limit, !accepted && command?.Verb is ("compose" or "--send")).ConfigureAwait(false);
            contacted |= connected;
            if (reply is { } response)
            {
                if (response.TryGetProperty("v", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var v))
                {
                    if (v != 1) return CliWire.Fail("failed", "Restart NtfyBar.", json);
                    if (response.TryGetProperty("accepted", out var ack) && ack.ValueKind == JsonValueKind.True) accepted = true;
                    else if (response.TryGetProperty("exit", out var exit) && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var code) && code is >= 0 and <= 3 &&
                        response.TryGetProperty("out", out var output) && output.ValueKind == JsonValueKind.String &&
                        response.TryGetProperty("err", out var error) && error.ValueKind == JsonValueKind.String)
                        return new(output.GetString()!, error.GetString()!, code);
                }
            }
            if (!started && !contacted)
            {
                if (running()) return CliWire.Busy(json);
                if (launch is null) return CliWire.Fail("not-running", "NtfyBar is not running. Open it and try again.", json, 3);
                try { launch(); started = true; }
                catch (Exception) { return CliWire.Fail("failed", "Couldn't start NtfyBar.", json); }
            }
            left = wait - watch.Elapsed;
            if (left > TimeSpan.Zero)
                await Task.Delay(left < TimeSpan.FromMilliseconds(60) ? left : TimeSpan.FromMilliseconds(60)).ConfigureAwait(false);
        }
        return accepted ? CliWire.Fail("failed", "NtfyBar took this and did not answer. Look before you try again.", json) : CliWire.Busy(json);
    }

    private static async Task<(bool Connected, JsonElement? Reply)> Exchange(string name, byte[] bytes, TimeSpan time, bool openWindow)
    {
        using var stop = new CancellationTokenSource(time);
        var connected = false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(stop.Token).ConfigureAwait(false);
            connected = true;
            if (openWindow && OperatingSystem.IsWindows()) CliWindows.AllowForeground(pipe);
            await CliWire.Write(pipe, bytes, stop.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await CliWire.Read(pipe, stop.Token).ConfigureAwait(false));
            return (true, doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or JsonException or InvalidOperationException) { return (connected, null); }
    }
}
