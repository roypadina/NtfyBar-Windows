using System.Text;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

/// <summary>Settings changed by hand, by a script or by an agent while the app runs: the README promises that they apply without a restart.</summary>
public sealed class OutsideEditTests
{
    public static TheoryData<string, bool> Ways => new()
    {
        { "utf-8", false }, { "utf-8", true },
        { "utf-8 with a mark", false }, { "utf-8 with a mark", true }, // Windows PowerShell 5.1: Set-Content -Encoding UTF8
        { "utf-16", false }, { "utf-16", true },                       // Windows PowerShell 5.1: >
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task BothFilesApplyWhileTheAppRuns(string encoding, bool replaced)
    {
        using var dir = new TempDir();
        var (config, topic, _) = CoreCases.Setup();
        var store = new ConfigStore(dir.Path);
        store.SaveConfig(config);
        store.SaveRules(new RulesFile { Rules = [new Rule("Example rule") { TopicIds = [topic.Id] }] });
        using var engine = new Engine(store, handler: new FakeNtfy().Handler, clock: () => CoreCases.Now, reloadInterval: TimeSpan.FromMilliseconds(40));
        Assert.True(engine.Start());

        Edit(store.ConfigPath, "\"Builds\"", "\"בנייה \\\"nightly\\\"\"");
        Edit(store.RulesPath, "Example rule", "כלל חדש");
        await Until(() => engine.Config.Topics[0].Label == "בנייה \"nightly\"" && engine.Rules.Rules[0].Name == "כלל חדש");
        Assert.Equal(topic.Id, engine.Config.Topics[0].Id);

        // Half a file, as while an editor writes it: the last good settings stay, and the whole one counts again.
        var whole = File.ReadAllBytes(store.ConfigPath);
        File.WriteAllText(store.ConfigPath, "{ \"topics\": [");
        await Task.Delay(200);
        Assert.Equal(2, engine.Config.Topics.Count);
        File.WriteAllBytes(store.ConfigPath, whole);
        Edit(store.ConfigPath, "\"Other\"", "\"After\"");
        await Until(() => engine.Config.Topics[1].Label == "After");

        void Edit(string path, string from, string to)
        {
            var text = File.ReadAllText(path);
            Assert.Contains(from, text);
            Encoding how = encoding switch { "utf-16" => Encoding.Unicode, "utf-8" => new UTF8Encoding(false), _ => new UTF8Encoding(true) };
            var target = replaced ? path + ".new" : path;
            File.WriteAllText(target, text.Replace(from, to), how);
            if (replaced) File.Move(target, path, overwrite: true);
        }
    }

    /// <summary>The app looks at both files every second. That must never be why a script cannot write, or the app cannot read.</summary>
    [Fact]
    public void ReadingDoesNotGetInAWritersWay()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        File.WriteAllText(path, "{}");
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        Assert.Equal("{}"u8.ToArray(), ConfigStore.ReadSettingsBytes(path));
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }
}
