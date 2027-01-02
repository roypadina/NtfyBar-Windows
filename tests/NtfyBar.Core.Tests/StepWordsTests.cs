using NtfyBar.Core;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.Core.Tests;

public class StepWordsTests
{
    private static NoticeStep Step(string what, string? code = null, string who = NoticeWho.App) =>
        new(CoreCases.Now, what, who, code, Name: "Ignored name");

    [Theory]
    [InlineData(Shown, "banner", "Sent to Windows notifications")]
    [InlineData(Shown, "popup", "Shown as a pop-up")]
    [InlineData(Shown, null, "Shown")]
    [InlineData(ShownAgain, null, "Shown again")]
    [InlineData(ShownAgain, null, "You showed it again", NoticeWho.You)]
    [InlineData(NotShown, "away", "Not shown: NtfyBar was away")]
    [InlineData(NotShown, "flood", "Not shown: many messages at once")]
    [InlineData(NotShown, "muted", "Not shown: topic muted")]
    [InlineData(NotShown, "paused", "Not shown: notifications were paused")]
    [InlineData(NotShown, "off", "No pop-up or notification set for it")]
    [InlineData(NotShown, null, "Not shown")]
    [InlineData(Snoozed, null, "You snoozed it")]
    [InlineData(Acted, "opened", "You opened it", NoticeWho.You)]
    [InlineData(Acted, "copied", "You copied it", NoticeWho.You)]
    [InlineData(Acted, "agent", "You copied it for an agent", NoticeWho.You)]
    [InlineData(Acted, "read", "You read it", NoticeWho.You)]
    [InlineData(Acted, "unread", "You marked it unread", NoticeWho.You)]
    [InlineData(Acted, "file", "You downloaded its file", NoticeWho.You)]
    [InlineData(Acted, "fileCopied", "You copied its file", NoticeWho.You)]
    [InlineData(Acted, "folder", "You opened its folder", NoticeWho.You)]
    [InlineData(Acted, "button", "You pressed its button", NoticeWho.You)]
    [InlineData(Acted, "link", "You opened a link in it", NoticeWho.You)]
    [InlineData(Acted, "future", "You acted on it", NoticeWho.You)]
    [InlineData(Acted, "copied", "Copied to the clipboard by itself", NoticeWho.Rule)]
    [InlineData(Acted, "opened", "Opened by itself", NoticeWho.Rule)]
    [InlineData(Acted, "forwarded", "Sent on to another topic", NoticeWho.Rule)]
    [InlineData(Dismissed, null, "You dismissed it")]
    [InlineData(Closed, null, "You closed it", NoticeWho.You)]
    [InlineData(Closed, null, "Closed by itself")]
    [InlineData(TimedOut, null, "Closed by itself")]
    [InlineData(RunStarted, "command", "Its command started")]
    [InlineData(RunStarted, "shortcut", "Something happened to it")]
    [InlineData(RunFailed, "command", "Its command failed")]
    [InlineData(RunFailed, "timeout", "Its command took too long")]
    [InlineData(Joined, "saved", "Its file was saved")]
    [InlineData(Joined, "savedCopied", "Its file was saved and copied")]
    [InlineData(Joined, "fileFailed", "Its file could not be downloaded")]
    [InlineData(Joined, "output", "The result of its command was shown")]
    [InlineData(Joined, "buttonFailed", "The button did not work")]
    [InlineData(Joined, null, "More news joined it")]
    [InlineData(Interrupted, "quit", "Interrupted: NtfyBar was closed")]
    [InlineData("future", null, "Something happened to it")]
    public void FixedSentences(string what, string? code, string words, string who = NoticeWho.App) =>
        Assert.Equal(words, StepWords.Sentence(Step(what, code, who)));

    [Fact]
    public void SnoozeAndOwnNoticeWords()
    {
        var now = new DateTimeOffset(new DateTime(2027, 1, 1, 14, 0, 0, DateTimeKind.Local));
        var today = now.AddMinutes(90);
        var tomorrow = now.AddHours(25.5);
        var durations = new (int Minutes, string Spoken)[]
        {
            (15, "for 15 minutes"), (60, "for 1 hour"), (240, "for 4 hours"),
            (90, $"until {today.LocalDateTime:t}"), (1530, $"until Sat {tomorrow.LocalDateTime:t}"),
        };
        foreach (var (minutes, spoken) in durations)
            Assert.Equal($"You snoozed it {spoken}", StepWords.Sentence(new(now, Snoozed, NoticeWho.You, Until: now.AddMinutes(minutes))));

        Assert.Equal("One more file was saved", StepWords.Sentence(Step(Joined, "saved"), "files"));
        Assert.Equal("You opened the folder", StepWords.Sentence(Step(Acted, "folder"), "files"));
        Assert.Equal("You opened What's New", StepWords.Sentence(Step(Acted, "updateOpened")));
        Assert.Equal($"You put it off until Sat {tomorrow.LocalDateTime:t}",
            StepWords.Sentence(new(now, Snoozed, NoticeWho.You, "updateLater", Until: tomorrow)));
        Assert.Equal(new MessageStatus(MessageStatusKind.Snoozed, $"Back at {today.LocalDateTime:t}"),
            MessageStatus.Decision([], false, today, true, now)!.Value.Status);
        Assert.Equal(new MessageStatus(MessageStatusKind.Snoozed, $"Back Sat {tomorrow.LocalDateTime:t}"),
            MessageStatus.Decision([], false, tomorrow, false, now)!.Value.Status);
    }

    [Fact]
    public void RowUsesKitOutcomeAndTheMatchingStep()
    {
        var shown = Step(Shown, "popup");
        var timeout = Step(TimedOut);
        var paused = Step(NotShown, "paused");
        var read = Step(Acted, "read", NoticeWho.You);
        var unread = Step(Acted, "unread", NoticeWho.You);
        var opened = Step(Acted, "opened", NoticeWho.You);
        var failed = Step(RunFailed, "timeout", NoticeWho.Rule);
        var snooze = Step(Snoozed) with { Until = CoreCases.Now.AddMinutes(-1) };
        var interrupted = Step(Interrupted, "quit");
        Assert.Null(MessageStatus.Decision([], false, null, false));
        Assert.Null(MessageStatus.Decision([failed], false, null, true));
        Assert.Null(MessageStatus.Decision([shown, read], true, null, false));
        Assert.Null(MessageStatus.Decision([Step(NotShown, "off")], false, null, false));
        Assert.Null(MessageStatus.Decision([snooze], false, null, false));
        Check([timeout, read, unread], timeout, false, MessageStatusKind.Missed, "Missed: closed by itself");
        Check([paused], paused, false, MessageStatusKind.Missed, "Missed: notifications were paused");
        Check([timeout], timeout, true, MessageStatusKind.Quiet, "Closed by itself");
        Check([opened, timeout], timeout, false, MessageStatusKind.Quiet, "Closed by itself");
        Check([failed, shown], failed, false, MessageStatusKind.Failed, "Its command took too long");
        Check([opened, read, unread], opened, false, MessageStatusKind.Handled, "You opened it");
        Check([snooze, interrupted], interrupted, false, MessageStatusKind.Quiet, "Interrupted: NtfyBar was closed");

        static void Check(NoticeStep[] steps, NoticeStep decisive, bool read, MessageStatusKind kind, string words) =>
            Assert.Equal((new MessageStatus(kind, words), decisive), MessageStatus.Decision(steps, read, null, false));
    }

    [Fact]
    public void ListReplacesEveryHttpAndPluginButtonWithOnePopupWithoutChangingLinks()
    {
        var (_, topic, _) = CoreCases.Setup();
        var item = CoreCases.Item(topic, actions:
        [
            new("view", "Example link", "https://example.invalid/page", null),
            new("http", "Example request", "https://example.invalid/one", null),
            new("http", "Another request", "https://example.invalid/two", null),
        ]);
        var source = PopupContent.ForMessage(new(item, topic.Label, topic.Popup.Settings(20)));
        var content = source with
        {
            Buttons = [.. source.Buttons, new("plugin", "Example plugin", new PopupAction.Plugin("example"))],
            NoticeId = Guid.NewGuid(),
        };
        var list = content.ForList();
        Assert.Same(source.Buttons[0], list.Buttons[0]);
        var reopen = Assert.Single(list.Buttons, button => button.Action is PopupAction.ShowPopup);
        Assert.Equal("Show Pop-up", reopen.Label);
        Assert.Same(reopen, list.Buttons[1]);
        Assert.Equal(content.NoticeId, list.NoticeId);
        Assert.DoesNotContain(list.Buttons, button => button.Action is PopupAction.Http or PopupAction.Plugin);
        Assert.Equal(2, content.Buttons.Count(button => button.Action is PopupAction.Http));
        Assert.Same(list, list.ForList());
    }
}
