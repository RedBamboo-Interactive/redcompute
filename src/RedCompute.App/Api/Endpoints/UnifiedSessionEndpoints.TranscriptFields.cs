using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    private const int MaxTranscriptPreviewBytes = 32 * 1024;
    private static readonly SemaphoreSlim TranscriptFieldSlots = new(16);

    private static void MapTranscriptFieldEndpoints(
        EndpointRegistry endpoints, Func<HttpContext, UnifiedSessionInfo, bool> canReadSession)
    {
        MapField("arguments", TranscriptField.Arguments);
        MapField("result", TranscriptField.Result);

        void MapField(string name, TranscriptField field) => MapSessionRead(endpoints,
                $"/ai-session/sessions/{{id}}/messages/{{recordId:long}}/{name}",
                $"Read recorded transcript {name} as inert text in the current compact transcript epoch",
                (HttpContext ctx, string id, long recordId) =>
                    ReadTranscriptFieldAsync(ctx, id, recordId, field, name, canReadSession))
            .WithParam("id", "string", required: true, location: ParamLocation.Path, description: "Session id")
            .WithParam("recordId", "integer", required: true, location: ParamLocation.Path, description: "Durable transcript record ID")
            .WithParam("epoch", "string", required: true, location: ParamLocation.Query, description: "Epoch from the compact page")
            .WithParam("download", "boolean", location: ParamLocation.Query, description: "Stream the complete field as an attachment")
            .WithParam("Range", "string", location: ParamLocation.Header, description: "One closed byte range of at most 32768 bytes for a preview");
    }

    private static async Task<IResult> ReadTranscriptFieldAsync(HttpContext ctx, string id, long recordId,
        TranscriptField field, string name, Func<HttpContext, UnifiedSessionInfo, bool> canReadSession)
    {
        ctx.Response.Headers.CacheControl = "private, no-store";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var reader = _redLeafReader!;
        UnifiedSessionInfo? info;
        string? entityId;
        try
        {
            (info, entityId) = await reader.GetSessionInfoAsync(id, ct);
        }
        catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            return Error(503, "redleaf_unavailable", "RedLeaf session metadata is unavailable");
        }

        if (info is null || entityId is null)
            return Error(404, "not_found", $"Session '{id}' not found");
        if (!canReadSession(ctx, info))
            return ComputeResourceAccess.SessionDenied(info);

        var epoch = ctx.Request.Query["epoch"];
        if (epoch.Count != 1 || string.IsNullOrWhiteSpace(epoch[0]))
            return Error(400, "transcript_epoch_required", "Supply the epoch from the compact transcript page");
        var expectedEpoch = epoch[0]!;
        var provider = info.TranscriptProvider ?? info.Provider;
        bool CurrentEpoch() => reader.CurrentEpoch(provider, info.Id) == expectedEpoch;
        if (!CurrentEpoch())
            return Error(409, "transcript_cursor_stale", "The transcript epoch has changed");
        if (recordId <= 0)
            return Error(404, "not_found", "Transcript field was not found in this session");

        var downloadQuery = ctx.Request.Query["download"];
        if (downloadQuery.Count > 1 || (downloadQuery.Count == 1 && downloadQuery[0] is not ("true" or "false")))
            return Error(400, "invalid_download", "download must be true or false");
        var download = downloadQuery.ToString() == "true";
        var range = ctx.Request.Headers.Range;
        RangeItemHeaderValue? requested = null;
        if (download ? range.Count > 0 : !TryTranscriptRange(range.ToString(), out requested))
            return Error(416, "invalid_range", "Use one closed byte range of at most 32768 bytes for a preview");

        if (!await TranscriptFieldSlots.WaitAsync(0, ct))
            return Error(429, "transcript_detail_busy", "Too many transcript detail reads are in progress");

        try
        {
            using var upstream = await reader.OpenTranscriptFieldAsync(entityId, info.Id, provider, expectedEpoch,
                recordId, field, requested is null ? null : $"bytes={requested.From}-{requested.To}", download, ct);
            switch (upstream.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return Error(404, "not_found", "Transcript field was not found in this session");
                case HttpStatusCode.Gone:
                    return Error(410, "transcript_field_expired", "The recorded transcript field has expired");
                case HttpStatusCode.RequestedRangeNotSatisfiable when !download:
                    if (upstream.Content.Headers.ContentRange is { Unit: "bytes", HasRange: false, HasLength: true } unsatisfied)
                    {
                        ctx.Response.Headers.ContentRange = unsatisfied.ToString();
                        if (unsatisfied.Length == 0)
                            return Error(416, "transcript_field_empty", "The recorded transcript field is empty");
                    }
                    return Error(416, "invalid_range", "The range is outside the recorded transcript field");
            }

            if (!upstream.IsSuccessStatusCode)
                return Error(503, "redleaf_unavailable", "RedLeaf transcript field is unavailable");
            if (upstream.Content.Headers.ContentEncoding.Any(encoding => encoding != "identity")
                || !TryTranscriptFieldLength(upstream, requested, out var length))
                return Error(502, "invalid_transcript_field", "RedLeaf returned an invalid transcript field response");

            await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[download ? 64 * 1024 : checked((int)length + 1)];
            if (!download && await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct) != length)
                return Error(502, "invalid_transcript_field", "RedLeaf returned an invalid transcript preview length");
            if (!CurrentEpoch()) throw new TranscriptEpochChangedException();

            ctx.Response.StatusCode = (int)upstream.StatusCode;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            ctx.Response.ContentLength = length;
            ctx.Response.Headers.AcceptRanges = "bytes";
            if (upstream.Content.Headers.ContentRange is { } contentRange)
                ctx.Response.Headers.ContentRange = contentRange.ToString();
            if (upstream.Headers.ETag is { } etag)
                ctx.Response.Headers.ETag = etag.ToString();

            if (download)
            {
                ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"tool-{name}-{recordId}.txt\"";
                await CopyTranscriptDownloadAsync(ctx, stream, buffer, length, CurrentEpoch, ct);
            }
            else
            {
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, (int)length), ct);
            }
            return Results.Empty;
        }
        catch (Exception) when (ctx.Response.HasStarted)
        {
            ctx.Abort();
            return Results.Empty;
        }
        catch (TranscriptEpochChangedException ex)
        {
            ResetTranscriptFieldResponse(ctx.Response);
            return Error(409, "transcript_cursor_stale", ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            return Error(404, "not_found", ex.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            ResetTranscriptFieldResponse(ctx.Response);
            return Error(502, "invalid_transcript_field", "RedLeaf returned invalid transcript field data");
        }
        catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            ResetTranscriptFieldResponse(ctx.Response);
            return Error(503, "redleaf_unavailable", "RedLeaf transcript field is unavailable");
        }
        finally
        {
            TranscriptFieldSlots.Release();
        }
    }

    private static void ResetTranscriptFieldResponse(HttpResponse response)
    {
        response.ContentType = null;
        response.ContentLength = null;
        response.Headers.Remove("Content-Range");
        response.Headers.Remove("Content-Disposition");
        response.Headers.Remove("Accept-Ranges");
        response.Headers.Remove("ETag");
    }

    private static bool TryTranscriptRange(string header, out RangeItemHeaderValue? range)
    {
        range = null;
        if (!RangeHeaderValue.TryParse(header, out var parsed)
            || !parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            || parsed.Ranges.Count != 1)
            return false;
        var item = parsed.Ranges.Single();
        if (item.From is not { } from || item.To is not { } to || to - from >= MaxTranscriptPreviewBytes)
            return false;
        range = item;
        return true;
    }

    private static bool TryTranscriptFieldLength(HttpResponseMessage response, RangeItemHeaderValue? requested, out long length)
    {
        var headers = response.Content.Headers;
        length = headers.ContentLength ?? -1;
        if (requested is null)
            return response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null && length >= 0;

        if (response.StatusCode != HttpStatusCode.PartialContent
            || headers.ContentRange is not { Unit: "bytes", From: { } from, To: { } to, Length: { } total }
            || from != requested.From || from >= total || to != Math.Min(requested.To!.Value, total - 1))
            return false;
        var rangeLength = to - from + 1;
        if (length >= 0 && length != rangeLength) return false;
        length = rangeLength;
        return true;
    }

    private static async Task CopyTranscriptDownloadAsync(HttpContext ctx, Stream stream, byte[] buffer,
        long remaining, Func<bool> currentEpoch, CancellationToken ct)
    {
        var lastEpochCheck = Stopwatch.GetTimestamp();
        var extraByte = new byte[1];
        if (remaining == 0)
            await RequireDownloadEndAsync(stream, extraByte, ct);
        while (remaining > 0)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (count == 0) throw new EndOfStreamException("Incomplete transcript download");
            remaining -= count;
            if (remaining == 0)
                await RequireDownloadEndAsync(stream, extraByte, ct);
            if (remaining == 0 || Stopwatch.GetElapsedTime(lastEpochCheck) >= TimeSpan.FromMilliseconds(250))
            {
                if (!currentEpoch()) throw new TranscriptEpochChangedException();
                lastEpochCheck = Stopwatch.GetTimestamp();
            }
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    private static async Task RequireDownloadEndAsync(Stream stream, byte[] extraByte, CancellationToken ct)
    {
        if (await stream.ReadAsync(extraByte, ct) != 0)
            throw new InvalidDataException("Transcript download exceeds its declared length");
    }
}
