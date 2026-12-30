using System.Text.Json;
using NtfyBar.Core;

namespace NtfyBar.App;

internal sealed partial class AppModel
{
    internal async Task<CliAnswer> RunCommand(CliCommand command, string? input, CancellationToken stop,
        Action<CliWork, CliWorkResult?>? observe = null)
    {
        CliAnswer answer;
        try { answer = await PerformCommand(command, input, stop, observe); }
        catch (CliProblem problem) { answer = Cli.Failure(problem, command.Json); }
        catch (Exception e) when (e is not OutOfMemoryException) { answer = Cli.Failure(new("failed", "The command failed."), command.Json); }
        Log.Info($"command {command.Verb} {command.Subcommand ?? ""} {answer.Exit}");
        if (!Kit.IsPreview) Kit.Usage.Count("commands");
        return answer;
    }

    private async Task<CliAnswer> PerformCommand(CliCommand command, string? input, CancellationToken stop,
        Action<CliWork, CliWorkResult?>? observe)
    {
        if (_ending) throw new CliProblem("busy", "NtfyBar is busy. Try again.");
        stop.ThrowIfCancellationRequested();
        var context = CliProgram.Context(DataFolder);
        CliState? state = null;
        var oldTitle = Engine.Config.Publish.Title;
        var reply = Engine.CommandChange(snapshot =>
        {
            state = snapshot with { Live = CommandFacts(snapshot.Config, command.Verb == "settings"), Version = Version };
            return Cli.Run(command, input, state, context);
        }, change =>
        {
            var on = change.Value.GetBoolean();
            switch (change.Key)
            {
                case "launchAtLogin": SetAutostart(on); break;
                case "sendToMenu": SetSendTo(on); break;
                case "usageData": Kit.Usage.Enabled = on; break;
                case "updateCheck": Kit.Updater.CheckAutomatically = on; break;
                case "updateInstall": Kit.Updater.InstallAutomatically = on; break;
            }
            RefreshCommandSettings();
            return Cli.FinishSystem(change, CommandSystem().GetValueOrDefault(change.Key), command, state!);
        });
        switch (reply)
        {
            case CliOutcome.Answer(var value): return value;
            case CliOutcome.SaveRules(_, var value): return value;
            case CliOutcome.SaveConfig(var config, var value):
                if (oldTitle != config.Publish.Title && _publishDraft?.Title == oldTitle)
                    _publishDraft = _publishDraft with { Title = config.Publish.Title };
                _publish?.RefreshDefaultTitle();
                RefreshCommandSettings();
                return value;
            case CliOutcome.Work(var work):
                observe?.Invoke(work, null);
                var result = await CommandWork(work, state!, stop);
                observe?.Invoke(work, result);
                return Cli.Finish(work, result, state!, context, command.Json);
            default: throw new CliProblem("failed", "The command failed.");
        }
    }

    private void RefreshCommandSettings() => _settings?.RefreshCommandGeneral();

    private Dictionary<string, JsonElement> CommandSystem()
    {
        if (Kit.IsPreview) return new(StringComparer.Ordinal);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in CliWindows.SystemKeys(Kit.Usage.HasEndpoint, Kit.App.CanUpdate))
        {
            var on = key switch
            {
                "launchAtLogin" => Shell.StartsWithWindows,
                "sendToMenu" => Shell.SendToExists,
                "usageData" => Kit.Usage.Enabled,
                "updateCheck" => Kit.Updater.CheckAutomatically,
                _ => Kit.Updater.InstallAutomatically,
            };
            values[key] = JsonSerializer.SerializeToElement(on);
        }
        return values;
    }

    private CliLive CommandFacts(AppConfig config, bool includeSystem)
    {
        var packages = Engine.Plugins?.Packages ?? [];
        var history = Engine.History;
        var unread = history.UnreadByTopicAndPriority().ToLookup(row => row.TopicId);
        return new CliLive
        {
            Streams = Engine.StreamStates.ToDictionary(pair => pair.Key, pair => pair.Value.State),
            Topics = config.Topics.ToDictionary(t => t.Id, t => new CliTopicFacts(
                unread[t.Id].Sum(row => row.Count), history.Count(t.Id), history.Recent(t.Id, 1).FirstOrDefault()?.Date)),
            Plugins = packages.Select(p => new CliPlugin(p.Id, p.Manifest, p.IsInstalled ? "installed" : p.Source == "bundled" ? "bundled" : "local",
                p.State, p.RuntimeProblem is { } error ? [.. p.Errors, error] : p.Errors)).ToArray(),
            Steps = Engine.CommandSteps(),
            Sounds = Sounds.All.Select(s => s.Name).ToArray(),
            System = includeSystem ? CommandSystem() : new(StringComparer.Ordinal),
            DirtyTopics = Edits.Topics.Values.Where(edit => edit.Dirty).Select(edit => edit.Draft.Id).ToHashSet(),
            DirtyServers = Edits.Servers.Values.Where(edit => edit.Dirty).Select(edit => edit.Id)
                .Concat(SetupEdit is { Dirty: true } setup ? [setup.Id] : Array.Empty<Guid>()).ToHashSet(),
            DirtyRules = Edits.Rules.Values.Where(edit => edit.Dirty).Select(edit => edit.Draft.Id).ToHashSet(),
        };
    }

    private async Task<CliWorkResult> CommandWork(CliWork work, CliState state, CancellationToken stop)
    {
        switch (work)
        {
            case CliWork.Test(var server):
                if (state.UnreadableSignIns.Contains(server.Id)) return new CliWorkResult.Test(new(ConnectionCheck.NotAllowed, 401));
                return new CliWorkResult.Test(await Engine.TestConnectionAsync(server,
                    state.Config.Topics.Where(t => t.Enabled && t.ServerId == server.Id).Select(t => t.Topic), stop));
            case CliWork.Messages(var query):
                var topics = query.TopicIds.ToHashSet();
                var rows = Engine.History.Items.Where(row => topics.Contains(row.TopicId) && (!query.UnreadOnly || !row.Read) &&
                    (query.Since is null || row.Date >= query.Since)).OrderByDescending(row => row.Date)
                    .Take(query.Limit + 1).Select(CliMessage.FromRecent).ToArray();
                return new CliWorkResult.Messages(rows, rows.Length > query.Limit);
            case CliWork.Send(var batch):
                using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop, _quit.Token))
                    return await Track(_sends, Engine.SendCommand(batch, cancel.Token));
            case CliWork.Compose(var batch): return ComposeCommand(batch, state.Config);
            default: return new CliWorkResult.Refused(CliWorkRefusal.Failed);
        }
    }

    private CliWorkResult ComposeCommand(CliSend batch, AppConfig config)
    {
        if (_publish is { IsSending: true } or { HoldsCommandDraft: true } || _publishDraft is { } saved &&
            (saved.Message.Length > 0 || saved.Files.Count > 0 || saved.Title != config.Publish.Title ||
                saved.Tags.Length > 0 || saved.Priority != 3))
            return new CliWorkResult.Refused(CliWorkRefusal.PublishBusy);

        var target = batch.TopicId is { } id ? config.Topic(id) :
            (config.Publish.LastTopicId is { } last && config.Topic(last) is { Enabled: true } previous
                ? previous : config.Topics.FirstOrDefault(t => t.Enabled));
        var identity = target is null ? null : config.CommandIdentity(target);
        if (batch.TopicId is not null && target is null ||
            target is not null && (identity is null || Engine.Config.Topic(target.Id) is not { Enabled: true } current ||
                Engine.Config.CommandIdentity(current) != identity))
            return new CliWorkResult.Refused(CliWorkRefusal.Busy);
        if (!NtfyBar.Core.Engine.CommandFiles(batch.Files, DataFolder))
            return new CliWorkResult.Refused(CliWorkRefusal.InvalidFiles);

        var draft = new PublishDraft(batch.Text ?? "", [.. batch.Files], batch.Title ?? config.Publish.Title,
            string.Join(',', batch.Tags), batch.Priority, target?.Id, CommandTopic: true, CommandIdentity: identity);
        if (_publish is { } publish) publish.SetCommandDraft(draft);
        else _publishDraft = draft;
        ShowPublish([]);
        return new CliWorkResult.Compose(true);
    }

    private async Task SendFromExplorer(StartOptions request)
    {
        if (request.Topic is not { } topic)
        {
            ShowPublish(request.Files);
            return;
        }
        var args = new List<string> { "--send", $"--topic={topic}" };
        args.Add("--");
        args.AddRange(request.Files);
        if (Cli.Parse(args) is not CliParsed.Command parsed) return;
        var total = 0;
        CliWorkResult? result = null;
        var answer = await RunCommand(parsed.Value, null, _quit.Token, (work, progress) =>
        {
            if (work is CliWork.Send(var batch)) total = batch.Count;
            result = progress;
        });
        if (answer.Exit == 0 || result is CliWorkResult.Compose(true)) return;

        var reason = answer.Err.Replace("ntfybar: ", "", StringComparison.Ordinal).TrimEnd();
        if (result is CliWorkResult.Send(var sent, var uncertain, _) && (sent > 0 || uncertain))
        {
            var progress = $"({sent} of {total} went out)";
            var notice = reason.Length > 0 ? $"{reason} {progress}" : progress;
            if (uncertain) notice += " One more may have gone out.";
            PostToast("Couldn't send", notice);
        }
        else if (total > 0 && result is null)
            PostToast("Couldn't send", $"{reason} A send may have gone out.".TrimStart());
        else if (reason.Length > 0)
            PostToast("Nothing was sent", reason);
    }
}
