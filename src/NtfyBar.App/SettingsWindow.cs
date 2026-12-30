using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class SettingsEdits
{
    public Dictionary<Guid, TopicEdit> Topics { get; } = [];
    public Dictionary<Guid, ServerEdit> Servers { get; } = [];
    public Dictionary<Guid, RuleEdit> Rules { get; } = [];
    public Engine? Engine { private get; set; }
    private IEnumerable<TopicEdit> TopicDrafts => Topics.Values.Where(e => e.Dirty && !TopicRemoved(e.Draft.Id));
    private IEnumerable<ServerEdit> ServerDrafts => Servers.Values.Where(e => e.Dirty && !ServerRemoved(e.Id));
    private IEnumerable<RuleEdit> RuleDrafts => Rules.Values.Where(e => e.Dirty && !RuleRemoved(e.Draft.Id));
    public bool HasDraft => TopicDrafts.Any() || ServerDrafts.Any() || RuleDrafts.Any() || Plugins.NewMarketplace.Length > 0;
    public bool HasTypedSecret => ServerDrafts.Any(e => e.HasTypedSecret);
    public PluginEdits Plugins { get; } = new();
    public Guid? Rule { get; set; }
    public Guid? Topic { get; set; }
    public Guid? Server { get; set; }
    public string Page { get; set; } = "General";

    public Drafts SaveDrafts(PublishDraft? publish, ReportDraft? report) => new()
    {
        Publish = publish,
        Report = report,
        Topics = [.. TopicDrafts.Select(e => new TopicDraft(e.Original, e.Draft, e.IsNew, e.Plan.Shape, e.Plan.Threshold))],
        Rules = [.. RuleDrafts.Select(e => new RuleDraft(e.Original, e.Draft, e.IsNew))],
        Servers = [.. ServerDrafts.Select(e => e.ToDraft())],
        SelectedTopic = Topic,
        SelectedRule = Rule,
        SelectedServer = Server,
        NewMarketplace = Plugins.NewMarketplace,
    };

    public void RestoreDrafts(Drafts drafts, Engine engine)
    {
        foreach (var topic in drafts.Topics)
            if (topic.IsNew ? engine.Config.Topic(topic.Draft.Id) is null : engine.Config.Topic(topic.Draft.Id) is not null)
                Topics[topic.Draft.Id] = new(topic.Draft, topic.IsNew)
                {
                    Original = topic.Original, Plan = new(topic.Draft, topic.Shape, topic.Threshold), Dirty = true,
                };
        foreach (var rule in drafts.Rules)
            if (rule.IsNew != engine.Rules.Rules.Any(r => r.Id == rule.Draft.Id))
                Rules[rule.Draft.Id] = new(rule.Draft, rule.IsNew) { Original = rule.Original, Dirty = true };
        foreach (var server in drafts.Servers)
        {
            var current = engine.Config.Server(server.Id);
            if (server.IsNew ? current is null : current is not null)
                Servers[server.Id] = new(current ?? new ServerConfig { Id = server.Id, Url = "" }, server);
        }

        if (drafts.SelectedTopic is { } topicId && !TopicRemoved(topicId)) Topic = topicId;
        if (drafts.SelectedRule is { } ruleId && !RuleRemoved(ruleId)) Rule = ruleId;
        if (drafts.SelectedServer is { } serverId && !ServerRemoved(serverId)) Server = serverId;
        Plugins.NewMarketplace = drafts.NewMarketplace ?? "";
    }

    public bool TopicRemoved(Guid id) => Engine is { } engine && engine.Config.Topic(id) is null
        && Topics.GetValueOrDefault(id)?.IsNew != true;
    public bool ServerRemoved(Guid id) => Engine is { } engine && engine.Config.Server(id) is null
        && Servers.GetValueOrDefault(id)?.IsNew != true;
    public bool RuleRemoved(Guid id) => Engine is { } engine && !engine.Rules.Rules.Any(r => r.Id == id)
        && Rules.GetValueOrDefault(id)?.IsNew != true;

    public void PruneRemoved(string? visiblePage)
    {
        foreach (var id in Topics.Keys.Where(id => TopicRemoved(id) && (visiblePage != "Topics" || Topic != id)).ToArray())
            Topics.Remove(id);
        foreach (var id in Servers.Keys.Where(id => ServerRemoved(id) && (visiblePage != "Servers" || Server != id)).ToArray())
            Servers.Remove(id);
        foreach (var id in Rules.Keys.Where(id => RuleRemoved(id) && (visiblePage != "Rules" || Rule != id)).ToArray())
            Rules.Remove(id);
    }
}

/// <summary>General settings apply at once. Editors keep their drafts until Save.</summary>
internal sealed partial class SettingsWindow : PDWindow
{
    private readonly AppModel _model;
    private readonly PDSettings _pages;
    private readonly ISettingsHost? _host;
    private bool? _allowed;
    private readonly Dictionary<PDField, bool> _generalFields = [];
    private bool _refreshGeneral;

    public SettingsWindow(AppModel model, string page = "", ISettingsHost? host = null) : base("NtfyBar Settings", new Border(), 940, 700)
    {
        _model = model;
        _host = host ?? ((object)model as ISettingsHost);
        Content = _pages = Pages(page);
        Engine.ConfigChanged += RefreshCleanEditor;
        Engine.RulesChanged += RefreshCleanEditor;
        Closed += (_, _) =>
        {
            _refreshGeneral = false;
            Engine.ConfigChanged -= RefreshCleanEditor;
            Engine.RulesChanged -= RefreshCleanEditor;
            _model.Edits.PruneRemoved(null);
        };
        Engine.RulesChanged += RefreshPlugins;
        Closed += (_, _) => Engine.RulesChanged -= RefreshPlugins;
        // Windows' own settings may have changed meanwhile. Only then: a page built anew under the pointer eats the click.
        Activated += (_, _) =>
        {
            if (_allowed != _host?.NotificationsAllowed) RefreshCommandGeneral();
        };
    }

    private void RefreshCleanEditor()
    {
        var edits = _model.Edits;
        edits.PruneRemoved(_pages.Open);
        var dirty = _pages.Open switch
        {
            "Topics" when edits.Topic is { } topic => !edits.TopicRemoved(topic) && edits.Topics.GetValueOrDefault(topic)?.Dirty == true,
            "Servers" when edits.Server is { } server => !edits.ServerRemoved(server) && edits.Servers.GetValueOrDefault(server)?.Dirty == true,
            "Rules" when edits.Rule is { } rule => !edits.RuleRemoved(rule) && edits.Rules.GetValueOrDefault(rule)?.Dirty == true,
            _ => false,
        };
        if (!dirty && _pages.Open is "Topics" or "Servers" or "Rules") _pages.Refresh();
    }

    internal void RefreshCommandGeneral()
    {
        if (_pages.Open != "General") return;
        _refreshGeneral = _generalFields.Any(pair => pair.Key.Box.IsKeyboardFocusWithin || pair.Key.Box.IsFocused ||
            pair.Value && pair.Key.Problem.Length > 0);
        if (!_refreshGeneral) _pages.Refresh();
    }

    private PDField GeneralField(PDField field)
    {
        _generalFields.Add(field, false);
        field.Box.TextChanged += (_, _) =>
        {
            if (_generalFields.ContainsKey(field)) _generalFields[field] = true;
        };
        field.Box.LostFocus += (_, _) =>
        {
            if (_generalFields.ContainsKey(field)) _generalFields[field] = false;
            if (_refreshGeneral) Dispatcher.BeginInvoke(() =>
            {
                if (_refreshGeneral) RefreshCommandGeneral();
            }, DispatcherPriority.Background);
        };
        return field;
    }

    private void RefreshPlugins()
    {
        if (_pages.Open == "Plugins") _pages.Refresh();
    }

    public void Go(string page, string group = "") => _pages.Go(page, group);

    internal PDSettings Pages(string page) => new(
    [
        new("General", PDGlyph.Gear, General),
        new("Topics", PDGlyph.Bell, Topics),
        new("Servers", PDGlyph.Globe, Servers),
        new("Rules", PDGlyph.Filter, Rules),
        new("Plugins", PDGlyph.Shield, PluginsPage),
        new("About", PDGlyph.Info, About),
    ], page.Length > 0 ? page : _model.Edits.Page, p =>
    {
        if (p != "General")
        {
            _generalFields.Clear();
            _refreshGeneral = false;
        }
        _model.Edits.Page = p;
        _model.Edits.PruneRemoved(p);
    });

    private Engine Engine => _model.Engine;

    private static UIElement Beside(PDList list, UIElement editor)
    {
        (list.Width, list.Margin) = (204, new Thickness(24, 4, 0, 24));
        return PD.Fill(editor, left: list);
    }

    private PDButton DiscardEdit(Action discard) =>
        new("Discard Edit", () => { discard(); _pages.Refresh(fromTop: true); }, "Drop the unsaved edit");

    private UIElement RemovedEditor(string message, Action discard)
    {
        var discardEdit = DiscardEdit(discard);
        discardEdit.IsCancel = true;
        var bar = new PDSaveBar(discardEdit);
        bar.Say(message, PDRole.Fix);
        return Fill(new Border(), bottom: bar);
    }

    /// <summary>The save bar of the page that was built last.</summary>
    private PDSaveBar? CurrentBar => Find(_pages);

    private static PDSaveBar? Find(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if ((child as PDSaveBar ?? Find(child)) is { } bar) return bar;
        return null;
    }

    private static string Host(ServerConfig s) => s.BaseUri?.Authority ?? "No address yet";
}
