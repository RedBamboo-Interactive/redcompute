using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RedCompute.App.Services;

internal enum TranscriptPageCursorEdge
{
    Oldest,
    Newest,
}

internal readonly record struct TranscriptPageCursor(
    string SessionId,
    string Epoch,
    long RecordId,
    TranscriptPageCursorEdge Edge);

internal sealed class TranscriptPageCursorException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class TranscriptPageCursorCodec
{
    internal const string CompactProjection = "compact-v1";
    private const int LegacyVersion = 1;
    private const int CompactVersion = 2;
    internal const int MaxEncodedLength = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // Cursors are short-lived navigation tokens. A process restart requires a fresh page.
    private static readonly byte[] CompactKey = RandomNumberGenerator.GetBytes(32);

    public static string Encode(TranscriptPageCursor cursor, bool compact = false)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new CursorPayload
        {
            Version = compact ? CompactVersion : LegacyVersion,
            Projection = compact ? CompactProjection : null,
            SessionId = cursor.SessionId,
            Epoch = cursor.Epoch,
            RecordId = cursor.RecordId,
            Edge = cursor.Edge == TranscriptPageCursorEdge.Oldest ? "oldest" : "newest",
        }, JsonOptions);
        var encoded = Base64Url(payload);
        return compact ? encoded + "." + Base64Url(HMACSHA256.HashData(CompactKey, payload)) : encoded;
    }

    public static TranscriptPageCursor Decode(
        string encoded,
        string expectedSessionId,
        string expectedEpoch,
        TranscriptPageCursorEdge expectedEdge,
        bool compact = false)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > MaxEncodedLength)
            throw Invalid();

        CursorPayload? payload;
        try
        {
            var separator = encoded.IndexOf('.');
            var bytes = FromBase64Url(separator < 0 ? encoded : encoded[..separator]);
            if (separator >= 0 && !CryptographicOperations.FixedTimeEquals(
                    HMACSHA256.HashData(CompactKey, bytes), FromBase64Url(encoded[(separator + 1)..])))
                throw Invalid();
            payload = JsonSerializer.Deserialize<CursorPayload>(bytes, JsonOptions);
            if (payload?.Version == CompactVersion && separator < 0)
                throw Invalid();
        }
        catch (Exception ex) when (ex is FormatException or JsonException or NotSupportedException)
        {
            throw Invalid();
        }

        if (payload is null
            || payload.Version is not (LegacyVersion or CompactVersion)
            || string.IsNullOrWhiteSpace(payload.SessionId)
            || string.IsNullOrWhiteSpace(payload.Epoch)
            || payload.RecordId <= 0
            || payload.Edge is not ("oldest" or "newest"))
            throw Invalid();

        if (payload.Version != (compact ? CompactVersion : LegacyVersion)
            || payload.Projection != (compact ? CompactProjection : null))
            throw Stale();

        if (!string.Equals(payload.SessionId, expectedSessionId, StringComparison.Ordinal)
            || !string.Equals(payload.Edge,
                expectedEdge == TranscriptPageCursorEdge.Oldest ? "oldest" : "newest",
                StringComparison.Ordinal))
            throw new TranscriptPageCursorException(
                "transcript_cursor_mismatch",
                "The transcript cursor does not belong to this session or requested page edge");

        if (!string.Equals(payload.Epoch, expectedEpoch, StringComparison.Ordinal))
            throw new TranscriptPageCursorException(
                "transcript_cursor_stale",
                "The transcript cursor belongs to a stale transcript epoch; restart from the newest page");

        return new TranscriptPageCursor(
            payload.SessionId,
            payload.Epoch,
            payload.RecordId,
            expectedEdge);
    }

    private static TranscriptPageCursorException Invalid() => new(
        "invalid_cursor",
        "The transcript cursor is malformed or uses an unsupported version");

    private static TranscriptPageCursorException Stale() => new(
        "transcript_cursor_stale",
        "The transcript cursor uses a different projection; restart from the newest page");

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(normalized.PadRight(normalized.Length + ((4 - normalized.Length % 4) % 4), '='));
    }

    private sealed class CursorPayload
    {
        public int Version { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Projection { get; init; }
        public string? SessionId { get; init; }
        public string? Epoch { get; init; }
        public long RecordId { get; init; }
        public string? Edge { get; init; }
    }
}
