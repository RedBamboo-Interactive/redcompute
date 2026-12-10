using System.Text.Json.Serialization;

namespace RedCompute.Core.Sessions;

public class UnifiedStreamEvent
{
    public required string Type { get; init; }
    public string? OriginProvider { get; init; }
    public string? Content { get; init; }
    public string? ToolName { get; init; }
    public object? ToolInput { get; init; }
    public string? ToolResult { get; init; }
    public TranscriptPayloadRef? PayloadRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Projection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TranscriptFieldRef? ToolInputRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TranscriptFieldRef? ToolResultRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolActivity? ToolActivity { get; init; }
    public bool IsPartial { get; init; }
    public string? MessageId { get; init; }
    // Provider-authored assistant-message phase. Codex currently emits
    // commentary and final_answer; null preserves legacy/provider-neutral
    // behavior when a backend does not classify text.
    public string? Phase { get; init; }
    // Provider-neutral message identity minted by RedCompute (not the
    // provider's msg_/toolu_ id). All events of one assistant turn share it;
    // the persisted records carry the same value, so a streamed block and its
    // reloaded counterpart resolve to the same id. Null on legacy events.
    public string? MessageUid { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TurnId { get; init; }
    // The tool call that launched the background work (a subagent) this event belongs to. A child
    // event keeps the launching turn's MessageUid; clients attribute it by this id, never by
    // position or timing. Null for main-loop events.
    public string? ParentToolUseId { get; init; }
    // Set on the first event of a turn the provider started without user input (a background task
    // finishing), and on that turn's terminal status event.
    public TurnOrigin? TurnOrigin { get; init; }
    // Correlation id for a provider control request the client must answer out-of-band
    // (Claude Code's "question" / "question_resolved" events). Echoed back to
    // POST /ai-session/sessions/{id}/question. Null on every other event.
    public string? RequestId { get; init; }
    // On "question" events: "question" or "permission" (PendingSessionQuestion.Kind). Null on
    // other events; a "question" event without it is an ordinary question.
    public string? Kind { get; init; }
    // On a "question" event of kind permission: what waits for approval.
    public PendingPermissionRequest? Permission { get; init; }
    // On "question_resolved" for a permission: allow_once, allow_session or deny (an expired one is
    // deny, with content "timeout"). Content carries the same decision. Null when the card was only
    // withdrawn (cancelled, session ended) and for ordinary questions.
    public string? Decision { get; init; }
    public string? Epoch { get; init; }
    public long? Sequence { get; init; }
    public List<UnifiedAttachment>? Attachments { get; init; }
}

public class UnifiedAttachment
{
    public required string Type { get; init; }
    public string? OriginProvider { get; init; }
    public string? MimeType { get; init; }
    public string? Data { get; init; }
    public string? Url { get; init; }
}
