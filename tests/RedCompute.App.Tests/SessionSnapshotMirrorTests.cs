using System.Collections.Concurrent;
using RedCompute.App.Services;
using RedCompute.App.Services.SessionBindings;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// The mirror's latest-snapshot record and its pending upsert must move together, and a settle's
// re-queue must never put an older snapshot back over a newer one.
public sealed class SessionSnapshotMirrorTests
{
    private const string Key = "p:s1";

    private static AiSessionSnapshot Snap(string status) => new() { Provider = "p", Id = "s1", Status = status };

    /// <summary>The stream client's pending dictionary (latest wins per slug) and RedLeaf's entity.</summary>
    private sealed class Rig
    {
        public readonly ConcurrentDictionary<string, string> Pending = new();
        public string Entity = "none";
        public readonly SessionSnapshotMirror Mirror;

        public Rig(TimeProvider? time = null)
            => Mirror = new(s => ("slug", "name", s.Status), (slug, _, data) => Pending[slug] = (string)data, time);

        /// <summary>One tick of the 500 ms flush.</summary>
        public void Flush()
        {
            foreach (var slug in Pending.Keys.ToList())
                if (Pending.TryRemove(slug, out var data)) Entity = data;
        }
    }

    [Fact]
    public async Task A_save_between_the_settles_read_and_its_requeue_is_never_overwritten_by_the_older_snapshot()
    {
        var rig = new Rig();
        rig.Mirror.Publish(Snap("Stopped")); rig.Flush();
        rig.Mirror.Publish(Snap("Idle"));                       // the resume's save
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? third = null;
        // The save that lands in the one-step gap between reading the latest snapshot and queueing it again.
        rig.Mirror.AfterReadForTest = () =>
        {
            third = Task.Run(() => rig.Mirror.Publish(Snap("Done")));
            third.Wait(TimeSpan.FromMilliseconds(300));         // finishes at once unless the settle holds the session's lock
        };

        var settle = rig.Mirror.SettleAsync(Key, async (upsert, _) => { await held.Task; rig.Entity = (string)upsert.Data; },
            TimeSpan.FromSeconds(10), _ => { }, default);
        rig.Mirror.Publish(Snap("Active"));                     // a newer save while the awaited write is held open
        held.SetResult();
        Assert.True(await settle);
        await third!;
        rig.Flush();

        Assert.Equal("Done", rig.Mirror.Latest(Key)!.Status);
        Assert.Empty(rig.Pending);
        Assert.Equal("Done", rig.Entity);
    }

    [Fact]
    public async Task A_timed_out_write_that_RedLeaf_applies_late_is_followed_by_the_newest_snapshot()
    {
        // The bound runs on a clock the test moves once the newer save has flushed: on the real clock a loaded machine could
        // end the 100 ms bound first, and the re-queue would then carry "Idle" into a flush that "Active" overwrote.
        var clock = new ManualClock();
        var bound = TimeSpan.FromMilliseconds(100);
        var rig = new Rig(clock);
        rig.Mirror.Publish(Snap("Stopped")); rig.Flush();
        rig.Mirror.Publish(Snap("Idle"));                       // the resume's save, sent by the awaited write
        var lateApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledWith = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The PUT is cancelled by the bound, but RedLeaf still applies it, later.
        var late = Task.Run(async () =>
        {
            var data = await cancelledWith.Task;
            await lateApply.Task;
            rig.Entity = data;
        });

        var settle = rig.Mirror.SettleAsync(Key, (upsert, ct) =>
        {
            ct.Register(() => cancelledWith.TrySetResult((string)upsert.Data));
            return Task.Delay(Timeout.Infinite, ct);
        }, bound, _ => { }, default);
        rig.Mirror.Publish(Snap("Active"));                     // newer save, already flushed before the bound ends
        rig.Flush();
        Assert.Equal("Active", rig.Entity);
        Assert.False(settle.IsCompleted);

        clock.Advance(bound);
        Assert.False(await settle);
        Assert.Equal("Idle", await cancelledWith.Task);
        lateApply.SetResult();
        await late;
        Assert.Equal("Idle", rig.Entity);                       // the late write put the older state back...
        rig.Flush();                                            // ...and the re-queued newest lands after it
        Assert.Equal("Active", rig.Entity);
    }

    [Fact]
    public void The_settle_key_is_the_key_the_providers_save_was_recorded_under_with_and_without_a_binding()
    {
        // No binding: the session's own provider and id are the native ones.
        var plain = new AiSessionSnapshot { Provider = "claude-code", Id = "s1", Status = "Idle" };
        Assert.Equal(SessionSnapshotMirror.Key(plain.Provider, plain.Id), SessionSnapshotMirror.KeyFor("claude-code", "s1", null));

        // A binding: the endpoint answers under the logical id (and the root provider); the save came from
        // the active native thread, whose runtime id differs from the logical id and whose provider may
        // differ from the root's after a switch.
        var claude = new NativeSessionBinding("runtime-claude", "thread-c", new BindingTarget("claude-code", "claude-default", "local", "m", null));
        var codex = new NativeSessionBinding("runtime-codex-7", "thread-x", new BindingTarget("codex", "codex-default", "local", "m", null));
        var binding = new SessionBindingSnapshot("logical-1", [new(0, claude, 0), new(1, codex, 0)]);
        var native = new AiSessionSnapshot { Provider = "codex", Id = "runtime-codex-7", Status = "Idle" };

        var rig = new Rig();
        rig.Mirror.Publish(native);
        var key = SessionSnapshotMirror.KeyFor("claude-code", "logical-1", binding);
        Assert.Equal("codex:runtime-codex-7", key);
        Assert.Same(native, rig.Mirror.Latest(key));
    }
}
