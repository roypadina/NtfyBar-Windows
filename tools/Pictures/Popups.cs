using System.IO;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;
using PopupAction = NtfyBar.Core.PopupAction;
using static NtfyBar.App.PopupFixtures;

namespace Pictures;

internal static class PopupPictures
{
    internal static int Save(string folder, bool dark, HashSet<string> only, double scale)
    {
        var failed = 0;
        var look = dark ? "dark" : "light";
        var destination = Path.Combine(folder, "popups");
        var footer = Message("Greenhouse", "Pump restarted",
            "1 restart in: north-pump; tank level 71%\n\nsender: pump-watch@shed-pi\nflow: watering\nevent: 20260102-030405-ab12\nlog: /var/log/pump-watch/events.log",
            2, tags: ["droplet", "pump-watch@shed-pi"]);
        var longTitle = Message("Greenhouse",
            "The north pump restarted twice in the last hour and the tank level is dropping faster than the usual rate for this time of the year",
            "Check the inlet filter.", 3, tags: ["garden"]);
        var buttons = Message("Greenhouse", "Camera saw movement",
            "Something moved near the **north door** at 2:53. [Open the log](https://example.com/log)", 3, click: "https://example.com/cam",
            actions: [View("Open camera", "camera"), Request("Turn on lights", "api/lights")],
            attachment: Attachment("door-0253.jpg", "door-0253.jpg", 225_280), markdown: true);
        var bare = Message("Greenhouse", "", "Watering done.", 1);
        var messages = Thread();
        var group = Group();

        Scene("one", [footer]);
        Scene("three", messages);
        Scene("three-same", [longTitle, bare, footer]);
        Scene("scroll", Enumerable.Range(0, 9).Select(i => messages[i % 3]), height: 545);
        Scene("long-title", [longTitle]);
        Scene("buttons", [buttons]);
        Scene("very-long", [Worst()]);
        Scene("bare", [bare]);
        Scene("plugin", [Plugin()]);
        Scene("flood", [PopupContent.Flood(Topic(2), "Builds", 7, Date)]);
        Scene("hairline", [footer], AlertStyle.Hairline);
        Scene("copy-for-agent", [Content(PopupUrgency.Urgent)], AlertStyle.Hairline);
        Forms("capsule", footer, AlertStyle.Capsule);
        Forms("island", footer, AlertStyle.Island);

        var named = Message("Greenhouse sensors and pumps on the north side of the old garden behind the house",
            "Pump stopped", "Restart it by hand.", 5);
        var longHigh = Message("Greenhouse",
            "The north pump restarted twice in the last hour and the tank level is dropping faster than usual",
            "Check the inlet filter.", 4);
        var untitled = Message("Greenhouse", "", "Watering failed.", 4);
        Forms("capsule-long-topic", named, AlertStyle.Capsule);
        Forms("capsule-long-title", longHigh, AlertStyle.Capsule);
        Forms("capsule-untitled", untitled, AlertStyle.Capsule);
        Forms("capsule-high", Content(PopupUrgency.High), AlertStyle.Capsule);

        var rows = Feed(new[] { untitled, longHigh, named }.Concat(group.Take(2)), AlertStyle.Hairline);
        rows.Toggle("picture-2");
        SaveView("rows", rows);
        rows.Toggle("picture-2");
        SaveView("rows-open", rows);
        rows.Toggle("picture-2");
        rows.Toggle("picture-1");
        SaveView("rows-open-title", rows);
        rows.RowMode = GroupRows.AlwaysExpanded;
        SaveView("rows-always", rows);

        var mixed = Feed([footer, buttons], AlertStyle.Thread);
        foreach (var message in group.Take(2)) mixed.Add(message, AlertStyle.Hairline);
        SaveView("mixed", mixed);

        SaveView("snooze-single", Feed([Content(PopupUrgency.Urgent)], AlertStyle.Hairline), snoozable: true);
        var snoozeGroup = Feed([footer], AlertStyle.Thread);
        foreach (var message in group.Skip(1).Take(2)) snoozeGroup.Add(message, AlertStyle.Hairline);
        SaveView("snooze-group", snoozeGroup, snoozable: true);

        var stack = Feed(group.Take(3), AlertStyle.Hairline);
        stack.Toggle("picture-1");
        SaveView("stack", stack);
        return failed;

        void Forms(string name, PopupContent message, AlertStyle style)
        {
            Scene(name, [message], style);
            Scene(name + "-closed", [message], style, expanded: false);
        }

        void Scene(string name, IEnumerable<PopupContent> content, AlertStyle style = AlertStyle.Thread,
            bool expanded = true, double height = 590) => SaveView(name, Feed(content, style), expanded, height);

        void SaveView(string name, PopupFeed feed, bool expanded = true, double height = 590, bool snoozable = false)
        {
            if (only.Count > 0 && !only.Contains("popups") && !only.Contains(name)) return;
            try
            {
                Directory.CreateDirectory(destination);
                PDPicture.Save(PopupView.Picture(feed, expanded, height, snoozable), Path.Combine(destination, $"{name}-{look}.png"),
                    PopupView.PreferredWidth, scale: scale);
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine($"{name}: {error}");
            }
        }
    }

    private static PopupFeed Feed(IEnumerable<PopupContent> contents, AlertStyle style)
    {
        var feed = new PopupFeed();
        foreach (var (content, i) in contents.Select((content, i) => (content, i)))
            feed.Add(content with { Key = $"picture-{i}" }, style);
        return feed;
    }

    private static PopupContent Worst()
    {
        var lines = string.Join("\n", Enumerable.Range(1, 12).Select(i =>
            $"Line {i}: **step {i}** of the nightly job finished in {i * 7} s on host build-{i}."));
        return Message("Production deploys · eu-west",
            "Release 4.18.0 rolled out to every region, but two canary checks need a second look before tomorrow",
            lines + "\nRunbook: [restart steps](https://example.com/runbook).", 5, click: "https://example.com/releases/4.18.0",
            actions: [View("Open release", "releases/4.18.0"), Request("Roll back", "api/rollback"), Request("Ack", "api/ack", clears: true)],
            tags: ["rocket", "prod", "eu-west"],
            attachment: Attachment("canary-report.pdf", "files/canary-report.pdf", 482_133), markdown: true);
    }

    private static PopupContent Plugin() => new()
    {
        Key = "plugin", Header = "Usage · Reports", Title = "Weekly usage report", Icon = "chart.bar.fill", Accent = PopupAccent.Success,
        Date = Date,
        Blocks =
        [
            new PopupContent.TextBlock("Usage is **12%** below last week.", true),
            new PopupContent.KeyValueBlock([("Requests", "1.2 M"), ("Errors", "0.03%"), ("p95", "182 ms")]),
            new PopupContent.ProgressBlock(0.62, "Monthly quota: 62%"),
            new PopupContent.BadgeBlock("On track"),
        ],
        Buttons =
        [
            new("open", "Open report", new PopupAction.Plugin("open"), PopupButtonStyle.Prominent),
            new("mute", "Mute for a week", new PopupAction.Plugin("mute"), PopupButtonStyle.Destructive),
            new("dismiss", "Dismiss", new PopupAction.Dismiss()),
        ],
    };
}
