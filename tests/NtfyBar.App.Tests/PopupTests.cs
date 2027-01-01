using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.IO;
using NtfyBar.Core;
using PadinaDesign;

namespace NtfyBar.App.Tests;

public class PopupTests
{
    [Fact]
    public async Task ButtonsReportCopySuccessOtherSuccessAndFailure()
    {
        var content = PopupFixtures.Content(PopupUrgency.High);
        var copy = Assert.Single(content.Buttons, b => b.Action is Core.PopupAction.Copy);
        var plugin = new PopupContent.Button("confirm", "Confirm", new Core.PopupAction.Open(new("https://example.com")));
        var runs = new List<string>();
        var actions = new PopupInteraction((c, b) =>
        {
            Assert.Same(content, c);
            runs.Add(b.Id);
            return Task.FromResult<string?>(b.Id == "failed" ? "The server refused the request." : null);
        });

        Assert.Equal(new PopupInteraction.Result(Label: "Copied ✓"), await actions.Run(content, copy));
        Assert.Equal(new PopupInteraction.Result(Label: "Done ✓"), await actions.Run(content, plugin));
        // A plugin's own answer closes or replaces the popup.
        Assert.Equal(new PopupInteraction.Result(), await actions.Run(content, plugin with { Action = new Core.PopupAction.Plugin("confirm") }));
        Assert.True((await actions.Run(content, plugin with { Clears = true })).Close);
        Assert.Equal(new PopupInteraction.Result(Label: "The server refused the request.", Failed: true),
            await actions.Run(content, plugin with { Id = "failed", Clears = true }));
        Assert.Equal(new PopupInteraction.Result(Label: "Failed ✗", Failed: true),
            await new PopupInteraction((_, _) => throw new InvalidOperationException()).Run(content, plugin));
        Assert.Equal(["copy", "confirm", "confirm", "confirm", "failed"], runs);
    }

    [Fact]
    public async Task ButtonGateRejectsUnsafeLinksAndUnsafeHttpActions()
    {
        var content = PopupFixtures.Content(PopupUrgency.High);
        var called = 0;
        var actions = new PopupInteraction((_, _) => { called++; return Task.FromResult<string?>(null); });
        var open = new PopupContent.Button("link", "Open", new Core.PopupAction.Open(new Uri("file:///C:/example.txt")));
        var http = open with { Action = new Core.PopupAction.Http(new("http", "Request", "javascript:alert(1)", null)) };
        Assert.True((await actions.Run(content, open)).Failed);
        Assert.True((await actions.Run(content, http)).Failed);
        Assert.Equal(0, called);
    }

    [Fact]
    public void ViewHasOneSafeLinkAndNoFocusableControls()
    {
        Ui.Run(() =>
        {
            var content = PopupFixtures.Content(PopupUrgency.High) with
            {
                Blocks = [new PopupContent.TextBlock("[Log](https://example.com/log) [File](file:///C:/example.txt)", true)],
            };
            var feed = new PopupFeed();
            feed.Add(content, AlertStyle.Hairline);
            var view = PopupView.Picture(feed);
            using var scene = new HiddenView(view, 520, 320);
            var link = Assert.Single(Ui.Parts<Hyperlink>(view));
            Assert.Equal("https://example.com/log", link.NavigateUri.AbsoluteUri);
            Assert.False(link.Focusable);
            Assert.All(Ui.Parts<Button>(view), b => Assert.False(b.Focusable));
            Assert.NotNull(UIElementAutomationPeer.CreatePeerForElement(view));
            Assert.Equal("High: Home: Door sensor offline", PopupView.Announcement(content));
        });
    }

    [Fact]
    public void ThreadShowsAllAttachmentActionsWhenTheyFit() => Ui.Run(() =>
    {
        var feed = new PopupFeed();
        foreach (var message in PopupFixtures.Thread()) feed.Add(message, AlertStyle.Thread);
        var states = feed.Items.ToDictionary(e => e, _ => new PopupMessageViewState());
        var view = new PopupView(e => states[e], (_, _) => { }, _ => { }, () => { }, () => { }, () => { }, () => { });

        view.Draw(feed, 520, 590, compactOpen: true);
        using var scene = new HiddenView(view, 520, 590);
        var names = ActionNames();
        Assert.Equal(2, names.Count(name => name == "Download"));
        Assert.Equal(2, names.Count(name => name == "Open folder"));

        view.Draw(feed, 260, 590, compactOpen: true);
        view.UpdateLayout();
        Ui.Pump();
        names = ActionNames();
        Assert.Contains("More", names);
        Assert.DoesNotContain("Open folder", names);

        string[] ActionNames() => Ui.Parts<Button>(view)
            .Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
    });

    [Fact]
    public void AgentCopyUsesTheOpenRowsPlainActionsAndMovesIntoMore() => Ui.Run(() =>
    {
        var grouped = new PopupFeed { RowMode = GroupRows.ClickToExpand };
        var first = PopupFixtures.Content(PopupUrgency.High);
        grouped.Add(first, AlertStyle.Hairline);
        grouped.Add(PopupFixtures.Content(PopupUrgency.Normal), AlertStyle.Hairline);
        var view = PopupView.Picture(grouped);
        using var scene = new HiddenView(view, 520, 500);
        Assert.DoesNotContain(Ui.Parts<Button>(view), b => Name(b) == MessageAgentPrompt.Label);
        Assert.True(grouped.Toggle(first.Key));
        var open = PopupView.Picture(grouped);
        using var openScene = new HiddenView(open, 520, 500);
        var copy = Ui.Find<Button>(open, MessageAgentPrompt.Label);
        Assert.Equal(AppModel.AgentCopyTip, copy.ToolTip);
        Assert.Contains(MessageAgentPrompt.Label, Ui.Words(copy));

        var single = new PopupFeed();
        var crowded = PopupFixtures.Thread()[2];
        var entry = single.Add(crowded, AlertStyle.Hairline);
        var state = new PopupMessageViewState();
        var narrow = new PopupView(_ => state, (_, _) => { }, _ => { }, () => { }, () => { }, () => { }, () => { });
        narrow.Draw(single, 260, 590, compactOpen: true);
        using var narrowScene = new HiddenView(narrow, 260, 590);
        Assert.Contains(Ui.Parts<Button>(narrow), b => Name(b) == "More");
        Assert.DoesNotContain(Ui.Parts<Button>(narrow), b => Name(b) == MessageAgentPrompt.Label);
        state.MoreActions = true;
        narrow.Draw(single, 260, 590, compactOpen: true);
        narrow.UpdateLayout();
        Ui.Pump();
        Assert.Contains(MessageAgentPrompt.Label, Ui.Words(Ui.Find<Button>(narrow, MessageAgentPrompt.Label)));

        state.FeedbackId = Assert.Single(entry.Content.Buttons, b => b.Action is Core.PopupAction.CopyForAgent).Id;
        state.Feedback = new(Label: "Copied");
        narrow.Draw(single, 260, 590, compactOpen: true);
        narrow.UpdateLayout();
        Ui.Pump();
        Assert.Contains("Copied", Ui.Words(Ui.Find<Button>(narrow, "Copied")));

        static string Name(Button b) => System.Windows.Automation.AutomationProperties.GetName(b);
    });

    [Theory]
    [InlineData(AlertStyle.Thread)]
    [InlineData(AlertStyle.Hairline)]
    [InlineData(AlertStyle.Capsule)]
    [InlineData(AlertStyle.Island)]
    public void SnoozeAppearsInEachOpenStyleAndGroup(AlertStyle style) => Ui.Run(() =>
    {
        var feed = new PopupFeed { RowMode = GroupRows.AlwaysExpanded };
        feed.Add(PopupFixtures.Content(PopupUrgency.High), style);
        var single = PopupView.Picture(feed, snoozable: true);
        using var singleScene = new HiddenView(single, 520, 400);
        Assert.Equal("Show this pop-up again later", Ui.Find<Button>(single, "Snooze").ToolTip);

        feed.Add(PopupFixtures.Content(PopupUrgency.Normal), AlertStyle.Hairline);
        var group = PopupView.Picture(feed, snoozable: true);
        using var groupScene = new HiddenView(group, 520, 450);
        Assert.Equal(2, Ui.Parts<Button>(group).Count(b => AutomationProperties.GetName(b) == "Snooze"));
    });

    [Fact]
    public void SnoozeMenuHoldsTheAnchorAndNewMessagesAndCopiesAfterClosing() => Ui.Run(() =>
    {
        var content = PopupFixtures.Thread()[2] with { Level = PopupLevel.OverFullScreen };
        var next = PopupFixtures.Content(PopupUrgency.Normal) with { Title = "Another message", Level = PopupLevel.OverFullScreen };
        var replay = new PopupReplay(() => true, () => true);
        var runs = new List<(PopupContent Content, PopupContent.Button Button, bool MenuOpen)>();
        ContextMenu? activeMenu = null;
        var popups = new Popups((c, b) =>
        {
            runs.Add((c, b, activeMenu?.IsOpen == true));
            return Task.FromResult<string?>(null);
        }, () => { }, () => PopupVisibility.OverFullScreen);
        PDScreen.MadeUp = new Rect(0, 0, 311, 640);
        try
        {
            popups.Show(content, AlertStyle.Hairline, GroupRows.AlwaysExpanded, replay);
            Ui.Until(() => View() is not null, "the full-screen notification");
            var view = View()!;
            Assert.DoesNotContain(Ui.Parts<Button>(view), b => AutomationProperties.GetName(b) == MessageAgentPrompt.Label);
            var anchor = Ui.Find<Button>(view, "Snooze");
            var menu = activeMenu = OpenSnooze(anchor);
            Assert.Equal(["15 minutes", "1 hour", "4 hours", MessageAgentPrompt.Label],
                menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetName));

            var anchorPosition = anchor.PointToScreen(new Point());
            popups.Show(next, AlertStyle.Hairline, GroupRows.AlwaysExpanded);
            Ui.Pump();
            Assert.True(menu.IsOpen);
            Assert.Same(anchor, Ui.Find<Button>(view, "Snooze"));
            Assert.Equal(anchorPosition, anchor.PointToScreen(new Point()));
            Assert.DoesNotContain(next.Title, Ui.Words(view));
            Assert.Empty(runs);

            Choose(menu, MessageAgentPrompt.Label);
            Ui.Until(() => !menu.IsOpen && runs.Count == 1 && Ui.Words(view).Contains(next.Title), "the menu choice and queued message");
            var copied = Assert.Single(runs);
            Assert.Same(content, copied.Content);
            Assert.IsType<Core.PopupAction.CopyForAgent>(copied.Button.Action);
            Assert.False(copied.MenuOpen);

            var snooze = OpenSnooze(Ui.Find<Button>(view, "Snooze"));
            Choose(snooze, "1 hour");
            Ui.Until(() => !popups.Contains(content), "the snoozed message to hide");
            Assert.True(popups.Contains(next));
        }
        finally
        {
            popups.Stop();
            PDScreen.MadeUp = null;
        }

        static PopupView? View() =>
            Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible).SelectMany(Ui.Parts<PopupView>).SingleOrDefault();

        static ContextMenu OpenSnooze(Button anchor)
        {
            ContextMenu? menu = null;
            anchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Ui.Until(() => (menu = PresentationSource.CurrentSources.OfType<HwndSource>()
                .Select(source => source.RootVisual).OfType<DependencyObject>()
                .SelectMany(Ui.Parts<ContextMenu>).Distinct()
                .SingleOrDefault(candidate => candidate.IsOpen && candidate.PlacementTarget == anchor)) is not null, "the Snooze menu");
            return menu!;
        }

        static void Choose(ContextMenu menu, string label) =>
            Assert.Single(menu.Items.OfType<MenuItem>(), item => AutomationProperties.GetName(item) == label)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    });

    [Fact]
    public void SnoozeReturnsOnlyTheOriginalCardAndAnExplicitReopenCancelsIt() => Ui.Run(() =>
    {
        var popups = new Popups((_, _) => throw new InvalidOperationException("Snooze must not run a message action"), () => { });
        try
        {
            popups.SetSessionLocked(true);
            var card = PopupFixtures.Content(PopupUrgency.High);
            var replay = new PopupReplay(() => true, () => true);
            popups.Show(card, AlertStyle.Island, GroupRows.ClickToExpand, replay);
            popups.Snooze(card.Key, TimeSpan.Zero);
            Assert.Equal(0, popups.Count);
            var duplicate = card with { Title = "Duplicate" };
            popups.Show(duplicate, AlertStyle.Hairline, GroupRows.ClickToExpand, replay);
            Assert.Equal(0, popups.Count);
            Ui.Until(() => popups.Contains(card), "the original snoozed card");
            Assert.False(popups.Contains(duplicate));

            popups.Snooze(card.Key, TimeSpan.Zero);
            popups.Show(duplicate, AlertStyle.Hairline, GroupRows.ClickToExpand, reopening: true);
            Ui.Pump();
            Assert.True(popups.Contains(duplicate));
            Assert.False(popups.Contains(card));
        }
        finally { popups.Stop(); }
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void WakeChecksUnreadAndReplayEligibilityAgain(bool unreadAtWake, bool canReplayAtWake) => Ui.Run(() =>
    {
        var popups = new Popups((_, _) => throw new InvalidOperationException(), () => { });
        try
        {
            popups.SetSessionLocked(true);
            var card = PopupFixtures.Content(PopupUrgency.High);
            var unread = true;
            var checkedAtWake = false;
            var replay = new PopupReplay(() => { checkedAtWake = unread == unreadAtWake; return unread; }, () => canReplayAtWake);
            popups.Show(card, AlertStyle.Island, GroupRows.ClickToExpand, replay);
            popups.Snooze(card.Key, TimeSpan.Zero);
            (unread, checkedAtWake) = (unreadAtWake, false);
            Ui.Until(() => checkedAtWake, "the unread check at wake");
            Assert.Equal(0, popups.Count);
        }
        finally { popups.Stop(); }
    });

    [Fact]
    public void ReplayUsesCurrentHistoryPauseAndMuteAndSkipsNotices() => Ui.Run(() =>
    {
        using var app = new AppFixture();
        var topic = app.Config.Topics[0];
        var date = DateTimeOffset.Now;
        var item = new RecentItem(new(topic.ServerId, topic, new NtfyMessage
        {
            Id = "popup-snooze", Topic = topic.Topic, Event = "message", Message = "Example", Time = date.ToUnixTimeSeconds(),
        }, ClipKind.Text, Handling.Live, false, date));
        app.Model.Engine.History.Load([item]);
        var performer = new EffectPerformer(app.Model, app.Popups);
        var card = PopupContent.ForMessage(new(item, topic.DisplayLabel, new()));
        var replay = Assert.IsType<PopupReplay>(performer.ReplayFor(card));
        Assert.True(replay.IsUnread());
        Assert.True(replay.CanReplay());
        Assert.Null(performer.ReplayFor(PopupContent.Flood(topic.Id, topic.DisplayLabel, 3)));
        Assert.Null(performer.ReplayFor(card with { IsPreview = true }));
        Assert.Null(performer.ReplayFor(card with { MessageId = null }));

        item.Read = true;
        Assert.False(replay.IsUnread());
        item.Read = false;
        app.Config.PausedUntil = MuteTime.Always;
        Assert.False(replay.CanReplay());
        app.Config.PausedUntil = null;
        topic.MutedUntil = MuteTime.Always;
        Assert.False(replay.CanReplay());
        topic.MutedUntil = null;
        Assert.True(replay.IsUnread());
        Assert.True(replay.CanReplay());
        app.Model.Engine.History.Load([]);
        Assert.False(replay.IsUnread());
    });

    [Fact]
    public void LongTopicKeepsBothEndsWhenItsRowIsClosed() => Ui.Run(() =>
    {
        const string topic = "Greenhouse sensors and pumps on the north side of the old garden behind the house";
        var feed = new PopupFeed();
        var message = PopupFixtures.Message(topic, "Pump stopped", "Restart it by hand.", 4);
        feed.Add(message, AlertStyle.Hairline);
        feed.Add(PopupFixtures.Content(PopupUrgency.High), AlertStyle.Hairline);
        var picture = PopupView.Picture(feed);
        using var scene = new HiddenView(picture, 520, 400);
        var shortened = Assert.Single(Ui.Words(picture), w => w.Contains('…') && w.StartsWith("Greenhouse", StringComparison.Ordinal));
        Assert.EndsWith("the house", shortened);
        Assert.DoesNotContain(topic, Ui.Words(picture));
        Assert.Equal("a🌿…e", PopupView.MiddleCut("a🌿bcd e", 4, w => new System.Globalization.StringInfo(w).LengthInTextElements));
    });

    [Fact]
    public void LongPopupBodyEndsInAnEllipsisAndKeepsItsFormatting() => Ui.Run(() =>
    {
        var feed = new PopupFeed();
        var body = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"Line {i}: **bold** words"));
        feed.Add(PopupFixtures.Message("Builds", "Report", body, 4, markdown: true), AlertStyle.Hairline);
        var picture = PopupView.Picture(feed);
        using var scene = new HiddenView(picture, 520, 400);
        var preview = Assert.Single(Ui.Words(picture), words => words.StartsWith("Line 1:", StringComparison.Ordinal));
        Assert.EndsWith("Line 8: bold words…", preview);
        Assert.Contains(Ui.Parts<Run>(picture), run => run.Text == "bold" && run.FontWeight == FontWeights.Bold);
        Assert.Equal(Visibility.Visible, Ui.Find<Button>(picture, "Show more").Visibility);
    });

    [Fact]
    public void PanelActionsHaveKeyboardFocusAndShowTheirFeedback()
    {
        Ui.Run(() =>
        {
            var calls = new List<string>();
            var popups = new Popups((_, button) => { calls.Add(button.Id); return Task.FromResult<string?>(null); }, () => { });
            var panel = popups.PanelContent(PopupFixtures.Content(PopupUrgency.Urgent));
            using var scene = new HiddenView(panel, 520, 320);
            var copy = Ui.Find<Button>(panel, "Copy");
            var sender = Ui.Find<Button>(panel, "Open dashboard, link to example.com");
            Assert.True(copy.Focusable);
            Assert.True(sender.Focusable);
            Ui.Click(panel, "Copy");
            Assert.Same(copy, Ui.Find<Button>(panel, "Copied ✓"));
            Assert.Equal(["copy"], calls);
        });
    }

    [Fact]
    public async Task LocalPictureDecodesAndABrokenFileIsIgnored()
    {
        var folder = Directory.CreateTempSubdirectory("ntfybar-popup-test");
        try
        {
            var path = Path.Combine(folder.FullName, "example.png");
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMwyJkDAAIIATkYlTCOAAAAAElFTkSuQmCC"));
            var image = await PopupImage.Load(path);
            Assert.NotNull(image);
            Assert.True(image.IsFrozen);
            Assert.Equal((1, 1), (image.PixelWidth, image.PixelHeight));
            await File.WriteAllTextAsync(path, "broken image");
            Assert.Null(await PopupImage.Load(path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DraggedSettingsPreviewHoldsItsPlaceUntilDrop(bool incomingMessage) => Ui.Run(() =>
    {
        var sample = PopupFixtures.Content(PopupUrgency.High);
        var replacement = PopupFixtures.Content(PopupUrgency.Low) with
        {
            Title = incomingMessage ? "Incoming delivery" : PopupFixtures.Content(PopupUrgency.Low).Title,
            Level = PopupLevel.OverFullScreen,
            Position = PopupPosition.TopCenter,
        };
        var invoked = 0;
        var popups = new Popups((_, _) => { invoked++; return Task.FromResult<string?>(null); }, () => { },
            () => PopupVisibility.OverFullScreen);
        Assert.True(GetCursorPos(out var originalPointer));
        try
        {
            popups.ShowPreview(PopupUrgency.High, AlertStyle.Hairline);
            Ui.Until(() => FindPopup(sample.Title) is not null, "the Settings preview");
            var preview = FindPopup(sample.Title)!;
            var home = preview.PointToScreen(new Point());
            var copy = Ui.Find<Button>(preview, "Copy");
            var start = copy.PointToScreen(new Point(copy.ActualWidth / 2, copy.ActualHeight / 2));
            MovePointer(start);

            SetPrimaryMouseButton(pressed: true);
            try
            {
                Ui.Pump();
                MovePointer(new Point(start.X, start.Y + 70));
                MovePointer(new Point(start.X, start.Y + 140));
                Ui.Until(() => preview.PointToScreen(new Point()).Y > home.Y + 60, "the preview to move during the drag");
                var moved = preview.PointToScreen(new Point());

                if (incomingMessage) popups.Show(replacement, AlertStyle.Hairline, GroupRows.ClickToExpand);
                else popups.ShowPreview(PopupUrgency.Low, AlertStyle.Hairline);
                Ui.Pump();

                Assert.Same(preview, FindPopup(sample.Title));
                Assert.Equal(moved, preview.PointToScreen(new Point()));
                Assert.Null(FindPopup(replacement.Title));
            }
            finally { SetPrimaryMouseButton(pressed: false); }

            Ui.Until(() => FindPopup(replacement.Title) is not null, "the replacement after the drop");
            Assert.False(preview.IsVisible);
            var next = FindPopup(replacement.Title)!;
            var nextHome = next.PointToScreen(new Point());
            Assert.InRange(nextHome.Y, home.Y - 2, home.Y + 2);
            Assert.Equal(0, invoked);
        }
        finally
        {
            popups.Stop();
            SetCursorPos(originalPointer.X, originalPointer.Y);
        }

        static Window? FindPopup(string title) => Application.Current.Windows.OfType<Window>().SingleOrDefault(
            window => window.IsVisible && Ui.Parts<PopupView>(window).Any(view => Ui.Words(view).Contains(title)));

        static void MovePointer(Point at)
        {
            Assert.True(SetCursorPos((int)Math.Round(at.X), (int)Math.Round(at.Y)));
            Ui.Pump();
        }
    });

    private static void SetPrimaryMouseButton(bool pressed)
    {
        const int SwapButton = 23;
        const uint LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010;
        var flags = GetSystemMetrics(SwapButton) == 0
            ? (pressed ? LeftDown : LeftUp)
            : (pressed ? RightDown : RightUp);
        var input = new Input { Mouse = new MouseInput { Flags = flags } };
        Assert.Equal(1u, SendInput(1, ref input, Marshal.SizeOf<Input>()));
    }

    [StructLayout(LayoutKind.Sequential)] private record struct ScreenPoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nint Extra; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);

    [Fact]
    public void NativePreviewDoesNotActivateAndItsButtonsOnlyCloseIt()
    {
        Ui.Run(() =>
        {
            var focused = GetForegroundWindow();
            var invoked = 0;
            var popups = new Popups((_, _) => { invoked++; return Task.FromResult<string?>(null); }, () => invoked++);
            try
            {
                popups.ShowPreview(PopupUrgency.High, AlertStyle.Hairline);
                Ui.Until(() => Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible && Ui.Parts<PopupView>(w).Any()),
                    "the popup preview");
                var window = Assert.Single(Application.Current.Windows.OfType<Window>(),
                    w => w.IsVisible && Ui.Parts<PopupView>(w).Any());
                var hwnd = new WindowInteropHelper(window).Handle;
                Assert.False(window.ShowActivated);
                Assert.False(window.ShowInTaskbar);
                Assert.False(window.IsActive);
                Assert.NotEqual(0, GetWindowLongW(hwnd, -20) & 0x08000000);
                Assert.Equal((nint)3, SendMessageW(hwnd, 0x21, 0, 0x02010001)); // WM_MOUSEACTIVATE → MA_NOACTIVATE
                Assert.Equal(focused, GetForegroundWindow());
                Ui.Click(window, "Copy");
                Assert.Equal(0, popups.Count);
                Assert.Equal(0, invoked);
            }
            finally { popups.DismissAll(); }
        });
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
}
