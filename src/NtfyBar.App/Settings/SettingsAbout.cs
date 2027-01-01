using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed partial class SettingsWindow
{
    // ---- About ----

    private UIElement About()
    {
        var kit = _host?.Kit;
        var middle = V(6,
            new Image { Source = PDLook.AppIcon, Width = 72, Height = 72 }.Margin(0, 0, 0, 6),
            Text("NtfyBar", PDFont.Sentence).Heading(2),
            Text($"Version {AppModel.Version} · Beta", PDFont.Body, PDColor.SecondaryInk),
            Text("Shows ntfy push messages on this PC, as a notification or a popup that stays until you act.", PDFont.Body, PDColor.SecondaryInk, wrap: true),
            kit is null ? null : UpdateButton(kit).Margin(0, 12, 0, 0),
            kit is null ? null : KitButtons([new("Welcome…", _host!.ShowWelcome), .. kit.GuideEntries()]),
            kit is null ? null : KitButtons(kit.ReportEntries()),
            KitButtons([new("GitHub", () => Shell.Browse(KitParts.Repository)), .. kit is null ? [] : new[] { kit.SupportEntry() }]));
        foreach (FrameworkElement e in middle.Children)
        {
            e.HorizontalAlignment = HorizontalAlignment.Center;
            if (e is TextBlock t) t.TextAlignment = TextAlignment.Center;
        }
        middle.Margin = new Thickness(24, 28, 24, 28);
        var small = Text("© Roy Padina · MIT License · An independent app, not made by ntfy.", PDFont.Small, PDColor.SecondaryInk);
        small.HorizontalAlignment = HorizontalAlignment.Center;
        return new PDPane(new PDGroup("", middle), small);
    }
    private static PDButton UpdateButton(KitParts kit)
    {
        var entry = kit.UpdateEntry();
        var button = new PDButton(entry.Title, () => kit.UpdateEntry().Run?.Invoke(), "Look for a newer version")
        {
            IsEnabled = entry.Enabled,
        };
        void Refresh(UpdateState _)
        {
            var current = kit.UpdateEntry();
            button.Label(current.Title);
            button.Named(current.Title);
            button.IsEnabled = current.Enabled;
        }
        button.Loaded += (_, _) =>
        {
            kit.Updater.Changed += Refresh;
            Refresh(kit.Updater.State);
        };
        button.Unloaded += (_, _) => kit.Updater.Changed -= Refresh;
        return button;
    }

    private static PDFlow KitButtons(IEnumerable<PDMenuEntry> entries) =>
        new(8, entries.Select(entry => new PDButton(entry.Title, () => entry.Run?.Invoke(), entry.Title) { IsEnabled = entry.Enabled }).ToArray());

}
