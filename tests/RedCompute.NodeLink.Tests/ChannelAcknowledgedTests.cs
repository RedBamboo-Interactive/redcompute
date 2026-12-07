using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// <see cref="LinkChannelHandle.WhenSentAcknowledgedAsync"/> (S8 large media M1): it completes only once the peer's
/// handler took every message queued so far, so a sender can deliver what it sent before a RESET (which discards what
/// is still queued), and it throws once the channel is reset.
/// </summary>
public sealed class ChannelAcknowledgedTests
{
    private sealed class GatedHandler : IChannelHandler
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Taken;

        public async ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            await Release.Task;
            Interlocked.Increment(ref Taken);
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
        }
    }

    [Fact]
    public async Task It_waits_for_the_peers_handler_and_throws_after_a_reset()
    {
        var gated = new GatedHandler();
        await using var pair = new LinkPair(nodeHandler: new TestLinkHandler
        {
            Accept = info => info.Class == ChannelClasses.Blob.Name ? new ChannelAcceptance(gated) : null,
        }).Start();
        await pair.OnlineAsync();
        var server = pair.Server.FindSession(LinkPair.NodeId)!;
        var channel = await server.OpenChannelAsync(new ChannelOpenRequest(ChannelClasses.Blob.Name), new RecordingHandler());

        // Nothing sent: done at once.
        await channel.WhenSentAcknowledgedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 0; i < 3; i++) await channel.SendAsync(new byte[1000]);
        var acknowledged = channel.WhenSentAcknowledgedAsync();
        await Task.Delay(200);
        Assert.False(acknowledged.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref gated.Taken));

        gated.Release.TrySetResult();
        await acknowledged.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, Volatile.Read(ref gated.Taken));

        channel.Reset(LinkErrorCodes.Closed, "done");
        await Assert.ThrowsAsync<LinkChannelResetException>(() => channel.WhenSentAcknowledgedAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
