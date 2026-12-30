using System.Text.Json;
using System.Windows;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;

namespace Pictures;

internal static class SettingsPictures
{
    public static IEnumerable<(string, Func<FrameworkElement>, double, double, string?)> Pages(Func<Action<AppConfig>?, AppModel> model)
    {
        yield return Picture("settings-topics", () => Show(model(Plans), "Topics"));
        yield return Picture("settings-topics-custom", () => Show(model(c =>
        {
            Plans(c);
            var t = c.Topics[0];
            t.Alerts["3"] = new(AlertShow.Both, 15);
            t.Alerts["2"] = new(AlertShow.Notification);
            t.Alerts["1"] = new(AlertShow.Nothing);
        }), "Topics", "When a message arrives"));
        yield return Picture("settings-general", () => Show(model(null), "General"));
        yield return Picture("settings-general-off", () => Show(model(c => c.PausedUntil = MuteTime.Always), "General", allowed: false));
        yield return Picture("settings-rules", () => Show(Rules(model(null)), "Rules"));
        yield return Picture("settings-rules-actions", () => Show(Rules(model(null)), "Rules", "Actions"));
    }

    private static (string, Func<FrameworkElement>, double, double, string?) Picture(string name, Func<FrameworkElement> make) =>
        (name, make, 940, 700, "NtfyBar Settings");

    private static FrameworkElement Show(AppModel model, string page, string group = "", bool allowed = true)
    {
        var window = new SettingsWindow(model, page, new PictureHost(model, allowed));
        var content = (PDSettings)window.Content;
        window.Content = null;
        if (group.Length > 0) content.Go(page, group);
        return content;
    }

    private static void Plans(AppConfig config)
    {
        var topic = config.Topics[0];
        var plan = new SettingsTopicPlan(topic);
        plan.SetGroup(false, new AlertBand(AlertShow.Both, 20));
        plan.UseImportant(4, new AlertBand(AlertShow.Both, 0, "SystemHand"));
    }

    private static AppModel Rules(AppModel model)
    {
        var builds = model.Engine.Config.Topics[2];
        model.Engine.UpdateRules(new RulesFile
        {
            Rules =
            [
                new Rule("Failed builds")
                {
                    TopicIds = [builds.Id], SkipTopicDefaults = true,
                    Conditions = [Step("builtin.priority", ("value", 4)), Step("builtin.titleContains", ("needle", "failed"))],
                    Actions = [Step("builtin.popup", ("timeoutSec", 0), ("buttonLabel", "Open build"), ("buttonURL", "https://ci.example/builds/{id}")),
                        Step("builtin.copy", ("what", "template"), ("template", "{title}: {message}"))],
                },
                new Rule("Open the backup report")
                {
                    TopicIds = [model.Engine.Config.Topics[3].Id], Enabled = false,
                    Conditions = [Step("builtin.hasTag", ("tag", "report"))], Actions = [Step("builtin.openClick")],
                },
            ],
        });
        return model;
    }

    private static RuleStep Step(string provider, params (string Key, object Value)[] parameters) =>
        new(provider, parameters.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)));

    private sealed class PictureHost(AppModel model, bool allowed) : ISettingsHost
    {
        public KitParts Kit => model.Kit;
        public bool CommandOnPath => true;
        public bool? NotificationsAllowed => allowed;
        public IReadOnlyDictionary<HotkeySlot, string> HotKeyProblems { get; } = new Dictionary<HotkeySlot, string>();
        public void SuspendTopicHotKeys(bool suspended) { }
        public Task<string> TestTopic(TopicConfig draft, int priority) => Task.FromResult("");
        public void PreviewPopup(PopupUrgency urgency) { }
    }
}
