using Microsoft.Toolkit.Uwp.Notifications;
using NtfyBar.Core;
using PadinaKit;

namespace NtfyBar.App;

/// <summary>Removes Windows registrations and remembers the autostart and Send To choices if there is app data.</summary>
internal static class Cleanup
{
    public static int Run()
    {
        var result = 0;
        foreach (var remove in new Action[] { () => RemoveAutostart(ConfigStore.DefaultDirectory, Shell.StartsWithWindows, Shell.SetAutostart),
            () => RemoveSendTo(ConfigStore.DefaultDirectory, Shell.SendToShortcut),
            KitParts.RemoveCommandPath, PluginAppContainer.RemoveAll, ToastNotificationManagerCompat.Uninstall })
        {
            try { remove(); }
            catch (Exception e) when (e is not OutOfMemoryException) { result = 1; }
        }
        return result;
    }

    internal static void RemoveAutostart(string dataFolder, bool wasOn, Action<bool> set)
    {
        if (wasOn && Directory.Exists(dataFolder))
            KitStore.For(KitParts.AppFor(dataFolder)).Set(Shell.AutostartKey, true);
        set(false);
    }

    internal static void RemoveSendTo(string dataFolder, string shortcut)
    {
        if (File.Exists(shortcut) && Directory.Exists(dataFolder))
            KitStore.For(KitParts.AppFor(dataFolder)).Set(Shell.SendToKey, true);
        File.Delete(shortcut);
    }
}
