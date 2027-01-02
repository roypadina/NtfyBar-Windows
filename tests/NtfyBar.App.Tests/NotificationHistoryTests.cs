using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Toolkit.Uwp.Notifications;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using Pictures;
using static NtfyBar.App.Tests.Ui;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.App.Tests;

public sealed class NotificationHistoryTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void AutomaticEffectsAndToastsRecordOnlyWindowsSuccess(bool clipboard, bool browser, bool toast) => Run(() =>
    {
        using var rig = new HistoryRig(clipboard, browser, toast);
        var item = rig.Add();
        rig.Performer.Perform(
        [
            new Effect.Copy(item.Body) { Source = item },
            new Effect.Copy(item.Body) { Source = item },
            new Effect.OpenUrl(new("https://example.test/page")) { Source = item },
            new Effect.Notify(item, "Workshop"),
        ]);
        var expected = new List<string?>();
        if (clipboard) expected.AddRange(["copied", "copied"]);
        if (browser) expected.Add("opened");
        if (toast) expected.Add("banner");
        Assert.Equal(expected, item.Steps.Select(step => step.Code));
    });

    [Theory]
    [InlineData("copy", "copied")]
    [InlineData("open", "opened")]
    [InlineData("link", "link")]
    [InlineData("file", "file")]
    [InlineData("file-copy", "fileCopied")]
    [InlineData("folder", "folder")]
    [InlineData("http", "button")]
    [InlineData("bad-plugin", "buttonFailed")]
    public void PopupButtonRecordsTheActionThatCompleted(string kind, string? code) => Run(() =>
    {
        using var rig = new HistoryRig();
        var file = kind is "file" or "file-copy" or "folder";
        var item = rig.Add(file: file);
        var content = rig.Model.MessagePopup(item);
        var open = new Core.PopupAction.Open(new("https://example.test/page"));
        var action = kind switch
        {
            "copy" => (Core.PopupAction)new Core.PopupAction.Copy(item.Body),
            "open" or "link" => open,
            "file" => new Core.PopupAction.Attachment(false),
            "file-copy" => new Core.PopupAction.Attachment(true),
            "folder" => new Core.PopupAction.AttachmentFolder(),
            "http" => new Core.PopupAction.Http(new("http", "Example request", "https://example.test/request", null) { Method = "POST" }),
            _ => new Core.PopupAction.Plugin("example"),
        };
        var button = new PopupContent.Button(kind, "Example action", action);
        if (kind == "bad-plugin") content = content with
        {
            Plugin = new("example.missing-plugin", JsonSerializer.SerializeToElement(new { }), 1),
            Buttons = [button],
        };
        else if (kind != "link") content = content with { Buttons = [button] };
        var result = rig.Model.PerformPopup(content, button);
        Until(() => result.IsCompleted, "the button result");
        if (kind == "bad-plugin")
        {
            Assert.NotNull(result.GetAwaiter().GetResult());
            Assert.Equal((Joined, NoticeWho.App, code), (Assert.Single(item.Steps).What, item.Steps[0].Who, item.Steps[0].Code));
        }
        else
        {
            Assert.Null(result.GetAwaiter().GetResult());
            var step = Assert.Single(item.Steps);
            Assert.Equal((Acted, NoticeWho.You, code), (step.What, step.Who, step.Code));
        }
    });

    [Fact]
    public void BrowserAndClipboardFailuresAreButtonFailures() => Run(() =>
    {
        using var rig = new HistoryRig(clipboard: false, browser: false);
        var item = rig.Add();
        var content = rig.Model.MessagePopup(item);
        foreach (var action in new Core.PopupAction[]
        {
            new Core.PopupAction.Copy("example"), new Core.PopupAction.Open(new("https://example.test/page")),
        })
            Assert.NotNull(rig.Model.PerformPopup(content, new("example", "Example", action)).GetAwaiter().GetResult());
        Assert.Equal(2, item.Steps.Count);
        Assert.All(item.Steps, step => Assert.Equal((Joined, NoticeWho.App, "buttonFailed"), (step.What, step.Who, step.Code)));
    });

    [Fact]
    public void ListRendersOneReopenButtonAndCannotSendEvenWithTheOriginalAction() => Run(() =>
    {
        using var rig = new HistoryRig();
        var item = rig.Add(actions:
        [
            new("view", "Example link", "https://example.test/view", null),
            new("http", "Example request", "https://example.test/request", null) { Method = "POST" },
            new("http", "Another request", "https://example.test/another", null) { Method = "POST" },
        ]);
        var card = rig.Model.MessagePopup(item);
        var original = Assert.Single(card.Buttons, button => button.Label == "Example request");
        var popup = new Popups(rig.Model.PerformPopup, () => { }, () => PopupVisibility.Hidden);
        using var view = new HiddenView(popup.PanelContent(card), 500, 320);
        Assert.Single(Parts<Button>(view.Content), button => AutomationProperties.GetName(button) == "Show Pop-up");
        Assert.DoesNotContain(Words(view.Content), word => word is "Example request" or "Another request");
        Assert.NotNull(rig.Model.PerformListAction(card, original).GetAwaiter().GetResult());
        Click(view.Content, "Show Pop-up");
        Assert.Single(rig.Fake.Visible);
        Assert.DoesNotContain(rig.Server.Requests, request => request.Method == System.Net.Http.HttpMethod.Post);
        var live = rig.Model.PerformPopup(card, original);
        Until(() => live.IsCompleted, "the live popup's request");
        Assert.Null(live.GetAwaiter().GetResult());
        Assert.Single(rig.Server.Requests, request => request.Method == System.Net.Http.HttpMethod.Post);
    });

    [Fact]
    public void APopupAndBannerEachGetOneShownStepAndPresentationUpdatesStaySilent() => Run(() =>
    {
        using var rig = new HistoryRig();
        var item = rig.Add();
        rig.Performer.Perform([new Effect.Notify(item, "Workshop")]);
        var popups = rig.HiddenPopups();
        var card = rig.Model.MessagePopup(item);
        popups.Show(card, AlertStyle.Thread, GroupRows.ClickToExpand);
        Assert.Equal("banner", Assert.Single(item.Steps).Code);
        var feed = Feed(popups);
        popups.ObserveCards(feed.AllEntries);
        popups.ObserveCards(feed.AllEntries);
        popups.Show(card with { Title = "new words" }, AlertStyle.Island, GroupRows.AlwaysExpanded);
        popups.ObserveCards(feed.AllEntries);
        popups.SetSessionLocked(true);
        Assert.Equal(["banner", "popup"], item.Steps.Select(step => step.Code));
        popups.Show(card, AlertStyle.Thread, GroupRows.ClickToExpand, reopening: true);
        popups.ObserveCards(feed.AllEntries);
        Assert.Equal((ShownAgain, NoticeWho.You), (item.Steps[^1].What, item.Steps[^1].Who));
        popups.Stop();
        Assert.Equal(3, item.Steps.Count);
    });

    [Theory]
    [InlineData("all", Dismissed)]
    [InlineData("card", Dismissed)]
    [InlineData("dismiss-button", Dismissed)]
    [InlineData("block", Dismissed)]
    [InlineData("stop", null)]
    [InlineData("programmatic", null)]
    public void EndingACardUsesOnlyTheCallersReason(string method, string? what) => Run(() =>
    {
        using var rig = new HistoryRig();
        var popups = rig.HiddenPopups();
        var item = rig.Add();
        var card = rig.Model.MessagePopup(item);
        popups.Show(card, AlertStyle.Thread, GroupRows.ClickToExpand);
        var feed = Feed(popups);
        var entry = Assert.Single(feed.AllEntries);
        switch (method)
        {
            case "all": popups.DismissAll(); break;
            case "card": Invoke(popups, "DismissFromCard", entry); break;
            case "dismiss-button": Invoke(popups, "Run", entry, Assert.Single(card.Buttons, button => button.Action is Core.PopupAction.Dismiss)); break;
            case "block": Invoke(popups, "DismissFromBlock"); break;
            case "stop": popups.Stop(); break;
            default: popups.Dismiss(card.Key); break;
        }
        Assert.DoesNotContain(item.Steps, step => step.What == Shown);
        if (what is null) Assert.Empty(item.Steps);
        else Assert.Equal((what, NoticeWho.You), (Assert.Single(item.Steps).What, item.Steps[0].Who));
        popups.Stop();
    });

    [Theory]
    [InlineData("normal", ShownAgain, "popup")]
    [InlineData("muted", NotShown, "muted")]
    [InlineData("paused", NotShown, "paused")]
    [InlineData("read", Snoozed, null)]
    [InlineData("deleted", Snoozed, null)]
    [InlineData("new-id", Snoozed, null)]
    [InlineData("sent", null, null)]
    public void ListSnoozeSharesTheWakeChecksAndUsesTheOriginalMessage(string scenario, string? what, string? code) => Run(() =>
    {
        using var rig = new HistoryRig(actualPopups: true);
        var popups = Assert.IsType<Popups>(rig.Model.Popups);
        var item = rig.Add(sent: scenario == "sent");
        rig.Model.Engine.MarkRead(item);
        var content = rig.Model.MessagePopup(item);
        popups.Show(content, AlertStyle.Thread, GroupRows.ClickToExpand);
        rig.Model.Snooze(item, TimeSpan.FromHours(1));
        if (scenario == "sent")
        {
            Assert.Empty(item.Steps);
            Assert.True(item.Read);
            Assert.Null(popups.SnoozedUntil(item.TopicId, item.Id));
            return;
        }
        Assert.False(item.Read);
        Assert.NotNull(popups.SnoozedUntil(item.TopicId, item.Id));
        Assert.Empty(Feed(popups).AllEntries);
        // Replacing an alarm must cancel the hour-long alarm. This callback is the one that can wake now.
        rig.Model.Snooze(item, TimeSpan.Zero);
        switch (scenario)
        {
            case "muted": rig.Model.Mute(item.TopicId, MuteTime.Always); break;
            case "paused": rig.Model.Pause(MuteTime.Always); break;
            case "read": rig.Model.Engine.MarkRead(item); break;
            case "deleted": rig.Model.Delete(item); break;
            case "new-id":
                rig.Model.Engine.History.Load([new RecentItem(item.Message with { ReceivedAt = item.ReceivedAt.AddSeconds(1) })]);
                break;
        }
        Pump();
        Until(() => popups.SnoozedUntil(item.TopicId, item.Id) is null, "the new alarm");
        if (scenario == "normal") popups.ObserveCards(Feed(popups).AllEntries);
        Assert.Equal((what, code), (item.Steps[^1].What, item.Steps[^1].Code));
        Assert.Equal(2, item.Steps.Count(step => step.What == Snoozed));
        Assert.Equal(scenario == "normal" ? 1 : 0, Feed(popups).AllEntries.Count());
    });

    [Fact]
    public void OwnNoticesCarryOpaqueToastIdsAndCanBeOpenedFromANewModel() => Run(() =>
    {
        using var rig = new HistoryRig();
        var topic = rig.Model.Engine.Config.Topics[0];
        rig.Performer.Perform([new Effect.SummaryNotification(topic.Id, topic.Label, 2)]);
        var toast = Assert.Single(rig.Toasts);
        var noticeId = Assert.IsType<Guid>(toast.NoticeId);
        Assert.True(rig.Model.Engine.OwnNotices.Flush());
        var notice = Assert.Single(rig.Model.Engine.OwnNotices.LoadNow().Entries);
        Assert.Equal(noticeId, notice.Id);
        Assert.Equal("2 messages while away", HistoryItem.Title(notice));
        var args = Toasts.Build(toast).GetToastContent().Launch!;
        Assert.Contains(noticeId.ToString("D"), args);
        var saved = Path.Combine(rig.Store.Directory, "example-file.txt");
        File.WriteAllText(saved, "Example file");
        var files = AppModel.AppNotice("files", "Files saved") with
        {
            Refs = new Dictionary<string, string> { ["folder"] = AppModel.FolderRef(rig.Model.Engine.Config.DownloadDir)! },
        };
        rig.Model.Engine.OwnNotices.PresentNow(files, "banner");
        rig.Model.Dispose();
        using var reopened = new HistoryRig(path: rig.Store.Directory);
        var persisted = new ToastArguments().Add(Toasts.NoticeKey, files.Id.ToString("D"))
            .Add(Toasts.ActionKey, AppModel.RevealAction).Add(Toasts.ValueKey, saved).ToString();
        reopened.Model.ActivateToast(persisted);
        Until(() => reopened.Model.Engine.OwnNotices.LoadNow().Entries.Any(entry => entry.Id == files.Id
            && entry.Steps.LastOrDefault()?.Code == "folder"), "the restored toast's own notice");
        Assert.Equal(saved, Assert.Single(reopened.Reveals));
        Assert.Contains(noticeId, reopened.Model.Engine.OwnNotices.LoadNow().Entries.Select(entry => entry.Id));
    });

    [Fact]
    public void ANewFloodBurstGetsANewNoticeEvenIfTheCardUpdatesInPlace() => Run(() =>
    {
        using var rig = new HistoryRig(actualPopups: true);
        var model = rig.Model;
        var popups = Assert.IsType<Popups>(model.Popups);
        var topic = model.Engine.Config.Topics[0];
        var now = DateTimeOffset.UtcNow;
        var item = rig.Add();
        foreach (var second in new[] { 0, 30 })
        {
            var at = now.AddSeconds(second);
            model.Engine.Config.Topic(topic.Id)!.Alerts["3"] = new(AlertShow.Both);
            MessageDispatcher.Decision? decision = null;
            for (var i = 0; i < 6; i++) decision = model.Engine.Dispatcher.Decide(item, model.Engine.Config, at);
            Assert.NotNull(decision);
            rig.Performer.Perform(decision.Effects);
            popups.ObserveCards(Feed(popups).AllEntries);
        }
        var entries = model.Engine.OwnNotices.LoadNow().Entries;
        Assert.Equal(2, entries.Count);
        Assert.Equal(2, entries.Select(entry => entry.Id).Distinct().Count());
        Assert.All(entries, entry =>
        {
            Assert.Equal("flood", entry.Kind);
            Assert.Equal("Many messages at once", entry.Title);
            Assert.Equal(["banner", "popup"], entry.Steps.Select(step => step.Code));
            Assert.Single(entry.Refs);
        });
    });

    [Fact]
    public void FilesUseOneBurstNoticeAndDropTheTopicWhenTheSourcesDiffer() => Run(() =>
    {
        using var rig = new HistoryRig();
        var model = rig.Model;
        var first = model.Engine.Config.Topics[0];
        var second = new TopicConfig { ServerId = first.ServerId, Topic = "another-example", Label = "Another example" };
        model.Engine.UpdateConfig(config => config.Topics.Add(second));
        var one = rig.Add("example-one", file: true);
        var two = rig.Add("example-two", file: true);
        var three = rig.Add("example-three", file: true, topic: second);
        foreach (var item in new[] { one, two, three })
            rig.Performer.Perform([new Effect.Notify(item, "Example"), new Effect.Attachment(item, 0)]);
        Until(() => rig.Toasts.Count == 3, "the saved file toasts");
        Assert.Null(rig.Toasts[0].NoticeId);
        Assert.NotNull(rig.Toasts[1].NoticeId);
        Until(() => model.Engine.OwnNotices.LoadNow().Entries is [{ Steps.Count: 2 }], "the file burst update");
        var entry = Assert.Single(model.Engine.OwnNotices.LoadNow().Entries);
        Assert.Equal(rig.Toasts[2].NoticeId, entry.Id);  // the toast that is up now
        Assert.Equal("3 files saved", HistoryItem.Title(entry));
        Assert.False(entry.Refs.ContainsKey("topic"));
        Assert.Equal(AppModel.FolderRef(model.Engine.Config.DownloadDir), entry.Refs["folder"]);
        Assert.Equal(["savedCopied", "banner"], one.Steps.Select(step => step.Code));
        Assert.Equal("savedCopied", Assert.Single(three.Steps).Code);
    });

    [Fact]
    public void OwnNoticesMergeWithThePageAndUndoRestoresAnOptimisticallyRemovedNotice() => Run(() =>
    {
        using var rig = new HistoryRig();
        var item = rig.Add();
        var when = item.Date.AddSeconds(1);
        var notice = AppModel.AppNotice("files", "Files saved") with { Steps = [new(when, Shown, NoticeWho.App, "banner")] };
        rig.Model.Engine.OwnNotices.BeginNow(notice);
        Until(() => rig.Model.Notices.Entries.Count == 1, "the own notice");
        var list = HistoryItem.Merge([item], [notice], item.Date, new(), rig.Model.Engine.Config, inPanel: true);
        Assert.Equal(new object[] { notice.Id, item.Key }, list.Select(row => row.Key));
        Assert.Single(HistoryItem.Merge([item], [notice], when, new(), rig.Model.Engine.Config, inPanel: true));
        Assert.Single(HistoryItem.Merge([item], [notice], null, new(UnreadOnly: true), rig.Model.Engine.Config, inPanel: true));

        rig.Model.Notices.Delete(notice, rig.Model.Undo);
        Assert.Empty(rig.Model.Notices.Entries);
        rig.Model.Undo.Undo();
        Assert.Equal(notice.Id, Assert.Single(rig.Model.Notices.Entries).Id);
        var idle = rig.Model.Engine.EditOwnNoticesAsync(_ => { });
        Until(() => idle.IsCompleted, "the delete and its Undo");
        rig.Model.Notices.Delete(notice, rig.Model.Undo);
        idle = rig.Model.Engine.EditOwnNoticesAsync(_ => { });
        Until(() => idle.IsCompleted, "the second delete");
        Assert.Empty(rig.Model.Engine.OwnNotices.LoadNow().Entries);
        rig.Model.Engine.OwnNotices.BeginNow(notice);  // the same update, told again
        Until(() => rig.Model.Notices.Entries.Count == 1, "the same notice again");
        rig.Model.Notices.Delete(notice, rig.Model.Undo);
        var clear = rig.Model.Engine.ClearHistoryAsync();
        Until(() => clear.IsCompleted && rig.Model.Undo.Current is null, "clear invalidating Undo");
        Assert.True(clear.GetAwaiter().GetResult());
        Assert.Empty(rig.Model.Engine.OwnNotices.LoadNow().Entries);
    });

    [Fact]
    public void DoubleClickCancelsThePendingRowOpenAndReturnUsesOnlyTheMessageLink() => Run(() =>
    {
        using var rig = new HistoryRig();
        var item = rig.Add(actions: [new("http", "Example request", "https://example.test/request", null) { Method = "POST" }]);
        var history = new HistoryView(rig.Model);
        using var scene = new HiddenView(history, HistoryWindow.Width0, HistoryWindow.Height0);
        var row = Assert.Single(Parts<PDRow>(history));
        row.Toggle!();
        row.Launch!();
        Assert.True(item.Read);
        Assert.Single(rig.Fake.Visible);
        Assert.DoesNotContain(Words(history), word => word == "What happened to it");
        Assert.DoesNotContain(rig.Server.Requests, request => request.Method == System.Net.Http.HttpMethod.Post);
        Assert.True(rig.Model.OpenListReturn(item));
        Assert.Equal($"https://example.test/{item.Id}", Assert.Single(rig.Browsed));
        Assert.Equal(["read", "opened"], item.Steps.Select(step => step.Code));
        var plain = rig.Add("example-plain", click: false, actions: [new("view", "Example link", "https://example.test/view", null)]);
        Assert.False(rig.Model.OpenListReturn(plain));
        Assert.Single(rig.Browsed);
        Assert.True(rig.Model.OpenListReturn(rig.Add("example-file", file: true)));
    });

    [Fact]
    public void AnArrowKeyEndsAWaitingClickAndAnOldMenuSparesANewerMessage() => Run(() =>
    {
        using var rig = new HistoryRig();
        var first = rig.Add("example-first");
        rig.Add("example-second");
        var history = new HistoryView(rig.Model);
        using var scene = new HiddenView(history, HistoryWindow.Width0, HistoryWindow.Height0);
        var row = Parts<PDRow>(history).Single(row => Equals(row.Key, first.Key));
        row.Toggle!();
        typeof(HistoryView).GetMethod("Select", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(history, [Parts<PDRow>(history).First(other => other != row).Key]);
        Assert.Null(typeof(HistoryView).GetField("_pendingClick", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(history));

        var delete = row.Menu!().Single(entry => entry?.Glyph == PDGlyph.Delete)!;
        var newer = new RecentItem(first.Message with { ReceivedAt = first.ReceivedAt.AddSeconds(1) });
        rig.Model.Engine.History.Load([newer]);
        delete.Run!();
        Assert.Same(newer, rig.Model.Engine.History.Find(first.TopicId, first.Id));
    });

    [Fact]
    public void SnoozingOneCardKeepsTheAlarmOfAnotherAndTheListReplacesBoth() => Run(() =>
    {
        using var rig = new HistoryRig(actualPopups: true);
        var popups = Assert.IsType<Popups>(rig.Model.Popups);
        var item = rig.Add();
        var card = rig.Model.MessagePopup(item);
        var second = card with { Key = card.Key + "-second" };
        var replay = new PopupReplay(() => !item.Read, () => true);
        foreach (var (content, time) in new[] { (card, TimeSpan.FromMinutes(15)), (second, TimeSpan.FromHours(1)) })
        {
            popups.Show(content, AlertStyle.Thread, GroupRows.ClickToExpand, replay);
            popups.Snooze(content.Key, time);
        }
        Assert.InRange(popups.SnoozedUntil(item.TopicId, item.Id)!.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        rig.Model.Snooze(item, TimeSpan.FromHours(4));
        Assert.True(popups.SnoozedUntil(item.TopicId, item.Id) > DateTimeOffset.UtcNow.AddHours(3));
        popups.Stop();
    });

    [Fact]
    public void ClearUsesTheTopicNamedInThePromptEvenIfItIsRemoved() => Run(() =>
    {
        using var app = new AppFixture();
        var first = app.Config.Topics[0];
        var second = app.Config.Topics[1];
        var now = DateTimeOffset.UtcNow;
        foreach (var topic in new[] { first, second })
        {
            var message = new NtfyMessage { Id = topic.Topic, Topic = topic.Topic, Event = "message", Time = now.ToUnixTimeSeconds() };
            app.Model.Engine.History.Add(new(topic.ServerId, topic, message, ClipKind.Text, Handling.Live, false, now));
        }
        var view = new HistoryView(app.Model);
        using var hidden = new HiddenView(view, HistoryWindow.Width0, HistoryWindow.Height0);
        Select(view, "Topic", AppFixture.FirstLabel);
        var prompt = view.ClearPrompt;
        Assert.Equal(first.Id, prompt.TopicId);
        app.Model.Engine.UpdateConfig(config => config.Topics.RemoveAll(topic => topic.Id == first.Id));
        view.ClearHistory(prompt.TopicId);
        Assert.Equal(second.Id, Assert.Single(app.Model.Engine.History.Items).TopicId);
    });

    [Fact]
    public void RetentionFieldKeepsTheOldLimitUntilEditedAndPreviewsThePurge() => Run(() =>
    {
        using var app = new AppFixture(configure: config => config.Topics[0].Retention = new(500, 500));
        var topic = app.Config.Topics[0];
        var now = DateTimeOffset.UtcNow;
        var old = new NtfyMessage { Id = "old-example", Topic = topic.Topic, Event = "message", Time = now.AddDays(-9).ToUnixTimeSeconds() };
        app.Model.Engine.History.Add(new(topic.ServerId, topic, old, ClipKind.Text, Handling.Live, false, now.AddDays(-9)));
        var window = new SettingsWindow(app.Model, "Topics");
        ((PDSettings)window.Content).Go("Topics", "History");
        using var hidden = new HiddenView(window, 940, 700);  // closes the window too
        var view = hidden.Content;
        var field = Find<TextBox>(view, "…for at most");
        Assert.Equal("500", field.Text);
        Assert.DoesNotContain(Words(view), text => text.StartsWith("Saving deletes", StringComparison.Ordinal));
        field.Text = "1";
        Until(() => Words(view).Contains("Saving deletes 1 message from this PC."), "the retention preview");
        Assert.Equal(500, app.Config.Topics[0].Retention.Days);
        Assert.Equal(1, app.Model.Edits.Topics[topic.Id].Draft.Retention.Days);
        Assert.Contains("day", Words(view));
    });

    [Fact]
    public void ExplicitReadAndUnreadRecordOnlyWhenTheFlagChanges() => Run(() =>
    {
        using var rig = new HistoryRig();
        var item = rig.Add();
        rig.Model.SetRead(item, false);
        rig.Model.SetRead(item, true);
        rig.Model.SetRead(item, true);
        rig.Model.SetRead(item, false);
        rig.Model.SetRead(item, false);
        Assert.Equal(["read", "unread"], item.Steps.Select(step => step.Code));
        Assert.All(item.Steps, step => Assert.Equal((Acted, NoticeWho.You), (step.What, step.Who)));
    });

    [Fact]
    public void ThePrivacyMarkerStaysOutOfNoticesStepsAndLogsIncludingCommandOutput() => Run(() =>
    {
        const string marker = "invented-notice-privacy-marker";
        using var rig = new HistoryRig(serverAddress: $"https://example.test/{marker}", runner: new StaticRunner(marker));
        var item = rig.Add("example-id", file: true, words: marker, actions: [new("view", marker, $"https://example.test/{marker}", marker)]);
        var command = new CommandSettings($"echo {marker}", NotifyOnFailure: false);
        rig.Model.Engine.UpdateConfig(config => config.Topic(item.TopicId)!.Command = command);
        rig.Performer.Perform(
        [
            new Effect.Copy(marker) { Source = item },
            new Effect.OpenUrl(new($"https://example.test/{marker}")) { Source = item },
            new Effect.Notify(item, marker),
            new Effect.SummaryNotification(item.TopicId, marker, 2),
            new Effect.RunCommand(command, item, "Example", new(Copy: true, Title: "{output}", Body: "{output}")),
        ]);
        rig.Model.Open(item);
        Until(() => item.Steps.Any(step => step.Code == "output"), "the command output toast");
        Assert.Contains(rig.Toasts, toast => toast.Title == marker && toast.Activation == AppModel.OutputAction);
        Assert.True(rig.Model.Engine.OwnNotices.Flush());
        foreach (var kept in new[] { File.ReadAllText(Path.Combine(rig.Store.Directory, "notices.jsonl")), JsonSerializer.Serialize(item.Steps) })
        {
            Assert.DoesNotContain(marker, kept);
            Assert.DoesNotContain(item.Id, kept);
        }
        Assert.DoesNotContain(rig.Log.Lines, line => line.Contains(marker, StringComparison.Ordinal));
    });

    private sealed class StaticRunner(string output) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSettings settings, RecentItem message, TopicConfig topic, CancellationToken ct = default) =>
            Task.FromResult(new CommandResult(0, false, output, output));
    }

    private sealed class CapturedLog : ILog
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public void Write(LogLevel level, string message) => Lines.Enqueue(message);
    }

    private static PopupFeed Feed(Popups popups) =>
        (PopupFeed)typeof(Popups).GetField("_feed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(popups)!;

    private static void Invoke(Popups popups, string method, params object[] arguments) =>
        typeof(Popups).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popups, arguments);

    private sealed class HistoryRig : IDisposable
    {
        private readonly bool _owns;
        internal ConfigStore Store { get; }
        internal MadeUpServer Server { get; } = new();
        internal FakePopups Fake { get; } = new();
        internal List<ToastNotice> Toasts { get; } = [];
        internal List<string> Reveals { get; } = [];
        internal List<string> Browsed { get; } = [];
        internal AppModel Model { get; }
        internal EffectPerformer Performer { get; }
        internal CapturedLog Log { get; } = new();

        internal HistoryRig(bool clipboard = true, bool browser = true, bool toast = true, bool actualPopups = false, string? path = null,
            string serverAddress = "https://example.test", ICommandRunner? runner = null)
        {
            _owns = path is null;
            Store = new(path ?? Directory.CreateTempSubdirectory("ntfybar-history-test-").FullName);
            if (_owns)
            {
                var server = new ServerConfig { Url = serverAddress };
                Store.SaveConfig(new() { Servers = [server], Topics = [new() { ServerId = server.Id, Topic = "example-topic", Label = "Workshop" }],
                    DownloadDir = Store.Directory });
            }
            AppModel? current = null;
            IPopups popups = actualPopups ? new Popups((card, button) => current!.PerformPopup(card, button), () => { }, () => PopupVisibility.Hidden) : Fake;
            current = Model = new(Store, Log, popups, Server, commandRunner: runner)
            {
                Toast = note => { Toasts.Add(note); return toast; }, AskWindows = () => true,
                PutText = _ => clipboard, PutFile = (_, _) => clipboard, Browse = url => { Browsed.Add(url); return browser; },
                StartFile = _ => true, RevealFile = Reveals.Add, OpenFolder = _ => true,
            };
            Performer = new(Model, popups);
            Assert.True(Model.Engine.Start());
        }

        internal RecentItem Add(string id = "example-message", bool sent = false, bool file = false, NtfyAction[]? actions = null, TopicConfig? topic = null,
            string? words = null, bool click = true)
        {
            words ??= id;
            topic ??= Model.Engine.Config.Topics[0];
            var now = DateTimeOffset.UtcNow;
            var path = Path.Combine(Store.Directory, words + ".txt");
            if (file) File.WriteAllText(path, "Example attachment");
            var message = new NtfyMessage
            {
                Id = id, Topic = topic.Topic, Event = "message", Time = now.ToUnixTimeSeconds(), Title = words,
                Message = words, Click = click ? $"https://example.test/{words}" : null, Actions = actions ?? [],
                Attachment = file ? new(words + ".txt", $"https://example.test/{words}.txt", "text/plain", 16, null) : null,
            };
            var item = new RecentItem(new(topic.ServerId, topic, message, file ? ClipKind.File : ClipKind.Text,
                sent ? Handling.OwnEcho : Handling.Live, false, now)) { Path = file ? path : null };
            Assert.True(Model.Engine.History.Insert(item));
            return item;
        }

        internal Popups HiddenPopups()
        {
            var popup = new Popups(Model.PerformPopup, () => { }, () => PopupVisibility.Hidden);
            popup.ObserveHistory((content, step) =>
            {
                if (Model.PopupMessage(content) is { } item) Model.Engine.Record(step, item);
            }, _ => { }, () => { });
            return popup;
        }

        public void Dispose()
        {
            Model.Dispose();
            if (_owns) Directory.Delete(Store.Directory, recursive: true);
        }
    }
}
