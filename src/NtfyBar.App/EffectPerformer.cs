using NtfyBar.Core;
using PopupButtonAction = NtfyBar.Core.PopupAction;

namespace NtfyBar.App;

/// <summary>Performs the effects selected by Core on the app's dispatcher.</summary>
internal sealed class EffectPerformer(AppModel model, IPopups popups)
{
    private readonly FileBurst _burst = new(FileBurst.DefaultWindow);
    private int _burstNumber;

    public void Perform(IReadOnlyList<Effect> effects, bool preview = false)
    {
        if (!model.CanPerformEffects) return;
        var ownSound = effects.OfType<Effect.PlaySound>().Any(e => Sounds.Exists(e.Name));
        var downloads = effects.OfType<Effect.Attachment>().Select(e => e.Message.Key).ToHashSet();
        var savedNotices = effects.OfType<Effect.Notify>().Where(e => e.Message.Message.Kind is ClipKind.Image or ClipKind.File)
            .Select(e => e.Message.Key).Where(downloads.Contains).ToHashSet();
        foreach (var effect in effects)
        {
            switch (effect)
            {
                case Effect.Notify(var item, var label):
                    if (preview) Post(NotificationText.Message(item, label), Quiet(item, ownSound));
                    else if (!savedNotices.Contains(item.Key)) Notify(item, label, ownSound);
                    break;
                case Effect.Popup(var request):
                    var content = PopupContent.ForMessage(request);
                    Show(preview ? Preview(content) : content, count: !preview);
                    break;
                case Effect.PluginPopup(var pluginContent) plugin:
                    if (model.Engine.Plugins?.CanShow(pluginContent) == true && (preview || model.Engine.CanUsePopup(pluginContent)))
                        Show(preview ? Preview(pluginContent) : pluginContent, count: !preview);
                    else if (plugin.Fallback is { } fallback)
                    {
                        var ordinary = PopupContent.ForMessage(fallback);
                        Show(preview ? Preview(ordinary) : ordinary, count: !preview);
                    }
                    break;
                case Effect.PlaySound(var name):
                    model.PlaySound(name);
                    break;
                case Effect.SummaryPopup(var topicId, var label, var count) when !preview:
                    Show(PopupContent.Flood(topicId, label, count), count: false);
                    break;
                case Effect.SummaryNotification(_, var label, var count) when !preview:
                    Post(NotificationText.CatchUp(label, count), silent: true, AppModel.HistoryAction);
                    break;
                case Effect.FloodNotification(_, var label) when !preview:
                    Post(NotificationText.Flood(label), silent: true, AppModel.HistoryAction);
                    break;
                case Effect.Copy copy when !preview:
                    model.CopyAutomatically(copy.ArrivalOrder, () => model.CopyText(copy.Text));
                    break;
                case Effect.Attachment attachment when !preview:
                    var delivery = attachment.DeliveryId is not null ? attachment : attachment with
                    {
                        NotifyWhenSaved = savedNotices.Contains(attachment.Message.Key),
                        Silent = ownSound,
                    };
                    model.TrackDownload(model.Engine.PerformDeliveryAttachmentAsync(delivery,
                        () => Attachment(delivery.Message, delivery.CopyAfterSec, delivery.NotifyWhenSaved, delivery.Silent)));
                    break;
                case Effect.RunCommand command when !preview:
                    model.Engine.RunDeliveryCommand(command,
                        reason => Post(new($"Command failed · {command.Label}", reason)),
                        result =>
                        {
                            if (!model.CanPerformEffects || command.Output is null) return;
                            var outcome = command.Output.Result(result, command.Message, command.Label);
                            if (outcome.Copy is { } text)
                                model.CopyAutomatically(command.Message.ArrivalOrder, () => model.CopyText(text));
                            if (outcome.Notification is { } note && !model.AlertsMuted(command.Message.TopicId))
                                Post(note, Quiet(command.Message), AppModel.OutputAction, command.Message);
                        });
                    break;
                case Effect.OpenUrl(var url) when !preview:
                    if (SafeOpen.Url(url.OriginalString) is { } safe) Shell.Browse(safe.AbsoluteUri);
                    break;
                case Effect.Publish publish when !preview:
                    model.PublishEffect(publish);
                    break;
            }
        }
    }

    private static PopupContent Preview(PopupContent content) => content with
    {
        TopicId = null, MessageId = null, Plugin = null, IsPreview = true,
        Buttons = content.Buttons.Where(b => b.Action is not PopupButtonAction.CopyForAgent).Select(b => b.Action is PopupButtonAction.Open
            ? b : b with { Action = new PopupButtonAction.Dismiss(), Clears = true }).ToArray(),
    };

    public void Show(PopupContent content, bool count = false, bool reopening = false)
    {
        if (!model.CanPerformEffects) return;
        var config = model.Engine.Config;
        popups.Show(content, config.AlertStyleFor(content.Urgency), config.GroupRows, ReplayFor(content), reopening);
        if (count) model.Kit.Delivered();
    }

    internal PopupReplay? ReplayFor(PopupContent content)
    {
        if (content.IsPreview || content.TopicId is not { } topic || content.MessageId is not { } id) return null;
        return new(
            () => model.Engine.History.Find(topic, id) is { Read: false, Sent: false },
            () => model.CanPerformEffects && !model.AlertsMuted(topic) && model.Engine.CanUsePopup(content));
    }

    /// <summary>The app plays its own sound, or ntfy means none: min and low priority are silent.</summary>
    private static bool Quiet(RecentItem item, bool ownSound = false) => ownSound || item.Priority <= 2;

    private static List<ToastButtonSpec> Buttons(RecentItem item, string open, string copy)
    {
        List<ToastButtonSpec> buttons = [];
        var key = AppModel.ToastKey(item);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File || item.Link is not null) buttons.Add(new("Open", open, key));
        if (item.Message.Kind is ClipKind.Text or ClipKind.TextAttachment && (item.Body.Length > 0 || item.Title is { Length: > 0 })) buttons.Add(new("Copy", copy, key));
        return buttons;
    }

    private void Post(NotificationText text, bool silent = false, string? activation = null, RecentItem? item = null)
    {
        if (model.CanPerformEffects)
            model.PostToast(text.Title, Body(text), item is null ? null : Buttons(item, AppModel.OutputLinkAction, AppModel.OutputCopyAction), silent: silent, activation: activation, activationValue: item is null ? null : AppModel.ToastKey(item));
    }

    private static string Body(NotificationText text) =>
        string.Join("\n", new[] { text.Subtitle, text.Body }.Where(line => line.Length > 0));

    /// <summary><paramref name="item"/>: the message a click opens; null: the panel.</summary>
    private bool Deliver(string title, string? body, IEnumerable<ToastButtonSpec>? buttons, RecentItem? item, string? tag = null, bool silent = false)
    {
        if (!model.CanPerformEffects || !model.PostToast(title, body, buttons, tag, silent,
            item is null ? null : AppModel.MessageAction, item is null ? null : AppModel.ToastKey(item))) return false;
        if (model.NotificationsAllowed != false) model.Kit.Delivered();
        return true;
    }

    private void Notify(RecentItem item, string label, bool silent)
    {
        var note = NotificationText.Message(item, label);
        var key = AppModel.ToastKey(item);
        silent = Quiet(item, silent);
        if (item.Message.Kind is ClipKind.Image or ClipKind.File)
        {
            Deliver(note.Title, AppModel.AttachmentName(item), [new("Open", AppModel.FetchAction, key)], item, silent: silent);
            return;
        }
        if (item.Message.Kind == ClipKind.ExpiredAttachment)
        {
            Deliver(note.Title, $"{AppModel.AttachmentName(item)}: attachment expired on the server", null, item, silent: silent);
            return;
        }
        Deliver(note.Title, Body(note), Buttons(item, AppModel.LinkAction, AppModel.CopyAction), item, silent: silent);
    }

    private async Task Attachment(RecentItem item, double? after, bool notify, bool silent)
    {
        var started = DateTimeOffset.UtcNow;
        if (item.Message.Kind == ClipKind.TextAttachment)
        {
            if (await model.FetchTextAsync(item, quiet: !notify) is { } text && after is { } gap
                && await model.WaitUntil(started.AddSeconds(gap)))
                model.CopyAutomatically(item.ArrivalOrder, () => model.CopyText(text));
            return;
        }
        if (await model.FetchFileAsync(item, quiet: !notify) is not { } path || !model.CanPerformEffects) return;
        var copied = after is { } delay && await model.WaitUntil(started.AddSeconds(delay))
            && model.CopyAutomatically(item.ArrivalOrder, () => model.CopyFile(path, item.Message.Kind == ClipKind.Image));
        if (!notify || model.AlertsMuted(item.TopicId) || !model.CanPerformEffects) return;
        var count = _burst.Add(DateTimeOffset.UtcNow);
        if (count == 1) _burstNumber++;
        var tag = $"files-{_burstNumber}";
        if (count == 1)
        {
            var title = NotificationText.Message(item, model.Label(item.Message)).Title;
            Deliver(title, $"{Path.GetFileName(path)} {(copied ? "saved and copied" : "saved")}",
                [new("Open", AppModel.OpenAction, path), new("Open folder", AppModel.RevealAction, path)], item, tag, Quiet(item, silent));
        }
        else
            Deliver($"{count} files saved", copied ? "The last one is on the clipboard." : null,
                [new("Open folder", AppModel.RevealAction, path)], null, tag, Quiet(item, silent));
    }
}
