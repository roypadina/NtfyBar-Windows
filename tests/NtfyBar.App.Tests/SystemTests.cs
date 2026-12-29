using System.IO;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
using NtfyBar.Core;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

/// <summary>What Windows does to the app: files dropped on Publish, sleep and wake, sign-out.</summary>
public class SystemTests
{
    /// <summary>Files dropped anywhere on Publish are added once; a folder is refused with words.</summary>
    [Fact]
    public void DroppedFilesAreAdded() => Run(() =>
    {
        using var app = new AppFixture();
        var window = new PublishWindow(app.Model);
        using var view = new HiddenView(window, 520, 690);
        var file = Path.Combine(app.Store.Directory, "notes.txt");
        File.WriteAllText(file, "A file to send");
        var folder = Directory.CreateDirectory(Path.Combine(app.Store.Directory, "Photos")).FullName;

        var over = Drag(window, DragDrop.PreviewDragOverEvent, file);
        Assert.True(over.Handled);
        Assert.Equal(DragDropEffects.Copy, over.Effects);
        Assert.True(Drag(window, DragDrop.PreviewDropEvent, file, file.ToUpperInvariant()).Handled);
        Pump();
        Assert.Single(Words(view.Content), words => words.Contains("notes.txt", StringComparison.OrdinalIgnoreCase));

        Drag(window, DragDrop.PreviewDropEvent, folder);
        Pump();
        Assert.Contains("Folders can't be sent. Zip it first.", Words(view.Content));
    });

    /// <summary>After sleep the stream is opened again at once, and only on waking.</summary>
    [Fact]
    public void WakingOpensTheStreamAgain() => Run(() =>
    {
        using var app = new AppFixture();
        int Streams() => app.Server.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/json", StringComparison.Ordinal));
        app.Model.Engine.Start();
        Until(() => Streams() > 0, "the first stream");
        var before = Streams();
        Power(PowerModes.Suspend);
        Pump();
        Assert.Equal(before, Streams());
        Power(PowerModes.Resume);
        Until(() => Streams() > before, "a new stream after waking");

        void Power(PowerModes mode) => typeof(AppModel).GetMethod("OnPowerModeChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(app.Model, [null, new PowerModeChangedEventArgs(mode)]);
    });

    /// <summary>Signing out ends the app: what came a moment before is saved.</summary>
    [Fact]
    public void EndingSavesTheLastMessages() => Run(() =>
    {
        using var app = new AppFixture();
        app.Model.Engine.Start();
        var topic = app.Config.Topics[0];
        var now = DateTimeOffset.Now;
        app.Model.Engine.History.Add(new IncomingMessage(topic.ServerId, topic, new NtfyMessage { Id = "last", Topic = topic.Topic, Time = now.ToUnixTimeSeconds(), Event = "message", Message = "Lock the door" },
            ClipKind.Text, Handling.Live, false, now));
        app.Model.Dispose();
        Assert.Contains(app.Store.LoadRecent(app.Config), item => item.Text == "Lock the door");
    });

    // WPF makes these itself when Windows drags; it has no public way to make one.
    private static DragEventArgs Drag(Window target, RoutedEvent what, params string[] paths)
    {
        var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [new DataObject(DataFormats.FileDrop, paths), DragDropKeyStates.LeftMouseButton, DragDropEffects.All, target, new Point(20, 20)], null)!;
        args.RoutedEvent = what;
        target.RaiseEvent(args);
        return args;
    }
}
