using System.IO;
using System.Net;
using System.Reflection;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using NtfyBar.Core;
using PadinaDesign;
using Pictures;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>Recent messages, their filters, and the actions available in the panel.</summary>
public class RecentPanelTests
{
    private const string Urgent = "Capacity warning", High = "Morning notes", Other = "Plant update";
    private const string Sent = "Sent note", Expired = "expired-report.pdf", UrgentBody = "The storage quota is almost full.";

    /// <summary>The header shows the connection, unread total and priority counts.</summary>
    [Fact]
    public void HeaderShowsUnreadAndConnection() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        Until(() => app.Model.Engine.OverallStatus?.State == StreamState.Connected, "the made-up stream to open");
        var header = Assert.Single(Parts<PDHeader>(view.Content));
        Assert.Contains("NtfyBar", Words(header));
        Assert.Contains("3 unread messages", Words(header));
        Assert.Contains("1 urgent", Words(header));
        Assert.Contains("1 high", Words(header));
        Assert.DoesNotContain("1 other", Words(header));  // with something urgent or high, only that is counted out
        Assert.Contains("Connected · 2 topics", Words(header));
        Find<ButtonBase>(view.Content, "3 Unread");
    });

    /// <summary>Only a topic's own shortcut sends the clipboard, as on the Mac.</summary>
    [Fact]
    public void NothingSendsTheClipboardForTheWholeApp() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.Publish.LastTopicId = c.Topics[1].Id);
        using var view = Panel(app);
        Assert.Empty(Parts<PDBanner>(view.Content));
        Assert.DoesNotContain(Parts<PDButton>(view.Content), b => AutomationProperties.GetName(b).Contains("Clipboard"));
        Assert.DoesNotContain(app.Model.TrayMenu(), entry => entry?.Title.Contains("Clipboard") == true);
        using var general = new HiddenView(new SettingsWindow(app.Model, "General"), 940, 700);
        Assert.Empty(Parts<PDShortcut>(general.Content));
    });

    [Fact]
    public void AnOldSendShortcutWithoutATopicIsToldOnceAndStaysInThePanelUntilAnswered() => Run(() =>
    {
        using var app = new AppFixture(topics: null);
        var server = new ServerConfig { Url = AppFixture.Address };
        app.Store.SaveConfig(new()
        {
            Servers = [server], Publish = new() { Hotkey = "Ctrl+Alt+Shift+C" },
            Topics = [new() { ServerId = server.Id, Topic = AppFixture.FirstName, Label = AppFixture.FirstLabel }, new() { ServerId = server.Id, Topic = AppFixture.SecondName, Label = AppFixture.SecondLabel }],
        });
        Assert.True(app.Model.StartEngine());
        Assert.Equal("Ctrl+Alt+Shift+C no longer sends the clipboard", Assert.Single(app.Toasts).Title);
        using (var view = Panel(app, messages: false))
        {
            Assert.Contains(Words(view.Content), words => words.StartsWith("Ctrl+Alt+Shift+C no longer sends the clipboard.", StringComparison.Ordinal));
            Click(view.Content, "Dismiss");
        }
        using var after = Panel(app, messages: false);
        Assert.Empty(Parts<PDBanner>(after.Content));
        Assert.Null(app.Store.LoadConfig()!.Publish.UnplacedHotkey);

        app.Model.Try(c => c.Publish.UnplacedHotkey = "Ctrl+Alt+Shift+C");
        Assert.NotNull(app.Model.UnplacedShortcutNote);
        app.Model.Try(c => c.Topics[1].SendClipboardHotkey = "Shift+Ctrl+Alt+C");
        Assert.Null(app.Model.UnplacedShortcutNote);
        Assert.Single(app.Toasts);
    });

    /// <summary>Explorer's Send to and <c>--send</c> open Publish, also when only one topic is there or one was used before. A named topic gets the files at once.</summary>
    [Theory]
    [InlineData(2, null, null)]
    [InlineData(1, null, null)]
    [InlineData(2, "workshop", null)]
    [InlineData(2, "Shed", "No topic with that name is on. Choose one in Publish.")]
    [InlineData(3, "garden", "More than one topic has that name. Choose one in Publish.")]
    public void FilesGoToANamedTopicOrPublishAsks(int topics, string? name, string? problem) => Run(() =>
    {
        using var app = new AppFixture(Math.Min(topics, 2), configure: c =>
        {
            c.Publish.LastTopicId = c.Topics[^1].Id;
            if (topics > 2) c.Topics.Add(new() { ServerId = c.Servers[0].Id, Topic = "second-garden", Label = AppFixture.SecondLabel });
        });
        var file = Path.Combine(app.Store.Directory, "example.txt");
        File.WriteAllText(file, "An example");
        app.Model.HandleStart(new(StartAction.Send, false, [file], null, null) { Topic = name });
        if (name is null || problem is not null)
        {
            Pump();
            var publish = Assert.Single(Application.Current.Windows.OfType<PublishWindow>(), w => w.IsVisible);
            Assert.Contains("example.txt", Words((DependencyObject)publish.Content));
            Assert.Equal(problem is null ? [] : [problem], app.Toasts.Select(t => t.Body!));
            Assert.DoesNotContain(app.Sent, r => r.Method == HttpMethod.Put);
            return;
        }
        Until(() => app.Sent.Any(r => r.Method == HttpMethod.Put) && app.Model.BusyWith is null, "the file to be sent");
        Assert.StartsWith("/" + AppFixture.FirstName, Assert.Single(app.Sent, r => r.Method == HttpMethod.Put).Uri.AbsolutePath);
        Assert.DoesNotContain(Application.Current.Windows.OfType<PublishWindow>(), w => w.IsVisible);
    });

    [Fact]
    public void PanelAndHistoryRenderMarkdownMessageRuns() => Run(() =>
    {
        using var app = new AppFixture();
        var topic = app.Config.Topics[0];
        var time = DateTimeOffset.Now;
        var message = new NtfyMessage
        {
            Id = "capacity", Event = "message", Time = time.ToUnixTimeSeconds(),
            Title = Urgent, Message = "Volume 1 is at **94%**.", ContentType = "text/markdown",
        };
        app.Model.Engine.History.Load([new(new(topic.ServerId, topic, message, ClipKind.Text, Handling.Live, false, time))]);
        using var panel = Panel(app, messages: false);
        using var history = new HiddenView(new HistoryView(app.Model), HistoryWindow.Width0, HistoryWindow.Height0);
        foreach (var root in new[] { panel.Content, history.Content })
        {
            var row = Row(root, Urgent);
            var amount = Assert.Single(Parts<Run>(row), run => run.Text == "94%");
            Assert.Equal(FontWeights.Bold, amount.FontWeight);
            Assert.DoesNotContain(Words(row), text => text.Contains("**", StringComparison.Ordinal));
        }
    });

    /// <summary>Reading a card by opening it keeps it around until it is closed.</summary>
    [Fact]
    public void UnreadFilterKeepsTheOpenMessage() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var root = view.Content;
        Click(root, "3 Unread");
        Assert.Equal(3, Parts<PDRow>(root).Count());
        OpenRow(root, Urgent);
        Assert.Equal(UrgentBody, Assert.Single(Parts<PDSelectable>(Row(root, Urgent))).Text);
        Assert.Contains("2 unread messages", Words(root));
        Assert.Equal(3, Parts<PDRow>(root).Count());
        OpenRow(root, Urgent);
        Assert.DoesNotContain(Urgent, Words(root));
        Assert.Equal(2, Parts<PDRow>(root).Count());
    });

    /// <summary>Search matches both the title and the message, and can be cleared.</summary>
    [Fact]
    public void SearchFindsTitlesAndMessageText() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var root = view.Content;
        var search = Find<TextBox>(root, "Search titles and messages");
        search.Text = "  MORNING ";
        Assert.Same(Row(root, High), Assert.Single(Parts<PDRow>(root)));
        search.Text = "storage quota";
        Assert.Same(Row(root, Urgent), Assert.Single(Parts<PDRow>(root)));
        Pump();
        Click(root, "Clear the search");
        Assert.Empty(search.Text);
        Assert.Equal(5, Parts<PDRow>(root).Count());
    });

    /// <summary>The topic menu narrows the list and the unread count on its chip.</summary>
    [Fact]
    public void TopicFilterCanBePickedAndCleared() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var panel = (RecentPanel)view.Content;
        Find<ButtonBase>(panel, "All Topics");
        PickTopic(panel, AppFixture.SecondLabel);
        Find<ButtonBase>(panel, "Garden, chosen");
        Find<ButtonBase>(panel, "1 Unread");
        Assert.Same(Row(panel, Other), Assert.Single(Parts<PDRow>(panel)));
        PickTopic(panel, "All Topics");
        Find<ButtonBase>(panel, "3 Unread");
        Assert.Equal(5, Parts<PDRow>(panel).Count());
    });

    /// <summary>The filtered bulk action marks only matching messages and offers to undo.</summary>
    [Fact]
    public void MarkReadAndUndoRespectTheFilter() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var root = view.Content;
        Find<TextBox>(root, "Search titles and messages").Text = "morning";
        Pump();
        Click(root, "Mark 1 Read");
        Assert.Contains("Marked 1 read", Words(root));
        Assert.Contains("2 unread messages", Words(root));
        Find<ButtonBase>(Row(root, High), "Mark Unread");
        Click(root, "Undo");
        Assert.Contains("3 unread messages", Words(root));
        Find<ButtonBase>(Row(root, High), "Mark Read");
        Click(root, "Clear the search");
        Click(root, "Mark All Read");
        Assert.Contains("All read", Words(root));
        Click(root, "Undo");
        Assert.Contains("3 unread messages", Words(root));
    });

    /// <summary>One message marked as read needs no Undo: the same button marks it unread again.</summary>
    [Fact]
    public void MarkingOneCardReadTurnsTheButtonAround() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        Click(Row(view.Content, Urgent), "Mark Read");
        Assert.Contains("2 unread messages", Words(view.Content));
        Click(Row(view.Content, Urgent), "Mark Unread");
        Assert.Contains("3 unread messages", Words(view.Content));
    });

    /// <summary>Deleting a card moves the cursor to its neighbor and undo restores the card in order.</summary>
    [Fact]
    public void DeleteAndUndoKeepThePlace() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var root = view.Content;
        var before = Parts<PDRow>(root).Select(r => r.Tag).ToArray();
        ChooseMenu(Row(root, High).Menu!(), "Delete from History");
        Assert.DoesNotContain(High, Words(root));
        Assert.Contains("Deleted: Morning notes", Words(Assert.Single(Parts<PDUndo>(root))));
        AssertSelected(root, Other);
        Click(root, "Undo");
        Assert.Equal(before, Parts<PDRow>(root).Select(r => r.Tag));
        AssertSelected(root, Other);
    });

    /// <summary>Sent messages and expired files omit the actions they cannot use.</summary>
    [Fact]
    public void SentAndExpiredCardsOmitUnavailableActions() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        var sent = Row(view.Content, Sent);
        var expired = Row(view.Content, Expired);
        Assert.Contains("Workshop · sent from here", Words(sent));
        Assert.Contains(Words(expired), w => w.EndsWith("no longer on the server", StringComparison.Ordinal));
        Assert.DoesNotContain(Parts<ButtonBase>(sent), b => AutomationProperties.GetName(b) is "Mark Read" or "Mark Unread");
        Assert.DoesNotContain(Parts<ButtonBase>(expired), b => AutomationProperties.GetName(b) == "Open");
        Assert.DoesNotContain(sent.Menu!(), e => e?.Title is "Mark Read" or "Mark Unread");
        Assert.DoesNotContain(expired.Menu!(), e => e?.Title is "Open" or "Open Link");
    });

    /// <summary>A new account, a quiet topic and a search with no matches have different empty states.</summary>
    [Fact]
    public void EmptyStatesExplainWhatIsMissing() => Run(() =>
    {
        using var app = new AppFixture(topics: 0);
        using var view = Panel(app, messages: false);
        var root = view.Content;
        Assert.Contains("No topics yet", Words(Assert.Single(Parts<PDEmpty>(root))));
        Assert.False(Find<ButtonBase>(root, "Publish").IsEnabled);
        Assert.Equal("", app.Model.Update(c => c.Topics.Add(new TopicConfig { ServerId = c.Servers[0].Id, Topic = AppFixture.FirstName })));
        Assert.Contains("No messages yet", Words(Assert.Single(Parts<PDEmpty>(root))));
        LoadMessages(app);
        Find<TextBox>(root, "Search titles and messages").Text = "no match";
        Pump();
        Assert.Contains("Nothing to show", Words(Assert.Single(Parts<PDEmpty>(root))));
        Click(root, "Show All Messages");
        Assert.Empty(Parts<PDEmpty>(root));
        Assert.NotEmpty(Parts<PDRow>(root));
    });

    /// <summary>The panel explains an outage and a refused sign-in separately.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadGateway, StreamState.Reconnecting, "Connection lost. New messages come in once it is back.", "Try Now")]
    [InlineData(HttpStatusCode.Unauthorized, StreamState.AuthFailed, "Sign-in failed — check Settings › Servers", "Open Settings")]
    public void ConnectionBanners(HttpStatusCode status, StreamState state, string words, string action) => Run(() =>
    {
        using var app = new AppFixture(server: new MadeUpServer(status));
        using var view = Panel(app, messages: false);
        Until(() => app.Model.Engine.OverallStatus?.State == state, words);
        var banner = Assert.Single(Parts<PDBanner>(view.Content));
        Assert.Contains(words, Words(banner));
        Assert.True(Find<ButtonBase>(banner, action).IsEnabled);
        Assert.Contains(state == StreamState.AuthFailed ? "Not connected" : "Reconnecting…", Words(view.Content));
    });

    /// <summary>Pause and mute banners follow their settings and can be dismissed by their actions.</summary>
    [Fact]
    public void PausedAndMutedBanners() => Run(() =>
    {
        using var app = new AppFixture(configure: c => c.PausedUntil = c.Topics[1].MutedUntil = MuteTime.Always);
        using var view = Panel(app);
        var panel = (RecentPanel)view.Content;
        Assert.Contains("Paused until resumed. Messages still come in here.", Words(panel));
        Assert.Single(Parts<PDBanner>(panel));
        PickTopic(panel, AppFixture.SecondLabel);
        Assert.Contains("Garden is muted until you turn it back on.", Words(panel));
        Click(panel, "Resume");
        Assert.Null(app.Config.PausedUntil);
        Assert.Single(Parts<PDBanner>(panel));
        Click(panel, "Unmute");
        Assert.Null(app.Config.Topics[1].MutedUntil);
        Assert.Empty(Parts<PDBanner>(panel));
    });

    /// <summary>The panel's key handler moves the cursor, toggles read state and deletes.</summary>
    [Fact]
    public void ArrowReadAndDeleteKeys() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        PressKey(view, Key.Down);
        AssertSelected(view.Content, Urgent);
        PressKey(view, Key.Down);
        AssertSelected(view.Content, High);
        PressKey(view, Key.Up);
        AssertSelected(view.Content, Urgent);
        PressKey(view, Key.R);
        Find<ButtonBase>(Row(view.Content, Urgent), "Mark Unread");
        Assert.Contains("2 unread messages", Words(view.Content));
        PressKey(view, Key.Delete);
        Assert.DoesNotContain(Urgent, Words(view.Content));
        AssertSelected(view.Content, High);
        Find<ButtonBase>(view.Content, "Undo");
    });

    /// <summary>The Ctrl+Z branch restores the message deleted with the keyboard.</summary>
    [Fact]
    public void ControlZCommandUndoesKeyboardDelete() => Run(() =>
    {
        using var app = new AppFixture();
        using var view = Panel(app);
        PressKey(view, Key.Down);
        PressKey(view, Key.Delete);
        Assert.DoesNotContain(Urgent, Words(view.Content));
        // OnKey reads live modifiers, so run the branch it selects for a held Ctrl key.
        var ctrl = typeof(RecentPanel).GetMethod("Ctrl", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)ctrl.Invoke(view.Content, [Key.Z])!);
        Pump();
        Assert.Same(Row(view.Content, Urgent), Parts<PDRow>(view.Content).First());
        AssertSelected(view.Content, High);
    });

    /// <summary>The header shrinks to one line down the list, and is whole again at the first message.</summary>
    [Fact]
    public void HeaderShrinksDownTheList() => Run(() =>
    {
        using var app = new AppFixture();
        LoadMessages(app);
        using var view = new HiddenView(new RecentPanel(app.Model), RecentPanel.Width0, 330);
        double Height() => Assert.Single(Parts<PDHeader>(view.Content)).ActualHeight;
        var whole = Height();
        Assert.True(whole > 90);
        for (var i = 0; i < 5; i++) PressKey(view, Key.Down);
        Assert.Equal(48, Height());
        for (var i = 0; i < 4; i++) PressKey(view, Key.Up);
        AssertSelected(view.Content, Urgent);
        Assert.Equal(whole, Height());
    });

    private static HiddenView Panel(AppFixture app, bool messages = true)
    {
        app.Model.Engine.Start();
        if (messages) LoadMessages(app);
        return new HiddenView(new RecentPanel(app.Model), RecentPanel.Width0, RecentPanel.Height0);
    }

    private static void LoadMessages(AppFixture app)
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        RecentItem Item(int n, int topic, string? title, string body, int priority = 3, ClipKind kind = ClipKind.Text, Handling handling = Handling.Live, NtfyAttachment? attachment = null)
        {
            var t = app.Config.Topics[topic];
            var message = new NtfyMessage { Id = $"message-{n}", Topic = t.Topic, Event = "message", Time = now.AddMinutes(-n).ToUnixTimeSeconds(), Title = title, Message = body, Priority = priority, Attachment = attachment };
            return new RecentItem(new IncomingMessage(t.ServerId, t, message, kind, handling, false, now)) { Read = n >= 4 };
        }
        app.Model.Recent.Load(app.Config.Topics.Count == 1 ? [Item(1, 0, Urgent, UrgentBody, 5)] :
        [
            Item(1, 0, Urgent, UrgentBody, 5),
            Item(2, 0, High, "The morning delivery arrived.", 4),
            Item(3, 1, Other, "Move the seedlings indoors."),
            Item(4, 0, null, Sent, handling: Handling.OwnEcho),
            Item(5, 0, null, "", kind: ClipKind.ExpiredAttachment, attachment: new NtfyAttachment(Expired, "https://relay.example/file/expired", "application/pdf", 500, 1)),
        ]);
    }

    private static PDRow Row(DependencyObject root, string title) => Assert.Single(Parts<PDRow>(root), r => Words(r).Contains(title));

    private static void OpenRow(DependencyObject root, string title)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(Row(root, title));
        Assert.IsAssignableFrom<IInvokeProvider>(peer?.GetPattern(PatternInterface.Invoke)).Invoke();
        Pump();
    }

    private static void PickTopic(RecentPanel panel, string name)
    {
        // The chip opens a real popup. Its entries can be selected from a detached copy of the menu.
        var menu = typeof(RecentPanel).GetMethod("TopicMenu", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ChooseMenu((IEnumerable<PDMenuEntry?>)menu.Invoke(panel, null)!, name);
    }

    private static void PressKey(HiddenView view, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, view.Source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
        ((RecentPanel)view.Content).OnKey(e);
        Assert.True(e.Handled, $"{key} was not handled.");
        Pump();
    }

    private static void AssertSelected(DependencyObject root, string title)
    {
        var selected = Assert.Single(Parts<PDRow>(root), r => r.BorderThickness.Left == 2);
        Assert.Same(Row(root, title), selected);
    }
}
