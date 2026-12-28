using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>The Mac pop-up examples, with fixed dates and invented senders.</summary>
internal static class PopupFixtures
{
    internal static readonly DateTimeOffset Date = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);

    internal static Guid Topic(int topic) => Guid.Parse($"00000000-0000-0000-0000-{topic:000000000000}");

    internal static PopupContent Message(string label, string title, string body, int priority, string? click = null,
        NtfyAction[]? actions = null, string[]? tags = null, NtfyAttachment? attachment = null, bool markdown = false,
        int minutesAgo = 0, int topic = 1)
    {
        var at = Date.AddMinutes(-minutesAgo);
        var picked = new TopicConfig { Id = Topic(topic), Topic = "ntfybar-fixture" };
        var message = new NtfyMessage
        {
            Id = $"fixture-{priority}-{title.Length}", Time = at.ToUnixTimeSeconds(), Event = "message",
            Topic = picked.Topic, Title = title, Message = body, Priority = priority, Click = click,
            Tags = tags ?? [], Actions = actions ?? [], Attachment = attachment,
            ContentType = markdown ? "text/markdown" : null,
        };
        var recent = new RecentItem(new(picked.ServerId, picked, message,
            attachment is null ? ClipKind.Text : ClipKind.File, Handling.Live, false, at));
        return PopupContent.ForMessage(new(recent, label, new PopupSettings()));
    }

    internal static PopupContent Content(PopupUrgency urgency) => urgency switch
    {
        PopupUrgency.Low => Message("Backups", "Backup finished", "1,204 files, 3.1 GB, no errors.", 2),
        PopupUrgency.High => Message("Home", "Door sensor offline", "The front door sensor hasn't reported for 15 minutes.", 4),
        PopupUrgency.Urgent => Message("Home server", "Disk almost full", "Volume 1 is at **94%**. The nightly snapshot may fail.", 5,
            actions: [View("Open dashboard", "storage")], tags: ["warning"], markdown: true),
        _ => Message("CI builds", "main deployed", "Build #482 passed and went live in 3 m 12 s.", 3, click: "https://example.com/builds/482"),
    };

    internal static NtfyAction View(string label, string path) => new("view", label, $"https://example.com/{path}", null);

    internal static NtfyAction Request(string label, string path, bool clears = false) =>
        new("http", label, $"https://example.com/{path}", null) { Method = "POST", Clear = clears };

    internal static NtfyAttachment Attachment(string name, string path, long size) =>
        new(name, $"https://example.com/{path}", null, size, null);

    internal static PopupContent[] Group() =>
    [
        Message("Home", "Door sensor offline", "The front door sensor hasn't reported for 15 minutes.", 4, minutesAgo: 9, topic: 4),
        Message("CI builds", "Nightly build failed", "Step **test** failed on build-3: 2 tests.", 4,
            click: "https://example.com/builds/483", markdown: true, minutesAgo: 6, topic: 2),
        Message("Home server", "Disk almost full", "Volume 1 is at **94%**. The nightly snapshot may fail.", 5,
            actions: [View("Open dashboard", "storage")], markdown: true, minutesAgo: 3),
        Message("Backups", "Offsite copy is late", "The offsite NAS hasn't confirmed last night's copy.", 4, minutesAgo: 2, topic: 3),
        Message("Alerts", "Certificate expires in 3 days", "example.com renews on Friday; one auto-renew failed.", 4, minutesAgo: 1, topic: 5),
        Message("Home", "Water leak under the sink", "The kitchen leak sensor is wet.", 5, topic: 4),
        Message("CI builds", "Deploy waiting for approval", "Release 4.19.0 is waiting in the prod queue.", 4,
            click: "https://example.com/deploys/4.19.0", topic: 2),
    ];

    internal static PopupContent[] Thread() =>
    [
        Message("nas-backup", "Nightly backup started", "Hyper Backup task **Photos** started on the NAS.", 2,
            markdown: true, minutesAgo: 16, topic: 3),
        Message("nas-backup", "Backup finished", "Task **Photos**: 412 GB in 3 h 12 min, `0 errors`.", 3,
            attachment: Attachment("backup-2026-12-09.log", "backup.log", 14_336), markdown: true, minutesAgo: 4, topic: 3),
        Message("home", "Parcel at the front door", "The camera saw a courier at **2:53**.", 3,
            actions: [View("Open camera", "camera")], attachment: Attachment("door-0253.jpg", "door-0253.jpg", 225_280),
            markdown: true, topic: 4),
    ];
}
