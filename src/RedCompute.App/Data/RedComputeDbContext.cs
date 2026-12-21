using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RedCompute.Core.Jobs;
using RedCompute.Core.Logging;
using RedCompute.Core.Storage;

namespace RedCompute.App.Data;

public class RedComputeDbContext : DbContext
{
    private readonly string _dbPath;

    public DbSet<JobRecord> Jobs => Set<JobRecord>();
    public DbSet<JobLifecycleEvent> JobEvents => Set<JobLifecycleEvent>();
    public DbSet<JobOutboxMessage> JobOutbox => Set<JobOutboxMessage>();
    internal DbSet<JobAuditHold> JobAuditHolds => Set<JobAuditHold>();
    internal DbSet<VoiceCallRow> VoiceCalls => Set<VoiceCallRow>();
    public DbSet<LogEntry> LogEntries => Set<LogEntry>();

    public RedComputeDbContext()
    {
        _dbPath = ComputeStorage.Current.Database;
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
    }

    public RedComputeDbContext(string dbPath)
    {
        _dbPath = dbPath;
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// SQLite opens both the file and native sidecars such as -journal, -wal and -shm.
    /// Keep the existing filename for ordinary paths so every caller uses the same SQLite pool.
    /// Use an extended Windows filename when the rollback journal could reach the Win32 limit.
    /// </summary>
    internal static string DatabaseFileName(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal))
            return path;

        const int maxPath = 260;
        const string journalSuffix = "-journal";
        var fullPath = Path.GetFullPath(path);
        return fullPath.Length + journalSuffix.Length >= maxPath ? @"\\?\" + fullPath : path;
    }

    /// <summary>Opens an owned server database alongside RedCompute's job store.</summary>
    internal static SqliteConnection OpenServerDatabase(string databasePath, int timeoutSeconds)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFileName(databasePath),
            DefaultTimeout = timeoutSeconds,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// How long adding <c>Jobs.NodeId</c> took, when this <see cref="MigrateSchema"/> added it; null
    /// when the column already existed. Logged at boot so the cost on a large live database is recorded.
    /// </summary>
    public TimeSpan? NodeIdColumnAddedIn { get; private set; }

    public void MigrateSchema()
    {
        var conn = Database.GetDbConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();

        // Nullable, no default, no CHECK, no index: SQLite rewrites only the schema text, never a
        // row, whatever the table's size. Old rows read NULL, which means the legacy node.
        cmd.CommandText = "ALTER TABLE Jobs ADD COLUMN NodeId TEXT";
        var timer = Stopwatch.StartNew();
        try
        {
            cmd.ExecuteNonQuery();
            NodeIdColumnAddedIn = timer.Elapsed;
        }
        catch { /* column already exists */ }
        foreach (var col in new[]
        {
            ("Progress", "REAL"), ("ProviderStartedAt", "TEXT"), ("ResultJson", "TEXT"), ("Name", "TEXT"),
            ("Rationale", "TEXT"), ("CostUsd", "REAL"), ("CallerInfo", "TEXT"),
            ("IdempotencyKey", "TEXT"), ("IdempotencyScope", "TEXT"),
            ("IdempotencyFingerprint", "TEXT"), ("CreationProvenanceJson", "TEXT"),
            ("UserId", "TEXT"), ("UserName", "TEXT"), ("UserAvatarUrl", "TEXT"),
            ("ExternalExecution", "INTEGER NOT NULL DEFAULT 0"), ("ParentJobId", "TEXT"),
            ("LeaseOwner", "TEXT"), ("LeaseTokenHash", "TEXT"),
            ("LeaseExpiresAt", "TEXT"), ("AttemptCount", "INTEGER NOT NULL DEFAULT 0"),
            ("Confidential", "INTEGER NOT NULL DEFAULT 0"),
            ("KeepResident", "INTEGER NOT NULL DEFAULT 0"),
            ("SupervisorSessionId", "TEXT"), ("PlacementWhy", "TEXT")
        })
        {
            cmd.CommandText = $"ALTER TABLE Jobs ADD COLUMN {col.Item1} {col.Item2}";
            try { cmd.ExecuteNonQuery(); } catch { /* column already exists */ }
        }

        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS LogEntries (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp TEXT NOT NULL,
                Tag TEXT NOT NULL DEFAULT '',
                TagCategory TEXT NOT NULL DEFAULT 'debug',
                Message TEXT NOT NULL DEFAULT '',
                FullMessage TEXT NOT NULL DEFAULT '',
                TagColor TEXT NOT NULL DEFAULT '#72767D',
                IsMultiline INTEGER NOT NULL DEFAULT 0,
                IsError INTEGER NOT NULL DEFAULT 0,
                JobId TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_LogEntries_JobId ON LogEntries(JobId);
            CREATE INDEX IF NOT EXISTS IX_LogEntries_Timestamp ON LogEntries(Timestamp);
            CREATE INDEX IF NOT EXISTS IX_LogEntries_Tag ON LogEntries(Tag);

            CREATE TABLE IF NOT EXISTS JobEvents (
                Id TEXT PRIMARY KEY,
                JobId TEXT NOT NULL,
                Kind TEXT NOT NULL,
                OccurredAt TEXT NOT NULL,
                ProvenanceJson TEXT NULL,
                DataJson TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX IF NOT EXISTS IX_JobEvents_JobId_OccurredAt ON JobEvents(JobId, OccurredAt);
            CREATE TRIGGER IF NOT EXISTS TR_JobEvents_Immutable
            BEFORE UPDATE ON JobEvents
            BEGIN
                SELECT RAISE(ABORT, 'JobEvents are immutable');
            END;

            CREATE TABLE IF NOT EXISTS JobOutbox (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                MessageId TEXT NOT NULL,
                Kind TEXT NOT NULL,
                JobId TEXT NOT NULL,
                JobEventId TEXT NULL,
                PayloadJson TEXT NOT NULL DEFAULT '{}',
                CreatedAt TEXT NOT NULL,
                NextAttemptAt TEXT NOT NULL,
                Attempts INTEGER NOT NULL DEFAULT 0,
                AcknowledgedAt TEXT NULL,
                LastError TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_JobOutbox_MessageId ON JobOutbox(MessageId);
            CREATE INDEX IF NOT EXISTS IX_JobOutbox_Pending ON JobOutbox(AcknowledgedAt, NextAttemptAt);
            CREATE INDEX IF NOT EXISTS IX_JobOutbox_JobId ON JobOutbox(JobId);

            CREATE TABLE IF NOT EXISTS JobAuditHolds (
                OutboxId INTEGER PRIMARY KEY,
                JobId TEXT NOT NULL,
                Reason TEXT NOT NULL,
                HeldAt TEXT NOT NULL,
                SupersededBy INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS IX_JobAuditHolds_JobId ON JobAuditHolds(JobId);
            CREATE INDEX IF NOT EXISTS IX_JobAuditHolds_Reason_HeldAt ON JobAuditHolds(Reason, HeldAt);

            CREATE TABLE IF NOT EXISTS JobAuditState (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Jobs_IdempotencyFingerprint ON Jobs(IdempotencyFingerprint);
            CREATE INDEX IF NOT EXISTS IX_Jobs_IdempotencyScope_Key ON Jobs(IdempotencyScope, IdempotencyKey);
            CREATE INDEX IF NOT EXISTS IX_Jobs_ParentJobId ON Jobs(ParentJobId);
            CREATE INDEX IF NOT EXISTS IX_Jobs_SupervisorSessionId ON Jobs(SupervisorSessionId);
            CREATE INDEX IF NOT EXISTS IX_Jobs_ExternalLease ON Jobs(ExternalExecution, Status, LeaseExpiresAt);

            CREATE TABLE IF NOT EXISTS TranscriptCursors (
                SessionKey TEXT PRIMARY KEY,
                Epoch TEXT NOT NULL,
                LastSequence INTEGER NOT NULL
            );
            """ + CreateVoiceCallsSql;
        cmd.ExecuteNonQuery();

        cmd.CommandText = $"SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = '{JobListIndex}'";
        if (cmd.ExecuteScalar() is null)
        {
            timer.Restart();
            cmd.CommandText = CreateJobListIndexSql;
            cmd.ExecuteNonQuery();
            JobListIndexBuiltIn = timer.Elapsed;
        }

        cmd.CommandText = $"SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = '{JobConcurrencyIndex}'";
        if (cmd.ExecuteScalar() is null)
        {
            timer.Restart();
            cmd.CommandText = CreateJobConcurrencyIndexSql;
            cmd.ExecuteNonQuery();
            JobConcurrencyIndexBuiltIn = timer.Elapsed;
        }
    }

    /// <summary>
    /// The content-free Leaf Voice call records (<see cref="VoiceCallRow"/>). The same shape
    /// <c>EnsureCreated</c> gives a fresh database, for one that predates it.
    /// </summary>
    internal const string CreateVoiceCallsSql = """

        CREATE TABLE IF NOT EXISTS VoiceCalls (
            Id TEXT NOT NULL PRIMARY KEY,
            UserId TEXT NULL,
            Provider TEXT NOT NULL,
            Model TEXT NULL,
            IsRoom INTEGER NOT NULL DEFAULT 0,
            DiscussionId TEXT NULL,
            OriginApp TEXT NULL,
            Status TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            ConnectedAt TEXT NULL,
            ClosedAt TEXT NULL,
            LastActivityAt TEXT NOT NULL,
            EndReason TEXT NULL,
            ErrorCode TEXT NULL,
            DelegationCount INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS IX_VoiceCalls_UserId_CreatedAt ON VoiceCalls(UserId, CreatedAt);
        CREATE INDEX IF NOT EXISTS IX_VoiceCalls_CreatedAt ON VoiceCalls(CreatedAt);
        CREATE INDEX IF NOT EXISTS IX_VoiceCalls_Status ON VoiceCalls(Status);
        """;

    /// <summary>
    /// Everything the job list filters, authorizes and sorts on, in one index. <c>Confidential</c>,
    /// <c>ParentJobId</c>, <c>UserId</c> and <c>CreationProvenanceJson</c> sit behind <c>InputJson</c> and
    /// <c>ResultJson</c> in the row, so reading any of them from the table walks the job's payload pages; from here
    /// SQLite reads them without opening the row. Built once, at the first start that lacks it: that build reads
    /// the whole table.
    /// </summary>
    internal const string JobListIndex = "IX_Jobs_List";

    internal const string CreateJobListIndexSql = """
        CREATE INDEX IF NOT EXISTS IX_Jobs_List ON Jobs(
            QueuedAt, Id, CapabilitySlug, Status, ExternalExecution, ParentJobId, Confidential, UserId,
            CreationProvenanceJson)
        """;

    /// <summary>
    /// How long building <see cref="JobListIndex"/> took, when this <see cref="MigrateSchema"/> built it; null when
    /// it already existed. Logged at boot.
    /// </summary>
    public TimeSpan? JobListIndexBuiltIn { get; private set; }

    /// <summary>
    /// The index the concurrency aggregate reads (GET /jobs/concurrency): every job that ended since a moment, with when it
    /// started, its status, capability and node, without paging in its input or result.
    /// </summary>
    internal const string JobConcurrencyIndex = "IX_Jobs_Concurrency";

    internal const string CreateJobConcurrencyIndexSql = """
        CREATE INDEX IF NOT EXISTS IX_Jobs_Concurrency ON Jobs(
            CompletedAt, StartedAt, Status, CapabilitySlug, NodeId, Confidential, Id)
        """;

    /// <summary>How long building <see cref="JobConcurrencyIndex"/> took, when this <see cref="MigrateSchema"/> built it; null when it already existed.</summary>
    public TimeSpan? JobConcurrencyIndexBuiltIn { get; private set; }

    /// <summary>
    /// SQLite <c>json_extract</c>, for queries that must read one scalar out of a JSON column
    /// without materialising the rest of it. Only translatable inside LINQ-to-SQL.
    /// </summary>
    public static string? JsonExtract(string? json, string path)
        => throw new NotSupportedException("json_extract is only available in database queries");

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = DatabaseFileName(_dbPath) }.ToString());
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDbFunction(typeof(RedComputeDbContext).GetMethod(nameof(JsonExtract))!)
            .HasName("json_extract").IsBuiltIn();

        modelBuilder.Entity<JobRecord>(entity =>
        {
            entity.HasKey(j => j.Id);
            entity.Property(j => j.Status).HasConversion<string>();
            entity.Property(j => j.QueuedAt).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
            entity.Property(j => j.StartedAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            entity.Property(j => j.CompletedAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            entity.Property(j => j.ProviderStartedAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            entity.HasIndex(j => j.CapabilitySlug);
            entity.HasIndex(j => j.Status);
            entity.HasIndex(j => j.QueuedAt);
            entity.HasIndex(j => j.IdempotencyKey).IsUnique(false);
            entity.HasIndex(j => new { j.IdempotencyScope, j.IdempotencyKey }).IsUnique(false);
            entity.HasIndex(j => j.IdempotencyFingerprint).IsUnique(false);
            entity.HasIndex(j => j.ParentJobId).IsUnique(false);
            entity.HasIndex(j => j.SupervisorSessionId).IsUnique(false);
            entity.HasIndex(j => new { j.ExternalExecution, j.Status, j.LeaseExpiresAt }).IsUnique(false);
            entity.Property(j => j.LeaseExpiresAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            // Written exactly as given (absolute, so a rolled-back build reads it); a relative value is accepted on read.
            entity.Property(j => j.OutputLocation).HasConversion(
                v => v,
                v => JobOutputPaths.Resolve(v));
            entity.Ignore(j => j.DurationMs);
            entity.Ignore(j => j.CreationProvenance);
            entity.Ignore(j => j.IsIdempotencyReuse);
        });

        modelBuilder.Entity<JobLifecycleEvent>(entity =>
        {
            entity.ToTable("JobEvents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).HasConversion<string>();
            entity.Property(e => e.OccurredAt).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
            entity.HasIndex(e => new { e.JobId, e.OccurredAt });
            entity.Ignore(e => e.Provenance);
        });

        modelBuilder.Entity<JobOutboxMessage>(entity =>
        {
            entity.ToTable("JobOutbox");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Kind).HasConversion<string>();
            entity.Property(e => e.CreatedAt).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
            entity.Property(e => e.NextAttemptAt).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
            entity.Property(e => e.AcknowledgedAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            entity.HasIndex(e => e.MessageId).IsUnique();
            entity.HasIndex(e => new { e.AcknowledgedAt, e.NextAttemptAt });
        });

        modelBuilder.Entity<JobAuditHold>(entity =>
        {
            entity.ToTable("JobAuditHolds");
            entity.HasKey(hold => hold.OutboxId);
            entity.Property(hold => hold.OutboxId).ValueGeneratedNever();
            entity.Property(hold => hold.HeldAt).HasConversion(
                value => value.ToString("O"), value => DateTimeOffset.Parse(value));
            entity.HasIndex(hold => hold.JobId);
            entity.HasIndex(hold => new { hold.Reason, hold.HeldAt });
        });

        modelBuilder.Entity<VoiceCallRow>(entity =>
        {
            entity.ToTable("VoiceCalls");
            entity.HasKey(call => call.Id);
            entity.Property(call => call.Provider).IsRequired();
            entity.Property(call => call.Status).IsRequired();
            // Round-trip UTC text, as the job tables: since and ordering compare these as strings.
            entity.Property(call => call.CreatedAt).HasConversion(
                value => value.ToUniversalTime().ToString("O"), value => DateTimeOffset.Parse(value));
            entity.Property(call => call.LastActivityAt).HasConversion(
                value => value.ToUniversalTime().ToString("O"), value => DateTimeOffset.Parse(value));
            entity.Property(call => call.ConnectedAt).HasConversion(
                value => value.HasValue ? value.Value.ToUniversalTime().ToString("O") : null,
                value => value != null ? DateTimeOffset.Parse(value) : null);
            entity.Property(call => call.ClosedAt).HasConversion(
                value => value.HasValue ? value.Value.ToUniversalTime().ToString("O") : null,
                value => value != null ? DateTimeOffset.Parse(value) : null);
            entity.HasIndex(call => new { call.UserId, call.CreatedAt });
            entity.HasIndex(call => call.CreatedAt);
            entity.HasIndex(call => call.Status);
        });

        modelBuilder.Entity<LogEntry>(entity =>
        {
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).ValueGeneratedOnAdd();
            entity.HasIndex(l => l.JobId);
            entity.HasIndex(l => l.Timestamp);
            entity.HasIndex(l => l.Tag);
            entity.Ignore(l => l.TimestampText);
            entity.Ignore(l => l.PreviewMessage);
        });
    }
}
