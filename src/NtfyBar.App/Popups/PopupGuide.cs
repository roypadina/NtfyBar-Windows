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
        Text = "A popup floats above your windows without taking the focus and carries the message's own buttons; Stays keeps it until you dismiss it. Point at a small popup or click it to open it.",
        Picture = "An urgent popup from the Home topic with Open dashboard, Copy and Dismiss buttons.",
        Art = Art,
    };

    private static FrameworkElement Art()
    {
        var feed = new PopupFeed();
        feed.Add(PopupFixtures.Content(PopupUrgency.Urgent) with { Header = "Home" }, AlertStyle.Hairline);
        var card = PopupView.Picture(feed);
        var stage = PD.Box(new Viewbox
        {
            Child = card, Width = 430, StretchDirection = StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 44, 16, 0),
        }, PDColor.Hero, PDRadius.Group, stroke: PDColor.Stroke);
        stage.Height = 250;
        stage.Width = 512;
        return new Viewbox { Child = stage };
    }
}
