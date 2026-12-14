using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.Core.Storage;
using RedCompute.Node;
using RedCompute.Node.Assets;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class AssetStoreAdoptionTests : IDisposable
{
    private const string NodeId = "node_01JD0000000000000000000001";
    private static readonly string InstallationId = new('a', 32);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("node-adopt-");

    [Fact]
    public async Task Adoption_serves_existing_files_from_the_original_folder_and_only_writes_private_metadata()
    {
        var paths = Paths();
        var store = new AssetStore(paths);
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        byte[] sample = [1, 3, 6, 10];
        var asset = Path.Combine(originals, "fixture.bin");
        File.WriteAllBytes(asset, sample);
        var (manifest, digest) = Manifest("fixture.bin", sample);
        var state = await store.AdoptAsync(NodeId, InstallationId, originals, manifest, digest, 1024, default);
        Assert.True(state.Enabled);
        Assert.Equal(AssetStore.AdoptedStateVersion, store.Load(NodeId).Version);
        Assert.Equal(originals, state.AdoptedFiles);
        Assert.Equal(digest, state.AdoptionManifestSha256);
        Assert.Equal(2, state.Assets["fixture.bin"].Generation);
        Assert.Equal(sample, File.ReadAllBytes(asset));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(store.Root(NodeId), AssetStore.FilesFolderName)));
        Assert.True(File.Exists(Path.Combine(store.BlocksFolder(NodeId), "fixture.bin")));
        using var opened = store.OpenConfined(NodeId, "fixture.bin");
        var contents = new byte[sample.Length];
        Assert.Equal(sample.Length, opened.ReadAt(contents, 0));
        Assert.Equal(sample, contents);
    }

    [Fact]
    public async Task Adoption_reserves_the_fixed_anchor_when_operational_data_is_elsewhere()
    {
        var paths = NodeStoragePlacement.FirstInstall(Paths(), Path.Combine(_root.FullName, "operational-data"));
        var store = new AssetStore(paths);
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        byte[] sample = [1, 3, 6, 10];
        File.WriteAllBytes(Path.Combine(originals, "fixture.bin"), sample);
        var (manifest, digest) = Manifest("fixture.bin", sample);

        using (NodeStorageRoots.Reserve(paths.Anchor))
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                store.AdoptAsync(NodeId, InstallationId, originals, manifest, digest, null, default));
            Assert.False(File.Exists(store.StateFile(NodeId)));
        }

        var state = await store.AdoptAsync(NodeId, InstallationId, originals, manifest, digest, null, default);
        Assert.Equal(originals, state.AdoptedFiles);
        Assert.True(File.Exists(store.StateFile(NodeId)));
    }

    [Fact]
    public async Task Adoption_refuses_a_changed_file_and_exposes_no_existing_directory_to_the_pairing()
    {
        var store = new AssetStore(Paths());
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        byte[] changed = [1, 3, 6, 11];
        File.WriteAllBytes(Path.Combine(originals, "fixture.bin"), changed);
        var (manifest, digest) = Manifest("fixture.bin", [1, 3, 6, 10]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AdoptAsync(NodeId, InstallationId,
            originals, manifest, digest, null, default));
        Assert.False(store.Load(NodeId).Enabled);
        Assert.Null(store.Load(NodeId).AdoptedFiles);
        Assert.Equal(changed, File.ReadAllBytes(Path.Combine(originals, "fixture.bin")));
    }

    [Fact]
    public async Task Preparing_fenced_adoption_keeps_the_store_disabled_and_rechecks_originals_on_retry()
    {
        var store = new AssetStore(Paths());
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        byte[] sample = [1, 3, 6, 10];
        var original = Path.Combine(originals, "fixture.bin");
        File.WriteAllBytes(original, sample);
        var inventory = new FencedAssetAdoptionInventory(1,
            [new("fixture.bin", 2, sample.Length, Convert.ToHexStringLower(SHA256.HashData(sample)))]);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(inventory, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var path = Path.Combine(_root.FullName, "inventory.json");
        File.WriteAllBytes(path, metadata);
        var pointer = new MoveAdoptionCatalogue(new string('a', 64),
            Convert.ToHexStringLower(SHA256.HashData(metadata)), metadata.Length, 1, sample.Length);

        var prepared = await store.PrepareAdoptionAsync(NodeId, originals, path, pointer, null, default);
        Assert.False(prepared.Enabled);
        Assert.Equal(originals, prepared.AdoptedFiles);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(store.Root(NodeId), AssetStore.FilesFolderName)));
        File.WriteAllBytes(original, [1, 3, 6, 11]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.PrepareAdoptionAsync(NodeId, originals, path, pointer, null, default));
        Assert.False(store.Load(NodeId).Enabled);
    }

    [Fact]
    public async Task Adopted_index_observes_another_processes_same_size_and_mtime_replacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var paths = Paths();
        var store = new AssetStore(paths);
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        byte[] sample = [1, 3, 6, 10];
        File.WriteAllBytes(Path.Combine(originals, "fixture.bin"), sample);
        var (manifest, digest) = Manifest("fixture.bin", sample);
        await store.AdoptAsync(NodeId, InstallationId, originals, manifest, digest, null, default);
        var first = store.Load(NodeId);
        Assert.Same(first, store.Load(NodeId));
        Assert.True(first.Enabled);
        var path = store.StateFile(NodeId);
        var stamp = File.GetLastWriteTimeUtc(path);
        var contents = File.ReadAllText(path);
        var replacement = contents.Replace(""" "enabled": true""", """ "enabled":false""", StringComparison.Ordinal);
        Assert.NotEqual(contents, replacement);
        Assert.Equal(contents.Length, replacement.Length);
        var temporary = path + ".external";
        File.WriteAllText(temporary, replacement);
        File.SetCreationTimeUtc(temporary, File.GetCreationTimeUtc(path));
        File.SetLastWriteTimeUtc(temporary, stamp);
        File.Move(temporary, path, overwrite: true);

        Assert.False(store.Load(NodeId).Enabled);
        Assert.True(new AssetStore(paths).Enable(NodeId, null).Enabled);
        Assert.True(store.Load(NodeId).Enabled);
    }

    [Fact]
    public async Task A_failed_parallel_custody_pass_can_retry_without_publishing_a_partial_store()
    {
        var store = new AssetStore(Paths());
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        var members = Enumerable.Range(0, 48).Select(index =>
        {
            var name = $"fixture-{index:D2}.bin";
            var bytes = Enumerable.Repeat((byte)index, 1024 + index).ToArray();
            File.WriteAllBytes(Path.Combine(originals, name), bytes);
            return new AssetAdoptionMember(name, 2, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }).ToArray();
        var inventory = new FencedAssetAdoptionInventory(1, [.. members]);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(inventory, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var manifest = Path.Combine(_root.FullName, "parallel-inventory.json");
        File.WriteAllBytes(manifest, metadata);
        var pointer = new MoveAdoptionCatalogue(new string('a', 64),
            Convert.ToHexStringLower(SHA256.HashData(metadata)), metadata.Length, members.Length, members.Sum(x => x.Size));

        var edited = Path.Combine(originals, members[30].AssetId);
        File.WriteAllBytes(edited, new byte[members[30].Size]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.PrepareAdoptionAsync(NodeId, originals, manifest, pointer, null, default));
        Assert.False(store.Load(NodeId).Enabled);
        Assert.Null(store.Load(NodeId).AdoptedFiles);

        File.WriteAllBytes(edited, Enumerable.Repeat((byte)30, (int)members[30].Size).ToArray());
        var result = await store.PrepareAdoptionAsync(NodeId, originals, manifest, pointer, null, default);
        Assert.False(result.Enabled);
        Assert.Equal(members.Length, result.Assets.Count);
        Assert.All(members, member => Assert.Equal(member.Sha256, result.Assets[member.AssetId].Sha256));
        Assert.Equal(members.Length, Directory.GetFiles(store.BlocksFolder(NodeId)).Length);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(store.Root(NodeId), AssetStore.FilesFolderName)));
    }

    [Fact]
    public async Task Bounded_custody_reuses_verified_blocks_and_reads_only_the_new_original()
    {
        var store = new AssetStore(Paths());
        var originals = _root.CreateSubdirectory("existing-assets").FullName;
        var originalPath = Path.Combine(originals, "seed.bin");
        byte[] original = [1, 3, 6, 10];
        byte[] arrival = [2, 4, 8];
        File.WriteAllBytes(originalPath, original);
        var seedMember = new AssetAdoptionMember("seed.bin", 2, original.Length, Convert.ToHexStringLower(SHA256.HashData(original)));
        var newMember = new AssetAdoptionMember("arrival.bin", 1, arrival.Length, Convert.ToHexStringLower(SHA256.HashData(arrival)));
        var (seedPath, seed) = WriteInventory("seed.json", [seedMember]);
        var warmed = await store.PrepareAdoptionAsync(NodeId, originals, seedPath, seed, null, default);
        Assert.False(warmed.Enabled);
        Assert.Single(warmed.Assets);

        var arrivalPath = Path.Combine(originals, newMember.AssetId);
        File.WriteAllBytes(arrivalPath, [2, 4, 9]);
        var (finalPath, final) = WriteInventory("final.json", [newMember, seedMember with { Generation = 3 }]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.PrepareAdoptionAsync(NodeId, originals, finalPath, final, null, default, new string('b', 64)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.PrepareAdoptionAsync(NodeId, originals, finalPath, final, null, default, seed.Sha256));
        Assert.Equal(seed.Sha256, store.Load(NodeId).AdoptionManifestSha256);

        File.WriteAllBytes(arrivalPath, arrival);
        using (new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var verified = await store.PrepareAdoptionAsync(NodeId, originals, finalPath, final, null, default, seed.Sha256);
            Assert.False(verified.Enabled);
            Assert.Equal(3, verified.Assets[seedMember.AssetId].Generation);
            Assert.Equal(warmed.Assets[seedMember.AssetId].BlockListRoot, verified.Assets[seedMember.AssetId].BlockListRoot);
            Assert.Equal(newMember.Sha256, verified.Assets[newMember.AssetId].Sha256);
            Assert.Equal(final.Sha256, verified.AdoptionManifestSha256);
            Assert.Equal(final.Sha256,
                (await store.PrepareAdoptionAsync(NodeId, originals, finalPath, final, null, default, seed.Sha256)).AdoptionManifestSha256);
        }
        Assert.Equal(original, File.ReadAllBytes(originalPath));
        Assert.Equal(arrival, File.ReadAllBytes(arrivalPath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(store.Root(NodeId), AssetStore.FilesFolderName)));

        store.Enable(NodeId, 1024);
        Assert.Throws<AssetRefusedException>(() => store.Delete(NodeId, "seed.bin", 3));
        byte[] damaged = [2, 4, 9];
        File.WriteAllBytes(arrivalPath, damaged);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AuditAdoptionAsync(NodeId, default));
        Assert.Equal(damaged, File.ReadAllBytes(arrivalPath));
        Assert.Equal(original, File.ReadAllBytes(originalPath));
        Assert.Null(store.Load(NodeId).AdoptionAudit);
        Assert.All(store.Load(NodeId).Assets.Values, asset => Assert.True(asset.PendingAdoptionAudit));

        File.WriteAllBytes(arrivalPath, arrival);
        var audit = Assert.IsType<AssetAdoptionAuditReceipt>(await store.AuditAdoptionAsync(NodeId, default));
        Assert.Equal(final.Sha256, audit.CatalogueSha256);
        Assert.Equal(2, audit.Files);
        Assert.Equal(original.Length + arrival.Length, audit.Bytes);
        Assert.Equal(audit, new AssetStore(Paths()).Load(NodeId).AdoptionAudit);
        Assert.All(store.Load(NodeId).Assets.Values, asset => Assert.False(asset.PendingAdoptionAudit));
        Assert.Null(await store.AuditAdoptionAsync(NodeId, default));
        Assert.Equal(original, File.ReadAllBytes(originalPath));
        Assert.Equal(arrival, File.ReadAllBytes(arrivalPath));

        (string Path, MoveAdoptionCatalogue Pointer) WriteInventory(string name, List<AssetAdoptionMember> members)
        {
            var inventory = new FencedAssetAdoptionInventory(1, members);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(inventory, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var path = Path.Combine(_root.FullName, name);
            File.WriteAllBytes(path, bytes);
            return (path, new(new string('a', 64), Convert.ToHexStringLower(SHA256.HashData(bytes)),
                bytes.Length, members.Count, members.Sum(member => member.Size)));
        }
    }

    private NodePaths Paths() => NodePaths.Resolve(name => name == NodePaths.HomeVariable ? Path.Combine(_root.FullName, "private") : null,
        _ => _root.FullName, OperatingSystem.IsWindows());

    private (string Manifest, string Digest) Manifest(string id, byte[] bytes)
    {
        var value = new AssetAdoptionManifest(1, NodeId, InstallationId,
            [new(id, 2, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)))]);
        var data = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var manifest = Path.Combine(_root.FullName, "inventory.json");
        File.WriteAllBytes(manifest, data);
        return (manifest, Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
