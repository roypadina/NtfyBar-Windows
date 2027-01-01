using System.Reflection;
using System.Windows;
using NtfyBar.App;
using PadinaKit;

namespace Pictures;

/// <summary>Draws kit views without creating their live windows or sending requests.</summary>
internal static class KitPictures
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly DateTimeOffset Today = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    internal static KitApp App(string folder) => new()
    {
        Name = "NtfyBar", Version = AppModel.Version, Slug = KitParts.Slug, Repo = new(KitParts.Repository),
        DataFolder = folder, UpdateFeed = new("https://updates.example/appcast.xml"), UpdateKey = Convert.ToBase64String(new byte[32]),
        FeedbackEndpoint = new("https://relay.invalid/"),
    };

    internal static FrameworkElement Guide(int index)
    {
        var pages = GuidePages.Tour;
        var assembly = typeof(GuidePage).Assembly;
        var label = assembly.GetType("PadinaKit.GuideLabel", throwOnError: true)!;
        var labels = Array.CreateInstance(label, pages.Count);
        for (var i = 0; i < pages.Count; i++)
            labels.SetValue(Activator.CreateInstance(label, Any, null, [null, null], null), i);
        var view = assembly.GetType("PadinaKit.GuideView", throwOnError: true)!;
        return (FrameworkElement)Activator.CreateInstance(view, Any, null,
            ["NtfyBar", pages, labels, index, false, (Action)(() => { }), (Action<string>)(_ => { }), null], null)!;
    }

    internal static FrameworkElement Report(AppModel model, FeedbackKind kind)
    {
        var report = model.Kit.Cards.Report;
        typeof(ReportWindow).GetField("kind", Any)!.SetValue(report, kind);
        return (FrameworkElement)typeof(ReportWindow).GetMethod("Form", Any)!.Invoke(report, [null, false])!;
    }

    internal static FrameworkElement Update(AppModel model) => Draw(typeof(UpdateWindow), "Content", model.Kit.Updater,
        new UpdateState(UpdateStatus.Available, "1.16.1", "Improved copying text and opening files."), (Action)(() => { }));

    internal static FrameworkElement UsageReport() => Draw(typeof(UsageSettings), "Body",
        """
        {
          "app": "ntfybar-windows",
          "install": "1FB2FE86-B6B2-4D59-86D0-7C59911F61A2",
          "version": "1.16.0",
          "settings": { "topics": "1-2" },
          "counts": { "alerts": 12 }
        }
        """, (Action)(() => { }));

    internal static FrameworkElement Feedback(AppModel model) =>
        Draw(typeof(ContactCards), "Feedback", model.Kit.App, (Action<FeedbackAnswer>)(_ => { }), 2);

    internal static FrameworkElement Support(AppModel model) => Draw(typeof(ContactCards), "Support",
        model.Kit.App, KitParts.Receipt(143, 18, Today.AddDays(-28)), (Action<SupportAnswer>)(_ => { }), Today);

    private static FrameworkElement Draw(Type type, string name, params object[] args) =>
        (FrameworkElement)type.GetMethods(Any).Single(method => method.IsStatic && method.Name == name &&
            method.GetParameters().Length == args.Length).Invoke(null, args)!;
}
