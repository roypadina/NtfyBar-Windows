using System.IO;
using System.Net.Http;
using NtfyBar.Core;
using Pictures;
using System.Windows.Controls;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public class ReviewRegressionTests
{
    [Theory]
    [InlineData("http://relay.example")]
    [InlineData("https://other.example")]
    [InlineData("https://relay.example:8443")]
    public void ServerEditorRequiresFreshCredentialsForAnotherOrigin(string address)
    {
        foreach (var auth in new[] { ServerAuth.WithBasic("example-user", "example-password"), ServerAuth.WithToken("tk_example") })
        {
            var edit = new ServerEdit(new ServerConfig { Url = AppFixture.Address, Auth = auth }) { Url = address };
            Assert.Null(edit.Build().Server);
        }
    }

    [Fact]
    public void WelcomeKeepsExistingSubscriptionsWhenAddingAnotherServer() => Run(() =>
    {
        using var app = new AppFixture();
        var original = Assert.Single(app.Config.Servers);
        using var view = new HiddenView(Welcome.Window(app.Model), Welcome.Width, 720);
        Click(view.Content, "Add a Topic…");
        Find<TextBox>(view.Content, "Address").Text = "https://other.example";
        Find<TextBox>(view.Content, "Topic name").Text = "new-messages";
        Click(view.Content, "Connect");
        Until(() => app.Config.Topics.Count == 3, "new topic");
        var added = Assert.Single(app.Config.Topics, t => t.Topic == "new-messages");
        Assert.NotEqual(original.Id, added.ServerId);
        Assert.Equal(AppFixture.Address, app.Config.Server(original.Id)!.Url);
        Assert.All(app.Config.Topics.Where(t => t.Id != added.Id), t => Assert.Equal(original.Id, t.ServerId));
    });

    [Fact]
    public void WelcomeKeepsExistingSubscriptionsWhenAddingAnotherPathOnTheSameHost() => Run(() =>
    {
        using var app = new AppFixture();
        var original = Assert.Single(app.Config.Servers);
        using var view = new HiddenView(Welcome.Window(app.Model), Welcome.Width, 720);
        Click(view.Content, "Add a Topic…");
        const string address = AppFixture.Address + "/another-relay";
        Find<TextBox>(view.Content, "Address").Text = address;
        Find<TextBox>(view.Content, "Topic name").Text = "new-messages";
        Click(view.Content, "Connect");
        Until(() => app.Config.Topics.Count == 3, "new topic");

        var added = Assert.Single(app.Config.Topics, t => t.Topic == "new-messages");
        Assert.NotEqual(original.Id, added.ServerId);
        Assert.Equal(address, app.Config.Server(added.ServerId)!.Url);
        Assert.Equal(AppFixture.Address, app.Config.Server(original.Id)!.Url);
        Assert.All(app.Config.Topics.Where(t => t.Id != added.Id), t => Assert.Equal(original.Id, t.ServerId));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("tk_other")]
    [InlineData("tk_tested")]
    public void WelcomeReusesAnotherServerOnlyWhenItsSignInMatchesTheTest(string? existingToken) => Run(() =>
    {
        const string address = "https://second.example";
        const string tested = "tk_tested";
        var second = new ServerConfig { Url = address, Auth = existingToken is null ? new() : ServerAuth.WithToken(existingToken) };
        using var app = new AppFixture(configure: config =>
        {
            config.Servers[0].Auth = ServerAuth.WithToken("tk_first");
            config.Servers.Add(second);
            config.Topics[1].ServerId = second.Id;
        });
        using var view = new HiddenView(Welcome.Window(app.Model), Welcome.Width, 720);
        Click(view.Content, "Add a Topic…");
        Find<TextBox>(view.Content, "Address").Text = address;
        Find<PasswordBox>(view.Content, "Token").Password = tested;
        Find<TextBox>(view.Content, "Topic name").Text = "new-messages";
        Click(view.Content, "Connect");
        Until(() => app.Config.Topics.Count == 3, "new topic");

        var config = app.Store.LoadConfig()!;
        var added = Assert.Single(config.Topics, t => t.Topic == "new-messages");
        Assert.Equal(tested, config.Server(added.ServerId)!.Auth.Token);
        Assert.Equal(existingToken, config.Server(second.Id)!.Auth.Token);
        Assert.Equal("tk_first", config.Servers[0].Auth.Token);
        Assert.Equal(existingToken == tested, added.ServerId == second.Id);
        var request = Assert.Single(app.Server.Requests, r => r.Uri.Query.Contains("poll=1", StringComparison.Ordinal));
        Assert.Equal("Bearer " + tested, request.Headers["Authorization"]);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionEndingSavesBeforeTheHandlerReturnsEvenWithAnActiveCommand(bool quitAlreadyStarted) => Run(() =>
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var server = new SingleMessageServer(now);
        using var app = new AppFixture(topics: 1, handler: server, commandRunner: new HeldRunner(),
            configure: c => c.Topics[0].CopyToClipboard = true);
        Until(() => app.Clipboard.Count == 1, "automatic copy");
        Assert.Equal("copied once", Assert.Single(app.Clipboard));
        var row = Assert.Single(app.Model.Recent.Items);
        app.Model.Engine.RunCommand(new("invented command"), row);
        if (quitAlreadyStarted) app.Model.Quit();
        app.Model.Recent.SetRead([row], true);

        app.Model.EndSession();

        var saved = Assert.Single(app.Store.LoadRecent(app.Config));
        Assert.Equal("copied", saved.Id);
        Assert.True(saved.Read);
        Assert.True(app.Store.LoadState()[row.Message.ServerId].HasSeen(row.Ntfy));
        Assert.False(app.Model.CanPerformEffects);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SharedUserFoldersRequireTheSetupProgram(int index)
    {
        var profile = Path.Combine(Path.GetTempPath(), "example-profile");
        string[] folders = [profile, Path.Combine(profile, "Desktop"), Path.Combine(profile, "Documents"), Path.Combine(profile, "Downloads")];
        var message = Assert.Throws<IOException>(() => PluginSandboxFiles.RequireSeparateProgramFolder(
            folders[index].ToUpperInvariant() + Path.DirectorySeparatorChar, folders));
        Assert.Contains("Install NtfyBar with its setup", message.Message);
        PluginSandboxFiles.RequireSeparateProgramFolder(Path.Combine(folders[index], "NtfyBar"), folders);
    }

    private sealed class HeldRunner : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(CommandSettings settings, RecentItem item, TopicConfig topic, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The held command should be canceled by shutdown.");
        }
    }

    private sealed class SingleMessageServer(long time) : HttpMessageHandler
    {
        private int _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _requests) != 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            var body = $$"""
                {"id":"opened","event":"open","time":{{time - 1}},"topic":"workshop"}
                {"id":"copied","event":"message","time":{{time}},"topic":"workshop","message":"copied once"}
                """;
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body + "\n") };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WelcomeUsesTheServerOnDiskWhenTheConnectionCheckFinishes(bool removed) => Run(() =>
    {
        using var gate = new GatedServer(r => r.RequestUri!.Query.Contains("poll=1", StringComparison.Ordinal));
        using var app = new AppFixture(topics: 0, handler: gate, configure: c => c.Servers[0].Auth = ServerAuth.WithToken("tk_old"));
        using var view = new HiddenView(Welcome.Window(app.Model), Welcome.Width, 720);
        Find<TextBox>(view.Content, "Topic name").Text = "tested-topic";
        Click(view.Content, "Connect");
        Assert.True(gate.Entered.Task.IsCompleted);

        var outside = app.Config.Clone();
        if (removed) outside.Servers.Clear();
        else
        {
            outside.Servers[0].Auth.Token = "tk_new";
            outside.Servers[0].Extra = new() { ["futureValue"] = System.Text.Json.JsonSerializer.SerializeToElement(true) };
        }
        app.Store.SaveConfig(outside);
        gate.Release.TrySetResult();

        if (removed)
        {
            Until(() => Words(view.Content).Any(w => w.Contains("This server was removed", StringComparison.Ordinal)), "removed server notice");
            var saved = app.Store.LoadConfig()!;
            Assert.Empty(saved.Servers);
            Assert.Empty(saved.Topics);
        }
        else
        {
            Until(() => app.Config.Topics.Count == 1, "new topic");
            var server = Assert.Single(app.Config.Servers);
            Assert.Equal(outside.Servers[0].Id, server.Id);
            Assert.Equal("tk_new", server.Auth.Token);
            Assert.True(server.Extra!["futureValue"].GetBoolean());
        }
    });

    [Fact]
    public void SettingsTestConnectionDoesNotSendTheSavedTokenToAnotherOrigin() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Servers[0].Auth = ServerAuth.WithToken("tk_example"));
        using var view = new HiddenView(new SettingsWindow(app.Model, "Servers"), 940, 700);
        Find<TextBox>(view.Content, "Address").Text = "https://other.example";
        Click(view.Content, "Test Connection");
        Assert.Contains(Words(view.Content), word => word.Contains("Enter the access token.", StringComparison.Ordinal));
        Assert.DoesNotContain(app.Server.Requests, r => r.Uri.Host == "other.example");
        Click(view.Content, "Save");
        Assert.Equal(AppFixture.Address, Assert.Single(app.Config.Servers).Url);
    });

    [Fact]
    public void PreviewMarkdownAttachmentAndOpenButtonsCannotActivateLinks() => Run(() =>
    {
        var content = PopupFixtures.Content(PopupUrgency.High) with
        {
            IsPreview = true,
            Blocks = [new PopupContent.TextBlock("[Read the log](https://example.com/log)", Markdown: true)],
            Attachment = new("Example file", new Uri("https://example.com/file")),
        };
        var body = new PopupDetails(content, _ => throw new InvalidOperationException()).Draw(expanded: true);
        Assert.Empty(Parts<System.Windows.Documents.Hyperlink>(body));
        Assert.Contains("Read the log", Written(body));
        var link = new PopupContent.Button("open", "Open", new NtfyBar.Core.PopupAction.Open(new("https://example.com")));
        var interaction = new PopupInteraction((_, _) => throw new InvalidOperationException());
        Assert.Equal(new PopupInteraction.Result(), interaction.Run(content, link).GetAwaiter().GetResult());
    });

    [Fact]
    public void FailedPluginButtonReportsFailureWithoutDismissingOrReading() => Run(() =>
    {
        using var app = new AppFixture();
        var topic = app.Config.Topics[0];
        var item = SettingsRules.Example(topic, "Example", "Message body", 3);
        app.Model.Engine.History.Insert(item);
        var button = new PopupContent.Button("ack", "ACK", new NtfyBar.Core.PopupAction.Plugin("ack"), Clears: true);
        var content = PopupContent.ForMessage(new(item, topic.DisplayLabel, new PopupSettings())) with
        {
            Plugin = new("example.missing", System.Text.Json.JsonSerializer.SerializeToElement(new { }), 1),
            Buttons = [button],
        };
        app.Popups.Show(content, AlertStyle.Hairline, GroupRows.ClickToExpand);
        var interaction = new PopupInteraction(app.Model.PerformPopup);
        var result = interaction.Run(content, button).GetAwaiter().GetResult();
        Assert.Equal(new PopupInteraction.Result(Label: "Failed ✗", Failed: true), result);
        Assert.Same(content, Assert.Single(app.Popups.Visible).Value.Content);
        Assert.False(item.Read);
    });

    [Fact]
    public void CleanTopicEditorFollowsReloadAndDirtySaveKeepsTheNewerCommand() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Topics[0].Command = new("original command"));
        using var view = new HiddenView(new SettingsWindow(app.Model, "Topics"), 940, 700);
        var outside = app.Config.Clone();
        outside.Topics[0].Label = "External label";
        app.Store.SaveConfig(outside);
        Assert.True(app.Model.Engine.ReloadFromDisk());
        Assert.Equal("External label", Find<TextBox>(view.Content, "Label").Text);

        Find<TextBox>(view.Content, "Label").Text = "Local label";
        outside = app.Config.Clone();
        outside.Topics[0].Command = null;
        outside.Topics[0].Extra = new() { ["futureValue"] = System.Text.Json.JsonSerializer.SerializeToElement(true) };
        app.Store.SaveConfig(outside);
        Click(view.Content, "Save");
        var saved = app.Store.LoadConfig()!.Topics[0];
        Assert.Equal("Local label", saved.Label);
        Assert.Null(saved.Command);
        Assert.True(saved.Extra!["futureValue"].GetBoolean());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WelcomeIgnoresAConnectionResultAfterAnEditOrBack(bool back) => Run(() =>
    {
        using var gate = new GatedServer(r => r.RequestUri!.Query.Contains("poll=1", StringComparison.Ordinal));
        using var app = new AppFixture(handler: gate);
        using var view = new HiddenView(Welcome.Window(app.Model), Welcome.Width, 720);
        Click(view.Content, "Add a Topic…");
        Find<TextBox>(view.Content, "Topic name").Text = "tested-topic";
        Click(view.Content, "Connect");
        Assert.True(gate.Entered.Task.IsCompleted);
        var connect = Find<System.Windows.Controls.Primitives.ButtonBase>(view.Content, "Connect");
        if (back) Click(view.Content, "Back");
        else Find<TextBox>(view.Content, "Topic name").Text = "untested-topic";
        gate.Release.TrySetResult();
        Until(() => connect.IsEnabled, "old connection check to return");
        Assert.Equal(2, app.Config.Topics.Count);
    });

    [Fact]
    public void FilesAddedWhilePublishingWaitForTheNextSend() => Run(() =>
    {
        using var gate = new GatedServer(r => r.Method == HttpMethod.Post);
        using var app = new AppFixture(handler: gate);
        var window = new PublishWindow(app.Model);
        using var view = new HiddenView(window, 520, 690);
        var file = Path.Combine(app.Store.Directory, "later.txt");
        File.WriteAllText(file, "Made-up file");
        Find<TextBox>(view.Content, "Message").Text = "First send";
        Click(view.Content, "Send");
        Assert.True(gate.Entered.Task.IsCompleted);
        window.AddFiles([file]);
        Assert.DoesNotContain("later.txt", Words(view.Content));
        gate.Release.TrySetResult();
        Until(() => Words(view.Content).Contains("later.txt"), "next draft file");
        Assert.DoesNotContain(gate.Server.Requests, r => r.Method == HttpMethod.Put);
    });

    [Fact]
    public void UpdateActivityIncludesDirtySettingsAndPublishWithOnlyTags() => Run(() =>
    {
        using var app = new AppFixture();
        using var settings = new HiddenView(new SettingsWindow(app.Model, "Topics"), 940, 700);
        Find<TextBox>(settings.Content, "Label").Text = "An unfinished label";
        Assert.Equal("Settings has unsaved edits", app.Model.BusyWith);
        var publish = new PublishWindow(app.Model);
        using var view = new HiddenView(publish, 520, 690);
        Find<TextBox>(view.Content, "Tags").Text = "draft-tag";
        Assert.True(publish.HasDraft);
    });

    [Theory]
    [InlineData("Topics", "Label", "This topic was removed from config.json.", false)]
    [InlineData("Servers", "Address", "This server was removed from config.json.", true)]
    [InlineData("Rules", "Rule name", "This rule was removed from rules.json.", false)]
    public void ARemovedEditorReportsTheRemovalAndReleasesTheUpdateBlock(string page, string field, string notice, bool discard) => Run(() =>
    {
        using var app = new AppFixture(topics: page == "Servers" ? 0 : 2);
        app.Model.Engine.UpdateRules(new RulesFile { Rules = [new("Example")] });
        var window = new SettingsWindow(app.Model, page);
        using var view = new HiddenView(window, 940, 700);
        Find<TextBox>(view.Content, field).Text = page == "Servers" ? "https://draft.example" : "Unsaved name";
        Assert.Equal("Settings has unsaved edits", app.Model.BusyWith);

        var config = app.Config.Clone();
        switch (page)
        {
            case "Topics": config.Topics.RemoveAt(0); app.Store.SaveConfig(config); break;
            case "Servers": config.Servers.Clear(); app.Store.SaveConfig(config); break;
            case "Rules": app.Store.SaveRules(new RulesFile()); break;
        }
        Assert.True(app.Model.Engine.ReloadFromDisk());
        Assert.Contains(notice, Words(view.Content));
        Assert.Null(app.Model.BusyWith);
        if (discard) Click(view.Content, "Discard Edit");
        else window.Go("General");

        Assert.DoesNotContain(notice, Words(view.Content));
        var edits = app.Model.Edits;
        Assert.Empty(edits.Topics);
        Assert.Empty(edits.Servers);
        Assert.Empty(edits.Rules);
    });

    [Fact]
    public void LongHeaderAndBodyShareOneScrollViewer() => Run(() =>
    {
        var feed = new PopupFeed();
        feed.Add(new PopupContent { Key = "one", Header = string.Concat(Enumerable.Repeat("Long heading ", 120)),
            Title = "Popup title", Icon = "bell.fill", Blocks = [new PopupContent.TextBlock("Popup body")] }, AlertStyle.Hairline);
        var popup = PopupView.Picture(feed, maxHeight: 110);
        using var view = new HiddenView(popup, 520, 110);
        var scroll = Assert.Single(Parts<ScrollViewer>(view.Content), s => s.Content is Panel);
        Assert.Contains("Popup body", Written((System.Windows.DependencyObject)scroll.Content));
    });

    [Fact]
    public void StartReceiptOnlySucceedsWhenTheOwnerAcceptedTheRequest() => Run(() =>
    {
        using var app = new AppFixture(topics: null);
        var messages = new StartMessage(app.Store.Directory);
        var id = messages.RequestReceipt();
        var request = new StartRequest(new(StartAction.Send, false, ["example.txt"], null, null), ReceiptId: id);
        Assert.False(messages.WaitForReceipt(id, TimeSpan.Zero));
        Assert.False(messages.Accept(request));
        var next = messages.RequestReceipt();
        Assert.True(messages.Accept(request with { ReceiptId = next }));
        Assert.True(messages.WaitForReceipt(next, TimeSpan.Zero));
    });

    [Fact]
    public void ShortcutCollisionNamesBothFields() => Run(() =>
    {
        using var app = new AppFixture(configure: c =>
        {
            c.Publish.Hotkey = "Ctrl+Alt+C";
            c.Topics[0].SendClipboardHotkey = "Alt+Ctrl+C";
        }, registerKey: (string _, Action _, out string? error) => { error = null; return null; });
        app.Model.ApplyHotKey(quiet: true);
        using var topics = new HiddenView(new SettingsWindow(app.Model, "Topics"), 940, 700);
        var topicShortcut = Assert.Single(Parts<PadinaDesign.PDShortcut>(topics.Content),
            row => row.Problem.Contains("Send Clipboard shortcut", StringComparison.Ordinal));
        Assert.Contains("General", topicShortcut.Problem);
        using var general = new HiddenView(new SettingsWindow(app.Model, "General"), 940, 700);
        Assert.Contains(AppFixture.FirstLabel, Assert.Single(Parts<PadinaDesign.PDShortcut>(general.Content)).Problem);
    });

    [Fact]
    public void ADelayedFileCopyCannotReplaceNewerText() => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.CopyAutomatically(2, () => app.Model.CopyText("newer text")));
        Assert.False(app.Model.CopyAutomatically(1, () => throw new InvalidOperationException("old file reached clipboard")));
        Assert.Equal("newer text", Assert.Single(app.Clipboard));
    });

    // TextBlock.Text is empty when the text was added as inlines.
    private static string Written(System.Windows.DependencyObject root) =>
        string.Concat(Parts<System.Windows.Documents.Run>(root).Select(run => run.Text));

    private sealed class GatedServer(Func<HttpRequestMessage, bool> hold) : HttpMessageHandler
    {
        internal MadeUpServer Server { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (hold(request))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            using var server = new HttpMessageInvoker(Server, disposeHandler: false);
            return await server.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Server.Dispose();
            base.Dispose(disposing);
        }
    }
}
