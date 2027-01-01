using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using Pictures;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>Validation, drafts and saves in the Settings editors.</summary>
public class SettingsWindowTests
{
    private const string User = "demo-user", Password = "sample-secret";

    [Fact]
    public void GeneralShowsTheUpdateNoticeChoices() => Run(() =>
    {
        using var app = new AppFixture(topics: 0);
        using var view = Settings(app, "General");
        var choice = Assert.Single(Parts<PDPicker<UpdatePopUp>>(view.Content));
        Assert.Contains("Pop-up about a new version", Words(choice));
        Assert.Equal(["When it is out", "Once a week", "Never"],
            choice.Box.Items.OfType<ComboBoxItem>().Select(item => item.Content as string));
        Assert.Contains("Check for new versions every day", Words(view.Content));
        Find<Button>(view.Content, "All Versions…");
    });

    /// <summary>A bad topic name and an existing name on the same server are both rejected.</summary>
    [Fact]
    public void InvalidAndDuplicateTopicNamesAreRejected() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        using var view = Settings(app, "Topics");
        var root = view.Content;
        Click(root, "Add a topic");
        Find<TextBox>(root, "Topic").Text = "bad/topic";
        Click(root, "Save");
        Assert.Contains("Topic: 1–64 letters, digits, - or _.", Words(root));
        Find<TextBox>(root, "Topic").Text = AppFixture.FirstName;
        Find<TextBox>(root, "Label").Text = "Another workshop";
        Click(root, "Save");
        Assert.Contains("You already subscribe to this topic on this server.", Words(root));
        Assert.Equal(AppFixture.FirstName, Assert.Single(app.Store.LoadConfig()!.Topics).Topic);
        Assert.Contains("Another workshop", Words(root));
    });

    [Fact]
    public void SaveNewTopicRequiresALabel() => Run(() =>
    {
        using var app = new AppFixture(topics: 0);
        using var view = Settings(app, "Topics");
        var root = view.Content;
        Click(root, "Add a Topic");
        Find<TextBox>(root, "Topic").Text = "evening";
        Click(root, "Save");
        Assert.Contains("Give the topic a label.", Words(root));
        Assert.Empty(app.Store.LoadConfig()!.Topics);
        Find<TextBox>(root, "Label").Text = "Evening report";
        Click(root, "Save");
        Assert.Contains("Saved", Words(root));
        var topic = Assert.Single(app.Store.LoadConfig()!.Topics);
        Assert.Equal("evening", topic.Topic);
        Assert.Equal("Evening report", topic.Label);
        Find<ListBoxItem>(Find<ListBox>(root, "Topics"), "Evening report");
    });

    /// <summary>Changing pages keeps a draft, and saving it preserves a mute applied meanwhile.</summary>
    [Fact]
    public void DraftSurvivesPageChangesAndKeepsAConcurrentMute() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        using var view = Settings(app, "Topics");
        var root = view.Content;
        var id = Assert.Single(app.Config.Topics).Id;
        Find<TextBox>(root, "Label").Text = "Revised workshop";
        Find<TextBox>(root, "Topic").Text = "workshop-v2";
        Select(root, "Pages", "Servers");
        Find<TextBox>(root, "Address");
        Assert.Equal(AppFixture.FirstName, app.Store.LoadConfig()!.Topic(id)!.Topic);
        Assert.Equal("", app.Model.Update(c => (c.Topic(id)!.MutedUntil, c.Topic(id)!.InPanel) = (MuteTime.Always, false)));
        Select(root, "Pages", "Topics");
        Assert.Equal("Revised workshop", Find<TextBox>(root, "Label").Text);
        Assert.Equal("workshop-v2", Find<TextBox>(root, "Topic").Text);
        Assert.Contains("Not saved yet", Words(root));
        Click(root, "Save");
        var saved = app.Store.LoadConfig()!.Topic(id)!;
        Assert.Equal("Revised workshop", saved.Label);
        Assert.Equal("workshop-v2", saved.Topic);
        Assert.Equal(MuteTime.Always, saved.MutedUntil);
        Assert.False(saved.InPanel);
        Assert.Contains("Muted until you turn it back on.", Words(root));
    });

    /// <summary>Cancel drops a new draft and the next draft starts empty.</summary>
    [Fact]
    public void CancelDropsNewTopic() => Run(() =>
    {
        using var app = new AppFixture(topics: 1);
        using var view = Settings(app, "Topics");
        var root = view.Content;
        Click(root, "Add a topic");
        Find<TextBox>(root, "Label").Text = "Discard this";
        Find<TextBox>(root, "Topic").Text = "discard";
        Click(root, "Cancel");
        Assert.DoesNotContain("New topic", Words(root));
        Assert.Equal(AppFixture.FirstName, Assert.Single(app.Store.LoadConfig()!.Topics).Topic);
        Click(root, "Add a topic");
        Assert.Empty(Find<TextBox>(root, "Topic").Text);
        Assert.Empty(Find<TextBox>(root, "Label").Text);
    });

    /// <summary>A new username and password sign-in requires a password before test or save.</summary>
    [Fact]
    public void NewServerRequiresAPassword() => Run(() =>
    {
        using var app = new AppFixture(topics: 0);
        using var view = Settings(app, "Servers");
        var root = view.Content;
        Click(root, "Add a server");
        Find<TextBox>(root, "Address").Text = "https://second.example";
        Select(root, "Sign-in", "Username and password");
        Find<TextBox>(root, "Username").Text = User;
        Click(root, "Save");
        Assert.Contains("Enter the username and the password.", Words(root));
        Click(root, "Test Connection");
        Assert.Contains("Enter the username and the password.", Words(root));
        Assert.Equal(AppFixture.Address, Assert.Single(app.Store.LoadConfig()!.Servers).Url);
        Assert.Empty(app.Server.Requests);
    });

    /// <summary>The password box stays blank until typed into, and saving a blank box keeps the secret.</summary>
    [Fact]
    public void SavedPasswordIsHiddenAndKeptWhenBlank() => Run(() =>
    {
        using var app = SignedIn();
        using var view = Settings(app, "Servers");
        var root = view.Content;
        var box = Find<PasswordBox>(root, "Password");
        Assert.Empty(box.Password);
        Assert.Equal("Saved. Type to replace it", AutomationProperties.GetHelpText(box));
        Assert.DoesNotContain(Words(root), s => s.Contains(Password, StringComparison.Ordinal));
        Find<TextBox>(root, "Username").Text = "updated-user";
        Click(root, "Save");
        Assert.Contains("Saved", Words(root));
        var saved = Assert.Single(app.Store.LoadConfig()!.Servers).Auth;
        Assert.Equal("updated-user", saved.User);
        Assert.Equal(Password, saved.Pass);
        Assert.Empty(Find<PasswordBox>(root, "Password").Password);
    });

    /// <summary>Changing the address to plain HTTP warns when credentials are set.</summary>
    [Fact]
    public void PlainHttpWarnsAboutThePassword() => Run(() =>
    {
        using var app = SignedIn();
        using var view = Settings(app, "Servers");
        var box = Find<TextBox>(view.Content, "Address");
        box.Text = "http://relay.example";
        Assert.Contains("Plain http sends your password unencrypted.", Words(view.Content));
        box.Text = AppFixture.Address;
        Assert.DoesNotContain("Plain http sends your password unencrypted.", Words(view.Content));
    });

    /// <summary>The same warning should appear when a stored HTTP address is loaded.</summary>
    [Fact]
    public void SavedPlainHttpAddressShowsTheWarningOnOpen() => Run(() =>
    {
        using var app = SignedIn("http://relay.example");
        using var view = Settings(app, "Servers");
        Assert.Contains("Plain http sends your password unencrypted.", Words(view.Content));
    });

    /// <summary>Test Connection reports the server's reply and leaves the draft unsaved.</summary>
    [Theory]
    [InlineData(200, "The server answered and accepted the sign-in.")]
    [InlineData(401, "The server refused the sign-in. Check the username and password, or the token.")]
    [InlineData(403, "This sign-in may not read the topic. Check the topic name, or ask whoever runs the server.")]
    [InlineData(302, "The server sends us to another address. Enter that one, for example https instead of http.")]
    [InlineData(null, "No answer from the server. Check the address and your connection.")]
    public void TestConnectionReportsTheResult(int? status, string words) => Run(() =>
    {
        using var app = new AppFixture(topics: 0, server: new MadeUpServer(path => path == "/v1/account" ? (HttpStatusCode?)status : null));
        using var view = Settings(app, "Servers");
        var root = view.Content;
        Find<TextBox>(root, "Address").Text = "https://changed.example";
        var before = File.ReadAllText(app.Store.ConfigPath);
        Click(root, "Test Connection");
        Until(() => Words(root).Contains(words), words);
        Assert.True(Find<ButtonBase>(root, "Test Connection").IsEnabled);
        var request = Assert.Single(app.Server.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://changed.example/v1/account", request.Uri.AbsoluteUri);
        Assert.Equal(before, File.ReadAllText(app.Store.ConfigPath));
    });

    /// <summary>Device tags accept one word and keep the saved value on invalid edits.</summary>
    [Fact]
    public void DeviceTagRefusesCommasAndSpaces() => Run(() =>
    {
        using var app = new AppFixture(topics: 0);
        using var view = Settings(app, "General");
        var tag = Find<TextBox>(view.Content, "Device tag");
        var saved = app.Config.Publish.DeviceTag;
        foreach (var invalid in new[] { "two,tags", "two tags" })
        {
            tag.Text = invalid;
            Assert.Contains("One word, no commas. Not saved yet.", Words(view.Content));
            Assert.Equal(saved, app.Store.LoadConfig()!.Publish.DeviceTag);
        }
        tag.Text = "one-tag";
        Assert.DoesNotContain("One word, no commas. Not saved yet.", Words(view.Content));
        Assert.Equal("one-tag", app.Store.LoadConfig()!.Publish.DeviceTag);
    });

    private static AppFixture SignedIn(string address = AppFixture.Address) => new(topics: 0, configure: c =>
    {
        c.Servers[0].Url = address;
        c.Servers[0].Auth = ServerAuth.WithBasic(User, Password);
    });

    private static HiddenView Settings(AppFixture app, string page) => new(new SettingsWindow(app.Model, page), 940, 700);
}
