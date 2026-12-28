using System.IO;
using NtfyBar.Core;
using Pictures;

namespace NtfyBar.App.Tests;

/// <summary>Runs the model with a temporary store and the made-up server, without starting the tray app.</summary>
internal sealed class AppFixture : IDisposable
{
    public const string Address = "https://relay.example";
    public const string FirstName = "workshop";
    public const string FirstLabel = "Workshop";
    public const string SecondName = "garden";
    public const string SecondLabel = "Garden";

    public ConfigStore Store { get; }
    public MadeUpServer Server { get; }
    public AppModel Model { get; }
    public AppConfig Config => Model.Engine.Config;

    public AppFixture(int? topics = 2, MadeUpServer? server = null, Action<AppConfig>? configure = null)
    {
        Store = new ConfigStore(Directory.CreateTempSubdirectory("ntfybar-app-tests-").FullName);
        Server = server ?? new MadeUpServer();
        Model = new AppModel(Store, NullLog.Instance, Server) { AskWindows = () => true };
        Config.DownloadDir = Path.Combine(Store.Directory, "received");
        Config.Publish.Title = FirstLabel;
        if (topics is null) return;
        Assert.Equal("", Model.Update(c =>
        {
            var relay = new ServerConfig { Url = Address };
            c.Servers = [relay];
            if (topics > 0) c.Topics.Add(new TopicConfig { ServerId = relay.Id, Topic = FirstName, Label = FirstLabel });
            if (topics > 1) c.Topics.Add(new TopicConfig { ServerId = relay.Id, Topic = SecondName, Label = SecondLabel });
            configure?.Invoke(c);
        }));
        Assert.True(Model.Engine.Start());
    }

    public void Dispose()
    {
        Model.Dispose();
        Directory.Delete(Store.Directory, recursive: true);
    }
}
