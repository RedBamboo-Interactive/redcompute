using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

internal sealed record VoiceRelayScope(string Beneficiary, string Agent, string Discussion)
{
    public static VoiceRelayScope? Resolve(HttpContext ctx, string route, string discussionId)
    {
        if (ctx.User.Identity?.IsAuthenticated != true || ctx.User.Identity.AuthenticationType == "LocalDefault"
            || discussionId.Length is 0 or > 128)
            return null;
        try
        {
            if (!ExecutionJobProvenance.TryResolve(ctx, route, out var provenance) || provenance is null
                || provenance.Origin.App.Id != "nova" || provenance.Actor.Kind != "agent"
                || provenance.OnBehalfOf.Kind != "user" || provenance.OnBehalfOf.Id is not { Length: > 0 } beneficiary
                || beneficiary is "local-user" or "system" || beneficiary.StartsWith("service:", StringComparison.OrdinalIgnoreCase)
                || (provenance.Actor.EntityId ?? provenance.Actor.Id) is not { Length: > 0 } agent)
                return null;
            var discussions = provenance.Context.Where(reference => reference.Kind == "discussion").Take(2).ToArray();
            return discussions.Length == 1 && discussions[0].Id == discussionId
                ? new(beneficiary, agent, discussionId)
                : null;
        }
        catch (JobProvenanceValidationException) { return null; }
    }
}

internal sealed class VoiceRelayTickets(TimeProvider? clock = null)
{
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan QuotaWindow = TimeSpan.FromMinutes(1);
    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly Queue<(VoiceRelayScope Scope, DateTimeOffset At)> _attempts = new();

    private sealed record Ticket(VoiceRelayScope Scope, IVoiceRelayProvider Provider,
        VoiceIceServer Native, DateTimeOffset ExpiresAt);

    public bool TryReserveIssuance(VoiceRelayScope scope)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            PruneTickets(now);
            while (_attempts.TryPeek(out var attempt) && now - attempt.At >= QuotaWindow)
                _attempts.Dequeue();
            // Count attempts, including failed mints and spent tickets, to bound upstream usage.
            if (_attempts.Count >= 60 || _attempts.Count(entry => entry.Scope == scope) >= 4)
                return false;
            _attempts.Enqueue((scope, now));
            return true;
        }
    }

    public (string Key, DateTimeOffset ExpiresAt) Issue(
        VoiceRelayScope scope, IVoiceRelayProvider provider, VoiceRelayCredentials credentials)
    {
        var now = _clock.GetUtcNow();
        if (credentials.ExpiresAt <= now) throw new InvalidOperationException("TURN credentials have expired");
        var expiresAt = now + TicketLifetime < credentials.ExpiresAt ? now + TicketLifetime : credentials.ExpiresAt;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            _tickets.Add(key, new(scope, provider, credentials.Native, expiresAt));
        }
        return (key, expiresAt);
    }

    public VoiceIceServer? Consume(string key, VoiceRelayScope scope, IVoiceRelayProvider provider)
    {
        lock (_gate)
        {
            PruneTickets(_clock.GetUtcNow());
            if (!_tickets.TryGetValue(key, out var ticket) || ticket.Scope != scope
                || !ReferenceEquals(ticket.Provider, provider))
                return null;
            _tickets.Remove(key);
            return ticket.Native;
        }
    }

    private void PruneTickets(DateTimeOffset now)
    {
        foreach (var (key, ticket) in _tickets)
            if (ticket.ExpiresAt <= now) _tickets.Remove(key);
    }
}
