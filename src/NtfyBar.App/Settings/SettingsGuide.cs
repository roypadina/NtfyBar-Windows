using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal static class SettingsGuide
{
    public static GuidePage MessagePlans() => new()
    {
        Id = "plan", Introduced = "1.16.0", Title = "Choose what each message does",
        Text = "Under When a message arrives, Show picks a Windows notification, NtfyBar's popup, both or nothing, then how long the popup stays and its sound. Handle important messages differently gives priority 4 and 5 their own plan.",
        Picture = "A topic's plan: notification and popup for 20 seconds, with a popup that stays for important messages.",
        Art = () => MessagePlansArt(),
    };

    public static GuidePage PopupStyle() => new()
    {
        Id = "popup-style", Introduced = "1.16.0", Title = "Choose how popups look",
        Text = "Min, low and default messages gather in one Thread of chat bubbles, grouped by topic; a high or urgent one pops up as a Hairline card. Several at once share one panel, a row each. Settings › General › Popup style changes each priority.",
        Picture = "An urgent Hairline card above a Thread with two messages.",
        Art = () => PopupStyleArt(),
    };

    public static GuidePage Rules() => new()
    {
        Id = "rules-plugins", Introduced = "1.16.0", Title = "Rules and plugins do more",
        Text = "Settings › Rules holds exceptions: when a message matches, also or instead copy, open a link or run a command. Settings › Plugins › Available lists plugins from the marketplace after you click Refresh.",
        Picture = "Settings, Plugins, Available: one plugin to install and one bundled with NtfyBar.",
        Art = PluginsArt,
    };

    private static FrameworkElement MessagePlansArt()
    {
        return Fit(V(9,
            new PDGroup("When a message arrives",
                Choice("Show", "Notification and popup"),
                Choice("Close the popup after", "20 s"),
                new PDToggle("Handle important messages differently", true, _ => { })),
            new PDGroup("Important messages",
                Choice("Priority", "High and urgent (4–5)"),
                Choice("Show", "NtfyBar's popup"),
                Choice("Close the popup after", "Stays"))), 500);
    }

    private static FrameworkElement PopupStyleArt() =>
        new Viewbox
        {
            Child = V(5, Text("High and urgent · Hairline", PDFont.SmallStrong), PopupGuide.Sample(),
                Text("Min, low and default · Thread", PDFont.SmallStrong).Margin(0, 4), PopupGuide.ThreadSample()),
            Margin = new Thickness(10),
        };

    private static FrameworkElement PluginsArt() => Fit(V(8,
        new PDGroup("Plugins", new PDBlock(new PDSegments<string>("Show",
            [("Installed", "Installed"), ("Available", "Available"), ("Sources", "Sources")], "Available", _ => { })),
            new PDLine("Available", control: new PDButton("Refresh", () => { }, "Ask the marketplaces for their plugins", small: true))),
        new PDGroup("Time Window", "Match messages by time of day or day of the week.", null,
            new PDLine("1.0.0 · Official (NtfyBar-Plugins)", control: new PDButton("Install…", () => { }, "Download it and see what it asks for", small: true))),
        new PDGroup("Alert Card", "Show a popup card for an important message.", null,
            new PDLine("Bundled", control: new PDPill("Installed", PDGlyph.Check, PDRole.Done)))), 500);

    private static PDBlock Choice(string title, string value)
    {
        var picker = new ComboBox { Height = 26, Items = { new ComboBoxItem { Content = value } }, SelectedIndex = 0 };
        return new PDBlock(Fill(Text(title, PDFont.BodyStrong), right: picker)) { Padding = new Thickness(12, 2, 12, 2) };
    }

    private static FrameworkElement Fit(FrameworkElement content, double width)
    {
        content.Width = width;
        return new Viewbox { Child = Box(content, PDColor.Window, PDRadius.Group, 10, 8, PDColor.Stroke), Margin = new Thickness(10) };
    }
}
