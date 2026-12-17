using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.Node.Assets;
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

public sealed partial class NodeCommands
{
    private int PrepareAdoptionIdentity(IReadOnlyDictionary<string, string?> options)
    {
        var state = env.StateStore.Load();
        if (state.Pairing is not null)
            throw new NodeCommandException("already_paired", "Prepare adoption on an unpaired source PC.", NodeExitCodes.Refused);
        var origin = ServerOrigin.Normalize(Require(options, "server"));
        if (!origin.StartsWith("https://", StringComparison.Ordinal))
            throw new NodeCommandException("adoption_requires_https", "Use the receiving Leaf's HTTPS address.", NodeExitCodes.Refused);

        if (state.PendingAdoption is { } pending)
        {
            if (pending.ReceiverOrigin != origin)
                throw new NodeCommandException("adoption_already_prepared", "A different receiving Leaf is already prepared.", NodeExitCodes.Refused);

            using var existing = env.KeyStores.ForKeyRef(pending.KeyRef).Open(pending.KeyRef, origin)
                ?? throw new NodeCommandException("key_missing", "The PC's custody key is missing.", NodeExitCodes.Refused);
            return Print(Convert.ToBase64String(existing.ExportSubjectPublicKeyInfo()));
        }

        // The node key's own stores: Windows' non-exportable CNG key, Linux's Secret Service, or on a headless Linux
        // server (the old zero of a VPS move) the owner-only file, only with --allow-file-key as for pairing.
        var store = env.KeyStores.ForNewKey(options.ContainsKey("allow-file-key"));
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
        if (store.Kind == "file") env.Log.Info($"The adoption key is kept in {env.Paths.KeyFile} (readable only by you).");
        return Print(Convert.ToBase64String(key.SubjectPublicKeyInfo));
    }

    private async Task<int> PrepareAdoptionCustodyAsync(IReadOnlyDictionary<string, string?> options, CancellationToken ct)
    {
        var state = env.StateStore.Load();
        if (state is not { Pairing: null, PendingAdoption: { } pending })
            throw new NodeCommandException("adoption_key_missing", "Prepare the source PC's adoption identity first.", NodeExitCodes.Refused);
        try
        {
            using var document = env.Host.Files.OpenRead(env.Host.Path(Require(options, "challenge")), FileShare.Read);
            var (challenge, digest) = MoveAdoptionProof.ReadChallenge(document, Require(options, "receiver-fingerprint"));
            using var key = env.KeyStores.ForKeyRef(pending.KeyRef).Open(pending.KeyRef, pending.ReceiverOrigin)
                ?? throw new InvalidDataException("The PC's custody key is missing.");
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Require(options, "folder")));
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
            await store.PrepareAdoptionAsync(challenge.NodeId, folder, Require(options, "inventory"), challenge.Catalogue,
                options.TryGetValue("quota", out var quota) ? ParseSize(quota) : null, ct,
                warmCatalogueSha256: warming ? null : pending.WarmCatalogueSha256);
            var enrolled = pending with { NodeId = challenge.NodeId, ReceiverInstallId = challenge.ReceiverInstallId };
            env.StateStore.Save(state with { PendingAdoption = warming
                ? enrolled with { WarmChallengeSha256 = digest, WarmCatalogueSha256 = challenge.Catalogue.Sha256 }
                : enrolled with { ChallengeSha256 = digest, CatalogueSha256 = challenge.Catalogue.Sha256 } });
            env.Audit.Record("local", "asset-store-adoption-prepare", "verified", challenge.NodeId);
            return Print(MoveAdoptionProof.SealCustody(key, digest));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or AssetRefusedException or ArgumentException)
        {
            throw new NodeCommandException("asset_adoption_refused", error.Message, NodeExitCodes.Refused);
        }
    }
}
