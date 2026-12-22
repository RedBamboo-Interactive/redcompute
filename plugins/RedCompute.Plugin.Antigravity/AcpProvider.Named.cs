using System.IO;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AcpProvider
{
    public Func<string, CancellationToken, Task<NamedAcpLaunch?>> ResolveLaunchAsync { private get; set; }
        = (_, _) => Task.FromResult<NamedAcpLaunch?>(null);

    public NamedAcpSettings GetSettings(NamedAcpLaunch launch) => _store.NamedSettings(launch);

    public NamedAcpSettings Configure(NamedAcpLaunch launch, long version, bool enabled, Dictionary<string, string> modes)
        => Edit(launch, version, _ => new(enabled, modes));

    public NamedAcpSettings Restore(NamedAcpLaunch launch, long version) => Edit(launch, version,
        previous => previous ?? throw new ArgumentException("No previous configuration."));

    private NamedAcpSettings Edit(NamedAcpLaunch launch, long version, Func<NamedAcpConfiguration?, NamedAcpConfiguration> edit)
        => _store.NamedSettings(launch, data =>
        {
            if (data.Settings.Version != version) throw new InvalidOperationException("The ACP agent settings changed.");
            var next = edit(data.Previous);
            if (next.Modes.Values.Any(id => !data.Settings.Models.Any(m => m.Id == id)))
                throw new ArgumentException("Assign models advertised by the current probe.");
            return new(data.Settings with { Enabled = next.Enabled, Modes = next.Modes },
                new(data.Settings.Enabled, data.Settings.Modes));
        });

    public async Task<NamedAcpSettings> ProbeAsync(NamedAcpLaunch launch, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("redcompute-acp-");
        try
        {
            var info = new UnifiedSessionInfo { Id = "probe", Provider = ProviderId, ProjectName = "Connection test", ProjectPath = directory.FullName };
            string? error = null;
            var state = "error";
            var session = await OpenAsync(new SavedSession(info, "local", null, NamedLaunch: launch), ct,
                (message, code) =>
                {
                    error = message;
                    state = code switch
                    {
                        "cli_missing" => "missing",
                        "acp_connection_required" => "signin",
                        "acp_timeout" => "timeout",
                        _ => "error",
                    };
                });
            using var connection = session?.Connection;
            ct.ThrowIfCancellationRequested();
            var models = session?.Options.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .DistinctBy(m => m.Id).Select(m => new AcpModel(m.Id, m.Name)).ToArray() ?? [];
            if (models.Length > 0) state = "ready";
            else error ??= "The agent advertised no selectable models.";
            return _store.NamedSettings(launch, data => data with
            {
                Settings = data.Settings with { Models = models, State = state, Error = error },
            });
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal async Task<NamedAcpLaunch?> FindNamedLaunchAsync(string provider, CancellationToken ct)
        => await ResolveLaunchAsync(provider, ct);

    internal async Task<AcpLaunch?> VerifyNamedLaunchAsync(NamedAcpLaunch pinned, bool probing, CancellationToken ct)
    {
        if (!await IsNamedLaunchCurrentAsync(pinned, probing, ct))
            return null;
        return Resolve(new AcpLaunch(pinned.Executable, [], []));
    }

    internal async Task<bool> IsNamedLaunchCurrentAsync(NamedAcpLaunch pinned, bool probing, CancellationToken ct)
        => await ResolveLaunchAsync(pinned.Provider, ct) == pinned && (probing || GetSettings(pinned).Enabled);
}

internal sealed record NamedAcpConfiguration(bool Enabled, Dictionary<string, string> Modes);
internal sealed record NamedAcpData(NamedAcpSettings Settings, NamedAcpConfiguration? Previous = null)
{
    internal NamedAcpSettings ToSettings(long version) => Settings with
    {
        Version = version,
        CanRestore = Previous is not null && Previous.Modes.Values.All(id => Settings.Models.Any(model => model.Id == id)),
    };
}

internal sealed partial class AntigravitySessionStore
{
    internal NamedAcpSettings NamedSettings(NamedAcpLaunch launch, Func<NamedAcpData, NamedAcpData>? update = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS NamedAcpSettings (
                Version INTEGER PRIMARY KEY AUTOINCREMENT, Scope TEXT NOT NULL UNIQUE, Data TEXT NOT NULL
            );
            SELECT Version, Data FROM NamedAcpSettings WHERE Scope=$scope;
            """;
        cmd.Parameters.AddWithValue("$scope", JsonSerializer.Serialize(launch, Json));
        NamedAcpData? data = null;
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                data = JsonSerializer.Deserialize<NamedAcpData>(row.GetString(1), Json)!;
                data = data with { Settings = data.Settings with { Version = row.GetInt64(0) } };
            }
        }

        if (data is not null && update is null) return data.ToSettings(data.Settings.Version);
        data ??= new(new(0, false, [], "untested", []));
        data = update?.Invoke(data) ?? data;
        cmd.CommandText = """
            INSERT INTO NamedAcpSettings (Scope, Data) VALUES ($scope, $data)
            ON CONFLICT(Scope) DO UPDATE SET Version=excluded.Version, Data=excluded.Data
            RETURNING Version;
            """;
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(data, Json));
        var version = (long)cmd.ExecuteScalar()!;
        tx.Commit();
        return data.ToSettings(version);
    }
}
