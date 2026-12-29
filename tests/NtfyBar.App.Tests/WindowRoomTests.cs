using System.IO;
using System.Windows;
using PadinaDesign;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>No window is larger than the free part of its screen, and nothing in it is cut off there.</summary>
public class WindowRoomTests
{
    // Work areas without the taskbar: 1920x1080 at 100, 125, 150 and 200 %, and a small laptop at 100 and 125 %.
    private static readonly (string Name, Rect Room)[] Screens =
    [
        ("100", new(0, 0, 1920, 1032)), ("125", new(0, 0, 1536, 816)), ("150", new(0, 0, 1280, 672)), ("200", new(0, 0, 960, 492)),
        ("laptop", new(0, 0, 1366, 720)), ("laptop-125", new(0, 0, 1092.8, 566.4)),
    ];

    [Fact]
    public void EveryWindowWithAHeight() => Run(() =>
    {
        using var app = new AppFixture(topics: 2);
        foreach (var page in new[] { "General", "Topics", "Servers", "Rules", "Plugins", "About" })
            OnEveryScreen("settings-" + page.ToLowerInvariant(), () => new SettingsWindow(app.Model, page));
        OnEveryScreen("publish", () => new PublishWindow(app.Model));
        OnEveryScreen("history", () => new HistoryWindow(app.Model));
    });

    /// <summary>Opens it on every screen. At 150 % it is drawn too, as large as it came out there.</summary>
    private static void OnEveryScreen(string name, Func<Window> make, Action<Window>? close = null)
    {
        foreach (var (screen, room) in Screens)
        {
            PDScreen.MadeUp = room;
            try
            {
                var window = make();
                window.ShowActivated = false;
                window.Show();
                var problems = PDScreen.Unreachable(window);
                var (width, height, title) = (window.Width, window.Height, window.Title);
                (close ?? (w => w.Close()))(window);
                Assert.True(problems.Count == 0, $"{name} at {screen}: {string.Join("; ", problems)}");
                if (screen != "150" || window.Content is not FrameworkElement page) continue;
                window.Content = null;
                if (Environment.GetEnvironmentVariable("NTFYBAR_PICTURES") is not { Length: > 0 } folder) continue;
                Directory.CreateDirectory(folder);
                PDPicture.Save(page, Path.Combine(folder, $"room-150-{name}.png"), width, height, 1.5, title, rounded: true);
            }
            finally { PDScreen.MadeUp = null; }
        }
    }
}
