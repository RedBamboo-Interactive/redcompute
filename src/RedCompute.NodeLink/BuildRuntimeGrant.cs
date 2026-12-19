using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.NodeLink.Noise;

namespace RedCompute.NodeLink;

/// <summary>What a build command is for: the node, its <c>build.v1</c> runtime and the owner the server verified.</summary>
public sealed record BuildRuntimeScope(string NodeId, string RuntimeId, string OwnerId);

/// <summary>
/// A short-lived <c>build.v1</c> command signed by the controller key pinned for the current node pairing. Its signature
/// covers its own domain line (<see cref="Domain"/>), so a signature made for a session runtime command, an asset grant or
/// anything else never verifies here, and the reverse. The node checks the pin, the node id, the runtime id and the
/// operation, then the expiry (at most <see cref="MaxLifetimeSeconds"/> ahead).
/// </summary>
public sealed record BuildRuntimeGrant(BuildRuntimeScope Scope, BuildRuntimeOperation Operation,
    string RequestId, long ExpiresAtUnixSeconds, byte[] Payload, byte[] Signature)
{
    public const string Domain = "leaf.node-link.build.command.v1";
    public const int MaxLifetimeSeconds = 60;
    public const int MaxPayloadBytes = 64 * 1024;

    public static BuildRuntimeGrant Issue(NoiseKeyPair key, BuildRuntimeScope scope, BuildRuntimeOperation operation,
        string requestId, DateTimeOffset expiresAt, byte[] payload)
    {
        var grant = new BuildRuntimeGrant(scope, operation, requestId, expiresAt.ToUnixTimeSeconds(), payload, []);
        if (!grant.HasValidFields()) throw new ArgumentException("Invalid build runtime grant fields.");
        return grant with { Signature = key.SignControllerGrant(grant.SignatureInput(key.PublicKey)) };
    }

    public bool Verify(ReadOnlySpan<byte> pinnedControllerKey, string nodeId, string runtimeId,
        BuildRuntimeOperation operation, DateTimeOffset now)
    {
        if (!HasValidFields() || Scope.NodeId != nodeId || Scope.RuntimeId != runtimeId || Operation != operation
            || Signature is not { Length: NoiseBinding.SignatureLength }
            || !NoiseKeyPair.IsValidPublicKey(pinnedControllerKey))
            return false;

        var nowSeconds = now.ToUnixTimeSeconds();
        if (ExpiresAtUnixSeconds <= nowSeconds || ExpiresAtUnixSeconds > nowSeconds + MaxLifetimeSeconds)
            return false;

        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = pinnedControllerKey[1..33].ToArray(), Y = pinnedControllerKey[33..65].ToArray() },
        });
        return verifier.VerifyData(SignatureInput(pinnedControllerKey), Signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private bool HasValidFields() =>
        Scope is not null && IsIdentifier(Scope.NodeId) && Forward.ForwardOpen.IsRuntimeId(Scope.RuntimeId)
        && IsIdentifier(Scope.OwnerId) && Enum.IsDefined(Operation) && IsIdentifier(RequestId)
        && Payload is { Length: > 0 and <= MaxPayloadBytes };

    private byte[] SignatureInput(ReadOnlySpan<byte> pairedKey) =>
        JsonSerializer.SerializeToUtf8Bytes(new SignedFields(
            Domain, NodeLinkKeyInfo.For(pairedKey).KeyId,
            Scope, Operation, RequestId, ExpiresAtUnixSeconds, Convert.ToHexString(SHA256.HashData(Payload))));

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 200 } && !value.Any(char.IsControl) && !string.IsNullOrWhiteSpace(value);

    private sealed record SignedFields(string Domain, string PairingKeyId, BuildRuntimeScope Scope,
        BuildRuntimeOperation Operation, string RequestId, long ExpiresAtUnixSeconds, string PayloadDigest);
}
