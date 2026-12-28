using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class SettingsEdits
{
    public Dictionary<Guid, TopicEdit> Topics { get; } = [];
    public Dictionary<Guid, ServerEdit> Servers { get; } = [];
    public Dictionary<Guid, RuleEdit> Rules { get; } = [];
    public PluginEdits Plugins { get; } = new();
    public Guid? Rule { get; set; }
    public Guid? Topic { get; set; }
    public Guid? Server { get; set; }
    public string Page { get; set; } = "General";
}

/// <summary>General settings apply at once. Editors keep their drafts until Save.</summary>
internal sealed partial class SettingsWindow : PDWindow
{
    private readonly AppModel _model;
    private readonly PDSettings _pages;
    private readonly ISettingsHost? _host;
    private bool? _allowed;

    public SettingsWindow(AppModel model, string page = "", ISettingsHost? host = null) : base("NtfyBar Settings", new Border(), 940, 700)
    {
        _model = model;
        _host = host ?? ((object)model as ISettingsHost);
        Content = _pages = Pages(page);
        Engine.RulesChanged += RefreshPlugins;
        Closed += (_, _) => Engine.RulesChanged -= RefreshPlugins;
        // Windows' own settings may have changed meanwhile. Only then: a page built anew under the pointer eats the click.
        Activated += (_, _) =>
        {
            if (_pages.Open == "General" && _allowed != _host?.NotificationsAllowed) _pages.Refresh();
        };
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
    ], page.Length > 0 ? page : _model.Edits.Page, p => _model.Edits.Page = p);

    private Engine Engine => _model.Engine;

    private static UIElement Beside(PDList list, UIElement editor)
    {
        (list.Width, list.Margin) = (204, new Thickness(24, 4, 0, 24));
        return PD.Fill(editor, left: list);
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
