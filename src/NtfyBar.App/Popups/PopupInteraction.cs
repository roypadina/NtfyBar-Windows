using NtfyBar.Core;

namespace NtfyBar.App;

internal sealed class PopupInteraction(PopupAction perform)
{
    internal static TimeSpan FeedbackTime(PopupContent.Button button) =>
        TimeSpan.FromSeconds(button.Action is Core.PopupAction.CopyForAgent ? 2 : 1.5);

    private const string Failure = "Failed ✗";

    internal sealed record Result(bool Close = false, string? Label = null, bool Failed = false);

    internal static bool CanRunFromList(PopupContent.Button button) =>
        button.Action is not (Core.PopupAction.Http or Core.PopupAction.Plugin);

    internal static bool CanRun(PopupContent.Button button) => button.Action switch
    {
        Core.PopupAction.Open open => SafeOpen.IsAllowed(open.Url),
        Core.PopupAction.Http http => http.Action.Action == "http" && SafeOpen.Url(http.Action.Url) is not null,
        _ => true,
    };

    internal async Task<Result> Run(PopupContent content, PopupContent.Button button)
    {
        if (content.IsPreview && button.Action is Core.PopupAction.Open) return new();
        if (!CanRun(button)) return new(Label: Failure, Failed: true);
        try
        {
            if (await perform(content, button) is { } problem)
                return new(Label: string.IsNullOrWhiteSpace(problem) ? Failure : problem, Failed: true);

            if (button.Action is Core.PopupAction.Plugin) return new();

            if (button.Clears || button.Action is Core.PopupAction.Dismiss or Core.PopupAction.ShowHistory)
                return new(Close: true);

            return new(Label: button.Action switch
            {
                Core.PopupAction.CopyForAgent => AppModel.AgentCopied,
                Core.PopupAction.Copy or Core.PopupAction.Attachment { CopyFile: true } => "Copied ✓",
                _ => "Done ✓",
            });
        }
        catch (Exception)
        {
            return new(Label: Failure, Failed: true);
        }
    }
}
