using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NtfyBar.Core;
using Pictures;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>The welcome flow from the first form through the ready page.</summary>
public class WelcomeTests
{
    private const string Topic = "shared-notes", Ready = "The bell is by the clock";
    private const string PollPath = "/" + Topic + "/json";

    /// <summary>Bad input never reaches the server or creates a config file.</summary>
    [Theory]
    [InlineData("not an address", Topic, "That is not a server address. Example: https://ntfy.example")]
    [InlineData(AppFixture.Address, "bad/topic", "Letters, digits, - and _ only, up to 64.")]
    public void InvalidAddressOrTopicDoesNotConnect(string address, string topic, string words) => Run(() =>
    {
        using var app = new AppFixture(topics: null);
        using var view = Setup(app);
        Find<TextBox>(view.Content, "Address").Text = address;
        Find<TextBox>(view.Content, "Topic name").Text = topic;
        Click(view.Content, "Connect");
        Assert.Contains(words, Words(view.Content));
        Assert.Equal(Visibility.Collapsed, Find<ButtonBase>(view.Content, "Save Anyway").Visibility);
        Assert.Empty(app.Server.Requests);
        Assert.Empty(app.Config.Topics);
        Assert.False(File.Exists(app.Store.ConfigPath));
    });

    /// <summary>A refused password leaves the setup unsaved and offers Save Anyway.</summary>
    [Fact]
    public void WrongPasswordOffersSaveAnywayWithoutSaving() => Run(() =>
    {
        using var app = new AppFixture(topics: null, server: new MadeUpServer(path => path == PollPath ? HttpStatusCode.Unauthorized : null));
        using var view = Setup(app);
        var root = view.Content;
        var original = Assert.Single(app.Config.Servers);
        Fill(root);
        Select(root, "Sign-in", "Username and password");
        Find<TextBox>(root, "Username").Text = "demo-user";
        Find<PasswordBox>(root, "Password").Password = "wrong-password";
        Click(root, "Connect");
        const string refused = "The server refused the sign-in. Check the username and password, or the token.";
        Until(() => Words(root).Contains(refused), refused);
        Assert.Equal(Visibility.Visible, Find<ButtonBase>(root, "Save Anyway").Visibility);
        Assert.DoesNotContain(Ready, Words(root));
        Assert.Empty(app.Config.Topics);
        Assert.Same(original, Assert.Single(app.Config.Servers));
        Assert.Equal(AuthTypes.None, original.Auth.Type);
        Assert.False(File.Exists(app.Store.ConfigPath));
        var request = Assert.Single(app.Server.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(PollPath, request.Uri.AbsolutePath);
        Assert.StartsWith("?poll=1&since=", request.Uri.Query);
        Assert.Equal(ServerAuth.WithBasic("demo-user", "wrong-password").HeaderValue, request.Headers["Authorization"]);
    });

    /// <summary>Connect saves the server and topic, honoring the share switch, and shows the ready page.</summary>
    [Theory]
    [InlineData(true, "Clipboard")]
    [InlineData(false, "Messages")]
    public void SuccessfulSetupSavesClipboardChoices(bool shared, string label) => Run(() =>
    {
        using var app = new AppFixture(topics: null);
        using var view = Setup(app);
        Assert.Contains("Welcome to NtfyBar", Words(view.Content));
        Assert.Equal(Visibility.Collapsed, Find<ButtonBase>(view.Content, "Save Anyway").Visibility);
        Fill(view.Content);
        var share = Find<CheckBox>(view.Content, "Share the clipboard");
        Assert.True(share.IsChecked);
        share.IsChecked = shared;
        Connect(view.Content);
        Find<ButtonBase>(view.Content, "Done");
        var config = app.Store.LoadConfig()!;
        var server = Assert.Single(config.Servers);
        var topic = Assert.Single(config.Topics);
        Assert.Equal(AppFixture.Address, server.Url);
        Assert.Equal(server.Id, topic.ServerId);
        Assert.Equal(Topic, topic.Topic);
        Assert.Equal(label, topic.Label);
        Assert.Equal(shared, topic.CopyToClipboard);
        Assert.Equal(shared, topic.DownloadAttachments);
        Assert.Equal(shared, topic.CopyAttachment);
        Assert.Equal(topic.Id, config.Publish.LastTopicId);
    });

    /// <summary>Running setup again for the same topic reuses both records.</summary>
    [Fact]
    public void ReopeningSetupDoesNotDuplicateTheServerOrTopic() => Run(() =>
    {
        using var app = new AppFixture(topics: null);
        using (var first = Setup(app))
        {
            Fill(first.Content);
            Connect(first.Content);
        }
        var serverId = Assert.Single(app.Config.Servers).Id;
        var topicId = Assert.Single(app.Config.Topics).Id;
        using var second = Setup(app);
        Assert.Contains(Ready, Words(second.Content));
        Click(second.Content, "Add a Topic…");
        Assert.Equal(AppFixture.Address, Find<TextBox>(second.Content, "Address").Text);
        Find<TextBox>(second.Content, "Topic name").Text = Topic;
        Connect(second.Content);
        var saved = app.Store.LoadConfig()!;
        Assert.Equal(serverId, Assert.Single(saved.Servers).Id);
        Assert.Equal(topicId, Assert.Single(saved.Topics).Id);
        Assert.Equal(2, app.Server.Requests.Count(r => r.Uri.AbsolutePath == PollPath && r.Uri.Query.StartsWith("?poll=1&since=", StringComparison.Ordinal)));
    });

    [Fact]
    public void ExistingTopicsOpenTheReadyPageAndCanAddAnother() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Setup(app);
        Assert.Contains(Ready, Words(view.Content));
        Assert.DoesNotContain(app.Server.Requests, r => r.Uri.Query.Contains("poll="));
        Click(view.Content, "Add a Topic…");
        Assert.Contains("Welcome to NtfyBar", Words(view.Content));
        Fill(view.Content);
        Connect(view.Content);
        Assert.Equal(3, app.Config.Topics.Count);
        Assert.Contains(app.Config.Topics, t => t.Topic == Topic);
    });

    private static HiddenView Setup(AppFixture app) => new(Welcome.Window(app.Model), Welcome.Width, 720);

    private static void Fill(DependencyObject root)
    {
        Find<TextBox>(root, "Address").Text = AppFixture.Address;
        Find<TextBox>(root, "Topic name").Text = Topic;
    }

    private static void Connect(DependencyObject root)
    {
        Click(root, "Connect");
        Until(() => Words(root).Contains(Ready), Ready);
    }
}
