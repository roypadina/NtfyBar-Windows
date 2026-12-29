namespace NtfyBar.Core;

public enum StartAction { Open, Background, Quit, Cleanup, InstallUpdate, Send, Toast, PluginHost }

/// <summary>The request that can be made here or handed to the running copy.</summary>
public sealed record StartOptions(StartAction Action, bool Background, string[] Files, string? UpdatedFrom, string? UpdateFailed)
{
    /// <summary>The label or name of the topic that <c>--send</c> sends to; null: Publish asks.</summary>
    public string? Topic { get; init; }
    public bool Quiet => Background || Action != StartAction.Open;

    public static StartOptions Read(string[] args)
    {
        if (args is [PluginHost.Argument]) return new(StartAction.PluginHost, true, [], null, null);
        var action = StartAction.Open;
        var background = false;
        string? updatedFrom = null, updateFailed = null, topic = null;
        string[] files = [];
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--background": background = true; break;
                case "--quit": Set(StartAction.Quit); break;
                case "--cleanup": Set(StartAction.Cleanup); break;
                case "--install-update": Set(StartAction.InstallUpdate); break;
                case "-ToastActivated": Set(StartAction.Toast); break;
                case "-Embedding" or "/Embedding": break; // COM may append this to a toast launch.
                case "--updated-from": updatedFrom = VersionAfter(ref i); break;
                case "--update-failed": updateFailed = VersionAfter(ref i); break;
                case CommandLine.Topic:
                    topic = ++i < args.Length && !string.IsNullOrWhiteSpace(args[i]) ? args[i].Trim() : throw new ArgumentException("--topic needs a topic.");
                    break;
                case CommandLine.Send:
                    Set(StartAction.Send);
                    files = [.. CommandLine.SendFiles(args[i..])!];
                    i = args.Length; // Explorer appends its file arguments, always last.
                    break;
                default: throw new ArgumentException("Unknown start option.");
            }
        }
        if (updatedFrom is not null && updateFailed is not null)
            throw new ArgumentException("Only one update outcome can be given.");
        if (topic is not null && action != StartAction.Send) throw new ArgumentException("--topic belongs before --send.");
        if (background && action == StartAction.Open) action = StartAction.Background;
        return new(action, background, files, updatedFrom, updateFailed) { Topic = topic };

        void Set(StartAction next)
        {
            if (action != StartAction.Open) throw new ArgumentException("Only one start action can be given.");
            action = next;
        }

        string VersionAfter(ref int index)
        {
            if (++index == args.Length || !Version.TryParse(args[index], out _))
                throw new ArgumentException("The update outcome needs a version.");
            return args[index];
        }
    }
}
