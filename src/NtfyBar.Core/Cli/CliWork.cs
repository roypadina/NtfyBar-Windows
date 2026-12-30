using System.Text.Json;
using static NtfyBar.Core.CliJson;

namespace NtfyBar.Core;

public static partial class Cli
{
    private static CliOutcome Messages(CliCommand command, CliState state, CliContext context)
    {
        IReadOnlyList<TopicConfig> topics = command.Options.TryGetValue("topic", out var key) ? [Topic(key, state)] : state.Config.Topics;
        if (command.Subcommand == "count")
        {
            return Answer(Value(topics.Select(topic =>
            {
                var facts = state.Live?.Topics.GetValueOrDefault(topic.Id) ?? new();
                return new { topic = Id(topic.Id), label = topic.Label, total = facts.Total, unread = facts.Unread, lastAt = CliOutput.Date(facts.LastAt) };
            })), command, state);
        }
        DateTimeOffset? since = null;
        if (command.Options.TryGetValue("since", out var raw))
        {
            since = Duration(raw) is { } interval ? context.Now - interval : Time(raw, context, previous: true) ??
                throw new CliProblem("invalid", "Use a duration such as 24h or a time in HH:MM or ISO 8601 with a time zone.");
        }
        var query = new CliMessageQuery(topics.Select(t => t.Id).ToArray(), since, command.Options.ContainsKey("unread"),
            TryInt(command.Options.GetValueOrDefault("limit"), out var limit) ? limit : 50);
        return new CliOutcome.Work(new CliWork.Messages(query));
    }

    private static CliOutcome Send(CliCommand command, string? input, CliState state)
    {
        var selected = command.Options.TryGetValue("topic", out var token) ? Topic(token, state) : null;
        var legacy = command.Verb == "--send";
        var composing = command.Verb == "compose" || legacy && (selected is null || !state.Config.CommandsMaySend(selected));
        if (selected is not null)
        {
            if (!selected.Enabled) throw new CliProblem("invalid", "The topic is off. Turn it on in Settings › Topics.");
            if (!composing && !state.Config.CommandsMaySend(selected))
                throw new CliProblem("protected", "Commands may not send to this topic. The user can allow it in Settings › Topics. To let the user send it: ntfybar compose …");
        }
        var raw = command.Options.GetValueOrDefault("text");
        if (raw == "-") raw = input;
        var text = string.IsNullOrWhiteSpace(raw) ? null : raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text is null && command.Files.Count == 0) throw new CliProblem("invalid", "Give a message or at least one file.");
        var tags = (command.Options.GetValueOrDefault("tags") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var request = new CliSend(selected?.Id, selected is null ? null : state.Config.CommandIdentity(selected),
            text, command.Options.GetValueOrDefault("title"),
            TryInt(command.Options.GetValueOrDefault("priority"), out var priority) ? priority : 3, tags, command.Files, legacy);
        return new CliOutcome.Work(composing ? new CliWork.Compose(request) : new CliWork.Send(request));
    }

    public static CliAnswer Finish(CliWork work, CliWorkResult result, CliState state, CliContext context, bool json)
    {
        var redactor = state.Redactor();
        CliAnswer Done(JsonElement value, int exit = 0) => CliOutput.Done(value, json, redactor, exit: exit);
        CliAnswer Refuse(string code, string message) => CliOutput.Error(new(code, message), json, redactor);

        CliAnswer Refused(CliWorkRefusal reason) => reason switch
        {
            CliWorkRefusal.Busy => Refuse("busy", "NtfyBar is busy. Try again."),
            CliWorkRefusal.InvalidFiles => Refuse("invalid", "Use readable files outside NtfyBar's data folder."),
            CliWorkRefusal.RateLimited => Refuse("failed", "You can send up to 10 messages a minute. Try again later."),
            CliWorkRefusal.TopicChanged => Refuse("protected", "The topic or its permission changed. Check Settings › Topics."),
            CliWorkRefusal.QuietHours => Refuse("protected", "Quiet hours changed. Check Settings › General."),
            CliWorkRefusal.PublishBusy => Refuse("busy", "Publish already has a draft or is sending. Finish it first."),
            _ => Refuse("failed", "The command failed.")
        };

        switch (work, result)
        {
            case (_, CliWorkResult.Refused(var reason)): return Refused(reason);
            case (CliWork.Test, CliWorkResult.Test(var tested)):
                var label = tested.Check switch
                {
                    ConnectionCheck.Ok => "ok", ConnectionCheck.NotAllowed when tested.HttpStatus == 401 => "refused",
                    ConnectionCheck.NotAllowed => "forbidden", ConnectionCheck.Unreachable => "unreachable",
                    ConnectionCheck.Redirected => "redirected", ConnectionCheck.InvalidUrl => "not-an-address", _ => "error"
                };
                return Done(Value(new { ok = label == "ok", result = label }), label == "ok" ? 0 : 1);
            case (CliWork.Send(var request), CliWorkResult.Send(var sent, var uncertain, var reason)):
                var count = Math.Clamp(sent, 0, request.Count);
                var topic = request.TopicId is { } id ? state.Config.Topic(id) : null;
                var sentAnswer = Done(Value(new { sent = count, of = request.Count, uncertain,
                    topic = request.TopicId is { } topicId ? Id(topicId) : null, label = topic?.Label }),
                    count == request.Count && !uncertain && reason is null ? 0 : 1);
                return reason is { } why && sentAnswer.Out.Length > 0 ? sentAnswer with { Err = Refused(why).Err } : sentAnswer;
            case (CliWork.Compose(var request), CliWorkResult.Compose(var opened)):
                if (!opened) return Refuse("busy", "Publish already has a draft or is sending. Finish it first.");
                var value = Value(new { opened = true });
                return request.Legacy ? Done(value, 1) with { Err = Refuse("protected", "Opened Publish. Review it and press Send.").Err } : Done(value);
            case (CliWork.Messages(var query), CliWorkResult.Messages(var rows, var more)):
                var allowed = query.TopicIds.ToHashSet();
                var matching = rows.Where(message => allowed.Contains(message.TopicId) && state.Config.Topic(message.TopicId) is not null
                    && (!query.UnreadOnly || message.Unread) && (query.Since is null || message.Ntfy.Date >= query.Since))
                    .OrderByDescending(message => message.Ntfy.Date).Take(query.Limit + 1).ToArray();
                return Done(Value(new { messages = matching.Take(query.Limit)
                    .Select(message => MessageRow(message, state.Config.Topic(message.TopicId)!, state)),
                    more = more || matching.Length > query.Limit }));
            default:
                return Refuse("failed", "The app returned an unexpected result. Try again.");
        }
    }

    private static JsonElement MessageRow(CliMessage message, TopicConfig topic, CliState state)
    {
        var ntfy = message.Ntfy;
        var visible = state.Config.CommandsMayRead(topic) && ntfy.Topic == topic.Topic && message.Server is not null
            && message.Server == state.Config.Server(topic.ServerId)?.CommandAddress;
        var row = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["topic"] = Id(topic.Id), ["label"] = topic.Label, ["at"] = CliOutput.Date(ntfy.Date),
            ["unread"] = message.Unread, ["hidden"] = !visible
        };
        if (visible)
        {
            row["priority"] = ntfy.PriorityValue;
            row["sent"] = message.Sent;
            row["untrusted"] = new
            {
                title = Outside(ntfy.Title), text = Outside(ntfy.Message), tags = ntfy.Tags.Select(Outside), click = Outside(ntfy.Click),
                attachment = ntfy.Attachment is { } file ? new { name = Outside(file.Name), type = Outside(file.Type), size = file.Size } : null
            };
        }
        return Value(row);
    }
}
