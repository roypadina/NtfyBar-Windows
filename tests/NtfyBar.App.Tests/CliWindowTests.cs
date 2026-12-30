using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
        model.ShowSettings("General");
        var window = Assert.Single(Application.Current.Windows.OfType<SettingsWindow>());
        try
        {
            FocusManager.SetFocusedElement(window, Find<ButtonBase>(window, "Reload Files"));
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
    public void ExplorerAddsFilesToAnExistingPublishDraft() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        model.ShowPublish([]);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        publish.Fill("Keep this draft");
        var path = fixture.FileToSend("from-explorer.txt");

        model.HandleStart(new(StartAction.Send, false, [path], null, null));

        Assert.Equal("Keep this draft", publish.Draft!.Message);
        Assert.Equal(path, Assert.Single(publish.Draft.Files));
        Assert.Empty(fixture.Toasts);
        Assert.Empty(fixture.Sent);
    });

    [Fact]
    public void ComposedDraftDoesNotSwitchTopicsWhenItsTopicTurnsOff() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        var id = fixture.Config.Topics[0].Id;
        Assert.Equal(0, Run(model, "compose", "--topic", id.ToString(), "--text", "Keep this target").Exit);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        publish.Hide();
        model.Try(config => config.Topic(id)!.Enabled = false);
        model.ShowPublish([]);

        Assert.Equal(id, publish.Draft!.TopicId);
        Assert.False(Find<ButtonBase>(publish, "Send").IsEnabled);
    });

    [Fact]
    public void CommandFilesRefusesAHardLinkToAnEntryInAppData()
    {
        using var folder = new HardLinkFixture();
        Assert.True(Engine.CommandFiles([folder.OutsideFile], folder.DataFolder));
        Assert.True(CreateHardLink(Path.Combine(folder.DataFolder, "fixture-link"), folder.OutsideFile, 0));
        Assert.False(Engine.CommandFiles([folder.OutsideFile], folder.DataFolder));
    }

    [Fact]
    public void ACompletedSendWithTagsAndPriorityLeavesAnEmptyDraftForCompose() => Ui.Run(() =>
    {
        using var fixture = new AppFixture(topics: 1);
        var model = fixture.Model;
        var id = fixture.Config.Topics[0].Id.ToString();
        Assert.Equal(0, Run(model, "compose", "--topic", id, "--text", "First", "--title", "Custom", "--tags", "test", "--priority", "4").Exit);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        Click(publish, "Send");
        Until(() => !publish.IsSending && publish.Draft is null, "send to finish");
        Assert.Equal(0, Run(model, "compose", "--topic", id, "--text", "Next").Exit);
        Assert.Equal("Next", publish.Draft!.Message);
    });

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, nint security);

    private sealed class HardLinkFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ntfybar-linked-files-");
        public string DataFolder { get; }
        public string OutsideFile { get; }

        public HardLinkFixture()
        {
            DataFolder = Directory.CreateDirectory(Path.Combine(_root.FullName, "data")).FullName;
            OutsideFile = Path.Combine(_root.FullName, "file.txt");
            File.WriteAllText(OutsideFile, "fixture");
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    [Fact]
    public void AHandWrittenDraftDoesNotSwitchTopicsWhenACommandDisablesItsTopic() => Ui.Run(() =>
    {
        using var fixture = new AppFixture(configure: config => config.Commands.AllowProtected = true);
        var model = fixture.Model;
        var topic = fixture.Config.Topics[0];
        model.ShowPublish([]);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        Select(publish, "Topic", topic.DisplayLabel);
        publish.Fill("Leave my draft here");

        Assert.Equal(0, Run(model, "topics", "set", topic.Id.ToString(), "enabled", "off").Exit);

        Assert.Equal(topic.Id, publish.Draft!.TopicId);
        Assert.Equal("Leave my draft here", publish.Draft.Message);
        Assert.False(Find<ButtonBase>(publish, "Send").IsEnabled);
        Assert.Equal("Choose a topic", ((ComboBoxItem)Find<ComboBox>(publish, "Topic").SelectedItem).Content);
    });

    [Fact]
    public void ChoosingThePlaceholderClearsThePublishRecipient() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        var first = fixture.Config.Topics[0];
        Assert.Equal(0, Run(model, "compose", "--topic", first.Id.ToString(), "--text", "Choose the topic").Exit);
        var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>());
        model.Try(config => config.Topic(first.Id)!.Enabled = false);
        Select(publish, "Topic", fixture.Config.Topics[1].DisplayLabel);
        Assert.True(Find<ButtonBase>(publish, "Send").IsEnabled);
        Select(publish, "Topic", "Choose a topic");
        Assert.Null(publish.Draft!.TopicId);
        Assert.False(Find<ButtonBase>(publish, "Send").IsEnabled);
    });

    [Fact]
    public void WindowsSendFilesUsesTheSameDotDotResolutionAsWindows()
    {
        using var fixture = new HardLinkFixture();
        var displayed = Path.Combine(Path.GetDirectoryName(fixture.OutsideFile)!, "missing-folder", "..", Path.GetFileName(fixture.OutsideFile));
        Assert.Equal(fixture.OutsideFile, Path.GetFullPath(displayed));
        Assert.True(Engine.CommandFiles([displayed], fixture.DataFolder));
    }

    [Fact]
    public void CommandPipeNameIncludesTheWindowsSession()
    {
        using var process = Process.GetCurrentProcess();
        Assert.EndsWith($"-{process.SessionId}", CliWindows.PipeName(Path.GetTempPath()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 403, false)]
    [InlineData(1, 500, true)]
    [InlineData(2, 403, false)]
    [InlineData(2, 500, true)]
    public void LegacySendShowsWhatWentOutAndIfOneIsUncertain(int failAt, int status, bool uncertain) => Ui.Run(() =>
    {
        var uploads = 0;
        using var fixture = new AppFixture(server: new Pictures.MadeUpServer(path =>
            path == "/workshop" && ++uploads == failAt ? (HttpStatusCode)status : HttpStatusCode.OK), configure: config =>
        {
            var topic = config.Topics[0];
            topic.CommandsSendFor = config.CommandIdentity(topic);
        });
        var files = new[] { fixture.FileToSend("first.txt"), fixture.FileToSend("second.txt") };
        fixture.Model.HandleStart(new(StartAction.Send, false, files, null, null) { Topic = fixture.Config.Topics[0].Id.ToString() });

        Until(() => fixture.Toasts.Count > 0, "the partial send notice");
        var toast = Assert.Single(fixture.Toasts);
        var sent = failAt - 1;
        Assert.Equal(sent > 0 || uncertain ? "Couldn't send" : "Nothing was sent", toast.Title);
        if (sent > 0 || uncertain) Assert.Contains($"{sent} of 2 went out", toast.Body);
        Assert.Equal(uncertain, toast.Body!.Contains("may have gone out", StringComparison.Ordinal));
        Assert.Equal(failAt, uploads);
    });

    [Fact]
    public void AWelcomeServerEditBlocksCommandsUntilSetupIsAbandoned() => Ui.Run(() =>
    {
        using var fixture = new AppFixture(topics: 0);
        var model = fixture.Model;
        model.ShowWelcome();
        var welcome = Assert.Single(Application.Current.Windows.OfType<Window>(), window => window.Title == "Welcome");
        try
        {
            Select(welcome, "Sign-in", "Access token");
            Find<PasswordBox>(welcome, "Token").Password = "fixture-token";
            var server = fixture.Config.Servers[0];
            var command = Assert.IsType<CliParsed.Command>(Cli.Parse(["servers", "login", server.Id.ToString(), "--token-stdin"]));
            var answer = model.RunCommand(command.Value, "command-token", CancellationToken.None).GetAwaiter().GetResult();
            Assert.Contains("Settings has an unsaved edit of this server.", answer.Err);
            Click(welcome, "Set Up Later");
            Assert.Null(model.SetupEdit);
        }
        finally { if (welcome.IsVisible) welcome.Close(); }
    });

    [Fact]
    public void MessagesLimitUsesMessageDateAndNotArrival()
    {
        Ui.Run(() =>
        {
            using var fixture = new AppFixture();
            var first = fixture.Config.Topics[0];
            var second = fixture.Config.Topics[1];
            var at = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
            RecentItem Row(TopicConfig topic, int seen, int age) => new(new(topic.ServerId, topic,
                new() { Id = $"row-{seen}", Event = "message", Time = at.AddMinutes(-age).ToUnixTimeSeconds(), Topic = topic.Topic },
                ClipKind.Text, Handling.Live, age > 0, at.AddSeconds(seen)));
            fixture.Model.Engine.History.Load([Row(first, 0, 0), Row(second, 1, 10), Row(second, 2, 11)]);
            using var doc = JsonDocument.Parse(Run(fixture.Model, "messages", "list", "--limit", "1", "--json").Out);
            var row = Assert.Single(doc.RootElement.GetProperty("messages").EnumerateArray());
            Assert.Equal(at, row.GetProperty("at").GetDateTimeOffset());
            Assert.True(doc.RootElement.GetProperty("more").GetBoolean());
        });
    }

    [Fact]
    public void GeneralKeepsUnfinishedTextUntilTheFieldIsLeft() => Ui.Run(() =>
    {
        using var fixture = new AppFixture();
        var model = fixture.Model;
        model.ShowSettings("General");
        var window = Assert.Single(Application.Current.Windows.OfType<SettingsWindow>());
        try
        {
            var from = Find<TextBox>(window, "From");
            FocusManager.SetFocusedElement(window, from);
            from.Text = "21:";

            Assert.Equal(0, Run(model, "settings", "set", "publish.title", "New sender").Exit);
            Assert.Same(from, Find<TextBox>(window, "From"));
            Assert.Equal("21:", from.Text);

            FocusManager.SetFocusedElement(window, Find<ButtonBase>(window, "Reload Files"));
            Until(() => Find<TextBox>(window, "Sender name").Text == "New sender", "the deferred settings refresh");
            Assert.NotSame(from, Find<TextBox>(window, "From"));
        }
        finally { window.Close(); }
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
