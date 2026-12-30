using System.Security.Cryptography;
using System.Text;

namespace NtfyBar.Core;

public static class CliProgram
{
    public const string HomeVariable = "NTFYBAR_HOME";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool WantsJson(IEnumerable<string> args) =>
        args.TakeWhile(arg => arg != "--").Any(arg => Cli.AsciiLower(arg) == "--json");

    public static CliContext Context(string directory) =>
        new(DateTimeOffset.Now, TimeZoneInfo.Local, Guid.NewGuid, TopicConfig.RandomName, _ => false, Environment.MachineName,
            ResolveDownloadDirectory: path => CliPaths.DownloadDirectory(path, directory));

    public static string? Home(string? value, bool debug)
    {
        if (value is null)
        {
            if (debug) throw new CliProblem("usage", "This debug command needs NTFYBAR_HOME.", 2);
            return null;
        }

        try
        {
            if (CliPaths.Real(value) is { } home && Directory.Exists(home) &&
                CliPaths.Real(Path.GetTempPath()) is { } temp && CliPaths.Within(home, temp))
            {
                var live = ConfigStore.DefaultDirectory;
                var realLive = CliPaths.Real(live) ?? live;
                if (!string.Equals(home, realLive, StringComparison.OrdinalIgnoreCase) &&
                    !CliPaths.Within(home, realLive) && !CliPaths.Within(realLive, home))
                    return home;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        throw new CliProblem("usage", "NTFYBAR_HOME must be a folder inside the temporary directory.", 2);
    }

    public static async Task<CliAnswer> Run(string[] args, string? homeValue, bool debug, string version,
        Func<Stream> stdin, Func<string, string> name, Func<string?, bool> running, Action? launch = null,
        IReadOnlySet<string>? systemKeys = null, bool requireHome = false)
    {
        var json = WantsJson(args);
        try
        {
            if (requireHome && homeValue is null) throw new CliProblem("usage", "NTFYBAR_TEST=1 needs NTFYBAR_HOME.", 2);
            var home = Home(homeValue, debug);
            var parse = Cli.Parse(args, version);
            if (parse is CliParsed.Answer immediate) return immediate.Value;
            var parsed = (CliParsed.Command)parse;
            var command = parsed.Value;
            var directory = home ?? ConfigStore.DefaultDirectory;
            var input = await ReadInput(command.NeedsInput, stdin).ConfigureAwait(false);
            var forwarded = command.Files.Count == 0 ? args : FileArguments(command);
            var answer = await CliPipeClient.Send(name(directory), forwarded, input, () => running(home),
                home is null && command.MayStartApp ? launch : null).ConfigureAwait(false);
            if (answer.Exit == 3 && !command.NeedsApp)
            {
                var state = CliState.Saved(directory, version, home is null ? systemKeys : new HashSet<string>());
                answer = ((CliOutcome.Answer)Cli.Run(command, input, state, Context(directory))).Value;
            }
            if (answer.Exit == 0 && command.WritesFile is { } export)
            {
                Export(answer.Out, export);
                return answer with { Out = "" };
            }
            return answer;
        }
        catch (CliProblem problem) { return CliOutput.Error(problem, json); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return CliWire.Fail("failed", "The command failed.", json);
        }
    }

    private static string[] FileArguments(CliCommand command)
    {
        var args = new List<string> { command.Verb };
        foreach (var (key, value) in command.Options)
            args.Add(key == "json" ? "--json" : $"--{key}={value}");
        args.Add("--");
        args.AddRange(command.Files.Select(CliPaths.Absolute));
        return [.. args];
    }

    internal static async Task<string?> ReadInput(CliInput? source, Func<Stream> stdin)
    {
        if (source is null) return null;
        try
        {
            await using var input = source.Kind == CliInputKind.File ? File.OpenRead(source.Path!) : stdin();
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await input.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (bytes.Length + count > CliWire.MaxInput) throw new CliProblem("failed", "The input is too large");
                bytes.Write(buffer, 0, count);
            }
            var data = bytes.ToArray();
            var skip = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            try { return Utf8.GetString(data, skip, data.Length - skip); }
            catch (DecoderFallbackException) { throw new CliProblem("invalid", "The input must be UTF-8."); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CliProblem("failed", "Couldn't read the input.");
        }
    }

    internal static void Export(string text, string path)
    {
        var created = false;
        try
        {
            path = Path.GetFullPath(path);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            file.Write(Utf8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (created)
                try { File.Delete(path); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw new CliProblem("failed", "Couldn't write the export. Use a new file.");
        }
    }

    public static string DirectoryKey(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(CliPaths.Real(directory) ?? Path.GetFullPath(directory));
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    }
}
