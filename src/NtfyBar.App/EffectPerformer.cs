using System.IO;
using NtfyBar.Core;
using PadinaKit;
using static PadinaKit.NoticeWhat;
using PopupButtonAction = NtfyBar.Core.PopupAction;

namespace NtfyBar.App;

/// <summary>Performs the effects selected by Core on the app's dispatcher.</summary>
internal sealed class EffectPerformer(AppModel model, IPopups popups)
{
    private readonly FileBurst _burst = new(FileBurst.DefaultWindow);
    private int _burstNumber;
    private Guid? _fileTopic;
    private NoticeEntry? _files;
    private readonly Dictionary<Guid, (Guid? Burst, NoticeEntry Entry, bool PopupShown)> _floods = [];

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
                    Show(PopupContent.Flood(topicId, label, count) with { NoticeId = Flood(topicId).Id }, count: false);
                    break;
                case Effect.SummaryNotification(var topicId, var label, var count) when !preview:
                    Post(NotificationText.CatchUp(label, count), silent: true, AppModel.HistoryAction,
                        notice: AppModel.AppNotice("away", "Messages while away", topicId, count));
                    break;
                case Effect.FloodNotification(var topicId, var label) when !preview:
                    var flood = Flood(topicId);
                    if (Post(NotificationText.Flood(label), silent: true, AppModel.HistoryAction, notice: flood, recordNotice: false))
                        model.Engine.OwnNotices.Step(flood.Id, new(DateTimeOffset.UtcNow, Shown, NoticeWho.App, "banner"));
                    break;
                case Effect.Copy copy when !preview:
                    if (model.CopyAutomatically(copy.ArrivalOrder, () => model.CopyText(copy.Text)))
                        model.Record(copy.Source, Acted, NoticeWho.Rule, "copied");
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
                                if (model.CopyAutomatically(command.Message.ArrivalOrder, () => model.CopyText(text)))
                                    model.Record(command.Message, Acted, NoticeWho.Rule, "copied");
                            if (outcome.Notification is { } note && !model.AlertsMuted(command.Message.TopicId))
                                Post(note, Quiet(command.Message), AppModel.OutputAction, command.Message);
                        });
                    break;
                case Effect.OpenUrl open when !preview:
                    if (SafeOpen.Url(open.Url.OriginalString) is { } safe && model.Browse(safe.AbsoluteUri))
                        model.Record(open.Source, Acted, NoticeWho.Rule, "opened");
                    break;
                case Effect.Publish publish when !preview:
                    model.PublishEffect(publish);
                    break;
            }
        }
    }

    private static PopupContent Preview(PopupContent content) => content with
    {
        TopicId = null, MessageId = null, Plugin = null, NoticeId = null, IsPreview = true,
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
            () => model.PopupMessage(content) is { Read: false, Sent: false },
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

    private bool Post(NotificationText text, bool silent = false, string? activation = null, RecentItem? item = null,
        NoticeEntry? notice = null, bool recordNotice = true)
    {
        if (!model.CanPerformEffects || !model.PostToast(text.Title, Body(text),
            item is null ? null : Buttons(item, AppModel.OutputLinkAction, AppModel.OutputCopyAction),
            silent: silent, activation: activation, activationValue: item is null ? null : AppModel.ToastKey(item),
            notice: notice, recordNotice: recordNotice)) return false;
        model.Record(item, Joined, NoticeWho.Rule, "output");
        return true;
    }

    private NoticeEntry Flood(Guid topic)
    {
        var burst = model.Engine.Dispatcher.FloodId(topic);
        if (_floods.TryGetValue(topic, out var previous) && previous.Burst == burst) return previous.Entry;
        var entry = AppModel.AppNotice("flood", "Many messages at once", topic);
        _floods[topic] = (burst, entry, false);
        model.Engine.OwnNotices.Begin(entry);
        return entry;
    }

    internal void RecordOwnPopup(PopupContent content, Guid id, NoticeStep step)
    {
        if (step.What == Shown && content.TopicId is { } topic
            && _floods.TryGetValue(topic, out var flood) && flood.Entry.Id == id)
        {
            if (flood.PopupShown) step = step with { What = ShownAgain };
            _floods[topic] = (flood.Burst, flood.Entry, true);
        }
        model.Engine.OwnNotices.Step(id, step);
    }

    private static string Body(NotificationText text) =>
        string.Join("\n", new[] { text.Subtitle, text.Body }.Where(line => line.Length > 0));

    /// <summary><paramref name="item"/>: the message a click opens; null: the panel.</summary>
    private bool Deliver(string title, string? body, IEnumerable<ToastButtonSpec>? buttons, RecentItem? item, string? tag = null, bool silent = false, NoticeEntry? notice = null, bool recordNotice = true)
    {
        if (!model.CanPerformEffects || !model.PostToast(title, body, buttons, tag, silent,
            item is null && notice is null ? null : item is null ? AppModel.HistoryAction : AppModel.MessageAction,
            item is null ? null : AppModel.ToastKey(item), notice, recordNotice)) return false;
        model.Record(item, Shown, NoticeWho.App, "banner");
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
            var text = await model.FetchTextAsync(item, quiet: !notify);
            if (!model.CanPerformEffects) return;
            var textCopied = text is not null && after is { } gap && await model.WaitUntil(started.AddSeconds(gap))
                && model.CopyAutomatically(item.ArrivalOrder, () => model.CopyText(text));
            model.Record(item, Joined, NoticeWho.App, text is null ? "fileFailed" : textCopied ? "savedCopied" : "saved");
            return;
        }
        var path = await model.FetchFileAsync(item, quiet: !notify);
        if (!model.CanPerformEffects) return;
        if (path is null)
        {
            model.Record(item, Joined, NoticeWho.App, "fileFailed");
            return;
        }
        var copied = after is { } delay && await model.WaitUntil(started.AddSeconds(delay))
            && model.CopyAutomatically(item.ArrivalOrder, () => model.CopyFile(path, item.Message.Kind == ClipKind.Image));
        model.Record(item, Joined, NoticeWho.App, copied ? "savedCopied" : "saved");
        if (!notify || model.AlertsMuted(item.TopicId) || !model.CanPerformEffects) return;
        var count = _burst.Add(DateTimeOffset.UtcNow);
        if (count == 1)
        {
            _burstNumber++;
            _fileTopic = item.TopicId;
            _files = null;
        }
        else if (_fileTopic != item.TopicId) _fileTopic = null;
        var tag = $"files-{_burstNumber}";
        if (count == 1)
        {
            var title = NotificationText.Message(item, model.Label(item.Message)).Title;
            Deliver(title, $"{Path.GetFileName(path)} {(copied ? "saved and copied" : "saved")}",
                [new("Open", AppModel.OpenAction, path), new("Open folder", AppModel.RevealAction, path)], item, tag, Quiet(item, silent));
            return;
        }

        var first = _files is null;
        var entry = _files ?? AppModel.AppNotice("files", "Files saved", _fileTopic, count);
        var refs = new Dictionary<string, string>(entry.Refs);
        if (AppModel.FolderRef(Path.GetDirectoryName(path)) is { } folder) refs["folder"] = folder;
        if (_fileTopic is null) refs.Remove("topic");
        // Another topic or folder: a new entry takes the place of the old one, which goes only after the new one is saved.
        var changed = !first && !entry.Refs.OrderBy(pair => pair.Key).SequenceEqual(refs.OrderBy(pair => pair.Key));
        var updated = entry with { Id = changed ? Guid.NewGuid() : entry.Id, Refs = refs };
        if (!Deliver($"{count} files saved", copied ? "The last one is on the clipboard." : null,
            [new("Open folder", AppModel.RevealAction, path)], null, tag, Quiet(item, silent), updated, recordNotice: first)) return;
        _files = updated;
        if (first) return;
        var step = new NoticeStep(DateTimeOffset.UtcNow, Joined, NoticeWho.App, "saved");
        _ = model.Notices.Edit(history =>
        {
            if (!changed) history.StepNow(entry.Id, step);
            else if (history.LoadNow().Entries.FirstOrDefault(candidate => candidate.Id == entry.Id) is { } old)
            {
                history.Restore([old with { Id = updated.Id, Refs = updated.Refs, Steps = [.. old.Steps, step] }]);
                history.Remove(candidate => candidate.Id == old.Id);
            }
        });
    }
}
