using System.Net.Http;
using System.Security.Claims;
using RedCompute.Core.Nodes;
using RedCompute.Core.Providers;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Services.Nodes;

public sealed partial class NodeHub
{
    /// <summary>
    /// Sends one <c>build.v1</c> command to the node's build runtime over its pinned, encrypted link: the caller must be
    /// be the node's owner: a person's own session or the owner's own Agent (an execution token carries the person it works
    /// for), never an admin who is not the owner, never the kernel with no person. A recipe runs code on the owner's PC and
    /// drives signing and publication, so the rule is narrower than <see cref="NodeUse.Place"/>, which also lets an admin
    /// place. Anyone else is answered exactly as for an unknown node. The node must be eligible and its build runtime enabled and running; the command is a <see cref="BuildRuntimeGrant"/>
    /// signed with the link's controller key (its own domain, 60 seconds), posted over the port forward. The caller disposes
    /// the response; an artefact's body is read from it as it streams.
    /// </summary>
    internal async Task<BuildCommandResponse> SendBuildCommandAsync(ClaimsPrincipal caller, string nodeId, string? runtimeId,
        BuildRuntimeOperation operation, string requestId, byte[] payload, bool streamBody, CancellationToken ct)
    {
        if (_registry.Find(nodeId) is not { Kind: NodeKind.Remote } node || !NodeAccess.Allows(caller, node, NodeUse.Place)
            || node.OwnerUserId is not { Length: > 0 } ownerId
            || NodeAccess.Subject(caller) is not { } subject || !string.Equals(subject, ownerId, StringComparison.OrdinalIgnoreCase))
            throw new NodeHubException("node_not_found", "No accessible node has that id.");
        if (Server.IsRevoked(node.Id) || _registry.Placement(node) is { Eligible: false })
            throw new NodeHubException("node_unavailable", "The node is unavailable.");

        var candidates = _registry.RuntimesOf(node.Id)
            .Where(runtime => runtime.Kind == BuildRuntimeProtocol.Kind && (runtimeId is null || runtime.Id == runtimeId)).ToList();
        if (runtimeId is null && candidates.Count > 1)
            throw new NodeHubException("build_runtime_ambiguous", "The node has several build runtimes; name one with ?runtime=.");
        var runtime = candidates.FirstOrDefault();
        if (runtime is not { Managed: HostRuntimeManagement.Attach, Enabled: true, Status: BackendStatus.Running, Ports.Count: 1 }
            || !runtime.Capabilities.Contains(BuildRuntimeProtocol.Kind, StringComparer.Ordinal))
            throw new NodeHubException("build_runtime_unavailable", "The node's owner has not provisioned a running build runtime.");

        var keyId = Server.FindSession(node.Id)?.ControllerKeyId;
        var key = keyId is null ? null : _options.LinkKeys?.Keys().FirstOrDefault(candidate => NodeLinkKeyInfo.For(candidate.PublicKey).KeyId == keyId);
        if (key is null)
            throw new NodeHubException("secure_node_link_required", "The build runtime requires an active pinned node link.");

        var grant = BuildRuntimeGrant.Issue(key, new BuildRuntimeScope(node.Id, runtime.Id, ownerId), operation, requestId,
            _options.Time.GetUtcNow().AddSeconds(BuildRuntimeGrant.MaxLifetimeSeconds), payload);
        var network = RemoteHost(node.Id).ForRuntime(runtime.Id).Network;
        var baseUrl = $"http://127.0.0.1:{runtime.Ports[0]}";
        // Answers other than an artefact are small JSON; an artefact is streamed to the caller, up to its size limit.
        var client = network.CreateServiceClient(baseUrl, TimeSpan.FromSeconds(streamBody ? 60 : 30),
            () => streamBody ? BuildRuntimeProtocol.MaxArtifactBytes : BuildRuntimeProtocol.MaxExchangeBodyBytes);
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + BuildRuntimeProtocol.PathFor(operation))
            {
                Content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(grant)),
            };
            request.Content.Headers.ContentType = new("application/json");
            var response = await client.SendAsync(request,
                streamBody ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
            return new BuildCommandResponse(client, response);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

/// <summary>A node's answer to a build command, with the client its body streams through (disposed together).</summary>
internal sealed class BuildCommandResponse(HttpClient client, HttpResponseMessage response) : IDisposable
{
    public HttpResponseMessage Response { get; } = response;

    public void Dispose()
    {
        Response.Dispose();
        client.Dispose();
    }
}
