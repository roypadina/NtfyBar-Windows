namespace NtfyBar.Core;

public static class UpdateActivity
{
    public static string? BusyWith(int sends, int downloads, bool draft, bool command = false)
    {
        List<string> reasons = [];
        if (sends > 0) reasons.Add("a send is in progress");
        if (downloads > 0) reasons.Add("a download is in progress");
        if (command) reasons.Add("a command is running");
        if (draft) reasons.Add("Publish has a draft");
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }
}
