using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.ClaudeCode;

public enum SessionStatus { Starting, Active, Idle, Stopped, Error }

public class ClaudeSessionInfo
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
    /// <summary>Delivered as one message to its reader; every launch suppresses the CLI silent-turn reminder.</summary>
    public bool DeliveredAsOneMessage { get; set; }
    public Guid? RepositoryId { get; set; }
    public SessionStatus Status { get; set; }
    public string? StopReason { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public DateTimeOffset StartedAt { get; init; }
    public string? Model { get; set; }
    public string? ClaudeSessionId { get; set; }
    public string? Title { get; set; }
    public int MessageCount { get; set; }
    public double? CostUsd { get; set; }
    public int? InputTokens { get; set; }
    public PromptCacheUsage? PromptCache { get; set; }
    // Successful compactions; null only for an older session whose transcript could not be counted.
    public int? CompactionCount { get; set; }
    public int? OutputTokens { get; set; }
    public int? CacheReadInputTokens { get; set; }
    public int? CacheCreationInputTokens { get; set; }
    public int? ContextTokens { get; set; }
    public int? ContextWindow { get; set; }
    public string? Effort { get; set; }
    public string? QualityTier { get; set; }
    public string? ProviderEntity { get; set; }
    public string? DeveloperInstructions { get; set; }
    public Guid? JobId { get; set; }
    // The CLI's own mode string, as last launched or reported. Derived from Access, never the reverse.
    public string PermissionMode { get; set; } = "acceptEdits";
    // Provider-neutral access state, persisted with the session and applied on every launch.
    public Core.Sessions.SessionAccessState Access { get; set; } = Core.Sessions.SessionAccessState.Legacy;
    internal bool ActiveTurnQuestionsDisabled { get; set; }
    public string? Source { get; set; }
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserAvatarUrl { get; set; }
    public int? ProcessId { get; set; }
    // Live background work of the current CLI process. Replaced, never mutated in place.
    public IReadOnlyList<Core.Sessions.BackgroundTaskInfo> BackgroundTasks { get; set; } = [];
    // How the most recent turn ended (Core.Sessions.SessionTurnOutcomes) and when. Live state only.
    public string? LastTurnOutcome { get; set; }
    public DateTimeOffset? LastTurnEndedAt { get; set; }
    public string? LastTurnError { get; set; }
    // The CLI announced it will retry a failed API request inside the running turn. Live state only.
    public Core.Sessions.SessionProviderRetry? ProviderRetry { get; set; }
}
