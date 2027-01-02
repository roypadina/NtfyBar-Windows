using System.Globalization;
using PadinaKit;
using static PadinaKit.NoticeWhat;

namespace NtfyBar.Core;

public static class StepWords
{
    public static string Sentence(NoticeStep step, string? ownNoticeKind = null)
    {
        var ownWords = (ownNoticeKind, step.What, step.Code) switch
        {
            ("files", Joined, "saved") => "One more file was saved",
            ("files", Acted, "folder") => "You opened the folder",
            (_, Snoozed, "updateLater") when step.Until is { } until =>
                $"You put it off until {DayAndTime(until, step.At)}",
            (_, Acted, "updateOpened") => "You opened What's New",
            _ => null,
        };
        return ownWords ?? (step.What switch
        {
            Shown => step.Code switch
            {
                "banner" => "Sent to Windows notifications",
                "popup" => "Shown as a pop-up",
                _ => "Shown",
            },
            ShownAgain => step.Who == NoticeWho.You ? "You showed it again" : "Shown again",
            NotShown => step.Code switch
            {
                "away" => "Not shown: NtfyBar was away",
                "flood" => "Not shown: many messages at once",
                "muted" => "Not shown: topic muted",
                "paused" => "Not shown: notifications were paused",
                "off" => "No pop-up or notification set for it",
                _ => "Not shown",
            },
            Snoozed => Snooze(step),
            Acted => Action(step),
            Dismissed => "You dismissed it",
            Closed when step.Who == NoticeWho.You => "You closed it",
            Closed or TimedOut => "Closed by itself",
            RunStarted when step.Code == "command" => "Its command started",
            RunFailed when step.Code == "command" => "Its command failed",
            RunFailed when step.Code == "timeout" => "Its command took too long",
            Joined => step.Code switch
            {
                "saved" => "Its file was saved",
                "savedCopied" => "Its file was saved and copied",
                "fileFailed" => "Its file could not be downloaded",
                "output" => "The result of its command was shown",
                "buttonFailed" => "The button did not work",
                _ => "More news joined it",
            },
            Interrupted => "Interrupted: NtfyBar was closed",
            _ => "Something happened to it",
        });
    }

    private static string Snooze(NoticeStep step)
    {
        if (step.Until is not { } until) return "You snoozed it";
        return (until - step.At).TotalSeconds switch
        {
            900 => "You snoozed it for 15 minutes",
            3600 => "You snoozed it for 1 hour",
            14400 => "You snoozed it for 4 hours",
            _ => $"You snoozed it until {DayAndTime(until, step.At)}",
        };
    }

    private static string Action(NoticeStep step) => (step.Who, step.Code) switch
    {
        (NoticeWho.You, "opened") => "You opened it",
        (NoticeWho.You, "copied") => "You copied it",
        (NoticeWho.You, "agent") => "You copied it for an agent",
        (NoticeWho.You, "read") => "You read it",
        (NoticeWho.You, "unread") => "You marked it unread",
        (NoticeWho.You, "file") => "You downloaded its file",
        (NoticeWho.You, "fileCopied") => "You copied its file",
        (NoticeWho.You, "folder") => "You opened its folder",
        (NoticeWho.You, "button") => "You pressed its button",
        (NoticeWho.You, "link") => "You opened a link in it",
        (NoticeWho.Rule, "copied") => "Copied to the clipboard by itself",
        (NoticeWho.Rule, "opened") => "Opened by itself",
        (NoticeWho.Rule, "forwarded") => "Sent on to another topic",
        (NoticeWho.You, _) => "You acted on it",
        _ => "Something happened to it",
    };

    internal static string DayAndTime(DateTimeOffset date, DateTimeOffset reference)
    {
        var local = date.LocalDateTime;
        var time = local.ToString("t");
        if (local.Date == reference.LocalDateTime.Date) return time;
        var weekday = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetAbbreviatedDayName(local.DayOfWeek);
        return $"{weekday} {time}";
    }
}

public enum MessageStatusKind { Snoozed, Missed, Failed, Handled, Quiet }

public sealed record MessageStatus(MessageStatusKind Kind, string Text)
{
    /// <summary>The step that supplies the status also supplies its symbol.</summary>
    public static (MessageStatus Status, NoticeStep? Step)? Decision(
        IReadOnlyList<NoticeStep> steps, bool read, DateTimeOffset? backAt, bool showing, DateTimeOffset? now = null)
    {
        if (backAt is { } at)
        {
            var reference = now ?? DateTimeOffset.UtcNow;
            var prefix = at.LocalDateTime.Date == reference.LocalDateTime.Date ? "Back at" : "Back";
            return (new(MessageStatusKind.Snoozed, $"{prefix} {StepWords.DayAndTime(at, reference)}"), null);
        }
        if (showing) return null;
        var entry = new NoticeEntry
        {
            Kind = "", Title = "",
            Steps = [.. steps.Where(s => s.What != Acted || (s.Code != "unread" && (s.Code != "read" || read)))],
        };
        if (entry.OutcomeStep is not { } deciding) return null;
        var outcome = entry.Outcome(showing: false).Kind;
        if (outcome == NoticeOutcomeKind.Snoozed)
        {
            var newest = entry.Steps[^1];
            return newest.What == Snoozed ? null : (new(MessageStatusKind.Quiet, StepWords.Sentence(newest)), newest);
        }
        if (outcome == NoticeOutcomeKind.Missed && !read)
        {
            var text = deciding.What == TimedOut ? "Missed: closed by itself" : "Missed: notifications were paused";
            return (new(MessageStatusKind.Missed, text), deciding);
        }
        if (deciding is { What: Shown or Snoozed } or { What: NotShown, Code: "off" } or { What: Acted, Code: "read" })
            return null;
        var kind = outcome switch
        {
            NoticeOutcomeKind.Failed => MessageStatusKind.Failed,
            NoticeOutcomeKind.Handled => MessageStatusKind.Handled,
            _ => MessageStatusKind.Quiet,
        };
        return (new(kind, StepWords.Sentence(deciding)), deciding);
    }
}
