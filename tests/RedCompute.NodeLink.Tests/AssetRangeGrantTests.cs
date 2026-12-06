using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// S8 large media M1: the range grant (verb <c>asset.range.v1</c>, the block list's size and root, and the blocks it
/// opens, all signed) beside the read, write and delete grants, whose signed bytes stay what they were at `cfcc77e`.
/// </summary>
public sealed class AssetRangeGrantTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private const string Sha = "0f343b0931126a20f133d67c2b018a3b5d7e5f2e0c7c8d9a1b2c3d4e5f607182";
    private const string Root = "e49681cddb6e7b112618282185e157922d9285a6e0fe36d7d7a41fcbaca1d8ff";

    /// <summary>The signed bytes of the fixed grants below, as `cfcc77e` (before ranges) produced them.</summary>
    private const string ReadKnownAnswer = "6c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e76310a7b22446f6d61696e223a226c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e7631222c2256657262223a2261737365742e726561642e7631222c224c656166496e7374616c6c4964223a226c6561665f696e7374616c6c5f31222c22436f6e74726f6c6c65724b65794964223a226c6b5f6669786564222c224c696e6b53657373696f6e4964223a226c735f31222c224e6f64654964223a226e6f64655f31222c224f7065726174696f6e4964223a226f702d31222c2241737365744964223a22613162322e706e67222c2247656e65726174696f6e223a332c2253697a65223a313030302c22536861323536223a2230663334336230393331313236613230663133336436376332623031386133623564376535663265306337633864396131623263336434653566363037313832222c224a7469223a226a74692d31222c224e6f744265666f7265223a313830303030303030302c22457870697265734174223a313830303030303033307d";
    private const string WriteKnownAnswer = "6c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e76310a7b22446f6d61696e223a226c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e7631222c2256657262223a2261737365742e77726974652e7631222c224c656166496e7374616c6c4964223a226c6561665f696e7374616c6c5f31222c22436f6e74726f6c6c65724b65794964223a226c6b5f6669786564222c224c696e6b53657373696f6e4964223a226c735f31222c224e6f64654964223a226e6f64655f31222c224f7065726174696f6e4964223a226f702d31222c2241737365744964223a22613162322e706e67222c2247656e65726174696f6e223a332c2253697a65223a313030302c22536861323536223a2230663334336230393331313236613230663133336436376332623031386133623564376535663265306337633864396131623263336434653566363037313832222c224a7469223a226a74692d31222c224e6f744265666f7265223a313830303030303030302c22457870697265734174223a313830303030303033302c22426c6f636b53697a65223a313034383537362c22426c6f636b4c697374526f6f74223a2265343936383163646462366537623131323631383238323138356531353739323264393238356136653066653336643764376134316663626163613164386666227d";
    private const string DeleteKnownAnswer = "6c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e76310a7b22446f6d61696e223a226c6561662e6e6f64652d6c696e6b2e61737365742d6772616e742e7631222c2256657262223a2261737365742e64656c6574652e7631222c224c656166496e7374616c6c4964223a226c6561665f696e7374616c6c5f31222c22436f6e74726f6c6c65724b65794964223a226c6b5f6669786564222c224c696e6b53657373696f6e4964223a226c735f31222c224e6f64654964223a226e6f64655f31222c224f7065726174696f6e4964223a226f702d31222c2241737365744964223a22613162322e706e67222c2247656e65726174696f6e223a332c2253697a65223a302c22536861323536223a2265336230633434323938666331633134396166626634633839393666623932343237616534316534363439623933346361343935393931623738353262383535222c224a7469223a226a74692d31222c224e6f744265666f7265223a313830303030303030302c22457870697265734174223a313830303030303033307d";

    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly AssetGrantBinding _binding;

    public AssetRangeGrantTests() =>
        _binding = new AssetGrantBinding("node_1", "leaf_install_1", NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, "ls_1");

    public void Dispose() => _controller.Dispose();

    private static AssetGrant Fixed(string verb, long size, string sha, long? blockSize, string? root) =>
        new(verb, "leaf_install_1", "lk_fixed", "ls_1", "node_1", "op-1", "a1b2.png", 3, size, sha, "jti-1",
            Now.ToUnixTimeSeconds(), Now.AddSeconds(30).ToUnixTimeSeconds(), "", blockSize, root);

    /// <summary>A range grant of <paramref name="size"/> bytes for blocks [first, first + count).</summary>
    private AssetGrant Range(long first = 1, long count = 2, long size = 5L * AssetBlocks.BlockSize + 17, string root = Root,
        long? blockSize = AssetBlocks.BlockSize) =>
        AssetGrant.Issue(_controller, _binding, AssetGrant.RangeVerb, "op-1", "a1b2.png", 3, size, Sha, "jti-1", Now, Now.AddSeconds(30),
            blockSize, root, first, count);

    [Fact]
    public void The_signed_bytes_of_read_write_and_delete_grants_are_what_they_were_before_ranges()
    {
        Assert.Equal(ReadKnownAnswer, Convert.ToHexStringLower(Fixed(AssetGrant.ReadVerb, 1000, Sha, null, null).SigningBytes(AssetGrant.Domain)));
        Assert.Equal(WriteKnownAnswer,
            Convert.ToHexStringLower(Fixed(AssetGrant.WriteVerb, 1000, Sha, AssetBlocks.BlockSize, Root).SigningBytes(AssetGrant.Domain)));
        Assert.Equal(DeleteKnownAnswer,
            Convert.ToHexStringLower(Fixed(AssetGrant.DeleteVerb, 0, AssetGrant.EmptySha256, null, null).SigningBytes(AssetGrant.Domain)));
        // The grant's wire form for those verbs names no range member either.
        foreach (var grant in new[] { Fixed(AssetGrant.ReadVerb, 1000, Sha, null, null), Fixed(AssetGrant.WriteVerb, 1000, Sha, AssetBlocks.BlockSize, Root) })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(grant, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.DoesNotContain("firstBlock", json);
            Assert.DoesNotContain("blockCount", json);
        }
    }

    [Fact]
    public void A_range_grant_round_trips_issue_then_verify_and_signs_its_blocks()
    {
        var grant = Range();
        Assert.Equal((1L, 2L, (long)AssetBlocks.BlockSize, Root), (grant.FirstBlock!.Value, grant.BlockCount!.Value, grant.BlockSize!.Value, grant.BlockListRoot!));
        Assert.Null(grant.Verify(_controller.PublicKey, _binding, Now));
        var signed = System.Text.Encoding.ASCII.GetString(grant.SigningBytes(AssetGrant.Domain));
        Assert.EndsWith(",\"BlockSize\":1048576,\"BlockListRoot\":\"" + Root + "\",\"FirstBlock\":1,\"BlockCount\":2}", signed);
        Assert.True(AssetGrant.IsVerb(AssetGrant.RangeVerb));

        // The last blocks of a file, a one-block file, and four blocks are fine.
        Assert.Null(Range(first: 4, count: 2).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Range(first: 0, count: 1, size: 1).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Range(first: 0, count: 4).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Range(first: 0, count: 1, size: AssetGrant.MaxBytes).Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void Each_range_field_and_the_verb_are_signed()
    {
        var grant = Range();
        foreach (var altered in new[]
                 {
                     grant with { FirstBlock = 2 }, grant with { BlockCount = 1 }, grant with { BlockListRoot = Sha },
                     grant with { BlockSize = 2 * AssetBlocks.BlockSize }, grant with { Verb = AssetGrant.ReadVerb },
                     grant with { Verb = AssetGrant.WriteVerb }, grant with { FirstBlock = null, BlockCount = null, Verb = AssetGrant.WriteVerb },
                 })
            Assert.Equal(AssetErrors.GrantInvalid, altered.Verify(_controller.PublicKey, _binding, Now));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 5)]
    [InlineData(-1, 1)]
    [InlineData(5, 2)] // blocks 5 and 6 of a six-block file
    [InlineData(6, 1)]
    [InlineData(long.MaxValue, 1)]
    public void A_range_past_its_bounds_is_refused_at_issue_and_at_verify(long first, long count)
    {
        Assert.Throws<ArgumentException>(() => Range(first, count));
        // Signed anyway, by a controller that skipped the check: invalid at the node.
        var forged = Fixed(AssetGrant.RangeVerb, 5L * AssetBlocks.BlockSize + 17, Sha, AssetBlocks.BlockSize, Root) with { FirstBlock = first, BlockCount = count };
        forged = forged with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(forged.SigningBytes(AssetGrant.Domain))) };
        Assert.Equal(AssetErrors.GrantInvalid, forged.Verify(_controller.PublicKey, _binding with { ControllerKeyId = "lk_fixed" }, Now));
    }

    [Fact]
    public void A_range_needs_the_block_list_and_a_size_of_at_least_one_byte()
    {
        Assert.Throws<ArgumentException>(() => Range(blockSize: null));
        Assert.Throws<ArgumentException>(() => Range(blockSize: 4096));
        Assert.Throws<ArgumentException>(() => Range(root: Root.ToUpperInvariant()));
        Assert.Throws<ArgumentException>(() => Range(first: 0, count: 1, size: 0));
        Assert.Throws<ArgumentException>(() => Range(first: 0, count: 1, size: AssetGrant.MaxBytes + 1));
        Assert.Throws<ArgumentException>(() => AssetGrant.Issue(_controller, _binding, AssetGrant.RangeVerb, "op-1", "a1b2.png", 3, 1000, Sha,
            "jti-1", Now, Now.AddSeconds(30), AssetBlocks.BlockSize, Root));
    }

    [Fact]
    public void Range_fields_on_a_read_write_or_delete_grant_are_invalid()
    {
        Assert.Throws<ArgumentException>(() => AssetGrant.Issue(_controller, _binding, AssetGrant.ReadVerb, "op-1", "a1b2.png", 3, 1000, Sha,
            "jti-1", Now, Now.AddSeconds(30), firstBlock: 0, blockCount: 1));
        Assert.Throws<ArgumentException>(() => AssetGrant.Issue(_controller, _binding, AssetGrant.ReadVerb, "op-1", "a1b2.png", 3, 1000, Sha,
            "jti-1", Now, Now.AddSeconds(30), AssetBlocks.BlockSize, Root, 0, 1));
        Assert.Throws<ArgumentException>(() => AssetGrant.Issue(_controller, _binding, AssetGrant.WriteVerb, "op-1", "a1b2.png", 3, 1000, Sha,
            "jti-1", Now, Now.AddSeconds(30), AssetBlocks.BlockSize, Root, 0, 1));
        Assert.Throws<ArgumentException>(() => AssetGrant.Issue(_controller, _binding, AssetGrant.DeleteVerb, "op-1", "a1b2.png", 3, 0,
            AssetGrant.EmptySha256, "jti-1", Now, Now.AddSeconds(30), blockCount: 1));

        // A read grant carrying them, signed anyway: invalid at the node.
        var read = Fixed(AssetGrant.ReadVerb, 1000, Sha, null, null) with { FirstBlock = 0, BlockCount = 1 };
        read = read with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(read.SigningBytes(AssetGrant.Domain))) };
        Assert.Equal(AssetErrors.GrantInvalid, read.Verify(_controller.PublicKey, _binding with { ControllerKeyId = "lk_fixed" }, Now));
        var plain = Fixed(AssetGrant.ReadVerb, 1000, Sha, null, null);
        plain = plain with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(plain.SigningBytes(AssetGrant.Domain))) };
        Assert.Null(plain.Verify(_controller.PublicKey, _binding with { ControllerKeyId = "lk_fixed" }, Now));
    }
}
