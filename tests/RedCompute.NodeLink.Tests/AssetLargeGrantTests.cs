using System.Text;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// S8 large media M5: the grant's size per verb (a whole read at most 64 MiB, a write 0 to 4 GiB, a range 1 to 4 GiB, both
/// inclusive), signed and parsed as 64-bit integers, with the signed bytes of every grant at or under 64 MiB unchanged
/// (the known answers stay in <see cref="AssetRangeGrantTests"/>), and the feature that carries anything larger.
/// </summary>
public sealed class AssetLargeGrantTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private const long Mib64 = 64 * MiB;
    private const long GiB4 = 4096 * MiB;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private const string Sha = "0f343b0931126a20f133d67c2b018a3b5d7e5f2e0c7c8d9a1b2c3d4e5f607182";
    private const string Root = "e49681cddb6e7b112618282185e157922d9285a6e0fe36d7d7a41fcbaca1d8ff";

    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly AssetGrantBinding _binding;

    public AssetLargeGrantTests() =>
        _binding = new AssetGrantBinding("node_1", "leaf_install_1", NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, "ls_1");

    public void Dispose() => _controller.Dispose();

    private AssetGrant Issue(string verb, long size, long? first = null, long? count = null)
    {
        var blocks = verb is AssetGrant.WriteVerb or AssetGrant.RangeVerb;
        return AssetGrant.Issue(_controller, _binding, verb, "op-1", "a1b2.mp4", 3, size, Sha, "jti-1", Now, Now.AddSeconds(30),
            blocks ? AssetBlocks.BlockSize : null, blocks ? Root : null, first, count);
    }

    /// <summary>A grant past its cap, signed anyway (as a compromised or buggy controller could).</summary>
    private AssetGrant Forged(AssetGrant grant, long size)
    {
        var forged = grant with { Size = size };
        return forged with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(forged.SigningBytes(AssetGrant.Domain))) };
    }

    [Fact]
    public void The_caps_are_per_verb_and_inclusive()
    {
        Assert.Equal(4_294_967_296L, AssetGrant.MaxBytes);
        Assert.Equal(67_108_864L, AssetGrant.MaxWholeReadBytes);

        // Read: up to 64 MiB.
        Assert.Null(Issue(AssetGrant.ReadVerb, Mib64).Verify(_controller.PublicKey, _binding, Now));
        Assert.Throws<ArgumentException>(() => Issue(AssetGrant.ReadVerb, Mib64 + 1));
        Assert.Equal(AssetErrors.GrantInvalid, Forged(Issue(AssetGrant.ReadVerb, Mib64), Mib64 + 1).Verify(_controller.PublicKey, _binding, Now));

        // Write: up to 4 GiB.
        foreach (var size in new[] { 0L, Mib64, Mib64 + 1, GiB4 - 1, GiB4 })
            Assert.Null(Issue(AssetGrant.WriteVerb, size).Verify(_controller.PublicKey, _binding, Now));
        Assert.Throws<ArgumentException>(() => Issue(AssetGrant.WriteVerb, GiB4 + 1));
        Assert.Equal(AssetErrors.GrantInvalid, Forged(Issue(AssetGrant.WriteVerb, GiB4), GiB4 + 1).Verify(_controller.PublicKey, _binding, Now));

        // Range: 1 byte to 4 GiB, its blocks inside the file; the last block of 4 GiB - 1 and of 4 GiB.
        Assert.Null(Issue(AssetGrant.RangeVerb, GiB4 - 1, 4095, 1).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Issue(AssetGrant.RangeVerb, GiB4, 4092, 4).Verify(_controller.PublicKey, _binding, Now));
        Assert.Throws<ArgumentException>(() => Issue(AssetGrant.RangeVerb, GiB4, 4093, 4));
        Assert.Throws<ArgumentException>(() => Issue(AssetGrant.RangeVerb, GiB4 + 1, 4096, 1));
        Assert.Equal(AssetErrors.GrantInvalid,
            Forged(Issue(AssetGrant.RangeVerb, GiB4, 4095, 1), GiB4 + 1).Verify(_controller.PublicKey, _binding, Now));

        // Delete: unchanged, no bytes.
        Assert.Throws<ArgumentException>(() =>
            AssetGrant.Issue(_controller, _binding, AssetGrant.DeleteVerb, "op-1", "a1b2.mp4", 3, GiB4, AssetGrant.EmptySha256, "jti-1", Now, Now.AddSeconds(30)));
    }

    [Fact]
    public void A_4_gib_size_is_signed_and_carried_as_a_64_bit_integer()
    {
        var grant = Issue(AssetGrant.WriteVerb, GiB4);
        var signed = Encoding.ASCII.GetString(grant.SigningBytes(AssetGrant.Domain));
        Assert.Contains("\"Size\":4294967296,", signed);

        // Through the OPEN meta and back: the same grant, still valid.
        var open = AssetOpen.ForWrite(grant);
        var parsed = AssetOpen.Parse(JsonNode.Parse(open.ToMeta().ToJsonString())!.AsObject());
        Assert.NotNull(parsed);
        Assert.Equal(GiB4, parsed!.Grant.Size);
        Assert.Null(parsed.Grant.Verify(_controller.PublicKey, _binding, Now));

        var range = AssetOpen.ForRange(Issue(AssetGrant.RangeVerb, GiB4, 4095, 1));
        var parsedRange = AssetOpen.Parse(JsonNode.Parse(range.ToMeta().ToJsonString())!.AsObject());
        Assert.Equal((GiB4, 4095L, 1L), (parsedRange!.Grant.Size, parsedRange.Grant.FirstBlock!.Value, parsedRange.Grant.BlockCount!.Value));
    }

    [Fact]
    public void The_list_and_body_of_a_4_gib_write_are_long_sized()
    {
        Assert.Equal(4096, AssetBlocks.Count(GiB4));
        Assert.Equal(4097, AssetBlocks.Count(GiB4 + 1));
        Assert.Equal(131_072, AssetBlocks.ListBytes(GiB4));
        Assert.Equal(4_295_098_368L, AssetBlocks.ListBytes(GiB4) + GiB4);
        // The checker takes a 4 GiB file's list without its bytes (no int arithmetic on the size).
        var checker = new AssetBlockChecker(GiB4, new byte[AssetBlocks.ListBytes(GiB4)]);
        Assert.Equal(GiB4, checker.Size);
        Assert.False(checker.Complete);
    }

    [Fact]
    public void Files_over_64_mib_need_the_large_feature_with_the_store_and_range_features()
    {
        Assert.Equal("asset.store.large.v1", LinkFeatures.AssetStoreLargeV1);
        string[] all = [LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1, LinkFeatures.AssetStoreLargeV1];
        Assert.True(LinkFeatures.AllowsAssetSize(_ => false, Mib64));
        Assert.False(LinkFeatures.AllowsAssetSize(_ => false, Mib64 + 1));
        Assert.True(LinkFeatures.AllowsAssetSize(all.Contains, GiB4));
        foreach (var missing in all)
            Assert.False(LinkFeatures.AllowsAssetSize(feature => feature != missing && all.Contains(feature), Mib64 + 1));
    }
}
