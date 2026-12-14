using System.Text.Json;
using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.Node.Reports;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class NodeStorageLocationReportTests : IDisposable
{
    private readonly NodeHome _home = new("storage-locations");

    [Fact]
    public void Fresh_report_creates_no_folders()
    {
        var report = NodeStorageLocationReport.Observe(_home.Paths, null, TimeProvider.System);

        Assert.False(Directory.Exists(_home.Paths.Data));
        Assert.Equal(_home.Paths.Data, Assert.Single(report.Locations, row => row.Kind == "node-data").EffectivePath);
        Assert.Equal(OperatingSystem.IsWindows() ? "missing" : "unsupported",
            Assert.Single(report.Locations, row => row.Kind == "workspace-mount").Availability);
    }

    [Fact]
    public void Retained_allocation_reports_its_bytes_and_writer_evidence()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var first = scratch.Prepare("node", "runtime", "session", 0);
        File.WriteAllBytes(Path.Combine(first, "draft"), new byte[19]);
        using var writer = LeafNodeScratch.TrackProcessUse(first);
        var current = scratch.SetRoot(Path.Combine(_home.Root, "new-scratch"));

        var report = NodeStorageLocationReport.Observe(_home.Paths, null, TimeProvider.System, includeDetails: true);

        var allocation = Assert.Single(report.Locations, row => row.Kind == "scratch-allocation");
        Assert.Equal(first, allocation.EffectivePath);
        Assert.Equal("retained", allocation.Source);
        Assert.Equal("writer-evidence", allocation.WriterState);
        Assert.True(allocation.RetainExactPath);
        Assert.True(allocation.SizeBytes >= 19);
        var retainedRoot = Assert.Single(report.Locations, row => row.Feature == "scratch" && row.Purpose == "retained");
        Assert.Equal(Path.GetDirectoryName(first), retainedRoot.EffectivePath);
        Assert.Equal(retainedRoot.LocationId, allocation.ParentLocationId);
        Assert.NotNull(retainedRoot.SizeBytes);
        Assert.Equal(current, Assert.Single(report.Locations, row => row.Kind == "scratch").ConfiguredPath);
    }

    [Fact]
    public void Remote_reports_roots_without_measuring_contents_or_reading_allocation_receipts()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        File.WriteAllBytes(Path.Combine(allocation, "payload"), new byte[32]);
        var receipt = Assert.Single(Directory.GetFiles(Path.Combine(_home.Paths.Data, "scratch-allocations"), "*.json"));
        File.WriteAllText(receipt, "incomplete");

        var page = NodeStorageLocationReport.ReadPage(_home.Paths, Pairing(), TimeProvider.System, null, default);
        var report = page.Deserialize<RedCompute.NodeLink.NodeStorageLocationsView>(
            RedCompute.NodeLink.NodeStorageLocationsProtocol.Json)!;

        Assert.Contains(report.Locations, row => row.Feature == "scratch" && row.Purpose == "effective" && row.Availability == "present");
        Assert.DoesNotContain(report.Locations, row => row.Purpose == "allocation");
        Assert.All(report.Locations, row => Assert.Null(row.SizeBytes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paired_asset_report_uses_the_catalogue_destination_without_loading_the_index(bool adopted)
    {
        var pairing = Pairing();
        var assets = new AssetStore(_home.Paths);
        var privateFiles = Directory.CreateDirectory(Path.Combine(assets.Root(pairing.NodeId), "files")).FullName;
        var originals = Directory.CreateDirectory(Path.Combine(_home.Root, "originals")).FullName;
        var state = new AssetStoreState
        {
            Version = adopted ? 3 : 2,
            NodeId = pairing.NodeId,
            AdoptedFiles = adopted ? originals : null,
            AdoptionManifestSha256 = adopted ? new string('a', 64) : null,
        };
        var header = JsonSerializer.Serialize(state, RedCompute.NodeLink.NodeStorageLocationsProtocol.Json);
        // Put an invalid catalogue entry beyond the bounded metadata prefix. The location
        // report identifies custody independently of scanning or validating individual assets.
        var start = header.IndexOf("\"assets\":", StringComparison.Ordinal);
        File.WriteAllText(assets.StateFile(pairing.NodeId),
            header[..start] + "\"assets\":{" + new string(' ', 300_000) + "\"invalid\":true}}");

        var report = NodeStorageLocationReport.Observe(_home.Paths, pairing, TimeProvider.System);

        var effective = Assert.Single(report.Locations, row => row.Feature == "asset_store" && row.Purpose == "effective");
        Assert.Equal(adopted ? originals : privateFiles, effective.EffectivePath);
        Assert.Equal(adopted ? "adopted" : "default", effective.Source);
        Assert.Equal(assets.Root(pairing.NodeId),
            Assert.Single(report.Locations, row => row.Feature == "asset_store" && row.Purpose == "metadata").EffectivePath);
        if (adopted)
            Assert.Equal(privateFiles,
                Assert.Single(report.Locations, row => row.Feature == "asset_store" && row.Purpose == "retained").EffectivePath);
    }

    private static NodePairing Pairing() => new()
    {
        NodeId = "node",
        ServerOrigin = "https://leaf.example.test",
        ServerInstallId = "installation",
        LinkPath = "/api/nodes/link",
        KeyRef = "fixture",
        CredentialStore = "fixture",
        Fingerprint = "fixture",
        PairedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public void Large_root_reports_page_within_the_encrypted_frame()
    {
        var longPath = new string('x', 1024);
        var roots = Enumerable.Range(0, 64).Select(index => new RedCompute.NodeLink.NodeStorageLocation(
            $"workspace-mount/{index:D2}", "workspace-mount", "node", longPath, longPath)).ToArray();
        var report = new RedCompute.NodeLink.NodeStorageLocationsView("installation", "node", "windows", DateTimeOffset.UtcNow, roots);

        var first = NodeStorageLocationReport.SerializePage(report, null).AsObject();
        Assert.Equal("workspace-mount/00", first["locations"]![0]!["locationId"]!.GetValue<string>());
        Assert.NotNull(first["nextAfter"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(first.ToJsonString()) < RedCompute.NodeLink.FrameCodec.MaxPayload);
        var next = NodeStorageLocationReport.SerializePage(report, first["nextAfter"]!.GetValue<string>()).AsObject();
        Assert.NotEqual(first["locations"]!.AsArray()[^1]!["locationId"]!.GetValue<string>(),
            next["locations"]![0]!["locationId"]!.GetValue<string>());
    }

    public void Dispose() => _home.Dispose();
}