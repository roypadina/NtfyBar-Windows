using System.Diagnostics;
using System.Runtime.CompilerServices;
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
    public bool IsInstalled => Source.StartsWith("installed:", StringComparison.Ordinal);
    internal string StorageName => PluginManager.StorageName(Id, Source);
    internal PluginSupervisor.Owner Owner => new(Id, Source, Revision);
    public PluginManifest? Manifest { get; internal set; }
    public PluginState State => RuntimeInvalid ? PluginState.Invalid : RuntimeDisabled ? PluginState.Disabled : InitialState;
    public string[] Errors { get; internal set; } = [];
    public string? RuntimeProblem { get; internal set; }
    internal PluginState InitialState { get; set; } = PluginState.Invalid;
    internal volatile bool RuntimeDisabled, RuntimeInvalid;
    internal byte[] Script { get; set; } = [];
    internal byte[] ManifestBytes { get; set; } = [];
    internal string[] EffectiveGrants { get; set; } = [];
    internal long Revision { get; set; }
    internal int Strikes { get; set; }
    internal double BudgetSeconds { get; set; }
    internal Queue<(long When, double Seconds)> Budget { get; } = new();
    internal HashSet<string> MissingHooks { get; } = new(StringComparer.Ordinal);
}

public enum PluginButtonOutcome { Failed, Close, Replace }

public sealed record PluginButtonResult(PluginButtonOutcome Outcome, PopupContent? Content = null)
{
    public bool Succeeded => Outcome != PluginButtonOutcome.Failed;
    public static PluginButtonResult Failed { get; } = new(PluginButtonOutcome.Failed);
    public static PluginButtonResult Close { get; } = new(PluginButtonOutcome.Close);
}

internal sealed record PluginTrigger(Guid Id, Guid ServerId, string Name, Uri? Address, string? HistoryAddress,
    long Order, long ArrivalOrder, long Time, bool Preview)
{
    internal static PluginTrigger Capture(ProviderContext context)
    {
        var topic = context.Topic;
        var item = context.Message;
        var server = context.Preview ? topic.ServerId : item.Message.ServerId;
        var name = context.Preview || item.Ntfy.Topic.Length == 0 ? topic.Topic : item.Ntfy.Topic;
        var address = context.Preview ? null : item.ServerAddress;
        return new(topic.Id, server, name, ServerConfig.ValidatedUri(address) ?? context.Config.Server(server)?.BaseUri,
            address, item.Order, item.ArrivalOrder, item.Ntfy.Time, context.Preview);
    }

    internal bool Current(AppConfig config) => config.Topic(Id) is { Enabled: true } topic
        && topic.ServerId == ServerId && topic.Topic == Name && Equals(config.Server(ServerId)?.BaseUri, Address);

    internal bool Includes(RecentItem row) =>
        HistoryAddress is not null && row.ServerAddress == HistoryAddress && row.Ntfy.Topic == Name && Reached(row);

    /// <summary>The row was there when the trigger arrived.</summary>
    internal bool Reached(RecentItem row) =>
        (ArrivalOrder > 0 && row.ArrivalOrder > 0 ? row.ArrivalOrder <= ArrivalOrder
            : Order > 0 ? row.Order <= Order
            : row.Ntfy.Time < Time);
}

public sealed partial class PluginManager : IDisposable
{
    private const string Bundled = "bundled", Installed = "installed:";
    private const string ResourcePrefix = "BundledPlugins/";
    private readonly Engine _engine;
    private readonly ProviderRegistry _registry;
    private readonly PluginSupervisor _supervisor;
    private readonly object _state = new();
    private readonly RateLimiter _open = new();
    private readonly ConditionalWeakTable<PopupContent.PluginRef, PluginTrigger> _popupTriggers = new();
    private readonly ConditionalWeakTable<RecentItem, PluginTrigger> _arrivals = new();
    private volatile PluginPackage[] _packages = [];
    private volatile string? _hostProblem;
    private string? _settingsSnapshot;
    private long _revision;

    internal PluginManager(Engine engine, PluginLaunch start)
    {
        _engine = engine;
        _registry = engine.Dispatcher.Rules.Registry;
        _supervisor = new(start);
    }

    public IReadOnlyList<PluginPackage> Packages => _packages;
    public string? HostProblem => _hostProblem;
    public bool HasActive => _packages.Any(Active);
    public IEnumerable<ProviderDescriptor> Cards => _registry.Catalog(ProviderKind.Action)
        .Where(p => p.Available && p.IsPluginCard && p.PackageId is { } id && Package(id) is { } package && Allowed(package, "ui"));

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
        if (_settingsSnapshot is null) RecoverInstalls(settings);
        PruneSources(settings);
        _settingsSnapshot = JsonSerializer.Serialize(settings, Json.Compact);
        var previous = _packages;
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

        var installedIds = Folders(InstalledDirectory, installed: true).Select(Path.GetFileName)
            .Concat(settings.InstalledFrom.Keys).OfType<string>().Where(PluginManifest.ValidId).Distinct(StringComparer.Ordinal);
        foreach (var id in installedIds)
            if (settings.InstalledFrom.ContainsKey(id) || !File.Exists(InstallPath("operation", id)))
                LoadFolder(Path.Combine(InstalledDirectory, id), Installed + settings.InstalledFrom.GetValueOrDefault(id));
        foreach (var path in LocalRoots(settings))
        {
            try { PluginFiles.RequireDirectory(path); }
            catch (Exception ex) when (PluginFiles.StorageError(ex)) { continue; }
            if (File.Exists(Path.Combine(path, "plugin.json"))) LoadFolder(path, "local:" + path);
            else foreach (var folder in Folders(path)) LoadFolder(folder, "local:" + folder);
        }

        foreach (var package in packages.Where(p => p.InitialState != PluginState.Invalid).ToArray())
        {
            if (packages.Any(other => other.InitialState != PluginState.Invalid && PluginManifest.NestedIds(package.Id, other.Id)))
                package.Errors = [.. package.Errors, "another installed package has an overlapping id"];
        }
        lock (_state)
        {
            for (var i = 0; i < packages.Count; i++)
            {
                var candidate = packages[i];
                if (candidate.Errors.Contains("another installed package has an overlapping id"))
                    candidate.InitialState = PluginState.Invalid;
                if (candidate.InitialState != PluginState.Active) continue;
                var old = !force ? previous.FirstOrDefault(p =>
                    p.Id == candidate.Id && p.Source == candidate.Source && p.InitialState == PluginState.Active
                    && p.ManifestBytes.AsSpan().SequenceEqual(candidate.ManifestBytes)
                    && p.Script.AsSpan().SequenceEqual(candidate.Script)
                    && p.EffectiveGrants.SequenceEqual(candidate.EffectiveGrants)) : null;
                packages[i] = old ?? candidate;
            }
            _packages = packages.ToArray();
            _hostProblem = null;
            if (force) _supervisor.Reset();
            else _supervisor.Retain(_packages.Where(p => p.State == PluginState.Active).Select(p => p.Owner).ToHashSet());
            _registry.RemovePluginProviders();
            foreach (var package in _packages.Where(p => p.InitialState == PluginState.Active))
                foreach (var provider in package.Manifest!.Providers.OfType<PluginManifest.Provider>())
                    if (package.Manifest.ProviderError(provider) is null && !_registry.Descriptors.ContainsKey(provider.Id))
                    {
                        Register(package, provider);
                        if (package.MissingHooks.Contains(provider.Function))
                            _registry.SetPluginProblem(package.Id, $"function {provider.Function} is not defined", provider.Id);
                    }
            foreach (var package in _packages.Where(p => p.InitialState == PluginState.Active && p.State != PluginState.Active))
                _registry.SetPluginProblem(package.Id, package.RuntimeProblem!);
        }
        return true;

        void LoadFolder(string folder, string source)
        {
            var name = Path.GetFileName(folder);
            Add(name, folder, source, source == Installed + PluginSettings.OfficialMarketplace,
                file =>
                {
                    if (source.StartsWith(Installed, StringComparison.Ordinal)) PluginFiles.RequireDirectory(InstalledDirectory);
                    return PluginFiles.Read(folder, file, PluginManifest.MaxFileBytes);
                }, file =>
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
                var manifestBytes = read("plugin.json");
                var manifest = PluginManifest.Read(manifestBytes);
                package.Manifest = manifest;
                package.ManifestBytes = manifestBytes;
                if (!package.IsInstalled) package.Id = manifest.Id;
                var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var name in manifest.Files.Where(PluginManifest.SafeFileName).Distinct(StringComparer.Ordinal))
                    if (size(name) is { } n) sizes[name] = n;
                var problems = manifest.Errors(source.StartsWith("local:", StringComparison.Ordinal) ? null : folderName, sizes, Version);
                if (package.IsInstalled)
                {
                    if (!settings.Marketplaces.Contains(source[Installed.Length..]))
                        problems.Add("the marketplace source was removed");
                    package.Verified = false;
                    if (!CheckReceipt(settings, package, manifest, manifestBytes, read))
                        problems.Add("installed files could not be verified against the downloaded package");
                    else package.Verified = verified;
                }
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
                if (!package.IsInstalled) package.Script = read(manifest.Entry);
                package.EffectiveGrants = manifest.Permissions.Where(p => Granted(package, settings, p)).Order(StringComparer.Ordinal).ToArray();
                var providerIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var provider in manifest.Providers)
                {
                    var error = manifest.ProviderError(provider);
                    if (error is null && !providerIds.Add(provider.Id)) error = "duplicate provider id";
                    if (error is not null)
                    {
                        problems.Add($"provider {provider?.Id} skipped: {error}");
                        continue;
                    }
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

    private static IEnumerable<string> LocalRoots(PluginSettings settings)
    {
        foreach (var raw in settings.LocalFolders.OfType<string>())
        {
            string path;
            try
            {
                if (!Path.IsPathFullyQualified(raw)) continue;
                if (OperatingSystem.IsWindows() && raw.Replace('/', '\\') is var windowsPath &&
                    (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal) || windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal))) continue;
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch (Exception ex) when (PluginFiles.StorageError(ex)) { continue; }
            yield return path;
        }
    }

    private static IEnumerable<string> Folders(string directory, bool installed = false)
    {
        try
        {
            PluginFiles.RequireDirectory(directory);
            return Directory.Exists(directory)
                ? Directory.GetDirectories(directory).Where(p => !Path.GetFileName(p).StartsWith('.')
                    && (installed || File.Exists(Path.Combine(p, "plugin.json")))).Order(StringComparer.Ordinal).ToArray() : [];
        }
        catch (Exception ex) when (PluginFiles.StorageError(ex)) { return []; }
    }

    // Called at admission, before dispatch waits on another message.
    internal void CaptureArrival(RecentItem item, AppConfig config)
        => _arrivals.GetValue(item, message => PluginTrigger.Capture(new(message, message.Message.Topic, config)));

    internal bool IsCurrentArrival(RecentItem item, AppConfig config) =>
        _arrivals.TryGetValue(item, out var trigger) && trigger.Current(config);

    private PluginTrigger Trigger(ProviderContext context) =>
        !context.Preview && _arrivals.TryGetValue(context.Message, out var trigger) ? trigger : PluginTrigger.Capture(context);

    private void Register(PluginPackage package, PluginManifest.Provider provider)
    {
        var kind = provider.Kind == "condition" ? ProviderKind.Condition : ProviderKind.Action;
        var descriptor = new ProviderDescriptor(provider.Id, kind, provider.Name, provider.Description, provider.Parameters, package.Id,
            IsPluginCard: kind == ProviderKind.Action && package.Manifest?.Popup is not null);
        if (kind == ProviderKind.Condition)
            _registry.RegisterPluginCondition(descriptor, async (context, parameters, token) =>
                (await Run(package, provider.Function, "condition", context, Trigger(context),
                    Parameters(provider, parameters), token)).GetBoolean());
        else
            _registry.RegisterPluginAction(descriptor, async (context, parameters, token) =>
            {
                var trigger = Trigger(context);
                var result = await Run(package, provider.Function, "action", context, trigger, Parameters(provider, parameters), token);
                return Popup(package, context, trigger, result) is { } popup ? new([new Effect.PluginPopup(popup)]) : new ActionOutput();
            });
    }

    private static Dictionary<string, JsonElement> Parameters(PluginManifest.Provider provider,
        IReadOnlyDictionary<string, JsonElement> saved)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var spec in provider.Parameters ?? [])
        {
            if (spec is null || !saved.TryGetValue(spec.Key, out var value)) continue;
            var valid = spec.Kind switch
            {
                ParamKind.Text => value.ValueKind == JsonValueKind.String,
                ParamKind.Number => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
                ParamKind.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                ParamKind.Topic => Guid.TryParse(value.Text(), out _),
                ParamKind.Choice => value.Text() is { } choice && spec.Choices?.Contains(choice) == true,
                _ => false,
            };
            if (valid) result[spec.Key] = value;
        }
        return result;
    }

    private bool Current(PluginTrigger trigger, RecentItem message) =>
        trigger.Current(_engine.Config) && !_engine.History.IsDeleted(message.Key);

    private bool Active(PluginPackage package)
    {
        var settings = _engine.Config.Plugins;
        return package.State == PluginState.Active && ReferenceEquals(package, Package(package.Id))
            && !settings.DisabledIds.Contains(package.Id) && settings.Grants.TryGetValue(package.Id, out var grant)
            && grant.Source == package.Source && package.Manifest!.Permissions.All(grant.Consented.Contains)
            && (!package.IsInstalled || settings.Marketplaces.Contains(package.Source[Installed.Length..]));
    }

    private bool Allowed(PluginPackage package, string permission) =>
        Active(package) && package.EffectiveGrants.Contains(permission) && Granted(package, _engine.Config.Plugins, permission);

    public bool CanShow(PopupContent content) => content.Plugin is { } reference
        && Package(reference.PluginId) is { } package && package.Revision == reference.Revision && Allowed(package, "ui")
        && _popupTriggers.TryGetValue(reference, out var trigger)
        && (trigger.Preview || trigger.Current(_engine.Config) && content.MessageId is { } id
            && !_engine.History.IsDeleted(new(trigger.Id, id)));

    private PopupContent? Popup(PluginPackage package, ProviderContext context, PluginTrigger trigger, JsonElement response, string? key = null)
    {
        var popup = response.Field("popup");
        if (popup.Null()) return null;
        if (!Allowed(package, "ui") || package.Manifest?.Popup is null) throw new ProviderException("needs the ui permission");
        if (!context.Preview && !Current(trigger, context.Message)) throw new ProviderException("the topic changed");
        var content = PluginPopup.Parse(popup).Content(package.Id, package.Manifest.Name, package.Revision, context, key);
        if (content.Plugin is { } reference) _popupTriggers.Add(reference, trigger);
        return content;
    }

    internal async ValueTask<PluginButtonResult> RunPopupAction(PopupContent content, string button, ProviderContext context, CancellationToken token)
    {
        if (!CanShow(content) || content.Plugin is not { } reference || Package(reference.PluginId) is not { } package
            || !_popupTriggers.TryGetValue(reference, out var trigger) || trigger.Preview || context.Topic.Id != trigger.Id
            || !content.Buttons.Any(b => b.Action is PopupAction.Plugin p && p.ButtonId == button))
            return PluginButtonResult.Failed;
        try
        {
            var result = await Run(package, "onPopupAction", "button", context, trigger, new { button, reference.State }, token);
            return Popup(package, context, trigger, result, content.Key) is { } replacement
                ? new(PluginButtonOutcome.Replace, replacement) : PluginButtonResult.Close;
        }
        catch (Exception ex) when (ex is ProviderException or OperationCanceledException) { return PluginButtonResult.Failed; }
    }

    private async ValueTask<JsonElement> Run(PluginPackage package, string hook, string mode, ProviderContext context,
        PluginTrigger trigger, object parameters, CancellationToken token)
    {
        bool Available() => Active(package) && _engine.PluginCallsAllowed && (context.Preview || Current(trigger, context.Message));
        if (!Available()) throw new ProviderException(package.RuntimeProblem ?? _hostProblem ?? "the plugin or topic is no longer available");
        var config = context.Config;
        var redactor = new PluginRedactor(config);
        var input = new { message = redactor.Message(context.Message), topic = redactor.Topic(context.Topic) };
        var args = mode == "button"
            ? new[] { PluginWire.Value(input), PluginWire.Value(parameters).Field("button"), PluginWire.Value(parameters).Field("state") }
            : new[] { PluginWire.Value(input), PluginWire.Value(parameters) };
        var invocation = new PluginInvocation(package.Id, package.Revision, package.Script, package.EffectiveGrants,
            hook, mode, PluginWire.Value(args), context.Preview, package.Source);
        return await _supervisor.Run(invocation, Available, (method, values, ct) =>
            Bridge(package, trigger, context.Message, method, values, context.Preview, ct),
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
                package.RuntimeProblem = problem;
                package.RuntimeInvalid = true;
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
            if (package.State != PluginState.Active)
            {
                _supervisor.Retain(_packages.Where(p => p.State == PluginState.Active).Select(p => p.Owner).ToHashSet());
                _registry.SetPluginProblem(package.Id, package.RuntimeProblem!);
            }
            else if (problem == $"function {hook} is not defined" && hook != "onPopupAction")
            {
                package.MissingHooks.Add(hook);
                foreach (var provider in package.Manifest!.Providers.OfType<PluginManifest.Provider>().Where(p => p.Function == hook))
                    _registry.SetPluginProblem(package.Id, problem, provider.Id);
            }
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
        _engine.UpdateConfig(config =>
        {
            update(config.Plugins);
            RevokeRemovedSources(config.Plugins);
        });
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
