using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.Auth;
using RedCompute.Core.Storage;

namespace RedCompute.App.Services;

internal static class LegacySessionOwnershipMigration
{
    private const string Route = "api/internal/compute/legacy-session-ownership";

    internal static async Task RunAsync(ComputeStorage storage, string redLeafUrl, JwtService jwt,
        SessionInputQueueStore queue, Action<string, Guid?> log, CancellationToken ct)
    {
        if (!Uri.TryCreate(redLeafUrl.TrimEnd('/') + "/", UriKind.Absolute, out var kernel)
            || !kernel.IsLoopback || kernel.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(kernel.UserInfo))
            return;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            {
                BaseAddress = kernel,
            };
            var providers = new (string Id, string File)[]
            {
                ("codex", "codex.db"),
                ("claude-code", "claude.db"),
                ("opencode", "opencode.db"),
            };
            foreach (var (provider, fileName) in providers)
            {
                var path = Path.Combine(storage.PluginDirectory(provider), fileName);
                if (!File.Exists(path)) continue;
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 2,
                }.ToString());
                await connection.OpenAsync(budget.Token);
                var candidates = await ReadCandidatesAsync(connection, budget.Token);
                foreach (var batch in candidates.Chunk(100))
                {
                    var eligible = new List<string>();
                    foreach (var id in batch)
                    {
                        if ((await queue.ListAsync(id, "local-user", includeTerminal: false, budget.Token)).Count == 0)
                            eligible.Add(id);
                    }
                    if (eligible.Count == 0) continue;

                    using var request = new HttpRequestMessage(HttpMethod.Post, Route)
                    {
                        Content = JsonContent.Create(new { provider, sessionIds = eligible }),
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                        jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"]));
                    using var response = await http.SendAsync(request, budget.Token);
                    if (response.StatusCode == HttpStatusCode.NotFound) return;
                    response.EnsureSuccessStatusCode();
                    var committed = await response.Content.ReadFromJsonAsync<CommittedOwners>(budget.Token);
                    if (committed?.UserId is not { } owner || !Guid.TryParse(owner, out var ownerId)
                        || ownerId == Guid.Empty || committed.SessionIds is not { Length: > 0 })
                        continue;

                    var approved = eligible.Intersect(committed.SessionIds, StringComparer.Ordinal);
                    var migrated = await ReassignAsync(connection, approved, owner, budget.Token);
                    if (migrated > 0)
                        log($"[Sessions] Migrated {migrated} legacy {provider} session owner(s)", null);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log("[Sessions] Legacy ownership migration reached its startup budget and will retry on the next start", null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or SqliteException)
        {
            log($"[Sessions] Legacy ownership migration deferred until the next start ({error.GetType().Name})", null);
        }
    }

    private static async Task<List<string>> ReadCandidatesAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT Id FROM Sessions WHERE UserId = 'local-user' AND Status = 'Stopped' AND NodeId IS NULL ORDER BY Id";
        using var rows = await command.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await rows.ReadAsync(ct))
            ids.Add(rows.GetString(0));
        return ids;
    }

    internal static async Task<int> ReassignAsync(SqliteConnection connection, IEnumerable<string> ids,
        string owner, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Sessions SET UserId = $owner
            WHERE Id = $id AND UserId = 'local-user' AND Status = 'Stopped' AND NodeId IS NULL
            """;
        command.Parameters.AddWithValue("$owner", owner);
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);

        var updated = 0;
        foreach (var id in ids)
        {
            idParameter.Value = id;
            updated += await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updated;
    }

    private sealed record CommittedOwners(string? UserId, string[]? SessionIds);
}
