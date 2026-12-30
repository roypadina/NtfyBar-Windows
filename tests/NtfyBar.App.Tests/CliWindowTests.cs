using System.Windows;
using System.Windows.Controls;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;
using static NtfyBar.App.Tests.Ui;
using static NtfyBar.App.Tests.SettingsPlansTests;

namespace NtfyBar.App.Tests;

public sealed class CliWindowTests
{
    [Fact]
    public void LiveCommandsRespectDraftsAndRefreshGeneral() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        var topic = fixture.Config.Topics[0];
        var window = new SettingsWindow(model, "General");
        try
        {
            model.Edits.Topics[topic.Id] = new TopicEdit(topic.Copy()) { Dirty = true };
            Assert.Contains("Settings has an unsaved edit of this topic.", Run(model, "topics", "mute", topic.Id.ToString()).Err);
            Assert.Equal(0, Run(model, "settings", "set", "publish.title", "From the command").Exit);
            Assert.Contains(Ui.Parts<PDField>(window), field => field.Box.Text == "From the command");
            var settings = Run(model, "settings", "list", "--json");
            Assert.DoesNotContain("system.", settings.Out);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ComposeProtectsDraftsAndFilesInTheDataFolder() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        Assert.Contains("outside NtfyBar's data folder", Run(model, "compose", "--topic", fixture.Config.Topics[0].Id.ToString(),
            "--", fixture.Store.ConfigPath).Err);
        Assert.Equal(0, Run(model, "compose", "--topic", fixture.Config.Topics[0].Id.ToString(), "--text", "Original").Exit);
        Assert.Contains("already has a draft", Run(model, "compose", "--topic", fixture.Config.Topics[1].Id.ToString(), "--text", "Replacement").Err);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        Assert.Equal("Original", publish.Draft!.Message);
    });

    [Fact]
    public void TopicPermissionsSaveWithTheTopicAndExpireOnRename() => Ui.Run(() =>
    {
        using var fixture = new AppFixture(topics: 1);
        using var view = new HiddenView(new SettingsWindow(fixture.Model, "Topics"), 940, 700);
        var root = view.Content;
        var topic = Assert.Single(fixture.Config.Topics);
        Set(root, "Commands may read its messages", true);
        Set(root, "Commands may send to it", true);
        Assert.False(fixture.Store.LoadConfig()!.CommandsMaySend(topic));
        Click(root, "Save");
        Assert.True(fixture.Config.CommandsMayRead(Assert.Single(fixture.Config.Topics)));
        Assert.True(fixture.Config.CommandsMaySend(Assert.Single(fixture.Config.Topics)));

        Find<TextBox>(root, "Topic").Text = "renamed-fixture";
        Click(root, "Save");
        var saved = Assert.Single(fixture.Store.LoadConfig()!.Topics);
        Assert.Null(saved.CommandsReadFor);
        Assert.Null(saved.CommandsSendFor);
    });

    private static CliAnswer Run(AppModel model, params string[] args)
    {
        var parsed = Assert.IsType<CliParsed.Command>(Cli.Parse(args));
        return model.RunCommand(parsed.Value, null, CancellationToken.None).GetAwaiter().GetResult();
    }
}
