using Microsoft.Toolkit.Uwp.Notifications;
using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>A toast button: <paramref name="Action"/> + optional <paramref name="Value"/> come back in the activation arguments.</summary>
internal sealed record ToastButtonSpec(string Label, string Action, string? Value = null);
internal sealed record ToastNotice(string Title, string? Body, IEnumerable<ToastButtonSpec>? Buttons, string? Tag, bool Silent, string? Activation, string? ActivationValue = null, Guid? NoticeId = null);

/// <summary>
/// Thin wrapper over the Community Toolkit compat API (works unpackaged: it registers an AUMID and a
/// COM activator for this exe under HKCU). Toasts fail silently for elevated processes.
/// </summary>
internal static class Toasts
{
    public const string ActionKey = "action";
    public const string ValueKey = "value", NoticeKey = "notice";

    private static ILog _log = NullLog.Instance;

    internal static void UseLog(ILog log) => _log = log;

    /// <summary>Start the COM listener before loading settings. The callback can run on any thread.</summary>
    public static void Listen(Action<string> onActivated) => Task.Run(() =>
    {
        // The secondary process may be waiting for COM before it has a WPF message loop.
        try { ToastNotificationManagerCompat.OnActivated += e => onActivated(e.Argument ?? ""); }
        catch (Exception e) { _log.Warn($"notifications unavailable: {e.GetType().Name}"); }
    }).GetAwaiter().GetResult();

    /// <summary>What Windows' own settings say about our notifications; null when it cannot tell.</summary>
    public static bool? Allowed
    {
        get
        {
            try
            {
                return ToastNotificationManagerCompat.CreateToastNotifier().Setting == Windows.UI.Notifications.NotificationSetting.Enabled;
            }
            catch (Exception e)
            {
                _log.Warn($"notification setting unknown: {e.GetType().Name}");
                return null;
            }
        }
    }

    /// <summary>
    /// A toast with the same tag replaces the previous one (multi-file bursts).
    /// </summary>
    public static bool Show(ToastNotice notice)
    {
        try
        {
            Build(notice).Show(toast =>
            {
                if (notice.Tag is null) return;
                toast.Tag = notice.Tag;
                toast.Group = "ntfybar";
            });
            return true;
        }
        catch (Exception e)
        {
            // Notifications disabled, no AUMID yet, elevated process …: never crash the tray for a toast.
            _log.Error($"toast failed: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>Up to 2 buttons (more are ignored).</summary>
    internal static ToastContentBuilder Build(ToastNotice notice)
    {
        var builder = new ToastContentBuilder().AddText(notice.Title);
        if (notice.Activation is not null) builder.AddArgument(ActionKey, notice.Activation);
        if (notice.NoticeId is { } id) builder.AddArgument(NoticeKey, id.ToString("D"));
        if (notice.ActivationValue is not null) builder.AddArgument(ValueKey, notice.ActivationValue);
        if (!string.IsNullOrEmpty(notice.Body)) builder.AddText(notice.Body);
        foreach (var b in (notice.Buttons ?? []).Take(2))
        {
            var button = new ToastButton().SetContent(b.Label).AddArgument(ActionKey, b.Action);
            if (notice.NoticeId is { } buttonId) button.AddArgument(NoticeKey, buttonId.ToString("D"));
            if (b.Value is not null) button.AddArgument(ValueKey, b.Value);
            builder.AddButton(button);
        }
        if (notice.Silent) builder.AddAudio(new ToastAudio { Silent = true });
        return builder;
    }
}
