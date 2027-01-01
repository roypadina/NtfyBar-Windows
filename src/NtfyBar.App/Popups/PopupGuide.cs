using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;

namespace NtfyBar.App;

internal static class PopupGuide
{
    internal static GuidePage Page() => new()
    {
        Id = "popup",
        Introduced = "1.16.0",
        Title = "Popups you can act on",
        Text = "Point at a small popup or click it to open it, and drag it to move it. Snooze brings an unread message back later. Use Copy for Agent to copy a prompt, or look under Snooze or More when space is tight.",
        Picture = "An urgent popup from the Home topic with Open dashboard, Copy, Snooze and Dismiss buttons.",
        Art = Art,
    };

    internal static FrameworkElement Sample() => Sample(snoozable: false);

    internal static FrameworkElement SnoozableSample() => Sample(snoozable: true);

    private static FrameworkElement Sample(bool snoozable)
    {
        var feed = new PopupFeed();
        feed.Add(PopupFixtures.Content(PopupUrgency.Urgent) with { Header = "Home" }, AlertStyle.Hairline);
        return PopupView.Picture(feed, snoozable: snoozable);
    }

    internal static FrameworkElement ThreadSample()
    {
        var feed = new PopupFeed();
        feed.Add(PopupFixtures.Message("Builds", "main deployed", "Build #482 went live.", 3), AlertStyle.Thread);
        feed.Add(PopupFixtures.Message("Builds", "Backup finished", "1,204 files, no errors.", 2), AlertStyle.Thread);
        return PopupView.Picture(feed);
    }

    private static FrameworkElement Art()
    {
        var stage = PD.Box(new Viewbox
        {
            Child = SnoozableSample(), Width = 430, StretchDirection = StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 44, 16, 0),
        }, PDColor.Hero, PDRadius.Group, stroke: PDColor.Stroke);
        stage.Height = 250;
        stage.Width = 512;
        return new Viewbox { Child = stage };
    }
}
