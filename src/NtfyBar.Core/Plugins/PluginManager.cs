using System.Diagnostics;
using System.Text.Json;

namespace NtfyBar.Core;

public enum PluginState { Active, NeedsConsent, Disabled, Invalid }

public sealed class PluginPackage
{
    internal PluginPackage(string id, string folder, string source, bool verified)
        => (Id, Folder, Source, Verified) = (id, folder, source, verified);

    public string Id { get; internal set; }
    public string Folder { get; }
    public string Source { get; }
    public bool Verified { get; internal set; }
    public PluginManifest? Manifest { get; internal set; }
    public PluginState State => RuntimeInvalid ? PluginState.Invalid : RuntimeDisabled ? PluginState.Disabled : InitialState;
    public string[] Errors { get; internal set; } = [];
    public string? RuntimeProblem { get; internal set; }
    internal PluginState InitialState { get; set; } = PluginState.Invalid;
    internal volatile bool RuntimeDisabled, RuntimeInvalid;
    internal byte[] Script { get; set; } = [];
    internal long Revision { get; set; }
    internal int Strikes { get; set; }
    internal double BudgetSeconds { get; set; }
    internal Queue<(long When, double Seconds)> Budget { get; } = new();
}

public sealed partial class PluginManager : IDisposable
{
    private const string Bundled = "bundled", Installed = "installed";
    private const string ResourcePrefix = "BundledPlugins/";
    private readonly Engine _engine;
    private readonly ProviderRegistry _registry;
    private readonly PluginSupervisor _supervisor;
    private readonly object _state = new();
    private readonly RateLimiter _open = new();
    private volatile PluginPackage[] _packages = [];
    private volatile string? _hostProblem;
    private string? _settingsSnapshot;
    private long _revision;

    internal PluginManager(Engine engine, Func<IPluginProcess> start)
    {
        _engine = engine;
        _registry = engine.Dispatcher.Rules.Registry;
        _supervisor = new(start);
    }

    public IReadOnlyList<PluginPackage> Packages => _packages;
    public string? HostProblem => _hostProblem;
    public bool HasActive => _hostProblem is null && _packages.Any(p => p.State == PluginState.Active);
    public IEnumerable<ProviderDescriptor> Cards => _registry.Catalog(ProviderKind.Action)
        .Where(p => p.Available && p.IsPluginCard && p.PackageId is { } id && Package(id) is { State: PluginState.Active } && _hostProblem is null);

    private string InstalledDirectory => Path.Combine(_engine.Store.Directory, "Plugins");
    private string DataDirectory => Path.Combine(_engine.Store.Directory, "PluginData");
    private string Version => typeof(Engine).Assembly.GetName().Version!.ToString();

    public PluginPackage? Package(string id) => _packages.FirstOrDefault(p => p.Id == id && p.Manifest is not null && p.InitialState != PluginState.Invalid);

    public static bool Granted(PluginPackage package, PluginSettings settings, string permission)
        => package.Manifest?.Permissions.Contains(permission) == true
        && settings.Grants.TryGetValue(package.Id, out var grant) && grant.Source == package.Source
        && grant.Consented.Contains(permission) && grant.Permissions.Contains(permission);

    internal bool Reload(bool force = false)
    {
        var settings = _engine.Config.Plugins;
        var snapshot = JsonSerializer.Serialize(settings, Json.Compact);
        if (!force && snapshot == _settingsSnapshot) return false;
        if (_settingsSnapshot is null) RecoverInstalls();
        _settingsSnapshot = snapshot;
        lock (_state)
        {
            _packages = [];
            _hostProblem = null;
            _supervisor.Reset();
        }
        _registry.RemovePluginProviders();
        var packages = new List<PluginPackage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var assembly = typeof(PluginManager).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Select(name => (Name: name, Path: name.Replace('\\', '/')))
            .Where(resource => resource.Path.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .GroupBy(resource => resource.Path[ResourcePrefix.Length..].Split('/')[0], StringComparer.Ordinal);
        foreach (var group in resources.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var names = group.ToDictionary(resource => resource.Path[(resource.Path.LastIndexOf('/') + 1)..],
                resource => resource.Name, StringComparer.Ordinal);
            Add(group.Key, group.Key, Bundled, true, name =>
            {
                using var stream = assembly.GetManifestResourceStream(names[name])!;
                return PluginFiles.Read(stream, PluginManifest.MaxFileBytes);
            }, name =>
            {
                if (!names.TryGetValue(name, out var resource)) return null;
                using var stream = assembly.GetManifestResourceStream(resource)!;
                return checked((int)stream.Length);
            });
        }

        foreach (var folder in Folders(InstalledDirectory)) LoadFolder(folder, Installed);
        foreach (var raw in settings.LocalFolders.OfType<string>())
        {
            string path;
            try
            {
                if (!Path.IsPathFullyQualified(raw)) continue;
                if (OperatingSystem.IsWindows() && raw.Replace('/', '\\') is var windowsPath &&
                    (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal) || windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal))) continue;
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                PluginFiles.RequireDirectory(path);
            }
            catch (Exception ex) when (PluginFiles.StorageError(ex)) { continue; }
            if (File.Exists(Path.Combine(path, "plugin.json"))) LoadFolder(path, "local:" + path);
            else foreach (var folder in Folders(path)) LoadFolder(folder, "local:" + folder);
        }
        _packages = packages.ToArray();
        return true;

        void LoadFolder(string folder, string source)
        {
            var name = Path.GetFileName(folder);
            Add(name, folder, source, source == Installed && settings.InstalledFrom.GetValueOrDefault(name) == PluginSettings.OfficialMarketplace,
                file => PluginFiles.Read(folder, file, PluginManifest.MaxFileBytes), file =>
                {
                    try { return (int)Math.Min(PluginFiles.Size(folder, file), int.MaxValue); }
                    catch (Exception ex) when (PluginFiles.StorageError(ex)) { return null; }
                });
        }

        void Add(string folderName, string folder, string source, bool verified, Func<string, byte[]> read, Func<string, int?> size)
        {
            var package = new PluginPackage(folderName, folder, source, verified);
            packages.Add(package);
            try
            {
                var manifest = PluginManifest.Read(read("plugin.json"));
                package.Manifest = manifest;
                package.Id = manifest.Id;
                var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var name in manifest.Files.Where(PluginManifest.SafeFileName).Distinct(StringComparer.Ordinal))
                    if (size(name) is { } n) sizes[name] = n;
                var problems = manifest.Errors(source.StartsWith("local:", StringComparison.Ordinal) ? null : folderName, sizes, Version);
                if (!verified && manifest.Reserved) problems.Add("the NtfyBar name and com.ntfybar.* ids are reserved for official plugins");
                if (problems.Count == 0 && !seen.Add(manifest.Id)) problems.Add($"another package with the id {manifest.Id} is already loaded");
                if (problems.Count > 0)
                {
                    package.Errors = problems.ToArray();
                    return;
                }

                package.Revision = ++_revision;
                var grant = settings.Grants.GetValueOrDefault(manifest.Id);
                package.InitialState = settings.DisabledIds.Contains(manifest.Id) ? PluginState.Disabled
                    : grant is null || grant.Source != source || !manifest.Permissions.All(grant.Consented.Contains)
                        ? PluginState.NeedsConsent : PluginState.Active;
                if (package.InitialState != PluginState.Active) return;
                package.Script = read(manifest.Entry);
                foreach (var provider in manifest.Providers)
                {
                    var error = manifest.ProviderError(provider);
                    if (error is null && _registry.Descriptors.ContainsKey(provider.Id)) error = "duplicate provider id";
                    if (error is not null)
                    {
                        problems.Add($"provider {provider?.Id} skipped: {error}");
                        continue;
                    }
                    Register(package, provider!);
                }
                package.Errors = problems.ToArray();
            }
            catch (Exception ex) when (PluginFiles.StorageError(ex) || ex is JsonException or KeyNotFoundException)
            {
                package.InitialState = PluginState.Invalid;
                package.Errors = ["plugin.json is not valid, or a package file could not be read"];
            }
        }
    }

    private static IEnumerable<string> Folders(string directory)
    {
        try
        {
            PluginFiles.RequireDirectory(directory);
            return Directory.Exists(directory)
                ? Directory.GetDirectories(directory).Where(p => !Path.GetFileName(p).StartsWith('.')
                    && File.Exists(Path.Combine(p, "plugin.json"))).Order(StringComparer.Ordinal).ToArray() : [];
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { return []; }
    }

    private void Register(PluginPackage package, PluginManifest.Provider provider)
    {
        var kind = provider.Kind == "condition" ? ProviderKind.Condition : ProviderKind.Action;
        var descriptor = new ProviderDescriptor(provider.Id, kind, provider.Name, provider.Description, provider.Parameters, package.Id,
            IsPluginCard: kind == ProviderKind.Action && package.Manifest?.Popup is not null);
        if (kind == ProviderKind.Condition)
            _registry.RegisterPluginCondition(descriptor, async (context, parameters, token) =>
                (await Run(package, provider.Function, "condition", context, parameters, token)).GetBoolean());
        else
            _registry.RegisterPluginAction(descriptor, async (context, parameters, token) =>
            {
                var result = await Run(package, provider.Function, "action", context, parameters, token);
                return Popup(package, context, result) is { } popup ? new([new Effect.PluginPopup(popup)]) : new ActionOutput();
            });
    }

    private bool Active(PluginPackage package) => _hostProblem is null && package.State == PluginState.Active
        && ReferenceEquals(package, Package(package.Id));

    private bool Allowed(PluginPackage package, string permission) =>
        Active(package) && Granted(package, _engine.Config.Plugins, permission);

    public bool CanShow(PopupContent content) => content.Plugin is { } reference
        && Package(reference.PluginId) is { } package && package.Revision == reference.Revision && Allowed(package, "ui");

    private PopupContent? Popup(PluginPackage package, ProviderContext context, JsonElement response, string? key = null)
    {
        var popup = response.Field("popup");
        if (popup.Null()) return null;
        if (!Allowed(package, "ui") || package.Manifest?.Popup is null) throw new ProviderException("needs the ui permission");
        return PluginPopup.Parse(popup).Content(package.Id, package.Manifest.Name, package.Revision, context, key);
    }

    internal async ValueTask<PopupContent?> PopupAction(PopupContent content, string button, ProviderContext context, CancellationToken token)
    {
        if (content.Plugin is not { } reference || Package(reference.PluginId) is not { } package
            || reference.Revision != package.Revision || !Allowed(package, "ui")
            || !content.Buttons.Any(b => b.Action is PopupAction.Plugin p && p.ButtonId == button))
            return null;
        try
        {
            var result = await Run(package, "onPopupAction", "button", context, new { button, reference.State }, token);
            return Popup(package, context, result, content.Key);
        }
        catch (ProviderException) { return null; }
    }

    private async ValueTask<JsonElement> Run(PluginPackage package, string hook, string mode, ProviderContext context,
        object parameters, CancellationToken token)
    {
        if (!Active(package)) throw new ProviderException(package.RuntimeProblem ?? _hostProblem ?? "the plugin is not loaded");
        var config = _engine.Config;
        var redactor = new PluginRedactor(config);
        var input = new { message = redactor.Message(context.Message), topic = redactor.Topic(context.Topic) };
        var grants = package.Manifest!.Permissions.Where(p => Granted(package, config.Plugins, p)).Order(StringComparer.Ordinal).ToArray();
        var args = mode == "button"
            ? new[] { PluginWire.Value(input), PluginWire.Value(parameters).Field("button"), PluginWire.Value(parameters).Field("state") }
            : new[] { PluginWire.Value(input), PluginWire.Value(parameters) };
        var invocation = new PluginInvocation(package.Id, package.Revision, package.Script, grants, hook, mode, PluginWire.Value(args), context.Preview);
        return await _supervisor.Run(invocation, () => Active(package), (method, values, ct) =>
            _engine.OnPluginContext(() => Bridge(package, context.Topic.Id, method, values, context.Preview), ct),
            (problem, elapsed, strike) => Report(package, hook, problem, elapsed, strike), token);
    }

    private void Report(PluginPackage package, string hook, string? problem, double elapsed, bool strike)
    {
        var changed = false;
        lock (_state)
        {
            if (!Active(package)) return;
            while (package.Budget.TryPeek(out var earlier) && Stopwatch.GetElapsedTime(earlier.When) >= TimeSpan.FromMinutes(1))
                package.BudgetSeconds -= package.Budget.Dequeue().Seconds;
            if (elapsed > 0)
            {
                package.Budget.Enqueue((Stopwatch.GetTimestamp(), elapsed));
                package.BudgetSeconds += elapsed;
            }
            if (strike) package.Strikes++;
            if (elapsed == 0 && problem is not null)
            {
                _hostProblem = problem;
                changed = true;
            }
            else if (package.Strikes >= 3 || package.BudgetSeconds > 5)
            {
                package.RuntimeDisabled = true;
                package.RuntimeProblem = package.Strikes >= 3
                    ? "disabled after repeated timeouts (reload plugins to retry)"
                    : "used more than 5 s in a minute (reload plugins to retry)";
                changed = true;
            }
            else if (problem is not null && package.RuntimeProblem != problem)
            {
                package.RuntimeProblem = problem;
                if (problem == "script failed to load") package.RuntimeInvalid = true;
                changed = true;
            }
            if (_hostProblem is { } hostProblem)
                foreach (var affected in _packages.Where(p => p.InitialState == PluginState.Active))
                    _registry.SetPluginProblem(affected.Id, hostProblem);
            else if (package.State != PluginState.Active)
                _registry.SetPluginProblem(package.Id, package.RuntimeProblem!);
            else if (problem == $"function {hook} is not defined")
                foreach (var provider in package.Manifest!.Providers.OfType<PluginManifest.Provider>().Where(p => p.Function == hook))
                    _registry.SetPluginProblem(package.Id, problem, provider.Id);
        }
        if (changed) _engine.PluginStatusChanged();
    }

    public void Consent(PluginPackage package)
    {
        if (Package(package.Id) != package || package.State != PluginState.NeedsConsent || package.Manifest is not { } manifest)
            throw new IOException("The plugin changed. Review its permissions again.");
        Change(p => Grant(p, manifest, package.Source));
    }

    private static void Grant(PluginSettings settings, PluginManifest manifest, string source)
    {
        settings.Grants[manifest.Id] = new() { Permissions = [.. manifest.Permissions], Consented = [.. manifest.Permissions], Source = source };
        settings.DisabledIds.RemoveAll(id => id == manifest.Id);
    }

    public void SetPermission(PluginPackage package, string permission, bool granted)
    {
        if (Package(package.Id) != package || package.Manifest?.Permissions.Contains(permission) != true) return;
        Change(p =>
        {
            if (!p.Grants.TryGetValue(package.Id, out var grant) || grant.Source != package.Source
                || !grant.Consented.Contains(permission)) return;
            grant.Permissions.RemoveAll(value => value == permission);
            if (granted) grant.Permissions.Add(permission);
        });
    }

    public void SetEnabled(PluginPackage package, bool enabled)
    {
        if (Package(package.Id) != package) return;
        Change(p =>
        {
            p.DisabledIds.RemoveAll(id => id == package.Id);
            if (!enabled) p.DisabledIds.Add(package.Id);
        });
        if (enabled && package.RuntimeDisabled) _engine.ReloadPlugins();
    }

    public void Change(Action<PluginSettings> update)
    {
        var config = _engine.Config.Clone();
        update(config.Plugins);
        _engine.UpdateConfig(config);
    }

    internal void Stop()
    {
        lock (_state)
        {
            _packages = [];
            _settingsSnapshot = null;
            _supervisor.Reset();
        }
        _registry.RemovePluginProviders();
    }

    public void Dispose() => Stop();
}
