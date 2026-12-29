namespace NtfyBar.Core;

public static class UpdateActivity
{
    public static string? BusyWith(int sends, int downloads, bool draft, bool command = false, bool settingsDraft = false,
        bool handlingMessage = false, bool welcomeSecret = false)
    {
        List<string> reasons = [];
        if (sends > 0) reasons.Add("a send is in progress");
        if (downloads > 0) reasons.Add("a download is in progress");
        if (handlingMessage) reasons.Add("a message is still being handled");
        if (command) reasons.Add("a command is running");
        if (draft) reasons.Add("Publish has a draft");
        if (settingsDraft) reasons.Add("Settings has unsaved edits");
        if (welcomeSecret) reasons.Add("Welcome has an unsaved sign-in");
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }
}
