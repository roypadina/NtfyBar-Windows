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

    internal sealed record Request(int V, Guid Id, string[]? Args, string? Input, DateTimeOffset Expires, Guid Instance = default);
    internal sealed record Hello(int V, Guid Instance);
    internal static byte[] Acceptance(Guid instance) => Encode(new { v = 1, accepted = true, instance });
    internal static readonly byte[] WrongInstance = Encode(new { v = 1, wrongInstance = true });
    internal static readonly byte[] Declined = Encode(new { v = 1, declined = true });
    internal static readonly byte[] Starting = Encode(new { v = 1, starting = true });
    internal static readonly byte[] Forgotten = Encode(new { v = 1, forgotten = true });

    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    internal static CliAnswer MissingAnswer(bool json) =>
        Fail("failed", "NtfyBar took this and did not answer. Look before you try again.", json);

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
    private readonly Queue<Guid> _completed = new(), _answers = new();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly byte[] _hello, _accepted;
    private int _pending;
    private readonly Func<CliCommand, string?, CancellationToken, Task<CliAnswer>> _run;
    private readonly Func<bool> _ready;

    private sealed class Ticket
    {
        public byte[]? Answer { get; set; }
        public long? FinishedAt { get; set; }
    }

    public CliPipeHost(string name, Func<CliCommand, string?, CancellationToken, Task<CliAnswer>> run, Func<bool>? ready = null)
    {
        _hello = CliWire.Encode(new CliWire.Hello(1, _instance));
        _accepted = CliWire.Acceptance(_instance);
        _run = run;
        _ready = ready ?? (() => true);
        var first = Create(first: true);
        _ = Serve(first, _closing.Token);
        // Several commands at once: while one listener makes its next pipe, the others take the callers.
        for (var i = 1; i < 4; i++) _ = Serve(null, _closing.Token);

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
            var id = Guid.Empty;
            var expires = DateTimeOffset.MinValue;
            try
            {
                await CliWire.Write(pipe, _hello, exchange.Token).ConfigureAwait(false);
                byte[] reply;
                try
                {
                    var data = await CliWire.Read(pipe, exchange.Token).ConfigureAwait(false);
                    var request = JsonSerializer.Deserialize<CliWire.Request>(data, CliWire.Json);
                    if (request is null || request.Id == Guid.Empty || request.Args?.Any(arg => arg is null) == true)
                        throw new JsonException();
                    json = request.Args is { } args && CliProgram.WantsJson(args);
                    (id, input, expires) = (request.Id, request.Input, request.Expires);
                    if (request.V != 1) reply = CliWire.Encode(CliWire.Fail("failed", "Restart NtfyBar.", json));
                    else if (request.Instance != _instance) reply = CliWire.WrongInstance;
                    else if (input is not null && System.Text.Encoding.UTF8.GetByteCount(input) > CliWire.MaxInput)
                        reply = CliWire.Encode(CliWire.Fail("failed", "The input is too large", json));
                    else
                    {
                        lock (_tickets)
                        {
                            Prune();
                            if (_tickets.TryGetValue(id, out var ticket))
                                reply = ticket.FinishedAt is null ? _accepted : ticket.Answer ?? CliWire.Forgotten;
                            else if (request.Args is null) reply = CliWire.Forgotten;
                            else if (expires <= DateTimeOffset.UtcNow || _pending >= 100) reply = CliWire.Declined;
                            else if (!_ready()) reply = CliWire.Starting;
                            else if (Cli.Parse(request.Args) is var parsed && parsed is CliParsed.Command parsedCommand)
                            {
                                command = parsedCommand.Value;
                                start = new Ticket();
                                _tickets.Add(id, start);
                                _pending++;
                                reply = _accepted;
                            }
                            else reply = CliWire.Encode(((CliParsed.Answer)parsed).Value);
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
                    _ = Task.Run(() => Work(id, start, command, input, expires, stop));
            }
        }
    }

    private void Prune()
    {
        while (_completed.TryPeek(out var id) && Stopwatch.GetElapsedTime(_tickets[id].FinishedAt!.Value) >= TimeSpan.FromMinutes(10))
            _tickets.Remove(_completed.Dequeue());
        while (_answers.TryPeek(out var id) && !_tickets.ContainsKey(id)) _answers.Dequeue();
        if (_answers.Count > 50) _tickets[_answers.Dequeue()].Answer = null;
    }

    private async Task Work(Guid id, Ticket ticket, CliCommand command, string? input, DateTimeOffset expires,
        CancellationToken stop)
    {
        CliAnswer answer;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var remaining = expires - DateTimeOffset.UtcNow;
        var maximum = CliPipeClient.CommandTime(command);
        if (remaining <= TimeSpan.Zero) limit.Cancel();
        else limit.CancelAfter(remaining < maximum ? remaining : maximum);
        try
        {
            limit.Token.ThrowIfCancellationRequested();
            answer = await _run(command, input, limit.Token).ConfigureAwait(false);
        }
        catch (Exception) { answer = CliWire.Fail("failed", "The command failed.", command.Json); }
        var bytes = CliWire.Encode(answer);
        if (bytes.Length > CliWire.MaxBytes)
            bytes = CliWire.Encode(CliWire.Fail("failed", "The answer is too large. Use --limit", command.Json));
        lock (_tickets)
        {
            ticket.Answer = bytes;
            ticket.FinishedAt = Stopwatch.GetTimestamp();
            _pending--;
            _completed.Enqueue(id);
            _answers.Enqueue(id);
            Prune();
        }
    }

    public void Dispose() => _closing.Cancel();
}

public static class CliPipeClient
{
    internal static TimeSpan CommandTime(CliCommand? command) => TimeSpan.FromSeconds(command switch
    {
        { Verb: "send" or "--send" } => 600,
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
        var poll = request with { Args = null, Input = null };
        var accepted = false;
        var started = false;
        var contacted = false;
        var ready = false;
        Guid? submittedTo = null;
        while (Remaining() is var left && left > TimeSpan.Zero)
        {
            var limit = left < AttemptTime ? left : AttemptTime;
            var attempt = await Exchange(name, accepted ? poll : request, limit, submittedTo,
                !accepted && command?.Verb is ("compose" or "--send")).ConfigureAwait(false);
            contacted |= attempt.Connected;
            ready |= attempt.SubmittedTo is not null;
            if (attempt.NewInstance) return CliWire.MissingAnswer(json);
            if (attempt.WrongVersion) return CliWire.Fail("failed", "Restart NtfyBar.", json);
            if (attempt.Reply is { } response && response.TryGetProperty("v", out var schema) &&
                schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var v))
            {
                if (v != 1) return CliWire.Fail("failed", "Restart NtfyBar.", json);
                if (Flag(response, "wrongInstance") || Flag(response, "forgotten")) return CliWire.MissingAnswer(json);
                if (Flag(response, "declined") && submittedTo is null) return CliWire.Busy(json);
                if (Flag(response, "accepted"))
                {
                    if (!response.TryGetProperty("instance", out var owner) || owner.ValueKind != JsonValueKind.String ||
                        !owner.TryGetGuid(out var instance) || instance != attempt.SubmittedTo) return CliWire.MissingAnswer(json);
                    accepted = true;
                }
                if (response.TryGetProperty("exit", out var exit) && exit.ValueKind == JsonValueKind.Number &&
                    exit.TryGetInt32(out var code) && code is >= 0 and <= 3 &&
                    response.TryGetProperty("out", out var output) && output.ValueKind == JsonValueKind.String &&
                    response.TryGetProperty("err", out var error) && error.ValueKind == JsonValueKind.String)
                    return new(output.GetString()!, error.GetString()!, code);
                if (!Flag(response, "declined") && !Flag(response, "starting")) submittedTo ??= attempt.SubmittedTo;
            }
            else submittedTo ??= attempt.SubmittedTo;

            if (!attempt.Connected && !running())
            {
                if (submittedTo is not null) return CliWire.MissingAnswer(json);
                if (!started && !contacted)
                {
                    if (launch is null) return CliWire.Fail("not-running", "NtfyBar is not running. Open it and try again.", json, 3);
                    try
                    {
                        launch();
                        started = true;
                        watch.Restart();
                        if (expires is null)
                        {
                            request = request with { Expires = DateTimeOffset.UtcNow + wait };
                            poll = poll with { Expires = request.Expires };
                        }
                    }
                    catch (Exception) { return CliWire.Fail("failed", "Couldn't start NtfyBar.", json); }
                }
            }
            left = Remaining();
            if (left > TimeSpan.Zero)
                await Task.Delay(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }
        return submittedTo is not null ? CliWire.MissingAnswer(json) : CliWire.Busy(json);

        TimeSpan Remaining() => (ready || started || wait < InitialConnectionTime ? wait : InitialConnectionTime) - watch.Elapsed;

        static bool Flag(JsonElement value, string key) => value.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    private static readonly TimeSpan InitialConnectionTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AttemptTime = TimeSpan.FromMilliseconds(250);
    private sealed record Attempt(bool Connected, Guid? SubmittedTo = null, JsonElement? Reply = null,
        bool NewInstance = false, bool WrongVersion = false);

    private static async Task<Attempt> Exchange(string name, CliWire.Request request, TimeSpan time, Guid? original, bool openWindow)
    {
        using var stop = new CancellationTokenSource(time);
        var connected = false;
        Guid? submitted = null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly), System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(stop.Token).ConfigureAwait(false);
            if (OperatingSystem.IsWindows() && !CliWindows.IsOurs(pipe)) return new(false);
            connected = true;
            // Learn which start owns the pipe before sending anything that might do work.
            var hello = JsonSerializer.Deserialize<CliWire.Hello>(await CliWire.Read(pipe, stop.Token).ConfigureAwait(false), CliWire.Json);
            if (hello is null || hello.Instance == Guid.Empty) return new(true);
            if (original is { } id && id != hello.Instance) return new(true, NewInstance: true);
            if (hello.V != 1) return new(true, WrongVersion: true);
            if (openWindow && OperatingSystem.IsWindows()) CliWindows.AllowForeground(pipe);
            submitted = hello.Instance;
            await CliWire.Write(pipe, CliWire.Encode(request with { Instance = hello.Instance }), stop.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await CliWire.Read(pipe, stop.Token).ConfigureAwait(false));
            return new(true, submitted, doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return new(connected, submitted);
        }
    }
}
