using System.Text.Json;

namespace NtfyBar.Core;

internal static class BuiltinProviders
{
    public static void Register(ProviderRegistry registry)
    {
        void Condition(string id, string name, string description,
            Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, bool> fn, params ParamSpec[] specs) =>
            registry.RegisterCondition(new("builtin." + id, ProviderKind.Condition, name, description, specs), fn);

        void Action(string id, string name, string description,
            Func<ProviderContext, IReadOnlyDictionary<string, JsonElement>, ActionOutput> fn, params ParamSpec[] specs) =>
            registry.RegisterAction(new("builtin." + id, ProviderKind.Action, name, description, specs), fn);

        Condition("priority", "Priority", "Compare the message priority.", (ctx, p) =>
        {
            var value = p.Int("value") ?? 3;
            return p.String("op") switch
            {
                "==" => ctx.Message.Priority == value,
                "<=" => ctx.Message.Priority <= value,
                _ => ctx.Message.Priority >= value,
            };
        }, new("op", "Comparison", ParamKind.Choice, Choices: [">=", "==", "<="]), new("value", "Priority", ParamKind.Number));
        Condition("titleContains", "Title contains", "Find case-insensitive text in the title.",
            (ctx, p) => (ctx.Message.Title ?? "").Contains(p.Required("needle"), StringComparison.CurrentCultureIgnoreCase), new ParamSpec("needle", "Text"));
        Condition("titleRegex", "Title matches regex", "Match a pattern in the title.",
            (ctx, p) => SafeRegex.Matches(p.Required("pattern"), ctx.Message.Title ?? ""), new ParamSpec("pattern", "Pattern"));
        Condition("messageContains", "Message contains", "Find case-insensitive text in the body.",
            (ctx, p) => ctx.Message.Body.Contains(p.Required("needle"), StringComparison.CurrentCultureIgnoreCase), new ParamSpec("needle", "Text"));
        Condition("messageRegex", "Message matches regex", "Match a pattern in the body.",
            (ctx, p) => SafeRegex.Matches(p.Required("pattern"), ctx.Message.Body), new ParamSpec("pattern", "Pattern"));
        Condition("hasTag", "Has tag", "Match a message tag.",
            (ctx, p) => ctx.Message.Tags.Contains(p.Required("tag"), StringComparer.OrdinalIgnoreCase), new ParamSpec("tag", "Tag"));
        Condition("hasClick", "Has click URL", "The message has a click URL.", (ctx, _) => !string.IsNullOrEmpty(ctx.Message.Ntfy.Click));
        Condition("hasAttachment", "Has attachment", "The message has an attachment.",
            (ctx, _) => ctx.Message.Ntfy.Attachment is not null && !IsFetchedText(ctx.Message));
        Condition("isJSON", "Message is JSON", "The body is a JSON object or array.", (ctx, _) => IsJson(ctx.Message.Body));

        Action("notify", "Show notification", "Show a Windows notification.", (ctx, _) => new([new Effect.Notify(ctx.Message, ctx.Label)]));
        Action("popup", "Show popup", "Show a popup with optional overrides and an extra button.", Popup,
            new("timeoutSec", "Timeout (s, 0 = stays)", ParamKind.Number), new("level", "Level", ParamKind.Choice, Choices: ["floating", "overFullScreen"]),
            new("position", "Position", ParamKind.Choice, Choices: ["topCenter", "topRight"]),
            new("buttonLabel", "Extra button label"), new("buttonURL", "Extra button URL template"));
        Action("copy", "Copy to clipboard", "Copy a message field or template.", (ctx, p) => new([new Effect.Copy(p.String("what") switch
        {
            "title" => ctx.Message.Title ?? "",
            "click" => ctx.Message.Ntfy.Click ?? "",
            "json" => ctx.Message.Raw,
            "template" => Render(ctx, p.Required("template")),
            _ => ctx.Message.Body,
        })]), new("what", "What", ParamKind.Choice, Choices: ["message", "title", "click", "json", "template"]), new("template", "Template"));
        Action("runCommand", "Run command", "Send the message on stdin and in NTFY_* variables.", RunCommand,
            new("command", "Command"), new("timeoutSec", "Timeout (s)", ParamKind.Number), new("notifyOnFailure", "Notify on failure", ParamKind.Bool, BoolDefault: true),
            new("copyOutput", "Copy what it prints", ParamKind.Bool), new("outputTitle", "Printed something: notification title"),
            new("outputBody", "Printed something: notification text"), new("emptyTitle", "Printed nothing or failed: notification title"),
            new("emptyBody", "Printed nothing or failed: notification text"));
        Action("openClick", "Open click URL", "Open an HTTP or HTTPS click URL.",
            (ctx, _) => SafeOpen.Url(ctx.Message.Ntfy.Click) is { } url ? new([new Effect.OpenUrl(url)]) : new());
        Action("openURL", "Open URL", "Build an HTTP or HTTPS URL with encoded template values.", (ctx, p) =>
            new([new Effect.OpenUrl(SafeOpen.Url(Render(ctx, p.Required("template"), true))
                ?? throw new ProviderException("Template must produce an HTTP or HTTPS URL"))]), new ParamSpec("template", "URL template"));
        Action("publish", "Publish message", "Publish to a configured topic during quiet hours at the capped priority.", Publish,
            new("topicId", "Topic", ParamKind.Topic), new("title", "Title template"), new("message", "Message template"),
            new("priority", "Priority", ParamKind.Number), new("tags", "Tags (comma-separated)"));
        Action("playSound", "Play sound", "Play a Windows sound by name.",
            (_, p) => new([new Effect.PlaySound(p.Required("name"))]), new ParamSpec("name", "Sound name"));
        Action("ignore", "Skip the topic's plan", "Skip the topic's default effects.", (_, _) => new([], SuppressDefaults: true));

        registry.RegisterAction(new("builtin.runShortcut", ProviderKind.Action, "Run Apple Shortcut", "Runs a macOS Shortcut.",
            [new("name", "Shortcut name")], UnavailableReason: "Apple Shortcuts are unavailable on this PC."), (_, _) => new());
    }

    private static ActionOutput Popup(ProviderContext ctx, IReadOnlyDictionary<string, JsonElement> p)
    {
        var timeout = Math.Max(0, p.Int("timeoutSec") ?? ctx.Topic.Band(ctx.Message.Priority).TimeoutSec);
        var settings = ctx.Topic.Popup.Settings(timeout);
        settings.Level = Json.ParseEnum<PopupLevel>(p.String("level")) ?? settings.Level;
        settings.Position = Json.ParseEnum<PopupPosition>(p.String("position")) ?? settings.Position;
        List<PopupButton> buttons = [];
        if (p.String("buttonLabel") is { Length: > 0 } label && p.String("buttonURL") is { } template)
        {
            var url = Render(ctx, template, true);
            if (SafeOpen.Url(url) is null) throw new ProviderException("buttonURL must be an HTTP or HTTPS URL");
            buttons.Add(new PopupButton("rule-button", label, OpenUrl: url));
        }
        return new([new Effect.Popup(new PopupRequest(ctx.Message, ctx.Label, settings, buttons))]);
    }

    private static ActionOutput RunCommand(ProviderContext ctx, IReadOnlyDictionary<string, JsonElement> p)
    {
        var settings = new CommandSettings(p.Required("command"), Math.Max(1, p.Int("timeoutSec") ?? 30), p.Bool("notifyOnFailure") ?? true);
        var output = new CommandOutput(p.Bool("copyOutput") ?? false, p.String("outputTitle") ?? "", p.String("outputBody") ?? "",
            p.String("emptyTitle") ?? "", p.String("emptyBody") ?? "");
        return new([new Effect.RunCommand(settings, ctx.Message, ctx.Label, output == new CommandOutput() ? null : output)]);
    }

    private static ActionOutput Publish(ProviderContext ctx, IReadOnlyDictionary<string, JsonElement> p)
    {
        if (!Guid.TryParse(p.String("topicId"), out var id) || ctx.Config.EnabledTarget(id) is null)
            throw new ProviderException("The publish target must be an enabled topic with a valid server");
        var title = p.String("title") is { } template ? AlertBand.EmptyToNull(Render(ctx, template)) : null;
        var tags = (p.String("tags") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new([new Effect.Publish(new PublishRequest(id, Render(ctx, p.Required("message")), title,
            Math.Clamp(p.Int("priority") ?? 3, 1, 5), tags))]);
    }

    private static string Render(ProviderContext ctx, string template, bool urlEncode = false) =>
        Template.Render(template, ctx.Message, ctx.Label, urlEncode);

    private static bool IsFetchedText(RecentItem item) => item.Message.Kind == ClipKind.TextAttachment && item.Text is not null;

    private static bool IsJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException) { return false; }
    }
}
