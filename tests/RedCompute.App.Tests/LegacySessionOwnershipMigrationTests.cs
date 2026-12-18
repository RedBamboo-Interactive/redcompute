using Microsoft.Data.Sqlite;
using RedCompute.App.Services;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class LegacySessionOwnershipMigrationTests
{
    [Fact]
    public async Task MigrateOnlyApprovedStoppedLocalRowsAndAllowReplay()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Sessions (Id TEXT PRIMARY KEY, UserId TEXT, Status TEXT, NodeId TEXT);
            INSERT INTO Sessions VALUES
                ('eligible', 'local-user', 'Stopped', NULL),
                ('unapproved', 'local-user', 'Stopped', NULL),
                ('system', 'system', 'Stopped', NULL),
                ('other', 'other-owner', 'Stopped', NULL),
                ('active', 'local-user', 'Active', NULL),
                ('remote', 'local-user', 'Stopped', 'node-1');
            """;
        await command.ExecuteNonQueryAsync();

        var candidates = new[] { "eligible", "system", "other", "active", "remote" };
        Assert.Equal(1, await LegacySessionOwnershipMigration.ReassignAsync(connection, candidates,
            "sole-owner", CancellationToken.None));
        Assert.Equal(0, await LegacySessionOwnershipMigration.ReassignAsync(connection, candidates,
            "sole-owner", CancellationToken.None));

        command.CommandText = "SELECT Id, UserId FROM Sessions ORDER BY Id";
        using var reader = await command.ExecuteReaderAsync();
        var owners = new Dictionary<string, string>();
        while (await reader.ReadAsync())
            owners.Add(reader.GetString(0), reader.GetString(1));

        Assert.Equal("sole-owner", owners["eligible"]);
        Assert.Equal("local-user", owners["unapproved"]);
        Assert.Equal("system", owners["system"]);
        Assert.Equal("other-owner", owners["other"]);
        Assert.Equal("local-user", owners["active"]);
        Assert.Equal("local-user", owners["remote"]);
    }
}
