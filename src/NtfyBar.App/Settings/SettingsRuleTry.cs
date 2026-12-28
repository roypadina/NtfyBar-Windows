using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed partial class SettingsWindow
{
    private PDGroup TryRule(RuleEdit edit, StackPanel result)
    {
        var topics = Engine.Config.Topics;
        var typedTopic = edit.TestTopic is { } selected && Engine.Config.Topic(selected) is { } topic ? topic
            : topics.FirstOrDefault(t => edit.Draft.TopicIds.Contains(t.Id)) ?? topics.FirstOrDefault();
        var fields = new UIElement[]
        {
            new PDPicker<Guid>("Topic", topics.Select(t => (t.Id, t.DisplayLabel)), typedTopic?.Id ?? Guid.Empty,
                id => { edit.TestTopic = id; Clear(); }) { IsEnabled = typedTopic is not null },
            new PDField("Title", edit.TestTitle, s => { edit.TestTitle = s; Clear(); }),
            new PDBlock(V(5, Text("Message", PDFont.Body),
                new PDEditor("Message", edit.TestBody, s => { edit.TestBody = s; Clear(); }, height: 65, code: false))),
            new PDPicker<int>("Priority", Priorities, edit.TestPriority, p => { edit.TestPriority = p; Clear(); }),
        };

        var run = new PDButton("Try it", Run, "See which conditions match and what would happen", small: true);
        SetVisibility();
        return new PDGroup("Try it", "Try this draft on the newest message or one you type, without doing anything.", null,
            [
                new PDPicker<bool>("Message to try", [(false, "Newest message"), (true, "Type a message")],
                    edit.TypedMessage, typed => { edit.TypedMessage = typed; SetVisibility(); Clear(); }),
                ..fields,
                new PDBlock(run), new PDBlock(result),
            ]);

        void Clear() => result.Children.Clear();

        void SetVisibility()
        {
            foreach (var field in fields) field.Visibility = edit.TypedMessage ? Visibility.Visible : Visibility.Collapsed;
        }

        void Run()
        {
            Clear();
            var rule = edit.Draft;
            var config = Engine.Config;
            RecentItem? sample;
            TopicConfig? current;
            if (edit.TypedMessage)
            {
                current = (edit.TestTopic is { } id ? config.Topic(id) : null) ?? typedTopic ?? new TopicConfig { Label = "Test topic" };
                sample = SettingsRules.Example(current, edit.TestTitle, edit.TestBody, edit.TestPriority);
            }
            else
            {
                var recent = Engine.History.Recent();
                sample = recent.FirstOrDefault(item => rule.TopicIds.Count == 0 || rule.TopicIds.Contains(item.TopicId))
                    ?? recent.FirstOrDefault();
                current = sample is null ? null : config.Topic(sample.TopicId);
            }
            if (sample is null || current is null)
            {
                result.Children.Add(Text("No messages yet. Type a message to try the rule.", PDFont.Body, wrap: true));
                return;
            }

            var preview = SettingsRules.Try(rule, sample, current, config, Engine.Dispatcher.Rules.Registry);
            result.Children.Add(Text(preview.Reason ?? (preview.Matched ? "The rule matches." : "The rule does not match."), PDFont.BodyStrong, wrap: true));
            foreach (var condition in preview.Conditions)
            {
                var outcome = condition.Problem ?? (condition.Matched ? "Matched" : "Did not match");
                result.Children.Add(Said($"{condition.Name} · {outcome}", PDFont.Body, wrap: true));
            }

            if (!preview.Matched) return;
            result.Children.Add(Text(preview.SkipTopicPlan ? "The topic's plan would be skipped." : "The topic's plan would run.", PDFont.BodyStrong, wrap: true).Margin(0, 6, 0));
            foreach (var action in preview.Actions)
            {
                if (action.Problem is { } problem)
                    result.Children.Add(Said($"{action.Name} · {problem}", PDFont.Body, wrap: true));
                else if (action.Effects.Count > 0)
                    foreach (var effect in action.Effects) result.Children.Add(Said(DescribeEffect(effect, config), PDFont.Body, wrap: true));
                else if (action.Name != "Skip the topic's plan")
                    result.Children.Add(Said($"{action.Name} · Nothing to do for this message", PDFont.Body, wrap: true));
            }
        }
    }

    private static string DescribeEffect(Effect effect, AppConfig config) => effect switch
    {
        Core.Effect.Notify => "Show notification",
        Core.Effect.Popup p => $"Show popup · {Duration(p.Request.Settings.TimeoutSec)}",
        Core.Effect.Copy => "Copy to clipboard",
        Core.Effect.PlaySound sound => $"Play sound · {sound.Name}",
        Core.Effect.RunCommand => "Run command",
        Core.Effect.OpenUrl open => $"Open URL · {open.Url.AbsoluteUri}",
        Core.Effect.Publish publish => $"Publish message · {config.Topic(publish.Request.TopicId)?.DisplayLabel}",
        _ => "Run action",
    };
}
