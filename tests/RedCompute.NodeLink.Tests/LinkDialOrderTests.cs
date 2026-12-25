using RedCompute.NodeLink;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// W44: which connection wins is the order the server accepted the transports in, not the order their hellos were
/// processed in. Every order is forced by hand (no timing): the hello of an accepted transport is sent when the test says.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class LinkDialOrderTests
{
    private static readonly LinkOptions Options = new()
    {
        HeartbeatInterval = TimeSpan.FromSeconds(30),
        MissedHeartbeats = 3,
        AckDelay = TimeSpan.FromMilliseconds(5),
        HandshakeTimeout = TimeSpan.FromSeconds(30),
        Tick = TimeSpan.FromMilliseconds(5),
        SessionRetention = TimeSpan.FromMinutes(1),
    };

    private static byte[] Hello(LinkResume? resume = null)
        => LinkHandshake.HelloFrame(new LinkHello(LinkPair.NodeId, LinkProtocol.Supported, new AgentInfo("0.1.0", "linux", "x64"), [], resume));

    private static async Task<LinkWelcome> WelcomeAsync(ILinkTransport node)
        => LinkHandshake.ReadWelcome(FrameCodec.Decode(await node.ReceiveAsync(CancellationToken.None))).Welcome!;

    [Fact]
    public async Task A_late_hello_of_an_earlier_accepted_connection_is_closed_and_the_live_session_kept()
    {
        await using var pair = new LinkPair(options: Options);
        // c1 is accepted first, c2 second; c2's hello is processed first (c1's is late).
        var (node1, server1) = LinkPipe.Create();
        var run1 = pair.Server.RunAsync(server1, LinkPair.NodeId, CancellationToken.None);
        var (node2, server2) = LinkPipe.Create();
        var run2 = pair.Server.RunAsync(server2, LinkPair.NodeId, CancellationToken.None);

        await node2.SendAsync(Hello(), CancellationToken.None);
        var welcome2 = await WelcomeAsync(node2);
        var live = pair.Server.FindSession(LinkPair.NodeId)!;
        Assert.Equal(welcome2.LinkSessionId, live.LinkSessionId);

        await node1.SendAsync(Hello(), CancellationToken.None);
        var (_, error) = LinkHandshake.ReadWelcome(FrameCodec.Decode(await node1.ReceiveAsync(CancellationToken.None)));
        Assert.Equal("superseded_by_newer_dial", error!.Code);
        Assert.Equal(LinkCloseCodes.Superseded, (await Assert.ThrowsAsync<LinkClosedException>(async () => await node1.ReceiveAsync(CancellationToken.None))).Code);
        Assert.Null(await run1.WaitAsync(TimeSpan.FromSeconds(5)));

        // The live session was neither reset nor detached.
        Assert.Same(live, pair.Server.FindSession(LinkPair.NodeId));
        Assert.False(live.IsReset);
        Assert.True(live.IsAttached);
        Assert.False(run2.IsCompleted);
        await node2.CloseAsync(LinkCloseCodes.Normal, null, CancellationToken.None);
        await run2.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_later_dial_replaces_a_half_dead_session_which_resets_with_link_reset()
    {
        await using var pair = new LinkPair(options: Options);
        var (node1, server1) = LinkPipe.Create();
        var run1 = pair.Server.RunAsync(server1, LinkPair.NodeId, CancellationToken.None);
        await node1.SendAsync(Hello(), CancellationToken.None);
        var welcome1 = await WelcomeAsync(node1);
        var old = pair.Server.FindSession(LinkPair.NodeId)!;
        var hanging = old.CallAsync("test.slow"); // the node never answers: the connection is half dead

        var (node2, server2) = LinkPipe.Create();
        var run2 = pair.Server.RunAsync(server2, LinkPair.NodeId, CancellationToken.None);
        await node2.SendAsync(Hello(), CancellationToken.None); // a new dial that does not resume
        var welcome2 = await WelcomeAsync(node2);

        Assert.NotEqual(welcome1.LinkSessionId, welcome2.LinkSessionId);
        Assert.False(welcome2.Resumed);
        Assert.Equal(LinkCloseCodes.Superseded, (await run1.WaitAsync(TimeSpan.FromSeconds(5)))!.Code);
        Assert.Equal(LinkErrorCodes.LinkReset, (await Assert.ThrowsAsync<LinkRpcException>(() => hanging)).Code);
        Assert.True(old.IsReset);
        Assert.Equal(welcome2.LinkSessionId, pair.Server.FindSession(LinkPair.NodeId)!.LinkSessionId);
        await node2.CloseAsync(LinkCloseCodes.Normal, null, CancellationToken.None);
        await run2.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_resume_naming_the_session_attaches_to_it_after_the_connection_dropped()
    {
        await using var pair = new LinkPair(options: Options);
        var (node1, server1) = LinkPipe.Create();
        var run1 = pair.Server.RunAsync(server1, LinkPair.NodeId, CancellationToken.None);
        await node1.SendAsync(Hello(), CancellationToken.None);
        var welcome1 = await WelcomeAsync(node1);
        var session = pair.Server.FindSession(LinkPair.NodeId)!;
        await node1.CloseAsync(LinkCloseCodes.GoingAway, null, CancellationToken.None);
        await run1.WaitAsync(TimeSpan.FromSeconds(5));

        var (node2, server2) = LinkPipe.Create();
        var run2 = pair.Server.RunAsync(server2, LinkPair.NodeId, CancellationToken.None);
        await node2.SendAsync(Hello(session.ResumeInfo()), CancellationToken.None);
        var welcome2 = await WelcomeAsync(node2);
        Assert.True(welcome2.Resumed);
        Assert.Equal(welcome1.LinkSessionId, welcome2.LinkSessionId);
        Assert.Same(session, pair.Server.FindSession(LinkPair.NodeId));
        await node2.CloseAsync(LinkCloseCodes.Normal, null, CancellationToken.None);
        await run2.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_late_hello_is_still_refused_as_revoked_before_the_order_is_looked_at()
    {
        await using var pair = new LinkPair(options: Options);
        var (node1, server1) = LinkPipe.Create();
        var run1 = pair.Server.RunAsync(server1, LinkPair.NodeId, CancellationToken.None);
        await pair.Server.RevokeAsync(LinkPair.NodeId);
        await node1.SendAsync(Hello(), CancellationToken.None);
        var (_, error) = LinkHandshake.ReadWelcome(FrameCodec.Decode(await node1.ReceiveAsync(CancellationToken.None)));
        Assert.Equal("node_revoked", error!.Code);
        Assert.Equal(LinkCloseCodes.Revoked, (await Assert.ThrowsAsync<LinkClosedException>(async () => await node1.ReceiveAsync(CancellationToken.None))).Code);
        Assert.Null(await run1.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
