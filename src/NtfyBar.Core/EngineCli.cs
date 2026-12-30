using System.Diagnostics;

namespace NtfyBar.Core;

public sealed partial class Engine
{
    private readonly RateLimiter _commandSends = new();

    public CliOutcome CommandChange(Func<CliState, CliOutcome> run, Func<CliOutcome.System, CliAnswer>? system = null)
    {
        lock (_gate)
        {
            var configBytes = ReadCommandFile(_store.ConfigPath);
            var rulesBytes = ReadCommandFile(_store.RulesPath);
            if (configBytes is null && _configBytes is not null) throw Unreadable(_store.ConfigPath);
            if (rulesBytes is null && _rulesBytes is not null) throw Unreadable(_store.RulesPath);
            var config = Decode(_store.ConfigPath, () => _store.DecodeConfig(configBytes));
            if (_validConfig && configBytes is null && _configBytes is null) config = Config;
            var configChanged = !SameBytes(configBytes, _configBytes);
            var rulesChanged = !_validRulesRevision || !SameBytes(rulesBytes, _rulesBytes);
            var rules = rulesChanged ? Decode(_store.RulesPath, () => _store.DecodeRules(rulesBytes)) : Rules;
            if (configChanged || rulesChanged)
            {
                Compare();
                if (rulesChanged)
                {
                    _rulesBytes = rulesBytes;
                    ApplyRulesRevision(rules);
                }
                if (configChanged)
                {
                    _configBytes = configBytes;
                    ApplyReloadedConfig(config);
                }
                // A normal reload can save migrated settings or detach rules from removed topics.
                configBytes = _configBytes;
                rulesBytes = _rulesBytes;
                if (configChanged) config = Config;
                rules = Rules;
                Compare();
            }
            var state = new CliState(config, rules.Rules, Directory: _store.Directory);
            if (configBytes is not null) state = state.InspectSignIns(configBytes);
            var result = run(state);
            try
            {
                switch (result)
                {
                    case CliOutcome.SaveConfig(var next, _):
                        if (_store.UnreadableSecret || state.UnreadableSignIns.Count > 0)
                            throw new CliProblem("failed", "A sign-in can't be read. Check Settings › Servers.");
                        _configBytes = _store.SaveConfigRevision(next, false, Compare);
                        ApplyLoadedConfig(next, updateRulesForRemovedTopics: false);
                        break;
                    case CliOutcome.SaveRules(var next, _):
                        var updatedRules = new RulesFile { Rules = [.. next], SchemaVersion = rules.SchemaVersion, Extra = rules.Extra };
                        _rulesBytes = _store.SaveRulesRevision(updatedRules, false, Compare);
                        ApplyRulesRevision(updatedRules);
                        break;
                    case CliOutcome.System change when system is not null:
                        Compare();
                        return new CliOutcome.Answer(system(change));
                }
            }
            catch (Exception e) when (IsStorageError(e))
            {
                throw new CliProblem("failed", "Couldn't save NtfyBar's settings.");
            }
            return result;

            void Compare()
            {
                var currentConfig = ReadCommandFile(_store.ConfigPath);
                var currentRules = ReadCommandFile(_store.RulesPath);
                if (configBytes is not null && currentConfig is null) throw Unreadable(_store.ConfigPath);
                if (rulesBytes is not null && currentRules is null) throw Unreadable(_store.RulesPath);
                if (!SameBytes(configBytes, currentConfig) || !SameBytes(rulesBytes, currentRules))
                    throw new CliProblem("busy", "NtfyBar is busy. Try again.");
            }
        }

        static T Decode<T>(string path, Func<T?> decode) where T : class
        {
            try { return decode() ?? throw Unreadable(path); }
            catch (Exception e) when (IsStorageError(e)) { throw Unreadable(path); }
        }
        static byte[]? ReadCommandFile(string path)
        {
            try { return ConfigStore.ReadCommandSettingsBytes(path); }
            catch (Exception e) when (IsStorageError(e)) { throw Unreadable(path); }
        }
        static CliProblem Unreadable(string path) => new("failed", $"{Path.GetFileName(path)} can't be read.");
    }

    public IReadOnlyList<CliStep> CommandSteps()
    {
        var registry = Dispatcher.Rules.Registry;
        var steps = registry.Catalog(ProviderKind.Condition).Concat(registry.Catalog(ProviderKind.Action))
            .Select(descriptor => new CliStep(descriptor, descriptor.Available)).ToList();
        var known = steps.Select(step => step.Descriptor.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var package in Plugins?.Packages ?? [])
        {
            if (package.Manifest is not { } manifest) continue;
            foreach (var provider in manifest.Providers ?? [])
            {
                if (provider is null || manifest.ProviderError(provider) is not null || !known.Add(provider.Id)) continue;
                var kind = provider.Kind == "condition" ? ProviderKind.Condition : ProviderKind.Action;
                steps.Add(new(new(provider.Id, kind, provider.Name, provider.Description, provider.Parameters, package.Id), false));
            }
        }
        return steps;
    }

    public static bool CommandFiles(IReadOnlyList<string> paths, string directory)
    {
        if (paths.Count > Publisher.MaxFiles) return false;
        var data = CliPaths.Real(directory) ?? Path.GetFullPath(directory);
        foreach (var path in paths)
        {
            using var file = CliPaths.OpenOutside(path, data);
            if (file is null) return false;
        }
        return true;
    }

    public async Task<CliWorkResult> SendCommand(CliSend batch, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var expires = _clock() + TimeSpan.FromMinutes(10);
        bool Expired() => stop.IsCancellationRequested || clock.Elapsed >= TimeSpan.FromMinutes(10) || _clock() >= expires;
        var sent = 0;
        CliWorkResult Failed(CliWorkRefusal reason, bool uncertain = false) => new CliWorkResult.Send(sent, uncertain, reason);
        if (batch.TopicId is not { } id || batch.Identity is null) return Failed(CliWorkRefusal.TopicChanged);
        if (!CommandFiles(batch.Files, _store.Directory)) return Failed(CliWorkRefusal.InvalidFiles);
        if (!_commandSends.Allow("command line", _clock(), batch.Count)) return Failed(CliWorkRefusal.RateLimited);

        (bool Active, int Cap)? initialQuiet = null;
        foreach (var path in batch.Text is not null ? new string?[] { null }.Concat(batch.Files) : batch.Files)
        {
            if (Expired()) return Failed(CliWorkRefusal.Failed);
            CliState? state = null;
            try { CommandChange(snapshot => { state = snapshot; return new CliOutcome.Answer(new()); }); }
            catch (CliProblem) { return Failed(CliWorkRefusal.Failed); }
            var config = state!.Config;
            if (config.EnabledTarget(id) is not { } topic || config.CommandIdentity(topic) != batch.Identity ||
                !config.CommandsMaySend(topic) || config.Server(topic.ServerId) is not { } server)
                return Failed(CliWorkRefusal.TopicChanged);
            if (state.UnreadableSignIns.Contains(server.Id)) return Failed(CliWorkRefusal.Failed);

            var at = _clock();
            var quiet = config.QuietHours;
            var active = quiet.Enabled && quiet.Contains(at);
            var cap = quiet.Cap(batch.Priority, at);
            if (initialQuiet is { } first && active && (!first.Active || cap < first.Cap))
                return Failed(CliWorkRefusal.QuietHours);
            initialQuiet ??= (active, cap);
            var options = new PublishOptions(config.Publish.DeviceTag, batch.Title ?? config.Publish.Title, batch.Tags, cap);

            PublishResult result;
            if (path is null)
            {
                if (Expired()) return Failed(CliWorkRefusal.Failed);
                result = await _publisher.PublishTextAsync(server, topic.Topic, batch.Text!, options, stop, logFailure: false);
            }
            else
            {
                var data = CliPaths.Real(_store.Directory) ?? Path.GetFullPath(_store.Directory);
                await using var file = CliPaths.OpenOutside(path, data);
                if (file is null) return Failed(CliWorkRefusal.InvalidFiles);
                if (Expired()) return Failed(CliWorkRefusal.Failed);
                result = await _publisher.PublishCommandFileAsync(server, topic.Topic, file, Path.GetFileName(path), options, stop);
            }
            if (!result.Ok)
                return Failed(CliWorkRefusal.Failed, result.Status is PublishStatus.Unreachable or PublishStatus.Canceled || result.HttpStatus >= 500);
            sent++;
        }
        if (!stop.IsCancellationRequested)
        {
            try
            {
                CommandChange(state =>
                {
                    if (state.Config.Publish.LastTopicId == id || state.Config.Topic(id) is not { } topic ||
                        state.Config.CommandIdentity(topic) != batch.Identity)
                        return new CliOutcome.Answer(new());
                    var config = state.Config.CopyForCli();
                    config.Publish.LastTopicId = id;
                    return new CliOutcome.SaveConfig(config, new());
                });
            }
            catch (CliProblem) { }
        }
        return new CliWorkResult.Send(sent);
    }
}
