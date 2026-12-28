using Microsoft.Toolkit.Uwp.Notifications;
using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>A toast button: <paramref name="Action"/> + optional <paramref name="Value"/> come back in the activation arguments.</summary>
internal sealed record ToastButtonSpec(string Label, string Action, string? Value = null);
internal sealed record ToastNotice(string Title, string? Body, IEnumerable<ToastButtonSpec>? Buttons, string? Tag, bool Silent, string? Activation);

/// <summary>
/// Thin wrapper over the Community Toolkit compat API (works unpackaged: it registers an AUMID and a
/// COM activator for this exe under HKCU). Toasts fail silently for elevated processes.
/// </summary>
internal static class Toasts
{
    public const string ActionKey = "action";
    public const string ValueKey = "value";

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
    /// Up to 2 buttons (more are ignored). A toast with the same <paramref name="tag"/> replaces the
    /// previous one (multi-file bursts). <paramref name="silent"/> = no sound.
    /// </summary>
    public static bool Show(string title, string? body = null, IEnumerable<ToastButtonSpec>? buttons = null, string? tag = null, bool silent = false, string? activation = null)
    {
        try
        {
            var builder = new ToastContentBuilder().AddText(title);
            if (activation is not null) builder.AddArgument(ActionKey, activation);
            if (!string.IsNullOrEmpty(body)) builder.AddText(body);
            foreach (var b in (buttons ?? []).Take(2))
            {
                var button = new ToastButton().SetContent(b.Label).AddArgument(ActionKey, b.Action);
                if (b.Value is not null) button.AddArgument(ValueKey, b.Value);
                builder.AddButton(button);
            }
            if (silent) builder.AddAudio(new ToastAudio { Silent = true });
            builder.Show(toast =>
            {
                if (tag is null) return;
                toast.Tag = tag;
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
}
