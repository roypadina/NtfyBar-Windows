using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using Pictures;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public class DraftTests
{
    [Fact]
    public void PublishComesBackEvenAfterAnotherExitWithoutOpeningTheWindow() => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        var file = app.FileToSend("example.txt");
        app.Model.ShowPublish([file]);
        var window = Visible<PublishWindow>();
        Find<TextBox>(window, "Message").Text = "A message to finish";
        Find<TextBox>(window, "Title").Text = "Example title";
        Find<TextBox>(window, "Tags").Text = "one, two";
        Select(window, "Topic", AppFixture.SecondLabel);
        Select(window, "Priority", "5 · Urgent");
        window.Close();
        app.Model.EndSession();

        using (var unopened = Start(app))
        {
            Assert.Null(unopened.BusyWith);
            unopened.EndSession();
        }
        File.Delete(file);
        using var restored = Start(app);
        restored.ShowPublish([]);
        window = Visible<PublishWindow>();
        Assert.Equal("A message to finish", Find<TextBox>(window, "Message").Text);
        Assert.Equal("Example title", Find<TextBox>(window, "Title").Text);
        Assert.Equal("one, two", Find<TextBox>(window, "Tags").Text);
        Assert.Equal(5, window.Draft!.Priority);
        Assert.Equal(app.Config.Topics[1].Id, window.Draft.TopicId);
        Assert.Contains("example.txt", Words(window));
        Click(window, "Send");
        Assert.Contains("Couldn't send: a file could not be read", Words(window));
        Assert.Equal(file, Assert.Single(window.Draft!.Files));
    });

    [Fact]
    public void SettingsRestoreSelectionsMergeBasesAndTopicPlan() => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        var first = app.Config.Topics[0];
        var second = app.Config.Topics[1];
        var rule = new Rule("Example rule") { TopicIds = [second.Id] };
        app.Model.Engine.UpdateRules(new RulesFile { Rules = [rule] });
        var edits = app.Model.Edits;
        edits.Topics[first.Id] = new(first.Copy()) { Dirty = true };
        var topic = edits.Topics[second.Id] = new(second.Copy()) { Dirty = true };
        topic.Draft.Label = "An unsaved label";
        topic.Plan.UseImportant(4, topic.Draft.Band(3));
        edits.Topic = second.Id;
        var ruleEdit = edits.Rules[rule.Id] = new(Rule.FromJson(JsonSerializer.SerializeToElement(SettingsMerge.Snapshot(rule))))
            { Dirty = true, TestTitle = "Sample title", TestBody = "Sample body", TypedMessage = true };
        ruleEdit.Draft.Name = "An unsaved rule name";
        edits.Rule = rule.Id;
        var server = Assert.Single(app.Config.Servers);
        edits.Servers[server.Id] = new(server) { Dirty = true, Url = AppFixture.Address + "/path" };
        edits.Server = server.Id;
        edits.Plugins.NewMarketplace = "https://catalog.example";
        Assert.Equal("", app.Model.Update(c => c.Topic(second.Id)!.InPanel = false));
        app.Model.EndSession();

        using var restored = Start(app);
        edits = restored.Edits;
        Assert.Equal(2, edits.Topics.Count);
        Assert.Equal(second.Id, edits.Topic);
        Assert.Equal(rule.Id, edits.Rule);
        Assert.Equal(server.Id, edits.Server);
        Assert.Equal(AppFixture.Address + "/path", edits.Servers[server.Id].Url);
        Assert.Equal("https://catalog.example", edits.Plugins.NewMarketplace);
        topic = edits.Topics[second.Id];
        Assert.Equal(TopicConfig.PlanShape.Important, topic.Plan.Shape);
        Assert.Equal(4, topic.Plan.Threshold);
        Assert.Equal(TopicConfig.PlanShape.Same, topic.Draft.Plan.Shape);
        var merged = TopicConfig.FromJson(SettingsMerge.Apply(topic.Original, topic.Draft, restored.Engine.Config.Topic(second.Id)!));
        Assert.False(merged.InPanel);
        Assert.Equal("An unsaved label", merged.Label);
        ruleEdit = edits.Rules[rule.Id];
        Assert.Equal("Example rule", ruleEdit.Original["name"]!.GetValue<string>());
        Assert.Equal([second.Id], ruleEdit.Draft.TopicIds);
        Assert.False(ruleEdit.TypedMessage);
        Assert.Empty(ruleEdit.TestTitle);
        Assert.Empty(ruleEdit.TestBody);
        using var settings = new HiddenView(new SettingsWindow(restored, "Topics"), 940, 700);
        Assert.Equal("An unsaved label", Find<TextBox>(settings.Content, "Label").Text);
    });

    [Theory]
    [InlineData(false, "Password", "Enter the username and the password.")]
    [InlineData(true, "Token", "Enter the access token.")]
    public void TypedSecretStaysOutOfTheFileAndSaveRequiresItAgain(bool token, string field, string problem) => Run(() =>
    {
        const string savedSecret = "saved-example-value", typedSecret = "typed-example-value";
        var protector = new DpapiProtector();
        using var app = new AppFixture(protector: protector, configure: c => c.Servers[0].Auth =
            token ? ServerAuth.WithToken(savedSecret) : ServerAuth.WithBasic("example-user", savedSecret));
        Assert.True(app.Model.StartEngine());
        var server = Assert.Single(app.Config.Servers);
        app.Model.Edits.Servers[server.Id] = new(server)
            { Dirty = true, Pass = token ? "" : typedSecret, Token = token ? typedSecret : "" };
        app.Model.Edits.Server = server.Id;
        app.Model.EndSession();

        var plain = Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(app.Store.DraftsPath)));
        Assert.DoesNotContain(savedSecret, plain);
        Assert.DoesNotContain(typedSecret, plain);
        Assert.Contains("\"secretTyped\": true", plain);

        using (var unopened = Start(app))
        {
            Assert.Null(unopened.BusyWith);
            unopened.EndSession();
        }
        using var restored = Start(app);
        var edit = restored.Edits.Servers[server.Id];
        Assert.False(edit.HasPass);
        Assert.False(edit.HasToken);
        Assert.Equal(problem, edit.Build().Problem);
        using var settings = new HiddenView(new SettingsWindow(restored, "Servers"), 940, 700);
        Assert.Empty(Find<PasswordBox>(settings.Content, field).Password);
        Click(settings.Content, "Save");
        Assert.Contains(problem, Words(settings.Content));
        Assert.Same(edit, restored.Edits.Servers[server.Id]);
        var stored = restored.Engine.Config.Server(server.Id)!.Auth;
        Assert.Equal(savedSecret, stored.Pass ?? stored.Token);
        Find<PasswordBox>(settings.Content, field).Password = "new-example-value";
        Click(settings.Content, "Save");
        stored = restored.Engine.Config.Server(server.Id)!.Auth;
        Assert.Equal("new-example-value", stored.Pass ?? stored.Token);
    });

    [Fact]
    public void UntouchedSignInUsesTheCurrentSavedSecret() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Servers[0].Auth = ServerAuth.WithToken("example-original"));
        Assert.True(app.Model.StartEngine());
        var server = Assert.Single(app.Config.Servers);
        app.Model.Edits.Servers[server.Id] = new(server) { Dirty = true, Url = AppFixture.Address + "/path" };
        app.Model.EndSession();
        var config = app.Store.LoadConfig()!;
        config.Servers[0].Auth.Token = "example-updated";
        app.Store.SaveConfig(config);

        using var restored = Start(app);
        var edit = restored.Edits.Servers[server.Id];
        Assert.True(edit.HasToken);
        Assert.Equal("example-updated", edit.Build().Server!.Auth.Token);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovedTopicEditIsDropped(bool removeAfterExit) => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        var removed = app.Config.Topics[1].Id;
        app.Model.Edits.Topics[removed] = new(app.Config.Topics[1].Copy()) { Dirty = true };
        app.Model.Edits.Topic = removed;
        app.Model.Edits.Plugins.NewMarketplace = "https://one.example\nhttps://two.example";
        if (!removeAfterExit) Assert.Equal("", app.Model.Update(c => c.Topics.RemoveAt(1)));
        app.Model.EndSession();
        if (removeAfterExit)
        {
            var config = app.Store.LoadConfig()!;
            config.Topics.RemoveAt(1);
            app.Store.SaveConfig(config);
        }
        else Assert.False(File.Exists(app.Store.DraftsPath));

        using var restored = Start(app);
        Assert.Empty(restored.Edits.Topics);
        Assert.Null(restored.Edits.Topic);
        Assert.Empty(restored.Edits.Plugins.NewMarketplace);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExitingWithoutAValidRestorePreservesDraftFile(bool invalidConfig) => Run(() =>
    {
        using var server = new HoldSecondFile();
        using var app = new AppFixture(handler: server);
        app.Store.SaveDrafts(new() { Publish = new("An unsent draft", [], "", "", 3, null) });
        var before = File.ReadAllBytes(app.Store.DraftsPath);
        if (invalidConfig)
        {
            app.Model.Dispose();
            File.WriteAllText(app.Store.ConfigPath, "{}");
            using var model = new AppModel(app.Store, NullLog.Instance, new FakePopups(), new MadeUpServer());
            Assert.False(model.StartEngine());
            model.EndSession();
        }
        else
        {
            var send = app.Model.PublishAsync(app.Config.Topics[0].Id, null, null,
                [app.FileToSend("first.txt"), app.FileToSend("second.txt")]);
            Until(() => server.WaitingForSecondFile, "a send to hold quit");
            app.Model.Quit();
            app.Model.EndSession();
            Until(() => send.IsCompleted, "the send to let go of its file");
        }
        Assert.Equal(before, File.ReadAllBytes(app.Store.DraftsPath));
    });

    [Fact]
    public void ReopeningPublishKeepsTheDraftAndRefreshesTopics() => Run(() =>
    {
        using var app = new AppFixture();
        app.Model.ShowPublish([]);
        var window = Visible<PublishWindow>();
        Select(window, "Topic", AppFixture.SecondLabel);
        Find<TextBox>(window, "Message").Text = "A hidden draft";
        window.Close();
        Assert.False(window.IsVisible);
        Assert.Null(app.Model.BusyWith);
        var file = app.FileToSend("added.txt");
        window.AddFiles([file]);
        var newTopic = new TopicConfig { ServerId = app.Config.Servers[0].Id, Topic = "example", Label = "Example" };
        Assert.Equal("", app.Model.Update(c =>
        {
            c.Topics[1].Enabled = false;
            c.Topics.Add(newTopic);
            c.Publish.LastTopicId = newTopic.Id;
        }));
        window.Bring();
        Assert.Same(window, Visible<PublishWindow>());
        Assert.Equal("A hidden draft", Find<TextBox>(window, "Message").Text);
        Assert.Contains("added.txt", Words(window));
        // Written for a topic that is off now: it waits for a choice and never moves to another one by itself.
        Assert.Equal(app.Config.Topics[1].Id, window.Draft!.TopicId);
        Assert.False(Find<Button>(window, "Send").IsEnabled);
        var picker = Find<ComboBox>(window, "Topic");
        Assert.Equal(["Choose a topic", AppFixture.FirstLabel, "Example"], picker.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content));
        Select(window, "Topic", "Example");
        Assert.Equal(newTopic.Id, window.Draft!.TopicId);
        Assert.True(Find<Button>(window, "Send").IsEnabled);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        app.Model.EndSession();
        Assert.True(closed);
    });

    [Fact]
    public void SessionEndingDuringSendKeepsOnlyUnconfirmedAndNewFiles() => Run(() =>
    {
        using var server = new HoldSecondFile();
        using var app = new AppFixture(handler: server);
        Assert.True(app.Model.StartEngine());
        var sent = app.FileToSend("sent.txt");
        var remaining = app.FileToSend("remaining.txt");
        var added = app.FileToSend("added.txt");
        app.Model.ShowPublish([sent, remaining]);
        var window = Visible<PublishWindow>();
        var message = Find<TextBox>(window, "Message");
        message.Text = "Send this once";
        Click(window, "Send");
        Until(() => server.WaitingForSecondFile, "second upload to start");
        Assert.True(message.IsReadOnly);
        Assert.Empty(message.Text);
        message.Text = "A new draft";
        window.Close();
        window.AddFiles([added]);
        Assert.Equal("a send is in progress", app.Model.BusyWith);
        app.Model.EndSession();

        using var restored = Start(app);
        restored.ShowPublish([]);
        var draft = Visible<PublishWindow>().Draft!;
        Assert.Equal("A new draft", draft.Message);
        Assert.Equal([remaining, added], draft.Files);
    });

    [Fact]
    public void ClosingPublishWhileTheAppQuitsKeepsWhatIsLeft() => Run(() =>
    {
        using var server = new HoldSecondFile();
        using var app = new AppFixture(handler: server);
        Assert.True(app.Model.StartEngine());
        var remaining = app.FileToSend("remaining.txt");
        var added = app.FileToSend("added.txt");
        app.Model.ShowPublish([app.FileToSend("sent.txt"), remaining]);
        var window = Visible<PublishWindow>();
        Click(window, "Send");
        Until(() => server.WaitingForSecondFile, "second upload to start");
        window.AddFiles([added]);
        app.Model.Quit();
        window.Close();
        Assert.False(window.IsVisible);
        app.Model.EndSession();
        Until(() => !window.IsSending, "the send to let go of its file");

        using var restored = Start(app);
        restored.ShowPublish([]);
        Assert.Equal([remaining, added], Visible<PublishWindow>().Draft!.Files);
    });

    [Fact]
    public void ACompletedMessageLeavesNothingForTheNextOne() => Run(() =>
    {
        using var app = new AppFixture();
        app.Model.ShowPublish([]);
        var window = Visible<PublishWindow>();
        Find<TextBox>(window, "Message").Text = "An urgent example";
        Find<TextBox>(window, "Tags").Text = "example";
        Select(window, "Priority", "5 · Urgent");
        Click(window, "Send");
        Until(() => !window.IsSending, "the send");
        Assert.False(window.HasDraft);
        window.Close();
        app.Model.ShowPublish([]);
        var next = Visible<PublishWindow>();
        Assert.NotSame(window, next);
        Assert.Empty(Find<TextBox>(next, "Tags").Text);
        Assert.Null(next.Draft);
    });

    [Fact]
    public void DraftsComeBackWhenTheSettingsFileIsRepairedWhileTheAppRuns() => Run(() =>
    {
        using var app = new AppFixture();
        app.Store.SaveDrafts(new() { Publish = new("An unsent draft", [], "", "", 3, null) });
        app.Model.Dispose();
        var good = File.ReadAllBytes(app.Store.ConfigPath);
        File.WriteAllText(app.Store.ConfigPath, "{}");
        using var model = new AppModel(app.Store, NullLog.Instance, new FakePopups(), new MadeUpServer());
        Assert.False(model.StartEngine());
        typeof(AppModel).GetField("_started", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(model, true);
        File.WriteAllBytes(app.Store.ConfigPath, good);
        Assert.True(model.Engine.ReloadFromDisk());
        model.ShowPublish([]);
        Assert.Equal("An unsent draft", Find<TextBox>(Visible<PublishWindow>(), "Message").Text);
    });

    [Fact]
    public void ARestoredServerEditFollowsASignInThatWasSavedMeanwhile() => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        var server = Assert.Single(app.Config.Servers);
        app.Model.Edits.Servers[server.Id] = new(server) { Dirty = true, Url = AppFixture.Address + "/path" };
        app.Model.EndSession();
        var config = app.Store.LoadConfig()!;
        config.Servers[0].Auth = ServerAuth.WithToken("example-later");
        app.Store.SaveConfig(config);

        using var restored = Start(app);
        var built = restored.Edits.Servers[server.Id].Build().Server!;
        Assert.Equal(AppFixture.Address + "/path", built.Url);
        Assert.Equal("example-later", built.Auth.Token);
    });

    [Fact]
    public void UpdatesWaitForVisibleDraftsAndForTypedSecretsEvenAfterClosingSettings() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Servers[0].Auth = ServerAuth.WithBasic("reader", "example-saved"));
        app.Model.ShowPublish([]);
        var publish = Visible<PublishWindow>();
        Find<TextBox>(publish, "Tags").Text = "example";
        Assert.Equal("Publish has a draft", app.Model.BusyWith);
        publish.Close();
        Assert.Null(app.Model.BusyWith);

        app.Model.ShowSettings("Topics");
        var settings = Visible<SettingsWindow>();
        Find<TextBox>(settings, "Label").Text = "An unsaved label";
        Assert.Equal("Settings has unsaved edits", app.Model.BusyWith);
        settings.Close();
        Assert.Null(app.Model.BusyWith);
        app.Model.ShowSettings("Servers");
        settings = Visible<SettingsWindow>();
        Find<PasswordBox>(settings, "Password").Password = "example-typed";
        settings.Close();
        Assert.Equal("Settings has unsaved edits", app.Model.BusyWith);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnsentReportComesBackWithItsChoiceAndWithoutOpeningItsWindow(bool includeDetails) => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        app.Model.Kit.Cards.Report.Draft = (PadinaKit.FeedbackKind.Feature, "An example idea", "Unsent details", includeDetails);
        app.Model.EndSession();

        using var restored = Start(app);
        Assert.Equal((PadinaKit.FeedbackKind.Feature, "An example idea", "Unsent details", includeDetails), restored.Kit.Cards.Report.Draft);
        Assert.Null(restored.BusyWith);
        Assert.Null(restored.Kit.Cards.Report.BusyWith);
    });

    [Theory]
    [InlineData("Topics")]
    [InlineData("Servers")]
    [InlineData("Rules")]
    public void AnEditThatCameBackCanBeDiscarded(string page) => Run(() =>
    {
        using var app = new AppFixture();
        Assert.True(app.Model.StartEngine());
        var rule = new Rule("Example rule");
        app.Model.Engine.UpdateRules(new RulesFile { Rules = [rule] });
        var topic = app.Config.Topics[0];
        var server = Assert.Single(app.Config.Servers);
        if (page == "Topics") app.Model.Edits.Topics[topic.Id] = new(topic.Copy()) { Dirty = true };
        else if (page == "Servers") app.Model.Edits.Servers[server.Id] = new(server) { Dirty = true, User = "someone", Type = AuthTypes.Basic, Pass = "typed-example" };
        else app.Model.Edits.Rules[rule.Id] = new(rule) { Dirty = true };
        app.Model.EndSession();

        using var restored = Start(app);
        Assert.True(restored.Edits.HasDraft);
        using var settings = new HiddenView(new SettingsWindow(restored, page), 940, 700);
        var save = Assert.Single(Parts<Button>(settings.Content), b => b.Content is "Save");
        var whole = new PDButton("Save", () => { }, "", PDButtonKind.Filled);
        whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(save.ActualWidth >= whole.DesiredSize.Width - 1, $"Save is cut: {save.ActualWidth} of {whole.DesiredSize.Width}");
        Click(settings.Content, "Discard Edit");
        Assert.False(restored.Edits.HasDraft);
        Assert.DoesNotContain(Parts<Button>(settings.Content), b => b.Content is "Discard Edit");
        restored.EndSession();
        Assert.False(File.Exists(app.Store.DraftsPath));
    });

    [Fact]
    public void AnUpdateWaitsForAPasswordTypedInWelcome() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Servers[0].Auth = ServerAuth.WithBasic("reader", "example-saved"));
        app.Model.ShowWelcome();
        Pump();
        var window = Assert.Single(Application.Current.Windows.OfType<Window>(), w => w.IsVisible);
        Assert.Null(app.Model.BusyWith);
        if (Parts<PasswordBox>(window).FirstOrDefault() is null) Click(window, "Add a Topic…");
        Assert.Single(Parts<PasswordBox>(window)).Password = "example-typed";
        Assert.Equal("Welcome has an unsaved sign-in", app.Model.BusyWith);
        window.Close();
        Assert.Null(app.Model.BusyWith);
    });

    private static T Visible<T>() where T : Window
    {
        Pump();
        return Assert.Single(Application.Current.Windows.OfType<T>(), w => w.IsVisible);
    }

    private static AppModel Start(AppFixture app)
    {
        var model = new AppModel(app.Store, NullLog.Instance, new FakePopups(), new MadeUpServer());
        Assert.True(model.StartEngine());
        return model;
    }

    private sealed class HoldSecondFile : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _server = new(new MadeUpServer());
        private int _uploads;
        public bool WaitingForSecondFile { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put && Interlocked.Increment(ref _uploads) == 2)
            {
                WaitingForSecondFile = true;
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await _server.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _server.Dispose();
            base.Dispose(disposing);
        }
    }
}
