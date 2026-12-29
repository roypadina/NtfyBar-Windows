using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace NtfyBar.Core;

public sealed record CommandResult(int ExitCode, bool TimedOut, string Stdout, string Stderr)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
    public string? Refusal { get; init; }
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
        if (arguments is null)
        {
            // Base64 for UTF-16LE, plus space for the quoted executable, switches and terminator.
            var encodedLength = 4L * ((2L * settings.Command.Length + 2) / 3);
            if (encodedLength + executable.Length + 104 > 32_767)
            {
                const string refusal = "The PowerShell script is too long. Move it to a .ps1 file and call that file from a shorter script.";
                return new CommandResult(-1, false, "", refusal) { Refusal = refusal };
            }
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-InputFormat");
            info.ArgumentList.Add("Text");
            info.ArgumentList.Add("-OutputFormat");
            info.ArgumentList.Add("Text");
            info.ArgumentList.Add("-EncodedCommand");
            info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(settings.Command)));
        }
        else
        {
            foreach (var arg in arguments) info.ArgumentList.Add(arg);
            info.ArgumentList.Add(settings.Command);
        }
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

        // A job keeps track of children on Windows even if their parent has already exited.
        using var job = OperatingSystem.IsWindows() ? WindowsJob.TryAssign(process) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // CancelAfter accepts at most UInt32.MaxValue - 1 milliseconds.
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSec, 1, 4_294_966)));
        using var terminate = deadline.Token.Register(() =>
        {
            if (job is not null && WindowsJob.TerminateJobObject(job, 1)) return;
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
        });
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
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pipes.Cancel();
        }
        await input.ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(process.HasExited ? process.ExitCode : -1, timedOut, output, error);
    }

    private static class WindowsJob
    {
        public static SafeFileHandle? TryAssign(Process process)
        {
            var job = CreateJobObject(0, null);
            if (!job.IsInvalid)
            {
                try
                {
                    if (AssignProcessToJobObject(job, process.SafeHandle)) return job;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
            job.Dispose();
            return null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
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
    public sealed record Job(Guid TopicId, Func<Task<CommandResult>> Run,
        Action<CommandResult>? OnDone = null, Action? OnDiscarded = null);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Queue<(Job Job, SynchronizationContext? Context)>> _waiting = [];
    private int _dropped;
    private TaskCompletionSource? _idle;
    public bool IsRunning { get { lock (_gate) return _waiting.Count > 0; } }

    public Task WaitForIdleAsync(CancellationToken stop)
    {
        lock (_gate) return _idle?.Task.WaitAsync(stop) ?? Task.CompletedTask;
    }

    public void DiscardWaiting()
    {
        lock (_gate)
            foreach (var queue in _waiting.Values) queue.Clear();
    }
    public int Capacity { get; } = Math.Max(1, capacity);
    public int Dropped { get { lock (_gate) return _dropped; } }

    public int Pending(Guid topicId)
    {
        lock (_gate) return _waiting.TryGetValue(topicId, out var queue) ? queue.Count : 0;
    }

    public void Enqueue(Job job)
    {
        var work = (job, SynchronizationContext.Current);
        (Job Job, SynchronizationContext? Context)? discarded = null;
        bool start;
        lock (_gate)
        {
            start = !_waiting.TryGetValue(job.TopicId, out var queue);
            if (queue is null)
            {
                _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add(job.TopicId, new());
            }
            else
            {
                if (queue.Count == Capacity)
                {
                    discarded = queue.Dequeue();
                    _dropped++;
                    log?.Warn("Command queue full for a topic. Dropped the oldest waiting command.");
                }
                queue.Enqueue(work);
            }
        }
        if (discarded is { } old && old.Job.OnDiscarded is { } notify) Dispatch(old.Context, notify);
        if (start) _ = DrainAsync(work);
    }

    private async Task DrainAsync((Job Job, SynchronizationContext? Context) work)
    {
        var topicId = work.Job.TopicId;
        while (true)
        {
            try
            {
                var result = await work.Job.Run().ConfigureAwait(false);
                if (work.Job.OnDone is { } callback) Dispatch(work.Context, () => callback(result));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log?.Warn($"Command failed ({ex.GetType().Name})"); }
            lock (_gate)
            {
                if (_waiting[topicId].TryDequeue(out work)) continue;
                _waiting.Remove(topicId);
                if (_waiting.Count == 0)
                {
                    _idle?.TrySetResult();
                    _idle = null;
                }
                return;
            }
        }
    }

    private void Dispatch(SynchronizationContext? context, Action callback)
    {
        if (context is null) Notify(null);
        else context.Post(Notify, null);

        void Notify(object? _)
        {
            try { callback(); }
            catch (Exception ex) { log?.Warn($"Command completion handler failed ({ex.GetType().Name})"); }
        }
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
