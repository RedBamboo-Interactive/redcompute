using Microsoft.AspNetCore.Http;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    internal sealed partial class RemoteSessions
    {
        /// <summary>Providers whose sessions a former node zero's worker takes over.</summary>
        private static readonly string[] CarriedProviders = ["claude-code", "codex"];

        /// <summary>
        /// Transfer ownership, slice 1b (contract in <c>docs/leaf-transfer-node-link.md</c>, section 10.4): resuming a
        /// session the former node zero ran, which is neither this server's own nor bound to a node yet. Its RedLeaf
        /// entity names the node it ran on (<c>node_id</c>, re-tagged to the adopted node at bind-pc) and its native
        /// thread (<c>external_session_id</c>); that node's session worker takes it over and resumes it there. Null when
        /// the session is not such a carried session for this caller (the route answers as before).
        /// </summary>
        internal async Task<IResult?> ResumeCarriedAsync(HttpContext ctx, string id, NodeRegistry nodes)
        {
            var ct = ctx.RequestAborted;
            if (NodeAccess.Subject(ctx.User) is not { } owner) return null;
            var (info, _) = await reader.GetSessionInfoAsync(id);
            if (info is null || info.UserId != owner || info.NodeId is not { } nodeId
                || nodes.Find(nodeId) is not { Kind: NodeKind.Remote } node || node.OwnerUserId != owner)
                return null;
            if (await queue.ReadNodeBindingAsync(id, ct) is not null) return null;
            try
            {
                await AuthorizedProvenanceAsync(ctx, "/ai-session/sessions/{id}/resume");
                if (!CarriedProviders.Contains(info.Provider, StringComparer.Ordinal)
                    || info.ProviderSessionId is not { Length: > 0 } nativeId)
                    throw new ControllerRemoteSessionException(422, "resume_not_supported");
                if (nodes.Placement(node) is { Eligible: false })
                    throw new ControllerRemoteSessionException(409, "node_offline");
                var workers = NodeAccess.ManagedSessionRuntimes(nodes, node.Id).OrderBy(runtime => runtime.Id, StringComparer.Ordinal).ToList();
                if (workers.Count == 0)
                    throw new ControllerRemoteSessionException(409, "provider_unavailable_on_node");
                var carriers = workers.Where(runtime =>
                    runtime.Capabilities.Contains(SessionRuntimeProtocol.ResumeCarriedCapability, StringComparer.Ordinal)).ToList();
                if (carriers.Count == 0)
                    throw new ControllerRemoteSessionException(422, "resume_not_supported");

                var target = new RemoteSessionLaunchTarget(null, null);
                ControllerRemoteSession? adopted = null;
                ControllerRemoteSessionException? unavailable = null;
                await queue.ExplicitResumeAsync(id, async () =>
                {
                    foreach (var runtime in carriers)
                    {
                        var placement = new RemoteSessionPlacement(node.Id, runtime.Id, target.Reference,
                            RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision, info.Provider, info.Provider,
                            null, null, target);
                        try
                        {
                            adopted = await controller.AdoptCarriedAsync(ctx.User, id, nativeId, placement, ct);
                            return true;
                        }
                        catch (ControllerRemoteSessionException error) when (error.Code is "runtime_provider_unavailable"
                            or "remote_placement_mismatch" or "workspace_unavailable")
                        {
                            unavailable = error;
                        }
                    }
                    return false;
                }, ct);
                if (adopted is null)
                    throw unavailable is null ? new ControllerRemoteSessionException(503, "remote_session_unavailable")
                        : new ControllerRemoteSessionException(409, "provider_unavailable_on_node");

                var placed = new
                {
                    nodeId = adopted.Scope.NodeId,
                    sessionRuntime = new
                    {
                        id = adopted.Scope.RuntimeId,
                        workspace = adopted.Placement.Workspace,
                        revision = adopted.Placement.Revision,
                        providerInstanceId = adopted.Placement.ProviderInstanceId,
                    },
                };
                info.Status = SessionStatus.Idle;
                info.StopReason = null;
                await streams.PatchEntityDataAsync($"ai-session-{info.TranscriptProvider ?? info.Provider}-{info.Id}",
                    new { status = info.Status.ToString(), stop_reason = (string?)null, node_id = adopted.Scope.NodeId, placement = placed },
                    ct);
                queue.Signal(id);
                var binding = await queue.ReadNodeBindingAsync(id, ct);
                return Results.Json(binding is null ? info : ProjectRemoteBinding(info, binding));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
        }
    }
}
