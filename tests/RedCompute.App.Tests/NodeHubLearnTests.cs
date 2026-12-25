using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.App.Services.Nodes;
using RedCompute.NodeLink;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// W44: what a linked node is (describe, CLIs, hardware, runtimes) is learned step by step: a failed step never hides the
/// others, it is retried with backoff while the same link session stays, and nothing is asked again once it was read.
/// </summary>
public sealed class NodeHubLearnTests : IAsyncLifetime
{
    private readonly NodeRegistry _registry = Registry();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly string _node = RemoteId(1);
    private NodeHub _hub = null!;

    public Task InitializeAsync()
    {
        _registry.ApplyKernelNodes([Kernel(_node)]);
        _hub = new NodeHub(_registry, _log.Enqueue, new NodeHubOptions
        {
            LearnRetryDelay = TimeSpan.FromMilliseconds(20),
            LearnRetryMax = TimeSpan.FromMilliseconds(20),
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _hub.DisposeAsync();

    /// <summary>The phase 4 node, whose hardware answers fail the first <see cref="FailHardware"/> times (per link session).</summary>
    private sealed class FlakyHardwareNode : LinkHandler
    {
        private readonly RuntimeNodeHandler _inner = new();
        public int FailHardware { get; set; }
        public ConcurrentDictionary<string, int> HardwareCalls { get; } = new();
        public ConcurrentDictionary<string, int> RuntimeCalls { get; } = new();

        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info) => _inner.AcceptChannel(session, info);

        public override ValueTask<JsonNode?> OnRequestAsync(LinkSession session, string method, JsonElement parameters, CancellationToken ct)
        {
            if (method == "runtime.list") RuntimeCalls.AddOrUpdate(session.LinkSessionId, 1, (_, n) => n + 1);
            if (method == NodeHub.HardwareMethod)
            {
                var calls = HardwareCalls.AddOrUpdate(session.LinkSessionId, 1, (_, n) => n + 1);
                if (calls <= FailHardware) throw new LinkRpcException("hardware_unavailable", "The sample failed.");
            }
            return _inner.OnRequestAsync(session, method, parameters, ct);
        }
    }

    [Fact]
    public async Task A_failing_hardware_step_does_not_hide_the_runtimes_or_the_clis()
    {
        var handler = new FlakyHardwareNode { FailHardware = int.MaxValue };
        await using var node = new PipedNode(_hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features);

        await WaitAsync(() => _registry.RuntimesOf(_node).Count == 1 && _registry.Find(_node)?.Report?.Clis.Count == 2, "runtimes and CLIs");
        Assert.Null(_registry.Find(_node)!.Report!.Hardware);
        Assert.Equal("leaflinux", _registry.Find(_node)!.MachineName);
        await WaitAsync(() => handler.HardwareCalls.Values.Sum() >= 3, "hardware retries");
        // The first failure is logged once, not once per attempt.
        Assert.Single(_log, line => line.Contains("Could not read") && line.Contains("hardware"));
    }

    [Fact]
    public async Task A_failed_step_is_read_on_retry_logged_once_each_and_never_asked_again()
    {
        var handler = new FlakyHardwareNode { FailHardware = 2 };
        await using var node = new PipedNode(_hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features);

        await WaitAsync(() => _registry.Find(_node)?.Report?.Hardware is not null, "the hardware after its retries");
        await Task.Delay(300); // many retry periods (20 ms): a polling loop would show
        Assert.Equal(3, handler.HardwareCalls.Values.Sum());
        Assert.Equal(1, handler.RuntimeCalls.Values.Sum());
        Assert.Single(_log, line => line.Contains("Could not read") && line.Contains("hardware"));
        Assert.Single(_log, line => line.Contains("Read ") && line.Contains("hardware after 3 attempts"));
    }

    [Fact]
    public async Task A_step_is_not_retried_once_its_session_ended()
    {
        var handler = new FlakyHardwareNode { FailHardware = int.MaxValue };
        await using var node = new PipedNode(_hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features);
        await WaitAsync(() => handler.HardwareCalls.Values.Sum() >= 2, "the first retries");
        var old = _hub.Server.FindSession(_node)!;

        // The node's session ends for good (the node redials and gets a new one, whose own steps are its own).
        await _hub.Server.RenegotiateAsync();
        Assert.True(old.IsReset);
        await Task.Delay(100);
        var frozen = handler.HardwareCalls[old.LinkSessionId];
        await Task.Delay(300);
        Assert.Equal(frozen, handler.HardwareCalls[old.LinkSessionId]);
    }
}
