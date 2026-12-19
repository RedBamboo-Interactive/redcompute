using RedCompute.Core.Jobs;

namespace RedCompute.PluginSdk;

/// <summary>Server-stamped provenance for provider modes that require a person to drive each turn.</summary>
public static class SessionPersonInput
{
    private const string Kind = "compute-person-input";
    private static readonly AsyncLocal<JobProvenance?> Scope = new();

    public static JobProvenance? Current => Scope.Value;

    public static IDisposable Push(JobProvenance provenance)
    {
        var previous = Scope.Value;
        Scope.Value = provenance;
        return new Restore(previous);
    }

    private sealed class Restore(JobProvenance? previous) : IDisposable
    {
        public void Dispose() => Scope.Value = previous;
    }

    public static JobProvenance Stamp(JobProvenance provenance, bool personPresent)
    {
        var context = provenance.Context.Where(reference => reference.Kind != Kind).ToList();
        if (personPresent) context.Add(new JobContextReference(Kind, "direct"));
        return provenance with { Context = context };
    }

    public static bool IsDirect(JobProvenance provenance, string? owner)
        => owner is not null && provenance.OnBehalfOf.Kind == "user" && provenance.OnBehalfOf.Id == owner
            && provenance.Cause is not (JobCauses.Agent or JobCauses.App or JobCauses.OtherPerson)
            && provenance.Context.Any(reference => reference.Kind == Kind && reference.Id == "direct");

    /// <summary>
    /// Read back from an input's stored provenance: its owner typed it in their own browser page. True
    /// for the person-present stamp (<see cref="IsDirect"/>), for a cause the kernel signed as the
    /// beneficiary's, and for the identity a person's browser page mints for itself, directly or after
    /// one kernel hop: the shape RedCompute's own person-present check accepts for a request, which is
    /// how Code reaches RedCompute. Never an Agent's, an automation's, another person's or an
    /// unverified caller's input. The stored provenance is unchanged by this reading.
    /// </summary>
    public static bool IsPersonTyped(JobProvenance provenance, string? owner)
    {
        if (owner is null || provenance.OnBehalfOf.Kind != "user" || provenance.OnBehalfOf.Id != owner
            || provenance.Assurance != JobProvenanceAssurance.Verified
            || provenance.Cause is JobCauses.Agent or JobCauses.App or JobCauses.OtherPerson
            || provenance.Actor.Kind is "agent" or "automation")
            return false;
        if (IsDirect(provenance, owner) || provenance.Cause == JobCauses.Beneficiary) return true;
        if (provenance.Actor.Kind != "app" || !string.Equals(provenance.Actor.Id, provenance.Origin.App.Id, StringComparison.OrdinalIgnoreCase))
            return false;
        // The signed identity's own steps; RedCompute appends execution and parent-execution itself.
        var steps = provenance.Context.Where(reference => reference.Kind is not ("execution" or "parent-execution" or Kind)).ToList();
        if (steps.Count == 0 || !steps[0].Kind.Equals("browser", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(steps[0].Route))
            return false;
        if (!provenance.Context.Any(reference => reference.Kind == "parent-execution")) return steps.Count == 1;
        return steps.Count == 2 && steps[1].Kind.Equals("redcompute-call", StringComparison.OrdinalIgnoreCase)
            && steps[1].Id is null && steps[1].EntityId is null && steps[1].NameSnapshot is null && steps[1].Route is null;
    }
}

/// <summary>A persistent provider's additional input gate, checked for every item before queue delivery.</summary>
public interface ISessionPersonInputPolicy
{
    bool AllowsInput(string sessionId, JobProvenance provenance);
}
