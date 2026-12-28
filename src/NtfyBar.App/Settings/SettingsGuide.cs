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
        Picture = "A topic's plan: notification and popup for 20 seconds, important messages stay with a sound.",
        Art = () => MessagePlansArt(),
    };

    public static GuidePage PopupStyle() => new()
    {
        Id = "popup-style", Introduced = "1.16.0", Title = "Choose how popups look",
        Text = "Min, low and default messages gather in one Thread of chat bubbles, grouped by topic. A high or urgent one pops up as a Hairline card. Several at once share one panel, a row each. Settings › General › Popup style changes each priority.",
        Picture = "An urgent Hairline card and the Popup style settings.",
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
        var edit = new TopicEdit(new TopicConfig());
        edit.Plan.SetGroup(false, new AlertBand(AlertShow.Both, 20));
        edit.Plan.UseImportant(4, new AlertBand(AlertShow.Popup, 0, "SystemHand"));
        var stack = V(8);
        void Draw()
        {
            stack.Children.Clear();
            foreach (var group in SettingsWindow.TopicPlanGroups(edit, () => { }, Draw, () => true))
                stack.Children.Add(group);
        }
        Draw();
        return Fit(stack, 500);
    }

    private static FrameworkElement PopupStyleArt()
    {
        var config = new AppConfig();
        var sample = PDPopup.MakeContent(new(new PDSign(PDRole.Fix, PDGlyph.Warning, 28), "Disk almost full")
        {
            Look = PDPopupLook.Hairline,
            Text = "Volume 1 is at 94%. The nightly snapshot may fail.",
            Role = PDRole.Fix,
            Pill = new("Urgent", PDGlyph.Warning, PDRole.Fix),
            Buttons = [new("Open dashboard"), new("Copy"), new("Dismiss")],
        });
        return Fit(V(8, sample, SettingsWindow.PopupStyles(() => config, set => { set(config); return ""; }, _ => { }, caption: false)), 500);
    }

    private static FrameworkElement PluginsArt() => Fit(V(8,
        new PDGroup("Plugins", new PDBlock(new PDSegments<string>("Show",
            [("Installed", "Installed"), ("Available", "Available"), ("Sources", "Sources")], "Available", _ => { })),
            new PDLine("Available", control: new PDButton("Refresh", () => { }, "Ask the marketplaces for their plugins", small: true))),
        new PDGroup("Time Window", "Match messages by time of day or day of the week.", null,
            new PDLine("1.0.0 · Official (NtfyBar-Plugins)", control: new PDButton("Install…", () => { }, "Download it and see what it asks for", small: true))),
        new PDGroup("Alert Card", "Show a popup card for an important message.", null,
            new PDLine("Bundled", control: new PDPill("Installed", PDGlyph.Check, PDRole.Done)))), 500);

    private static FrameworkElement Fit(FrameworkElement content, double width)
    {
        content.Width = width;
        return new Viewbox { Child = Box(content, PDColor.Window, PDRadius.Group, 10, 8, PDColor.Stroke), Margin = new Thickness(10) };
    }
}
