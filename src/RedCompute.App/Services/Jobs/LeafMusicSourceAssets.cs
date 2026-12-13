using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedCompute.Core.Jobs;
using RedCompute.NodeLink.Assets;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.Jobs;

internal sealed class LeafMusicSourceAssets(HttpClient http, Func<string> leafUrl)
{
    private static readonly HashSet<string> NonUserIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "local-user", "system", "unknown", "service",
    };

    internal static readonly LeafMusicSourceAssets Shared = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    }), () => SessionScratch.SuiteUrlVariables()[SessionScratch.RedLeafUrlVariable]);

    internal static AuthenticationHeaderValue RequireCaller(HttpContext? context, JobProvenance provenance)
    {
        if (context?.User.Identity?.IsAuthenticated != true
            || !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(header.Parameter)
            || provenance.OnBehalfOf is not { Kind: "user", Id.Length: > 0 } beneficiary
            || beneficiary.Id is "local-user" or "system"
            || !string.Equals(context.User.FindFirst("sub")?.Value, beneficiary.Id, StringComparison.Ordinal))
            throw new MusicSourceAssetException(403, "source_audio_identity_required", "Source audio requires a signed Leaf bearer for its user beneficiary");
        return header;
    }

    internal static void RequireRerunCaller(HttpContext context, JobProvenance caller, JobRecord parent)
    {
        RequireCaller(context, caller);
        var recordedUser = RecordedBeneficiary(parent);
        if (recordedUser is null)
            throw new MusicSourceAssetException(403, "source_audio_beneficiary_unverifiable",
                "The original job has no verifiable user beneficiary for a source audio rerun");
        if (!string.Equals(recordedUser, caller.OnBehalfOf.Id, StringComparison.Ordinal))
            throw new MusicSourceAssetException(403, "source_audio_beneficiary_mismatch",
                "Only the original job's user beneficiary may rerun its source audio");
    }

    private static string? RecordedBeneficiary(JobRecord parent)
    {
        JobProvenance? provenance;
        try { provenance = parent.CreationProvenance; }
        catch (JsonException) { return null; }

        // Job ownership uses the stored user first, then the creation beneficiary. The
        // pre-provenance owner is also the evidence used by the legacy provenance backfill.
        if (provenance is null) return IsUserId(parent.UserId) ? parent.UserId : null;
        if (provenance.OnBehalfOf is not { Kind: "user" } beneficiary || !IsUserId(beneficiary.Id)
            || (parent.UserId is not null && !string.Equals(parent.UserId, beneficiary.Id, StringComparison.Ordinal)))
            return null;

        return provenance.Assurance is JobProvenanceAssurance.Verified or JobProvenanceAssurance.BackfilledExact
            || (provenance.Assurance == JobProvenanceAssurance.Unknown
                && provenance.Origin?.Entrypoint?.Kind == "legacy" && IsUserId(parent.UserId))
            ? parent.UserId ?? beneficiary.Id
            : null;
    }

    private static bool IsUserId(string? id) => !string.IsNullOrWhiteSpace(id)
        && !id.StartsWith("service:", StringComparison.OrdinalIgnoreCase)
        && !NonUserIds.Contains(id);

    internal async Task<string> UploadAsync(byte[] bytes, string format, string hash, string beneficiary,
        AuthenticationHeaderValue authorization, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(MusicSourceAudio.ContentType(format)!);
        form.Add(file, "file", $"music-source.{format}");
        using var response = await SendAsync(HttpMethod.Post, "/api/assets/upload", authorization, form, ct);
        using var document = await ReadRecordAsync(response, ct);
        var id = Text(document.RootElement, "assetId");
        if (!AssetIds.IsAssetId(id)) throw Unavailable();
        var receipt = VerifyRecord(document.RootElement, id!, format, hash, bytes.Length, beneficiary);
        return receipt.Id;
    }

    internal async Task<(string Format, string Hash, byte[] Bytes)> ReadAsync(string id, string? requestedFormat,
        string? requestedHash, long? requestedSize, string beneficiary, AuthenticationHeaderValue authorization,
        CancellationToken ct)
    {
        if (!AssetIds.IsAssetId(id)) throw Invalid("sourceAssetId must be a Leaf asset ID");
        var path = $"/api/assets/{Uri.EscapeDataString(id)}";
        using var response = await SendAsync(HttpMethod.Get, path + "/record", authorization, null, ct);
        using var document = await ReadRecordAsync(response, ct);
        var root = document.RootElement;
        if (Text(root, "availability") == "unavailable") throw Unavailable();
        if (!Flag(root, "present")) throw Inaccessible();
        if (!Flag(root, "recorded")) throw Invalid("Source audio requires a recorded Leaf asset");
        var record = VerifyRecord(root, id, requestedFormat, requestedHash, requestedSize, beneficiary);

        using var data = await SendAsync(HttpMethod.Get, path, authorization, null, ct);
        if (data.Content.Headers.ContentType?.MediaType != MusicSourceAudio.ContentType(record.Format)
            || data.Content.Headers.ContentLength is { } length && length != record.Size
            || data.Content.Headers.ContentEncoding.Count != 0)
            throw Invalid("Leaf audio response does not match the asset record");

        var bytes = new byte[record.Size];
        try
        {
            await using var stream = await data.Content.ReadAsStreamAsync(ct);
            await stream.ReadExactlyAsync(bytes, ct);
            if (await stream.ReadAsync(new byte[1], ct) != 0)
                throw Invalid("Leaf audio response does not match the recorded size");
        }
        catch (EndOfStreamException) { throw Invalid("Leaf audio response does not match the recorded size"); }
        MusicSourceAudio.Verify(bytes, record.Format, record.Hash);
        return (record.Format, record.Hash, bytes);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path,
        AuthenticationHeaderValue authorization, HttpContent? content, CancellationToken ct)
    {
        if (!Uri.TryCreate(leafUrl(), UriKind.Absolute, out var origin) || !origin.IsLoopback || origin.UserInfo.Length != 0
            || origin.Scheme is not ("http" or "https"))
            throw Unavailable();
        using var request = new HttpRequestMessage(method, new Uri(origin, path)) { Content = content };
        request.Headers.Authorization = authorization;
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.OK || (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.Created))
            return response;
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                && method == HttpMethod.Get)
                throw Inaccessible();
            throw Unavailable();
        }
    }

    private static async Task<JsonDocument> ReadRecordAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync(64 * 1024, ct);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    private static (string Id, string Format, string Hash, int Size) VerifyRecord(JsonElement root, string id,
        string? format, string? expectedHash, long? expectedSize, string beneficiary)
    {
        if (Text(root, "assetId") != id || !Member(root, "record", out var record) || Text(record, "assetId") != id)
            throw Invalid("Leaf did not return a matching source audio record");
        if (!Member(record, "provenance", out var provenance) || Text(provenance, "assurance") != "verified"
            || !Member(provenance, "onBehalfOf", out var owner) || Text(owner, "kind") != "user"
            || Text(owner, "id") != beneficiary)
            throw Inaccessible();
        if (Text(record, "storageKind") is not ("regular" or "stable"))
            throw Invalid("Source audio requires a durable Leaf asset");
        var actualFormat = Path.GetExtension(id).ToLowerInvariant() switch { ".wav" => "wav", ".mp3" => "mp3", _ => null };
        if (actualFormat is null || Text(record, "contentType") != MusicSourceAudio.ContentType(actualFormat)
            || (format is not null && actualFormat != format))
            throw Invalid("Leaf asset format does not match the source audio format");
        if (!Member(record, "sizeBytes", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number
            || !sizeValue.TryGetInt32(out var size) || size is < 12 or > MusicSourceAudio.MaxBytes
            || (expectedSize is not null && size != expectedSize))
            throw Invalid("Leaf asset size is invalid or does not match the requested size");
        var hash = Text(record, "sha256");
        if (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit)
            || (expectedHash is not null && !hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase)))
            throw Invalid("Leaf asset SHA256 is invalid or does not match the requested hash");
        return (id, actualFormat, hash.ToLowerInvariant(), size);
    }

    private static bool Member(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    private static string? Text(JsonElement element, string name) =>
        Member(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) =>
        Member(element, name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static MusicSourceAssetException Unavailable() => new(503, "source_audio_asset_unavailable", "Leaf could not serve or store the source audio");
    private static MusicSourceAssetException Inaccessible() => new(404, "source_audio_asset_not_found", "Source audio asset was not found or is inaccessible");
    internal static MusicSourceAssetException Invalid(string message) => new(422, "invalid_source_audio_asset", message);
}

internal sealed class MusicSourceAssetException(int status, string code, string message) : Exception(message)
{
    internal int Status => status;
    internal string Code => code;
}
