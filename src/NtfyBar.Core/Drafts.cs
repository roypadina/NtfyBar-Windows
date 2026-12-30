using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NtfyBar.Core;

public sealed record Drafts
{
    public PublishDraft? Publish { get; init; }
    public List<TopicDraft> Topics { get; init; } = [];
    public List<RuleDraft> Rules { get; init; } = [];
    public List<ServerDraft> Servers { get; init; } = [];
    public Guid? SelectedTopic { get; init; }
    public Guid? SelectedRule { get; init; }
    public Guid? SelectedServer { get; init; }
    public string? NewMarketplace { get; init; }
    public ReportDraft? Report { get; init; }

    internal bool IsEmpty => Publish is null && Topics.Count == 0 && Rules.Count == 0 && Servers.Count == 0
        && NewMarketplace is null && Report is null;
}

public sealed record PublishDraft(string Message, List<string> Files, string Title, string Tags, int Priority, Guid? TopicId,
    bool CommandTopic = false, string? CommandIdentity = null);
public sealed record TopicDraft(JsonObject Original, TopicConfig Draft, bool IsNew, TopicConfig.PlanShape Shape, int Threshold);
public sealed record RuleDraft(JsonObject Original, Rule Draft, bool IsNew);
/// <summary>A null field was not changed.</summary>
public sealed record ServerDraft(Guid Id, bool IsNew, string? Url, string? Type, string? User, [property: JsonRequired] bool SecretTyped);
/// <summary>Without a stored choice the app and system details stay off.</summary>
public sealed record ReportDraft(string Kind, string Title, string Details, bool IncludeDetails);
