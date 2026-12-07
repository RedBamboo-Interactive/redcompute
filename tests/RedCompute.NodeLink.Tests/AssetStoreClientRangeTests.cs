using System.Security.Cryptography;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// S8 large media M1, the server's side of a range (<see cref="AssetStoreClient.RangeAsync"/>) against a fake node that
/// skips its own per-block check: every block is checked against the caller's list before the callback sees a byte of
/// it, a bad one resets the channel and throws with its index, and the channel opens at priority 2.
/// </summary>
public sealed class AssetStoreClientRangeTests : IAsyncDisposable
{
    private static readonly byte[] File = Bytes(5 * AssetBlocks.BlockSize + 17, seed: 3);

    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly List<FakeNode> _nodes = [];
    private LinkPair? _pair;

    /// <summary>What the fake node does with the range it is asked for.</summary>
    private sealed record Behaviour(long? FlipBlock = null, int ExtraBytes = 0, bool StopEarly = false, bool WrongTrailer = false,
        string? ResetWith = null);

    private Behaviour _behaviour = new();

    public async ValueTask DisposeAsync()
    {
        if (_pair is not null) await _pair.DisposeAsync();
        _controller.Dispose();
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Block(long index) =>
        File.AsSpan((int)(index * AssetBlocks.BlockSize), (int)Math.Min(AssetBlocks.BlockSize, File.Length - index * AssetBlocks.BlockSize)).ToArray();

    private static string BlockSha(long index) => Convert.ToHexStringLower(SHA256.HashData(Block(index)));

    private async Task<LinkSession> StartAsync()
    {
        _pair = new LinkPair(nodeHandler: new TestLinkHandler
        {
            Accept = info =>
            {
                if (info.Class != ChannelClasses.Blob.Name) return null;
                var node = new FakeNode(info, _behaviour);
                lock (_nodes) _nodes.Add(node);
                return new ChannelAcceptance(node);
            },
        }).Start();
        await _pair.OnlineAsync();
        return _pair.Server.FindSession(LinkPair.NodeId)!;
    }

    private AssetOpen Range(long first, long count)
    {
        var binding = new AssetGrantBinding(LinkPair.NodeId, "leaf_install_1", NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, "ls_1");
        var now = DateTimeOffset.UtcNow;
        return AssetOpen.ForRange(AssetGrant.Issue(_controller, binding, AssetGrant.RangeVerb, "op-" + Guid.NewGuid().ToString("N"), "a1b2.mp4", 1,
            File.Length, Convert.ToHexStringLower(SHA256.HashData(File)), "jti-" + Guid.NewGuid().ToString("N"), now, now.AddSeconds(30),
            AssetBlocks.BlockSize, AssetBlocks.RootOf(File), first, count));
    }

    private static string[] Expected(long first, long count) => Enumerable.Range((int)first, (int)count).Select(i => BlockSha(i)).ToArray();

    /// <summary>The callback's record: each block's index and a copy of its bytes.</summary>
    private sealed class Seen
    {
        public List<(long Index, byte[] Bytes)> Blocks { get; } = [];

        public ValueTask Take(long index, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            lock (Blocks) Blocks.Add((index, bytes.ToArray()));
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 4)]
    [InlineData(5, 1)]
    [InlineData(2, 3)]
    public async Task An_honest_node_s_blocks_reach_the_callback_in_order_and_the_trailer_matches(long first, long count)
    {
        var session = await StartAsync();
        var seen = new Seen();

        var result = await AssetStoreClient.RangeAsync(session, Range(first, count), Expected(first, count), seen.Take, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        var expected = Enumerable.Range((int)first, (int)count).SelectMany(i => Block(i)).ToArray();
        Assert.Equal(expected.Length, result.Bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), result.Sha256);
        Assert.Equal(Enumerable.Range((int)first, (int)count).Select(i => (long)i), seen.Blocks.Select(b => b.Index));
        foreach (var (index, bytes) in seen.Blocks) Assert.Equal(Block(index), bytes);
        Assert.Equal(AssetStoreClient.RangePriority, Assert.Single(_nodes).Info.Priority);
        Assert.Equal(2, AssetStoreClient.RangePriority);
    }

    [Fact]
    public async Task A_bad_block_from_a_node_that_skips_its_check_never_reaches_the_callback()
    {
        _behaviour = new Behaviour(FlipBlock: 2);
        var session = await StartAsync();
        var seen = new Seen();

        var error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(1, 3), Expected(1, 3), seen.Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(AssetErrors.IntegrityMismatch, error.Code);
        Assert.Equal(2, error.Block);
        // Exactly block 1, whole and right; not one byte of block 2.
        var (index, bytes) = Assert.Single(seen.Blocks);
        Assert.Equal(1, index);
        Assert.Equal(Block(1), bytes);
        // The client reset the channel: the node saw it with the same code.
        Assert.Equal(AssetErrors.IntegrityMismatch, await Assert.Single(_nodes).Reset.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_bad_first_block_reaches_nothing()
    {
        _behaviour = new Behaviour(FlipBlock: 0);
        var session = await StartAsync();
        var seen = new Seen();
        var error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(0, 2), Expected(0, 2), seen.Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal((AssetErrors.IntegrityMismatch, 0L), (error.Code, error.Block));
        Assert.Empty(seen.Blocks);
    }

    [Fact]
    public async Task The_nodes_own_refusal_of_a_block_names_it()
    {
        _behaviour = new Behaviour(ResetWith: "block 3");
        var session = await StartAsync();
        var error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(3, 2), Expected(3, 2), new Seen().Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal((AssetErrors.IntegrityMismatch, 3L), (error.Code, error.Block));
    }

    [Fact]
    public async Task Bytes_past_the_range_a_short_range_or_a_wrong_trailer_fail()
    {
        _behaviour = new Behaviour(ExtraBytes: 1);
        var session = await StartAsync();
        var seen = new Seen();
        var error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(5, 1), Expected(5, 1), seen.Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(AssetErrors.IntegrityMismatch, error.Code);
        Assert.Null(error.Block);

        _behaviour = new Behaviour(StopEarly: true);
        error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(0, 2), Expected(0, 2), new Seen().Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(AssetErrors.Truncated, error.Code);

        _behaviour = new Behaviour(WrongTrailer: true);
        error = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.RangeAsync(session, Range(0, 1), Expected(0, 1), new Seen().Take, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(AssetErrors.Truncated, error.Code);
    }

    [Fact]
    public async Task A_callback_that_throws_or_a_cancel_resets_the_channel()
    {
        var session = await StartAsync();
        var thrown = new IOException("the viewer went away");
        var error = await Assert.ThrowsAsync<IOException>(() => AssetStoreClient.RangeAsync(session, Range(0, 3), Expected(0, 3),
            (_, _, _) => throw thrown, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Same(thrown, error);
        Assert.Equal(LinkErrorCodes.Closed, await _nodes[0].Reset.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        using var cancel = new CancellationTokenSource();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var range = AssetStoreClient.RangeAsync(session, Range(0, 4), Expected(0, 4), async (_, _, ct) =>
        {
            first.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, cancel.Token);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(30));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => range.WaitAsync(TimeSpan.FromSeconds(10)));
        await _nodes[1].Reset.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_expected_list_must_be_one_hash_per_block_of_a_range()
    {
        var session = await StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AssetStoreClient.RangeAsync(session, Range(0, 2), Expected(0, 1), new Seen().Take, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AssetStoreClient.RangeAsync(session, Range(0, 1), [BlockSha(0).ToUpperInvariant()], new Seen().Take, CancellationToken.None));
        var read = Range(0, 1) with { Op = AssetOps.Read };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AssetStoreClient.RangeAsync(session, read, Expected(0, 1), new Seen().Take, CancellationToken.None));
        Assert.Empty(_nodes);
    }

    /// <summary>A node that sends what the range names with no check of its own, as the behaviour says.</summary>
    private sealed class FakeNode(ChannelOpenInfo info, Behaviour behaviour) : IChannelHandler, IChannelOpenedHandler
    {
        public ChannelOpenInfo Info { get; } = info;
        public TaskCompletionSource<string> Reset { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnOpened(LinkChannelHandle channel) => _ = Task.Run(() => SendAsync(channel));

        private async Task SendAsync(LinkChannelHandle channel)
        {
            try
            {
                var grant = AssetOpen.Parse(Info.Meta)!.Grant;
                if (behaviour.ResetWith is { } message)
                {
                    channel.Reset(AssetErrors.IntegrityMismatch, message);
                    return;
                }
                var bytes = new List<byte>();
                for (var i = grant.FirstBlock!.Value; i < grant.FirstBlock + grant.BlockCount; i++)
                {
                    var block = Block(i);
                    if (behaviour.FlipBlock == i) block[block.Length / 2] ^= 0x01;
                    bytes.AddRange(block);
                }
                if (behaviour.StopEarly) bytes.RemoveRange(bytes.Count - 10, 10);
                bytes.AddRange(new byte[behaviour.ExtraBytes]);
                var all = bytes.ToArray();
                for (var at = 0; at < all.Length; at += AssetStoreClient.ChunkBytes)
                    await channel.SendAsync(all.AsMemory(at, Math.Min(AssetStoreClient.ChunkBytes, all.Length - at)).ToArray());
                var sha = Convert.ToHexStringLower(SHA256.HashData(all));
                channel.Close(new ForwardTrailer(behaviour.WrongTrailer ? all.Length + 1 : all.Length, sha).Encode());
            }
            catch (Exception error) when (error is LinkChannelResetException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message) => Reset.TrySetResult(code);
    }
}
