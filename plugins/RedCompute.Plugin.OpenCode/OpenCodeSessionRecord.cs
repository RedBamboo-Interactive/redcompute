using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.OpenCode;

public class OpenCodeSessionRecord
{
    public required string Id { get; set; }
    public required string ProjectName { get; set; }
    public required string ProjectPath { get; set; }
    public string? ScratchDirectory { get; set; }
    public Guid? RepositoryId { get; set; }
    public required string Status { get; set; }
    public string? StopReason { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string? Model { get; set; }
    public string? Title { get; set; }
    public int MessageCount { get; set; }
    public double? CostUsd { get; set; }
    public int? InputTokens { get; set; }
    public PromptCacheUsage? PromptCache { get; set; }
    /// <summary>Successful compactions as OpenCode's store last reported them; null until read.</summary>
    public int? CompactionCount { get; set; }
    public int? OutputTokens { get; set; }
    public int? ContextWindow { get; set; }
    public Guid? JobId { get; set; }
    public bool Dismissed { get; set; }
    public string? OpenCodeSessionId { get; set; }
    public string? Effort { get; set; }
    public string? InferenceModelsJson { get; set; }
    public bool InferenceSettingsPinned { get; set; }
    public string? QualityTier { get; set; }
    public string? ProviderEntity { get; set; }
    /// <summary>
    /// The OpenCode provider instance that runs this session: a dedicated provider's slug, or null for
    /// the shared instance. Several instances share opencode.db, and each claims only its own rows.
    /// Written once at insert by <see cref="OpenCodeSessionStore"/>; saving a session never changes it.
    /// </summary>
    public string? RuntimeOwner { get; set; }
    public string? Source { get; set; }
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserAvatarUrl { get; set; }
    public int? ProcessId { get; set; }

    /// <summary>
    /// The node the session runs on (node zero's id), or null for a row written before node ids or
    /// by a run whose node identity was not persisted: null reads as the legacy node. Written once at
    /// insert by <see cref="OpenCodeSessionStore"/>; saving a session never changes it.
    /// </summary>
    public string? NodeId { get; set; }
    /// <summary>The placement references the session was started with (JSON text), set at insert and never changed.</summary>
    public string? Placement { get; set; }
    public DateTimeOffset? LastActivity { get; set; }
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
}
