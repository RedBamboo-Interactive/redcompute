using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.NodeLink.Tests;

public sealed class WorkspaceProjectionLinkTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_node_link_exchanges_a_bounded_save_and_checks_its_binding(bool create)
    {
        using var keys = new E2eKeys();
        var agent = Guid.NewGuid();
        var scope = new SessionRuntimeScope(LinkPair.NodeId, "runtime", "session", 0, "owner", $"workspace:{agent:D}");
        var content = new byte[WorkspaceProjectionProtocol.ChunkBytes * 3 + 3];
        new Random(11).NextBytes(content);
        var request = new WorkspaceProjectionRequest(new(scope, agent),
            create ? WorkspaceProjectionOperation.Create : WorkspaceProjectionOperation.Commit,
            "memory/fixture.md", Length: content.Length, OperationId: Guid.NewGuid(), PageId: Guid.NewGuid(),
            BaseRevision: create ? 0u : 2u, WorkspaceId: Guid.NewGuid(), ParentId: create ? Guid.NewGuid() : null);
        Assert.False((request with { BaseRevision = create ? 2u : 0u }).IsValid(LinkPair.NodeId));
        Assert.False((request with { ParentId = create ? null : Guid.NewGuid() }).IsValid(LinkPair.NodeId));
        int calls = 0;
        var host = new WorkspaceHandler((incoming, bytes, _) =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal(request, incoming);
            Assert.Equal(content, bytes.ToArray());
            return Task.FromResult(new WorkspaceProjectionReply(new(200, Revision: 3), "stored"u8.ToArray()));
        });
        await using var pair = new LinkPair(serverHandler: host, options: LinkOptions.Default,
            nodeFeatures: [WorkspaceProjectionProtocol.Feature], serverFeatures: [WorkspaceProjectionProtocol.Feature],
            clientSecure: keys.ClientSecure(LinkPair.NodeId), serverSecure: keys.ServerSecure).Start();

        var node = await pair.OnlineAsync();
        var reply = await WorkspaceProjectionLink.ExchangeAsync(node, request, content, CancellationToken.None);
        Assert.Equal(new WorkspaceProjectionStatus(200, Revision: 3, Length: 6), reply.Status);
        Assert.Equal("stored"u8.ToArray(), reply.Body);

        var otherNode = request with { Binding = request.Binding with { Scope = scope with { NodeId = "different" } } };
        var rejected = await Assert.ThrowsAsync<LinkChannelResetException>(
            () => WorkspaceProjectionLink.ExchangeAsync(node, otherNode, content, CancellationToken.None));
        Assert.Equal(LinkErrorCodes.InvalidParams, rejected.Code);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Negotiation_without_encryption_never_opens_the_workspace_channel()
    {
        var agent = Guid.NewGuid();
        var scope = new SessionRuntimeScope(LinkPair.NodeId, "runtime", "session", 0, "owner", $"workspace:{agent:D}");
        await using var pair = new LinkPair(nodeFeatures: [WorkspaceProjectionProtocol.Feature],
            serverFeatures: [WorkspaceProjectionProtocol.Feature]).Start();
        var node = await pair.OnlineAsync();
        Assert.False(WorkspaceProjectionProtocol.Available(node));
        await Assert.ThrowsAsync<LinkChannelResetException>(() => WorkspaceProjectionLink.ExchangeAsync(node,
            new(new(scope, agent), WorkspaceProjectionOperation.Probe), ReadOnlyMemory<byte>.Empty, CancellationToken.None));
        Assert.Equal(0, node.OpenChannelCount);
    }

    [Theory]
    [InlineData("../memory.md")]
    [InlineData("memory/../memory.md")]
    [InlineData("memory/name.md:stream")]
    [InlineData("/memory.md")]
    [InlineData("memory/name.md.")]
    public void Invalid_relative_paths_are_refused(string path)
        => Assert.False(WorkspaceProjectionProtocol.ValidPath(path, allowRoot: false));

    private sealed class WorkspaceHandler(
        Func<WorkspaceProjectionRequest, ReadOnlyMemory<byte>, CancellationToken, Task<WorkspaceProjectionReply>> apply) : LinkHandler
    {
        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info)
            => WorkspaceProjectionLink.Accept(session, LinkPair.NodeId, info, apply);
    }
}
