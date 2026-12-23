using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.TtsElevenLabs;

public partial class TtsElevenLabsProvider
{
    private const string SoundEffectsPath = "/tts/elevenlabs/sound-effects";
    private const string SoundEffectsModel = "eleven_text_to_sound_v3";
    private static readonly Uri SoundEffectsUri = new(
        "https://api.elevenlabs.io/v1/sound-generation?output_format=mp3_44100_128");

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SoundEffect(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("duration_seconds")] double Duration,
        [property: JsonPropertyName("loop")] bool Loop = false,
        [property: JsonPropertyName("prompt_influence")] double Influence = 0.35,
        [property: JsonPropertyName("model_id")] string Model = SoundEffectsModel);

    internal async Task GenerateSoundEffectAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        ctx.Response.Headers.CacheControl = "no-store";
        Task Fail(int status, string error, string outcome = "not_sent")
        {
            ctx.Response.StatusCode = status;
            return ctx.Response.WriteAsJsonAsync(new { error, outcome }, ct);
        }

        try
        {
            var subject = ctx.User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(subject) || subject is "local-user" or "system" || subject.StartsWith("service:")
                || ctx.User.Identity?.IsAuthenticated != true || ctx.User.Identity.AuthenticationType == "LocalDefault"
                || !ExecutionJobProvenance.TryResolve(ctx, SoundEffectsPath, out var provenance)
                || provenance?.OnBehalfOf.Kind != "user")
            {
                await Fail(403, "signed_user_execution_required");
                return;
            }
        }
        catch (JobProvenanceValidationException)
        {
            await Fail(400, "invalid_execution_identity");
            return;
        }

        if (!ctx.Request.HasJsonContentType())
        {
            await Fail(415, "json_required");
            return;
        }

        // Bound chunked requests too. No caller-supplied URL, credential or other provider options.
        const int limit = 8192;
        var body = new byte[limit + 1];
        var size = ctx.Request.ContentLength > limit ? body.Length
            : await ctx.Request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
        if (size > limit)
        {
            await Fail(413, "request_too_large");
            return;
        }
        SoundEffect? effect;
        try
        {
            effect = JsonSerializer.Deserialize<SoundEffect>(body.AsSpan(0, size));
        }
        catch (JsonException)
        {
            effect = null;
        }
        if (effect is null || string.IsNullOrWhiteSpace(effect.Text) || effect.Text.Length > 450
            || effect.Duration is < 0.5 or > 30 || effect.Influence is < 0 or > 1 || effect.Model != SoundEffectsModel)
        {
            await Fail(400, "invalid_sound_effect");
            return;
        }

        var key = ProviderKeyBindings.Release(_config, SoundEffectsUri);
        if (string.IsNullOrWhiteSpace(key))
        {
            if (string.IsNullOrWhiteSpace(_apiKey)) await Fail(503, "provider_key_missing");
            else await Fail(409, "provider_key_unbound");
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, SoundEffectsUri) { Content = JsonContent.Create(effect) };
        request.Headers.Add("xi-api-key", key);
        request.Headers.Accept.ParseAdd("audio/mpeg");
        // A lost response may already have cost credits. Submit once, never follow a redirect,
        // and keep the timeout active for the body as well as the response headers.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        byte[] audio;
        int count;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await _liveHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 400 and < 500 and not 408)
            {
                var code = await RejectionCodeAsync(response, deadline.Token);
                await Fail(status, code, "rejected");
                return;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType
                is not ("audio/mpeg" or "audio/mp3" or "application/octet-stream"))
            {
                await Fail(502, "provider_response_uncertain", "unknown");
                return;
            }
            // Even 30 seconds at 128 kbit/s is under 0.5 MB. Allow headroom for MP3 tags.
            audio = new byte[1024 * 1024];
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            count = await stream.ReadAtLeastAsync(audio, audio.Length, false, deadline.Token);
            if (count < 4 || count == audio.Length || (response.Content.Headers.ContentLength is long n && n != count)
                || !(audio.AsSpan().StartsWith("ID3"u8) || (audio[0] == 0xff && (audio[1] & 0xe0) == 0xe0)))
            {
                await Fail(502, "invalid_provider_audio", "unknown");
                return;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Fail(504, "provider_timeout", "unknown");
            return;
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            await Fail(502, "provider_connection_lost", "unknown");
            return;
        }

        ctx.Response.ContentType = "audio/mpeg";
        ctx.Response.ContentLength = count;
        await ctx.Response.Body.WriteAsync(audio.AsMemory(0, count), ct);
    }

    // Preserve useful account diagnostics without returning upstream messages, prompts or headers.
    private static async Task<string> RejectionCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var data = new byte[8192];
        var stream = await response.Content.ReadAsStreamAsync(ct);
        var count = await stream.ReadAtLeastAsync(data, data.Length, false, ct);
        try
        {
            using var json = JsonDocument.Parse(data.AsMemory(0, count));
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object
                && (detail.TryGetProperty("code", out var code) || detail.TryGetProperty("status", out code))
                && code.ValueKind == JsonValueKind.String
                && code.GetString() is "insufficient_permissions" or "missing_permissions" or "subscription_required"
                    or "insufficient_credits" or "quota_exceeded" or "invalid_api_key" or "missing_api_key"
                    or "rate_limit_exceeded" or "concurrent_limit_exceeded" or "system_busy" or "invalid_parameters")
                return code.GetString()!;
        }
        catch (JsonException) { }
        return "provider_rejected";
    }
}
