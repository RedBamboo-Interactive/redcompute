using System.Diagnostics;
using System.IO;
using Microsoft.EntityFrameworkCore;
using RedCompute.Core.Storage;

using System.Text.Json;

namespace RedCompute.Plugin.ClaudeCode;

public class ClaudeDbContext : DbContext
{
    // Settable so a test can never reach the real database.
    internal static string DbPath { get; set; }

    public DbSet<ClaudeSessionRecord> Sessions => Set<ClaudeSessionRecord>();
    public DbSet<ClaudeMessageRecord> Messages => Set<ClaudeMessageRecord>();

    static ClaudeDbContext()
    {
        var dir = ComputeStorage.Current.PluginDirectory("claude-code");
        Directory.CreateDirectory(dir);
        DbPath = Path.Combine(dir, "claude.db");
    }

    /// <summary>
    /// How long adding <c>Sessions.NodeId</c> took, when this context's <see cref="Initialize"/> added it;
    /// null when the column already existed. The provider logs it once at boot, so the cost of the ALTER
    /// on a large live database is recorded (as RedCompute's own <c>Jobs.NodeId</c>).
    /// </summary>
    public TimeSpan? NodeIdColumnAddedIn { get; private set; }

    /// <summary>How long adding <c>Sessions.Placement</c> took, when <see cref="Initialize"/> added it; null otherwise.</summary>
    public TimeSpan? PlacementColumnAddedIn { get; private set; }

    public void Initialize()
    {
        Database.EnsureCreated();
        MigrateSchema();
    }

    private void MigrateSchema()
    {
        var conn = Database.GetDbConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(Sessions)";
        var columns = new HashSet<string>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        if (!columns.Contains("Source"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN Source TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("StopReason"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN StopReason TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("StoppedAt"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN StoppedAt TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("ProcessId"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN ProcessId INTEGER";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("LastActivity"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN LastActivity TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("QualityTier"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN QualityTier TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("ProviderEntity"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN ProviderEntity TEXT";
            alter.ExecuteNonQuery();
        }

        // Nullable: every row written before dedicated instances were told apart belongs to the
        // shared instance, except those a dedicated instance adopts by its entity at startup.
        if (!columns.Contains("RuntimeOwner"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN RuntimeOwner TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("RepositoryId"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN RepositoryId TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("DeveloperInstructions"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN DeveloperInstructions TEXT";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("ScratchDirectory"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN ScratchDirectory TEXT";
            alter.ExecuteNonQuery();
        }

        foreach (var column in new[] { "UserId", "UserName", "UserAvatarUrl", "BackgroundTasksJson", "PromptCache", "ForkTargetJson",
                     "AccessLevel", "MaxAccessLevel", "AccessLevelBeforePlan", "AccessLevelSource" })
        {
            if (columns.Contains(column)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE Sessions ADD COLUMN {column} TEXT";
            alter.ExecuteNonQuery();
        }

        // Nullable, no default, CHECK or index: SQLite rewrites only the schema text, never a row,
        // whatever the table holds. Existing rows read NULL, which is the legacy node.
        if (!columns.Contains("NodeId"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN NodeId TEXT";
            var timer = Stopwatch.StartNew();
            alter.ExecuteNonQuery();
            NodeIdColumnAddedIn = timer.Elapsed;
        }

        // The same schema-only add: existing rows read NULL, a session started with path fields only.
        if (!columns.Contains("Placement"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN Placement TEXT";
            var timer = Stopwatch.StartNew();
            alter.ExecuteNonQuery();
            PlacementColumnAddedIn = timer.Elapsed;
        }

        // Nullable: a row from before the count reads NULL until its CLI transcript is counted.
        if (!columns.Contains("CompactionCount"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN CompactionCount INTEGER";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("Unattended"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN Unattended INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("DeliveredAsOneMessage"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Sessions ADD COLUMN DeliveredAsOneMessage INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }

        // The cache keep-warm sweep reads the sessions used in the last hours.
        using var recentIndex = conn.CreateCommand();
        recentIndex.CommandText = "CREATE INDEX IF NOT EXISTS IX_Sessions_LastActivity ON Sessions(LastActivity)";
        recentIndex.ExecuteNonQuery();

        using var backfill = conn.CreateCommand();
        backfill.CommandText = "UPDATE Sessions SET Source = 'Nova' WHERE ProjectName = 'nova-workspace' AND Source IS NULL";
        backfill.ExecuteNonQuery();

        cmd.CommandText = "PRAGMA table_info(Messages)";
        var msgColumns = new HashSet<string>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                msgColumns.Add(reader.GetString(1));
        }

        if (!msgColumns.Contains("AttachmentsJson"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Messages ADD COLUMN AttachmentsJson TEXT";
            alter.ExecuteNonQuery();
        }

        if (!msgColumns.Contains("MessageUid"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Messages ADD COLUMN MessageUid TEXT";
            alter.ExecuteNonQuery();
        }

        // Nullable: history written before Claude recorded commentary/final phase keeps null.
        if (!msgColumns.Contains("Phase"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Messages ADD COLUMN Phase TEXT";
            alter.ExecuteNonQuery();
        }

        // Nullable: main-loop records and history written before background work was attributed.
        foreach (var column in new[] { "ParentToolUseId", "TurnOriginJson", "PromptUuid" })
        {
            if (msgColumns.Contains(column)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE Messages ADD COLUMN {column} TEXT";
            alter.ExecuteNonQuery();
        }

        if (!msgColumns.Contains("RolledBack"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Messages ADD COLUMN RolledBack INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
    }

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        options.UseSqlite($"Data Source={DbPath}");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ClaudeMessageRecord>(entity =>
        {
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedOnAdd();
            entity.HasIndex(m => m.SessionId);
            entity.HasIndex(m => m.Timestamp);
            entity.Property(m => m.Timestamp).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
        });

        modelBuilder.Entity<ClaudeSessionRecord>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.PromptCache).HasConversion(
                value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
                value => JsonSerializer.Deserialize<RedCompute.Core.Sessions.PromptCacheUsage>(value, (JsonSerializerOptions?)null));
            entity.Property(s => s.StartedAt).HasConversion(
                v => v.ToString("O"),
                v => DateTimeOffset.Parse(v));
            entity.Property(s => s.LastActivity).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
            entity.Property(s => s.StoppedAt).HasConversion(
                v => v.HasValue ? v.Value.ToString("O") : null,
                v => v != null ? DateTimeOffset.Parse(v) : null);
        });
    }
}
