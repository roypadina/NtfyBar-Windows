namespace NtfyBar.Core;

public enum HotkeyAction { CopyLatest, RunLatest, SendClipboard }

public static class HotkeyActions
{
    public sealed record Outcome(string? Copy, string Feedback);

    public static string? Hotkey(this TopicConfig topic, HotkeyAction action) => AlertBand.EmptyToNull(action switch
    {
        HotkeyAction.CopyLatest => topic.CopyLatestHotkey,
        HotkeyAction.RunLatest => topic.RunLatestHotkey,
        _ => topic.SendClipboardHotkey,
    });

    public static Outcome CopyOutcome(RecentItem? latest, string label)
    {
        if (latest is null) return new(null, $"No messages yet in {label}");
        var title = AlertBand.EmptyToNull(latest.Title);
        var text = AlertBand.EmptyToNull(latest.Body) ?? title;
        return text is null ? new(null, $"Nothing to copy in {label}") : new(text, $"Copied: {title ?? label}");
    }

    public static Outcome CommandOutcome(CommandResult result)
    {
        var output = result.Stdout.Trim();
        if (result.Succeeded && output.Length > 0) return new(output, $"Copied ({new System.Globalization.StringInfo(output).LengthInTextElements} characters)");
        if (result.TimedOut) return new(null, "The command timed out");
        var error = result.Stderr.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return new(null, error ?? "No code found");
    }

    public static string Title(this HotkeyAction action) => action switch
    {
        HotkeyAction.CopyLatest => "Copy latest message",
        HotkeyAction.RunLatest => "Run command on latest message",
        _ => "Send clipboard to this topic",
    };
}

public readonly record struct HotkeySlot(Guid TopicId, HotkeyAction Action);

public sealed class HotkeyPlan
{
    public sealed record Binding(HotkeySlot Slot, Hotkey Hotkey)
    {
        public uint Modifiers => Hotkey.Modifiers;
        public uint VirtualKey => Hotkey.VirtualKey;
    }
    public IReadOnlyList<Binding> Bindings { get; }
    public IReadOnlyDictionary<HotkeySlot, string> Problems { get; }
    public string? GlobalSend { get; }
    public string? GlobalSendProblem { get; }

    public HotkeyPlan(AppConfig config, bool includeDisabled = false)
    {
        var bindings = new List<Binding>();
        var problems = new Dictionary<HotkeySlot, string>();
        foreach (var topic in config.Topics.Where(t => t.Enabled || includeDisabled))
            foreach (var action in Enum.GetValues<HotkeyAction>())
            {
                if (topic.Hotkey(action) is not { } text) continue;
                var slot = new HotkeySlot(topic.Id, action);
                if (!Hotkey.TryParse(text, out var hotkey))
                    problems[slot] = $"“{text}” isn't a shortcut NtfyBar can use.";
                else if (action == HotkeyAction.RunLatest && string.IsNullOrWhiteSpace(topic.RunLatestCommand))
                    problems[slot] = "Add a command to run.";
                else if (bindings.Find(b => b.Hotkey == hotkey) is { } duplicate)
                    problems[slot] = $"{hotkey.Text} is already used for {duplicate.Slot.Action.Title()} in {config.Topic(duplicate.Slot.TopicId)?.DisplayLabel}.";
                else
                    bindings.Add(new(slot, hotkey));
            }
        if (AlertBand.EmptyToNull(config.Publish.Hotkey?.Trim()) is { } global)
        {
            if (!Hotkey.TryParse(global, out var hotkey))
                GlobalSendProblem = $"“{global}” isn't a shortcut NtfyBar can use.";
            else if (bindings.Find(b => b.Hotkey == hotkey) is { } duplicate)
            {
                GlobalSendProblem = $"{hotkey.Text} is already used for {duplicate.Slot.Action.Title()} in {config.Topic(duplicate.Slot.TopicId)?.DisplayLabel}.";
                problems[duplicate.Slot] = $"{hotkey.Text} is already used for the Send Clipboard shortcut in General.";
                bindings.Remove(duplicate);
            }
            else
                GlobalSend = hotkey.Text;
        }
        Bindings = bindings;
        Problems = problems;
    }
}
