using RedCompute.PluginSdk;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace RedCompute.Plugin.OpenCode;

public class OpenCodeSessionStore : IOpenCodeSessionStore
{
    private readonly string? _nodeId;
    private readonly string? _owner;

    /// <summary>The store the shared OpenCode instance uses: rows with no runtime owner.</summary>
    public OpenCodeSessionStore() : this(null) { }

    /// <summary>
    /// A view of opencode.db that holds only <paramref name="runtimeOwner"/>'s sessions (null = the
    /// shared instance). Every session-row read is filtered and every inserted row is stamped, so two
    /// provider instances never claim, recover, list or resume each other's sessions. Message reads go
    /// by a session id the caller already owns.
    /// </summary>
    /// <param name="nodeId">
    /// The node id new rows are stamped with (<c>INodeRegistry.StampNodeId</c>): null when the node
    /// identity is not persisted, so those rows stay NULL and read as the legacy node.
    /// </param>
    public OpenCodeSessionStore(string? nodeId, string? runtimeOwner = null)
    {
        _nodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
        _owner = string.IsNullOrWhiteSpace(runtimeOwner) ? null : runtimeOwner.Trim();
    }

    private IQueryable<OpenCodeSessionRecord> Owned(OpenCodeDbContext db)
    {
        var owner = _owner;
        return owner is null
            ? db.Sessions.Where(s => s.RuntimeOwner == null)
            : db.Sessions.Where(s => s.RuntimeOwner == owner);
    }

    /// <summary>
    /// Gives a dedicated instance the rows written for its provider entity (by slug or id) before rows
    /// carried an owner. Without it those sessions stay with the shared instance and its binary.
    /// Returns the number of rows adopted.
    /// </summary>
    internal static int AdoptLegacySessions(string runtimeOwner, string? entityId)
    {
        using var db = new OpenCodeDbContext();
        return db.Sessions
            .Where(s => s.RuntimeOwner == null && s.ProviderEntity != null
                && (EF.Functions.Collate(s.ProviderEntity, "NOCASE") == runtimeOwner
                    || EF.Functions.Collate(s.ProviderEntity, "NOCASE") == entityId))
            .ExecuteUpdate(set => set.SetProperty(s => s.RuntimeOwner, runtimeOwner));
    }

    internal static AiSessionSnapshot ToSnapshot(OpenCodeSessionRecord r) => new()
    {
        Provider = "opencode",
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
        ExternalSessionId = r.OpenCodeSessionId,
        MessageCount = r.MessageCount,
        CostUsd = r.CostUsd,
        InputTokens = r.InputTokens,
        PromptCache = r.PromptCache,
        CompactionCount = r.CompactionCount,
        OutputTokens = r.OutputTokens,
        // ACP usage_update.used is current context usage. The record keeps it in InputTokens.
        ContextTokens = r.InputTokens,
        ContextWindow = r.ContextWindow,
        Effort = r.Effort,
        QualityTier = r.QualityTier,
        JobId = r.JobId,
        Dismissed = r.Dismissed,
        Source = r.Source,
        UserId = r.UserId,
    };

    private static AiMessageSnapshot ToSnapshot(OpenCodeMessageRecord m) => new()
    {
        Provider = "opencode",
        SessionId = m.SessionId,
        Role = m.Role,
        EventType = m.EventType,
        Content = m.Content,
        ToolName = m.ToolName,
        ToolInput = m.ToolInput,
        ToolResult = m.ToolResult,
        MessageId = m.MessageId,
        ProviderPartId = m.ProviderPartId,
        MessageUid = m.MessageUid,
        ParentToolUseId = m.ParentToolUseId,
        Timestamp = m.Timestamp,
        AttachmentsJson = m.AttachmentsJson,
    };

    public OpenCodeSessionRecord? FindSession(string sessionId)
    {
        using var db = new OpenCodeDbContext();
        // Read-only: the context is disposed on return, so tracking the row would buy nothing.
        return Owned(db).AsNoTracking().FirstOrDefault(s => s.Id == sessionId);
    }

    public OpenCodeSessionRecord? FindSessionByJobId(Guid jobId)
    {
        using var db = new OpenCodeDbContext();
        return Owned(db).FirstOrDefault(s => s.JobId == jobId);
    }

    public List<OpenCodeSessionRecord> GetActiveSessions()
    {
        using var db = new OpenCodeDbContext();
        return Owned(db)
            .Where(s => s.Status == "Active" || s.Status == "Starting" || s.Status == "Idle")
            .ToList();
    }

    public List<OpenCodeSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false)
    {
        using var db = new OpenCodeDbContext();
        var query = Owned(db).Where(s => !excludeIds.Contains(s.Id));
        if (!includeDismissed) query = query.Where(s => !s.Dismissed);
        return query
            .OrderByDescending(s => s.StartedAt)
            .Take(limit)
            .ToList();
    }

    public void SaveSession(OpenCodeSessionRecord record)
    {
        using var db = new OpenCodeDbContext();
        var existing = db.Sessions.Find(record.Id);
        if (existing != null)
        {
            // Another instance's row: never write over it, and never move it.
            if (!string.Equals(existing.RuntimeOwner, _owner, StringComparison.Ordinal)) return;

            existing.ProjectName = record.ProjectName;
            existing.ProjectPath = record.ProjectPath;
            existing.ScratchDirectory = record.ScratchDirectory;
            existing.RepositoryId = record.RepositoryId;
            existing.Status = record.Status;
            existing.StopReason = record.StopReason;
            existing.StoppedAt = record.StoppedAt;
            existing.StartedAt = record.StartedAt;
            existing.Model = record.Model;
            existing.Effort = record.Effort;
            existing.InferenceModelsJson = record.InferenceModelsJson;
            existing.InferenceSettingsPinned = record.InferenceSettingsPinned;
            existing.Title = record.Title;
            existing.MessageCount = record.MessageCount;
            existing.CostUsd = record.CostUsd;
            existing.InputTokens = record.InputTokens;
            existing.PromptCache = record.PromptCache;
            existing.CompactionCount = record.CompactionCount;
            existing.OutputTokens = record.OutputTokens;
            existing.ContextWindow = record.ContextWindow;
            existing.JobId = record.JobId;
            existing.Dismissed = record.Dismissed;
            existing.ProcessId = record.ProcessId;
            existing.QualityTier = record.QualityTier;
            existing.ProviderEntity = record.ProviderEntity;
            existing.Source = record.Source;
            existing.UserId = record.UserId;
            existing.UserName = record.UserName;
            existing.UserAvatarUrl = record.UserAvatarUrl;
            existing.AccessLevel = record.AccessLevel;
            existing.MaxAccessLevel = record.MaxAccessLevel;
            existing.AccessLevelBeforePlan = record.AccessLevelBeforePlan;
            existing.Unattended = record.Unattended;
            existing.AccessLevelSource = record.AccessLevelSource;
            if (record.LastActivity.HasValue)
                existing.LastActivity = record.LastActivity;
            // The node and the placement are the row's, set at insert: the published snapshot carries them as stored.
            record.NodeId = existing.NodeId;
            record.Placement = existing.Placement;
        }
        else
        {
            record.RuntimeOwner = _owner;
            record.NodeId = _nodeId;
            db.Sessions.Add(record);
        }
        db.SaveChanges();
        SuiteMirror.PublishSession(ToSnapshot(record));
    }

    public void DismissSession(string sessionId)
    {
        using var db = new OpenCodeDbContext();
        var record = Owned(db).FirstOrDefault(s => s.Id == sessionId);
        if (record != null)
        {
            record.Dismissed = true;
            db.SaveChanges();
            SuiteMirror.PublishSession(ToSnapshot(record));
        }
    }

    public void AddMessage(OpenCodeMessageRecord message)
    {
        using var db = new OpenCodeDbContext();
        db.Messages.Add(message);
        try
        {
            db.SaveChanges();
        }
        catch (DbUpdateException ex) when (IsDuplicateProviderPart(ex, message.ProviderPartId))
        {
            return;
        }
        SuiteMirror.PublishMessages([ToSnapshot(message)]);
    }

    public void AddMessages(List<OpenCodeMessageRecord> messages)
    {
        if (messages.Count == 0) return;
        // Persist locally first, then mirror the whole semantic prefix. Publish
        // duplicates too: a prior mirror may have failed after the local commit.
        foreach (var message in messages)
        {
            using var db = new OpenCodeDbContext();
            if (message.ProviderPartId is { } partId && db.Messages.Any(existing =>
                    existing.SessionId == message.SessionId && existing.ProviderPartId == partId
                    && existing.EventType == message.EventType)) continue;
            db.Messages.Add(message);
            try { db.SaveChanges(); }
            catch (DbUpdateException ex) when (IsDuplicateProviderPart(ex, message.ProviderPartId)) { }
        }
        PublishCompletedMessagesWithParent(messages, FindSession(messages[0].SessionId) is not null);
    }

    /// <summary>
    /// Completed transcript records are children of an ai-session entity in RedLeaf. Persistent
    /// sessions publish that parent from SaveSession, while stateless executions intentionally
    /// have no local session row. Publish a minimal one-shot parent before the checkpoint so the
    /// transcript pipeline can flush the parent upsert before appending its first message.
    /// </summary>
    internal static void PublishCompletedMessagesWithParent(
        IReadOnlyList<OpenCodeMessageRecord> messages,
        bool sessionExists)
    {
        if (messages.Count == 0) return;

        if (!sessionExists)
        {
            var first = messages[0];
            _ = Guid.TryParse(first.SessionId, out var jobId);
            SuiteMirror.PublishSession(new AiSessionSnapshot
            {
                Provider = "opencode",
                Id = first.SessionId,
                Title = "OpenCode one-shot execution",
                ProjectName = "One-shot execution",
                Status = "Stopped",
                StartedAt = messages.Min(message => message.Timestamp),
                MessageCount = messages.Count,
                JobId = jobId == Guid.Empty ? null : jobId,
            });
        }

        SuiteMirror.PublishCompletedMessages(messages.Select(ToSnapshot).ToList());
    }

    public List<OpenCodeMessageRecord> GetMessages(string sessionId, int limit = 50_000)
    {
        using var db = new OpenCodeDbContext();
        return db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderByDescending(m => m.Id)
            .Take(limit)
            .ToList()
            .OrderBy(m => m.Id)
            .ToList();
    }

    public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds)
    {
        var jobIdSet = new HashSet<Guid>(jobIds);
        using var db = new OpenCodeDbContext();
        return Owned(db)
            .Where(s => s.JobId != null && jobIdSet.Contains(s.JobId.Value))
            .Select(s => new { s.JobId, s.Status })
            .ToList()
            .ToDictionary(r => r.JobId!.Value, r => r.Status);
    }

    private static bool IsDuplicateProviderPart(DbUpdateException exception, string? providerPartId) =>
        providerPartId != null
        && exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 };
}
