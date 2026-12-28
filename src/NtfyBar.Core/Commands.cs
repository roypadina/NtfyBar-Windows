using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NtfyBar.Core;

public sealed record CommandResult(int ExitCode, bool TimedOut, string Stdout, string Stderr)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(CommandSettings settings, RecentItem message, TopicConfig topic, CancellationToken ct = default);
}

public sealed class CommandRunner(
    string executable = "powershell.exe", IReadOnlyList<string>? arguments = null, string? workingDirectory = null) : ICommandRunner
{
    public const int OutputCap = 64 * 1024;
    public const int EnvCap = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyDictionary<string, string> EnvironmentFor(RecentItem message, TopicConfig topic) => new Dictionary<string, string>
    {
        ["NTFY_ID"] = Clean(message.Id),
        ["NTFY_TOPIC"] = Clean(topic.Topic),
        ["NTFY_TOPIC_LABEL"] = Clean(topic.DisplayLabel),
        ["NTFY_TITLE"] = Clean(message.Title ?? ""),
        ["NTFY_MESSAGE"] = Clean(message.Body),
        ["NTFY_PRIORITY"] = message.Priority.ToString(CultureInfo.InvariantCulture),
        ["NTFY_TAGS"] = Clean(string.Join(',', message.Tags)),
        ["NTFY_CLICK"] = Clean(message.Ntfy.Click ?? ""),
        ["NTFY_TIME"] = message.Ntfy.Time.ToString(CultureInfo.InvariantCulture),
        ["NTFY_JSON"] = Clean(message.Raw),
    };

    private static string Clean(string value)
    {
        value = value.Replace("\0", "", StringComparison.Ordinal);
        if (Utf8.GetByteCount(value) <= EnvCap) return value;
        var bytes = Utf8.GetBytes(value);
        var end = EnvCap;
        while ((bytes[end] & 0xC0) == 0x80) end--;
        return Utf8.GetString(bytes, 0, end);
    }

    public async Task<CommandResult> RunAsync(CommandSettings settings, RecentItem message, TopicConfig topic, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        foreach (var arg in arguments ?? ["-NoProfile", "-NonInteractive", "-Command"]) info.ArgumentList.Add(arg);
        info.ArgumentList.Add(settings.Command);
        foreach (var (key, val) in EnvironmentFor(message, topic))
            info.Environment[key] = OperatingSystem.IsWindows() && val.Length > 32_766
                ? val[..(char.IsHighSurrogate(val[32_765]) ? 32_765 : 32_766)] : val;

        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return new(-1, false, "", "Could not start the command");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or ArgumentException)
        {
            return new(-1, false, "", "Could not start the command");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // CancelAfter accepts at most UInt32.MaxValue - 1 milliseconds.
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSec, 1, 4_294_966)));
        using var pipes = new CancellationTokenSource();
        var stdout = DrainAsync(process.StandardOutput.BaseStream, pipes.Token);
        var stderr = DrainAsync(process.StandardError.BaseStream, pipes.Token);
        var input = WriteInputAsync(process.StandardInput, message.Body, pipes.Token);
        var timedOut = false;
        try
        {
            var exit = process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(exit, input, stdout, stderr).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pipes.Cancel();
        }
        await input.ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(process.HasExited ? process.ExitCode : -1, timedOut, output, error);
    }

    private static async Task WriteInputAsync(StreamWriter stdin, string text, CancellationToken ct)
    {
        try
        {
            await using (stdin.ConfigureAwait(false))
                await stdin.BaseStream.WriteAsync(Utf8.GetBytes(text), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    private static async Task<string> DrainAsync(Stream pipe, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var kept = new MemoryStream();
        try
        {
            int read;
            while ((read = await pipe.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                kept.Write(buffer, 0, Math.Min(read, OutputCap - (int)kept.Length));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        return Utf8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
    }
}

public sealed class CommandQueue(int capacity = 50, ILog? log = null)
{
    public sealed record Job(Guid TopicId, Func<Task<CommandResult>> Run, Action<CommandResult>? OnDone = null);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Queue<(Job Job, SynchronizationContext? Context)>> _waiting = [];
    private int _dropped;
    public int Capacity { get; } = Math.Max(1, capacity);
    public int Dropped { get { lock (_gate) return _dropped; } }

    public int Pending(Guid topicId)
    {
        lock (_gate) return _waiting.TryGetValue(topicId, out var queue) ? queue.Count : 0;
    }

    public void Enqueue(Job job)
    {
        var work = (job, SynchronizationContext.Current);
        lock (_gate)
        {
            if (_waiting.TryGetValue(job.TopicId, out var queue))
            {
                if (queue.Count == Capacity)
                {
                    queue.Dequeue();
                    _dropped++;
                    log?.Warn("Command queue full for a topic. Dropped the oldest waiting command.");
                }
                queue.Enqueue(work);
                return;
            }
            _waiting.Add(job.TopicId, new());
        }
        _ = DrainAsync(work);
    }

    private async Task DrainAsync((Job Job, SynchronizationContext? Context) work)
    {
        var topicId = work.Job.TopicId;
        while (true)
        {
            try
            {
                var result = await work.Job.Run().ConfigureAwait(false);
                if (work.Job.OnDone is { } callback)
                {
                    if (work.Context is { } context)
                        context.Post(_ => Notify(callback, result), null);
                    else
                        Notify(callback, result);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log?.Warn($"Command failed ({ex.GetType().Name})"); }
            lock (_gate)
            {
                if (_waiting[topicId].TryDequeue(out work)) continue;
                _waiting.Remove(topicId);
                return;
            }
        }
    }

    private void Notify(Action<CommandResult> callback, CommandResult result)
    {
        try { callback(result); }
        catch (Exception ex) { log?.Warn($"Command completion handler failed ({ex.GetType().Name})"); }
    }
}

public sealed record CommandOutput(bool Copy = false, string Title = "", string Body = "", string EmptyTitle = "", string EmptyBody = "")
{
    public sealed record Outcome(string? Copy, NotificationText? Notification);

    public Outcome Result(CommandResult result, RecentItem message, string label)
    {
        var output = result.Stdout.Trim();
        var found = result.Succeeded && output.Length > 0;
        var (title, body) = found ? (Title, Body) : (EmptyTitle, EmptyBody);
        var extra = new Dictionary<string, string> { ["output"] = output };
        return new(found && Copy ? output : null, title.Length == 0 && body.Length == 0 ? null :
            new NotificationText(Template.Render(title, message, label, extra: extra), Template.Render(body, message, label, extra: extra)));
    }
}
