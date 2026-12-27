using Microsoft.EntityFrameworkCore;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Codex;

public class CodexSessionStore : ICodexSessionStore
{
    private readonly string? _nodeId;

    public CodexSessionStore() : this(null) { }

    /// <param name="nodeId">
    /// The node id new rows are stamped with (<c>INodeRegistry.StampNodeId</c>): null when the node
    /// identity is not persisted, so those rows stay NULL and read as the legacy node.
    /// </param>
    public CodexSessionStore(string? nodeId)
        => _nodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;

    internal static AiSessionSnapshot ToSnapshot(CodexSessionRecord r) => new()
    {
        Provider = "codex",
        ProviderEntity = r.ProviderEntity,
        Id = r.Id,
        Title = r.Title,
        ProjectName = r.ProjectName,
        ProjectPath = r.ProjectPath,
        NodeId = r.NodeId,
        Placement = r.Placement,
        RepositoryId = r.RepositoryId,
        Status = r.Status,
        StopReason = r.StopReason,
        StartedAt = r.StartedAt,
        Model = r.Model,
        MessageCount = r.MessageCount,
        CostUsd = r.CostUsd,
        InputTokens = r.InputTokens,
        PromptCache = r.PromptCache,
        CompactionCount = r.CompactionCount,
        OutputTokens = r.OutputTokens,
        CacheReadInputTokens = r.CachedInputTokens,
        ContextTokens = r.ContextTokens,
        JobId = r.JobId,
        Dismissed = r.Dismissed,
        // Session reads are served from the RedLeaf mirror, not from this database — so a column
        // missing here is invisible in the API even when the local row is perfectly correct.
        ExternalSessionId = r.ThreadId,
        ContextWindow = r.ContextWindow,
        Effort = r.Effort,
        QualityTier = r.QualityTier,
        Source = r.Source,
        ExecutionProfile = r.ExecutionProfile,
        UserId = r.UserId,
    };

    private static AiMessageSnapshot ToSnapshot(CodexMessageRecord m) => new()
    {
        Provider = "codex",
        SessionId = m.SessionId,
        Role = m.Role,
        EventType = m.EventType,
        Content = m.Content,
        ToolName = m.ToolName,
        ToolInput = m.ToolInput,
        ToolResult = m.ToolResult,
        MessageId = m.MessageId,
        Phase = m.Phase,
        MessageUid = m.MessageUid,
        TurnId = m.TurnId,
        ParentToolUseId = m.ParentToolUseId,
        AttachmentsJson = m.AttachmentsJson,
        Timestamp = m.Timestamp,
    };

    public CodexSessionRecord? FindSession(string sessionId)
    {
        using var db = new CodexDbContext();
        // Read-only: the context is disposed on return, so tracking the row would buy nothing.
        return db.Sessions.AsNoTracking().FirstOrDefault(s => s.Id == sessionId);
    }

    public CodexSessionRecord? FindSessionByJobId(Guid jobId)
    {
        using var db = new CodexDbContext();
        return db.Sessions.FirstOrDefault(s => s.JobId == jobId);
    }

    public List<CodexSessionRecord> GetActiveSessions()
    {
        using var db = new CodexDbContext();
        return db.Sessions
            .Where(s => s.Status == "Active" || s.Status == "Starting" || s.Status == "Idle" || s.Status == "Waiting")
            .ToList();
    }

    public List<CodexSessionRecord> GetSessionsWithStopReason(string status, string stopReason)
    {
        using var db = new CodexDbContext();
        return db.Sessions
            .Where(s => s.Status == status && s.StopReason == stopReason)
            .ToList();
    }

    public List<CodexSessionRecord> GetSessionsWithoutJobs()
    {
        using var db = new CodexDbContext();
        return db.Sessions
            .Where(s => s.JobId == null && s.ThreadId != null)
            .OrderBy(s => s.StartedAt)
            .ToList();
    }

    public List<CodexSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false)
    {
        using var db = new CodexDbContext();
        var query = db.Sessions.Where(s => !excludeIds.Contains(s.Id));
        if (!includeDismissed) query = query.Where(s => !s.Dismissed);
        return query
            .OrderByDescending(s => s.StartedAt)
            .Take(limit)
            .ToList();
    }

    public List<CodexSessionRecord> GetSessionsActiveSince(DateTimeOffset since)
    {
        using var db = new CodexDbContext();
        return db.Sessions.AsNoTracking().Where(s => !s.Dismissed && s.LastActivity >= since).ToList();
    }

    public int CountUserTurns(string sessionId)
    {
        using var db = new CodexDbContext();
        var messages = db.Messages.Where(m => m.SessionId == sessionId && !m.RolledBack);
        var given = messages.Count(m => m.Role == "user" && m.EventType == "text");
        // Everything one turn says shares a uid, so a message steered into it does not make a second turn.
        return given < 2 ? given : Math.Min(given, messages
            .Where(m => m.Role == "assistant" && m.ParentToolUseId == null && m.MessageUid != null)
            .Select(m => m.MessageUid).Distinct().Count());
    }

    public void SaveSession(CodexSessionRecord record)
    {
        using var db = new CodexDbContext();
        var existing = db.Sessions.Find(record.Id);
        if (existing != null)
        {
            existing.ProjectName = record.ProjectName;
            existing.ProjectPath = record.ProjectPath;
            existing.ScratchDirectory = record.ScratchDirectory;
            existing.HistoryMode = record.HistoryMode;
            existing.RepositoryId = record.RepositoryId;
            existing.Status = record.Status;
            existing.StartedAt = record.StartedAt;
            existing.Model = record.Model;
            existing.Title = record.Title;
            existing.MessageCount = record.MessageCount;
            existing.CostUsd = record.CostUsd;
            existing.InputTokens = record.InputTokens;
            existing.PromptCache = record.PromptCache;
            existing.CompactionCount = record.CompactionCount;
            existing.OutputTokens = record.OutputTokens;
            existing.CachedInputTokens = record.CachedInputTokens;
            existing.ContextTokens = record.ContextTokens;
            existing.JobId = record.JobId;
            existing.Dismissed = record.Dismissed;
            // Interactive-session columns. Omitting them here does not fail loudly: the value
            // survives the initial INSERT and is then dropped by every subsequent UPDATE, so a
            // field set at start (ThreadId) looks fine while one set mid-turn (ContextWindow)
            // silently never persists.
            existing.ThreadId = record.ThreadId;
            existing.ProcessId = record.ProcessId;
            existing.LastActivity = record.LastActivity;
            existing.Effort = record.Effort;
            existing.QualityTier = record.QualityTier;
            existing.ProviderEntity = record.ProviderEntity;
            existing.DeveloperInstructions = record.DeveloperInstructions;
            existing.ExecutionProfile = record.ExecutionProfile;
            existing.AccessLevel = record.AccessLevel;
            existing.MaxAccessLevel = record.MaxAccessLevel;
            existing.AccessLevelBeforePlan = record.AccessLevelBeforePlan;
            existing.Unattended = record.Unattended;
            existing.AccessLevelSource = record.AccessLevelSource;
            existing.Source = record.Source;
            existing.ContextWindow = record.ContextWindow;
            existing.UserId = record.UserId;
            existing.UserName = record.UserName;
            existing.UserAvatarUrl = record.UserAvatarUrl;
            existing.StopReason = record.StopReason;
            existing.StoppedAt = record.StoppedAt;
            // The node and the placement are the row's, set at insert: the published snapshot carries them as stored.
            record.NodeId = existing.NodeId;
            record.Placement = existing.Placement;
        }
        else
        {
            record.NodeId = _nodeId;
            db.Sessions.Add(record);
        }
        db.SaveChanges();
        SuiteMirror.PublishSession(ToSnapshot(record));
    }

    public void DismissSession(string sessionId)
    {
        using var db = new CodexDbContext();
        var record = db.Sessions.Find(sessionId);
        if (record != null)
        {
            record.Dismissed = true;
            db.SaveChanges();
            SuiteMirror.PublishSession(ToSnapshot(record));
        }
    }

    public void SetUserTurnId(string sessionId, string messageUid, string turnId)
    {
        using var db = new CodexDbContext();
        var message = db.Messages
            .Where(m => m.SessionId == sessionId && m.Role == "user" && m.MessageUid == messageUid)
            .OrderByDescending(m => m.Id)
            .FirstOrDefault();
        if (message is null) return;
        message.ProviderTurnId = turnId;
        db.SaveChanges();
    }

    public string? GetUserTurnId(string sessionId, string messageUid)
    {
        using var db = new CodexDbContext();
        return db.Messages
            .Where(m => m.SessionId == sessionId && m.Role == "user" && m.MessageUid == messageUid)
            .OrderByDescending(m => m.Id)
            .Select(m => m.ProviderTurnId)
            .FirstOrDefault();
    }

    public void MarkMessagesRolledBack(string sessionId, string messageUid)
    {
        using var db = new CodexDbContext();
        var from = db.Messages
            .Where(m => m.SessionId == sessionId && m.Role == "user" && m.MessageUid == messageUid)
            .Select(m => (long?)m.Id)
            .Min();
        if (from is null) return;
        foreach (var message in db.Messages.Where(m => m.SessionId == sessionId && m.Id >= from && !m.RolledBack))
            message.RolledBack = true;
        db.SaveChanges();
    }

    public void AddMessage(CodexMessageRecord message)
    {
        using var db = new CodexDbContext();
        db.Messages.Add(message);
        db.SaveChanges();
        SuiteMirror.PublishMessages([ToSnapshot(message)]);
    }

    public void AddMessages(List<CodexMessageRecord> messages)
    {
        if (messages.Count == 0) return;
        using var db = new CodexDbContext();
        db.Messages.AddRange(messages);
        db.SaveChanges();
        SuiteMirror.PublishMessages(messages.Select(ToSnapshot).ToList());
    }

    public List<CodexMessageRecord> GetMessages(string sessionId, int limit = 50_000)
    {
        using var db = new CodexDbContext();
        return db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId && !m.RolledBack)
            .OrderByDescending(m => m.Id)
            .Take(limit)
            .ToList()
            .OrderBy(m => m.Id)
            .ToList();
    }

    public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds)
    {
        var jobIdSet = new HashSet<Guid>(jobIds);
        using var db = new CodexDbContext();
        return db.Sessions
            .Where(s => s.JobId != null && jobIdSet.Contains(s.JobId.Value))
            .Select(s => new { s.JobId, s.Status })
            .ToList()
            .ToDictionary(r => r.JobId!.Value, r => r.Status);
    }
}
