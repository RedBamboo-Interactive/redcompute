using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedCompute.App.Services.Nodes;
using RedCompute.NodeLink;

namespace RedCompute.App.Services;

internal sealed record ControllerScratchRetirement(SessionRuntimeScope Scope, string RuntimeSessionId,
    string NativeThreadId, string NodePin, string RequestId, int RetentionHours)
{
    internal bool Matches(ControllerRemoteSession? session) => session is not null && !session.ActivationPending
        && session.Scope == Scope && session.Thread.RuntimeSessionId == RuntimeSessionId
        && session.Thread.NativeThreadId == NativeThreadId;
}

internal sealed record ControllerScratchRetirementState(ControllerScratchRetirement Request,
    DateTimeOffset? RetryAt, bool Confirmed, bool Expired);

public sealed partial class SessionInputQueueStore
{
    internal async Task<ControllerScratchRetirementState?> ReadScratchRetirementAsync(string id, CancellationToken ct)
    {
        await using var connection = Open();
        return await ReadScratchRetirementAsync(connection, null, id, ct);
    }

    private static async Task<ControllerScratchRetirementState?> ReadScratchRetirementAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT RequestJson, RetryAt, Confirmed, Expired FROM ControllerScratchRetirements WHERE SessionId=$id";
        Add(command, "$id", id);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(JsonSerializer.Deserialize<ControllerScratchRetirement>(row.GetString(0), JsonOptions)
                ?? throw new InvalidOperationException("Missing durable scratch retirement request"),
            row.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1)), row.GetBoolean(2), row.GetBoolean(3));
    }

    internal async Task ReserveScratchRetirementAsync(ControllerScratchRetirement request, DateTimeOffset retryAt,
        CancellationToken ct)
    {
        await using var connection = Open();
        await using var transaction = connection.BeginTransaction(deferred: false);
        var id = request.Scope.LogicalSessionId;
        var snapshot = await ReadBindingSnapshotAsync(connection, transaction, id, ct);
        if (!request.Matches(snapshot?.Active.Native.Remote))
            throw new ControllerRemoteSessionException(409, "binding_changed");

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ControllerScratchRetirements (SessionId, RequestJson, RetryAt)
            SELECT $id, $request, $retry WHERE NOT EXISTS (
                SELECT 1 FROM SessionQueuedInputs WHERE SessionId=$id AND State IN ('Pending','Delivering','Failed')
            )
            """;
        Add(command, "$id", id);
        Add(command, "$request", JsonSerializer.Serialize(request, JsonOptions));
        Add(command, "$retry", retryAt.ToUnixTimeMilliseconds());
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new ControllerRemoteSessionException(409, "scratch_binding_has_pending_input");
        await transaction.CommitAsync(ct);
    }

    internal async Task<string[]> ReadDueScratchRetirementsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SessionId FROM ControllerScratchRetirements WHERE RetryAt <= $now ORDER BY RetryAt LIMIT 16";
        Add(command, "$now", now.ToUnixTimeMilliseconds());
        await using var row = await command.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await row.ReadAsync(ct)) ids.Add(row.GetString(0));
        return ids.ToArray();
    }

    internal Task<bool> UpdateScratchRetirementAsync(ControllerScratchRetirementState expected,
        ControllerScratchRetirementState state, CancellationToken ct)
        => WriteScratchRetirementAsync(expected, "UPDATE ControllerScratchRetirements SET RetryAt=$retry, Confirmed=$confirmed, Expired=$expired",
            state, ct);

    internal Task<bool> ReleaseUnconfirmedScratchRetirementAsync(ControllerScratchRetirementState expected, CancellationToken ct)
        => WriteScratchRetirementAsync(expected, "DELETE FROM ControllerScratchRetirements", null, ct);

    private async Task<bool> WriteScratchRetirementAsync(ControllerScratchRetirementState expected, string sql,
        ControllerScratchRetirementState? state, CancellationToken ct)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = sql + " WHERE SessionId=$id AND RequestJson=$request AND RetryAt=$previous AND Confirmed=$wasConfirmed AND Expired=0";
        Add(command, "$id", expected.Request.Scope.LogicalSessionId);
        Add(command, "$request", JsonSerializer.Serialize(expected.Request, JsonOptions));
        Add(command, "$previous", expected.RetryAt?.ToUnixTimeMilliseconds() is { } previous ? previous : DBNull.Value);
        Add(command, "$wasConfirmed", expected.Confirmed);
        if (state is not null)
        {
            Add(command, "$retry", state.RetryAt?.ToUnixTimeMilliseconds() is { } retryAt ? retryAt : DBNull.Value);
            Add(command, "$confirmed", state.Confirmed);
            Add(command, "$expired", state.Expired);
        }
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }
}
