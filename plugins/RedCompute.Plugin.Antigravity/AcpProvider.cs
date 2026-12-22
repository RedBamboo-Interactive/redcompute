using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.Antigravity;

/// <summary>One node-local ACP client. Launch authority comes exclusively from the
/// interactive administrator's profile, never from a session request or entity settings.</summary>
public sealed partial class AcpProvider : AcpSessionProvider, IAcpProfiles, INamedAcpAgents
{
    public Func<CancellationToken, Task<bool>> CanLaunchAsync { internal get; set; } = _ => Task.FromResult(false);
    public override string ProviderId => "acp";
    public static string ProviderTypeName => "Acp";
    public override string ProviderType => ProviderTypeName;
    private readonly SemaphoreSlim _editing = new(1, 1);
    // Tests share a disposable working directory, but never the session lifecycle lock.
    private readonly SemaphoreSlim _probing = new(1, 1);
    private volatile AcpProfile[] _profiles;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Slug, int Version), string> _failures = new();
    internal void RequireSignIn(AcpProfile profile, string error) => _failures[(profile.Slug, profile.Version)] = error;
    internal void ClearFailure(AcpProfile profile) => _failures.TryRemove((profile.Slug, profile.Version), out _);
    public IReadOnlyList<AcpProfile> Profiles => _profiles.Select(p =>
        _failures.TryGetValue((p.Slug, p.Version), out var message) ? p with { ConnectionError = message } : p).ToArray();

    public AcpProvider(ProviderConfig config, string capabilitySlug, IJobTracker jobs,
        Action<string, Guid?> log, INodeRegistry? nodes = null)
        : this(capabilitySlug, jobs, log, LocalExecutionHost.Shared, ComputeStorage.Current.PluginDirectory("acp"), nodes?.StampNodeId) { }

    internal AcpProvider(string capabilitySlug, IJobTracker jobs, Action<string, Guid?> log,
        IExecutionHost host, string storage, string? nodeId = null)
        : base(new ProviderConfig { Type = ProviderTypeName, EntitySlug = "acp", DisplayName = "ACP agents" },
            capabilitySlug, jobs, log, host, storage, nodeId)
    {
        _profiles = _store.ReadProfiles();
    }

    private static bool SafeArguments(string[] args)
    {
        for (var i = 0; i < args.Length; ++i)
        {
            var arg = args[i];
            if (arg is null || arg.Length > 1024 || arg.Any(char.IsControl)) return false;
            if (arg == "--max-tokens" && i + 1 < args.Length && args[i + 1] is { } count && Regex.IsMatch(count, @"\A[0-9]{1,10}\z"))
                continue;
            if (Regex.IsMatch(arg, @"\A--max-tokens=[0-9]{1,10}\z")) continue;
            if (Regex.IsMatch(arg, @"(?i)(api[-_]?key|token|password|secret|authorization|bearer\s)")) return false;
        }
        return true;
    }

    // Resolve once on the local host, never against an untrusted project working directory.
    private AcpLaunch Resolve(AcpLaunch input)
    {
        if (input is not { Command.Length: > 0 and <= 1024, Arguments.Length: <= 32, Environment.Count: <= 8 }
            || input.Command.Any(char.IsControl)
            || !SafeArguments(input.Arguments)
            || input.Environment.Any(e => e.Key is not ("VIBE_HOME" or "GEMINI_CLI_HOME" or "XDG_CONFIG_HOME" or "XDG_DATA_HOME")
                || string.IsNullOrWhiteSpace(e.Value) || e.Value.Length > 1024 || !Path.IsPathFullyQualified(e.Value) || e.Value.Any(char.IsControl)))
            throw new ArgumentException("Use a local executable, separate arguments without credentials and absolute profile directories.");

        var command = input.Command.Trim();
        bool Found(string file) => Path.IsPathFullyQualified(file) && _host.Files.FileExists(_host.Path(file));
        if (!Path.IsPathFullyQualified(command))
        {
            if (!Regex.IsMatch(command, @"^[a-zA-Z0-9][a-zA-Z0-9_.-]*$"))
                throw new ArgumentException("Choose an executable name or an absolute path.");
            var name = _host.Platform.IsWindows && !command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? command + ".exe" : command;
            var dirs = (_host.Platform.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            command = dirs.Select(d => d.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
                .Select(d => _host.PathRules.Combine(d, name)).FirstOrDefault(Found) ?? "";
        }
        if (!Found(command) || (_host.Platform.IsWindows && !command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Executable not found on this computer. Enter its full path.");
        return input with { Command = command };
    }

    public async Task<AcpProbe> ProbeAsync(AcpLaunch launch, CancellationToken ct)
    {
        launch = Resolve(launch);
        await _probing.WaitAsync(ct);
        try
        {
            var cwd = _host.PathRules.Combine(_storage, "connection-test");
            _host.Files.CreateDirectory(_host.Path(cwd));
            var profile = new AcpProfile("probe", "Connection test", 0, false, launch, [], [], "");
            var info = new UnifiedSessionInfo { Id = "probe", Provider = ProviderId, ProjectName = "Connection test", ProjectPath = cwd };
            string? error = null;
            var session = await OpenAsync(new SavedSession(info, "local", null, Profile: profile), ct, (message, _) => error = message);
            using var connection = session?.Connection;
            ct.ThrowIfCancellationRequested();
            if (session is null) return new([], error ?? "Could not open an ACP session.");
            var models = session.Options.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .DistinctBy(m => m.Id).Select(m => new AcpModel(m.Id, m.Name)).ToArray();
            try
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await connection!.RequestAsync("session/close", new { sessionId = info.ProviderSessionId }, close.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* close is optional */ }
            return models.Length > 0 ? new(models) : new([], "The agent advertised no selectable models.");
        }
        finally { _probing.Release(); }
    }

    public async Task<AcpProfile> SaveAsync(AcpProfile draft, string owner, bool restore, CancellationToken ct)
    {
        await _editing.WaitAsync(ct);
        try
        {
            var prior = _profiles.FirstOrDefault(p => p.Slug == draft.Slug && p.Owner == owner);
            if (prior is null ? draft.Slug != "" || draft.Version != 0 : prior.Version != draft.Version)
                throw new InvalidOperationException("This profile changed. Reopen Providers.");
            if (restore) draft = prior is { Version: > 1 } ? _store.Previous(prior)
                : throw new ArgumentException("No previous version.");
            if (string.IsNullOrWhiteSpace(draft.Name) || draft.Name.Length > 60 || draft.Name.Any(char.IsControl)
                || draft.Modes is null || draft.Modes.Count > 32 || draft.Modes.Keys.Any(k => !Regex.IsMatch(k, "^[a-z0-9-]{1,64}$")))
                throw new ArgumentException("Check the profile name and quality modes.");
            if (!draft.Enabled && prior is null) throw new ArgumentException("Test the profile before saving.");
            var launch = !draft.Enabled ? prior!.Launch : Resolve(draft.Launch);
            var probe = draft.Enabled ? await ProbeAsync(launch, ct) : new AcpProbe(prior?.Models ?? []);
            if (probe.Error is not null) throw new ArgumentException(probe.Error);
            if (!draft.Enabled) draft = draft with { Modes = prior!.Modes };
            if (draft.Modes.Values.Any(id => !probe.Models.Any(m => m.Id == id)) || draft.Enabled && draft.Modes.Count == 0)
                throw new ArgumentException("Assign at least one quality mode using the agent's current model list.");
            var saved = new AcpProfile(prior?.Slug ?? $"acp-{Guid.NewGuid():N}", draft.Name.Trim(),
                (prior?.Version ?? 0) + 1, draft.Enabled, launch, draft.Modes, probe.Models, owner);
            if (_profiles.Any(p => p.Slug != saved.Slug && p.Owner == owner && p.Name.Equals(saved.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Choose a distinct name for this profile.");
            _store.SaveProfile(saved);
            if (prior != null) ClearFailure(prior);
            _profiles = _store.ReadProfiles();
            return saved;
        }
        finally { _editing.Release(); }
    }
}

internal sealed partial class AntigravitySessionStore
{
    internal AcpProfile[] ReadProfiles()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Profiles (Slug TEXT PRIMARY KEY, CurrentProfile TEXT NOT NULL, PreviousProfile TEXT);
            SELECT CurrentProfile FROM Profiles ORDER BY rowid
            """;
        using var rows = cmd.ExecuteReader();
        var profiles = new List<AcpProfile>();
        while (rows.Read()) profiles.Add(JsonSerializer.Deserialize<AcpProfile>(rows.GetString(0), Json)!);
        return profiles.ToArray();
    }

    internal AcpProfile Previous(AcpProfile profile)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT PreviousProfile FROM Profiles WHERE Slug=$slug";
        cmd.Parameters.AddWithValue("$slug", profile.Slug);
        return JsonSerializer.Deserialize<AcpProfile>((string)cmd.ExecuteScalar()!, Json)!;
    }

    internal void SaveProfile(AcpProfile profile)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Profiles(Slug,CurrentProfile) VALUES($slug,$data)
            ON CONFLICT(Slug) DO UPDATE SET PreviousProfile=CurrentProfile, CurrentProfile=excluded.CurrentProfile
            """;
        cmd.Parameters.AddWithValue("$slug", profile.Slug);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(profile, Json));
        cmd.ExecuteNonQuery();
    }
}
