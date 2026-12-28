namespace NtfyBar.Core;

public static class UpdateActivity
{
    public static string? BusyWith(int sends, int downloads, bool draft)
    {
        List<string> reasons = [];
        if (sends > 0) reasons.Add("a send is in progress");
        if (downloads > 0) reasons.Add("a download is in progress");
        if (draft) reasons.Add("Publish has a draft");
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }
}
