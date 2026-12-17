using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IEndpointRouteBuilder = Microsoft.AspNetCore.Routing.IEndpointRouteBuilder;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Nodes;
using RedCompute.Core.Providers;
using RedCompute.NodeLink;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// Transfer ownership, slice 1b: <c>GET /nodes/internal/node-runtimes/{nodeId}</c>, what an adopted old zero serves the
/// new server (contract in <c>docs/leaf-transfer-node-link.md</c>, section 10). The kernel sees node zero only in
/// <c>/nodes</c>, so it reads here which runtimes a remote node reports, which of them serve now, and, for each runtime kind
/// a former node zero ran that the node does not report, the <c>leaf-node</c> command its owner runs on that machine. Same
/// caller rule as <see cref="NodeTransferRoutes"/>; hidden from <c>/discover</c>.
/// </summary>
public sealed class NodeRuntimeReportRoutes(NodeRegistry registry)
{
    public const string Route = "/nodes/internal/node-runtimes/{nodeId}";

    /// <summary>The kinds a former node zero may have run, and the owner's command for each (ports are placeholders).</summary>
    internal static readonly IReadOnlyList<(string Kind, string SetupCommand)> Kinds =
    [
        (RemoteRuntimeKinds.ComfyUi, "leaf-node runtime add comfyui --path <ComfyUI folder> --port 8188 --gpu cuda:0 --accept-graphs-run-installed-nodes"),
        (SessionRuntimeProtocol.Kind, "leaf-node runtime provision ai-session.v1 --port <port> --api-port <port> --repositories <checkouts folder> --providers claude-code,codex"),
        ("tts-local", "leaf-node runtime add tts-local --attach http://127.0.0.1:<port>"),
        ("stt-local", "leaf-node runtime add stt-local --attach http://127.0.0.1:<port>"),
        ("kev-local-quality", "leaf-node runtime add kev-local-quality --attach http://127.0.0.1:<port>"),
    ];

    public static void Map(IEndpointRouteBuilder app, NodeRuntimeReportRoutes routes)
        => app.MapGet(Route, routes.HandleAsync).ExcludeFromDescription();

    public async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!SettingsEndpoints.IsRedLeafService(context.User))
        {
            await Refuse(context, StatusCodes.Status403Forbidden, "service_only", "Only the kernel reads a node's runtimes here.");
            return;
        }
        if (NodeHub.RefusePeer(context) is { } peer)
        {
            await Refuse(context, peer.Status, peer.Code, "Only the kernel's direct loopback call reads a node's runtimes here.");
            return;
        }
        var nodeId = context.Request.RouteValues["nodeId"] as string;
        if (nodeId is null || registry.Find(nodeId) is not { Kind: NodeKind.Remote } node)
        {
            await Refuse(context, StatusCodes.Status404NotFound, "node_not_found", "No remote node has that id.");
            return;
        }
        var placement = registry.Placement(node);
        var runtimes = registry.RuntimesOf(nodeId);
        await context.Response.WriteAsJsonAsync(new
        {
            nodeId,
            attached = node.Link is not null,
            eligible = placement.Eligible,
            reason = placement.Reason,
            runtimes = runtimes.OrderBy(runtime => runtime.Id, StringComparer.Ordinal).Select(runtime =>
            {
                var (status, reason) = RemoteRuntimeKinds.Availability(placement, runtime);
                return new
                {
                    id = runtime.Id,
                    kind = runtime.Kind,
                    label = runtime.Label,
                    status = status.ToString().ToLowerInvariant(),
                    reason,
                    serving = placement.Eligible && runtime.Enabled && runtime.Status == BackendStatus.Running,
                    managed = runtime.Managed == HostRuntimeManagement.Attach ? "attach" : "spawn",
                    capabilities = RemoteRuntimeKinds.Capabilities(runtime.Kind),
                };
            }).ToArray(),
            missing = Kinds.Where(kind => runtimes.All(runtime => runtime.Kind != kind.Kind))
                .Select(kind => new { kind = kind.Kind, setupCommand = kind.SetupCommand }).ToArray(),
        });
    }

    private static Task Refuse(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = code, message });
    }
}
