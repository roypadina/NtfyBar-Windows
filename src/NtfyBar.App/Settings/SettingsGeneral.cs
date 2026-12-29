using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed partial class SettingsWindow
{
    // ---- General ----

    private UIElement General()
    {
        var c = Engine.Config;
        PDToggle? start = null, sendTo = null;
        start = new PDToggle("Start with Windows", c.LaunchAtLogin, on =>
        {
            if (_host?.SetAutostart(on) == true) _model.Try(x => x.LaunchAtLogin = on); else start!.On = !on;
        }, "Runs by the clock, so messages reach this PC without opening the app.") { IsEnabled = _host is not null };
        sendTo = new PDToggle("Show in File Explorer's Send to menu", Shell.SendToExists, on => { if (_host?.SetSendTo(on) != true) sendTo!.On = !on; }, "Right-click a file, Show more options, Send to, NtfyBar.") { IsEnabled = _host is not null };

        var allowed = _allowed = _host?.NotificationsAllowed;
        var kit = _host?.Kit;
        var now = DateTimeOffset.Now;
        PDField? tag = null;
        tag = new PDField("Device tag", c.Publish.DeviceTag, s =>
        {
            s = s.Trim();
            var ok = s.Length > 0 && !s.Contains(',') && !s.Contains(' ');
            tag!.Problem = ok ? "" : "One word, no commas. Not saved yet.";
            if (ok) _model.Try(x => x.Publish.DeviceTag = s);
        }, "ntfybar-win", "One word that marks what comes from this PC. Every device needs its own.", 200, mono: true);

        var folder = Text(c.DownloadDir, PDFont.Meta, PDColor.SecondaryInk).Tip(c.DownloadDir);
        folder.MaxWidth = 250;
        return new PDPane(
            new PDGroup("Startup", start, sendTo),
            new PDGroup("System tray", "Panel lists your recent messages. A right click on the bell opens the other one. A topic left out of the panel isn't counted on the bell either; its popups and History stay.", null,
                new PDPicker<BellOpens>("Clicking the bell opens", [(BellOpens.Panel, "Panel"), (BellOpens.Menu, "Menu")],
                    c.BellOpens, value => _model.Try(x => x.BellOpens = value)),
                c.Topics.Count == 0 ? null : PanelTopics()),
            new PDGroup("Notifications",
                new PDLine("Windows notifications", allowed == false ? "Windows notifications are off for NtfyBar." : "Windows decides whether NtfyBar may show any.", H(8,
                    allowed switch { true => new PDPill("Allowed", PDGlyph.Check, PDRole.Ready), false => new PDPill("Off", PDGlyph.Warning, PDRole.Turn), _ => null },
                    new PDButton("Open Windows Settings…", () => Shell.Open("ms-settings:notifications"), "Allow or stop NtfyBar's notifications there", small: true))),
                PauseLine(c, now)),
            PopupStyles(() => Engine.Config, change => _model.Update(change), _host is { } host ? host.PreviewPopup : null),
            QuietHoursGroup(),
            new PDGroup("Sending",
                ClipboardShortcut(),
                new PDField("Sender name", c.Publish.Title, s => _model.Try(x => x.Publish.Title = s.Trim()), "none", "The title over what this PC sends.", 200),
                tag),
            new PDGroup("Received files",
                new PDLine("Save them to", "", H(8, folder,
                    new PDButton("Change…", PickFolder, "Choose where received files and pictures go", small: true),
                    new PDButton("Open", () => Shell.OpenFolder(Engine.Config.DownloadDir), "Open the folder", small: true)))),
            kit is null ? null : UsageSettings.Group(kit.Usage, UsageFacts.Never),
            kit is null ? null : new PDGroup("Guide", new PDBlock(KitButtons(kit.GuideEntries()))),
            kit is null ? null : UpdateSettings.Group(kit.Updater),
            FilesGroup());
    }

    private PDLine PauseLine(AppConfig config, DateTimeOffset now)
    {
        if (config.IsPaused(now))
        {
            var until = config.PausedUntil!.Value;
            return new PDLine("Pause notifications", until == MuteTime.Always ? "Until resumed" : $"Until {until.LocalDateTime:t}",
                new PDButton("Resume", () => Pause(null), "Show notifications and popups again", small: true));
        }

        PDButton button = null!;
        button = new PDButton("Pause…", () => PDMenu.Below(button,
        [
            new("For 15 Minutes", () => Pause(DateTimeOffset.Now.AddMinutes(15))),
            new("For 1 Hour", () => Pause(DateTimeOffset.Now.AddHours(1))),
            new("Until Resumed", () => Pause(MuteTime.Always)),
        ], right: true), "No notifications or popups for a while", small: true, menu: true);
        return new PDLine("Pause notifications", control: button);

        void Pause(DateTimeOffset? until)
        {
            _model.Try(x => x.PausedUntil = until);
            _pages.Refresh();
        }
    }

    private PDLine PanelTopics()
    {
        var topics = Engine.Config.Topics.ToArray();
        var popup = new Popup { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Bottom };
        var button = new PDButton("", () => popup.IsOpen = !popup.IsOpen, "Choose the topics the bell's panel lists", small: true);
        popup.PlacementTarget = button;
        PDChecks checks = null!;
        PDButton all = null!, none = null!;
        var status = Text("", PDFont.SmallStrong, PDColor.RoleInk(PDRole.Fix), wrap: true);
        checks = new PDChecks("Topics in the panel", topics.Select(t => new PDChecks.Option(t.DisplayLabel, t.InPanel)),
            (i, on) => UpdateTopics(t => { if (t.Id == topics[i].Id) t.InPanel = on; }));
        all = new PDButton("Select All", () => UpdateTopics(t => t.InPanel = true), "List every topic", small: true);
        none = new PDButton("Select None", () => UpdateTopics(t => t.InPanel = false), "List no topic", small: true);
        var scroll = new PDScroll(checks) { MaxHeight = 320 };
        var panel = Box(V(9, scroll, H(6, all, none), status), PDColor.Window, PDRadius.Group, 12, 12, PDColor.Stroke);
        panel.Width = 260;
        popup.Child = panel;
        popup.Opened += (_, _) => checks.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            popup.IsOpen = false;
            button.Focus();
            e.Handled = true;
        };
        UpdateChecks();
        return new PDLine("Topics in the panel", control: H(0, button, popup));

        void UpdateTopics(Action<TopicConfig> set)
        {
            status.Text = _model.Update(x => x.Topics.ForEach(set));
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateChecks();
        }

        void UpdateChecks()
        {
            var shown = 0;
            for (var i = 0; i < topics.Length; i++)
            {
                var on = Engine.Config.Topic(topics[i].Id)?.InPanel == true;
                checks[i] = on;
                if (on) shown++;
            }
            button.Label(shown == topics.Length ? "All Topics…" : $"{shown} of {topics.Length}…");
            all.IsEnabled = shown < topics.Length;
            none.IsEnabled = shown > 0;
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal static PDGroup PopupStyles(Func<AppConfig> config, Func<Action<AppConfig>, string> save, Action<PopupUrgency>? preview,
        bool caption = true)
    {
        var cases = Enum.GetValues<PopupUrgency>();
        var rows = new List<UIElement?>();
        var choices = new Dictionary<PopupUrgency, ComboBox>();
        var styles = Enum.GetValues<AlertStyle>();
        var changing = false;
        PDPicker<GroupRows> groupRows = null!;
        PDButton restore = null!;
        var status = Text("", PDFont.SmallStrong, PDColor.RoleInk(PDRole.Fix), wrap: true);
        var statusBlock = new PDBlock(status) { Visibility = Visibility.Collapsed };
        foreach (var urgency in cases)
        {
            var title = urgency switch
            {
                PopupUrgency.Low => "Low and min priority",
                PopupUrgency.Normal => "Default priority",
                PopupUrgency.High => "High priority",
                _ => "Urgent priority",
            };
            var picker = PlanCell(title, styles.Select(s => (s, s.ToString())), config().AlertStyleFor(urgency),
                value => Save(c => c.SetAlertStyle(urgency, value)), 118);
            choices.Add(urgency, picker);
            var show = new PDButton("Preview", () => preview?.Invoke(urgency), $"Show a sample {title.ToLowerInvariant()} popup", small: true)
            {
                IsEnabled = preview is not null,
            }.Named($"Preview {title.ToLowerInvariant()}");
            rows.Add(new PDLine(title, control: H(7, picker, show)));
        }

        groupRows = new PDPicker<GroupRows>("Messages in a group",
            [(GroupRows.ClickToExpand, "Click to expand"), (GroupRows.AlwaysExpanded, "Always expanded")],
            config().GroupRows, value => Save(c => c.GroupRows = value)).Tip("When several popups arrive together they share one panel, one row each");
        rows.Add(groupRows);
        restore = new PDButton("Restore Defaults", () => Save(c =>
        {
            foreach (var urgency in cases) c.SetAlertStyle(urgency, null);
            c.GroupRows = GroupRows.ClickToExpand;
        }), "The first styles again, and Click to expand", small: true) { HorizontalAlignment = HorizontalAlignment.Right };
        rows.Add(new PDBlock(restore));
        rows.Add(statusBlock);
        Apply();
        const string words = "Thread gathers messages in one panel of chat bubbles, grouped by topic. Hairline is a flat card. Capsule is a one-line pill and Island a small tab at the top of the screen; both stay small until you point at or click them. Several popups at once share one panel, a row each: click a row to open it, or set Messages in a group to Always expanded. Popups without a priority follow their colour: warning counts as High, critical as Urgent.";
        return new PDGroup("Popup style", caption ? words : "", null, [.. rows]);

        void Apply()
        {
            changing = true;
            var c = config();
            foreach (var urgency in cases) choices[urgency].SelectedIndex = Array.IndexOf(styles, c.AlertStyleFor(urgency));
            groupRows.Box.SelectedIndex = c.GroupRows == GroupRows.ClickToExpand ? 0 : 1;
            restore.IsEnabled = c.GroupRows != GroupRows.ClickToExpand || cases.Any(u => c.AlertStyleFor(u) != u.DefaultStyle());
            changing = false;
        }

        void Save(Action<AppConfig> change)
        {
            if (changing) return;
            status.Text = save(change);
            statusBlock.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Apply();
        }
    }

    private PDGroup QuietHoursGroup()
    {
        var hours = Engine.Config.QuietHours;
        const string invalid = "Use 24-hour HH:MM, for example 20:00. Not saved yet.";
        PDField start = null!, end = null!;
        start = new PDField("From", hours.Start, _ => SaveTimes(), "20:00", width: 65, mono: true);
        end = new PDField("To", hours.End, _ => SaveTimes(), "09:00", width: 65, mono: true);
        start.Problem = Valid(hours.Start) ? "" : invalid;
        end.Problem = Valid(hours.End) ? "" : invalid;
        return new PDGroup("Quiet hours for sending",
            "Only for messages NtfyBar sends — rules and Publish — so nobody's phone rings at night. For incoming messages, use Pause or give the topic a quieter plan. Times are 24-hour HH:MM.", null,
            new PDToggle("Cap the priority of messages NtfyBar sends", hours.Enabled, on => _model.Try(c => c.QuietHours.Enabled = on)),
            new PDPair(start, end),
            new PDPicker<int>("Highest priority during quiet hours", Priorities.Reverse(), hours.MaxPriority, p => _model.Try(c => c.QuietHours.MaxPriority = p)));

        void SaveTimes()
        {
            var from = start.Box.Text;
            var to = end.Box.Text;
            start.Problem = Valid(from) ? "" : invalid;
            end.Problem = Valid(to) ? "" : invalid;
            if (start.Problem.Length > 0 || end.Problem.Length > 0) return;
            start.Problem = _model.Update(c => (c.QuietHours.Start, c.QuietHours.End) = (from, to));
        }

        static bool Valid(string time) => time.Length == 5 && time[2] == ':' &&
            char.IsAsciiDigit(time[0]) && char.IsAsciiDigit(time[1]) && char.IsAsciiDigit(time[3]) && char.IsAsciiDigit(time[4]) &&
            QuietHours.IsValidTime(time);
    }

    private PDGroup FilesGroup()
    {
        var status = Text("", PDFont.SmallStrong, PDColor.RoleInk(PDRole.Fix), wrap: true);
        var result = new PDBlock(status) { Visibility = Visibility.Collapsed };
        return new PDGroup("Files", new PDBlock(new PDFlow(8,
            new PDButton("Edit Config File…", () => Open(Engine.Store.ConfigPath), "Open config.json in your editor", small: true),
            new PDButton("Edit Rules File…", OpenRules, "Open rules.json in your editor", small: true),
            new PDButton("Reload Files", Reload, "Read both files again", small: true),
            new PDButton("Show Data Folder", () => Shell.OpenFolder(Engine.Store.Directory), "Show it in File Explorer", small: true),
            new PDButton("Show Log", () => Shell.OpenFolder(FileLog.DefaultDirectory), "It has no message text, names or passwords in it", small: true))), result);

        void OpenRules()
        {
            var path = Engine.Store.RulesPath;
            if (!File.Exists(path) && SaveRules(_ => { }) is { Length: > 0 } problem) { Say(problem); return; }
            Open(path);
        }

        void Open(string path)
        {
            if (!Shell.Open(path)) Say($"Couldn't open {Path.GetFileName(path)}.");
        }

        void Reload()
        {
            if (Engine.ReloadFromDisk()) _pages.Refresh();
            else Say("Couldn't reload both files. Check config.json and rules.json.");
        }

        void Say(string words)
        {
            status.Text = words;
            result.Visibility = Visibility.Visible;
        }
    }

    internal PDShortcut ClipboardShortcut()
    {
        var c = Engine.Config;
        var last = c.Publish.LastTopicId is { } id && c.Topic(id) is { Enabled: true } saved
            ? saved : c.Topics.Where(t => t.Enabled).ToArray() is [var only] ? only : null;
        var target = last is not null ? $"“{last.DisplayLabel}”, where you sent last" : "the topic you last sent to";
        string LiveProblem() => new HotkeyPlan(Engine.Config, includeDisabled: true).GlobalSendProblem ?? _host?.HotKeyProblem ?? "";
        PDShortcut? shortcut = null;
        shortcut = new PDShortcut("Send Clipboard shortcut", c.Publish.Hotkey, keys =>
        {
            var problem = _model.Update(x =>
            {
                x.Publish.Hotkey = keys;
                if (new HotkeyPlan(x, includeDisabled: true).GlobalSendProblem is { } conflict) throw new IOException(conflict);
            });
            _host?.ApplyHotKey(quiet: true);
            shortcut!.Problem = problem.Length > 0 ? problem : LiveProblem();
        }, recording =>
        {
            if (recording) _host?.SuspendHotKey(); else { _host?.ApplyHotKey(quiet: true); shortcut!.Problem = LiveProblem(); }
        }, $"Sends what you copied last, from any app, to {target}.") { Problem = LiveProblem(), IsEnabled = _host is not null };

        return shortcut;
    }

    private void PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Folder for received files" };
        if (Directory.Exists(Engine.Config.DownloadDir)) dialog.InitialDirectory = Engine.Config.DownloadDir;
        if (dialog.ShowDialog(this) != true) return;
        _model.Try(c => c.DownloadDir = dialog.FolderName);
        _pages.Refresh();
    }
}
