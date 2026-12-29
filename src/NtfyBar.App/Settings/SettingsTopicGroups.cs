using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed partial class SettingsWindow
{
    private static readonly (AlertShow, string)[] ShowOptions =
    [
        (AlertShow.Nothing, "Nothing"), (AlertShow.Notification, "A Windows notification"),
        (AlertShow.Popup, "NtfyBar's popup"), (AlertShow.Both, "Notification and popup"),
    ];
    private static readonly int[] Timeouts = [0, 5, 10, 15, 20, 30, 60, 120, 300];
    internal const string CommandRights = "Runs with your Windows account's rights.";

    internal static PDGroup[] TopicPlanGroups(TopicEdit edit, Action touch, Action refresh, Func<bool> simplify)
    {
        var draft = edit.Draft;
        var plan = edit.Plan;
        const string arrival = "When a message arrives";
        if (plan.Shape == TopicConfig.PlanShape.Custom)
            return
            [
                new PDGroup(arrival,
                    "Each priority has its own row (the sender sets it: ntfy header Priority: 1–5). Use simple settings… replaces the rows with one plan plus one for important messages.", null,
                    [
                        new PDLine("Custom per priority", control: new PDButton("Use simple settings…", () =>
                        {
                            if (!simplify()) return;
                            plan.UseImportant(4);
                            refresh();
                        }, "One plan, and one for important messages", small: true)),
                        .. TopicConfig.Priorities.Select(CustomRow),
                    ]),
            ];

        var important = plan.Shape == TopicConfig.PlanShape.Important;
        var main = new PDGroup(arrival,
            "Sounds are Windows system sounds. A notification with no sound here keeps the system notification sound.", null,
            [
                .. BandRows(false),
                new PDToggle("Handle important messages differently", important, on =>
                {
                    if (on)
                    {
                        var normal = draft.Band(3);
                        plan.UseImportant(4, normal with { TimeoutSec = 0, Sound = normal.Sound ?? "SystemHand" });
                    }
                    else plan.UseSame();
                    refresh();
                }),
                new PDBlock(new PDButton("Custom per priority…", () => { plan.UseCustom(); refresh(); },
                    "Set a plan for each priority", small: true)),
            ]);
        return important
            ? [main, new PDGroup("Important messages",
                "The sender sets the priority (ntfy header Priority: 1–5). For important messages these rows replace the ones above.", null,
                [
                    new PDPicker<int>("Priority", [(4, "High and urgent (4–5)"), (5, "Urgent only (5)")],
                        plan.Threshold, value => { plan.UseImportant(value); refresh(); }),
                    .. BandRows(true),
                ])]
            : [main];

        IEnumerable<PDLine> BandRows(bool high)
        {
            var band = draft.Band(high ? 5 : 3);
            PDPicker<int> timeout = new("Close the popup after", Durations(band.TimeoutSec), band.TimeoutSec,
                n => { plan.SetGroup(high, draft.Band(high ? 5 : 3) with { TimeoutSec = n }); touch(); });
            timeout.Visibility = band.ShowsPopup && draft.Popup.Card is null ? Visibility.Visible : Visibility.Collapsed;
            yield return new PDPicker<AlertShow>("Show", ShowOptions, band.Show, show =>
            {
                plan.SetGroup(high, draft.Band(high ? 5 : 3) with { Show = show });
                refresh();
            });
            yield return timeout;
            yield return new PDPicker<string>("Sound", SoundOptions(band.Sound), band.Sound ?? "",
                s => { plan.SetGroup(high, draft.Band(high ? 5 : 3) with { Sound = s.Length == 0 ? null : s }); touch(); });
        }

        PDBlock CustomRow(int priority)
        {
            var band = draft.Band(priority);
            var word = PopupContent.PriorityInfo(priority).Word;
            return new PDBlock(V(5, Text($"{word} · {priority}", PDFont.BodyStrong), new PDFlow(5,
                PlanCell($"{word}: Show", ShowOptions, band.Show, show => { plan.SetBand(priority, draft.Band(priority) with { Show = show }); refresh(); }, 190),
                PlanCell($"{word}: Close after", Durations(band.TimeoutSec), band.TimeoutSec,
                    n => { plan.SetBand(priority, draft.Band(priority) with { TimeoutSec = n }); touch(); }, 86, band.ShowsPopup && draft.Popup.Card is null),
                PlanCell($"{word}: Sound", SoundOptions(band.Sound), band.Sound ?? "",
                    s => { plan.SetBand(priority, draft.Band(priority) with { Sound = s.Length == 0 ? null : s }); touch(); }, 128))));
        }

        static IEnumerable<(int, string)> Durations(int current) => Timeouts.Append(current).Distinct().Select(n => (n, Duration(n)));
        static IEnumerable<(string, string)> SoundOptions(string? current) =>
            new[] { ("", "None") }.Concat(!string.IsNullOrEmpty(current) && !Sounds.All.Any(s => s.Name == current) ? [(current, current)] : [])
                .Concat(Sounds.All);
    }

    private static ComboBox PlanCell<T>(string title, IEnumerable<(T Value, string Words)> options,
        T selected, Action<T> change, double width, bool enabled = true)
    {
        var box = new ComboBox { Width = width, MinWidth = 0, IsEnabled = enabled }.Named(title);
        foreach (var (value, words) in options)
        {
            var item = new ComboBoxItem { Content = words, Tag = value };
            box.Items.Add(item);
            if (EqualityComparer<T>.Default.Equals(value, selected)) box.SelectedItem = item;
        }
        box.ToolTip = (box.SelectedItem as ComboBoxItem)?.Content;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not ComboBoxItem { Tag: T value } item) return;
            box.ToolTip = item.Content;
            change(value);
        };
        return box;
    }

    private PDGroup TopicPopup(TopicConfig draft, Action touch, Action refresh)
    {
        var manager = Engine.Plugins;
        var card = draft.Popup.Card;
        var cards = manager?.Cards.ToArray() ?? [];
        var selected = cards.FirstOrDefault(c => c.Id == card?.ProviderId);
        var name = selected?.PackageId is { } package ? manager?.Package(package)?.Manifest?.Name : null;
        var choices = new List<(string, string)> { ("", "NtfyBar popup") };
        if (card is not null && selected is null) choices.Add((card.ProviderId, $"{card.ProviderId} (plugin unavailable)"));
        choices.AddRange(cards.Select(c => (c.Id, $"{manager?.Package(c.PackageId!)?.Manifest?.Name} · {c.Name}")));

        var fields = new List<UIElement?>
        {
            new PDPicker<string>("Style", choices, card?.ProviderId ?? "", id =>
            {
                if (id == (card?.ProviderId ?? "")) return;
                if (card is not null)
                    RuleParams.ArchiveUnknown(draft.Popup, card.ProviderId, card.Params, selected?.Params);
                draft.Popup.Card = id.Length == 0 ? null : new PluginCard { ProviderId = id };
                refresh();
            }),
        };
        if (card is not null)
        {
            if (selected is null) fields.Add(new PDNothing("Plugin unavailable — its settings are kept."));
            else fields.AddRange(ParameterFields(selected, new RuleStep(card.ProviderId, card.Params), () => Engine.Config, touch));
        }
        if (selected?.Params?.Any(p => p.Key == "level") != true)
            fields.Add(new PDPicker<PopupLevel>("Show over", [(PopupLevel.Floating, "Normal windows"), (PopupLevel.OverFullScreen, "Full-screen apps too")],
                draft.Popup.Level, level => { draft.Popup.Level = level; touch(); }));
        if (selected?.Params?.Any(p => p.Key == "position") != true)
            fields.Add(new PDPicker<PopupPosition>("Position", [(PopupPosition.TopRight, "By the clock"), (PopupPosition.TopCenter, "Top center")],
                draft.Popup.Position, position => { draft.Popup.Position = position; touch(); }));
        if (card is null)
        {
            fields.Add(new PDToggle("Copy button", draft.Popup.ShowCopy, on => { draft.Popup.ShowCopy = on; touch(); }));
            fields.Add(new PDToggle("Open button (click URL)", draft.Popup.ShowOpen, on => { draft.Popup.ShowOpen = on; touch(); }));
        }
        var caption = card is null
            ? "Timing and sound are set in When a message arrives. The popup carries the message's own buttons, plus Copy and Open."
            : $"From the {name ?? card.ProviderId} plugin. Its parameters decide timing; sounds come from When a message arrives.";
        return new("Popup", caption, null, [.. fields]);
    }

    private PDGroup TopicAlso(TopicConfig draft, Action touch)
    {
        const string caption = "These run for every priority, in addition to what you see above.";
        const string commandCaption = "Runs with Windows PowerShell in your home folder. The message arrives in $env:NTFY_MESSAGE, $env:NTFY_TITLE, $env:NTFY_PRIORITY, $env:NTFY_TAGS, $env:NTFY_CLICK, $env:NTFY_ID, $env:NTFY_TIME, $env:NTFY_JSON and on stdin — never pasted into the command itself.";
        var settings = draft.Command ?? new CommandSettings();
        var commandOn = draft.Command is not null && (draft.Command.Extra is not { Count: > 0 } || !string.IsNullOrWhiteSpace(draft.Command.Command));
        var copyFile = new PDToggle("Copy the downloaded attachment to the clipboard", draft.CopyAttachment,
            on => { draft.CopyAttachment = on; touch(); }) { IsEnabled = draft.DownloadAttachments };
        var warning = new PDBlock(Text(CommandRights, PDFont.SmallStrong, PDColor.RoleInk(PDRole.Turn), wrap: true));
        var command = new PDBlock(V(5, Text("Command", PDFont.Body),
            new PDEditor("Command", settings.Command, s => Change(settings with { Command = s }), height: 76, hint: "Write-Output $env:NTFY_TITLE")));
        var limit = new PDStepper("Time limit", settings.TimeoutSec, 1, Math.Max(600, settings.TimeoutSec), 1,
            s => $"{s} s", s => Change(settings with { TimeoutSec = s }));
        var notify = new PDToggle("Notify me when it fails", settings.NotifyOnFailure, on => Change(settings with { NotifyOnFailure = on }));
        PDGroup group = null!;
        group = new PDGroup("Also", caption, null,
            new PDToggle("Copy the message to the clipboard", draft.CopyToClipboard, on => { draft.CopyToClipboard = on; touch(); }),
            new PDToggle("Download attachments", draft.DownloadAttachments,
                on => { draft.DownloadAttachments = on; copyFile.IsEnabled = on; touch(); }, $"To {Engine.Config.DownloadDir}, the folder in General."),
            copyFile,
            new PDToggle("Run a command", commandOn, on =>
            {
                commandOn = on;
                Change(settings);
                VisibilityForCommand();
            }),
            warning, command, limit, notify,
            new PDToggle("Also run all this for messages missed while away", draft.ProcessMissed, on => { draft.ProcessMissed = on; touch(); }));
        VisibilityForCommand();
        return group;

        void Change(CommandSettings next)
        {
            settings = next;
            draft.Command = commandOn ? next : next with { Command = "" };
            touch();
        }

        void VisibilityForCommand()
        {
            group.Caption = commandOn ? commandCaption : caption;
            warning.Visibility = command.Visibility = limit.Visibility = notify.Visibility = commandOn ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private PDGroup TopicShortcuts(TopicConfig draft, Action touch, Dictionary<HotkeyAction, PDShortcut> rows)
    {
        PDField run = null!;
        run = new PDField("Command", draft.RunLatestCommand ?? "", s =>
        {
            draft.RunLatestCommand = s.Length == 0 ? null : s;
            touch();
            Check();
        }, hint: "Write-Output $env:NTFY_TITLE", caption: CommandRights, mono: true);
        var group = new PDGroup("Shortcuts",
            "Work anywhere on your PC. Copy latest message copies this topic's newest message (the title when there is no text). Run command on latest message runs the command on it with Windows PowerShell — the message on stdin and in $env:NTFY_MESSAGE, $env:NTFY_TITLE, $env:NTFY_TOPIC — and copies what it prints (60 s limit). Send clipboard to this topic publishes your clipboard's files, picture or text here.", null,
            Shortcut(HotkeyAction.CopyLatest), Shortcut(HotkeyAction.RunLatest), run, Shortcut(HotkeyAction.SendClipboard));
        Check();
        return group;

        PDShortcut Shortcut(HotkeyAction action)
        {
            var row = new PDShortcut(action.Title(), draft.Hotkey(action) ?? "", value =>
            {
                string? keys = value.Length == 0 ? null : value;
                switch (action)
                {
                    case HotkeyAction.CopyLatest: draft.CopyLatestHotkey = keys; break;
                    case HotkeyAction.RunLatest: draft.RunLatestHotkey = keys; break;
                    case HotkeyAction.SendClipboard: draft.SendClipboardHotkey = keys; break;
                }
                touch();
                Check();
            }, recording =>
            {
                _host?.SuspendTopicHotKeys(recording);
                if (!recording) Check();
            });
            rows.Add(action, row);
            return row;
        }

        void Check()
        {
            var saved = Engine.Config.Topic(draft.Id);
            var plan = SettingsTopicPlan.Hotkeys(Engine.Config, draft);
            foreach (var (action, row) in rows)
            {
                var slot = new HotkeySlot(draft.Id, action);
                var live = saved?.Enabled == draft.Enabled && saved?.Hotkey(action) == draft.Hotkey(action)
                    ? _host?.HotKeyProblems.GetValueOrDefault(slot) : null;
                row.Problem = plan.Problems.GetValueOrDefault(slot) ?? live ?? "";
            }
            run.Visibility = draft.RunLatestHotkey is not null || !string.IsNullOrEmpty(draft.RunLatestCommand)
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
