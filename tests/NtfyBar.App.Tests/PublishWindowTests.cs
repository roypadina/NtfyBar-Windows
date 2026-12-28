using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Pictures;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>Composing and sending messages through Publish.</summary>
public class PublishWindowTests
{
    /// <summary>Send requires text or a file, and removing the last file disables it again.</summary>
    [Fact]
    public void SendRequiresTextOrAFile() => Run(() =>
    {
        using var app = new AppFixture();
        var window = new PublishWindow(app.Model);
        using var view = new HiddenView(window, 520, 690);
        var root = view.Content;
        var send = Find<ButtonBase>(root, "Send");
        var message = Find<TextBox>(root, "Message");
        Assert.False(send.IsEnabled);
        message.Text = "  ";
        Assert.False(send.IsEnabled);
        message.Text = "Something to send";
        Assert.True(send.IsEnabled);
        message.Clear();
        Assert.False(send.IsEnabled);
        var path = Path.Combine(app.Store.Directory, "notes.txt");
        File.WriteAllText(path, "A file to send");
        window.AddFiles([path]);
        Pump();
        Assert.True(send.IsEnabled);
        Assert.Contains("notes.txt", Words(root));
        Click(root, "Remove notes.txt");
        Assert.False(send.IsEnabled);
        Assert.DoesNotContain(app.Server.Requests, r => r.Method == HttpMethod.Post || r.Method == HttpMethod.Put);
    });

    /// <summary>Tags entered with commas are sent as individual trimmed tags.</summary>
    [Fact]
    public void PublishSplitsTags() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Publish(app);
        var root = view.Content;
        Select(root, "Topic", AppFixture.SecondLabel);
        var message = Find<TextBox>(root, "Message");
        message.Text = "Water the seedlings.";
        Find<TextBox>(root, "Tags").Text = " plants, , rain ,";
        Click(root, "Send");
        Until(() => Words(root).Contains("Sent to “Garden”"), "the send confirmation");
        var request = Assert.Single(app.Server.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/", request.Uri.AbsolutePath);
        using var json = JsonDocument.Parse(request.Body!);
        Assert.Equal(AppFixture.SecondName, json.RootElement.GetProperty("topic").GetString());
        Assert.Equal("Water the seedlings.", json.RootElement.GetProperty("message").GetString());
        Assert.Equal([app.Config.Publish.DeviceTag, "plants", "rain"], json.RootElement.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Empty(message.Text);
    });

    /// <summary>A refused send leaves the message available for a retry.</summary>
    [Fact]
    public void FailedSendKeepsTheDraft() => Run(() =>
    {
        using var app = new AppFixture(server: new MadeUpServer(path => path == "/" ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        using var view = Publish(app);
        var root = view.Content;
        var message = Find<TextBox>(root, "Message");
        message.Text = "Keep this draft.";
        Click(root, "Send");
        Until(() => Words(root).Contains("Couldn't send: not allowed on this topic"), "the refused send");
        Assert.Equal("Keep this draft.", message.Text);
        Assert.True(Find<ButtonBase>(root, "Send").IsEnabled);
        Assert.Single(app.Server.Requests, r => r.Method == HttpMethod.Post);
    });

    [Fact]
    public void PartialSendRetriesOnlyTheFilesThatDidNotGoOut() => Run(() =>
    {
        var reject = true;
        var server = new MadeUpServer(path => path == "/workshop" && reject ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        using var app = new AppFixture(server: server);
        var window = new PublishWindow(app.Model);
        using var view = new HiddenView(window, 520, 690);
        var root = view.Content;
        var message = Find<TextBox>(root, "Message");
        message.Text = "Send this once.";
        var path = Path.Combine(app.Store.Directory, "notes.txt");
        File.WriteAllText(path, "A made-up attachment");
        window.AddFiles([path]);

        Click(root, "Send");
        Until(() => Words(root).Any(w => w.Contains("Only what didn't go out is left to send.", StringComparison.Ordinal)), "partial failure");
        Assert.Empty(message.Text);
        Assert.Contains("notes.txt", Words(root));

        reject = false;
        Click(root, "Send");
        Until(() => Words(root).Contains("Sent to “Workshop” · 1 file"), "retry succeeds");
        Assert.Single(server.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(2, server.Requests.Count(r => r.Method == HttpMethod.Put));
        Assert.DoesNotContain("notes.txt", Words(root));
    });

    private static HiddenView Publish(AppFixture app) => new(new PublishWindow(app.Model), 520, 690);
}
