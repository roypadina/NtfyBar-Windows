using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PadinaDesign;
using PadinaKit;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>Every page of Welcome has the usage switch on the screen, on every screen, without scrolling to it.</summary>
public class WelcomeRoomTests
{
    // 1920x1080 without the taskbar at 100, 125, 150 and 175 %.
    private static readonly (string Name, Rect Room)[] Screens =
        [("100", new(0, 0, 1920, 1032)), ("125", new(0, 0, 1536, 816)), ("150", new(0, 0, 1280, 672)), ("175", new(0, 0, 1097, 569))];

    [Theory]
    [InlineData(null, "Set Up Later")]
    [InlineData(2, "Done")]
    public void TheSwitchAndTheButtonsAreInView(int? topics, string button) => Run(() =>
    {
        foreach (var (screen, room) in Screens)
        {
            using var app = new AppFixture(topics: topics);
            var usage = new UsageData(KitParts.AppFor(app.Store.Directory) with { FeedbackEndpoint = new("https://relay.invalid/") },
                new KitStore(null), KitParts.Build, () => new(null, false, false));
            PDScreen.MadeUp = room;
            PDWindow? window = null;
            try
            {
                window = Welcome.Window(app.Model, usage);
                window.ShowActivated = false;
                window.Show();
                for (var i = 0; i < 3; i++)
                {
                    window.UpdateLayout();
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }
                var outer = (ScrollViewer)window.Content;
                Assert.True(outer.ScrollableHeight <= 0.5, $"{screen}: the whole window scrolls by {outer.ScrollableHeight}");
                foreach (var part in new FrameworkElement[] { Find<ToggleButton>(window, "Share anonymous usage data"), Find<ButtonBase>(window, button) })
                {
                    var at = part.TransformToAncestor(outer).TransformBounds(new Rect(part.RenderSize));
                    Assert.True(at.Top >= 0 && at.Bottom <= outer.ActualHeight + 0.5, $"{screen}: {part.GetType().Name} at {at} in {outer.ActualHeight}");
                }
            }
            finally
            {
                window?.Close();
                PDScreen.MadeUp = null;
            }
        }
    });
}
