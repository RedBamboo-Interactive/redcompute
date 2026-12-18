using System.Globalization;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.PluginSdk;

/// <summary>
/// A session a former node zero ran on this machine, to take over (transfer ownership, slice 1b): its row in that
/// RedCompute's data root, by its session id, with the native thread the controller expects. The new row has the
/// worker's runtime session id, its owner, its provider instance and its access, and the old row's folder, model,
/// title and developer instructions. The old database is only read.
/// </summary>
public sealed record CarriedSessionImport(
    string DataRoot,
    string CarriedSessionId,
    string NativeSessionId,
    string RuntimeSessionId,
    string OwnerId,
    string ProviderInstanceId,
    string AccessLevel,
    string MaxAccessLevel,
    string? ScratchDirectory);

public enum CarriedSessionImportResult
{
    /// <summary>The row is now this provider's, under the runtime session id, stopped and ready to resume.</summary>
    Imported,

    /// <summary>It was imported before under the same runtime session id and native thread.</summary>
    AlreadyImported,

    /// <summary>The old data root has no such session for this provider.</summary>
    NotFound,

    /// <summary>The old row's native thread is not the one the controller names, or the runtime id is taken.</summary>
    NativeMismatch,

    /// <summary>The old row belongs to another person.</summary>
    OwnerMismatch,

    /// <summary>The old row's working folder no longer exists on this machine.</summary>
    ProjectPathMissing,
}

/// <summary>A session provider that takes over a former node zero's sessions on the same machine.</summary>
public interface ICarriedSessionProvider
{
    CarriedSessionImportResult ImportCarriedSession(CarriedSessionImport import);
}

/// <summary>Reading a former node zero's session row, shared by the providers.</summary>
public static class CarriedSessionRows
{
    /// <summary>
    /// The row of <paramref name="sessionId"/> in <c>&lt;dataRoot&gt;/plugins/&lt;pluginId&gt;/&lt;database&gt;</c>, read only,
    /// or null when the database or the row is absent.
    /// </summary>
    public static IReadOnlyDictionary<string, object?>? Read(IExecutionHost host, string dataRoot, string pluginId,
        string database, string sessionId)
    {
        if (!host.PathRules.IsPathFullyQualified(dataRoot)) return null;
        var file = host.Path(host.PathRules.Combine(dataRoot, "plugins", pluginId, database));
        if (!host.Files.FileExists(file)) return null;
        var rows = host.Queries.QuerySqliteReadOnly(file, "SELECT * FROM Sessions WHERE Id = $id LIMIT 1",
            new Dictionary<string, object?> { ["$id"] = sessionId },
            new SqliteReadOptions { Pooling = false, BusyTimeoutMilliseconds = 2000 });
        return rows.Count == 1 ? rows[0] : null;
    }

    public static string? Text(IReadOnlyDictionary<string, object?> row, string column)
        => row.TryGetValue(column, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    public static int Number(IReadOnlyDictionary<string, object?> row, string column)
        => row.TryGetValue(column, out var value) && value is long number and >= 0 and <= int.MaxValue ? (int)number : 0;

    /// <summary>A timestamp as EF Core stored it (ISO 8601 text), or <paramref name="fallback"/>.</summary>
    public static DateTimeOffset Time(IReadOnlyDictionary<string, object?> row, string column, DateTimeOffset fallback)
        => Text(row, column) is { } text
           && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at : fallback;
}
