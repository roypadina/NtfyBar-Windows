using System.IO;
using System.Net.Http;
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
    /// <summary>What the app asked the server for besides listening.</summary>
    public IEnumerable<SentRequest> Sent => Server.Requests.Where(r => !r.Uri.AbsolutePath.EndsWith("/json", StringComparison.Ordinal));
    public FakePopups Popups { get; } = new();
    public List<ToastNotice> Toasts { get; } = [];
    public List<string> Clipboard { get; } = [];
    public List<string> Sounds { get; } = [];
    public List<string> Browsed { get; } = [];
    public List<string> Started { get; } = [];
    public List<string> Revealed { get; } = [];
    public AppConfig Config => Model.Engine.Config;

    public AppFixture(int? topics = 2, MadeUpServer? server = null, Action<AppConfig>? configure = null, AppModel.RegisterHotkey? registerKey = null,
        ClipboardContent? outgoingClipboard = null, ICommandRunner? commandRunner = null, HttpMessageHandler? handler = null,
        ISecretProtector? protector = null, Action<ConfigStore, AppConfig>? prepareHistory = null)
    {
        Store = new ConfigStore(Directory.CreateTempSubdirectory("ntfybar-app-tests-").FullName, protector);
        Server = server ?? new MadeUpServer();
        Model = new AppModel(Store, NullLog.Instance, Popups, handler ?? Server, commandRunner: commandRunner)
        {
            AskWindows = () => true,
            Toast = note => { Toasts.Add(note); return true; },
            ReadClipboard = () => outgoingClipboard,
            PutText = text => { Clipboard.Add(text); return true; },
            PlaySound = Sounds.Add,
            Browse = url => { Browsed.Add(url); return true; },
            StartFile = path => { Started.Add(path); return true; },
            RevealFile = Revealed.Add,
            RegisterKey = registerKey ?? HotKey.TryRegister,
        };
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
        prepareHistory?.Invoke(Store, Config);
        Assert.True(Model.Engine.Start());
    }

    private DirectoryInfo? _files;

    public string FileToSend(string name)
    {
        _files ??= Directory.CreateTempSubdirectory("ntfybar-send-tests-");
        var path = Path.Combine(_files.FullName, name);
        File.WriteAllText(path, "Example file");
        return path;
    }

    public void Dispose()
    {
        Model.Dispose();
        _files?.Delete(recursive: true);
        Directory.Delete(Store.Directory, recursive: true);
    }
}

internal sealed class FakePopups : IPopups
{
    public Dictionary<string, (PopupContent Content, AlertStyle Style, GroupRows Rows)> Visible { get; } = [];
    public int Count => Visible.Count;
    public void Show(PopupContent content, AlertStyle style, GroupRows rows, PopupReplay? replay = null, bool reopening = false) => Visible[content.Key] = (content, style, rows);
    public void ShowPreview(PopupUrgency urgency, AlertStyle style) { }
    public void Dismiss(string key) => Visible.Remove(key);
    public void DismissAll() => Visible.Clear();
}
