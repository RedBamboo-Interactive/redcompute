using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public sealed partial class SessionInputQueueService : ICacheKeepWarmSessions
{
    bool ICacheKeepWarmSessions.IsDeliveryPaused => IsDeliveryPaused;

    string? ICacheKeepWarmSessions.LogicalSessionId(string provider, string nativeSessionId)
        => BindingCommands is { } binding ? binding.RouteEvent(provider, nativeSessionId)?.SessionId : nativeSessionId;

    (string Provider, string SessionId) ICacheKeepWarmSessions.NativeSession(UnifiedSessionInfo session)
        => BindingCommands?.Binding(session.Id)?.Active.Native is { } native
            ? (native.Target.ProviderId, native.RuntimeSessionId) : (session.Provider, session.Id);

    async Task<bool> ICacheKeepWarmSessions.IsClaimedAsync(string sessionId, CancellationToken ct)
        => HasStopIntent(sessionId) || await HasQueuedInputAsync(sessionId, ct);

    /// <summary>As delivery recovers it for a stopped session, but from the input the session last ran for.</summary>
    async Task<CacheKeepWarmAuthority?> ICacheKeepWarmSessions.ReadAuthorityAsync(string sessionId, CancellationToken ct)
    {
        var (provider, info) = FindSession(sessionId);
        if (provider is null || info is null) return null;
        var item = await _store.FindLastDeliveredAsync(sessionId, ct);
        // A conversation-only session runs without a token.
        if (SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile))
        {
            var provenance = item is not null ? InvocationProvenance(item)
                : info.JobId is { } jobId ? _jobTracker.GetJob(jobId)?.CreationProvenance : null;
            return provenance is null ? null : new(null, provenance);
        }
        if (item is null) return null;
        var native = provider is IIdleNativeMcpProvider resident && resident.HasResidentNativeMcp(sessionId);
        var authority = await ReadRecoveryAuthorityAsync(info, item, ct, native);
        return authority.AccessToken is { } token ? new(token, InvocationProvenance(item)) : null;
    }
}
