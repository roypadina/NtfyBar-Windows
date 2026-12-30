using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

public class KitLogicTests
{
    [Theory]
    [InlineData("", StartAction.Open, false)]
    [InlineData("--background", StartAction.Background, true)]
    [InlineData("--quit", StartAction.Quit, true)]
    [InlineData("--cleanup", StartAction.Cleanup, true)]
    [InlineData("--install-update", StartAction.InstallUpdate, true)]
    [InlineData("-ToastActivated -Embedding", StartAction.Toast, true)]
    [InlineData("--updated-from 1.15.0", StartAction.Open, false)]
    [InlineData("--updated-from 1.15.0 --background", StartAction.Background, true)]
    [InlineData("--update-failed 1.16.0", StartAction.Open, false)]
    public void ReadsTheStartMode(string words, StartAction action, bool quiet)
    {
        var options = StartOptions.Read(words.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(action, options.Action);
        Assert.Equal(quiet, options.Quiet);
        Assert.Empty(options.Files);
        Assert.Equal(words.Contains("--updated-from") ? "1.15.0" : null, options.UpdatedFrom);
        Assert.Equal(words.Contains("--update-failed") ? "1.16.0" : null, options.UpdateFailed);
    }

    [Fact]
    public void SendToSurvivesForwardingWithSpacesAndUnicode()
    {
        var options = StartOptions.Read(["--send", "meeting notes.txt", "צילומים.png"]);
        Assert.Equal(StartAction.Send, options.Action);
        Assert.True(options.Quiet);
        var wire = JsonSerializer.Serialize(options);
        Assert.Equal(new[] { Path.GetFullPath("meeting notes.txt"), Path.GetFullPath("צילומים.png") },
            JsonSerializer.Deserialize<StartOptions>(wire)!.Files);
    }

    [Fact]
    public void ANamedTopicComesBeforeTheFiles()
    {
        var options = StartOptions.Read(["--topic", " Notes ", "--send", "a.txt", "--topic"]);
        Assert.Equal((StartAction.Send, "Notes"), (options.Action, options.Topic));
        Assert.Equal([Path.GetFullPath("a.txt"), Path.GetFullPath("--topic")], options.Files);
        Assert.Equal("Notes", JsonSerializer.Deserialize<StartOptions>(JsonSerializer.Serialize(options))!.Topic);
        Assert.Null(StartOptions.Read(["--send", "a.txt"]).Topic);
        Assert.Equal([Path.GetFullPath("a.txt")], StartOptions.Read(["--topic", "--send", "--send", "a.txt"]).Files);
    }

    [Fact]
    public void ATopicIsFoundByItsLabelOrNameWhileItIsOn()
    {
        var config = new AppConfig
        {
            Topics = [new() { Topic = "notes-1", Label = "Notes" }, new() { Topic = "builds", Label = "CI" }, new() { Topic = "old", Label = "Old", Enabled = false }, new() { Topic = "two", Label = "ci" }],
        };
        Assert.Equal("notes-1", Assert.Single(config.TopicsCalled("notes")).Topic);
        Assert.Equal("builds", Assert.Single(config.TopicsCalled("builds")).Topic);
        Assert.Empty(config.TopicsCalled("Builds"));
        Assert.Empty(config.TopicsCalled("Old"));
        Assert.Equal(2, config.TopicsCalled("CI").Count);
    }

    [Theory]
    [InlineData("--topic")]
    [InlineData("--topic Notes")]
    [InlineData("--topic Notes --quit")]
    [InlineData("--updated-from")]
    [InlineData("--update-failed nonsense")]
    [InlineData("--quit --cleanup")]
    [InlineData("--uninstall")]
    public void RefusesConflictingOrIncompleteOptions(string words) =>
        Assert.Throws<ArgumentException>(() => StartOptions.Read(words.Split(' ')));

    [Theory]
    [InlineData(0, 0, false, null)]
    [InlineData(1, 0, false, "a send is in progress")]
    [InlineData(0, 2, false, "a download is in progress")]
    [InlineData(0, 0, true, "Publish has a draft")]
    [InlineData(1, 2, true, "a send is in progress, a download is in progress, Publish has a draft")]
    public void NamesWhatWouldBeInterrupted(int sends, int downloads, bool draft, string? expected) =>
        Assert.Equal(expected, UpdateActivity.BusyWith(sends, downloads, draft));

    [Theory]
    [InlineData(0, "0")]
    [InlineData(2, "1-2")]
    [InlineData(3, "3-5")]
    [InlineData(10, "6-10")]
    [InlineData(11, "11+")]
    public void UsageUsesMacBuckets(int count, string bucket)
    {
        var config = new AppConfig { Topics = [.. Enumerable.Range(0, count).Select(_ => new TopicConfig())] };
        Assert.Equal(bucket, UsageFacts.Settings(config, true, null, DateTimeOffset.UnixEpoch)["topics"]);
    }

    [Fact]
    public void UsageAndDiagnosticsOnlyContainAllowedFacts()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(10);
        var config = new AppConfig
        {
            Servers = [new() { Url = "https://relay.example", Auth = ServerAuth.WithToken("sample-value") }],
            Topics = [new() { Topic = "made-up-topic", Label = "Example Label", CopyToClipboard = true, CopyAttachment = true,
                DownloadAttachments = true, Notify = false, MutedUntil = now.AddHours(1), ProcessMissed = true, SendClipboardHotkey = "Ctrl+Alt+K" }],
            DownloadDir = "example path",
            PausedUntil = now.AddMinutes(10),
            Publish = new() { Title = "Made-up PC" },
        };
        var topic = config.Topics[0];
        topic.ServerId = config.Servers[0].Id;
        topic.CommandsReadFor = config.CommandIdentity(topic);
        config.Commands.AllowProtected = true;
        var facts = UsageFacts.Settings(config, false, true, now);
        var expected = new Dictionary<string, string>
        {
            ["commandsProtected"] = "yes", ["commandsRead"] = "yes", ["commandsSend"] = "no",
            ["topics"] = "1-2", ["topicsOn"] = "1-2", ["servers"] = "1-2", ["selfHosted"] = "true",
            ["serverAuth"] = "true", ["hotkeys"] = "1-2", ["hotkeySend"] = "true", ["clipboardCopy"] = "true",
            ["attachments"] = "true", ["catchUp"] = "true", ["paused"] = "true", ["topicsMuted"] = "true",
            ["topicsSilent"] = "true", ["launchAtLogin"] = "false", ["copyAttachment"] = "true",
            ["publishCustom"] = "true", ["notifications"] = "true", ["topicCommands"] = "false",
            ["hotkeyCopy"] = "false", ["hotkeyRun"] = "false", ["latestCommand"] = "false",
            ["rules"] = "0", ["rulesOn"] = "0", ["quietHours"] = "true", ["quietMax"] = "4",
            ["quietHoursTimes"] = "default", ["bellOpens"] = "panel", ["panelTopicsHidden"] = "false",
            ["groupAlwaysExpanded"] = "false", ["plansCustom"] = "false", ["plansImportant"] = "false",
            ["popups"] = "false", ["sounds"] = "false", ["stickyPopups"] = "false", ["popupOverFull"] = "false",
            ["popupTopRight"] = "false", ["popupButtonsOff"] = "false", ["pluginCard"] = "false", ["pluginFolders"] = "0", ["pluginMarkets"] = "false", ["plugins"] = "0", ["pluginsOff"] = "0",
            ["cmdFailAlertOff"] = "false", ["cmdTimeout"] = "default", ["retentionCustom"] = "false",
            ["styleLow"] = "thread", ["styleDefault"] = "thread", ["styleHigh"] = "hairline", ["styleUrgent"] = "hairline",
        };
        Assert.Equal(expected.OrderBy(pair => pair.Key), facts.OrderBy(pair => pair.Key));
        Assert.False(UsageFacts.Settings(config, false, null, now).ContainsKey("notifications"));
        Assert.Equal(["Windows notifications: allowed", "Topics: 1 (1 on)", "Paused: yes"], UsageFacts.Diagnostics(config, true, now));
    }
}
