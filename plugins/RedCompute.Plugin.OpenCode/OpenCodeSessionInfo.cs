using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.OpenCode;

public class OpenCodeSessionInfo
{
    public required string Id { get; init; }
    public required string ProjectName { get; init; }
    public required string ProjectPath { get; init; }
    /// <summary>
    /// The node the session runs on, as its row records it: stamped when the row is inserted, read
    /// from the row when the session is loaded, and copied back after every save. Null reads as the
    /// legacy node (the API resolves it).
    /// </summary>
    public string? NodeId { get; set; }
    /// <summary>The placement references the session was started with (JSON text), set at insert and never changed.</summary>
    public string? Placement { get; set; }
    public string? ScratchDirectory { get; set; }
    public Guid? RepositoryId { get; set; }
    public string Status { get; set; } = "Starting";
    public string? StopReason { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public DateTimeOffset StartedAt { get; init; }
    public string? Model { get; set; }
    public string? Title { get; set; }
    public int MessageCount { get; set; }
    public double? CostUsd { get; set; }
    public int? InputTokens { get; set; }
    public PromptCacheUsage? PromptCache { get; set; }
    // Read from OpenCode's own store with the prompt cache; null until it has been read.
    public int? CompactionCount { get; set; }
    public int? OutputTokens { get; set; }
    public int? ContextWindow { get; set; }
    public Guid? JobId { get; set; }
    public string? OpenCodeSessionId { get; set; }
    public string? Effort { get; set; }
    internal SessionInferenceModel[]? InferenceModels { get; set; }
    internal bool InferenceSettingsPinned { get; set; }
    public string? QualityTier { get; set; }
    public string? ProviderEntity { get; set; }
    public string? Source { get; set; }
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserAvatarUrl { get; set; }
    public int? ProcessId { get; set; }
    /// <summary>How the last turn ended (SessionTurnOutcomes), with its error when it failed. Not stored.</summary>
    public string? LastTurnOutcome { get; set; }
    public DateTimeOffset? LastTurnEndedAt { get; set; }
    public string? LastTurnError { get; set; }
    public string? DeveloperInstructions { get; set; }
    /// <summary>
    /// Access level: ask (request_permission parks as a permission card) or full (allow_once, the
    /// behaviour before access levels). Null on a row written before access levels.
    /// </summary>
    public string? AccessLevel { get; set; }
    public string? MaxAccessLevel { get; set; }
    public string? AccessLevelBeforePlan { get; set; }
    public bool Unattended { get; set; }
    /// <summary>
    /// <c>policy</c> or <c>explicit</c> (<see cref="RedCompute.Core.Sessions.SessionAccessLevelSources"/>). Null on
    /// rows written before sources existed, which count as policy.
    /// </summary>
    public string? AccessLevelSource { get; set; }

    public RedCompute.Core.Sessions.SessionAccessState Access
    {
        get => new(AccessLevel, MaxAccessLevel, Unattended, AccessLevelBeforePlan, AccessLevelSource);
        set
        {
            AccessLevel = value.AccessLevel;
            MaxAccessLevel = value.MaxAccessLevel;
            Unattended = value.Unattended;
            AccessLevelBeforePlan = value.AccessLevelBeforePlan;
            AccessLevelSource = value.AccessLevelSource;
        }
    }
}
