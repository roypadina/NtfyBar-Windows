using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class RuleEdit(Rule draft, bool isNew = false)
{
    public System.Text.Json.Nodes.JsonObject Original { get; init; } = SettingsMerge.Snapshot(draft);
    public Rule Draft { get; } = draft;
    public bool IsNew { get; } = isNew;
    public bool Dirty { get; set; } = isNew;
    public bool TypedMessage { get; set; }
    public Guid? TestTopic { get; set; }
    public string TestTitle { get; set; } = "";
    public string TestBody { get; set; } = "";
    public int TestPriority { get; set; } = 3;
}

internal sealed partial class SettingsWindow
{
    internal const string RulesIntro = "Rules are exceptions to a topic's plan: when a message matches, also do something — or do it instead. To change what a topic always does, edit the topic in Topics.";
    private const string InsteadCaption = "If an action below works for a matching message, it replaces the topic's plan.";
    private const string AlsoCaption = "The topic's plan runs as usual, plus the actions below.";

    private UIElement Rules()
    {
        var edits = _model.Edits;
        edits.PruneRemoved("Rules");
        var pending = edits.Rules.Values.FirstOrDefault(e => e.IsNew);
        if (edits.Rule is not { } id || (edits.RuleRemoved(id) && edits.Rules.GetValueOrDefault(id)?.Dirty != true))
            edits.Rule = pending?.Draft.Id ?? Engine.Rules.Rules.FirstOrDefault()?.Id;

        PDList list = null!;
        PDButton up = null!, down = null!;
        var status = Text("", PDFont.SmallStrong, PDColor.RoleInk(PDRole.Fix), wrap: true);
        up = PDButton.OnlyIcon(PDGlyph.Up, "Move Up", () => MoveSelected(-1));
        down = PDButton.OnlyIcon(PDGlyph.Down, "Move Down", () => MoveSelected(1));
        list = new PDList("Rules", value => { edits.Rule = Guid.Parse(value); _pages.Refresh(fromTop: true); },
            "Add a rule", Add, "Remove this rule", Remove, moved: (value, index) => Move(Guid.Parse(value), index), menu: value =>
            {
                var at = IndexOf(Guid.Parse(value));
                return
                [
                    new("Move Up", () => Move(Guid.Parse(value), at - 1), Enabled: at > 0, Key: "Alt+↑"),
                    new("Move Down", () => Move(Guid.Parse(value), at + 1), Enabled: at >= 0 && at < Engine.Rules.Rules.Count - 1, Key: "Alt+↓"),
                ];
            });
        list.End = H(4, up, down);
        FillList();
        if (edits.Rule is { } removed && edits.RuleRemoved(removed))
            return Beside(list, RemovedEditor("This rule was removed from rules.json.", () => edits.Rules.Remove(removed)));
        var editor = edits.Rule is { } chosen ? RuleEditor(chosen, FillList, () => RemoveRule(chosen, false))
            : new PDEmpty("No rules", RulesIntro, PDGlyph.Filter, PDRole.News);
        return Beside(list, Fill(editor, top: status));

        void FillList()
        {
            var rows = Engine.Rules.Rules.Select(r =>
            {
                // Capture the id, and read the running rule again when a checkbox is used.
                return new PDListItem(r.Id.ToString(), r.Name, RuleScope(r), Off: !r.Enabled, Said: true,
                    Control: () => EnabledBox(r));
            });
            list.Set(rows.Concat(pending is null ? [] :
                [new PDListItem(pending.Draft.Id.ToString(), pending.Draft.Name, "Not saved yet", Said: true)]), $"{edits.Rule}");
            var at = edits.Rule is { } selected ? IndexOf(selected) : -1;
            up.IsEnabled = at > 0;
            down.IsEnabled = at >= 0 && at < Engine.Rules.Rules.Count - 1;
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        CheckBox EnabledBox(Rule rule)
        {
            var box = new CheckBox { IsChecked = rule.Enabled, IsEnabled = !rule.InvalidScope }.Named($"Enable {rule.Name}");
            var changing = false;
            box.Checked += (_, _) => Set(true);
            box.Unchecked += (_, _) => Set(false);
            return box;

            void Set(bool on)
            {
                if (changing) return;
                status.Text = SaveRules(rows => { if (rows.Find(r => r.Id == rule.Id) is { } r) r.Enabled = on; });
                if (status.Text.Length == 0 && edits.Rules.TryGetValue(rule.Id, out var edit)) edit.Draft.Enabled = on;
                if (status.Text.Length == 0) FillList();
                else
                {
                    changing = true;
                    box.IsChecked = Engine.Rules.Rules.FirstOrDefault(r => r.Id == rule.Id)?.Enabled;
                    changing = false;
                    status.Visibility = Visibility.Visible;
                }
            }
        }

        void Add()
        {
            if (pending is null)
            {
                var rule = new Rule("New rule");
                edits.Rules.Add(rule.Id, new RuleEdit(rule, isNew: true));
                edits.Rule = rule.Id;
            }
            else edits.Rule = pending.Draft.Id;
            _pages.Refresh(fromTop: true);
        }

        void Remove(string value) => RemoveRule(Guid.Parse(value), false);
        void MoveSelected(int delta)
        {
            if (edits.Rule is { } selected && IndexOf(selected) is var from && from >= 0) Move(selected, from + delta);
        }

        void Move(Guid moving, int to)
        {
            var from = IndexOf(moving);
            if (from < 0 || from == to || to < 0 || to >= Engine.Rules.Rules.Count)
            {
                FillList();
                return;
            }
            status.Text = SaveRules(rows =>
            {
                var at = rows.FindIndex(r => r.Id == moving);
                if (at < 0 || to >= rows.Count) return;
                var rule = rows[at];
                rows.RemoveAt(at);
                rows.Insert(to, rule);
            });
            if (status.Text.Length == 0 && edits.Rule != moving)
            {
                edits.Rule = moving;
                _pages.Refresh(fromTop: true);
            }
            else FillList();
        }

        int IndexOf(Guid ruleId) => Engine.Rules.Rules.FindIndex(r => r.Id == ruleId);
    }

    private void RemoveRule(Guid id, bool cancel)
    {
        if (Engine.Rules.Rules.Any(r => r.Id == id))
        {
            if (!Ask(this, "Remove this rule?", "", "Remove", danger: true)) return;
            var problem = SaveRules(rows => rows.RemoveAll(r => r.Id == id));
            if (problem.Length > 0) { CurrentBar?.Say(problem, PDRole.Fix); return; }
        }
        else if (!cancel && !Ask(this, "Remove this rule?", "", "Remove", danger: true)) return;
        _model.Edits.Rules.Remove(id);
        _model.Edits.Rule = Engine.Rules.Rules.FirstOrDefault()?.Id;
        _pages.Refresh(fromTop: true);
    }

    private string RuleScope(Rule rule)
    {
        if (rule.InvalidScope) return "Off · Invalid topic scope";
        var labels = rule.TopicIds.Select(id => Engine.Config.Topic(id)?.DisplayLabel).OfType<string>().ToArray();
        var topics = rule.TopicIds.Count == 0 ? "Any topic" : labels.Length == 0 ? "Choose its topics"
            : string.Join(" · ", labels.Take(2)) + (labels.Length > 2 ? $" +{labels.Length - 2}" : "");
        return rule.SkipTopicDefaults ? "Instead · " + topics : topics;
    }

    private string SaveRules(Action<List<Rule>> change) => _model.UpdateRules(file => change(file.Rules));

    private UIElement RuleEditor(Guid id, Action fillList, Action remove)
    {
        var drafts = _model.Edits.Rules;
        if (!drafts.TryGetValue(id, out var edit) || !edit.Dirty)
            drafts[id] = edit = new RuleEdit(Engine.Rules.Clone().Rules.First(r => r.Id == id));
        var draft = edit.Draft;
        var registry = Engine.Dispatcher.Rules.Registry;
        PDSaveBar bar = null!;
        bar = new PDSaveBar(
            edit.IsNew ? new PDButton("Cancel", () => RemoveRule(id, true), "Drop this new rule (Esc)") { IsCancel = true }
                       : new PDButton("Remove Rule…", remove, "Delete this rule"),
            edit.Dirty && !edit.IsNew ? DiscardEdit(() => drafts.Remove(id)) : null,
            new PDButton("Save", Save, "Save this rule (Enter)", PDButtonKind.Filled) { IsDefault = true });
        if (draft.InvalidScope) bar.Say("Invalid topic scope. Choose the topics this rule should use.", PDRole.Fix);
        else if (edit.Dirty) bar.Say("Not saved yet");
        else if (SettingsRules.HasOnlyMissingTopics(draft, Engine.Config)) bar.Say(SettingsRules.ChooseTopics, PDRole.Fix);
        var preview = new StackPanel();
        var name = new PDField("Rule name", draft.Name, s =>
        {
            draft.Name = s;
            if (edit.IsNew) fillList();
            Changed();
        });
        return Fill(new PDPane(
            new PDGroup("", name),
            RuleTopics(draft, Changed),
            RuleSteps("Conditions", ProviderKind.Condition, draft, registry, () => Engine.Config, Changed),
            RuleThen(draft, Changed),
            RuleSteps("Actions", ProviderKind.Action, draft, registry, () => Engine.Config, Changed),
            TryRule(edit, preview)), bottom: bar);

        void Changed()
        {
            edit.Dirty = true;
            preview.Children.Clear();
            bar.Say("Not saved yet");
        }

        void Save()
        {
            var copy = new RulesFile { Rules = [draft] }.Clone().Rules[0];
            Engine.ReloadIfChangedOnDisk();
            var problem = SaveRules(rows =>
            {
                var at = rows.FindIndex(r => r.Id == id);
                if (at < 0)
                {
                    if (!edit.IsNew) throw new IOException("This rule was removed from rules.json.");
                    rows.Add(Rule.FromJson(SettingsMerge.Apply(edit.Original, copy, copy, Engine.Config)));
                    return;
                }
                var latest = rows[at];
                var merged = Rule.FromJson(SettingsMerge.Apply(edit.Original, copy, latest, Engine.Config));
                merged.Enabled = latest.Enabled;
                rows[at] = merged;
            });
            if (problem.Length > 0) { bar.Say(problem, PDRole.Fix); return; }
            drafts.Remove(id);
            _pages.Refresh();
            if (!SettingsRules.HasOnlyMissingTopics(Engine.Rules.Rules.First(r => r.Id == id), Engine.Config))
                CurrentBar?.Say("Saved", PDRole.Ready);
        }
    }

    private PDGroup RuleTopics(Rule draft, Action changed)
    {
        var topics = Engine.Config.Topics.ToArray();
        var any = new PDChecks.Option("Any topic", AnyTopic());
        PDGroup group = null!;
        PDChecks checks = null!;
        checks = new PDChecks("Topics", new[] { any }.Concat(topics.Select(t => new PDChecks.Option(t.DisplayLabel, draft.TopicIds.Contains(t.Id)))),
            (index, on) =>
            {
                if (index == 0)
                {
                    if (on)
                    {
                        draft.ReplaceInvalidScope();
                        draft.TopicIds.Clear();
                    }
                    for (var i = 0; i < topics.Length; i++) checks[i + 1] = draft.TopicIds.Contains(topics[i].Id);
                }
                else
                {
                    var id = topics[index - 1].Id;
                    if (on)
                    {
                        draft.ReplaceInvalidScope();
                        draft.TopicIds.RemoveAll(t => Engine.Config.Topic(t) is null);
                        if (!draft.TopicIds.Contains(id)) draft.TopicIds.Add(id);
                    }
                    if (!on) draft.TopicIds.RemoveAll(t => t == id);
                }
                checks[0] = AnyTopic();
                group.Caption = Caption();
                changed();
            });
        return group = new PDGroup("Topics", Caption(), null, new PDBlock(checks));

        bool AnyTopic() => !draft.InvalidScope && draft.TopicIds.Count == 0;

        string Caption() => SettingsRules.HasOnlyMissingTopics(draft, Engine.Config)
            ? "The topics of this rule were removed. It matches no message until you choose topics."
            : "With no topics selected, this rule applies to every topic.";
    }

    internal static PDGroup RuleThen(Rule rule, Action changed)
    {
        PDGroup group = null!;
        group = new PDGroup("Then", rule.SkipTopicDefaults ? InsteadCaption : AlsoCaption, null,
            new PDBlock(new PDSegments<bool>("Then", [(false, "Also do the actions below"), (true, "Instead of the topic's plan")],
                rule.SkipTopicDefaults, skip =>
                {
                    rule.SkipTopicDefaults = skip;
                    group.Caption = skip ? InsteadCaption : AlsoCaption;
                    changed();
                })));
        return group;
    }
}
