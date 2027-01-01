using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class PopupStatusTests
{
    private static PopupContent Popup(NtfyAction[]? actions = null, string? click = null, int priority = 3, PopupSettings? settings = null,
        PopupButton[]? extras = null, NtfyAttachment? attachment = null, string[]? tags = null, bool markdown = false)
    {
        var (_, topic, _) = CoreCases.Setup();
        return PopupContent.ForMessage(new PopupRequest(CoreCases.Item(topic, title: "Title", body: "Body", priority: priority, actions: actions,
            click: click, tags: tags, attachment: attachment, contentType: markdown ? "text/markdown; charset=UTF-8" : null),
            "Builds", settings ?? new(), extras));
    }

    [Fact]
    public void SenderActionsAreSafeAndAreNeverTheProminentButton()
    {
        var view = new NtfyAction("view", "Docs", "https://example.com/d", null);
        var bad = new NtfyAction("view", "Unsafe", "file:///example.txt", null);
        var broadcast = new NtfyAction("broadcast", "Android only", null, null);
        var http = new NtfyAction("http", "Ack", "https://example.com/ack", null) { Clear = true };
        var c = Popup([view, bad, broadcast, http]);
        Assert.Equal(["ntfy-0", "copy", "copy-for-agent", "dismiss"], c.Buttons.Select(b => b.Id));
        c = Popup([view, http]);
        Assert.Equal(["ntfy-0", "ntfy-1", "copy", "copy-for-agent", "dismiss"], c.Buttons.Select(b => b.Id));
        Assert.Equal(new PopupAction.Http(http), c.Buttons[1].Action);
        Assert.True(c.Buttons[1].Clears);
        Assert.Equal("example.com", c.Buttons[1].SenderHost);
        Assert.Equal("dismiss", Assert.Single(c.Buttons, b => b.Style == PopupButtonStyle.Prominent).Id);
        c = Popup([view], click: "https://example.com");
        Assert.Equal("open", Assert.Single(c.Buttons, b => b.Style == PopupButtonStyle.Prominent).Id);
        Assert.DoesNotContain(Popup(click: "shortcuts://run-shortcut?name=x").Buttons, b => b.Id == "open");
        Assert.Equal("dismiss", Assert.Single(Popup(click: "https://example.com", settings: new() { ShowCopy = false, ShowOpen = false }).Buttons, b => b.Style == PopupButtonStyle.Prominent).Id);
        c = Popup(extras: [new("rule-button", "Dash", OpenUrl: "https://example.com/d"), new("bad", "Bad", OpenUrl: "javascript:alert(1)")]);
        Assert.Equal(["rule-button", "copy", "copy-for-agent", "dismiss"], c.Buttons.Select(b => b.Id));
        using var request = HttpAction.RequestFor(http with { Body = "made-up", Headers = new() { ["Content-Type"] = "text/plain" } });
        Assert.Equal(HttpMethod.Post, request!.Method);
        Assert.False(request.Headers.Contains("Authorization"));
    }

    [Fact]
    public void UrgencyTitleTagsAttachmentMarkdownAndFlood()
    {
        var settings = new PopupSettings { TimeoutSec = 15 };
        Assert.Equal(0, Popup(priority: 5, settings: settings).TimeoutSec);
        Assert.Equal(15, Popup(priority: 4, settings: settings).TimeoutSec);
        settings.StickyForUrgent = false;
        Assert.Equal(15, Popup(priority: 5, settings: settings).TimeoutSec);
        Assert.Equal(("Urgent", "exclamationmark.triangle.fill", PopupAccent.Critical), PopupContent.PriorityInfo(5));
        Assert.Equal("Min", PopupContent.PriorityInfo(1).Word);
        var c = Popup(tags: ["warning", "nas"], attachment: new("cam.jpg", "https://example.com/f.jpg", null, 33848, null), markdown: true);
        Assert.Equal("⚠️ Title", c.Title);
        Assert.Equal(["nas"], c.Tags);
        Assert.StartsWith("cam.jpg · ", c.Attachment!.Label);
        Assert.Equal("https://example.com/f.jpg", c.Attachment.Url!.AbsoluteUri);
        Assert.Equal(new PopupContent.TextBlock("Body", true), Assert.Single(c.Blocks));
        Assert.Equal("Builds", c.Header);
        Assert.Null(Popup(attachment: new("x", "file:///example.txt", null, null, null)).Attachment!.Url);
        foreach (var (priority, urgency) in new[] { (0, PopupUrgency.Low), (1, PopupUrgency.Low), (2, PopupUrgency.Low), (3, PopupUrgency.Normal),
            (4, PopupUrgency.High), (5, PopupUrgency.Urgent), (9, PopupUrgency.Urgent) })
            Assert.Equal(urgency, PopupUrgencies.Of(priority, PopupAccent.Critical));
        Assert.Equal(PopupUrgency.Normal, PopupUrgencies.Of(null, PopupAccent.Info));
        Assert.Equal(PopupUrgency.Normal, PopupUrgencies.Of(null, PopupAccent.Success));
        Assert.Equal(PopupUrgency.High, PopupUrgencies.Of(null, PopupAccent.Warning));
        Assert.Equal(PopupUrgency.Urgent, PopupUrgencies.Of(null, PopupAccent.Critical));
        var id = Guid.NewGuid();
        var flood = PopupContent.Flood(id, "Builds", 7, CoreCases.Now);
        Assert.Equal(($"flood-{id:D}", "7 more messages", 0, PopupUrgency.High), (flood.Key, flood.Title, flood.TimeoutSec, flood.Urgency));
        Assert.Equal<PopupAction>([new PopupAction.ShowHistory(), new PopupAction.Dismiss()], flood.Buttons.Select(b => b.Action));
    }

    [Fact]
    public void TagsAndTrailingLabelValueParagraphs()
    {
        var tags = new[] { "pump", "backup", "shed", "Backup", "night shift", "ready!", "missing" };
        Assert.Equal(["pump", "shed", "Backup", "night shift", "missing"], PopupContent.UnsaidTags(tags, ["(backup) ready!", "pump-watch@shed-pi\r\nnight shift"]));
        Assert.Empty(PopupContent.UnsaidTags(["pump", "backup"], ["pump", "backup,"]));
        foreach (var newline in new[] { "\n", "\r\n" })
        {
            var footer = $"Source host: example.com{newline}Count: 2";
            var text = $"Backup finished.{newline} \t{newline}{footer}{newline}{newline} ";
            Assert.Equal(text.IndexOf(footer, StringComparison.Ordinal), PopupContent.FooterStart(text));
        }
        foreach (var text in new[]
        {
            "Backup finished.\n\nThe backup is ready.\nCount: 2", "Backup finished.\n\nSource: example.com", "\n\nSource: example.com\nCount: 2",
            "Backup finished.\nSource: example.com\nCount: 2", "Backup finished.\n\nhttps://example.com\nCount: 2",
            "Backup finished.\n\n1 source: example.com\nCount: 2", "Backup finished.\n\nSource:   \nCount: 2",
            "Backup finished.\n\n" + new string('A', 25) + ": example.com\nCount: 2",
        })
            Assert.Null(PopupContent.FooterStart(text));
    }

    [Fact]
    public void StatusAndNotificationDisplayOnlyLabelsAndMessageContent()
    {
        var (config, topic, _) = CoreCases.Setup();
        var states = new Dictionary<Guid, StreamStatus> { [topic.ServerId] = new(StreamState.Connected) };
        var now = CoreCases.Now;
        Assert.Equal("No topics yet — add one in Settings", StatusSummary.Line(new(), states, now));
        Assert.Equal("Connected · 2 topics", StatusSummary.Line(config, states, now));
        var strings = new List<string>();
        foreach (var (state, text) in new (StreamState, string)[]
        {
            (StreamState.Connected, "Connected · 2 topics"), (StreamState.Connecting, "Connecting…"),
            (StreamState.Reconnecting, "Reconnecting…"), (StreamState.AuthFailed, "Sign-in failed — check Settings › Servers"),
            (StreamState.Redirected, "Server redirects — enter its final URL in Settings › Servers"), (StreamState.Stopped, "Connecting…"),
        })
        {
            states[topic.ServerId] = new(state);
            strings.Add(StatusSummary.Line(config, states, now));
            Assert.Equal(text, strings[^1]);
        }
        Assert.Null(StatusSummary.Paused(config, now));
        config.PausedUntil = MuteTime.Always;
        states[topic.ServerId] = new(StreamState.Connected);
        Assert.Equal("Paused until resumed · Connected · 2 topics", StatusSummary.Line(config, states, now));
        config.PausedUntil = now.AddSeconds(60);
        Assert.StartsWith("Paused until ", StatusSummary.Paused(config, now));
        Assert.Null(StatusSummary.Paused(config, now.AddSeconds(61)));
        var notification = NotificationText.Message(CoreCases.Item(topic, title: "Deploy done", body: "All green", tags: ["warning", "skull", "backup"]), "Builds");
        Assert.Equal(new NotificationText("⚠️💀 Deploy done", "All green", "Builds"), notification);
        foreach (var n in new[] { notification, NotificationText.Message(CoreCases.Item(topic, body: "No title here"), "Builds"),
            NotificationText.CatchUp("Builds", 3), NotificationText.Flood("Builds") })
            strings.AddRange([n.Title, n.Subtitle, n.Body]);
        foreach (var text in strings)
        {
            Assert.DoesNotContain(topic.Topic, text);
            Assert.DoesNotContain("ntfy.example", text);
        }
    }
}
