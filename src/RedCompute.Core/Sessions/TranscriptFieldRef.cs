using System.Text.Json.Serialization;

namespace RedCompute.Core.Sessions;

public sealed record TranscriptFieldRef(
    long RecordId,
    string Field,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Length = null);

public sealed record ToolActivity
{
    public string? Name { get; init; }
    public string? Category { get; init; }
    public ToolActivityTarget? Target { get; init; }
    public string? Outcome { get; init; }
    public string? JobId { get; init; }
    public string? TaskId { get; init; }
    public string? SkillId { get; init; }
}

public sealed record ToolActivityTarget(string Path, int? Line);
