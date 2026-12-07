using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// S8 large media M1, the node's side of the <c>range</c> operation over the real encrypted in-process link of
/// <see cref="AssetStoreRig"/>: the feature, the block list the write keeps beside <c>files/</c>, ranges served block by
/// block against that list, every refusal with zero bytes, the separate pool of four, cancel, priority and confinement.
/// </summary>
public sealed class AssetStoreRangeHostTests : AssetStoreRig
{
    // ================================================================= the feature

    [Fact]
    public async Task The_range_feature_is_listed_exactly_while_the_store_is_on()
    {
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        Assert.Equal([.. AgentIdentity.Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1], AgentIdentity.FeaturesFor(true));

        var session = await StartAsync();
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreRangeV1));

        EnableStore();
        var on = await RelinkAsync();
        Assert.True(on.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.True(on.HasFeature(LinkFeatures.AssetStoreRangeV1));
        Store.Disable(NodeId);
        var off = await RelinkAsync();
        Assert.False(off.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(off.HasFeature(LinkFeatures.AssetStoreRangeV1));
    }

    [Fact]
    public async Task A_link_without_the_range_feature_refuses_a_range_with_zero_bytes()
    {
        var asset = Seed();
        var session = await StartAsync(range: false);
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreRangeV1));

        var received = new Received();
        var refused = await Assert.ThrowsAsync<LinkChannelResetException>(() => session.OpenChannelAsync(
            new ChannelOpenRequest(ChannelClasses.Blob.Name, Priority: 2, Meta: Open(Grant(session, asset, AssetGrant.RangeVerb)).ToMeta()),
            received, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.Equal(0, received.Bytes);
        Assert.Equal(0, Agent.Assets.ActiveOperations);

        // The refusal spent nothing: the same file still reads whole on that link.
        Assert.Equal(_png, (await ReadAsync(session, Open(Grant(session, asset)))).Bytes);
    }

    /// <summary>A channel handler that only counts what it receives.</summary>
    private sealed class Received : IChannelHandler
    {
        public long Bytes;

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            Interlocked.Add(ref Bytes, data.Payload.Length);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
        }
    }
}
