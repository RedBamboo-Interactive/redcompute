using System.Text.Json;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

public sealed class BuildRuntimeGrantTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly BuildRuntimeScope Scope = new("node-1", "build", "owner-1");
    private static readonly byte[] Payload = """{"recipe":"build-component"}"""u8.ToArray();

    [Fact]
    public void A_grant_survives_its_wire_form_and_verifies_for_the_pinned_key()
    {
        using var paired = NoiseKeyPair.Generate();
        var received = JsonSerializer.Deserialize<BuildRuntimeGrant>(JsonSerializer.SerializeToUtf8Bytes(Issue(paired)))!;

        Assert.True(Verify(received, paired));
        Assert.Equal(Scope, received.Scope);
        Assert.Equal("request-1", received.RequestId);
    }

    [Fact]
    public void Verification_binds_the_pin_route_operation_scope_payload_and_expiry()
    {
        using var paired = NoiseKeyPair.Generate();
        using var replaced = NoiseKeyPair.Generate();
        var grant = Issue(paired);

        Assert.False(Verify(grant, replaced));
        Assert.False(Verify(grant, paired, nodeId: "node-2"));
        Assert.False(Verify(grant, paired, runtimeId: "build-2"));
        Assert.False(Verify(grant, paired, operation: BuildRuntimeOperation.Cancel));
        Assert.False(Verify(grant, paired, now: Now.AddSeconds(30)));
        Assert.False(Verify(grant, paired, now: Now.AddMinutes(-5)));
        Assert.False(Verify(grant with { Scope = Scope with { OwnerId = "owner-2" } }, paired));
        Assert.False(Verify(grant with { RequestId = "request-2" }, paired));
        Assert.False(Verify(grant with { Payload = """{"recipe":"publish-real"}"""u8.ToArray() }, paired));
        Assert.False(Verify(grant with { Signature = new byte[64] }, paired));
    }

    [Fact]
    public void A_grant_is_never_valid_beyond_sixty_seconds()
    {
        using var key = NoiseKeyPair.Generate();
        var tooFar = BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "request-1", Now.AddSeconds(61), Payload);
        var limit = BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "request-1", Now.AddSeconds(60), Payload);

        Assert.False(Verify(tooFar, key));
        Assert.True(Verify(limit, key));
        Assert.False(Verify(limit, key, now: Now.AddSeconds(60)));
    }

    [Fact]
    public void A_session_runtime_signature_never_verifies_as_a_build_grant()
    {
        using var key = NoiseKeyPair.Generate();
        var session = SessionRuntimeGrant.Issue(key, new("node-1", "build", "session-1", 0, "owner-1", "workspace-1"),
            SessionRuntimeOperation.Start, "request-1", Now.AddSeconds(30), Payload);
        var build = Issue(key);

        // The same key, payload, request id and expiry: only the signed domain differs.
        Assert.NotEqual(build.Signature, session.Signature);
        Assert.False(Verify(build with { Signature = session.Signature }, key));
        Assert.True(Verify(build, key));
        Assert.Equal("leaf.node-link.build.command.v1", BuildRuntimeGrant.Domain);
    }

    [Fact]
    public void Fields_outside_the_grammar_are_refused_at_issue()
    {
        using var key = NoiseKeyPair.Generate();
        Assert.Throws<ArgumentException>(() => BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "", Now.AddSeconds(30), Payload));
        Assert.Throws<ArgumentException>(() => BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "request-1", Now.AddSeconds(30), []));
        Assert.Throws<ArgumentException>(() => BuildRuntimeGrant.Issue(key, Scope with { RuntimeId = "Not A Runtime" }, BuildRuntimeOperation.Start,
            "request-1", Now.AddSeconds(30), Payload));
        Assert.Throws<ArgumentException>(() => BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "request-1", Now.AddSeconds(30),
            new byte[BuildRuntimeGrant.MaxPayloadBytes + 1]));
    }

    [Fact]
    public void Every_operation_has_one_path_and_the_grammars_hold()
    {
        foreach (var operation in Enum.GetValues<BuildRuntimeOperation>())
            Assert.Equal(operation, BuildRuntimeProtocol.OperationForPath(BuildRuntimeProtocol.PathFor(operation)));
        Assert.Null(BuildRuntimeProtocol.OperationForPath("/build/v1/shell"));
        Assert.Null(BuildRuntimeProtocol.OperationForPath("/ai-session/v1/start"));
        Assert.True(BuildRuntimeProtocol.IsCommitSha(new string('a', 40)));
        Assert.False(BuildRuntimeProtocol.IsCommitSha(new string('A', 40)));
        Assert.False(BuildRuntimeProtocol.IsCommitSha("HEAD"));
        Assert.True(BuildRuntimeProtocol.IsArtifactName("leaf-1.2.3-win-x64.zip"));
        Assert.False(BuildRuntimeProtocol.IsArtifactName("../x"));
        Assert.False(BuildRuntimeProtocol.IsArtifactName("a/b"));
        Assert.False(BuildRuntimeProtocol.IsArtifactName("a\b"));
        Assert.False(BuildRuntimeProtocol.IsArtifactName(".hidden"));
        Assert.False(BuildRuntimeProtocol.IsArtifactName("a..b"));
        Assert.True(BuildRuntimeProtocol.IsRunId(Guid.NewGuid().ToString("N")));
        Assert.False(BuildRuntimeProtocol.IsRunId(Guid.NewGuid().ToString("D")));
    }

    private static BuildRuntimeGrant Issue(NoiseKeyPair key) =>
        BuildRuntimeGrant.Issue(key, Scope, BuildRuntimeOperation.Start, "request-1", Now.AddSeconds(30), Payload);

    private static bool Verify(BuildRuntimeGrant grant, NoiseKeyPair key, string nodeId = "node-1", string runtimeId = "build",
        BuildRuntimeOperation operation = BuildRuntimeOperation.Start, DateTimeOffset? now = null) =>
        grant.Verify(key.PublicKey, nodeId, runtimeId, operation, now ?? Now);
}
