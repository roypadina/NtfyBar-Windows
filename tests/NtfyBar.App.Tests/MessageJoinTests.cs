using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Xml.Linq;
using Microsoft.Toolkit.Uwp.Notifications;
using NtfyBar.Core;
using PadinaDesign;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public class MessageJoinTests
{
    [Fact]
    public void EffectsUseThePlanSoundAndSendActionsToTheSameHistoryKey() => Run(() =>
    {
        using var app = new AppFixture();
        var item = Item(app.Config.Topics[0], "same-id", 1, 5);
        var other = Item(app.Config.Topics[1], "same-id", 0, 3);
        app.Model.Engine.History.Load([other, item]);
        var performer = new EffectPerformer(app.Model, app.Popups);
        performer.Perform([
            new Effect.Notify(item, "Workshop"),
            new Effect.PlaySound("SystemHand"),
            new Effect.Popup(new(item, "Workshop", new PopupSettings())),
            new Effect.Copy("That worked"),
        ]);

        Assert.Equal(["SystemHand"], app.Sounds);
        Assert.Equal(["That worked"], app.Clipboard);
        var toast = Assert.Single(app.Toasts);
        Assert.True(toast.Silent);
        var copy = Assert.Single(toast.Buttons!, b => b.Label == "Copy");
        Assert.Equal(AppModel.ToastKey(item), copy.Value);
        app.Model.ActivateToast($"action=copy;value={copy.Value}");
        Assert.Equal(["That worked", item.Body], app.Clipboard);
        Assert.True(item.Read);
        Assert.False(other.Read);
        var popup = Assert.Single(app.Popups.Visible).Value;
        Assert.Equal(AlertStyle.Hairline, popup.Style);

        performer.Perform([new Effect.Notify(other, "Garden"), new Effect.SummaryNotification(other.TopicId, "Garden", 3), new Effect.FloodNotification(other.TopicId, "Garden")]);
        Assert.False(app.Toasts[1].Silent);
        Assert.Equal("3 messages while away · Garden", app.Toasts[2].Title);
        Assert.All(app.Toasts.Skip(2), notice => Assert.Equal((AppModel.HistoryAction, true), (notice.Activation, notice.Silent)));
        Assert.Equal(4, app.Toasts.Count);
    });

    [Fact]
    public void CopyForAgentFollowsTheCopyItemsAndLeavesAReceivedMessageAlone() => Run(() =>
    {
        using var app = new AppFixture();
        var topic = app.Config.Topics[0];
        var plain = Item(topic, "received", 1, 4);
        var received = new RecentItem(plain.Message with
        {
            Message = plain.Ntfy with { Title = "Build failed", Click = "https://builds.example/run/42" },
        });
        var sent = new RecentItem(plain.Message with
        {
            Message = plain.Ntfy with { Id = "sent" }, Handling = Handling.OwnEcho,
        });
        app.Model.Engine.History.Load([sent, received]);

        var performer = new EffectPerformer(app.Model, app.Popups);
        performer.Perform([new Effect.Notify(received, "Workshop"), new Effect.Popup(new(received, "Workshop", new()))]);
        Assert.DoesNotContain(Assert.Single(app.Toasts).Buttons!, b => b.Label == MessageAgentPrompt.Label);
        var popup = Assert.Single(app.Popups.Visible).Value.Content;
        var button = Assert.Single(popup.Buttons, b => b.Action is Core.PopupAction.CopyForAgent);
        Assert.Same(button, popup.Buttons[^2]);
        Assert.IsType<Core.PopupAction.Dismiss>(popup.Buttons[^1].Action);
        Assert.False(button.Clears);
        Assert.Equal(PopupButtonStyle.Default, button.Style);
        var unread = app.Model.Engine.UnreadCount;
        var order = app.Model.Engine.ClipboardOrder;
        var actions = app.Model.Kit.ActionsTaken;

        var interaction = new PopupInteraction(app.Model.PerformPopup);
        var result = interaction.Run(popup, button).GetAwaiter().GetResult();
        Assert.Equal(new PopupInteraction.Result(Label: "Copied"), result);
        Assert.Equal(TimeSpan.FromSeconds(2), PopupInteraction.FeedbackTime(button));
        var prompt = Assert.Single(app.Clipboard);
        Assert.Contains("Title, quoted from the message: \"Build failed\"", prompt);
        Assert.DoesNotContain("/run/42", prompt);
        Assert.Single(app.Toasts);

        foreach (var inPanel in new[] { true, false })
        {
            var entries = Menu(received, inPanel);
            Assert.Equal(["Copy Message", "Copy Title", "Copy Link", MessageAgentPrompt.Label],
                entries.SkipWhile(e => e?.Title != "Copy Message").Take(4).Select(e => e!.Title));
            var entry = Assert.Single(entries, e => e?.Title == MessageAgentPrompt.Label)!;
            Assert.Equal(PDGlyph.Copy, entry.Glyph);
            Assert.DoesNotContain(Menu(sent, inPanel), e => e?.Title == MessageAgentPrompt.Label);
        }

        var recent = Assert.Single(app.Model.TrayMenu(), e => e?.Title == "Recent")!.Items!;
        var recentReceived = Assert.Single(recent, e => e!.Title.EndsWith("Build failed", StringComparison.Ordinal))!.Items!;
        Assert.Equal(["Copy", MessageAgentPrompt.Label, "Open"], recentReceived.Select(e => e!.Title));
        Assert.Equal(["Copy", "Open"], Assert.Single(recent, e => e!.Title.StartsWith("Sent", StringComparison.Ordinal))!.Items!.Select(e => e!.Title));
        recentReceived[1]!.Run!();
        Assert.Equal([prompt, prompt], app.Clipboard);
        var copied = Assert.Single(Menu(received, true), e => e?.Title == "Copied")!;
        Assert.Equal(PDGlyph.Check, copied.Glyph);
        Assert.Equal("Copied. Paste it into an agent's session.", app.Toasts[^1].Title);

        Assert.False(received.Read);
        Assert.Equal(unread, app.Model.Engine.UnreadCount);
        Assert.Equal(order, app.Model.Engine.ClipboardOrder);
        Assert.Equal(actions, app.Model.Kit.ActionsTaken);
        Assert.Same(popup, Assert.Single(app.Popups.Visible).Value.Content);
        Assert.DoesNotContain(PopupContent.ForMessage(new(sent, "Workshop", new())).Buttons, b => b.Action is Core.PopupAction.CopyForAgent);
        Assert.DoesNotContain(PopupContent.Flood(topic.Id, "Workshop", 5).Buttons, b => b.Action is Core.PopupAction.CopyForAgent);

        performer.Perform([new Effect.Popup(new(received, "Workshop", new()))], preview: true);
        var preview = Assert.Single(app.Popups.Visible).Value.Content;
        Assert.True(preview.IsPreview);
        Assert.DoesNotContain(preview.Buttons, b => b.Id == button.Id);

        IEnumerable<PDMenuEntry?> Menu(RecentItem item, bool inPanel) => app.Model.MessageMenu(item, new(), inPanel,
            () => Assert.Fail("Ordinary copy was invoked"), () => Assert.Fail("Delete was invoked"));
    });

    /// <summary>As on the Mac: the message is read, and its link opens, else its popup.</summary>
    [Theory]
    [InlineData("https://status.example/42", true)]
    [InlineData(null, false)]
    [InlineData("calc.exe", false)]
    public void AClickOnANotificationOpensTheMessagesLinkOrItsPopup(string? click, bool opensLink) => Run(() =>
    {
        using var app = new AppFixture();
        var plain = Item(app.Config.Topics[0], "clicked", 1);
        var item = new RecentItem(plain.Message with { Message = plain.Ntfy with { Click = click, Actions = [new("view", "Docs", "https://docs.example", null)] } });
        app.Model.Engine.History.Load([item]);
        new EffectPerformer(app.Model, app.Popups).Perform([new Effect.Notify(item, "Workshop")]);

        app.Model.ActivateToast(Clicked(Assert.Single(app.Toasts)));
        Assert.True(item.Read);
        Assert.Equal(1, app.Model.Kit.ActionsTaken);
        Assert.Equal(opensLink ? [click!] : [], app.Browsed);
        if (opensLink) Assert.Empty(app.Popups.Visible);
        else Assert.Equal((item.TopicId, item.Id), (Assert.Single(app.Popups.Visible).Value.Content.TopicId, app.Popups.Visible.Values.Single().Content.MessageId));

        app.Model.Engine.Delete(item);
        app.Model.ActivateToast(Clicked(app.Toasts[0]));
        Assert.Equal("That message is gone", app.Toasts[1].Title);
    });

    [Fact]
    public void ACommandsResultFollowsItsMessage() => Run(() =>
    {
        var command = new FakeCommand();
        var settings = new CommandSettings("an invented command");
        using var app = new AppFixture(configure: c => c.Topics[0].Command = settings, commandRunner: command);
        const string link = "https://status.example/7";
        var plain = Item(app.Config.Topics[0], "asked", 1, 2);
        var item = new RecentItem(plain.Message with { Message = plain.Ntfy with { Click = link } });
        app.Model.Engine.History.Load([item]);
        new EffectPerformer(app.Model, app.Popups).Perform([new Effect.RunCommand(settings, item, "Workshop", new(Title: "Result", Body: "{output}"))]);
        command.Result.SetResult(new(0, false, "4921", ""));
        Until(() => app.Toasts.Count == 1, "the command's result");
        var toast = app.Toasts[0];
        Assert.Equal(("Result", "4921", true, AppModel.OutputAction), (toast.Title, toast.Body, toast.Silent, toast.Activation));
        Assert.Equal(["Open", "Copy"], toast.Buttons!.Select(b => b.Label));
        foreach (var button in toast.Buttons!) app.Model.ActivateToast($"action={button.Action};value={button.Value}");
        Assert.Equal([item.Body], app.Clipboard);
        Assert.Equal([link], app.Browsed);
        Assert.True(item.Read);
        app.Model.ActivateToast(Clicked(toast));
        Assert.Equal([link, link], app.Browsed);
        Assert.Equal(0, app.Model.Kit.ActionsTaken);
    });

    /// <summary>What Windows hands back for a click on the notification itself.</summary>
    private static string Clicked(ToastNotice notice) => $"action={notice.Activation};value={notice.ActivationValue}";

    /// <summary>A button keeps its own action beside the one of the notification.</summary>
    [Fact]
    public void ANotificationAndItsButtonsCarryTheirOwnActions()
    {
        var xml = XDocument.Parse(Toasts.Build(new("Title", "Body", [new("Copy", "copy", "one"), new("Settings", "settings")], null, true, "message", "two")).GetToastContent().GetContent());
        Assert.Equal(("message", "two"), Read(xml.Root!.Attribute("launch")!));
        var buttons = xml.Descendants("action").Select(e => Read(e.Attribute("arguments")!)).ToArray();
        Assert.Equal(("copy", "one"), buttons[0]);
        Assert.Equal("settings", buttons[1].Action);
        Assert.Equal("true", xml.Descendants("audio").Single().Attribute("silent")!.Value);

        static (string Action, string Value) Read(XAttribute arguments)
        {
            var parsed = ToastArguments.Parse(arguments.Value);
            return (parsed[Toasts.ActionKey], parsed.TryGetValue(Toasts.ValueKey, out var value) ? value : "");
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    public void LowAndMinPriorityMakeNoSound(int priority, bool silent) => Run(() =>
    {
        using var app = new AppFixture();
        var item = Item(app.Config.Topics[0], "text", 1, priority);
        var now = DateTimeOffset.UtcNow;
        var file = new RecentItem(item.Message with
        {
            Kind = ClipKind.File,
            Message = item.Ntfy with { Id = "file", Attachment = new("notes.pdf", "https://relay.example/file/notes", "application/pdf", 18, now.AddHours(1).ToUnixTimeSeconds()) },
        });
        app.Model.Engine.History.Load([item, file]);
        new EffectPerformer(app.Model, app.Popups).Perform([new Effect.Notify(item, "Workshop"), new Effect.Notify(file, "Workshop"), new Effect.Attachment(file, null)]);
        Until(() => app.Toasts.Count == 2, "the file to save");
        app.Model.TestTopic(app.Config.Topics[0].Copy(), priority);
        Assert.Equal([silent, silent, silent], app.Toasts.Select(t => t.Silent));
        Assert.Equal([AppModel.ToastKey(item), AppModel.ToastKey(file), null], app.Toasts.Select(t => t.ActivationValue));
    });

    [Fact]
    public void LocalTopicTestOnlyPreviewsAlertsAndSound() => Run(() =>
    {
        using var app = new AppFixture();
        var draft = app.Config.Topics[0].Copy();
        draft.Alerts["5"] = new(AlertShow.Both, 0, "SystemHand");
        draft.CopyToClipboard = true;
        draft.DownloadAttachments = true;
        draft.Command = new("throw 'a preview must never run this'");
        app.Model.TestTopic(draft, 5);
        var popup = Assert.Single(app.Popups.Visible).Value.Content;
        Assert.Null(popup.TopicId);
        Assert.All(popup.Buttons, button => Assert.IsType<NtfyBar.Core.PopupAction.Dismiss>(button.Action));
        Assert.True(Assert.Single(app.Toasts).Silent);
        Assert.Equal(["SystemHand"], app.Sounds);
        Assert.Empty(app.Clipboard);
        Assert.Empty(app.Sent);
        Assert.Empty(app.Model.Engine.History.Items);
        Assert.False(app.Model.Engine.Commands.IsRunning);
    });

    [Fact]
    public void FileBurstsCountAndLongTextCopiesAsText() => Run(() =>
    {
        using var app = new AppFixture();
        var topic = app.Config.Topics[0];
        var first = FileItem("first", ClipKind.File, "first.pdf");
        var second = FileItem("second", ClipKind.File, "second.pdf");
        var text = FileItem("long", ClipKind.TextAttachment, "clip.txt");
        app.Model.Engine.History.Load([text, second, first]);
        var performer = new EffectPerformer(app.Model, app.Popups);
        performer.Perform([new Effect.Notify(first, "Workshop"), new Effect.Attachment(first, null)]);
        Until(() => app.Toasts.Count == 1, "the first file to save");
        performer.Perform([new Effect.Notify(second, "Workshop"), new Effect.Attachment(second, null)]);
        performer.Perform([new Effect.Attachment(text, 0)]);
        Until(() => app.Toasts.Count == 2 && app.Clipboard.Count == 1, "files to save and the long message to be copied");
        Assert.Equal("2 files saved", app.Toasts[1].Title);
        Assert.Equal(app.Toasts[0].Tag, app.Toasts[1].Tag);
        Assert.Equal((AppModel.MessageAction, null), (app.Toasts[0].Activation, app.Toasts[1].Activation));
        Assert.EndsWith("first.pdf", first.Path);
        Assert.EndsWith("second.pdf", second.Path);
        Assert.Null(text.Path);
        Assert.Equal(text.Text, Assert.Single(app.Clipboard));

        RecentItem FileItem(string id, ClipKind kind, string name)
        {
            var now = DateTimeOffset.UtcNow;
            var message = new NtfyMessage
            {
                Id = id, Topic = topic.Topic, Event = "message", Time = now.ToUnixTimeSeconds(),
                Attachment = new(name, $"https://relay.example/file/{id}", "text/plain", 18, now.AddHours(1).ToUnixTimeSeconds()),
            };
            return new(new(topic.ServerId, topic, message, kind, Handling.Live, false, now));
        }
    });

    [Fact]
    public void PanelPagesAndOlderReadUseDurableHistoryAndExcludeHiddenTopics() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Topics[1].InPanel = false);
        var topic = app.Config.Topics[0];
        var visible = Enumerable.Range(0, 120).Select(n => Item(topic, $"message-{n:000}", n)).ToArray();
        var hidden = Item(app.Config.Topics[1], "hidden", 1);
        app.Model.Engine.History.Load([.. visible, hidden]);
        var panel = new RecentPanel(app.Model);
        using var view = new HiddenView(panel, RecentPanel.Width0, 430);
        Assert.Equal(50, Parts<PDRow>(panel).Count());
        panel.LoadMore();
        Assert.Equal(100, Parts<PDRow>(panel).Count());
        panel.LoadMore();
        Assert.Equal(120, Parts<PDRow>(panel).Count());
        Assert.DoesNotContain("hidden", Words(panel));

        var first = Parts<PDRow>(panel).First();
        var menu = first.Menu!().OfType<PDMenuEntry>().ToArray();
        Assert.Contains(menu, e => e.Title == "Show Its Popup Again");
        Assert.Contains(menu, e => e.Title == "Show in History");
        ChooseMenu(menu, "Mark Older as Read");
        Assert.Single(visible, item => !item.Read);
        Assert.False(hidden.Read);
        Click(panel, "Undo");
        Assert.All(visible, item => Assert.False(item.Read));
    });

    [Fact]
    public void HistoryRevealsAnOlderRowAndClearUsesTheTopicEvenWithASearch() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Topics[1].InPanel = false);
        var topic = app.Config.Topics[0];
        var messages = Enumerable.Range(0, 221).Select(n => Item(topic, $"item-{n:000}", n)).ToArray();
        var hidden = Item(app.Config.Topics[1], "hidden", 1);
        app.Model.Engine.History.Load([.. messages, hidden]);
        var history = new HistoryView(app.Model);
        using var view = new HiddenView(history, HistoryWindow.Width0, HistoryWindow.Height0);
        Assert.Equal(200, Parts<PDRow>(history).Count());
        Click(history, "Load More");
        Assert.Equal(222, Parts<PDRow>(history).Count());
        history.Reveal(messages[^1]);
        Pump();
        var selected = Assert.Single(Parts<PDRow>(history), row => row.Selected);
        Assert.Equal(messages[^1].Key, selected.Key);
        Assert.Contains("Unread", AutomationProperties.GetName(selected));
        selected.Launch!();
        Assert.True(messages[^1].Read);
        Assert.Single(app.Popups.Visible);

        var search = Find<TextBox>(history, "Search titles and messages");
        search.Text = "no matches";
        Assert.Empty(Parts<PDRow>(history));
        Click(history, "Mark All Read");
        Assert.Equal(0, app.Model.Engine.UnreadCount);
        Click(history, "Undo");
        Assert.False(hidden.Read);
        Assert.True(messages[^1].Read);
        Assert.Contains("All messages in “Workshop”", history.ClearPrompt.Text);
        history.ClearHistory(history.ClearPrompt.TopicId);
        Assert.Same(hidden, Assert.Single(app.Model.Engine.History.Items));
        Select(history, "Topic", "All topics");
        Assert.Contains("every topic", history.ClearPrompt.Text);
        history.ClearHistory(history.ClearPrompt.TopicId);
        Assert.Empty(app.Model.Engine.History.Items);
    });

    [Fact]
    public void TopicShortcutClashesAreFoundBeforeWindowsAndRecordingDisablesAll() => Run(() =>
    {
        var specs = new List<string>();
        var active = new List<Action>();
        IDisposable Register(string spec, Action pressed, out string? error)
        {
            specs.Add(spec);
            active.Add(pressed);
            error = null;
            return new Registration(() => active.Remove(pressed));
        }

        using var app = new AppFixture(configure: c =>
        {
            c.Topics[0].CopyLatestHotkey = "Ctrl+Alt+K";
            c.Topics[1].SendClipboardHotkey = "Alt+Ctrl+K";
        }, registerKey: Register);
        var item = Item(app.Config.Topics[0], "copy-me", 1);
        app.Model.Engine.History.Insert(item);
        app.Model.ApplyHotKey();
        Assert.Equal(["Ctrl+Alt+K"], specs);
        Assert.Contains("Workshop", app.Model.HotKeyProblems[new(app.Config.Topics[1].Id, HotkeyAction.SendClipboard)]);
        active[0]();
        Assert.Equal(item.Body, Assert.Single(app.Clipboard));
        app.Model.SuspendHotKey();
        Assert.Empty(active);
        app.Model.ApplyHotKey();
        Assert.Single(active);
    });

    [Fact]
    public void RunAndSendClipboardShortcutsUseTheirOwnTopic() => Run(() =>
    {
        var actions = new Dictionary<string, Action>();
        IDisposable Register(string spec, Action pressed, out string? error)
        {
            actions.Add(spec, pressed);
            error = null;
            return new Registration(() => actions.Remove(spec));
        }

        var command = new FakeCommand();
        using var app = new AppFixture(configure: c =>
        {
            c.Topics[1].RunLatestHotkey = "Ctrl+Alt+R";
            c.Topics[1].RunLatestCommand = "an invented command";
            c.Topics[1].SendClipboardHotkey = "Ctrl+Alt+S";
        }, registerKey: Register, outgoingClipboard: new(ClipboardPayload.Text, [], null, "Sample clipboard text"), commandRunner: command);
        var topic = app.Config.Topics[1];
        var latest = Item(topic, "garden-message", 1);
        app.Model.Engine.History.Load([Item(app.Config.Topics[0], "other-message", 0), latest]);
        app.Model.ApplyHotKey();

        actions["Ctrl+Alt+R"]();
        actions["Ctrl+Alt+R"]();
        Assert.Equal("a command is running", app.Model.BusyWith);
        var request = Assert.Single(command.Calls);
        Assert.Equal(("an invented command", 60, latest.Key), (request.Settings.Command, request.Settings.TimeoutSec, request.Item.Key));
        var finished = app.Model.FinishWork(CancellationToken.None);
        Assert.False(finished.IsCompleted);
        command.Result.SetResult(new(0, false, " code 4921\n", ""));
        Until(() => finished.IsCompletedSuccessfully && app.Clipboard.Count == 1, "a command to finish and copy its output");
        Assert.Equal("code 4921", Assert.Single(app.Clipboard));

        actions["Ctrl+Alt+S"]();
        Until(() => app.Server.Requests.Any(r => r.Method == HttpMethod.Post), "the topic's clipboard shortcut sends");
        using var json = JsonDocument.Parse(Assert.Single(app.Server.Requests, r => r.Method == HttpMethod.Post).Body!);
        Assert.Equal(AppFixture.SecondName, json.RootElement.GetProperty("topic").GetString());
        Assert.Equal("Sample clipboard text", json.RootElement.GetProperty("message").GetString());
    });

    [Fact]
    public void TraySwapsClicksAndListsEightRecentWithActions() => Run(() =>
    {
        using var app = new AppFixture();
        Assert.Equal(BellOpens.Panel, app.Model.TrayAction(secondary: false));
        Assert.Equal(BellOpens.Menu, app.Model.TrayAction(secondary: true));
        app.Model.Update(c => c.BellOpens = BellOpens.Menu);
        Assert.Equal(BellOpens.Menu, app.Model.TrayAction(secondary: false));
        Assert.Equal(BellOpens.Panel, app.Model.TrayAction(secondary: true));
        var topic = app.Config.Topics[0];
        var items = Enumerable.Range(0, 10).Select(n => Item(topic, $"message-{n}", n)).ToArray();
        app.Model.Engine.History.Load(items);
        var performer = new EffectPerformer(app.Model, app.Popups);
        performer.Perform([new Effect.Popup(new(items[0], "Workshop", new PopupSettings()))]);

        var menu = app.Model.TrayMenu().OfType<PDMenuEntry>().ToArray();
        var recent = Assert.Single(menu, e => e.Title == "Recent").Items!.OfType<PDMenuEntry>().ToArray();
        Assert.Equal(8, recent.Length);
        Assert.All(recent, e => Assert.Equal(["Copy", MessageAgentPrompt.Label, "Open"], e.Items!.Select(action => action!.Title)));
        Assert.Contains(menu, e => e.Title == "History…");
        var dismiss = Assert.Single(menu, e => e.Title == "Dismiss All Popups");
        Assert.True(dismiss.Enabled);
        dismiss.Run!();
        Assert.Empty(app.Popups.Visible);
    });

    /// <summary>From the panel, the menus and a notification: a program that someone sent is never started.</summary>
    [Theory]
    [InlineData("photo.png", true)]
    [InlineData("setup.exe", false)]
    [InlineData("page.html", false)]
    public void OpenStartsOnlyHarmlessFiles(string name, bool starts) => Run(() =>
    {
        using var app = new AppFixture();
        var path = Path.Combine(app.Store.Directory, name);
        File.WriteAllText(path, "An example");
        var plain = Item(app.Config.Topics[0], "a-file", 1);
        var item = new RecentItem(plain.Message with { Kind = ClipKind.File, Message = plain.Ntfy with { Attachment = new(name, "https://relay.example/file/a", null, 10, null) } }) { Path = path };
        app.Model.Engine.History.Load([item]);
        app.Model.Open(item);
        Assert.True(item.Read);
        app.Model.ActivateToast(new ToastArguments().Add(Toasts.ActionKey, AppModel.OpenAction).Add(Toasts.ValueKey, path).ToString());
        app.Model.Engine.Delete(item);
        app.Model.ActivateToast(new ToastArguments().Add(Toasts.ActionKey, AppModel.OpenAction).Add(Toasts.ValueKey, path).ToString());
        Assert.Equal(starts ? [path, path, path] : [], app.Started);
        Assert.Equal(starts ? [] : [path, path, path], app.Revealed);
    });

    /// <summary>The panel, History and the Recent menu: a typed title stays, the PC's own name gives way to the words.</summary>
    [Fact]
    public void ATypedTitleStaysOnASentMessage() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Publish.Title = "Office PC");
        RecentItem Sent(string id, string title, string text, int minutes)
        {
            var plain = Item(app.Config.Topics[1], id, minutes);
            return new(plain.Message with { Handling = Handling.OwnEcho, Message = plain.Ntfy with { Title = title, Message = text } });
        }
        app.Model.Engine.History.Load([Sent("typed", "Shopping", "Milk and bread", 1), Sent("plain", app.Config.Publish.Title, "Water the plants\nToday", 2)]);
        using var panel = new HiddenView(new RecentPanel(app.Model), RecentPanel.Width0, 430);
        using var history = new HiddenView(new HistoryView(app.Model), HistoryWindow.Width0, HistoryWindow.Height0);
        foreach (var root in new[] { panel.Content, history.Content })
        {
            Assert.Contains("Shopping", Words(root));
            Assert.Contains("Garden · sent from here", Words(root));
            Assert.DoesNotContain(app.Config.Publish.Title, Words(root));
        }
        Assert.Contains("Water the plants", Words(history.Content));
        var recent = Assert.Single(app.Model.TrayMenu(), e => e?.Title == "Recent")!.Items!;
        Assert.Equal(["Sent · Garden · Shopping", "Sent · Garden · Water the plants"], recent.Select(e => e!.Title));
    });

    private static RecentItem Item(TopicConfig topic, string id, int minutes, int priority = 3)
    {
        var date = DateTimeOffset.UtcNow.AddMinutes(-minutes);
        var message = new NtfyMessage { Id = id, Topic = topic.Topic, Event = "message", Time = date.ToUnixTimeSeconds(), Message = id, Priority = priority };
        return new(new(topic.ServerId, topic, message, ClipKind.Text, Handling.Live, false, date));
    }

    private sealed class FakeCommand : ICommandRunner
    {
        public List<(CommandSettings Settings, RecentItem Item)> Calls { get; } = [];
        public TaskCompletionSource<CommandResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CommandResult> RunAsync(CommandSettings settings, RecentItem message, TopicConfig topic, CancellationToken ct)
        {
            Calls.Add((settings, message));
            return Result.Task;
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
