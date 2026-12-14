using System.Buffers;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

public sealed record AssetAdoptionAuditReceipt(string CatalogueSha256, int Files, long Bytes, DateTimeOffset CompletedAt);

public sealed partial class AssetStore
{
    internal async Task<AssetAdoptionAuditReceipt?> AuditAdoptionAsync(string nodeId, CancellationToken ct)
    {
        var snapshot = Load(nodeId);
        if (snapshot is not { Enabled: true, AdoptedFiles: not null, AdoptionManifestSha256: { } catalogue })
            return null;

        var pending = snapshot.Assets.Where(entry => entry.Value.PendingAdoptionAudit).ToArray();
        if (pending.Length == 0) return null;
        var workers = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 };
        await Parallel.ForEachAsync(pending, workers, (entry, token) =>
        {
            var (id, asset) = entry;
            using var opened = OpenConfined(nodeId, id, snapshot);
            if (opened.Length != asset.Size)
                throw new InvalidDataException($"Adopted asset {id} has a different length from its verified generation.");
            var buffer = ArrayPool<byte>.Shared.Rent(checked((int)AssetBlocks.BlockSize));
            try
            {
                var observed = VerifyAdoptedFile(opened, new(id, asset.Generation, asset.Size, asset.Sha256), buffer, token);
                if (AssetBlocks.Root(AssetBlocks.BlockSize, asset.Size, observed) != asset.BlockListRoot)
                    throw new InvalidDataException($"Adopted asset {id} has a different block root from its verified generation.");
                using var saved = OpenBlockList(nodeId, id);
                if (saved.Length != observed.Length)
                    throw new InvalidDataException($"Adopted asset {id} has a damaged block list.");
                for (var offset = 0; offset < observed.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    var length = Math.Min(buffer.Length, observed.Length - offset);
                    var read = saved.ReadAt(buffer.AsSpan(0, length), offset);
                    if (read <= 0 || !buffer.AsSpan(0, read).SequenceEqual(observed.AsSpan(offset, read)))
                        throw new InvalidDataException($"Adopted asset {id} has a damaged block list.");
                    offset += read;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return ValueTask.CompletedTask;
        });

        ct.ThrowIfCancellationRequested();
        var receipt = new AssetAdoptionAuditReceipt(catalogue, pending.Length, pending.Sum(entry => entry.Value.Size), _time.GetUtcNow());
        var completed = Update(nodeId, current =>
        {
            if (!current.Enabled || current.AdoptedFiles != snapshot.AdoptedFiles || current.AdoptionManifestSha256 != catalogue)
                throw new InvalidDataException("The adopted folder changed while its audit was running.");
            if (current.AdoptionAudit is { } existing && existing.CatalogueSha256 == catalogue)
                return current;

            var assets = new Dictionary<string, StoredAsset>(current.Assets, StringComparer.Ordinal);
            foreach (var (id, verified) in pending)
            {
                if (!assets.TryGetValue(id, out var member) || member != verified)
                    throw new InvalidDataException("An adopted generation changed while its audit was running.");
                assets[id] = verified with { PendingAdoptionAudit = false };
            }
            return current with { Assets = assets, AdoptionAudit = receipt };
        });
        return completed.AdoptionAudit;
    }
}
