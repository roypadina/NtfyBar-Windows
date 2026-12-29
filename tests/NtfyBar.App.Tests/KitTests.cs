using System.IO;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaKit;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public class SetupTests
{
    [Fact]
    public void SetupUsesTheAppIdentity()
    {
        var script = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "setup.iss"));
        Assert.Contains($"#define AppId \"{KitApps.UninstallKeys[KitParts.Slug][..^"_is1".Length]}\"", script);
        Assert.Contains($"#define AppSlug \"{KitParts.Slug}\"", script);
        Assert.Contains($"#define RepoUrl \"{KitParts.Repository}\"", script);
        Assert.Contains("#define AppExe \"NtfyBar.exe\"", script);
        Assert.Contains("#define AppFolder \"NtfyBar\"", script);
        Assert.Contains("#define DataDir \"{userappdata}\\NtfyBar\"", script);
        Assert.Contains("#define LogDir \"{localappdata}\\NtfyBar\"", script);
        Assert.Equal(["NtfyBar", "logs"], Path.GetRelativePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FileLog.DefaultDirectory).Split(Path.DirectorySeparatorChar));
        Assert.Contains("#define SettingsFiles \"config.json;rules.json\"", script);
    }
}

public class KitTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SendToComesBackOnlyIfItWasOnAndDataWasKept(bool wasOn, bool hasData) => Run(() =>
    {
        var folder = Directory.CreateTempSubdirectory("ntfybar-send-to-test-").FullName;
        try
        {
            var data = Path.Combine(folder, "data");
            var shortcut = Path.Combine(folder, "Example.lnk");
            if (hasData) Directory.CreateDirectory(data);
            if (wasOn) File.WriteAllText(shortcut, "");

            Cleanup.RemoveSendTo(data, shortcut);
            Assert.False(File.Exists(shortcut));
            Assert.Equal(hasData, Directory.Exists(data));
            var app = KitParts.AppFor(data);
            var store = KitStore.For(app);
            Assert.Equal(wasOn && hasData, store.Node("sendTo") is not null);

            Shell.RestoreSendTo(store, shortcut, NullLog.Instance);
            Assert.Equal(wasOn && hasData, File.Exists(shortcut));
            Assert.Null(KitStore.For(app).Node("sendTo"));
            Assert.Equal(hasData, Directory.Exists(data));
        }
        finally { Directory.Delete(folder, recursive: true); }
    });

    [Fact]
    public void FailedSendToRestoreKeepsTheValueAndLogsOnce() => Run(() =>
    {
        var folder = Directory.CreateTempSubdirectory("ntfybar-send-to-test-").FullName;
        try
        {
            var app = KitParts.AppFor(folder);
            var store = KitStore.For(app);
            store.Set("sendTo", true);
            var log = new FileLog(folder);

            Shell.RestoreSendTo(store, Path.Combine(folder, "missing", "Example.lnk"), log);

            Assert.NotNull(KitStore.For(app).Node("sendTo"));
            Assert.Contains("Send To shortcut could not be restored", Assert.Single(File.ReadAllLines(log.CurrentPath)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    });

    [Fact]
    public void SecondStartsAndToastCallbacksWaitForTheModel() => Run(() =>
    {
        using var app = new AppFixture();
        var startup = new StartupQueue();
        var handled = new List<string>();
        var send = StartOptions.Read(["--send", "example.pdf"]);
        var toast = StartOptions.Read(["-ToastActivated"]);
        startup.Post(model => { Assert.Same(app.Model, model); handled.Add(send.Files.Single()); });
        startup.Post(_ => handled.Add(toast.Action.ToString()));
        Assert.Empty(handled);
        startup.Ready(app.Model);
        startup.Post(_ => handled.Add("Open"));
        Assert.Equal([Path.GetFullPath("example.pdf"), "Toast", "Open"], handled);
    });

    [Fact]
    public void LongExplorerRequestsUseAOneTimeProtectedFile()
    {
        var folder = Directory.CreateTempSubdirectory("ntfybar-start-test-").FullName;
        try
        {
            var messages = new StartMessage(folder);
            var files = Enumerable.Range(0, 20)
                .Select(i => Path.GetFullPath(Path.Combine(folder, new string('a', 240), new string('b', 240),
                    new string('c', 240), $"{i}-" + new string('d', 150) + ".txt")))
                .ToArray();
            var request = new StartRequest(new(StartAction.Send, false, files, null, null));
            var wire = messages.Prepare(request);
            Assert.StartsWith("@", wire);
            Assert.Single(Directory.EnumerateFiles(folder));
            var sent = messages.Take(wire);
            Assert.NotNull(sent);
            Assert.Equal(files, sent.Options.Files);
            Assert.Null(messages.Take(wire));
            Assert.Empty(Directory.EnumerateFiles(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void MenuUsesTheMacOrderAndHidesEmptyNews() => Run(() =>
    {
        using var app = new AppFixture();
        var relevant = app.Model.TrayMenu().Where(entry => entry is not null).Select(entry => entry!.Title).SkipWhile(title => title != "Check for Updates…");
        Assert.Equal(["Check for Updates…", "Settings…", "Report a Bug…", "Request a Feature…", "About NtfyBar",
            "NtfyBar Guide", "Support on Ko-fi ☕", "Quit NtfyBar"], relevant);
        Assert.Empty(GuidePages.News);
        Assert.All(GuidePages.Tour, page => Assert.NotNull(page.Art()));
    });

    [Fact]
    public void DraftIncludesTextFilesAndATypedTitle() => Run(() =>
    {
        using var app = new AppFixture();
        var publish = new PublishWindow(app.Model);
        using var view = new HiddenView(publish, 520, 690);
        Assert.False(publish.HasDraft);
        publish.Fill("A draft");
        Assert.True(publish.HasDraft);
        publish.Fill("");
        Assert.False(publish.HasDraft);
        var attachment = Path.Combine(app.Store.Directory, "sample.txt");
        File.WriteAllText(attachment, "A sample");
        publish.AddFiles([attachment]);
        Assert.True(publish.HasDraft);
        Click(view.Content, "Remove sample.txt");
        Assert.False(publish.HasDraft);
        Find<TextBox>(view.Content, "Title").Text = "Typed title";
        Assert.True(publish.HasDraft);
    });
}
