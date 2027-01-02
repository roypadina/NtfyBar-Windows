using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;

namespace NtfyBar.App;

internal sealed class KitParts : IDisposable
{
    public const string Slug = "ntfybar-windows", Repository = "https://github.com/roypadina/NtfyBar-Windows";
    public const string SupporterNote = "Tipped on Ko-fi? Add your Ko-fi name and your request goes to the front of my queue.";
    internal const int Build = 1;
    private const string Installed = "installedAt", Deliveries = "deliveries", Actions = "actions", Welcome = "didShowWelcome";

    private readonly AppModel model;
    private readonly KitStore store;
    private readonly bool preview;
    private readonly DispatcherTimer hourly = new() { Interval = TimeSpan.FromHours(1) };
    private readonly DispatcherTimer calm = new() { Interval = TimeSpan.FromSeconds(5) };
    private UpdateWindow? updateWindow;
    private readonly IDisposable? updateHistory;
    private bool disposed;

    public KitParts(AppModel model, bool preview, KitApp? pictureApp)
    {
        this.model = model;
        this.preview = preview;
        App = pictureApp ?? AppFor(model.DataFolder);
        store = preview ? new KitStore(null) : KitStore.For(App);
        if (!preview) FileWindow.Start(store);
        Updater = new(App, store, UpdateWindow.Host(Application.Current, () => model.BusyWith ?? Cards?.Report.BusyWith, model.FinishWork, model.Quit));
        if (!preview) updateHistory = NoticeUpdates.Record(model.Engine.OwnNotices, Updater);
        Updater.Changed += _ => model.HistoryPresentationChanged();
        Usage = new(App, store, Build, () => Updater.ForUsageData, KitApps.UninstallKeys,
            appSettings: () => UsageFacts.Settings(model.Engine.Config, Shell.StartsWithWindows, model.NotificationsAllowed, DateTimeOffset.UtcNow, model.Engine.Rules,
                model.Engine.Plugins?.Packages.Count(p => p.State == PluginState.Active) ?? 0));
        Guide = new(App, store, new(GuidePages.Tour, GuidePages.News,
            () => model.ShowsWindow || model.BusyWith is not null, Changelog: GuideChangelog));
        Guide.OpenedByUser += news => Usage.Count(news ? UsageCounter.WhatsNewOpened : UsageCounter.GuideOpened);
        Cards = new(App, store, Usage, new("https://ko-fi.com/roypadina"), Build,
            () => UsageFacts.Diagnostics(model.Engine.Config, model.NotificationsAllowed, DateTimeOffset.UtcNow), supporterNote: SupporterNote);
        hourly.Tick += (_, _) => SendUsage();
        calm.Tick += (_, _) => TryCard();
    }

    internal static string GuideChangelog { get; } = ReadChangelog();

    private static string ReadChangelog()
    {
        using var stream = typeof(KitParts).Assembly.GetManifestResourceStream("NtfyBar.CHANGELOG.md")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private const string AutostartMigrated = "autostartMigrated", CommandPath = "commandPath", CommandPathOwned = "commandPathOwned";

    internal bool IsPreview => preview;
    public KitApp App { get; }

    internal void MigrateAutostart(bool? configured)
    {
        if (!Shell.RestoreAutostart(store, Shell.SetAutostart))
        {
            if (configured is not { } on || store.Flag(AutostartMigrated) == true) return;
            Shell.FollowAutostart(on);
        }
        store.Set(AutostartMigrated, true);
    }

    internal void SetAutostart(bool on)
    {
        Shell.SetAutostart(on);
        if (store.Node(Shell.AutostartKey) is not null) store.Remove(Shell.AutostartKey);
        if (store.Flag(AutostartMigrated) != true) store.Set(AutostartMigrated, true);
    }

    internal void AddCommandPath()
    {
        if (UserPath.InstalledBin is { } bin && File.Exists(Path.Combine(bin, "ntfybar.exe")))
            AddCommandPath(store, bin, folder => UserPath.Add(folder));
    }

    internal static void AddCommandPath(KitStore store, string bin, Func<string, bool> add)
    {
        if (string.Equals(store.Text(CommandPath), bin, StringComparison.OrdinalIgnoreCase)) return;
        if (add(bin)) store.Set(CommandPathOwned, bin);
        store.Set(CommandPath, bin);
    }

    internal static void RemoveCommandPath()
    {
        if (UserPath.InstalledBin is { } bin)
            RemoveCommandPath(KitStore.For(AppFor(ConfigStore.DefaultDirectory)), bin, folder => UserPath.Remove(folder));
    }

    internal static void RemoveCommandPath(KitStore store, string bin, Action<string> remove)
    {
        if (string.Equals(store.Text(CommandPathOwned), bin, StringComparison.OrdinalIgnoreCase))
        {
            remove(bin);
            store.Remove(CommandPathOwned);
        }
        if (string.Equals(store.Text(CommandPath), bin, StringComparison.OrdinalIgnoreCase)) store.Remove(CommandPath);
    }

    internal static KitApp AppFor(string dataFolder) =>
        KitApp.From(typeof(KitParts).Assembly, "NtfyBar", Slug, Repository, dataFolder);
    public Updater Updater { get; }
    public UsageData Usage { get; }
    public Guide Guide { get; }
    public ContactCards Cards { get; }
    public bool WelcomeShown => store.Flag(Welcome) == true;

    internal ReportDraft? ReportDraft
    {
        get => Cards.Report.Draft is var (kind, title, details, include) ? new($"{kind}", title, details, include) : null;
        set
        {
            if (value is not null && Enum.TryParse<FeedbackKind>(value.Kind, out var kind))
                Cards.Report.Draft = (kind, value.Title, value.Details, value.IncludeDetails);
        }
    }

    public void MarkWelcomeShown() => store.Set(Welcome, true);

    public void SetSendTo(bool on)
    {
        Shell.SetSendTo(on);
        if (store.Node(Shell.SendToKey) is not null) store.Remove(Shell.SendToKey);
    }

    public async Task Begin(StartOptions options, bool ranBefore)
    {
        // Not ranBefore: topics can be there without Welcome (the command line after a silent install).
        Usage.AwaitingWelcome = !WelcomeShown;
        if (preview) return;
        Shell.RestoreSendTo(store, Shell.SendToShortcut, model.Log);
        var now = DateTimeOffset.UtcNow;
        if (store.Date(Installed) is null) store.Set(Installed, now);
        if (!options.Quiet) updateWindow = new(Updater);
        await ApplyOutcome(options);
        if (disposed) return;
        // A silent rollback still records the result, before an update window subscribes to it.
        updateWindow ??= new(Updater);
        Updater.Start();
        Usage.Start(now);
        Guide.Start(ranBefore, options.Quiet);
        SendUsage();
        hourly.Start();
    }

    public async Task ApplyOutcome(StartOptions options)
    {
        if (options.UpdatedFrom is null && options.UpdateFailed is null) return;
        var heldWindow = options.Background && options.UpdateFailed is not null && updateWindow is not null;
        if (heldWindow)
        {
            updateWindow!.Dispose();
            updateWindow = null;
        }
        try
        {
            await Updater.ApplyOutcome(options.UpdateFailed is { } failed ? new(failed, true) : new(options.UpdatedFrom!, false));
            // The kit dispatches the presentation separately from the outcome.
            if (options.Quiet) await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        finally
        {
            if (heldWindow && !disposed) updateWindow = new(Updater);
        }
    }

    public async Task InstallUpdate()
    {
        await Updater.CheckNow();
        if (!model.IsEnding) await Updater.Install();
    }

    public void Delivered()
    {
        Add(Deliveries);
        Usage.Count("alerts");
    }

    public void Handled(IncomingMessage message)
    {
        Add(Actions);
        Usage.Count("actions");
        calm.Stop();
        if (message.Message.PriorityValue < 4 && message.ReceivedAt.ToUnixTimeSeconds() - message.Message.Time < 60)
            calm.Start();
    }

    public void PanelClosed(TimeSpan open)
    {
        if (open >= TimeSpan.FromSeconds(2))
        {
            calm.Stop();
            calm.Start();
        }
    }

    public void MakeWay()
    {
        calm.Stop();
        Cards.Close();
    }

    public IEnumerable<PDMenuEntry> GuideEntries() =>
        Guide.MenuEntries().Select(entry => entry with { Run = () => model.LeavePanel(entry.Run!) });

    public IEnumerable<PDMenuEntry> ReportEntries() =>
        ContactMenu.Entries(Cards.Report).Select(entry => entry with { Run = () => model.LeavePanel(entry.Run!) });

    public PDMenuEntry UpdateEntry()
    {
        var entry = UpdateMenu.Entry(Updater);
        return entry with { Run = () => model.LeavePanel(entry.Run!) };
    }

    public PDMenuEntry SupportEntry() => new("Support on Ko-fi ☕", () => model.LeavePanel(Cards.OpenTip));

    internal static SupportReceipt Receipt(int deliveries, int actions, DateTimeOffset? since)
    {
        List<(string Label, string Value)> lines = [("Notifications delivered", Format(deliveries))];
        if (actions > 0) lines.Add(("Actions taken", Format(actions)));
        lines.Add(("Price paid", "$0.00"));
        return new($"{Format(deliveries)} notifications{(since is { } date ? $" since {SupportReceipt.Date(date)}" : "")}.\nStraight to your PC. 🎯", lines,
            "NtfyBar is free, open source and made by one person. Tip the human behind the bell?",
            "I only ask after you handle a notification — at most 3× a year.");
    }

    private static string Format(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    internal long ActionsTaken => store.Number(Actions) ?? 0;

    private void Add(string key) => store.Set(key, Math.Min(int.MaxValue, (store.Number(key) ?? 0) + 1));

    private void TryCard()
    {
        calm.Stop();
        if (model.IsEnding || model.ShowsWindow || model.BusyWith is not null ||
            model.Engine.OverallStatus is { IsTerminal: true }) return;

        var now = DateTimeOffset.UtcNow;
        var recent = model.Engine.History.Items;
        if (recent.Any(item => item.Message.Message.PriorityValue >= 4 && item.Message.ReceivedAt > now.AddMinutes(-10)) ||
            recent.Count(item => item.Message.ReceivedAt > now.AddMinutes(-3)) > 1 ||
            Guide.IsShowing || Guide.QuietForSupport(now) || !DesktopQuiet.Read().Settled) return;

        var installed = store.Date(Installed);
        var delivered = (int)(store.Number(Deliveries) ?? 0);
        Cards.MaybeShow(new(now, installed, App.Version, delivered, delivered, Calm: true)
        {
            SupportUsesNeeded = 100,
        }, () => Receipt(delivered, (int)ActionsTaken, installed));
    }

    private void SendUsage() => _ = Usage.SendIfDueAsync(DateTimeOffset.UtcNow, store.Date(Installed));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        hourly.Stop();
        MakeWay();
        Guide.Dispose();
        updateWindow?.Dispose();
        updateHistory?.Dispose();
        Updater.Dispose();
        Usage.Stop();
    }
}
