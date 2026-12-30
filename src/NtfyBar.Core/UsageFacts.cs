namespace NtfyBar.Core;

/// <summary>The NtfyBar fields accepted by the relay, with the same buckets as the Mac app.</summary>
public static class UsageFacts
{
    public const string Never = "Never topics, servers, messages or rules.";

    public static IReadOnlyDictionary<string, string> Settings(AppConfig config, bool startsWithWindows, bool? notifications, DateTimeOffset now, RulesFile? rules = null, int plugins = 0)
    {
        var topics = config.Topics;
        var hotkeys = topics.Sum(t => Enum.GetValues<HotkeyAction>().Count(action => t.Hotkey(action) is not null));
        var bands = topics.SelectMany(t => TopicConfig.Priorities.Select(t.Band)).ToArray();
        var values = new Dictionary<string, string>
        {
            ["topics"] = Bucket(topics.Count),
            ["commandsProtected"] = config.Commands.AllowProtected ? "yes" : "no",
            ["commandsRead"] = topics.Any(config.CommandsMayRead) ? "yes" : "no",
            ["commandsSend"] = topics.Any(config.CommandsMaySend) ? "yes" : "no",
            ["topicsOn"] = Bucket(topics.Count(t => t.Enabled)),
            ["servers"] = Bucket(config.Servers.Count),
            ["selfHosted"] = Flag(config.Servers.Any(s => !string.Equals(s.BaseUri?.Host, "ntfy.sh", StringComparison.OrdinalIgnoreCase))),
            ["serverAuth"] = Flag(config.Servers.Any(s => s.Auth.Type != AuthTypes.None)),
            ["topicCommands"] = Flag(topics.Any(t => t.Command is not null)),
            ["hotkeys"] = Bucket(hotkeys),
            ["hotkeyCopy"] = Flag(topics.Any(t => t.Hotkey(HotkeyAction.CopyLatest) is not null)),
            ["hotkeyRun"] = Flag(topics.Any(t => t.Hotkey(HotkeyAction.RunLatest) is not null)),
            ["hotkeySend"] = Flag(topics.Any(t => t.Hotkey(HotkeyAction.SendClipboard) is not null)),
            ["latestCommand"] = Flag(topics.Any(t => !string.IsNullOrWhiteSpace(t.RunLatestCommand))),
            ["clipboardCopy"] = Flag(topics.Any(t => t.CopyToClipboard)),
            ["attachments"] = Flag(topics.Any(t => t.DownloadAttachments)),
            ["catchUp"] = Flag(topics.Any(t => t.ProcessMissed)),
            ["paused"] = Flag(config.IsPaused(now)),
            ["topicsMuted"] = Flag(topics.Any(t => t.IsMuted(now))),
            ["topicsSilent"] = Flag(topics.Any(t => !t.NotifiesSomewhere && !t.PopsUpSomewhere)),
            ["rules"] = Bucket(rules?.Rules.Count ?? 0),
            ["rulesOn"] = Bucket(rules?.Rules.Count(r => r.Enabled) ?? 0),
            ["quietHours"] = Flag(config.QuietHours.Enabled),
            ["quietMax"] = config.QuietHours.MaxPriority.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["quietHoursTimes"] = config.QuietHours.Start == "20:00" && config.QuietHours.End == "09:00" ? "default" : "custom",
            ["bellOpens"] = config.BellOpens == BellOpens.Menu ? "menu" : "panel",
            ["panelTopicsHidden"] = Flag(topics.Any(t => !t.InPanel)),
            ["groupAlwaysExpanded"] = Flag(config.GroupRows == GroupRows.AlwaysExpanded),
            ["plansCustom"] = Flag(topics.Any(t => t.Plan.Shape == TopicConfig.PlanShape.Custom)),
            ["plansImportant"] = Flag(topics.Any(t => t.Plan.Shape == TopicConfig.PlanShape.Important)),
            ["popups"] = Flag(topics.Any(t => t.PopsUpSomewhere)),
            ["sounds"] = Flag(bands.Any(b => b.Sound is not null)),
            ["stickyPopups"] = Flag(bands.Any(b => b.ShowsPopup && b.TimeoutSec == 0)),
            ["popupOverFull"] = Flag(topics.Any(t => t.Popup.Level == PopupLevel.OverFullScreen)),
            ["popupTopRight"] = Flag(topics.Any(t => t.Popup.Position == PopupPosition.TopRight)),
            ["popupButtonsOff"] = Flag(topics.Any(t => !t.Popup.ShowCopy || !t.Popup.ShowOpen)),
            ["plugins"] = Bucket(plugins),
            ["pluginsOff"] = Bucket(config.Plugins.DisabledIds.Count),
            ["pluginMarkets"] = Flag(!config.Plugins.Marketplaces.SequenceEqual([PluginSettings.OfficialMarketplace])),
            ["pluginFolders"] = Bucket(config.Plugins.LocalFolders.Count),
            ["pluginCard"] = Flag(topics.Any(t => t.Popup.Card is not null)),
            ["cmdFailAlertOff"] = Flag(topics.Any(t => t.Command?.NotifyOnFailure == false)),
            ["cmdTimeout"] = topics.Any(t => (t.Command?.TimeoutSec ?? 30) != 30) ? "custom" : "default",
            ["retentionCustom"] = Flag(topics.Any(t => t.Retention != new Retention())),
            ["launchAtLogin"] = Flag(startsWithWindows),
            ["copyAttachment"] = Flag(topics.Any(t => t.CopyAttachment)),
            ["publishCustom"] = Flag(config.Publish.DeviceTag != "ntfybar-win" || config.Publish.Title != Environment.MachineName),
        };
        foreach (var urgency in Enum.GetValues<PopupUrgency>())
        {
            var key = urgency.Key();
            values["style" + char.ToUpperInvariant(key[0]) + key[1..]] = config.AlertStyleFor(urgency).ToString().ToLowerInvariant();
        }
        if (notifications is { } allowed) values["notifications"] = Flag(allowed);
        return values;
    }

    public static IReadOnlyList<string> Diagnostics(AppConfig config, bool? notifications, DateTimeOffset now) =>
    [
        $"Windows notifications: {notifications switch { true => "allowed", false => "denied", _ => "unknown" }}",
        $"Topics: {config.Topics.Count} ({config.Topics.Count(t => t.Enabled)} on)",
        $"Paused: {(config.IsPaused(now) ? "yes" : "no")}",
    ];

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Bucket(int count) => count switch
    {
        0 => "0", <= 2 => "1-2", <= 5 => "3-5", <= 10 => "6-10", _ => "11+"
    };
}

