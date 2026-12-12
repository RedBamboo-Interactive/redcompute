using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;

namespace RedCompute.App.Services;

public sealed partial class CapabilityInvoker
{
    // RedCompute has one job writer. Across concurrent submissions with the same key,
    // hold admission through the upload and durable job commit, then release before execution.
    private static readonly SemaphoreSlim[] MusicSourceAdmissions = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private async Task<(JobRecord Job, Dictionary<string, object?> ExecutionParameters)> AdmitMusicSourceAsync(
        JobSubmission submission, IBackendProvider provider, Dictionary<string, object?> body, CancellationToken ct)
    {
        var inline = body.ContainsKey(MusicSourceAudio.LegacyBase64);
        var referenced = body.ContainsKey(MusicSourceAudio.AssetId);
        if (body.Keys.Count(MusicSourceAudio.IsInlineField) != (inline ? 1 : 0)
            || provider is not IPluginProvider { ProviderType: "Suno", IsProxy: false }
            || !string.Equals(MusicSourceAudio.Text(body, "operation")?.Trim(), "upload_cover", StringComparison.OrdinalIgnoreCase))
            throw LeafMusicSourceAssets.Invalid("Select Suno upload_cover for source audio and use the documented field names");

        var context = LoopbackDefaults.RequestContext.HttpContext;
        var authorization = LeafMusicSourceAssets.RequireCaller(context, submission.Provenance);
        var assets = context!.RequestServices.GetService<LeafMusicSourceAssets>() ?? LeafMusicSourceAssets.Shared;
        var beneficiary = submission.Provenance.OnBehalfOf.Id!;
        var format = MusicSourceAudio.Text(body, MusicSourceAudio.Format);
        var hash = MusicSourceAudio.Text(body, MusicSourceAudio.Sha256);
        var size = RequestedSize(body);
        if ((body.ContainsKey(MusicSourceAudio.Format) && MusicSourceAudio.ContentType(format) is null)
            || (body.ContainsKey(MusicSourceAudio.Sha256) && (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))))
            throw LeafMusicSourceAssets.Invalid("Provide a WAV or MP3 format and a hexadecimal SHA256 when specifying source audio metadata");

        var key = submission.IdempotencyKey;
        var gate = inline && !string.IsNullOrWhiteSpace(key)
            ? MusicSourceAdmissions[(uint)StringComparer.Ordinal.GetHashCode(key) % MusicSourceAdmissions.Length]
            : null;
        if (gate is not null) await gate.WaitAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            string id;
            byte[] bytes;
            if (inline)
            {
                // Existing inline jobs used the submitted JSON as their fingerprint. A
                // reference-backed job can also match the verified compact input below.
                if (gate is not null && _jobs.TryReuseJob(submission, failOnConflict: !referenced) is { } reused)
                    return (reused, body);
                var encoded = MusicSourceAudio.Text(body, MusicSourceAudio.LegacyBase64);
                if (string.IsNullOrWhiteSpace(encoded)) throw LeafMusicSourceAssets.Invalid("Provide Base64 source audio");
                bytes = MusicSourceAudio.Decode(encoded);
                hash = MusicSourceAudio.Verify(bytes, format, hash);
                if (size is not null && bytes.Length != size)
                    throw LeafMusicSourceAssets.Invalid("Source audio does not match the requested size");
                if (referenced)
                {
                    id = MusicSourceAudio.Text(body, MusicSourceAudio.AssetId) ?? "";
                    // Legacy callers already supply the exact asset and bytes together.
                    // Use the authenticated read and require the decoded size and digest to agree.
                    (format, hash, bytes) = await assets.ReadAsync(id, format, hash, bytes.Length, beneficiary, authorization, deadline.Token);
                }
                else
                    id = await assets.UploadAsync(bytes, format!, hash, beneficiary, authorization, deadline.Token);
            }
            else
            {
                id = MusicSourceAudio.Text(body, MusicSourceAudio.AssetId) ?? "";
                (format, hash, bytes) = await assets.ReadAsync(id, format, hash, size, beneficiary, authorization, deadline.Token);
            }

            ct.ThrowIfCancellationRequested();
            var durable = new SortedDictionary<string, object?>(body, StringComparer.Ordinal)
            {
                [MusicSourceAudio.AssetId] = id,
                [MusicSourceAudio.Format] = format,
                [MusicSourceAudio.Sha256] = hash,
                [MusicSourceAudio.SizeBytes] = bytes.Length,
            };
            durable.Remove(MusicSourceAudio.LegacyBase64);
            var execution = new Dictionary<string, object?>(durable, StringComparer.Ordinal)
            {
                [MusicSourceAudio.AssetId] = new MusicSourceAudio.VerifiedAsset(id, bytes),
            };
            var normalized = submission with { InputJson = JsonSerializer.Serialize(durable) };
            var job = inline && !referenced && gate is not null
                ? _jobs.CreateJobWithOriginalInput(normalized, submission.InputJson)
                : _jobs.CreateJob(normalized);
            return (job, execution);
        }
        catch (FormatException)
        {
            throw LeafMusicSourceAssets.Invalid("Source audio bytes failed format, size or SHA256 verification");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw LeafMusicSourceAssets.Unavailable();
        }
        finally { gate?.Release(); }
    }

    private static long? RequestedSize(Dictionary<string, object?> body)
    {
        if (!body.TryGetValue(MusicSourceAudio.SizeBytes, out var value)) return null;
        var size = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var count) => count,
            int count => count,
            long count => count,
            _ => 0,
        };
        if (size is < 12 or > MusicSourceAudio.MaxBytes)
            throw LeafMusicSourceAssets.Invalid("Source audio size must be an integer from 12 bytes through 16 MiB");
        return size;
    }
}
