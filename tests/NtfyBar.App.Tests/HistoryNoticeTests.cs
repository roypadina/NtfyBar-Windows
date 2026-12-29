using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using static NtfyBar.App.Tests.Ui;

namespace NtfyBar.App.Tests;

public sealed class HistoryNoticeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HistoryDamagePostsOnceAfterStartupAndStaysVisibleInHistory(bool damaged, bool archiveBlocked)
        => Run(() =>
        {
            const string title = "NtfyBar started a new message history";
            FileStream? held = null;
            using var app = new AppFixture(prepareHistory: (store, _) =>
            {
                File.WriteAllText(store.RecentPath, damaged ? "{" : "[]");
                if (archiveBlocked) held = File.Open(store.RecentPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
            using var archiveLock = held;
            Assert.Empty(app.Toasts);
            using var view = new HiddenView(new HistoryView(app.Model), HistoryWindow.Width0, HistoryWindow.Height0);

            // Set the startup flag here to test Tell without starting the tray or updater.
            typeof(AppModel).GetField("_started", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app.Model, true);
            app.Model.Engine.UpdateRules(new RulesFile());
            if (archiveBlocked)
            {
                Assert.Empty(app.Toasts);
                Assert.DoesNotContain(Words(view.Content), line => line.StartsWith(title, StringComparison.Ordinal));
                archiveLock!.Dispose();
                app.Model.Engine.History.Add(SettingsRules.Example(app.Config.Topics[0], null, "Example", 3).Message);
                app.Model.Engine.FlushHistory();
                Until(() => app.Toasts.Count > 0, "the history notice after the first save");
            }

            app.Model.Engine.UpdateRules(new RulesFile());
            if (!damaged)
            {
                Assert.Empty(app.Toasts);
                Assert.DoesNotContain(Words(view.Content), line => line.StartsWith(title, StringComparison.Ordinal));
                return;
            }
            var file = Path.GetFileName(Assert.Single(Directory.GetFiles(app.Store.Directory, "recent.dat.*.bak")));
            var body = $"The old file is damaged. It is kept as {file} in NtfyBar's folder.";
            var toast = Assert.Single(app.Toasts);
            Assert.Equal(title, toast.Title);
            Assert.Equal(body, toast.Body);
            var line = Assert.Single(Parts<TextBlock>(view.Content), part => part.Text == $"{title}. {body}");
            Assert.Equal(TextWrapping.Wrap, line.TextWrapping);
            Assert.Equal(TextTrimming.None, line.TextTrimming);
        });
}
