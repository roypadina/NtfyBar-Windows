using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.IO;
using NtfyBar.Core;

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
