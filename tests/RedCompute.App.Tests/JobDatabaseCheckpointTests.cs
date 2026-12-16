using System.IO;
using Microsoft.Data.Sqlite;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class JobDatabaseCheckpointTests
{
    [Fact]
    public void Offline_checkpoint_preserves_committed_jobs_in_the_original_database()
    {
        var root = Path.Combine(Path.GetTempPath(), "compute-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = Path.Combine(root, "redcompute.db");
            using var writer = Open(db);
            Execute(writer, """PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE Jobs (Id TEXT PRIMARY KEY, Payload TEXT);""");
            Execute(writer, "INSERT INTO Jobs VALUES ('acknowledged', 'kept')");
            Assert.True(new FileInfo(db + "-wal").Length > 0);

            // SQLite checkpoints on last close. Save the original file and real committed
            // WAL into a second, stopped fixture before closing the seeding connection.
            var stopped = Path.Combine(root, "stopped.db");
            File.Copy(db, stopped);
            File.Copy(db + "-wal", stopped + "-wal");
            writer.Close();

            var receipt = JobDatabaseCheckpointCommand.Checkpoint(stopped);
            Assert.Equal(new FileInfo(stopped).Length, receipt.DatabaseBytes);
            Assert.True(!File.Exists(stopped + "-wal") || new FileInfo(stopped + "-wal").Length == 0);
            using var restarted = Open(stopped);
            using var check = restarted.CreateCommand();
            check.CommandText = "PRAGMA quick_check";
            Assert.Equal("ok", check.ExecuteScalar());
            check.CommandText = "SELECT Payload FROM Jobs WHERE Id='acknowledged'";
            Assert.Equal("kept", check.ExecuteScalar());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Offline_checkpoint_refuses_an_active_sqlite_writer()
    {
        var root = Path.Combine(Path.GetTempPath(), "compute-checkpoint-busy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = Path.Combine(root, "redcompute.db");
            using var writer = Open(db);
            Execute(writer, """PRAGMA journal_mode=WAL; CREATE TABLE Jobs (Id TEXT PRIMARY KEY); INSERT INTO Jobs VALUES ('acknowledged');""");
            using var transaction = writer.BeginTransaction(deferred: false);
            Assert.Throws<InvalidDataException>(() => JobDatabaseCheckpointCommand.Checkpoint(db));
            transaction.Rollback();
            using var check = writer.CreateCommand();
            check.CommandText = "SELECT Id FROM Jobs";
            Assert.Equal("acknowledged", check.ExecuteScalar());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
