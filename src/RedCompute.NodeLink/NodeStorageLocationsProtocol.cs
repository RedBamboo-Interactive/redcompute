using System.Text.Json;
using System.Text.Json.Serialization;

namespace RedCompute.NodeLink;

public static class NodeStorageLocationsProtocol
{
    public const string Feature = "storage.locations.metadata.v1";
    public const string Read = "node.storage.locations";

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);

    public static bool ValidCursor(string value) => value is { Length: > 0 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_');
}

public sealed record NodeStorageOperation(string Id, bool Available, string? Reason = null);

public sealed record NodeStorageLocation(
    string LocationId, [property: JsonIgnore] string Kind, string Owner, string? EffectivePath, string? ConfiguredPath = null,
    string Source = "default", string WriterState = "unknown", string? ParentLocationId = null,
    bool RetainExactPath = false, string? Availability = null, string? VolumeRoot = null, string? Filesystem = null,
    long? CapacityBytes = null, long? AvailableBytes = null, long? SizeBytes = null, string? MeasurementState = null,
    bool? OnSystemDrive = null)
{
    public string Feature { get; init; } = Kind switch
    {
        "node-data" => "data",
        "scratch-allocation" or "scratch-retained" => "scratch",
        _ => Kind?.Replace('-', '_') ?? "",
    };

    public string Purpose { get; init; } = Kind switch
    {
        "scratch-retained" => "retained",
        "scratch-allocation" => "allocation",
        _ => "effective",
    };

    public string? AvailabilityReason { get; init; } = Availability == "unsupported" && Kind == "workspace-mount"
        ? "Paired workspace projection requires Windows and WinFsp." : null;

    public IReadOnlyList<NodeStorageOperation> Operations { get; init; } = Kind == "scratch"
        ? [new("set_location_for_new_sessions", true)] : [];
}

public sealed record NodeStorageLocationsView(string? InstallationId, string? NodeId, string Platform,
    DateTimeOffset ObservedAt, IReadOnlyList<NodeStorageLocation> Locations, string? NextAfter = null);