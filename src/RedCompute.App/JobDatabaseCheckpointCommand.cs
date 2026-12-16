using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedCompute.App.Data;
using RedCompute.Core.Storage;

namespace RedCompute.App;

internal static class JobDatabaseCheckpointCommand
{
    internal const string Argument = "--checkpoint-job-database";

    internal static bool IsInvocation(string[] args) => args.Contains(Argument, StringComparer.Ordinal);

    internal static int Run(string[] args)
    {
        if (args is not [Argument])
        {
            Console.Error.WriteLine($"Use {Argument} on its own.");
            return 1;
        }

        // Use the same lifetime admission as the ordinary Compute host. Never open SQLite
        // in this command while a managed or standalone host can still write jobs.
        if (HostInstance.TryEnter(HostInstance.RedComputeName) is null)
        {
            Console.Error.WriteLine("RedCompute is running. Stop it before checkpointing its job database.");
            return RedComputeHost.SecondInstanceExitCode;
        }

        try
        {
            var receipt = Checkpoint(ComputeStorage.Current.Database);
            Console.WriteLine(JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web));
            return 0;
        }
        catch (InvalidDataException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Compute could not checkpoint and close its original job database.");
            return 1;
        }
    }

    internal static CheckpointReceipt Checkpoint(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            if ((File.Exists(candidate) || Directory.Exists(candidate))
                && (File.GetAttributes(candidate) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("A Compute database or journal path is not a regular file.");
        }

        if (File.Exists(path + "-journal"))
            throw new InvalidDataException("Recover the outstanding Compute rollback journal before checkpointing.");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = RedComputeDbContext.DatabaseFileName(path),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 1,
        };
        using (var database = new SqliteConnection(connectionString.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """SELECT 1 FROM "Jobs" LIMIT 0""";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var result = command.ExecuteReader();
            if (!result.Read() || result.GetInt64(0) != 0 || result.GetInt64(1) != result.GetInt64(2))
                throw new InvalidDataException("The Compute job database is busy. Stop its readers and writers before checkpointing.");
        }

        using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        if (File.Exists(path + "-journal") || new FileInfo(path + "-wal") is { Exists: true, Length: > 0 })
            throw new InvalidDataException("Compute still has outstanding SQLite journal data after checkpointing.");

        return new(original.Length, File.GetLastWriteTimeUtc(original.SafeFileHandle).Ticks);
    }

    internal sealed record CheckpointReceipt(long DatabaseBytes, long LastWriteUtcTicks);
}
