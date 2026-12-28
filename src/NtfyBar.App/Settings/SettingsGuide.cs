using System.Text.Json;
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
        Id = "rules", Introduced = "1.16.0", Title = "Rules do more",
        Text = "Settings › Rules holds exceptions: when a message matches, also or instead copy, open a link or run a command.",
        Picture = "A rule matches a priority and shows a notification instead of the topic's plan.",
        Art = () => RulesArt(),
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

    private static FrameworkElement RulesArt()
    {
        var registry = new ProviderRegistry();
        var config = new AppConfig();
        var rule = new Rule("Urgent build alerts")
        {
            SkipTopicDefaults = true,
            Conditions = [new RuleStep("builtin.priority", new() { ["op"] = JsonSerializer.SerializeToElement(">="), ["value"] = JsonSerializer.SerializeToElement(4) })],
            Actions = [new RuleStep("builtin.notify")],
        };
        return Fit(V(8, new PDGroup("", new PDField("Rule name", rule.Name, value => rule.Name = value)),
            SettingsWindow.RuleSteps("Conditions", ProviderKind.Condition, rule, registry, () => config, () => { }),
            SettingsWindow.RuleThen(rule, () => { }),
            SettingsWindow.RuleSteps("Actions", ProviderKind.Action, rule, registry, () => config, () => { })), 500);
    }

    private static FrameworkElement Fit(FrameworkElement content, double width)
    {
        content.Width = width;
        return new Viewbox { Child = Box(content, PDColor.Window, PDRadius.Group, 10, 8, PDColor.Stroke), Margin = new Thickness(10) };
    }
}
