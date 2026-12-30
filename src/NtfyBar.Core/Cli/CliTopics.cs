using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public static partial class Cli
{
    private static JsonElement Status(CliState state, CliContext context)
    {
        var config = state.Config;
        var live = state.Live;
        var active = config.Topics.Where(t => t.Enabled && TopicConfig.IsValidTopicName(t.Topic)).ToArray();
        var paused = config.IsPaused(context.Now);
        string? connection = null;
        if (live is not null)
        {
            var streams = active.Where(t => live.Streams.ContainsKey(t.ServerId)).Select(t => live.Streams[t.ServerId]).ToArray();
            connection = active.Length == 0 ? "no-topics" : streams.Contains(StreamState.AuthFailed) ? "sign-in-refused"
                : streams.Contains(StreamState.Redirected) ? "redirected" : streams.Contains(StreamState.Reconnecting) ? "reconnecting"
                : streams.Length == active.Length && streams.All(s => s == StreamState.Connected) ? "connected" : "connecting";
        }
        return Value(new
        {
            running = live is not null, version = state.Version, connection,
            servers = config.Servers.Select(s => new { id = Id(s.Id), address = s.CommandAddress, state = Stream(live, s.Id) }),
            topics = new { total = config.Topics.Count, on = config.Topics.Count(t => t.Enabled),
                muted = config.Topics.Count(t => t.IsMuted(context.Now)) },
            unread = live is null ? null : (long?)config.Topics.Sum(t => (long)(live.Topics.GetValueOrDefault(t.Id)?.Unread ?? 0)),
            paused, pausedUntil = CliOutput.Date(paused ? config.PausedUntil : null),
            quietNow = config.QuietHours.Enabled && config.QuietHours.Contains(context.Now, context.TimeZone),
            allowProtected = config.Commands.AllowProtected, savedAt = CliOutput.Date(live is null ? state.SavedAt : null)
        });
    }

    private static string? Stream(CliLive? live, Guid id) =>
        live is not null && live.Streams.TryGetValue(id, out var stream) ? stream switch
        {
            StreamState.Connecting => "connecting", StreamState.Connected => "connected", StreamState.Reconnecting => "reconnecting",
            StreamState.AuthFailed => "sign-in-refused", StreamState.Redirected => "redirected", StreamState.Stopped => "stopped", _ => null
        } : null;

    private static JsonElement TopicRow(TopicConfig topic, CliState state, CliContext context, bool details = false)
    {
        var muted = topic.IsMuted(context.Now);
        var row = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Id(topic.Id), ["label"] = topic.Label, ["name"] = CliOutput.ShortName(topic.Topic),
            ["server"] = Id(topic.ServerId), ["enabled"] = topic.Enabled, ["muted"] = muted,
            ["mutedUntil"] = CliOutput.Date(muted ? topic.MutedUntil : null),
            ["unread"] = state.Live is null ? null : state.Live.Topics.GetValueOrDefault(topic.Id)?.Unread ?? 0,
            ["state"] = topic.Enabled ? Stream(state.Live, topic.ServerId) : null,
            ["commandsMayRead"] = state.Config.CommandsMayRead(topic), ["commandsMaySend"] = state.Config.CommandsMaySend(topic)
        };
        if (details)
        {
            row["settings"] = SettingValues(CliCatalog.Topics, topic);
            row["command"] = new { set = topic.Command is not null };
            row["latestCommand"] = new { set = !string.IsNullOrEmpty(topic.RunLatestCommand) };
            row["card"] = new { set = topic.Popup.Card is not null };
        }
        return Value(row);
    }

    private static CliOutcome Topics(CliCommand command, string? input, CliState state, CliContext context)
    {
        var args = command.Operands;
        switch (command.Subcommand)
        {
            case "list":
                return Answer(Value(state.Config.Topics.Select(t => TopicRow(t, state, context))), command, state);
            case "show":
                return Answer(TopicRow(Topic(args[0], state), state, context, details: true), command, state);
            case "describe":
                return Answer(Describe(args.Count == 0 ? CliCatalog.Topics : [Setting(args[0], CliCatalog.Topics, topic: true)],
                    null, state, context), command, state);
            case "add":
                return AddTopic(command, input, state, context);
            case "set" or "reset" or "mute" or "unmute":
                var old = Topic(args[0], state);
                CleanEdit(old.Id, "topic", state);
                var config = state.Config.CopyForCli();
                var updated = old.CopyForCli();
                config.Topics[config.Topics.FindIndex(t => t.Id == old.Id)] = updated;
                IReadOnlyList<Edit> changes;
                if (command.Subcommand is "mute" or "unmute")
                {
                    updated.MutedUntil = command.Subcommand == "unmute" ? null : Deadline(command, context);
                    changes = [new("mutedUntil", PauseValue(old.MutedUntil), PauseValue(updated.MutedUntil))];
                }
                else
                {
                    const string all = "alerts.all.";
                    var isSet = command.Subcommand == "set";
                    var edits = new List<(CliKey<TopicConfig>, JsonElement)>();
                    for (int i = 1; i < args.Count; i += isSet ? 2 : 1)
                    {
                        var name = AsciiLower(args[i]);
                        IEnumerable<string> keys = name.StartsWith(all, StringComparison.Ordinal)
                            ? TopicConfig.Priorities.Select(p => "alerts." + AlertBand.Key(p) + "." + name[all.Length..]) : [args[i]];
                        foreach (var key in keys.Select(key => Setting(key, CliCatalog.Topics, topic: true)))
                            edits.Add((key, isSet ? ArgumentValue(args[i + 1]) : key.Default(context)));
                    }
                    changes = Apply(edits, updated, state, context);
                }
                return Change(command, state, changes, config);
            default: throw Usage("topics");
        }
    }

    private static TopicConfig NewTopic(Guid id, Guid server, string name, string label) =>
        new(id) { ServerId = server, Topic = name, Label = label };

    private static CliOutcome AddTopic(CliCommand command, string? input, CliState state, CliContext context)
    {
        var label = command.Options.GetValueOrDefault("label")?.Trim() ?? "";
        if (label.Length == 0 || CliOutput.Clean(label) != label) throw new CliProblem("invalid", "Give the topic a label.");
        if (CliOutput.TextLength(label) > 200) throw new CliProblem("invalid", "Use at most 200 characters for the topic label.");
        var server = command.Options.TryGetValue("server", out var selector) ? Server(selector, state) :
            state.Config.Servers.Count == 1 ? state.Config.Servers[0] :
                throw new CliProblem("invalid", "Choose a server with --server. See: ntfybar servers list");
        CleanEdit(server.Id, "server", state);
        if (server.CommandAddress is null) throw new CliProblem("invalid", "Check the address in Settings › Servers.");
        var supplied = command.NeedsInput is null ? null : input?.Trim();
        var name = supplied ?? context.RandomTopicName();
        if (!TopicConfig.IsValidTopicName(name) || state.Config.Topics.Any(t => t.ServerId == server.Id && t.Topic == name))
            throw new CliProblem("invalid", "Use a valid topic name that is new on this server.");
        var id = context.NewId();
        if (id == Guid.Empty || state.Config.Topic(id) is not null) throw new CliProblem("failed", "Couldn't make a new topic id.");
        var config = state.Config.CopyForCli();
        config.Topics.Add(NewTopic(id, server.Id, name, label));
        return Change(command, state, [new("topics." + Id(id), Null, Value(new { id = Id(id), name = CliOutput.ShortName(name) }))],
            config, host: supplied is null ? new CliHostChange.GeneratedTopic(id, name) : null);
    }

    private static CliOutcome Servers(CliCommand command, string? input, CliState state, CliContext context)
    {
        var args = command.Operands;
        switch (command.Subcommand)
        {
            case "list":
                return Answer(Value(state.Config.Servers.Select(server =>
                {
                    var unreadable = state.UnreadableSignIns.Contains(server.Id);
                    return new
                    {
                        id = Id(server.Id), address = server.CommandAddress, signIn = SignIn(server.Auth, unreadable),
                        needsSignIn = unreadable || NeedsSignIn(server),
                        topics = state.Config.Topics.Count(t => t.ServerId == server.Id), state = Stream(state.Live, server.Id)
                    };
                })), command, state);
            case "test":
                var tested = Server(args[0], state);
                if (state.UnreadableSignIns.Contains(tested.Id))
                    throw new CliProblem("failed", "The sign-in can't be read. Check Settings › Servers.");
                if (NeedsSignIn(tested))
                {
                    tested = tested.CopyForCli();
                    tested.Auth = new();
                }
                return new CliOutcome.Work(new CliWork.Test(tested));
            case "add" or "login":
                var config = state.Config.CopyForCli();
                if (command.Subcommand == "add")
                {
                    var newAuth = Credentials(command, input);
                    var address = CliOutput.Clean(args[0]) == args[0] ? ServerConfig.CommandAddressFor(args[0]) : null;
                    if (address is null) throw new CliProblem("invalid", "Enter an http(s) address without a username, query or fragment.");
                    if (config.Servers.Any(s => s.CommandAddress == address))
                        throw new CliProblem("invalid", "That server is already in Settings › Servers.");
                    var id = context.NewId();
                    if (id == Guid.Empty || config.Server(id) is not null) throw new CliProblem("failed", "Couldn't make a new server id.");
                    config.Servers.Add(new(id) { Url = address, Auth = newAuth });
                    return Change(command, state, [new("servers." + Id(id), Null, Value(new { id = Id(id), address, signIn = SignIn(newAuth) }))], config);
                }
                var old = Server(args[0], state);
                CleanEdit(old.Id, "server", state);
                if (old.CommandAddress is null) throw new CliProblem("invalid", "Check the address in Settings › Servers.");
                if (!config.Commands.AllowProtected && (old.Auth.Type != AuthTypes.None || state.UnreadableSignIns.Contains(old.Id)))
                    throw Protected("sign-in");
                var auth = Credentials(command, input);
                var server = old.CopyForCli();
                auth.Extra = old.Auth.Extra;
                server.Auth = auth;
                config.Servers[config.Servers.FindIndex(s => s.Id == old.Id)] = server;
                var changed = !SameModel(old.Auth, auth);
                var replacement = changed && old.Auth.Type != AuthTypes.None;
                return Change(command, state, [replacement ? new("signIn", Value("set"), Value("replaced"))
                    : new("signIn", SignIn(old.Auth), SignIn(auth))], config, notes: changed ? ["Sign-in saved."] : []);
            default: throw Usage("servers");
        }
    }

    private static bool NeedsSignIn(ServerConfig server)
    {
        if (server.Auth.Type == AuthTypes.None) return false;
        if (server.BaseUri is not { } uri) return true;
        // A Mac origin binding is kept as extension data on Windows.
        if (server.Extra?.TryGetValue("loginFor", out var loginFor) != true) return false;
        return loginFor.GetStringOrNull() is not { } origin || ServerConfig.ValidatedUri(origin) is not { } bound
            || bound.Scheme != uri.Scheme || bound.IdnHost != uri.IdnHost || bound.Port != uri.Port;
    }

    private static JsonElement SignIn(ServerAuth auth, bool unreadable = false) => Value(new
    {
        set = unreadable ? (bool?)null : auth.Type != AuthTypes.None,
        kind = unreadable ? null : auth.Type switch { AuthTypes.Basic => "password", AuthTypes.Token => "token", _ => null }
    });

    private static ServerAuth Credentials(CliCommand command, string? input)
    {
        if (command.NeedsInput?.Kind != CliInputKind.Secret) return new();
        var secret = input ?? "";
        if (secret.EndsWith("\r\n", StringComparison.Ordinal)) secret = secret[..^2];
        else if (secret.EndsWith('\n')) secret = secret[..^1];
        if (string.IsNullOrWhiteSpace(secret) || CliOutput.Clean(secret) != secret || secret.Contains('\t'))
            throw new CliProblem("invalid", "Enter a sign-in on one line.");
        if (command.Options.ContainsKey("token-stdin"))
        {
            if (secret.Any(char.IsWhiteSpace)) throw new CliProblem("invalid", "Use a token without spaces.");
            return ServerAuth.WithToken(secret);
        }
        var user = command.Options.GetValueOrDefault("user") ?? "";
        if (user.Length == 0 || user.Contains(':') || CliOutput.Clean(user) != user || user.Contains('\t'))
            throw new CliProblem("invalid", "Enter a username.");
        return ServerAuth.WithBasic(user, secret);
    }
}
