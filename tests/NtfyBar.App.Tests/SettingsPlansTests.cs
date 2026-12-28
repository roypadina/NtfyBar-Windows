using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NtfyBar.Core;
using PadinaDesign;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public sealed class SettingsPlansTests
{
    [Fact]
    public void TopicGroupsSaveEveryPartOfThePlanAndKeepExtensions() => Run(() =>
    {
        using var app = new AppFixture(topics: 1, configure: c =>
        {
            c.Extra = Extra("config");
            c.Topics[0].Extra = Extra("topic");
            c.Topics[0].Alerts["2"] = c.Topics[0].Band(2) with { Extra = Extra("band") };
            c.Topics[0].Popup.Extra = Extra("popup");
            c.Topics[0].Retention = c.Topics[0].Retention with { Extra = Extra("history") };
            c.Servers.Add(new ServerConfig { Url = "https://second.example" });
        });
        using var view = new HiddenView(new SettingsWindow(app.Model, "Topics"), 940, 700);
        var root = view.Content;
        Select(root, "Server", "second.example");
        Set(root, "Enabled", false);
        var arrival = Group(root, "When a message arrives");
        Select(arrival, "Show", "Notification and popup");
        Select(Group(root, "When a message arrives"), "Close the popup after", "10 s");
        Set(root, "Handle important messages differently", true);
        Select(Group(root, "Important messages"), "Priority", "Urgent only (5)");
        Select(Group(root, "Important messages"), "Show", "NtfyBar's popup");
        Select(Group(root, "Important messages"), "Sound", "Exclamation");
        Select(root, "Position", "Top right");
        Select(root, "Show over", "Full-screen apps too");
        Set(root, "Copy button", false);
        Set(root, "Open button (click URL)", false);
        Set(root, "Copy the message to the clipboard", true);
        Set(root, "Download attachments", true);
        Set(root, "Copy the downloaded attachment to the clipboard", true);
        Set(root, "Also run all this for messages missed while away", true);
        Set(root, "Run a command", true);
        var also = Group(root, "Also");
        Assert.Contains(SettingsWindow.CommandRights, Words(also));
        Assert.Empty(Find<TextBox>(also, "Command").Text);
        Find<TextBox>(also, "Command").Text = "Write-Output $env:NTFY_TITLE";
        Click(also, "Time limit: more");
        Set(also, "Notify me when it fails", false);
        Click(root, "Keep the last: more");
        Click(root, "…for at most: less");

        Assert.True(Assert.Single(app.Store.LoadConfig()!.Topics).Enabled);
        Click(root, "Save");

        var config = app.Store.LoadConfig()!;
        var topic = Assert.Single(config.Topics);
        Assert.Equal(config.Servers[1].Id, topic.ServerId);
        Assert.False(topic.Enabled);
        Assert.All(new[] { 1, 2, 3, 4 }, p => Assert.Equal(new AlertBand(AlertShow.Both, 10), topic.Band(p).Effective));
        Assert.Equal(new AlertBand(AlertShow.Popup, 0, "SystemExclamation"), topic.Band(5).Effective);
        Assert.Equal(PopupPosition.TopRight, topic.Popup.Position);
        Assert.Equal(PopupLevel.OverFullScreen, topic.Popup.Level);
        Assert.False(topic.Popup.ShowCopy);
        Assert.False(topic.Popup.ShowOpen);
        Assert.True(topic.CopyToClipboard && topic.DownloadAttachments && topic.CopyAttachment && topic.ProcessMissed);
        Assert.Equal(new CommandSettings("Write-Output $env:NTFY_TITLE", 31, false), topic.Command);
        Assert.Equal((550, 29), (topic.Retention.Count, topic.Retention.Days));
        Assert.Equal("config", config.Extra!["future"].GetString());
        Assert.Equal("topic", topic.Extra!["future"].GetString());
        Assert.Equal("band", topic.Band(2).Extra!["future"].GetString());
        Assert.Equal("popup", topic.Popup.Extra!["future"].GetString());
        Assert.Equal("history", topic.Retention.Extra!["future"].GetString());
    });

    [Fact]
    public void CustomRowsKeepTheirOwnPlan() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        using var view = new HiddenView(new SettingsWindow(app.Model, "Topics"), 940, 700);
        var root = view.Content;
        Click(root, "Custom per priority…");
        Select(root, "Min: Show", "Nothing");
        Select(root, "High: Show", "NtfyBar's popup");
        Select(root, "High: Close after", "2 min");
        Select(root, "Urgent: Sound", "Critical Stop");
        Click(root, "Save");
        var saved = Assert.Single(app.Store.LoadConfig()!.Topics);
        Assert.Equal(TopicConfig.PlanShape.Custom, saved.Plan.Shape);
        Assert.Equal(AlertShow.Nothing, saved.Band(1).Show);
        Assert.Equal(new AlertBand(AlertShow.Notification), saved.Band(3));
        Assert.Equal(new AlertBand(AlertShow.Popup, 120), saved.Band(4));
        Assert.Equal("SystemHand", saved.Band(5).Sound);
    });

    [Fact]
    public void TopicTestUsesTheDraftAndSelectedPriorityWithNoServerRequest() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        var host = new Host();
        using var view = new HiddenView(new SettingsWindow(app.Model, "Topics", host), 940, 700);
        var root = view.Content;
        var id = Assert.Single(app.Config.Topics).Id;
        var draft = app.Model.Edits.Topics[id].Draft;
        draft.Label = "Draft label";
        draft.CopyToClipboard = true;
        var button = Find<PDButton>(root, "Send Test Message");
        ChooseMenu(SettingsWindow.TestTopicPriorities(host, draft, button, Assert.Single(Parts<PDSaveBar>(root))), "Urgent");
        Assert.Equal(5, host.TestedPriority);
        Assert.Equal("Draft label", host.TestedTopic!.Label);
        Assert.True(host.TestedTopic.CopyToClipboard);
        Assert.NotSame(draft, host.TestedTopic);
        Assert.Empty(app.Server.Requests);
        Assert.Equal(AppFixture.FirstLabel, app.Store.LoadConfig()!.Topic(id)!.Label);
        Assert.Contains("Test complete", Words(root));
    });

    [Fact]
    public void ShortcutProblemsFollowTheCurrentDraftAndClearWhenCorrected() => Run(() =>
    {
        using var app = new AppFixture(configure: c =>
        {
            c.Topics[0].CopyLatestHotkey = "Ctrl+Alt+E";
            c.Topics[0].RunLatestHotkey = "Ctrl+Alt+R";
            c.Topics[0].SendClipboardHotkey = "Ctrl+Alt+S";
            c.Topics[1].CopyLatestHotkey = "Ctrl+Alt+E";
        });
        var host = new Host();
        var id = app.Config.Topics[0].Id;
        host.Problems[new(id, HotkeyAction.SendClipboard)] = "This shortcut is in use by another app.";
        using var view = new HiddenView(new SettingsWindow(app.Model, "Topics", host), 940, 700);
        var group = Group(view.Content, "Shortcuts");
        var rows = Parts<PDShortcut>(group).ToArray();
        Assert.Contains("already used", rows[0].Problem);
        Assert.Equal("Add a command to run.", rows[1].Problem);
        Assert.Equal(host.Problems[new(id, HotkeyAction.SendClipboard)], rows[2].Problem);
        Find<TextBox>(group, "Command").Text = "Write-Output $env:NTFY_TITLE";
        Assert.Equal("", rows[1].Problem);
        Click(rows[0], "Remove shortcut");
        Assert.Equal("", rows[0].Problem);
        Click(view.Content, "Save");
        var saved = app.Store.LoadConfig()!.Topic(id)!;
        Assert.Null(saved.CopyLatestHotkey);
        Assert.Equal("Ctrl+Alt+R", saved.RunLatestHotkey);
        Assert.Equal("Ctrl+Alt+S", saved.SendClipboardHotkey);
        Assert.Equal("Write-Output $env:NTFY_TITLE", saved.RunLatestCommand);
    });

    [Fact]
    public void GeneralChangesApplyImmediatelyAndRestoreOnlyKnownPopupStyles() => Run(() =>
    {
        using var app = new AppFixture(configure: c =>
        {
            c.AlertStyles["futurePriority"] = JsonSerializer.SerializeToElement("FutureStyle");
            c.QuietHours.Extra = Extra("hours");
            c.PausedUntil = MuteTime.Always;
        });
        var host = new Host();
        using var view = new HiddenView(new SettingsWindow(app.Model, "General", host), 940, 700);
        var root = view.Content;
        Select(root, "Clicking the bell opens", "Menu");
        Select(root, "Low and min priority", "Capsule");
        Select(root, "Default priority", "Island");
        Select(root, "High priority", "Thread");
        Select(root, "Urgent priority", "Capsule");
        Select(root, "Messages in a group", "Always expanded");
        Click(root, "Preview urgent priority");
        Assert.Equal(PopupUrgency.Urgent, host.Previewed);
        var saved = app.Store.LoadConfig()!;
        Assert.Equal(BellOpens.Menu, saved.BellOpens);
        Assert.Equal(AlertStyle.Capsule, saved.AlertStyleFor(PopupUrgency.Low));
        Assert.Equal(AlertStyle.Island, saved.AlertStyleFor(PopupUrgency.Normal));
        Assert.Equal(AlertStyle.Thread, saved.AlertStyleFor(PopupUrgency.High));
        Assert.Equal(AlertStyle.Capsule, saved.AlertStyleFor(PopupUrgency.Urgent));
        Assert.Equal(GroupRows.AlwaysExpanded, saved.GroupRows);
        Click(root, "Restore Defaults");
        saved = app.Store.LoadConfig()!;
        Assert.Equal(GroupRows.ClickToExpand, saved.GroupRows);
        Assert.All(Enum.GetValues<PopupUrgency>(), u => Assert.Equal(u.DefaultStyle(), saved.AlertStyleFor(u)));
        Assert.Equal("FutureStyle", Assert.Single(saved.AlertStyles).Value.GetString());

        Set(root, "Cap the priority of messages NtfyBar sends", false);
        Find<TextBox>(root, "From").Text = "2:00";
        Assert.Equal("20:00", app.Store.LoadConfig()!.QuietHours.Start);
        Find<TextBox>(root, "To").Text = "07:30";
        Assert.Equal("09:00", app.Store.LoadConfig()!.QuietHours.End);
        Find<TextBox>(root, "From").Text = "21:10";
        Select(root, "Highest priority during quiet hours", "Default");
        var hours = app.Store.LoadConfig()!.QuietHours;
        Assert.False(hours.Enabled);
        Assert.Equal(("21:10", "07:30", 3), (hours.Start, hours.End, hours.MaxPriority));
        Assert.Equal("hours", hours.Extra!["future"].GetString());
        Click(root, "Resume");
        Assert.Null(app.Store.LoadConfig()!.PausedUntil);
    });

    [Fact]
    public void PanelTopicsAndReloadUseTheCurrentConfig() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = new HiddenView(new SettingsWindow(app.Model, "General"), 940, 700);
        var root = view.Content;
        var popup = Assert.Single(Parts<Popup>(root), p => p.Child is not null && Parts<PDChecks>(p.Child).Any());
        var panel = popup.Child;
        Toggle(panel, AppFixture.FirstLabel);
        Assert.Equal(new[] { false, true }, app.Store.LoadConfig()!.Topics.Select(t => t.InPanel));
        Click(panel, "Select None");
        Assert.All(app.Store.LoadConfig()!.Topics, t => Assert.False(t.InPanel));
        Click(panel, "Select All");
        Assert.All(app.Store.LoadConfig()!.Topics, t => Assert.True(t.InPanel));

        var edited = app.Store.LoadConfig()!;
        edited.BellOpens = BellOpens.Menu;
        app.Store.SaveConfig(edited);
        Click(root, "Reload Files");
        Assert.Equal(BellOpens.Menu, app.Config.BellOpens);
    });

    internal static PDGroup Group(DependencyObject root, string title) => Assert.Single(Parts<PDGroup>(root), g => g.Title == title);

    internal static void Set(DependencyObject root, string name, bool on)
    {
        Find<CheckBox>(root, name).IsChecked = on;
        Pump();
    }

    internal static void Toggle(DependencyObject root, string name)
    {
        var check = Find<CheckBox>(root, name);
        var peer = new CheckBoxAutomationPeer(check);
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle)).Toggle();
        Pump();
    }

    internal static Dictionary<string, JsonElement> Extra(string value) => new() { ["future"] = JsonSerializer.SerializeToElement(value) };

    private sealed class Host : ISettingsHost
    {
        internal Dictionary<HotkeySlot, string> Problems { get; } = [];
        public IReadOnlyDictionary<HotkeySlot, string> HotKeyProblems => Problems;
        internal TopicConfig? TestedTopic { get; private set; }
        internal int TestedPriority { get; private set; }
        internal PopupUrgency? Previewed { get; private set; }

        public void SuspendTopicHotKeys(bool suspended) { }
        public void PreviewPopup(PopupUrgency urgency) => Previewed = urgency;
        public Task<string> TestTopic(TopicConfig draft, int priority)
        {
            TestedTopic = draft;
            TestedPriority = priority;
            return Task.FromResult("");
        }
    }
}
