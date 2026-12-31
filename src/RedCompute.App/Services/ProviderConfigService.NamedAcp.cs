using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

internal sealed record NamedAcpAgent(string Name, NamedAcpLaunch Launch);
internal sealed record NamedAcpCatalog(string OwnerId, NamedAcpAgent[] Agents);

public partial class ProviderConfigService
{
    private static readonly Regex NamedProviderSlug = new(@"\A[a-z0-9][a-z0-9-]{0,63}\z");
    private static readonly Regex BareExecutable = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z");
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
        { "auto", "automatic", "default", "manual", "local", "none", "provider-acp", "ai-session", "ai-inference" };
    private static readonly HashSet<string> ShellNames = new(StringComparer.OrdinalIgnoreCase)
        { "cmd", "command", "powershell", "pwsh", "sh", "bash", "dash", "zsh", "ksh", "fish", "csh", "tcsh", "wsl", "busybox", "env" };

    internal INamedAcpAgents? NamedAcp { get; private set; }
    private volatile NamedAcpCatalog? _namedAcpSnapshot;
    private volatile bool _namedAcpRead;
    private string? _namedAcpNode;

    internal void AttachNamedAcp(INamedAcpAgents runtime, string nodeId)
    {
        _namedAcpNode = nodeId;
        NamedAcp = runtime;
        runtime.ResolveLaunchAsync = async (provider, ct) =>
            (await RefreshNamedAcpAsync(ct))?.Agents.FirstOrDefault(a => a.Launch.Provider == provider)?.Launch;
    }

    internal NamedAcpCatalog? NamedAcpSnapshot => _namedAcpSnapshot;

    internal bool CouldBeNamedAcp(string provider) => NamedAcp != null && NamedProviderSlug.IsMatch(provider)
        && NamedAcpAccess.IsNamed(provider) && !ReservedNames.Contains(provider)
        && !AliasMap.ContainsKey(provider) && !AliasMap.ContainsValue(provider)
        && !_config.Capabilities.Values.Any(cap => cap.Providers.Keys.Contains(provider, StringComparer.OrdinalIgnoreCase))
        && !HasOrdinaryProvider(provider);

    private bool HasOrdinaryProvider(string provider)
    {
        lock (_lock) return _providers.ContainsKey(provider);
    }

    internal async Task<NamedAcpCatalog?> RefreshNamedAcpAsync(CancellationToken ct)
    {
        if (_namedAcpNode is not { } node || NamedAcp is null) return null;
        try
        {
            var token = _serviceToken();
            if (string.IsNullOrWhiteSpace(token)) return _namedAcpSnapshot = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.RedLeafUrl.TrimEnd('/')}/api/internal/compute/acp-agents");
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await _http.SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                _namedAcpSnapshot = null;
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = doc.RootElement;
            var installation = GetString(root, "installationId");
            var owner = GetString(root, "ownerId");
            if (!ValidScopePart(installation) || !ValidScopePart(owner) || owner is "system" or "local-user"
                || owner!.StartsWith("service:", StringComparison.OrdinalIgnoreCase)
                || !root.TryGetProperty("agents", out var rows) || rows.ValueKind != JsonValueKind.Array)
                return _namedAcpSnapshot = null;

            var agents = new List<NamedAcpAgent>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                var provider = GetString(row, "provider");
                if (provider is null) continue;
                if (!seen.Add(provider)) duplicates.Add(provider);
                var executable = GetString(row, "executable");
                var revision = GetString(row, "revision");
                var name = GetString(row, "name");
                if (GetString(row, "extensionId") != provider || !CouldBeNamedAcp(provider)
                    || !ValidScopePart(revision) || !ValidScopePart(name) || !IsBareExecutable(executable)
                    || !row.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() != 0
                    || row.EnumerateObject().Count() != 6)
                    continue;
                agents.Add(new(name!, new(installation!, node, owner!, provider, provider, revision!, executable!)));
            }
            return _namedAcpSnapshot = new(owner!, agents.Where(a => !duplicates.Contains(a.Launch.Provider)).ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (JsonException) { return _namedAcpSnapshot = null; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            // A picker can still display the last successful response during an outage.
            return null;
        }
    }

    private static bool ValidScopePart(string? value) => value is { Length: > 0 and <= 256 }
        && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool IsBareExecutable(string? value) => value != null && BareExecutable.IsMatch(value)
        && !ShellNames.Contains(value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value);
}
