using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Credentials;
using RedCompute.NodeLink;

namespace RedCompute.Node.Pairing;

/// <summary>Why a key-proof adoption attempt failed, and whether trying again later can succeed.</summary>
public sealed class AdoptionPairingException(string code, string message, bool retryable, TimeSpan? retryAfter = null)
    : NodeCommandException(code, message, NodeExitCodes.Refused)
{
    /// <summary>The server may accept later (not promoted yet, unreachable, busy); otherwise trying again cannot help.</summary>
    public bool Retryable { get; } = retryable;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed partial class NodeServerClient
{
    /// <summary>Transfer ownership, slice 1b: the source PC adopts its reserved node by key proof, no code.</summary>
    public const string AdoptPath = "/api/nodes/link/adopt";

    /// <summary>Its pin, proved by the same key and bound to the same challenge instead of a code.</summary>
    public const string AdoptPinPath = "/api/nodes/link/adopt/pin";

    /// <summary>
    /// The refusals that mean "not yet": the receiving Leaf is not promoted (or not quiet) yet, or cannot answer now.
    /// Anything else is final for this adoption (another key, another challenge, an older Leaf without the route).
    /// </summary>
    internal static readonly HashSet<string> RetryableAdoptionCodes = new(StringComparer.Ordinal)
    {
        "adoption_pairing_unavailable", "link_key_unavailable", "kernel_unavailable", "pairing_failed", "rate_limited",
        "server_unreachable", "assertion_replayed",
    };

    /// <summary>
    /// Pairs this unpaired source PC with the moved Leaf by key proof (contract: <c>docs/leaf-transfer-node-link.md</c>
    /// section 8): <c>POST /api/nodes/link/adopt</c> with a node assertion and a proof by the PC key over the reserved node
    /// id, the key, the origin, the receiving Leaf's install id and the challenge digest this PC sealed its custody for;
    /// then the server's link key pinned and confirmed at <c>/api/nodes/link/adopt/pin</c>. The PC key is never deleted on
    /// failure (it is the adoption's only key); every step can run again.
    /// </summary>
    internal async Task<NodePairing> AdoptAsync(PendingMoveAdoption adoption, INodeKeyStore store, string? name,
        MachineDescription machine, AgentInfo agent, DateTimeOffset now, CancellationToken ct)
    {
        if (adoption is not { NodeId: { } nodeId, ReceiverInstallId: { } installId, ChallengeSha256: { } challenge })
            throw new AdoptionPairingException("adoption_not_prepared", "Verify the original folder for this Leaf before pairing.", false);
        var origin = adoption.ReceiverOrigin;
        using var key = new NodeKey(adoption.KeyRef, origin, store.Open(adoption.KeyRef, origin)
            ?? throw new AdoptionPairingException("key_missing", "The source PC's key is missing.", false));
        var spki = key.SubjectPublicKeyInfo;
        var request = new JsonObject
        {
            ["contract"] = "leaf-node-adopt.v1",
            ["nodeId"] = nodeId,
            ["receiverInstallId"] = installId,
            ["challengeSha256"] = challenge,
            ["publicKey"] = Convert.ToBase64String(spki),
            ["proof"] = NodeCrypto.AdoptProof(key.Key, nodeId, spki, origin, installId, challenge),
            ["name"] = name,
            ["credentialStore"] = store.Kind,
            ["machine"] = new JsonObject
            {
                ["name"] = machine.Name,
                ["machineIdHash"] = machine.MachineIdHash,
                ["os"] = machine.Os,
                ["arch"] = machine.Arch,
                ["osDescription"] = machine.OsDescription,
                ["chassis"] = machine.Chassis,
            },
            ["agent"] = new JsonObject
            {
                ["version"] = agent.Version,
                ["protocol"] = new JsonObject { ["min"] = LinkProtocol.Supported.Min, ["max"] = LinkProtocol.Supported.Max },
            },
        };
        var body = await AdoptionPostAsync(origin, AdoptPath, nodeId, key, request, now, ct)
                   ?? throw new AdoptionPairingException("bad_response", $"{origin} answered the adoption without a body.", false);

        if (body["nodeId"]?.GetValue<string>() != nodeId || ReadServerInstallId(origin, body) != installId
            || body["linkKey"] is not JsonObject linkKey)
            throw new AdoptionPairingException("adoption_pairing_mismatch", "The moved Leaf did not return the reserved, pinned PC pairing.", false);
        if (body["serverOrigin"]?.GetValue<string>() is { } serverOrigin && ServerOrigin.Normalize(serverOrigin) != origin)
            throw new AdoptionPairingException("origin_mismatch", $"The server says its address is {serverOrigin}, not {origin}.", false);
        var linkPath = body["linkPath"]?.GetValue<string>() ?? DefaultLinkPath;
        if (!ServerOrigin.IsSafePath(linkPath))
            throw new AdoptionPairingException("bad_response", $"{origin} named an invalid link path.", false);
        var fingerprint = NodeCrypto.Fingerprint(spki);
        if (body["fingerprint"]?.GetValue<string>() is { } stated && !string.Equals(stated, fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new AdoptionPairingException("fingerprint_mismatch", $"The server recorded key {stated}, but this PC's key is {fingerprint}.", false);
        var info = ReadLinkKey(origin, linkKey);
        var serverKey = info.PublicKeyBytes()
                        ?? throw new AdoptionPairingException("bad_response", "The server's link key is not a P-256 point.", false);

        store.Commit(key, nodeId);
        store.CreateLinkKey(key.KeyRef, origin, nodeId).Dispose();
        await AdoptionPostAsync(origin, AdoptPinPath, nodeId, key, new JsonObject
        {
            ["challengeSha256"] = challenge,
            ["fingerprint"] = info.Fingerprint,
            ["keyId"] = info.KeyId,
            ["publicKeySha256"] = NodeCrypto.LinkKeyHash(serverKey),
            ["proof"] = NodeCrypto.AdoptPinProof(key.Key, nodeId, challenge, serverKey),
        }, now, ct);
        return new NodePairing
        {
            NodeId = nodeId,
            ServerOrigin = origin,
            LinkPath = linkPath,
            ServerInstallId = installId,
            KeyRef = key.KeyRef,
            CredentialStore = store.Kind,
            Fingerprint = fingerprint,
            Name = name,
            PairedAt = now,
            LinkPin = new NodeLinkPin(info.PublicKey, info.Fingerprint, info.KeyId, now, info.Protocol),
        };
    }

    private async Task<JsonObject?> AdoptionPostAsync(string origin, string path, string nodeId, NodeKey key, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, origin + path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("LeafNode", NodeCrypto.Assertion(key.Key, nodeId, origin + path, now));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new AdoptionPairingException("server_unreachable", $"Could not reach {origin}: {error.Message}", true);
        }
        using (response)
        {
            var answer = await ReadJsonAsync(response, ct);
            if (response.IsSuccessStatusCode) return answer;
            var code = ErrorCode(answer)
                       ?? (response.Headers.TryGetValues("X-Leaf-Node-Error", out var values) ? values.FirstOrDefault() : null);
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (response.StatusCode == HttpStatusCode.NotFound && code is null)
                throw new AdoptionPairingException("adoption_not_supported",
                    $"{origin} cannot pair a source PC by key proof yet: update that Leaf, or pair with a code from it.", false);
            var retryable = code is not null && RetryableAdoptionCodes.Contains(code)
                            || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                                or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;
            var message = code switch
            {
                "adoption_pairing_unavailable" => $"{origin} has not finished taking over this Leaf yet.",
                "adoption_pairing_mismatch" => $"{origin} does not reserve this PC's key for that node.",
                "link_key_mismatch" => "The server says the link key this PC received is not RedCompute's: nothing was pinned.",
                _ when answer?["message"] is JsonValue text && text.TryGetValue<string>(out var said) && said.Length <= 300 => said,
                _ => $"{origin} refused the adoption ({(int)response.StatusCode}{(code is null ? "" : " " + code)}).",
            };
            throw new AdoptionPairingException(code ?? $"http_{(int)response.StatusCode}", message, retryable, retryAfter);
        }
    }
}
