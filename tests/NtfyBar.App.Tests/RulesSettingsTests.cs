using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NtfyBar.Core;
using PadinaDesign;
using static NtfyBar.App.Tests.SettingsPlansTests;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public sealed class RulesSettingsTests
{
    [Fact]
    public void RuleEditorPersistsScopeMatchAndParametersAcrossWindows() => Run(() =>
    {
        using var app = new AppFixture();
        using (var first = Open(app))
        {
            var root = first.Content;
            Click(root, "Add a rule");
            Find<TextBox>(root, "Rule name").Text = "Urgent jobs";
            var topics = Group(root, "Topics");
            Toggle(topics, AppFixture.FirstLabel);
            Toggle(topics, AppFixture.SecondLabel);
            Toggle(topics, "Any topic");
            Toggle(topics, AppFixture.SecondLabel);
            Find<RadioButton>(Group(root, "Conditions"), "Match ANY condition").IsChecked = true;
            Click(Group(root, "Conditions"), "Add condition");
            Select(Group(root, "Conditions"), "Step", "Priority");
            Select(Group(root, "Conditions"), "Comparison", "==");
            Find<TextBox>(Group(root, "Conditions"), "Priority").Text = "4";
            Find<RadioButton>(Group(root, "Then"), "Instead of the topic's plan").IsChecked = true;

            var actions = Group(root, "Actions");
            Click(actions, "Add action");
            Select(actions, "Step", "Run command");
            Assert.Contains(SettingsWindow.CommandRights, Words(actions));
            Find<TextBox>(actions, "Command").Text = "Write-Output $env:NTFY_MESSAGE";
            Find<TextBox>(actions, "Timeout (s)").Text = "47";
            Set(actions, "Copy what it prints", true);
            Set(actions, "Notify on failure", false);
            Find<TextBox>(actions, "Printed something: notification title").Text = "{title}";
            Click(actions, "Add action");
            SelectStep(actions, 1, "Publish message");
            Select(actions, "Topic", AppFixture.FirstLabel);
            Find<TextBox>(actions, "Title template").Text = "Forwarded: {title}";
            Find<TextBox>(actions, "Message template").Text = "{message}";
            Assert.Contains(Words(actions), s => s.Contains("{topicLabel}", StringComparison.Ordinal));
            Assert.Empty(app.Store.LoadRules()!.Rules);
        }

        using var reopened = Open(app);
        Assert.Equal("Urgent jobs", Find<TextBox>(reopened.Content, "Rule name").Text);
        Click(reopened.Content, "Save");
        var rule = Assert.Single(app.Store.LoadRules()!.Rules);
        Assert.Equal("Urgent jobs", rule.Name);
        Assert.Equal(app.Config.Topics[1].Id, Assert.Single(rule.TopicIds));
        Assert.Equal(MatchMode.Any, rule.MatchMode);
        Assert.True(rule.SkipTopicDefaults);
        Assert.Equal("==", Assert.Single(rule.Conditions).Params.String("op"));
        Assert.Equal(4, rule.Conditions[0].Params.Int("value"));
        Assert.Equal("Write-Output $env:NTFY_MESSAGE", rule.Actions[0].Params.String("command"));
        Assert.Equal(47, rule.Actions[0].Params.Int("timeoutSec"));
        Assert.Equal(true, rule.Actions[0].Params.Bool("copyOutput"));
        Assert.Equal(false, rule.Actions[0].Params.Bool("notifyOnFailure"));
        Assert.Equal("{title}", rule.Actions[0].Params.String("outputTitle"));
        Assert.Equal(app.Config.Topics[0].Id.ToString(), rule.Actions[1].Params.String("topicId"));
        Assert.Equal("Forwarded: {title}", rule.Actions[1].Params.String("title"));
        Assert.Equal("{message}", rule.Actions[1].Params.String("message"));
    });

    [Fact]
    public void MouseAndKeyboardMovesPersistAndAnEditorCannotReenableARule() => Run(() =>
    {
        using var app = new AppFixture();
        app.Model.Engine.UpdateRules(new RulesFile { Rules = [new("First"), new("Second"), new("Third")] });
        using var view = Open(app);
        var root = view.Content;
        Click(root, "Move Down");
        Assert.Equal(new[] { "Second", "First", "Third" }, Order());
        Assert.Single(Parts<PDList>(root)).Press(Key.Down, ModifierKeys.Alt);
        Assert.Equal(new[] { "Second", "Third", "First" }, Order());
        Click(root, "Move Up");
        Assert.Equal(new[] { "Second", "First", "Third" }, Order());

        Find<TextBox>(root, "Rule name").Text = "Revised";
        Set(root, "Enable First", false);
        Assert.False(app.Store.LoadRules()!.Rules[1].Enabled);
        Click(root, "Save");
        var saved = app.Store.LoadRules()!.Rules[1];
        Assert.False(saved.Enabled);
        Assert.Equal("Revised", saved.Name);

        IEnumerable<string> Order() => app.Store.LoadRules()!.Rules.Select(r => r.Name);
    });

    [Fact]
    public void MissingProviderAndExtensionsRoundTripAndTheStepCanBeRemoved() => Run(() =>
    {
        using var app = new AppFixture();
        var file = new RulesFile
        {
            Extra = Extra("file"),
            Rules =
            [
                new Rule("From the Mac")
                {
                    Extra = Extra("rule"),
                    Actions =
                    [
                        new RuleStep("sample.missing", Extra("parameters")) { Extra = Extra("step") },
                        new RuleStep("builtin.runShortcut", new() { ["name"] = JsonSerializer.SerializeToElement("Sample Shortcut") }),
                    ],
                },
            ],
        };
        app.Model.Engine.UpdateRules(file);
        using var view = Open(app);
        var root = view.Content;
        Assert.Contains(Words(root), s => s.Contains("plugin unavailable", StringComparison.Ordinal));
        Assert.Contains(Words(root), s => s.Contains("Apple Shortcuts are unavailable on this PC.", StringComparison.Ordinal));
        Find<TextBox>(root, "Rule name").Text = "Imported rule";
        Click(root, "Save");
        var saved = app.Store.LoadRules()!;
        Assert.Equal("file", saved.Extra!["future"].GetString());
        Assert.Equal("rule", saved.Rules[0].Extra!["future"].GetString());
        Assert.Equal("step", saved.Rules[0].Actions[0].Extra!["future"].GetString());
        Assert.Equal("parameters", saved.Rules[0].Actions[0].Params.String("future"));
        Assert.Equal("Sample Shortcut", saved.Rules[0].Actions[1].Params.String("name"));

        var remove = Parts<PDButton>(Group(root, "Actions")).First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Delete Step");
        remove.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Click(root, "Save");
        Assert.Equal("builtin.runShortcut", Assert.Single(app.Store.LoadRules()!.Rules[0].Actions).ProviderId);
    });

    [Fact]
    public void FieldProblemsStayBesideTheField() => Run(() =>
    {
        using var app = new AppFixture();
        app.Model.Engine.UpdateRules(new RulesFile { Rules =
        [
            new Rule("Draft validation")
            {
                Conditions = [new("builtin.titleRegex", new() { ["pattern"] = JsonSerializer.SerializeToElement("[") })],
                Actions = [new("builtin.openURL"), new("builtin.publish", new() { ["topicId"] = JsonSerializer.SerializeToElement(Guid.NewGuid()) })],
            },
        ] });
        using var view = Open(app);
        var root = view.Content;
        var conditions = Group(root, "Conditions");
        Assert.Contains("Invalid regex", Words(conditions));
        Find<TextBox>(conditions, "Pattern").Text = "^build";
        Assert.DoesNotContain("Invalid regex", Words(conditions));
        var actions = Group(root, "Actions");
        Find<TextBox>(actions, "URL template").Text = "file:///example";
        Assert.Contains("Enter an HTTP or HTTPS address.", Words(actions));
        Find<TextBox>(actions, "URL template").Text = "https://builds.example/{id}";
        Assert.DoesNotContain("Enter an HTTP or HTTPS address.", Words(actions));
        Assert.Contains("Choose one of your topics.", Words(actions));
        Select(actions, "Topic", AppFixture.SecondLabel);
        Assert.DoesNotContain("Choose one of your topics.", Words(actions));
    });

    [Fact]
    public void TryUsesNewestOrTypedMessageAndOnlyReportsEffects() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        var engine = app.Model.Engine;
        var topic = Assert.Single(app.Config.Topics);
        engine.UpdateRules(new RulesFile { Rules =
        [
            new Rule("Preview example")
            {
                SkipTopicDefaults = true,
                Conditions = [new("builtin.messageContains", new() { ["needle"] = JsonSerializer.SerializeToElement("match me") })],
                Actions =
                [
                    new("builtin.publish", new()
                    {
                        ["topicId"] = JsonSerializer.SerializeToElement(topic.Id),
                        ["message"] = JsonSerializer.SerializeToElement("{message}"),
                    }),
                    new("builtin.runCommand", new() { ["command"] = JsonSerializer.SerializeToElement("Write-Output $env:NTFY_MESSAGE") }),
                ],
            },
        ] });
        var newest = SettingsRules.Example(topic, "Example title", "Please match me", 4);
        engine.History.Load([newest]);
        var stored = File.ReadAllText(app.Store.RulesPath);
        using var view = Open(app);
        var group = Group(view.Content, "Try it");
        Click(group, "Try it");
        Assert.Contains("The rule matches.", Words(group));
        Assert.Contains("Message contains · Matched", Words(group));
        Assert.Contains("The topic's plan would be skipped.", Words(group));
        Assert.Contains("Publish message · Workshop", Words(group));
        Assert.Contains("Run command", Words(group));

        Select(group, "Message to try", "Type a message");
        Find<TextBox>(group, "Title").Text = "Different sample";
        Find<TextBox>(group, "Message").Text = "Unrelated";
        Select(group, "Priority", "Low");
        Click(group, "Try it");
        Assert.Contains("Message contains · Did not match", Words(group));
        Assert.DoesNotContain("Run command", Words(group));

        Find<TextBox>(group, "Message").Text = "Now match me";
        Click(group, "Try it");
        Assert.Contains("Publish message · Workshop", Words(group));
        Assert.Empty(app.Server.Requests);
        Assert.Equal(0, engine.Commands.Pending(topic.Id));
        Assert.Same(newest, Assert.Single(engine.History.Items));
        Assert.Equal(stored, File.ReadAllText(app.Store.RulesPath));
    });

    private static void SelectStep(DependencyObject group, int index, string name)
    {
        var combo = Parts<ComboBox>(group).Where(c => System.Windows.Automation.AutomationProperties.GetName(c) == "Step").ElementAt(index);
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => Equals(i.Content, name));
        Pump();
    }

    private static HiddenView Open(AppFixture app) => new(new SettingsWindow(app.Model, "Rules"), 940, 700);
}
