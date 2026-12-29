using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.Core.Tests;

[Collection(PluginTestProcess.Alone)]
public sealed class PluginMarketplaceTests
{
    private const string Id = "com.example.demo";
    private const string Source = "https://market.example/marketplace.json";
    private const string Official = PluginSettings.OfficialMarketplace;

    [Theory]
    [InlineData("../x.js")]
    [InlineData("A:/x.js")]
    [InlineData("A:x.js")]
    [InlineData("x.js:evil")]
    [InlineData("a\\x.js")]
    [InlineData("//server/x.js")]
    [InlineData("x.js.")]
    [InlineData("x.js ")]
    [InlineData("CON.js")]
    [InlineData("LPT3.js")]
    [InlineData("nul.JS")]
    [InlineData("COM1.js")]
    public async Task HostilePathsNeverDownload(string file)
    {
        var (_, hash) = Package();
        hash[file] = new string('a', 64);
        var entry = Entry(hash);
        using var handler = new FakeHandler(_ => FakeHandler.Status(500));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://market.example/index.json")]
    [InlineData("file:///index.json")]
    [InlineData("https://user:password@market.example/index.json")]
    public async Task MarketplaceRequiresHttpsWithoutCredentials(string address)
    {
        using var handler = new FakeHandler(_ => FakeHandler.Status(500));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Fetch(client, address, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task VerifiedBytesStayInMemoryUntilConsentAndCannotBeTakenOverByAnotherMarketplace()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Change(p => p.Marketplaces.Add(Source));
        var (files, hashes) = Package();
        var entry = Entry(hashes);
        using var handler = Serve(files);
        using var client = new HttpClient(handler);
        var prepared = await Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None);
        Assert.False(Directory.Exists(Path.Combine(app.DirectoryPath, "Plugins")));
        Assert.Empty(app.Engine.Config.Plugins.Grants);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, req => Assert.Equal("raw.githubusercontent.com", req.Uri.Host));
        app.Plugins.Install(prepared);
        Assert.Equal(PluginState.Active, app.Plugins.Package(Id)!.State);
        Assert.False(app.Plugins.Package(Id)!.Verified);
        Assert.Equal(Source, app.Engine.Config.Plugins.InstalledFrom[Id]);
        Assert.Equal("Installed from a different marketplace", app.Plugins.InstallConflict(Id, Official));
        Assert.Equal("Conflicts with a bundled plugin", app.Plugins.InstallConflict("com.ntfybar.alert-card", Official));
        Assert.Equal("com.ntfybar.* plugins come only from the official marketplace", app.Plugins.InstallConflict("com.ntfybar.other", Source));
        Assert.True(await app.Condition(Id + ".test", app.Message()));

        files["main.js"] = Encoding.UTF8.GetBytes("function test() { return false; }");
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None));
        Assert.True(await app.Condition(Id + ".test", app.Message()));
        app.Plugins.Uninstall(app.Plugins.Package(Id)!);
        Assert.Null(app.Plugins.Package(Id));
        Assert.Empty(app.Engine.Config.Plugins.Grants);
    }

    [Fact]
    public async Task HashesManifestAndIndexMustAgreeAndDownloadsAreBounded()
    {
        var (files, hashes) = Package();
        using var handler = Serve(files);
        using var client = new HttpClient(handler);
        var entry = Entry(hashes);
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry with { Permissions = ["publish"] }, Source,
            "1.16.0", CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry with { Id = "com.example.other" }, Source,
            "1.16.0", CancellationToken.None));
        files["spare.js"] = [1];
        hashes["spare.js"] = Convert.ToHexString(SHA256.HashData(files["spare.js"]));
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None));
        files["main.js"] = new byte[PluginManifest.MaxFileBytes + 1];
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client,
            entry with { Source = entry.Source with { Path = "../elsewhere" } }, Source, "1.16.0", CancellationToken.None));
    }

    [Fact]
    public async Task LocalGrantsAreBoundToTheirSourceAndNewPermissionsNeedConsent()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("function test() { return true; }", []);
        app.Plugins.Change(p => p.Grants[Id] = new() { Source = "bundled" });
        Assert.Equal(PluginState.NeedsConsent, app.Plugins.Package(Id)!.State);
        Assert.DoesNotContain(Id + ".test", app.Engine.Dispatcher.Rules.Registry.Descriptors.Keys);
        app.Plugins.Consent(app.Plugins.Package(Id)!);
        Assert.True(await app.Condition(Id + ".test", app.Message()));
        package = app.Local("function test() { return true; }", ["history.read"]);
        Assert.Equal(PluginState.NeedsConsent, package.State);
        app.Plugins.Consent(package);
        package = app.Plugins.Package(Id)!;
        app.Plugins.SetEnabled(package, false);
        Assert.Equal(PluginState.Disabled, app.Plugins.Package(Id)!.State);
        app.Plugins.SetEnabled(app.Plugins.Package(Id)!, true);
        Assert.Equal(PluginState.Active, app.Plugins.Package(Id)!.State);
    }

    [Fact]
    public async Task InvalidPackagesAndProvidersDoNotTakeDownHealthyProviders()
    {
        using var app = new PluginIntegrationTests.Fixture();
        var package = app.Local("function test() { return true; }", [], popup: true);
        var notOfficial = app.LocalPackage("com.ntfybar.unofficial", "function test() { return false; }", []);
        Assert.Null(notOfficial);
        Assert.Contains(app.Plugins.Packages, p => p.Id == "com.ntfybar.unofficial" && p.State == PluginState.Invalid);
        app.Plugins.Consent(app.Plugins.Package(Id)!);
        Assert.True(await app.Condition(Id + ".test", app.Message()));
        await Assert.ThrowsAsync<ProviderException>(() => app.Action(Id + ".popup", app.Message()).AsTask());
        Assert.Contains("not defined", app.Plugins.Package(Id)!.RuntimeProblem);
        Assert.False(app.Engine.Dispatcher.Rules.Registry.Descriptors[Id + ".popup"].Available);
        Assert.True(await app.Condition(Id + ".test", app.Message()));
        Assert.Equal(1, app.Starts);

        var otherFolder = Path.Combine(app.DirectoryPath, "duplicate");
        Directory.CreateDirectory(otherFolder);
        File.Copy(Path.Combine(package.Folder, "plugin.json"), Path.Combine(otherFolder, "plugin.json"));
        File.Copy(Path.Combine(package.Folder, "main.js"), Path.Combine(otherFolder, "main.js"));
        app.Plugins.Change(p => p.LocalFolders.Add(otherFolder));
        Assert.Contains(app.Plugins.Packages, p => p.Folder == otherFolder && p.State == PluginState.Invalid);
    }

    [Fact]
    public void ManifestAndPopupMatchTheDeclaredLimits()
    {
        var (files, _) = Package();
        var manifest = PluginManifest.Read(files["plugin.json"]);
        Assert.Empty(manifest.Errors(Id, files.ToDictionary(p => p.Key, p => p.Value.Length), "1.16.0"));
        Assert.NotEmpty((manifest with { ApiVersion = 2 }).Errors(Id, null, "1.16.0"));
        Assert.NotEmpty((manifest with { MinAppVersion = "99.0" }).Errors(Id, null, "1.16.0"));
        Assert.NotEmpty((manifest with { Permissions = ["unknown"] }).Errors(Id, null, "1.16.0"));
        Assert.NotEmpty((manifest with { Files = ["plugin.json", "main.js", "MAIN.js"] }).Errors(Id, null, "1.16.0"));
        Assert.NotEmpty((manifest with { Permissions = ["publish"] }).Errors(Id, null, "1.16.0"));
        Assert.NotNull(manifest.ProviderError(new("com.other.demo", "condition", "Name", "Description", "test", null)));
        Assert.NotNull(manifest.ProviderError(new(Id + ".bad", "condition", "Name", "Description", "run()", null)));
        Assert.NotNull(manifest.ProviderError(new(Id + ".bad", "action", "Name", "Description", "test", [new("choice", "Choice", ParamKind.Choice, Choices: ["a", "a"])])));
        using var valid = JsonDocument.Parse("""{"title":"Demo","timeoutSec":30,"position":"topRight","level":"overFullScreen","blocks":[{"unknown":true},{"progress":0.5}]}""");
        var popup = PluginPopup.Parse(valid.RootElement);
        Assert.Equal(PopupPosition.TopRight, popup.Position);
        Assert.Equal(PopupLevel.OverFullScreen, popup.Level);
        Assert.Single(popup.Blocks);
        foreach (var json in new[] { """{"title":""}""", """{"title":"Demo","timeoutSec":-1}""",
                     """{"title":"Demo","position":"bottomLeft"}""", """{"title":"Demo","blocks":[{"progress":2}]}""",
                     """{"title":"Demo","buttons":[{"id":"a","label":"A"},{"id":"a","label":"B"}]}""" })
        {
            using var document = JsonDocument.Parse(json);
            Assert.Throws<ProviderException>(() => PluginPopup.Parse(document.RootElement));
        }
    }

    [Fact]
    public void LinkedFilesAndFoldersAreRefused()
    {
        if (OperatingSystem.IsWindows()) return; // The Windows test job may lack the symlink privilege.
        using var root = new TempDir();
        var folder = Path.Combine(root.Path, "plugin");
        Directory.CreateDirectory(folder);
        var outside = Path.Combine(root.Path, "outside.js");
        File.WriteAllText(outside, "function test() { return true; }");
        File.CreateSymbolicLink(Path.Combine(folder, "main.js"), outside);
        Assert.Throws<IOException>(() => PluginFiles.Read(folder, "main.js", 1024));
        var alias = Path.Combine(root.Path, "alias");
        Directory.CreateSymbolicLink(alias, folder);
        Assert.Throws<IOException>(() => PluginFiles.RequireDirectory(alias));
    }

    [Fact]
    public async Task AdvertisedVersionMustMatchAndInstallRejectsReplay()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Change(p => p.Marketplaces.Add(Source));
        var (files, hashes) = Package();
        using var client = new HttpClient(Serve(files));
        var entry = Entry(hashes);
        await Assert.ThrowsAsync<IOException>(() => Marketplace.Prepare(client, entry with { Version = "2.0" }, Source,
            "1.16.0", CancellationToken.None));
        var prepared = await Marketplace.Prepare(client, entry, Source, "1.16.0", CancellationToken.None);
        app.Plugins.Install(prepared);
        Assert.Throws<IOException>(() => app.Plugins.Install(prepared));
    }

    [Fact]
    public async Task MissingManifestDoesNotHideTheUninstallTarget()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Change(p => p.Marketplaces.Add(Source));
        var (files, hashes) = Package();
        using var client = new HttpClient(Serve(files));
        app.Plugins.Install(await Marketplace.Prepare(client, Entry(hashes), Source, "1.16.0", CancellationToken.None));
        var folder = app.Plugins.Package(Id)!.Folder;
        File.Delete(Path.Combine(folder, "plugin.json"));
        app.Engine.ReloadPlugins();
        app.Plugins.Uninstall(Assert.Single(app.Plugins.Packages, p => p.Folder == folder));
        Assert.False(Directory.Exists(folder));
        Assert.DoesNotContain(Id, app.Engine.Config.Plugins.Grants.Keys);
    }

    [Fact]
    public async Task AnInvalidIndexRowDoesNotHideHealthyEntries()
    {
        var (_, hashes) = Package();
        var healthy = JsonSerializer.Serialize(Entry(hashes), Json.Compact);
        using var client = new HttpClient(new FakeHandler(_ => FakeHandler.Json(
            $$"""{"plugins":[{"id":"com.example.broken","source":{} },{{healthy}}]}""")));
        var entries = await Marketplace.Fetch(client, Source, CancellationToken.None);
        Assert.Equal(Id, Assert.Single(entries).Id);
    }

    [Fact]
    public async Task StartupRollsBackUncommittedFilesAndRevokesInterruptedUninstalls()
    {
        using var app = new PluginIntegrationTests.Fixture();
        app.Plugins.Change(p => p.Marketplaces.Add(Source));
        var (files, hashes) = Package();
        using var client = new HttpClient(Serve(files));
        app.Plugins.Install(await Marketplace.Prepare(client, Entry(hashes), Source, "1.16.0", CancellationToken.None));

        var folder = app.Plugins.Package(Id)!.Folder;
        var parent = Path.GetDirectoryName(folder)!;
        var backup = Path.Combine(parent, ".backup-" + Id);
        var journal = Path.Combine(parent, ".operation-" + Id);
        var source = app.Plugins.Package(Id)!.Source;
        void RecordOperation(bool uninstall) => File.WriteAllText(journal, JsonSerializer.Serialize(new
        {
            operation = Guid.NewGuid(), uninstall, hadFiles = true, source,
        }, Json.Compact));

        app.Engine.Stop();
        RecordOperation(uninstall: false);
        Directory.Move(folder, backup);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "main.js"), "function test() { return false; }");
        Assert.True(app.Engine.Start());
        Assert.True(await app.Condition(Id + ".test", app.Message()));
        Assert.False(File.Exists(journal));
        Assert.False(Directory.Exists(backup));

        app.Engine.Stop();
        RecordOperation(uninstall: true);
        var data = Path.Combine(app.DirectoryPath, "PluginData");
        Directory.CreateDirectory(data);
        var blocked = Path.Combine(data, PluginManager.StorageName(Id, source));
        Directory.CreateDirectory(blocked);
        Assert.True(app.Engine.Start());
        Assert.False(Directory.Exists(folder));
        Assert.DoesNotContain(Id, app.Engine.Config.Plugins.Grants.Keys);
        Assert.True(File.Exists(journal));
        app.Engine.Stop();
        Directory.Delete(blocked);
        File.WriteAllText(blocked, "{}");
        Assert.True(app.Engine.Start());
        Assert.False(File.Exists(journal));
        Assert.False(File.Exists(blocked));
    }

    private static (Dictionary<string, byte[]> Files, Dictionary<string, string> Hashes) Package()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["main.js"] = Encoding.UTF8.GetBytes("function test() { return true; }"),
            ["plugin.json"] = Encoding.UTF8.GetBytes($$"""
                {"id":"{{Id}}","name":"Demo","version":"1.0","description":"Made-up package","apiVersion":1,
                 "entry":"main.js","files":["plugin.json","main.js"],"permissions":[],
                 "providers":[{"id":"{{Id}}.test","kind":"condition","name":"Check","description":"Check the trigger","function":"test"}]}
                """),
        };
        return (files, files.ToDictionary(p => p.Key, p => Convert.ToHexString(SHA256.HashData(p.Value))));
    }

    private static MarketplaceEntry Entry(Dictionary<string, string> hashes) =>
        new(Id, "Demo", "1.0", "Made-up package", [], new("github", "fake/demo", "main", "plugins/demo"), hashes);

    private static FakeHandler Serve(Dictionary<string, byte[]> files) => new(request =>
        files.TryGetValue(request.RequestUri!.Segments[^1], out var data)
            ? new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(data) } : FakeHandler.Status(404));
}
