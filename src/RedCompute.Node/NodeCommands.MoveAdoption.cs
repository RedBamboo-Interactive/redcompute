using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.Node.Pairing;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node;

internal sealed record MoveAdoptionCatalogue(string SnapshotId, string Sha256, long CatalogueBytes, int AssetCount, long AssetBytes);
internal sealed record MoveAdoptionChallenge(string Contract, string Transfer, string FinalDigest, string ReceiverFingerprint,
    string SourceFingerprint, string ReceiverInstallId, string ReceiverOrigin, string NodeId, string PcKeyFingerprint,
    string SourceAssetsDirectory, MoveAdoptionCatalogue Catalogue, string? PriorWarmChallengeSha256 = null);
internal sealed record MoveAdoptionEnvelope(string Algorithm, string PublicKey, string Payload, string Signature);
internal sealed record MoveAdoptionDocument(string Fingerprint, MoveAdoptionEnvelope Manifest);
internal sealed record MoveAdoptionCustody(string Contract, string ChallengeSha256);

internal static class MoveAdoptionProof
{
    internal const int MaxDocumentBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Algorithm = "ES256";

    internal static (MoveAdoptionChallenge Challenge, string Digest) ReadChallenge(Stream input, string receiverFingerprint)
    {
        if (input.Length is <= 0 or > MaxDocumentBytes
            || JsonSerializer.Deserialize<MoveAdoptionDocument>(input, Json)?.Manifest is not
                { Algorithm: Algorithm, PublicKey.Length: <= 200, Signature.Length: <= 100 } envelope)
            throw new InvalidDataException("The adoption challenge document is missing or too large.");

        try
        {
            var spki = Convert.FromBase64String(envelope.PublicKey);
            var body = Convert.FromBase64String(envelope.Payload);
            var signature = Convert.FromBase64String(envelope.Signature);
            if (receiverFingerprint.Length != 64
                || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(spki), Convert.FromHexString(receiverFingerprint)))
                throw new InvalidDataException("The adoption challenge belongs to a different receiving Leaf.");

            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out var used);
            if (used != spki.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7"
                || signature.Length != 64 || !key.VerifyData(body, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new InvalidDataException("The receiving Leaf did not sign the adoption challenge.");

            if (JsonSerializer.Deserialize<MoveAdoptionChallenge>(body, Json) is not
                { Contract: "leaf-move-adoption-challenge/1" or "leaf-move-adoption-warm/1", Catalogue: not null } challenge
                || challenge.PriorWarmChallengeSha256 is { } prior && (!AssetIds.IsSha256(prior) || challenge.Contract != "leaf-move-adoption-challenge/1")
                || !NodeServerClient.IsNodeId(challenge.NodeId) || !NodeServerClient.IsLeafInstallId(challenge.ReceiverInstallId)
                || !string.Equals(challenge.ReceiverFingerprint, receiverFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("This PC does not recognize that adoption challenge.");
            return (challenge, Convert.ToHexStringLower(SHA256.HashData(body)));
        }
        catch (Exception error) when (error is FormatException or CryptographicException or ArgumentNullException)
        {
            throw new InvalidDataException("The adoption challenge contains an invalid key or signature.", error);
        }
    }

    internal static string Fingerprint(ECDsa key)
        => Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    internal static string SealCustody(ECDsa key, string challengeDigest)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new MoveAdoptionCustody("leaf-move-adoption-custody/1", challengeDigest), Json);
        var signature = key.SignData(body, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.Serialize(new MoveAdoptionDocument(Fingerprint(key), new(Algorithm,
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(body), Convert.ToBase64String(signature))), Json);
    }
}

/// <summary>A source PC's adoption key: its SPKI (base64), fingerprint and store, and whether this call made it.</summary>
internal sealed record AdoptionKey(string PublicKey, string Fingerprint, string KeyStore, string ReceiverOrigin, bool Created);

public sealed partial class NodeCommands
{
    private int PrepareAdoptionIdentity(IReadOnlyDictionary<string, string?> options)
    {
        var key = CreateAdoptionKey(Require(options, "server"), options.ContainsKey("allow-file-key"));
        if (key.Created && key.KeyStore == "file") env.Log.Info($"The adoption key is kept in {env.Paths.KeyFile} (readable only by you).");
        return Print(key.PublicKey);
    }

    /// <summary>
    /// <c>storage adoption-key</c>: creates the unpaired source PC's custody key for <paramref name="server"/> (the receiving
    /// Leaf's HTTPS origin), or returns the one already prepared for it. The node key's own stores: Windows' non-exportable
    /// CNG key, Linux's Secret Service, or on a headless Linux server (the old zero of a VPS move) the owner-only file, only
    /// with <paramref name="allowFileKey"/> as for pairing.
    /// </summary>
    internal AdoptionKey CreateAdoptionKey(string server, bool allowFileKey)
    {
        var state = env.StateStore.Load();
        if (state.Pairing is not null)
            throw new NodeCommandException("already_paired", "Prepare adoption on an unpaired source PC.", NodeExitCodes.Refused);
        var origin = ServerOrigin.Normalize(server);
        if (!origin.StartsWith("https://", StringComparison.Ordinal))
            throw new NodeCommandException("adoption_requires_https", "Use the receiving Leaf's HTTPS address.", NodeExitCodes.Refused);

        if (state.PendingAdoption is { } pending)
        {
            if (pending.ReceiverOrigin != origin)
                throw new NodeCommandException("adoption_already_prepared", "A different receiving Leaf is already prepared.", NodeExitCodes.Refused);

            var keys = env.KeyStores.ForKeyRef(pending.KeyRef);
            using var existing = keys.Open(pending.KeyRef, origin)
                ?? throw new NodeCommandException("key_missing", "The PC's custody key is missing.", NodeExitCodes.Refused);
            return new(Convert.ToBase64String(existing.ExportSubjectPublicKeyInfo()), MoveAdoptionProof.Fingerprint(existing),
                keys.Kind, origin, Created: false);
        }

        var store = env.KeyStores.ForNewKey(allowFileKey);
        using var key = store.Create(origin);
        try
        {
            store.Keep(key);
            env.StateStore.Save(state with { PendingAdoption = new(origin, key.KeyRef) });
        }
        catch
        {
            try { store.Delete(key.KeyRef, origin); }
            catch
            {
                // the original failure is what the person needs to see
            }
            throw;
        }
        env.Audit.Record("local", "adoption-key", "created", origin);
        return new(Convert.ToBase64String(key.SubjectPublicKeyInfo), Convert.ToHexStringLower(SHA256.HashData(key.SubjectPublicKeyInfo)), store.Kind,
            origin, Created: true);
    }

    private async Task<int> PrepareAdoptionCustodyAsync(IReadOnlyDictionary<string, string?> options, CancellationToken ct)
    {
        var document = await SealAdoptionCustodyAsync(Require(options, "challenge"), Require(options, "receiver-fingerprint"),
            Require(options, "folder"), Require(options, "inventory"),
            options.TryGetValue("quota", out var quota) ? ParseSize(quota) : null, ct);
        // The running agent pairs by key proof once the moved Leaf took over.
        await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "reload" }, ct: ct);
        return Print(document);
    }

    /// <summary>
    /// <c>storage prepare-adoption</c>: checks the receiving Leaf's signed challenge against this PC's pending adoption,
    /// verifies the original folder against the adoption catalogue (every file hashed, or the warm store reused) and seals
    /// the custody document with the PC key. Returns that document (JSON).
    /// </summary>
    internal async Task<string> SealAdoptionCustodyAsync(string challengeFile, string receiverFingerprint, string originalFolder,
        string inventory, long? quota, CancellationToken ct)
    {
        var state = env.StateStore.Load();
        if (state is not { Pairing: null, PendingAdoption: { } pending })
            throw new NodeCommandException("adoption_key_missing", "Prepare the source PC's adoption identity first.", NodeExitCodes.Refused);
        try
        {
            using var document = env.Host.Files.OpenRead(env.Host.Path(challengeFile), FileShare.Read);
            var (challenge, digest) = MoveAdoptionProof.ReadChallenge(document, receiverFingerprint);
            using var key = env.KeyStores.ForKeyRef(pending.KeyRef).Open(pending.KeyRef, pending.ReceiverOrigin)
                ?? throw new InvalidDataException("The PC's custody key is missing.");
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(originalFolder));
            var warming = challenge.Contract == "leaf-move-adoption-warm/1";
            if (challenge.PcKeyFingerprint != MoveAdoptionProof.Fingerprint(key) || challenge.ReceiverOrigin != pending.ReceiverOrigin
                || !string.Equals(folder, challenge.SourceAssetsDirectory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || pending.NodeId is not null && (pending.NodeId != challenge.NodeId || pending.ReceiverInstallId != challenge.ReceiverInstallId)
                || warming && (pending.ChallengeSha256 is not null || pending.WarmChallengeSha256 is { } prior && prior != digest)
                || !warming && (pending.ChallengeSha256 is { } previous && previous != digest
                    || challenge.PriorWarmChallengeSha256 != pending.WarmChallengeSha256))
                throw new InvalidDataException("The challenge does not match this PC, original folder and receiving Leaf.");

            var store = new AssetStore(env.Paths, env.Time);
            await store.PrepareAdoptionAsync(challenge.NodeId, folder, inventory, challenge.Catalogue, quota, ct,
                warmCatalogueSha256: warming ? null : pending.WarmCatalogueSha256);
            var enrolled = pending with { NodeId = challenge.NodeId, ReceiverInstallId = challenge.ReceiverInstallId };
            // Re-read: the state may have changed while the folder was verified (a discard wins: nothing is recorded).
            var current = env.StateStore.Load();
            if (current is not { Pairing: null, PendingAdoption: { } still } || still.KeyRef != pending.KeyRef
                || still.ReceiverOrigin != pending.ReceiverOrigin)
                throw new InvalidDataException("The pending adoption changed while the original folder was verified.");
            env.StateStore.Save(current with { PendingAdoption = warming
                ? enrolled with { WarmChallengeSha256 = digest, WarmCatalogueSha256 = challenge.Catalogue.Sha256 }
                : enrolled with { ChallengeSha256 = digest, CatalogueSha256 = challenge.Catalogue.Sha256 } });
            env.Audit.Record("local", "asset-store-adoption-prepare", "verified", challenge.NodeId);
            return MoveAdoptionProof.SealCustody(key, digest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or AssetRefusedException or ArgumentException)
        {
            throw new NodeCommandException("asset_adoption_refused", error.Message, NodeExitCodes.Refused);
        }
    }

    /// <summary>
    /// <c>storage discard-adoption --server &lt;origin&gt;</c>: forgets the pending adoption for that receiving Leaf (a transfer
    /// aborted before its grant). The PC key is deleted, and the prepared store of the reserved node id loses only its
    /// metadata and block lists: the original folder is never touched. True when one was pending for that origin.
    /// </summary>
    internal bool DiscardAdoption(string server)
    {
        var origin = ServerOrigin.Normalize(server);
        var state = env.StateStore.Load();
        if (state.PendingAdoption is not { } pending || pending.ReceiverOrigin != origin) return false;
        if (pending.NodeId is { } reserved && state.Pairing is null)
        {
            try
            {
                new AssetStore(env.Paths, env.Time).DiscardPreparedAdoption(reserved);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new NodeCommandException("adoption_discard_refused", error.Message, NodeExitCodes.Refused);
            }
        }
        var keys = env.KeyStores.ForKeyRef(pending.KeyRef);
        if (state.Pairing?.KeyRef != pending.KeyRef) keys.Delete(pending.KeyRef, origin);
        env.StateStore.Save(state with { PendingAdoption = null });
        Transfer.CarriedRuntimes.Discard(env);
        env.Audit.Record("local", "adoption-discard", "done", origin);
        return true;
    }

    /// <summary>
    /// What RedCompute's transfer source asks first: can this PC keep its files and serve them to the new server, and with
    /// which key store. A paired node cannot adopt (it already belongs to a Leaf). <c>fileKeyOnly</c> means the only store
    /// is the owner-only key file, which the caller must allow explicitly, as <c>--allow-file-key</c> does.
    /// </summary>
    internal JsonObject DescribeAdoption()
    {
        var state = env.StateStore.Load();
        var answer = new JsonObject { ["paired"] = state.Pairing is not null };
        if (state.Pairing is { } pairing)
        {
            answer["supported"] = false;
            answer["code"] = "already_paired";
            answer["message"] = $"This computer's Leaf Node is already paired as {pairing.NodeId}; it cannot also adopt a moved Leaf's files.";
        }
        else
        {
            try
            {
                answer["keyStore"] = env.KeyStores.ForNewKey(allowFileKey: false).Kind;
                answer["fileKeyOnly"] = false;
            }
            catch (NodeCommandException error) when (error.Code == "no_secret_service")
            {
                answer["keyStore"] = env.KeyStores.ForNewKey(allowFileKey: true).Kind;
                answer["fileKeyOnly"] = true;
            }
            answer["supported"] = true;
        }
        answer["pending"] = state.PendingAdoption is { } pending
            ? new JsonObject
            {
                ["receiverOrigin"] = pending.ReceiverOrigin,
                ["nodeId"] = pending.NodeId,
                ["receiverInstallId"] = pending.ReceiverInstallId,
                ["custodySealed"] = pending.ChallengeSha256 is not null,
                ["warmSealed"] = pending.WarmChallengeSha256 is not null,
                ["carriedRuntimes"] = Transfer.CarriedRuntimes.Load(env) is { } plan && plan.ReceiverOrigin == pending.ReceiverOrigin
                    ? new JsonArray(plan.Runtimes.Select(r => (JsonNode)JsonValue.Create(r.Id)!).ToArray())
                    : new JsonArray(),
            }
            : null;
        return answer;
    }

    // ---- key-proof adoption (transfer ownership, slice 1b) -------------------------------------------------

    private async Task<int> PairByKeyProofAsync(string origin, string? name, CancellationToken ct)
    {
        var state = env.StateStore.Load();
        if (state.Pairing is { } existing)
            throw new NodeCommandException("already_paired",
                $"This node is already paired as {existing.NodeId} with {existing.ServerOrigin}. Run leaf-node unpair first.");
        if (state.PendingAdoption?.ReceiverOrigin != origin)
            throw new NodeCommandException("adoption_not_prepared", "No adoption is prepared for that Leaf on this PC.", NodeExitCodes.Refused);
        var pairing = await AdoptByKeyProofAsync(env, name, ct);
        output.WriteLine($"Adopted as {pairing.NodeId} by {origin}: this PC keeps serving its original files to that Leaf.");
        output.WriteLine($"Server link key {pairing.LinkPin!.Fingerprint}: the link is end-to-end encrypted.");
        if (await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "reload" }, ct: ct) is null)
            output.WriteLine("Leaf Node is not running yet: it connects when it starts.");
        else
            await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "runtimes" }, ct: ct);
        return NodeExitCodes.Ok;
    }

    /// <summary>The pending adoption when it is ready for key proof: custody sealed for a reserved node, the store prepared.</summary>
    internal static PendingMoveAdoption? ReadyAdoption(NodeEnvironment env, NodeState state)
    {
        if (state is not { Pairing: null, PendingAdoption: { NodeId: { } node, ReceiverInstallId: not null, ChallengeSha256: not null,
                CatalogueSha256: { } sha } adoption })
            return null;
        return new AssetStore(env.Paths, env.Time).Load(node) is { AdoptedFiles: not null } prepared && prepared.AdoptionManifestSha256 == sha
            ? adoption
            : null;
    }

    /// <summary>
    /// Pairs this source PC with the moved Leaf by key proof (<see cref="NodeServerClient.AdoptAsync"/>), then turns on the
    /// prepared store for the reserved node and records the pairing, as <c>pair --adopt-source-pc</c> with a code does. The
    /// CLI and the agent's automatic attempt (<see cref="NodeAgent"/>) share it. Throws <see cref="AdoptionPairingException"/>.
    /// </summary>
    internal static async Task<NodePairing> AdoptByKeyProofAsync(NodeEnvironment env, string? name, CancellationToken ct)
    {
        var state = env.StateStore.Load();
        var adoption = ReadyAdoption(env, state)
                       ?? throw new AdoptionPairingException("adoption_not_prepared",
                           "This PC has no verified original-folder custody to pair with.", false);
        var store = env.KeyStores.ForKeyRef(adoption.KeyRef);
        var info = env.Host.Platform.Info;
        var machine = new MachineDescription(string.IsNullOrWhiteSpace(name) ? info.MachineName : name!,
            MachineIdentity.MachineIdHash(env.Host), AgentIdentity.Os, AgentIdentity.Arch, info.OsDescription, info.Chassis);
        using var server = env.ServerClient();
        var pairing = await server.AdoptAsync(adoption, store, machine.Name, machine, AgentIdentity.Info, env.Time.GetUtcNow(), ct);
        // A discard or another pairing while the server answered wins: nothing is recorded (the server's row stays unconfirmed
        // or is retired by its owner).
        var current = env.StateStore.Load();
        if (current.Pairing is not null || current.PendingAdoption?.KeyRef != adoption.KeyRef)
            throw new AdoptionPairingException("adoption_changed", "The pending adoption changed while pairing.", false);
        new AssetStore(env.Paths, env.Time).Enable(pairing.NodeId, null);
        env.StateStore.Save(new NodeState { Pairing = pairing });
        Transfer.CarriedRuntimes.Register(env, adoption);
        env.Audit.Record("local", "pair", "adopted-by-key-proof", pairing.NodeId);
        env.Log.Info($"Adopted as {pairing.NodeId} by {pairing.ServerOrigin} (key proof; key in {pairing.CredentialStore}).");
        return pairing;
    }
}
