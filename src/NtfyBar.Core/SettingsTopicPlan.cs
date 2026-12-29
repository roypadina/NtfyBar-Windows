using System.Globalization;

namespace NtfyBar.Core;

/// <summary>The editor's selected shape can stay open even while its bands happen to be identical.</summary>
public sealed class SettingsTopicPlan(TopicConfig draft, TopicConfig.PlanShape? shape = null, int? threshold = null)
{
    public TopicConfig.PlanShape Shape { get; private set; } = shape ?? draft.Plan.Shape;
    public int Threshold { get; private set; } = threshold ?? draft.Plan.MinPriority ?? 6;

    public void UseCustom() => Shape = TopicConfig.PlanShape.Custom;

    public void UseSame()
    {
        Shape = TopicConfig.PlanShape.Same;
        Threshold = 6;
        SetGroup(false, draft.Band(3));
    }

    public void UseImportant(int threshold, AlertBand? important = null)
    {
        var normal = draft.Band(3);
        important ??= draft.Band(5);
        Shape = TopicConfig.PlanShape.Important;
        Threshold = threshold;
        SetGroup(false, normal);
        SetGroup(true, important);
    }

    public void SetGroup(bool important, AlertBand band)
    {
        foreach (var priority in TopicConfig.Priorities.Where(p => (p >= Threshold) == important))
            SetBand(priority, band);
    }

    public void SetBand(int priority, AlertBand band) =>
        draft.Alerts[priority.ToString(CultureInfo.InvariantCulture)] = band with { Extra = draft.Band(priority).Extra };

    public static HotkeyPlan Hotkeys(AppConfig config, TopicConfig draft)
    {
        // Check the draft last, so conflicts appear beside its own fields.
        var check = new AppConfig { Publish = config.Publish, Topics = [.. config.Topics.Where(t => t.Id != draft.Id), draft] };
        return new HotkeyPlan(check, includeDisabled: true);
    }
}
