using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>A topic being edited. The draft belongs to the model, so closing Settings keeps it.</summary>
internal sealed class TopicEdit(TopicConfig draft, bool isNew = false)
{
    public System.Text.Json.Nodes.JsonObject Original { get; init; } = SettingsMerge.Snapshot(draft);
    public TopicConfig Draft { get; } = draft;
    public SettingsTopicPlan Plan { get; init; } = new(draft);
    public bool IsNew { get; } = isNew;
    public bool Dirty { get; set; } = isNew;
}

internal sealed partial class SettingsWindow
{
    private static readonly (int, string)[] Priorities = [.. TopicConfig.Priorities.Select(p => (p, PopupContent.PriorityInfo(p).Word))];

    private UIElement Topics()
    {
        var edits = _model.Edits;
        edits.PruneRemoved("Topics");
        var pending = edits.Topics.Values.FirstOrDefault(e => e.IsNew);
        if (edits.Topic is not { } chosen || (edits.TopicRemoved(chosen) && edits.Topics.GetValueOrDefault(chosen)?.Dirty != true))
            edits.Topic = pending?.Draft.Id ?? Engine.Config.Topics.FirstOrDefault()?.Id;

        var list = new PDList("Topics", id => { edits.Topic = Guid.Parse(id); _pages.Refresh(fromTop: true); },
            "Add a topic", AddTopic, "Remove this topic", id => RemoveTopic(Guid.Parse(id)));
        void FillList() => list.Set(Engine.Config.Topics.Select(t => new PDListItem($"{t.Id}", t.DisplayLabel,
            TopicPlanSummary(t), t.Enabled && !t.IsMuted(DateTimeOffset.Now) ? PDGlyph.Bell : PDGlyph.BellOff, !t.Enabled, Said: true))
            .Concat(pending is null ? [] : [new PDListItem($"{pending.Draft.Id}", pending.Draft.Label.Length > 0 ? pending.Draft.Label : "New topic", "Not saved yet", PDGlyph.Bell, Said: true)]), $"{edits.Topic}");
        FillList();
        if (edits.Topic is { } removed && edits.TopicRemoved(removed))
            return Beside(list, RemovedEditor("This topic was removed from config.json.", () => edits.Topics.Remove(removed)));
        return edits.Topic is { } id ? Beside(list, TopicEditor(id, FillList))
            : new PDEmpty("No topics yet", "Add a topic with +. Use the same topic name as in the ntfy app on your phone.", PDGlyph.Bell,
                PDRole.News, new PDButton("Add a Topic", AddTopic, "Start listening to a topic", PDButtonKind.Filled));
    }

    private string TopicPlanSummary(TopicConfig topic)
    {
        string Band(AlertBand b) => b.Show switch
        {
            AlertShow.Nothing => "Nothing",
            AlertShow.Notification => "Notification",
            AlertShow.Popup => b.TimeoutSec == 0 ? "Popup, stays" : $"Popup {Duration(b.TimeoutSec)}",
            _ => "Notification + popup",
        };
        var normal = Band(topic.Band(3));
        var plan = topic.Plan switch
        {
            (TopicConfig.PlanShape.Important, 4) => $"{normal} · high and up: {Band(topic.Band(5))}",
            (TopicConfig.PlanShape.Important, _) => $"{normal} · urgent: {Band(topic.Band(5))}",
            (TopicConfig.PlanShape.Custom, _) => $"{normal} · by priority",
            _ => normal,
        };
        var count = RulesTouching(topic.Id).Count();
        if (count > 0) plan += $" · {count} {(count == 1 ? "rule" : "rules")}";
        return topic.IsMuted(DateTimeOffset.Now) ? $"Muted · {plan}" : plan;
    }

    private IEnumerable<Rule> RulesTouching(Guid id) =>
        Engine.Rules.Rules.Where(r => !r.InvalidScope && (r.TopicIds.Count == 0 || r.TopicIds.Contains(id)));

    private void AddTopic()
    {
        var edits = _model.Edits;
        if (edits.Topics.Values.FirstOrDefault(e => e.IsNew) is not { } edit)
        {
            if (Engine.Config.Servers.FirstOrDefault() is not { } server) { _pages.Go("Servers"); return; }
            edit = new TopicEdit(new TopicConfig { ServerId = server.Id, Popup = PopupStyle.ForNewTopic() }, isNew: true);
            edits.Topics.Add(edit.Draft.Id, edit);
        }
        edits.Topic = edit.Draft.Id;
        _pages.Refresh(fromTop: true);
    }

    private void RemoveTopic(Guid id)
    {
        if (Engine.Config.Topic(id) is not null)
        {
            if (!Ask(this, "Remove this topic?", "NtfyBar stops listening to it and deletes its message history.", "Remove", danger: true)) return;
            var problem = _model.Update(c => c.Topics.RemoveAll(t => t.Id == id));
            if (problem.Length > 0) { CurrentBar?.Say(problem, PDRole.Fix); return; }
        }
        _model.Edits.Topics.Remove(id);
        _model.Edits.Topic = null;
        _pages.Refresh(fromTop: true);
    }

    private PDGroup TopicHistory(Guid id, TopicConfig draft, Action touch)
    {
        var preview = Text("", PDFont.Caption, PDColor.RoleInk(PDRole.Fix), wrap: true).Margin(16, 3, 16, 6);
        var days = new ContentControl();
        days.Content = DaysField();
        var count = new PDStepper("Keep the last", draft.Retention.Count, Math.Min(10, draft.Retention.Count), Retention.MaxCount, 50,
            n => n == 1 ? "1 message" : $"{n} messages", n => Change(draft.Retention with { Count = n }));
        var history = new PDGroup("History", "NtfyBar keeps its own notices as long as the topic that keeps messages the longest.",
            null, count, days, preview);
        history.Loaded += (_, _) => { Engine.History.Changed += Preview; Preview(); };
        history.Unloaded += (_, _) => Engine.History.Changed -= Preview;
        Preview();
        return history;

        PDNumber DaysField()
        {
            var initial = draft.Retention.Days;
            PDNumber number = null!;
            number = new("…for at most", initial, 1, Math.Max(365, initial), "", value =>
            {
                if (value is not { } requested || requested == draft.Retention.Days) return;
                var accepted = Math.Min(365, requested);
                if (requested != accepted) number.Value = accepted;
                Change(draft.Retention with { Days = accepted });
                if (initial > 365 && ReferenceEquals(days.Content, number))
                    days.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(days.Content, number)) return;
                        var focused = number.IsKeyboardFocusWithin;
                        var replacement = DaysField();
                        days.Content = replacement;
                        if (focused)
                            replacement.Dispatcher.BeginInvoke(() =>
                                replacement.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First)),
                                System.Windows.Threading.DispatcherPriority.Loaded);
                    }, System.Windows.Threading.DispatcherPriority.Background);
            }, words: new(Unit: n => n == 1 ? "day" : "days", Increase: "{0}: more", Decrease: "{0}: less"));
            return number;
        }

        void Change(Retention retention)
        {
            draft.Retention = retention;
            touch();
            Preview();
        }

        void Preview()
        {
            var saved = Engine.Config.Topic(id)?.Retention;
            var fewer = saved is not null && (draft.Retention.Days < saved.Days || draft.Retention.Count < saved.Count);
            preview.Text = fewer ? HistoryPurgeWords(Engine.History.PurgeCount(id, draft.Retention.Count, draft.Retention.Days, DateTimeOffset.UtcNow)) : "";
            preview.Visibility = preview.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal static string HistoryPurgeWords(int? count) => count switch
    {
        null => "Saving may delete older messages from this PC.",
        0 => "",
        1 => "Saving deletes 1 message from this PC.",
        _ => $"Saving deletes {count} messages from this PC.",
    };

    internal UIElement TopicEditor(Guid id, Action fillList)
    {
        var edits = _model.Edits;
        if (!edits.Topics.TryGetValue(id, out var edit) || !edit.Dirty)
            edits.Topics[id] = edit = new TopicEdit(Engine.Config.Topic(id)!.Copy());
        var draft = edit.Draft;
        var shortcuts = new Dictionary<HotkeyAction, PDShortcut>();
        PDField name = null!, label = null!;
        PDToggle read = null!, send = null!;
        var permissionsChanged = Text("Command permissions turn off when the topic name or server changes.",
            PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        PDButton test = null!;
        PDPicker<Guid> server = null!;
        PDSaveBar bar = null!;
        name = new PDField("Topic", draft.Topic, s => EditName(s), "e.g. ntfybar-k3Xq9Lw2…", mono: true, width: 200,
            button: new PDButton("Random", () => RandomName(), "A long name nobody can guess", small: true));
        label = new PDField("Label", draft.Label, s => EditLabel(s), "Shown in menus and popups", width: 230);
        // Beside Discard Edit the long name leaves no room for Save.
        test = new PDButton(edit.Dirty && !edit.IsNew ? "Send Test" : "Send Test Message", () => ChooseTestPriority(), "Run this plan on a local test message", menu: true) { IsEnabled = _host is not null };
        bar = new PDSaveBar(
            edit.IsNew ? new PDButton("Cancel", () => RemoveTopic(id), "Drop this new topic (Esc)") { IsCancel = true }
                       : new PDButton("Remove Topic…", () => RemoveTopic(id), "Stop listening to this topic"),
            edit.Dirty && !edit.IsNew ? DiscardEdit(() => edits.Topics.Remove(id)) : null,
            test, new PDButton("Save", Save, "Save this topic (Enter)", PDButtonKind.Filled) { IsDefault = true });
        if (edit.Dirty) bar.Say("Not saved yet");


        void EditName(string value) { draft.Topic = value; name.Problem = ""; Touch(); RefreshPermissions(); }
        void EditLabel(string value) { draft.Label = value; label.Problem = ""; Touch(); fillList(); }
        void RandomName() => name.Box.Text = TopicConfig.RandomName();
        void Touch() { edit.Dirty = true; bar.Say("Not saved yet"); }
        void Refresh() { Touch(); _pages.Refresh(); }

        server = new PDPicker<Guid>("Server", Engine.Config.Servers.Select(s => (s.Id, Host(s))), draft.ServerId,
            value => { draft.ServerId = value; Touch(); RefreshPermissions(); });
        read = new PDToggle("Commands may read its messages", false,
            on => { draft.CommandsReadFor = on ? PermissionIdentity() : null; Touch(); RefreshPermissions(); });
        send = new PDToggle("Commands may send to it", false,
            on => { draft.CommandsSendFor = on ? PermissionIdentity() : null; Touch(); RefreshPermissions(); });
        RefreshPermissions();
        var rules = edit.IsNew ? [] : RulesTouching(id).ToArray();
        var pane = new PDPane(
        [
            new PDGroup("Subscription", "Anyone who knows a topic name on a public server can read and send to it. Pick a long random one — and keep it out of screenshots.", null,
                label, server, name, new PDToggle("Enabled", draft.Enabled, value => { draft.Enabled = value; Refresh(); }), TopicMute(id)),
            new PDGroup("Command line", read, send, new PDBlock(permissionsChanged)),
            .. TopicPlanGroups(edit, Touch, Refresh, () => Ask(this, "Replace the five rows?",
                "Priorities 3, 2 and 1 will use the Default row; 5 and 4 will use the Urgent row. Nothing is saved until you click Save.", "Replace")),
            draft.PopsUpSomewhere ? TopicPopup(draft, Touch, Refresh) : null,
            TopicAlso(draft, Touch),
            TopicShortcuts(draft, Touch, shortcuts),
            rules.Length == 0 ? null : new PDGroup("Rules that also apply",
                "Rules are exceptions: when a message matches, they add to this plan — or, marked Instead, replace it for that message. Edit them in Rules.", null,
                [.. rules.Select(r => new PDLine(r.Name, control: H(6,
                    r.SkipTopicDefaults ? new PDPill("Instead", PDGlyph.Filter, PDRole.Turn) : new PDPill("Also", PDGlyph.Add, PDRole.Quiet),
                    r.Enabled ? null : new PDPill("Off", PDGlyph.Pause, PDRole.Quiet)), said: true))]),
            TopicHistory(id, draft, Touch)
        ]);
        return Fill(pane, bottom: bar);

        string? PermissionIdentity()
        {
            var normalized = draft.Copy();
            normalized.Topic = normalized.Topic.Trim();
            return Engine.Config.CommandIdentity(normalized);
        }

        void RefreshPermissions()
        {
            var identity = PermissionIdentity();
            read.IsEnabled = send.IsEnabled = identity is not null;
            read.On = identity is not null && draft.CommandsReadFor == identity;
            send.On = identity is not null && draft.CommandsSendFor == identity;
            permissionsChanged.Visibility = (draft.CommandsReadFor is not null && !read.On) ||
                (draft.CommandsSendFor is not null && !send.On) ? Visibility.Visible : Visibility.Collapsed;
        }

        void Save()
        {
            var copy = draft.Copy();
            copy.Topic = copy.Topic.Trim();
            copy.Label = copy.Label.Trim();
            if (!TopicConfig.IsValidTopicName(copy.Topic))
            {
                name.Problem = "Topic: 1–64 letters, digits, - or _.";
                name.Box.Focus();
                bar.Say(name.Problem, PDRole.Fix);
                return;
            }
            if (copy.Label.Length == 0)
            {
                label.Problem = "Give the topic a label.";
                label.Box.Focus();
                bar.Say(label.Problem, PDRole.Fix);
                return;
            }
            if (Engine.Config.Server(copy.ServerId) is null) { Reject(server, "Choose a server."); return; }
            if (Engine.Config.Topics.Any(t => t.Id != id && t.ServerId == copy.ServerId && t.Topic == copy.Topic))
            {
                Reject(name, "You already subscribe to this topic on this server.");
                return;
            }
            var permissionsCleared = false;
            var problem = _model.Update(c =>
            {
                var at = c.Topics.FindIndex(t => t.Id == id);
                var latest = at < 0 ? null : c.Topics[at];
                if (latest is null && !edit.IsNew) throw new IOException("This topic was removed from config.json.");
                var merged = latest is null ? copy : TopicConfig.FromJson(SettingsMerge.Apply(edit.Original, copy, latest));
                if (string.IsNullOrWhiteSpace(merged.Command?.Command) && merged.Command?.Extra is not { Count: > 0 })
                    merged.Command = null;
                if (string.IsNullOrWhiteSpace(merged.RunLatestCommand)) merged.RunLatestCommand = null;
                if (c.Server(merged.ServerId) is null) throw new IOException("Choose a server.");
                if (c.Topics.Any(t => t.Id != id && t.ServerId == merged.ServerId && t.Topic == merged.Topic))
                    throw new IOException("You already subscribe to this topic on this server.");
                var conflict = SettingsTopicPlan.Hotkeys(c, merged).Problems.FirstOrDefault(p => p.Key.TopicId == id);
                if (conflict.Value is { } words)
                {
                    shortcuts[conflict.Key.Action].Problem = words;
                    throw new IOException(words);
                }
                if (merged.CommandsReadFor is not null && !c.CommandsMayRead(merged))
                {
                    merged.CommandsReadFor = null;
                    permissionsCleared = true;
                }
                if (merged.CommandsSendFor is not null && !c.CommandsMaySend(merged))
                {
                    merged.CommandsSendFor = null;
                    permissionsCleared = true;
                }
                if (latest is null) c.Topics.Add(merged);
                else
                {
                    (merged.MutedUntil, merged.InPanel) = (latest.MutedUntil, latest.InPanel);
                    c.Topics[at] = merged;
                }
            });
            if (problem.Length > 0) { bar.Say(problem, PDRole.Fix); return; }
            edits.Topics.Remove(id);
            _pages.Refresh();
            CurrentBar?.Say(permissionsCleared ? "Saved. Command permissions were turned off." : "Saved", PDRole.Ready);
        }

        void Reject(PDLine field, string problem)
        {
            field.Problem = problem;
            bar.Say(problem, PDRole.Fix);
        }

        void ChooseTestPriority() => PDMenu.Below(test, TestTopicPriorities(_host, draft, test, bar), right: true);
    }

    internal static IEnumerable<PDMenuEntry> TestTopicPriorities(ISettingsHost? host, TopicConfig draft, PDButton button, PDSaveBar bar) =>
        host is null ? [] : Priorities.Select(p => new PDMenuEntry(p.Item2, async () =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            bar.Say("Testing…");
            try
            {
                var problem = await host.TestTopic(draft.Copy(), p.Item1);
                bar.Say(problem.Length == 0 ? "Test complete" : problem, problem.Length == 0 ? PDRole.Ready : PDRole.Fix);
            }
            finally { button.IsEnabled = true; }
        }));

    private PDLine? TopicMute(Guid id)
    {
        if (Engine.Config.Topic(id) is not { } topic) return null;
        var now = DateTimeOffset.Now;
        if (topic.IsMuted(now))
            return new PDLine("Mute for a while", "Muted " + MuteTime.Words(topic.MutedUntil!.Value, now) + ".",
                new PDButton("Unmute", () => SetMute(null), "Notifications from this topic again", small: true));
        PDButton button = null!;
        button = new PDButton("Mute", () => PDMenu.Below(button,
        [
            new("For 1 Hour", () => SetMute(DateTimeOffset.Now.AddHours(1))),
            new($"Until Tomorrow, {MuteTime.Tomorrow(DateTimeOffset.Now).LocalDateTime:t}", () => SetMute(MuteTime.Tomorrow(DateTimeOffset.Now))),
            new("Until I Turn It Back On", () => SetMute(MuteTime.Always)),
        ], right: true), "No notifications from this topic for a while", small: true, menu: true);
        return new PDLine("Mute for a while", "No notifications from this topic. Its messages still come in.", button);

        void SetMute(DateTimeOffset? until)
        {
            _model.Try(c => { if (c.Topic(id) is { } t) t.MutedUntil = until; });
            _pages.Refresh();
        }
    }

    internal static string Duration(int seconds) => seconds == 0 ? "Stays" : seconds >= 60 && seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds} s";
}
