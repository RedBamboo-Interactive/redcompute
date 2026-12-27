namespace RedCompute.Plugin.ClaudeCode;

public interface IClaudeSessionStore
{
    ClaudeSessionRecord? FindSession(string sessionId);
    ClaudeSessionRecord? FindSessionByJobId(Guid jobId);
    List<ClaudeSessionRecord> GetActiveSessions();
    /// <summary>
    /// Rows written by builds before 8cd57bb when an idle process died: Error with the previous
    /// turn's "completed" reason. They are skipped by active recovery and block queued input.
    /// </summary>
    List<ClaudeSessionRecord> GetStrandedIdleExitSessions() => [];
    /// <summary>Rows that still list running background tasks; recovery settles them as lost.</summary>
    List<ClaudeSessionRecord> GetSessionsWithBackgroundTasks() => [];
    /// <summary>
    /// The logical turn of a persisted tool call, for a background child whose launching tool call
    /// is not in the current process's memory.
    /// </summary>
    string? FindToolUseMessageUid(string sessionId, string toolUseId)
        => GetMessages(sessionId).LastOrDefault(message =>
            message.EventType == "tool_use" && message.MessageId == toolUseId)?.MessageUid;
    /// <summary>The input (JSON) of a persisted tool call: a background shell's command.</summary>
    string? FindToolUseInput(string sessionId, string toolUseId)
        => GetMessages(sessionId).LastOrDefault(message =>
            message.EventType == "tool_use" && message.MessageId == toolUseId)?.ToolInput;
    string? GetForkTarget(string sessionId) => null;
    void SetForkTarget(string sessionId, string? targetJson) { }
    /// <summary>Marks this user message and everything after it. They leave every read and stay on disk.</summary>
    void MarkMessagesRolledBack(string sessionId, string messageUid) { }
    List<ClaudeSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false);
    /// <summary>Sessions not dismissed whose last activity is not older than <paramref name="since"/>.</summary>
    List<ClaudeSessionRecord> GetSessionsActiveSince(DateTimeOffset since) => [];
    /// <summary>Turns a person or an app gave the session: its user messages, a steer into a running turn not counted.</summary>
    int CountUserTurns(string sessionId) => 0;
    void SaveSession(ClaudeSessionRecord record);
    void DismissSession(string sessionId);
    void AddMessage(ClaudeMessageRecord message);
    void AddMessages(List<ClaudeMessageRecord> messages);
    List<ClaudeMessageRecord> GetMessages(string sessionId, int limit = 50_000);
    DateTimeOffset GetLastMessageTimestamp(string sessionId);
    Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds);
}
