using RedCompute.Core.Storage;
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

        var report = NodeStorageLocationReport.Observe(_home.Paths, null, TimeProvider.System);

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
    public void Remote_pages_fit_the_link_frame_and_list_roots_before_allocations()
    {
        var longPath = new string('x', 1024);
        var allocations = Enumerable.Range(0, 230).Select(index => new RedCompute.NodeLink.NodeStorageLocation(
            $"scratch/{index:D4}", "scratch-allocation", "binding", longPath));
        var roots = new[] { new RedCompute.NodeLink.NodeStorageLocation("workspace", "workspace-mount", "node", "W:/mounts") };
        var report = new RedCompute.NodeLink.NodeStorageLocationsView("installation", "node", "windows", DateTimeOffset.UtcNow,
            [.. allocations, .. roots]);

        var first = NodeStorageLocationReport.SerializePage(report, null).AsObject();
        Assert.Equal("workspace_mount", first["locations"]![0]!["feature"]!.GetValue<string>());
        Assert.NotNull(first["nextAfter"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(first.ToJsonString()) < RedCompute.NodeLink.FrameCodec.MaxPayload);
        var next = NodeStorageLocationReport.SerializePage(report, first["nextAfter"]!.GetValue<string>()).AsObject();
        Assert.NotEqual(first["locations"]!.AsArray()[^1]!["locationId"]!.GetValue<string>(),
            next["locations"]![0]!["locationId"]!.GetValue<string>());
    }

    public void Dispose() => _home.Dispose();
}