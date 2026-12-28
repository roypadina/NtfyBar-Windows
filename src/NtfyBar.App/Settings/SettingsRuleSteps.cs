using System.Windows;
using NtfyBar.Core;
using PadinaDesign;
using System.Text.Json;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed partial class SettingsWindow
{
    internal static PDGroup RuleSteps(string title, ProviderKind kind, Rule rule, ProviderRegistry registry, Func<AppConfig> config, Action changed)
    {
        var conditions = kind == ProviderKind.Condition;
        var steps = conditions ? rule.Conditions : rule.Actions;
        var catalog = registry.Catalog(kind);
        var first = catalog.FirstOrDefault(p => p.Available);
        var group = new PDGroup(title);
        FillSteps();
        return group;

        void FillSteps()
        {
            var lines = new List<UIElement?>();
            if (conditions)
                lines.Add(new PDBlock(new PDSegments<MatchMode>("Match",
                    [(MatchMode.All, "Match ALL conditions"), (MatchMode.Any, "Match ANY condition")],
                    rule.MatchMode, value => { rule.MatchMode = value; changed(); })));
            if (steps.Count == 0)
                lines.Add(new PDNothing(conditions
                    ? "No conditions — this rule never runs. To change what a topic always does, edit its plan in Topics."
                    : "No actions yet."));
            foreach (var step in steps)
            {
                var descriptor = catalog.FirstOrDefault(p => p.Id == step.ProviderId);
                var choices = catalog.Where(p => p.Available).Select(p => (p.Id, p.Name));
                if (descriptor?.Available != true)
                    choices = new[] { (step.ProviderId, descriptor?.Name ?? $"{step.ProviderId} (plugin unavailable)") }.Concat(choices);

                var line = new PDPicker<string>("Step", choices, step.ProviderId, id =>
                {
                    if (id == step.ProviderId) return;
                    var next = catalog.FirstOrDefault(p => p.Id == id);
                    // Keep opaque settings while dropping fields that belong to either provider.
                    foreach (var param in (descriptor?.Params ?? []).Concat(next?.Params ?? []))
                        step.Params.Remove(param.Key);
                    step.ProviderId = id;
                    ChangeSteps();
                }, descriptor is null ? "" : ProviderDescription(descriptor))
                {
                    Problem = descriptor?.Available == true ? "" : descriptor?.UnavailableReason ?? "Plugin unavailable — its settings are kept.",
                };
                var remove = PDButton.OnlyIcon(PDGlyph.Delete, "Delete Step", () => { steps.Remove(step); ChangeSteps(); }, PDButtonKind.Quiet);
                lines.Add(new PDBlock(Fill(line, right: remove)));
                if (descriptor?.Available == true)
                {
                    if (descriptor.Id == "builtin.runCommand")
                        lines.Add(new PDBlock(Text(CommandRights, PDFont.SmallStrong, PDColor.RoleInk(PDRole.Turn), wrap: true)));
                    lines.AddRange(ParameterFields(descriptor, step, config, changed));
                }
            }

            var add = new PDButton(conditions ? "Add condition" : "Add action", () =>
            {
                if (first is null) return;
                steps.Add(new RuleStep(first.Id));
                ChangeSteps();
            }, conditions ? "One more thing to match" : "One more thing to do", small: true, glyph: PDGlyph.Add) { IsEnabled = first is not null };
            lines.Add(new PDBlock(add));
            group.Set([.. lines]);
        }

        void ChangeSteps()
        {
            changed();
            FillSteps();
        }
    }

    private static string ProviderDescription(ProviderDescriptor provider) => provider.Id switch
    {
        "builtin.priority" => "Compare the message priority (1 min … 5 urgent).",
        "builtin.titleContains" => "Case-insensitive text in the title.",
        "builtin.titleRegex" => "Regular expression on the title.",
        "builtin.messageContains" => "Case-insensitive text in the message body.",
        "builtin.messageRegex" => "Regular expression on the message body.",
        "builtin.hasTag" => "The message carries this tag.",
        "builtin.isJSON" => "The message body is a JSON object or array.",
        "builtin.notify" => "Post a Windows notification.",
        "builtin.popup" => "Show NtfyBar's popup, with optional overrides and extra buttons.",
        "builtin.copy" => "Copy the message, title, click URL, JSON or a template.",
        "builtin.runCommand" => "Run a PowerShell command. Message data arrives in NTFY_* variables and on stdin.",
        "builtin.openClick" => "Open the message's click URL (http/https only).",
        "builtin.openURL" => "Open a URL built from a template. Values are URL-encoded.",
        "builtin.publish" => "Publish to one of your topics (quiet hours apply).",
        "builtin.playSound" => "Play a system sound (e.g. Critical Stop, Exclamation, Asterisk).",
        "builtin.ignore" => "Skip the topic's plan for this message (same as Instead with no actions).",
        _ => provider.Description,
    };

    private static string? ParameterHint(ProviderDescriptor provider, ParamSpec spec) => spec.Placeholder ?? (provider.Id, spec.Key) switch
    {
        ("builtin.priority", "value") => "4",
        ("builtin.popup", "timeoutSec") => "20",
        ("builtin.popup", "buttonLabel") => "Open dashboard",
        ("builtin.popup", "buttonURL") => "https://example.com/?q={title}",
        ("builtin.copy", "template") => "{title}: {message}",
        ("builtin.runCommand", "command") => "Write-Output $env:NTFY_TITLE",
        ("builtin.runCommand", "timeoutSec") => "30",
        ("builtin.runCommand", "outputTitle") => "Code {output} copied",
        ("builtin.runCommand", "outputBody" or "emptyBody") => "{message}",
        ("builtin.runCommand", "emptyTitle") => "{topicLabel}",
        ("builtin.openURL", "template") => "https://example.com/search?q={title}",
        ("builtin.publish", "message") => "Seen: {title}",
        ("builtin.publish", "priority") => "3",
        ("builtin.playSound", "name") => "SystemAsterisk",
        _ => null,
    };

    private static IEnumerable<UIElement> ParameterFields(ProviderDescriptor provider, RuleStep step, Func<AppConfig> config, Action changed)
    {
        var fields = new List<(ParamSpec Spec, Action<string> ShowProblem)>();
        var elements = new List<UIElement>();
        var hasTemplate = false;
        foreach (var spec in provider.Params ?? [])
        {
            var value = step.Params.String(spec.Key) ?? "";
            var hint = ParameterHint(provider, spec) ?? "";
            if (SettingsRules.IsTemplate(provider, spec) || (provider.Id, spec.Key) == ("builtin.runCommand", "command"))
            {
                var editor = new PDEditor(spec.Label, value, s => Set(spec, JsonSerializer.SerializeToElement(s)), height: 52,
                    hint: hint);
                elements.Add(new PDBlock(V(5, Text(spec.Label, PDFont.Body), editor)));
                fields.Add((spec, problem => editor.Problem = problem));
                hasTemplate |= SettingsRules.IsTemplate(provider, spec);
                continue;
            }
            PDLine field = spec.Kind switch
            {
                ParamKind.Bool => new PDToggle(spec.Label, spec.Bool(step.Params), on => Set(spec, JsonSerializer.SerializeToElement(on))),
                ParamKind.Topic => TopicPicker(spec, value),
                ParamKind.Choice => ChoicePicker(spec, value),
                ParamKind.Number => new PDField(spec.Label, value, s =>
                {
                    if (s.Length == 0) step.Params.Remove(spec.Key);
                    else step.Params[spec.Key] = SettingsRules.Number(s);
                    Validate();
                    changed();
                }, hint, width: 95),
                _ => new PDField(spec.Label, value, s => Set(spec, JsonSerializer.SerializeToElement(s)), hint),
            };
            elements.Add(field);
            fields.Add((spec, problem => field.Problem = problem));
        }
        if (hasTemplate)
        {
            var placeholders = Core.Template.Placeholders;
            if (provider.Id == "builtin.runCommand") placeholders = [.. placeholders, "output"];
            elements.Add(new PDBlock(Marked("Placeholders " + string.Join(", ", placeholders.Select(p => "`{" + p + "}`")), PDFont.Small)));
        }
        Validate();
        return elements;

        void Set(ParamSpec spec, JsonElement value)
        {
            step.Params[spec.Key] = value;
            Validate();
            changed();
        }

        void Validate()
        {
            var current = config();
            foreach (var (spec, problem) in fields) problem(SettingsRules.ParameterProblem(provider, spec, step, current) ?? "");
        }

        PDPicker<string> TopicPicker(ParamSpec spec, string value)
        {
            var topics = config().Topics;
            // UUIDs exported by the Mac may use upper case.
            if (Guid.TryParse(value, out var id) && topics.Any(t => t.Id == id)) value = id.ToString();
            var choices = new[] { ("", "Choose…") }.Concat(topics.Select(t => (t.Id.ToString(), t.DisplayLabel)));
            if (value.Length > 0 && !choices.Any(pair => pair.Item1 == value))
                choices = choices.Append((value, "Unknown topic"));
            return new PDPicker<string>(spec.Label, choices, value, s => Set(spec, JsonSerializer.SerializeToElement(s)));
        }

        PDPicker<string> ChoicePicker(ParamSpec spec, string value)
        {
            var choices = spec.Choices ?? [];
            var inherit = provider.Id == "builtin.popup" && spec.Key is "level" or "position";
            if (!inherit && value.Length == 0) value = choices.FirstOrDefault() ?? "";
            var options = choices.Select(c => (c, c));
            if (inherit) options = new[] { ("", "Use the topic's plan") }.Concat(options);
            if (value.Length > 0 && !choices.Contains(value)) options = options.Append((value, value));
            return new PDPicker<string>(spec.Label, options, value, s =>
            {
                if (s.Length > 0) Set(spec, JsonSerializer.SerializeToElement(s));
                else { step.Params.Remove(spec.Key); Validate(); changed(); }
            });
        }
    }
}
