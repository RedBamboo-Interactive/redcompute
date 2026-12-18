using RedCompute.Node.Transfer;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// W15: the receiver's restore journal is RedLeaf's <c>&lt;data root&gt;/.leaf-move/offsite-staging/restore.json</c>
/// (<c>LeafMoveJournal</c> over an <c>OffsiteStaging</c> rooted at <c>.leaf-move</c>), and the guard that never stops a
/// promoted receiver reads it there.
/// </summary>
public sealed class ReceiverPromotionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "receiver-promotion-" + Guid.NewGuid().ToString("N"));
    private readonly ReceiverLayout _layout;
    private static readonly ReceiverProbe Unclaimed = new(true, true, "needs_admin");

    public ReceiverPromotionTests()
    {
        _layout = new ReceiverLayout(Path.Combine(_root, "data"), Path.Combine(_root, "home"));
        Directory.CreateDirectory(_layout.DataRoot());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Journal(string json)
    {
        var file = ReceiverPromotion.JournalFile(_layout.DataRoot());
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
    }

    [Fact]
    public void The_journal_is_where_RedLeaf_writes_it()
    {
        Assert.Equal(Path.Combine(_layout.DataRoot(), ".leaf-move", "offsite-staging", "restore.json"),
            ReceiverPromotion.JournalFile(_layout.DataRoot()));
    }

    [Fact]
    public void A_receiver_with_no_leaf_move_folder_is_fresh()
        => Assert.True(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);

    [Theory]
    [InlineData("staging")]
    [InlineData("ready")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void A_journal_before_the_grant_may_be_stopped(string state)
    {
        Journal("{\"state\":\"" + state + "\",\"version\":2,\"cutover\":{\"accepted\":false}}");
        Assert.True(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }

    [Theory]
    [InlineData("armed")]
    [InlineData("applying")]
    [InlineData("applied")]
    [InlineData("quiet")]
    [InlineData("rolling_back")]
    [InlineData("discarding_portable")]
    public void A_journal_past_the_grant_is_never_stopped(string state)
    {
        Journal("{\"state\":\"" + state + "\",\"version\":2,\"cutover\":{\"accepted\":true}}");
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void An_accepted_cutover_is_never_stopped_whatever_the_state(string state)
    {
        Journal("{\"state\":\"" + state + "\",\"cutover\":{\"accepted\":true}}");
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
        Journal("{\"state\":\"" + state + "\",\"cutover\":{\"accepted\":false,\"acceptedGrant\":{}}}");
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }

    [Fact]
    public void A_leaf_move_folder_without_the_journal_fails_safe()
    {
        Directory.CreateDirectory(Path.Combine(_layout.DataRoot(), ".leaf-move"));
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
        // A journal at the path leaf-node used to read does not count as the journal.
        File.WriteAllText(Path.Combine(_layout.DataRoot(), ".leaf-move", "restore.json"), "{\"state\":\"cancelled\"}");
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
        Directory.CreateDirectory(Path.Combine(_layout.DataRoot(), ".leaf-move", "offsite-staging"));
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }

    [Fact]
    public void A_return_journal_folder_fails_safe()
    {
        Directory.CreateDirectory(Path.Combine(_layout.DataRoot(), ".leaf-move-return", "offsite-staging"));
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("migrating")]
    [InlineData("relocating")]
    [InlineData("recovery")]
    [InlineData("ready")]
    [InlineData(null)]
    public void A_receiver_that_is_applying_quiet_starting_or_claimed_does_not_read_as_unclaimed(string? setupState)
    {
        Assert.False(ReceiverPromotion.Assess(_layout, new ReceiverProbe(true, true, setupState)).MayStop);
    }

    [Fact]
    public void An_unreadable_journal_fails_safe()
    {
        Journal("{ not json");
        Assert.False(ReceiverPromotion.Assess(_layout, Unclaimed).MayStop);
    }
}
