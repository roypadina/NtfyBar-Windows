using NtfyBar.Core;

namespace NtfyBar.App;

internal sealed class PopupInteraction(PopupAction perform)
{
    private const string Failure = "Failed ✗";

    internal sealed record Result(bool Close = false, string? Label = null, bool Failed = false);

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

            return new(Label: button.Action is Core.PopupAction.Copy or Core.PopupAction.Attachment { CopyFile: true }
                ? "Copied ✓" : "Done ✓");
        }
        catch (Exception)
        {
            return new(Label: Failure, Failed: true);
        }
    }
}
