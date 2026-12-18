using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;

namespace RedCompute.App.Services.Nodes;

internal sealed partial class ControllerRemoteSessions
{
    /// <summary>
    /// Transfer ownership, slice 1b: binds a session the former node zero ran to that machine's session worker, which
    /// takes it over (<see cref="SessionRuntimeOperation.AdoptCarried"/>) and resumes its native thread there. The
    /// logical id stays the session's own; the binding is committed as a start's is, so the session is then an ordinary
    /// remote session of that node. Repeating it (same node, runtime and owner) finds the same reservation and receipt.
    /// </summary>
    internal async Task<ControllerRemoteSession> AdoptCarriedAsync(ClaimsPrincipal caller, string sessionId,
        string nativeThreadId, RemoteSessionPlacement placement, CancellationToken ct)
    {
        var owner = NodeAccess.Subject(caller) ?? throw new ControllerRemoteSessionException(401, "signed_owner_required");
        if (!Identifier(sessionId) || !Identifier(nativeThreadId) || !Identifier(placement.NodeId)
            || !ForwardOpen.IsRuntimeId(placement.RuntimeId) || !Identifier(placement.Workspace) || !Identifier(placement.Revision)
            || !Identifier(placement.ProviderId) || !Identifier(placement.ProviderInstanceId)
            || placement.Model is not null || placement.Effort is not null
            || placement.LaunchTarget is not { Repository: null, Workspace: null })
            throw new ControllerRemoteSessionException(422, "invalid_remote_placement");

        var scope = new SessionRuntimeScope(placement.NodeId, placement.RuntimeId, sessionId, 0, owner, placement.Workspace);
        var key = CarriedRequestId(scope);
        var preview = await InspectAsync(caller, scope, key, placement, ct);
        await queue.ReserveControllerRemoteStartAsync(scope, placement, preview, ct);
        await EnsureScratchNotFinalizedAsync(sessionId, ct);
        if (await queue.ReadBindingSnapshotAsync(sessionId, ct) is { } existing)
            return MatchStart(existing, scope, placement, preview);

        var request = new RemoteSessionLifecycleRequest(placement.Revision, placement.ProviderInstanceId,
            Fence: Fence(preview), LaunchTarget: placement.LaunchTarget, Carried: new(sessionId, nativeThreadId));
        RemoteSessionLifecycleThread thread;
        try
        {
            thread = await ApplyAsync<RemoteSessionLifecycleThread>(caller, scope, SessionRuntimeOperation.AdoptCarried, key,
                request, HttpStatusCode.Created, ct);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && error.InnerException is TimeoutException)
        {
            throw new ControllerRemoteSessionException(504, "remote_native_start_timeout");
        }
        if (!Identifier(thread.RuntimeSessionId) || thread.NativeThreadId != nativeThreadId
            || thread.Revision != placement.Revision || thread.ProviderInstanceId != placement.ProviderInstanceId
            || thread.LaunchTarget != placement.LaunchTarget)
            throw new ControllerRemoteSessionException(502, "remote_thread_mismatch");

        var adopted = new ControllerRemoteSession(scope, placement, preview, thread);
        var committed = await queue.CommitControllerRemoteStartAsync(adopted, CancellationToken.None);
        if (MatchStart(committed, scope, placement, preview) != adopted)
            throw new ControllerRemoteSessionException(409, "remote_start_conflict");
        return adopted;
    }

    /// <summary>One request id per session, node, runtime and owner: a retry replays the worker's receipt.</summary>
    internal static string CarriedRequestId(SessionRuntimeScope scope)
        => "carried-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.OwnerId }, Json)))[..32].ToLowerInvariant();
}
