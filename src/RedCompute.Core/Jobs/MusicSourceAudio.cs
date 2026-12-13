using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RedCompute.Core.Jobs;

public static class MusicSourceAudio
{
    public const string AssetId = "sourceAssetId";
    public const string LegacyBase64 = "sourceAudioBase64";
    public const string Format = "sourceAudioFormat";
    public const string Sha256 = "sourceAudioSha256";
    public const string SizeBytes = "sourceAudioSizeBytes";
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>The invocation's verified bytes, kept outside the durable job parameters.</summary>
    public sealed record VerifiedAsset(string Id, [property: JsonIgnore] byte[] Bytes);

    public static bool IsInlineField(string name) => name.Equals(LegacyBase64, StringComparison.OrdinalIgnoreCase);

    public static bool HasStoredSource(Dictionary<string, object?> parameters) =>
        parameters.Keys.Any(IsInlineField) || UsesAsset(parameters);

    // URL and track covers have always accepted sourceAssetId as lineage. Only the asset
    // source form asks Leaf to authorize and read that ID.
    public static bool UsesAsset(Dictionary<string, object?> parameters) =>
        parameters.ContainsKey(AssetId)
        && string.Equals(Text(parameters, "operation")?.Trim(), "upload_cover", StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrWhiteSpace(Text(parameters, "uploadUrl"))
        && string.IsNullOrWhiteSpace(Text(parameters, "taskId"))
        && string.IsNullOrWhiteSpace(Text(parameters, "audioId"));

    public static string? Text(Dictionary<string, object?> parameters, string name) =>
        parameters.GetValueOrDefault(name) switch
        {
            JsonElement { ValueKind: JsonValueKind.String } value => value.GetString(),
            string value => value,
            _ => null,
        };

    public static string? ContentType(string? format) => format switch
    {
        "wav" => "audio/wav",
        "mp3" => "audio/mpeg",
        _ => null,
    };

    public static byte[] Decode(string encoded)
    {
        if (encoded.Length > (MaxBytes + 2) / 3 * 4)
            throw new FormatException("source audio exceeds 16 MiB");
        return Convert.FromBase64String(encoded);
    }

    public static string Verify(ReadOnlySpan<byte> bytes, string? format, string? expectedHash)
    {
        if (ContentType(format) is null) throw new FormatException("sourceAudioFormat must be wav or mp3");
        if (bytes.Length is < 12 or > MaxBytes) throw new FormatException("source audio is empty or exceeds 16 MiB");
        var matches = format == "wav"
            ? bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WAVE"u8)
            : bytes[..3].SequenceEqual("ID3"u8) || (bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0);
        if (!matches) throw new FormatException("source audio header does not match its format");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (expectedHash is not null && !hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new FormatException("source audio SHA256 does not match its bytes");
        return hash;
    }
}
