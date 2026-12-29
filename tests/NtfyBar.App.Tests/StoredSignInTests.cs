using System.IO;
using System.Security.Cryptography;
using System.Text;
using NtfyBar.Core;

namespace NtfyBar.App.Tests;

public sealed class StoredSignInTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ntfybar-app-tests-");

    /// <summary>A copy from before the setup existed keeps its sign-in, with the encryption Windows really does.</summary>
    [Theory]
    [InlineData("basic", "pass")]
    [InlineData("token", "token")]
    public void AnEarlierSignInIsConvertedAndStaysWithItsServer(string type, string field)
    {
        var earlier = "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes("example-secret"), null, DataProtectionScope.CurrentUser));
        var store = new ConfigStore(_folder.FullName, new DpapiProtector());
        File.WriteAllText(store.ConfigPath, $$$"""
            {"schemaVersion":1,"servers":[{"id":"3c9cf849-b38c-4576-a308-851204075503","url":"https://relay.example","auth":{"type":"{{{type}}}","user":"example-user","{{{field}}}":"{{{earlier}}}"}}],
             "topics":[{"id":"5b1d5a0e-9d0f-4f0c-8a63-5f5df1a2b111","serverId":"3c9cf849-b38c-4576-a308-851204075503","topic":"example-topic","label":"Example"}]}
            """);
        using (var engine = new Engine(store, handler: new Pictures.MadeUpServer())) Assert.True(engine.Start());

        var saved = File.ReadAllText(store.ConfigPath);
        Assert.DoesNotContain(earlier, saved);
        Assert.DoesNotContain("example-secret", saved);
        var auth = store.LoadConfig()!.Servers.Single().Auth;
        Assert.Equal("example-secret", type == "basic" ? auth.Pass : auth.Token);
        Assert.Equal("example-topic", store.LoadConfig()!.Topics.Single().Topic);

        File.WriteAllText(store.ConfigPath, saved.Replace("https://relay.example", "https://other.example"));
        Assert.Null(store.LoadConfig()!.Servers.Single().Auth.HeaderValue);
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
