namespace RedCompute.Plugin.Codex;

public class CodexStreamEvent
{
    public required string Type { get; init; }
    public string? Content { get; init; }
    public string? ToolName { get; init; }
    public object? ToolInput { get; init; }
    public string? ToolResult { get; init; }
    public bool IsPartial { get; init; }
    public string? MessageId { get; init; }
    public string? ParentToolUseId { get; init; }
    /// <summary>Codex assistant-message phase: commentary or final_answer.</summary>
    public string? Phase { get; set; }

    /// <summary>
    /// Provider-neutral turn uid. Settable rather than init-only because the mapper builds events
    /// without knowing the session's current turn — it is stamped on the way out.
    /// </summary>
    public string? MessageUid { get; set; }
    public string? TurnId { get; set; }

    /// <summary>
    /// Correlation id for a parked question, echoed back to
    /// POST /ai-session/sessions/{id}/question. Set only on question / question_resolved.
    /// </summary>
    public string? RequestId { get; init; }
    /// <summary>On question events: question or permission. Permission cards are live-only, never transcript.</summary>
    public string? Kind { get; init; }
    public Core.Sessions.PendingPermissionRequest? Permission { get; init; }
    /// <summary>On a permission's question_resolved: the decision (UnifiedStreamEvent.Decision).</summary>
    public string? Decision { get; init; }
    public List<CodexAttachment>? Attachments { get; init; }
}

public class CodexAttachment
{
    public required string Type { get; init; }
    public string? MimeType { get; init; }
    public string? Data { get; init; }
    public string? Url { get; init; }
}
