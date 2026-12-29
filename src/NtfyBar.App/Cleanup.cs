using Microsoft.Toolkit.Uwp.Notifications;

namespace NtfyBar.App;

/// <summary>Removes only entries registered outside the app's data folder.</summary>
internal static class Cleanup
{
    public static int Run()
    {
        var result = 0;
        foreach (var remove in new Action[] { () => Shell.SetAutostart(false), () => Shell.SetSendTo(false),
            PluginAppContainer.RemoveAll, ToastNotificationManagerCompat.Uninstall })
        {
            try { remove(); }
            catch (Exception e) when (e is not OutOfMemoryException) { result = 1; }
        }
        return result;
    }
}
