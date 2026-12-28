using System.Runtime.InteropServices;

namespace NtfyBar.App;

/// <summary>Windows' own sounds: the events of the user's sound scheme and the files in Windows' Media folder.</summary>
internal static class Sounds
{
    private const uint Async = 0x1, NoDefault = 0x2, Alias = 0x10000, FileName = 0x20000;
    private static readonly (string Name, string Title)[] Events =
        [("SystemHand", "Critical Stop"), ("SystemExclamation", "Exclamation"), ("SystemAsterisk", "Asterisk"), ("SystemNotification", "Notification")];
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

    /// <summary>What is stored, and what the user reads.</summary>
    public static IReadOnlyList<(string Name, string Title)> All { get; } =
        [.. Events, .. Files().Select(f => (Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(f)))];

    public static bool Exists(string name) => All.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns at once. A name this PC does not have plays nothing.</summary>
    public static void Play(string name)
    {
        if (!Exists(name)) return;
        if (Events.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) PlaySound(name, 0, Async | NoDefault | Alias);
        else PlaySound(Path.Combine(Folder, name + ".wav"), 0, Async | NoDefault | FileName);
    }

    private static IEnumerable<string> Files()
    {
        try { return Directory.EnumerateFiles(Folder, "*.wav").Order(StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string name, nint module, uint flags);
}
