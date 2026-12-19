using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// NodeHub's end of the encrypted node link (Phase 4 P0.5b): RedCompute's link key, the identity binding
/// checked against the SPKI the kernel lists, no plaintext from a node whose link must be encrypted, and the
/// kernel-only <c>GET /nodes/link-key</c>. A node that never pinned the key links in plaintext as before.
/// </summary>
public sealed class NodeLinkE2eTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-link-e2e-" + Guid.NewGuid().ToString("N"));
    private readonly string _node = RemoteId(1);
    private readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly NoiseKeyPair _nodeLinkKey = NoiseKeyPair.Generate();
    private NodeRegistry _registry = null!;
    private NodeLinkKeyStore _keys = null!;
    private NodeHub _hub = null!;

    public Task InitializeAsync()
    {
        _registry = NewRegistry();
        _keys = new NodeLinkKeyStore(Path.Combine(_root, "node-link-key"), _ => { });
        _hub = new NodeHub(_registry, _ => { }, new NodeHubOptions { LinkKeys = _keys });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _hub.DisposeAsync();
        _keys.Dispose();
        _identity.Dispose();
        _nodeLinkKey.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private byte[] Spki => _identity.ExportSubjectPublicKeyInfo();

    /// <summary>A registry over this test's data root: the rebuildable cache and the Durable trust records.</summary>
    private NodeRegistry NewRegistry() => Registry(Path.Combine(_root, "nodes"), trustDirectory: Path.Combine(_root, "node-trust"));

    private KernelNode Paired(bool required = true, byte[]? spki = null)
        => Kernel(_node) with { PublicKeySpki = spki ?? Spki, LinkE2eRequired = required };

    /// <summary>The agent's side as P0.5c wires it: the node's link key, the pinned server key, its identity signing the binding.</summary>
    private Func<ILinkTransport, CancellationToken, Task<ILinkTransport>> Pinned(byte[]? serverKey = null, ECDsa? identity = null)
        => async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
        {
            NodeId = _node,
            LocalStatic = _nodeLinkKey,
            ServerStatic = serverKey ?? _keys.Keys()[0].PublicKey,
            Binding = binding => NoiseBinding.Payload(binding,
                bytes => (identity ?? _identity).SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }, ct);

    private static async Task WaitAsync(Func<bool> condition, string what, int ms = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    // ================================================================= the link key

    [Fact]
    public void The_link_key_is_created_once_and_reopens_as_the_same_key()
    {
        var first = _keys.Describe();
        using var reopened = new NodeLinkKeyStore(_keys.Directory, _ => { });
        Assert.Equal(first.PublicKey, reopened.Describe().PublicKey);
        Assert.Equal(NoiseProtocol.Name, first.Protocol);
        Assert.Matches("^lk_[0-9a-f]{12}$", first.KeyId);
        Assert.Equal(NoiseKeyPair.Fingerprint(_keys.Keys()[0].PublicKey), first.Fingerprint);
    }

    [Fact]
    public void The_private_key_is_never_stored_in_the_clear_on_windows()
    {
        _keys.Describe();
        var file = Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile);
        var document = JsonNode.Parse(File.ReadAllText(file))!;
        var pkcs8 = _keys.Keys()[0].ExportPkcs8();
        var stored = Convert.FromBase64String(document["privateKey"]!.GetValue<string>());
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("dpapi-user", document["protection"]!.GetValue<string>());
            Assert.False(stored.AsSpan().SequenceEqual(pkcs8));
            Assert.True(stored.AsSpan().IndexOf(pkcs8.AsSpan(pkcs8.Length - 32)) < 0, "the scalar appears in the file");
        }
        else
        {
            Assert.Equal("file-0600", document["protection"]!.GetValue<string>());
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public void A_key_file_that_does_not_open_is_an_error_never_a_silent_new_key()
    {
        _keys.Describe();
        var file = Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile);
        var damaged = File.ReadAllText(file).Replace("\"privateKey\":\"", "\"privateKey\":\"AAAA");
        File.WriteAllText(file, damaged);
        using var reopened = new NodeLinkKeyStore(_keys.Directory, _ => { });
        Assert.ThrowsAny<Exception>(() => reopened.Keys());
        Assert.Equal(damaged, File.ReadAllText(file));
    }

    [Fact]
    public void A_previous_key_is_still_accepted_after_a_rotation()
    {
        var old = _keys.Describe();
        File.Move(Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile), Path.Combine(_keys.Directory, NodeLinkKeyStore.PreviousFile));
        using var rotated = new NodeLinkKeyStore(_keys.Directory, _ => { });
        var keys = rotated.Keys();
        Assert.Equal(2, keys.Count);
        Assert.NotEqual(old.PublicKey, rotated.Describe().PublicKey);
        Assert.Equal(old.PublicKey, NodeLinkKeyInfo.Base64Url(keys[1].PublicKey));
    }

    [Fact]
    public async Task The_attached_link_identifies_the_previous_key_during_rotation_grace()
    {
        var old = _keys.Describe();
        File.Move(Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile),
            Path.Combine(_keys.Directory, NodeLinkKeyStore.PreviousFile));
        using var rotated = new NodeLinkKeyStore(_keys.Directory, _ => { });
        var ring = rotated.Keys();
        var registry = NewRegistry();
        registry.ApplyKernelNodes([Paired()]);
        await using var hub = new NodeHub(registry, _ => { }, new NodeHubOptions { LinkKeys = rotated });
        await using var node = new PipedNode(hub, _node, secure: Pinned(ring[1].PublicKey));
        await WaitAsync(() => registry.Find(_node)?.Status == NodeStatus.Online, "the link on the grace key");

        Assert.Equal(old.KeyId, hub.Server.FindSession(_node)?.ControllerKeyId);
        Assert.NotEqual(rotated.Describe().KeyId, hub.Server.FindSession(_node)?.ControllerKeyId);
    }

    [Fact]
    public async Task Session_commands_use_the_negotiated_key_and_require_signed_placement_authority()
    {
        var old = _keys.Describe();
        File.Move(Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile),
            Path.Combine(_keys.Directory, NodeLinkKeyStore.PreviousFile));
        using var rotated = new NodeLinkKeyStore(_keys.Directory, _ => { });
        var ring = rotated.Keys();
        var registry = NewRegistry();
        registry.ApplyKernelNodes([Paired(required: false)]);
        await using var hub = new NodeHub(registry, _ => { }, new NodeHubOptions { LinkKeys = rotated });
        var handler = new RuntimeNodeHandler();
        var runtime = RuntimeNodeHandler.ComfyUi(managed: "attach", status: "running");
        runtime["kind"] = SessionRuntimeProtocol.Kind;
        runtime["capabilities"] = new JsonArray(SessionRuntimeProtocol.Kind);
        handler.Runtimes.Clear();
        handler.Runtimes.Add(runtime);
        var scope = new SessionRuntimeScope(_node, MemoryRuntime.Id, "session-1", 0, Owner, "workspace-1");
        var payload = "{}"u8.ToArray();
        var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner)], "test-signed"));
        var stranger = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "other")], "test-signed"));

        await using (var unpinned = new PipedNode(hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features))
        {
            await WaitAsync(() => registry.RuntimesOf(_node).Count > 0 && hub.Server.IsOnline(_node), "the plaintext runtime");
            var refused = await Assert.ThrowsAsync<NodeHubException>(() => SendAsync(owner));
            Assert.Equal("secure_node_link_required", refused.Code);
        }

        await using var node = new PipedNode(hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features,
            secure: Pinned(ring[1].PublicKey));
        await WaitAsync(() => hub.Server.FindSession(_node)?.ControllerKeyId == old.KeyId
            && registry.Find(_node)?.Status == NodeStatus.Online, "the encrypted runtime");
        var denied = await Assert.ThrowsAsync<NodeHubException>(() => SendAsync(stranger));
        Assert.Equal("node_not_found", denied.Code);
        Assert.Empty(handler.Runtime.Opens);

        var (status, body) = await SendAsync(owner);
        Assert.Equal(HttpStatusCode.OK, status);
        var grant = JsonSerializer.Deserialize<SessionRuntimeGrant>(body)!;
        Assert.True(grant.Verify(ring[1].PublicKey, _node, MemoryRuntime.Id, SessionRuntimeOperation.Start, DateTimeOffset.UtcNow));
        Assert.False(grant.Verify(ring[0].PublicKey, _node, MemoryRuntime.Id, SessionRuntimeOperation.Start, DateTimeOffset.UtcNow));
        Assert.Equal(scope, grant.Scope);
        Assert.Equal(payload, grant.Payload);
        Assert.Equal("command-1", grant.RequestId);
        Assert.Equal("/ai-session/v1/start", Assert.Single(handler.Runtime.Opens).Path);

        Task<(HttpStatusCode Status, byte[] Body)> SendAsync(ClaimsPrincipal caller) =>
            hub.SendSessionRuntimeCommandAsync(caller, scope, SessionRuntimeOperation.Start, "command-1", payload, CancellationToken.None);
    }

    [Fact]
    public async Task Build_commands_are_signed_for_their_own_domain_and_reach_only_callers_nodeaccess_lets_place_on_the_node()
    {
        var registry = NewRegistry();
        registry.ApplyKernelNodes([Paired(required: false)]);
        await using var hub = new NodeHub(registry, _ => { }, new NodeHubOptions { LinkKeys = _keys });
        var handler = new RuntimeNodeHandler();
        var runtime = RuntimeNodeHandler.ComfyUi(managed: "attach", status: "running");
        runtime["kind"] = BuildRuntimeProtocol.Kind;
        runtime["capabilities"] = new JsonArray(BuildRuntimeProtocol.Kind);
        handler.Runtimes.Clear();
        handler.Runtimes.Add(runtime);
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"recipe\":\"build-component\",\"expectedCommit\":\"" + new string('a', 40) + "\",\"parameters\":{}}");
        var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner)], "test-signed"));
        var stranger = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "other")], "test-signed"));
        var kernel = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "service:redleaf")], "test-signed"));

        await using (var unpinned = new PipedNode(hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features))
        {
            await WaitAsync(() => registry.RuntimesOf(_node).Count > 0 && hub.Server.IsOnline(_node), "the plaintext runtime");
            var refused = await Assert.ThrowsAsync<NodeHubException>(() => SendAsync(owner));
            Assert.Equal("secure_node_link_required", refused.Code);
        }

        await using var node = new PipedNode(hub, _node, nodeHandler: handler, features: RuntimeNodeHandler.Phase4Features, secure: Pinned());
        await WaitAsync(() => hub.Server.FindSession(_node)?.ControllerKeyId is not null && registry.Find(_node)?.Status == NodeStatus.Online
            && registry.RuntimesOf(_node).Count > 0, "the encrypted runtime");
        // Anyone else is told the node does not exist; the kernel itself, with no person, places nothing on a remote node.
        foreach (var caller in new[] { stranger, kernel })
            Assert.Equal("node_not_found", (await Assert.ThrowsAsync<NodeHubException>(() => SendAsync(caller))).Code);
        Assert.Empty(handler.Runtime.Opens);

        using (var answer = await SendAsync(owner))
        {
            Assert.Equal(HttpStatusCode.OK, answer.Response.StatusCode);
            var grant = JsonSerializer.Deserialize<BuildRuntimeGrant>(await answer.Response.Content.ReadAsByteArrayAsync())!;
            var key = _keys.Keys()[0];
            Assert.True(grant.Verify(key.PublicKey, _node, MemoryRuntime.Id, BuildRuntimeOperation.Start, DateTimeOffset.UtcNow));
            // The node's owner is the grant's owner whoever asked, and a build grant is never an AI Session one.
            Assert.Equal(new BuildRuntimeScope(_node, MemoryRuntime.Id, Owner), grant.Scope);
            Assert.False(grant.Verify(key.PublicKey, _node, MemoryRuntime.Id, BuildRuntimeOperation.Cancel, DateTimeOffset.UtcNow));
            Assert.Equal(payload, grant.Payload);
            Assert.Equal("request-1", grant.RequestId);
            Assert.Equal("/build/v1/start", Assert.Single(handler.Runtime.Opens).Path);
        }
        // Admins and Agents are decided by NodeAccess, whose matrix NodeAccessTests pins (the same NodeUse.Place rule).

        Task<BuildCommandResponse> SendAsync(ClaimsPrincipal caller) =>
            hub.SendBuildCommandAsync(caller, _node, null, BuildRuntimeOperation.Start, "request-1", payload, false, CancellationToken.None);
    }

    // ================================================================= kernel and registry

    [Fact]
    public void The_kernel_list_carries_the_identity_key_and_the_e2e_flag()
    {
        var spki = Spki;
        var parsed = KernelNode.Parse(new JsonObject
        {
            ["id"] = _node, ["kind"] = "remote", ["status"] = "online", ["ownerId"] = Owner,
            ["publicKeySpki"] = NodeLinkKeyInfo.Base64Url(spki), ["linkE2e"] = "required",
        })!;
        Assert.Equal(spki, parsed.PublicKeySpki);
        Assert.True(parsed.LinkE2eRequired);

        var standardBase64 = KernelNode.Parse(new JsonObject { ["id"] = _node, ["kind"] = "remote", ["publicKeySpki"] = Convert.ToBase64String(spki) })!;
        Assert.Equal(spki, standardBase64.PublicKeySpki);
        var older = KernelNode.Parse(new JsonObject { ["id"] = _node, ["kind"] = "remote" })!;
        Assert.Null(older.PublicKeySpki);
        Assert.False(older.LinkE2eRequired);
        var garbage = KernelNode.Parse(new JsonObject { ["id"] = _node, ["kind"] = "remote", ["publicKeySpki"] = "bm90IGEga2V5" })!;
        Assert.Null(garbage.PublicKeySpki);
    }

    [Fact]
    public void Required_only_ever_turns_on_and_survives_a_restart()
    {
        _registry.ApplyKernelNodes([Paired(required: true)]);
        _registry.ApplyKernelNodes([Kernel(_node)]); // an older kernel, or one that stopped saying it
        Assert.Equal(new NodeLinkSecurity(Spki, true), _registry.LinkSecurity(_node), new SecurityComparer());
        Assert.True(_registry.Find(_node)!.E2eRequired);

        var restarted = NewRegistry();
        Assert.Equal(new NodeLinkSecurity(Spki, true), restarted.LinkSecurity(_node), new SecurityComparer());
    }

    [Fact]
    public void Seen_encrypted_is_kept_across_a_restart()
    {
        _registry.ApplyKernelNodes([Paired(required: false)]);
        Assert.False(_registry.LinkSecurity(_node).E2eRequired);
        _registry.MarkSeenEncrypted(_node);
        var restarted = NewRegistry();
        Assert.True(restarted.LinkSecurity(_node).E2eRequired);
    }

    /// <summary>
    /// Review item 2: the pin and "encrypted for good" are RedCompute's, Durable, apart from the rebuildable cache. A
    /// kernel that leaves the node out of one list (the cache is deleted) and lists it again with another key and
    /// without "required" reopens nothing: the pin stays, plaintext stays refused, the conflict shows.
    /// </summary>
    [Fact]
    public void A_kernel_that_forgets_a_node_and_lists_it_again_with_another_key_changes_nothing_that_matters()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _registry.ApplyKernelNodes([Paired(required: true)]);
        _registry.ApplyKernelNodes([]); // forgotten: its cache file is deleted
        Assert.False(File.Exists(Path.Combine(_root, "nodes", _node + ".json")));
        _registry.ApplyKernelNodes([Paired(required: false, spki: other.ExportSubjectPublicKeyInfo())]);

        Assert.Equal(new NodeLinkSecurity(Spki, true), _registry.LinkSecurity(_node), new SecurityComparer());
        Assert.Equal("conflict", _registry.Find(_node)!.IdentityPin);
        Assert.True(_registry.Find(_node)!.E2eRequired);
        var restarted = NewRegistry();
        Assert.Equal(new NodeLinkSecurity(Spki, true), restarted.LinkSecurity(_node), new SecurityComparer());
        Assert.True(File.Exists(Path.Combine(_root, "node-trust", _node + ".json")));
    }

    [Fact]
    public void A_trust_record_that_does_not_open_fails_closed_and_is_left_as_it_is()
    {
        _registry.ApplyKernelNodes([Paired(required: false)]);
        var file = Path.Combine(_root, "node-trust", _node + ".json");
        File.WriteAllText(file, "{ not json");
        var restarted = NewRegistry();
        restarted.ApplyKernelNodes([Paired(required: false)]);
        Assert.True(restarted.LinkSecurity(_node).TrustUnreadable);
        Assert.True(restarted.LinkSecurity(_node).E2eRequired);
        Assert.Equal("unreadable", restarted.Find(_node)!.IdentityPin);
        Assert.Equal("{ not json", File.ReadAllText(file));
    }

    private sealed class SecurityComparer : IEqualityComparer<NodeLinkSecurity?>
    {
        public bool Equals(NodeLinkSecurity? a, NodeLinkSecurity? b)
            => a is not null && b is not null && a.E2eRequired == b.E2eRequired
               && (a.IdentitySpki ?? []).AsSpan().SequenceEqual(b.IdentitySpki ?? []);

        public int GetHashCode(NodeLinkSecurity? value) => 0;
    }

    // ================================================================= NodeHub

    [Fact]
    public async Task A_node_that_never_pinned_the_key_still_links_in_plaintext()
    {
        _registry.ApplyKernelNodes([Kernel(_node)]);
        await using var node = new PipedNode(_hub, _node);
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the link");
        Assert.False(_registry.Find(_node)!.Link!.Encrypted);
        Assert.False(_registry.Find(_node)!.E2eRequired);
    }

    [Fact]
    public async Task A_pinned_node_links_encrypted_and_from_then_on_plaintext_from_it_is_refused()
    {
        _registry.ApplyKernelNodes([Paired(required: false)]);
        await using (var node = new PipedNode(_hub, _node, secure: Pinned()))
        {
            await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the encrypted link");
            Assert.True(_registry.Find(_node)!.Link!.Encrypted);
            Assert.True(_registry.Find(_node)!.E2eRequired);
            var session = _hub.Server.FindSession(_node)!;
            Assert.Equal(JsonValueKind.Object, (await session.CallAsync(NodeHub.DescribeMethod)).ValueKind);
        }
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Offline, "the link to go down");

        await using var downgraded = new PipedNode(_hub, _node);
        await WaitAsync(() => downgraded.Client.Status == LinkClientStatus.NeedsRepin, "the refusal");
        Assert.Contains(NoiseLink.E2eRequired, downgraded.Client.StatusReason);
        Assert.NotEqual(NodeStatus.Online, _registry.Find(_node)!.Status);
    }

    [Fact]
    public async Task Plaintext_from_a_node_the_kernel_says_is_encrypted_is_refused_4496()
    {
        _registry.ApplyKernelNodes([Paired(required: true)]);
        await using var node = new PipedNode(_hub, _node);
        await WaitAsync(() => node.Client.Status == LinkClientStatus.NeedsRepin, "the refusal");
        Assert.Contains("4496", node.Client.StatusReason);
        Assert.Null(_hub.Server.FindSession(_node));
    }

    [Fact]
    public async Task A_binding_by_another_identity_is_refused_4497()
    {
        _registry.ApplyKernelNodes([Paired()]);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using var node = new PipedNode(_hub, _node, secure: Pinned(identity: stranger));
        await WaitAsync(() => node.Client.Status == LinkClientStatus.NeedsRepin, "the refusal");
        Assert.Contains(NoiseLink.IdentityInvalid, node.Client.StatusReason);
        Assert.Null(_hub.Server.FindSession(_node));
    }

    [Fact]
    public async Task A_node_pinned_to_another_key_is_refused_4495_and_keeps_retrying_with_its_pin()
    {
        _registry.ApplyKernelNodes([Paired()]);
        using var other = NoiseKeyPair.Generate();
        await using var node = new PipedNode(_hub, _node, secure: Pinned(serverKey: other.PublicKey));
        await WaitAsync(() => node.Client.Status == LinkClientStatus.NeedsRepin, "the refusal");
        Assert.Contains(NoiseLink.KeyUnknown, node.Client.StatusReason);
        Assert.Null(_hub.Server.FindSession(_node));
    }

    [Fact]
    public async Task Until_the_kernel_lists_the_identity_key_an_encrypted_node_is_asked_to_retry_not_refused()
    {
        _registry.ApplyKernelNodes([Kernel(_node)]); // no SPKI yet
        await using var node = new PipedNode(_hub, _node, secure: Pinned());
        await WaitAsync(() => node.Client.StatusReason?.Contains("link_identity_unavailable") == true, "the retry");
        Assert.NotEqual(LinkClientStatus.NeedsRepin, node.Client.Status);

        _registry.ApplyKernelNodes([Paired()]);
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the link once the kernel lists the key");
        Assert.True(_registry.Find(_node)!.Link!.Encrypted);
    }

    [Fact]
    public async Task A_kernel_that_swaps_the_identity_key_cannot_put_an_impostor_on_the_node_s_link()
    {
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _registry.ApplyKernelNodes([Paired()]);
        // The kernel now lists the impostor's key for this node id (and would admit its assertions).
        _registry.ApplyKernelNodes([Paired(spki: impostor.ExportSubjectPublicKeyInfo())]);
        await using (var fake = new PipedNode(_hub, _node, secure: Pinned(identity: impostor)))
        {
            await WaitAsync(() => fake.Client.Status == LinkClientStatus.NeedsRepin, "the refusal");
            Assert.Contains(NoiseLink.IdentityInvalid, fake.Client.StatusReason);
        }
        await using var real = new PipedNode(_hub, _node, secure: Pinned());
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the real node's link");
        Assert.True(_registry.Find(_node)!.Link!.Encrypted);
    }

    [Fact]
    public async Task A_trust_record_that_does_not_open_refuses_every_link_with_a_retry_never_a_verdict()
    {
        _registry.ApplyKernelNodes([Paired(required: false)]);
        File.WriteAllText(Path.Combine(_root, "node-trust", _node + ".json"), "{ not json");
        var registry = NewRegistry();
        registry.ApplyKernelNodes([Paired(required: false)]);
        await using var hub = new NodeHub(registry, _ => { }, new NodeHubOptions { LinkKeys = _keys });
        await using (var encrypted = new PipedNode(hub, _node, secure: Pinned()))
        {
            await WaitAsync(() => encrypted.Client.StatusReason?.Contains("1011") == true, "the 1011");
            Assert.NotEqual(LinkClientStatus.NeedsRepin, encrypted.Client.Status);
        }
        await using var plaintext = new PipedNode(hub, _node);
        await WaitAsync(() => plaintext.Client.StatusReason?.Contains("1011") == true, "the 1011");
        Assert.Null(hub.Server.FindSession(_node));
    }

    /// <summary>
    /// Review item 7: message 1 can be replayed (IK). Replayed alone, it is answered, but nothing is recorded: the node is
    /// not marked encrypted. Only a first record that opens (the real node, which holds the keys) records it.
    /// </summary>
    [Fact]
    public async Task A_replayed_first_message_is_answered_but_records_nothing()
    {
        _registry.ApplyKernelNodes([Paired(required: false)]);
        var (node, captured) = LinkPipe.Create();
        var original = Pinned()(node, CancellationToken.None);
        var message1 = await captured.ReceiveAsync(CancellationToken.None);
        _ = original.ContinueWith(_ => { });

        var (attacker, server) = LinkPipe.Create();
        var run = _hub.Server.RunAsync(server, _node, CancellationToken.None);
        await attacker.SendAsync(message1, CancellationToken.None);
        var answer = await attacker.ReceiveAsync(CancellationToken.None);
        Assert.Equal(NoiseLink.ResponderHandshake, answer[0]); // answered: IK cannot tell a replay from the node
        await attacker.SendAsync(new byte[] { NoiseLink.Record, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 }, CancellationToken.None);
        Assert.Null(await run.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.False(_registry.LinkSecurity(_node).E2eRequired);
        Assert.False(_registry.Find(_node)!.E2eRequired);
        Assert.False(File.ReadAllText(Path.Combine(_root, "node-trust", _node + ".json")).Contains("\"seenEncrypted\": true"));

        await using var real = new PipedNode(_hub, _node, secure: Pinned());
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the real node's link");
        Assert.True(_registry.LinkSecurity(_node).E2eRequired);
    }

    [Fact]
    public void The_nodes_list_shows_redcompute_s_own_link_key_once_it_exists()
    {
        Assert.Null(_hub.LinkKeyIfCreated());
        Assert.False(File.Exists(Path.Combine(_keys.Directory, NodeLinkKeyStore.CurrentFile))); // not created for this
        var key = _keys.Describe();
        Assert.Equal(key.Fingerprint, _hub.LinkKeyIfCreated()!.Fingerprint);
        Assert.Equal(key.KeyId, _hub.LinkKeyIfCreated()!.KeyId);
    }

    [Fact]
    public async Task A_hub_without_a_link_key_does_not_answer_a_handshake_and_the_node_never_falls_back()
    {
        await using var plainHub = new NodeHub(_registry, _ => { });
        _registry.ApplyKernelNodes([Paired()]);
        await using var node = new PipedNode(plainHub, _node, secure: Pinned());
        await WaitAsync(() => node.Client.Status == LinkClientStatus.NeedsUpdate, "needs update");
        Assert.Contains(NoiseLink.ServerUnsupported, node.Client.StatusReason);
        Assert.Equal(0, node.Client.Connections);
    }

    [Fact]
    public async Task The_nodes_view_says_whether_a_node_s_link_is_encrypted()
    {
        _registry.ApplyKernelNodes([Paired(required: true)]);
        await using var node = new PipedNode(_hub, _node, secure: Pinned());
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the link");
        var view = await Api.Endpoints.NodeEndpoints.BuildAsync(_registry, _registry.Find(_node)!, null!, null);
        Assert.Equal("required", view.Encryption);
        Assert.True(view.Link!.Encrypted);
    }

    [Fact]
    public async Task Storage_locations_are_available_to_the_owner_and_kernel_over_the_encrypted_link()
    {
        var jwt = new JwtService(JwtOptions());
        var owner = jwt.ValidateToken(jwt.GenerateAccessToken(Owner, "owner@example.test", "Owner", []))!;
        var stranger = jwt.ValidateToken(jwt.GenerateAccessToken("someone-else", "other@example.test", "Other", ["admin"]))!;
        _registry.ApplyKernelNodes([Paired()]);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var endpoints = new RedBamboo.AppHost.Discovery.EndpointRegistry(app);
        Api.Endpoints.NodeEndpoints.Map(endpoints, _registry, new RedCompute.App.Services.CapabilityRegistry(), () => null, _hub);
        var route = ((IEndpointRouteBuilder)app).DataSources.SelectMany(data => data.Endpoints).OfType<RouteEndpoint>()
            .Single(endpoint => endpoint.RoutePattern.RawText == "/nodes/{id}/storage-locations");

        Assert.Equal(409, (await ReadAsync(owner)).Status);
        await using (var older = new PipedNode(_hub, _node, secure: Pinned(),
            features: [LinkFeatures.DescribeV1, "storage.locations.v1"]))
        {
            await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Online, "the old worker");
            Assert.Equal(422, (await ReadAsync(owner)).Status);
        }
        await WaitAsync(() => _registry.Find(_node)?.Status == NodeStatus.Offline, "the old worker to detach");

        await using var node = new PipedNode(_hub, _node, secure: Pinned(), nodeHandler: new StorageReportHandler(_node),
            features: [LinkFeatures.DescribeV1, NodeStorageLocationsProtocol.Feature]);
        // A session lists its features from the hello, before its transport is attached: wait for the attached link too.
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true, ControllerKeyId: not null } session
                              && session.HasFeature(NodeStorageLocationsProtocol.Feature)
                              && _registry.Find(_node)?.Status == NodeStatus.Online, "the storage report feature", 20_000);
        Assert.Equal(404, (await ReadAsync(stranger)).Status);
        foreach (var caller in new[] { owner, RedLeafService(jwt) })
        {
            var (status, json) = await ReadAsync(caller);
            Assert.Equal(200, status);
            Assert.Equal(_node, json["nodeId"]!.GetValue<string>());
            Assert.Equal("installation", json["installationId"]!.GetValue<string>());
            Assert.Equal("/srv/leaf scratch", json["locations"]![0]!["effectivePath"]!.GetValue<string>());
        }

        async Task<(int Status, JsonNode Json)> ReadAsync(ClaimsPrincipal user)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services, User = user };
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.RouteValues["id"] = _node;
            context.Response.Body = new MemoryStream();
            await route.RequestDelegate!(context);
            context.Response.Body.Position = 0;
            return (context.Response.StatusCode, (await JsonNode.ParseAsync(context.Response.Body))!);
        }
    }

    private sealed class StorageReportHandler(string nodeId) : LinkHandler
    {
        public override ValueTask<JsonNode?> OnRequestAsync(LinkSession session, string method, JsonElement parameters,
            CancellationToken ct)
        {
            if (method != NodeStorageLocationsProtocol.Read)
                return base.OnRequestAsync(session, method, parameters, ct);
            Assert.NotNull(session.PeerStaticKey);
            var view = new NodeStorageLocationsView("installation", nodeId, "linux", DateTimeOffset.UtcNow,
                [new("scratch", "scratch", nodeId, "/srv/leaf scratch")]);
            return ValueTask.FromResult(JsonSerializer.SerializeToNode(view, NodeStorageLocationsProtocol.Json));
        }
    }

    // ================================================================= GET /nodes/link-key

    private async Task<(int Status, string Body)> GetLinkKeyAsync(System.Security.Claims.ClaimsPrincipal user)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        NodeHub.MapLinkKeyRoute(app, _keys);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == NodeHub.LinkKeyRoute);
        Assert.NotNull(endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IExcludeFromDescriptionMetadata>());
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Only_the_kernel_reads_the_link_key_and_it_is_hidden_from_discovery()
    {
        var jwt = new JwtService(JwtOptions());
        var (status, body) = await GetLinkKeyAsync(RedLeafService(jwt));
        Assert.Equal(200, status);
        var key = JsonNode.Parse(body)!;
        Assert.Equal(_keys.Describe().PublicKey, key["publicKey"]!.GetValue<string>());
        Assert.Equal(_keys.Describe().Fingerprint, key["fingerprint"]!.GetValue<string>());
        Assert.DoesNotContain("privateKey", body);

        foreach (var user in new[]
                 {
                     LocalDefault(),
                     jwt.ValidateToken(jwt.GenerateAccessToken(Owner, "owner@example.test", "Owner", ["admin"]))!,
                     jwt.ValidateToken(jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"]))!,
                 })
            Assert.Equal(403, (await GetLinkKeyAsync(user)).Status);
    }
}
