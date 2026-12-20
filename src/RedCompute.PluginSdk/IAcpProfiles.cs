namespace RedCompute.PluginSdk;

/// <summary>Node-local launch configuration. Only a signed-in administrator may edit or probe it.
/// This is deliberately separate from ordinary entity data, which cannot authorize a process.</summary>
public sealed record AcpLaunch(string Command, string[] Arguments, Dictionary<string, string> Environment);
public sealed record AcpModel(string Id, string Name);
public sealed record AcpProfile(string Slug, string Name, int Version, bool Enabled, AcpLaunch Launch,
    Dictionary<string, string> Modes, AcpModel[] Models, string Owner, string? ConnectionError = null);
public sealed record AcpProbe(AcpModel[] Models, string? Error = null);

public interface IAcpProfiles
{
    // The shared client can outlive the owning extension. Check before every process launch.
    Func<CancellationToken, Task<bool>> CanLaunchAsync { set; }
    IReadOnlyList<AcpProfile> Profiles { get; }
    Task<AcpProbe> ProbeAsync(AcpLaunch launch, CancellationToken ct);
    Task<AcpProfile> SaveAsync(AcpProfile draft, string owner, bool restore, CancellationToken ct);
}
