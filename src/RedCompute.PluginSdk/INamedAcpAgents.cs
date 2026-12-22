using System.Text.Json.Serialization;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;

namespace RedCompute.PluginSdk;

/// <summary>Launch authority supplied by the verified Leaf registry and pinned to the local node.</summary>
public sealed record NamedAcpLaunch(string InstallationId, string NodeId, string OwnerId,
    string ExtensionId, string Provider, string Revision, string Executable);

public sealed record NamedAcpSettings(long Version, bool Enabled, Dictionary<string, string> Modes,
    string State, AcpModel[] Models, string? Error = null)
{
    [JsonIgnore]
    public bool CanRestore { get; init; }
}

public interface INamedAcpAgents
{
    Func<string, CancellationToken, Task<NamedAcpLaunch?>> ResolveLaunchAsync { set; }
    NamedAcpSettings GetSettings(NamedAcpLaunch launch);
    Task<NamedAcpSettings> ProbeAsync(NamedAcpLaunch launch, CancellationToken ct);
    NamedAcpSettings Configure(NamedAcpLaunch launch, long version, bool enabled, Dictionary<string, string> modes);
    NamedAcpSettings Restore(NamedAcpLaunch launch, long version);
}

public static class NamedAcpAccess
{
    public static bool IsNamed(string? provider) => provider is not null && provider != "acp"
        && !provider.StartsWith("acp-", StringComparison.OrdinalIgnoreCase);

    public static bool AllowsAgent(JobProvenance provenance, string owner) =>
        provenance.Assurance == JobProvenanceAssurance.Verified
        && provenance.OnBehalfOf is { Kind: "user" } beneficiary && beneficiary.Id == owner
        && provenance.Actor is { Kind: "agent", EntityId.Length: > 0 }
        && provenance.Context.Any(c => c.Kind == "execution" && Guid.TryParse(c.Id, out _))
        && provenance.Context.Any(c => c.Kind is "discussion" or "session" or "code-session"
            && !string.IsNullOrWhiteSpace(c.Id ?? c.EntityId))
        && provenance.Cause is not (JobCauses.App or JobCauses.OtherPerson)
        && !provenance.Context.Any(c => c.Kind is "automation" or "workflow" or "heartbeat")
        && !SessionTurnQuestions.RequiresNonInteractive(provenance);
}
