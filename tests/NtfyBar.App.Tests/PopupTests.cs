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
        var plugin = new PopupContent.Button("confirm", "Confirm", new Core.PopupAction.Plugin("confirm"));
        var runs = new List<string>();
        var actions = new PopupInteraction((c, b) =>
        {
            Assert.Same(content, c);
            runs.Add(b.Id);
            return Task.FromResult<string?>(b.Id == "failed" ? "The server refused the request." : null);
        });

        Assert.Equal(new PopupInteraction.Result(Label: "Copied ✓"), await actions.Run(content, copy));
        Assert.Equal(new PopupInteraction.Result(Label: "Done ✓"), await actions.Run(content, plugin));
        Assert.True((await actions.Run(content, plugin with { Clears = true })).Close);
        Assert.Equal(new PopupInteraction.Result(Label: "The server refused the request.", Failed: true),
            await actions.Run(content, plugin with { Id = "failed", Clears = true }));
        Assert.Equal(new PopupInteraction.Result(Label: "Failed ✗", Failed: true),
            await new PopupInteraction((_, _) => throw new InvalidOperationException()).Run(content, plugin));
        Assert.Equal(["copy", "confirm", "confirm", "failed"], runs);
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
                    "the pop-up preview");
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
