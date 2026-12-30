using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.TtsElevenLabs;

public partial class TtsElevenLabsProvider : IPluginProvider, ICustomEndpointProvider, ILiveSpeechSynthesis
{
    private readonly ProviderConfig _config;
    private readonly string _capabilitySlug;
    private readonly Action<string> _log;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _liveModel;
    private readonly HttpClient _http;
    private readonly HttpClient _liveHttp;

    public TtsElevenLabsProvider(ProviderConfig config, string capabilitySlug, Action<string> log)
        : this(config, capabilitySlug, log, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        })
    {
    }

    internal TtsElevenLabsProvider(ProviderConfig config, string capabilitySlug, Action<string> log, HttpClient liveHttp)
    {
        _liveHttp = liveHttp;
        _config = config;
        _capabilitySlug = capabilitySlug;
        _log = log;
        _apiKey = config.ApiKey ?? "";
        _model = config.Model ?? ProviderHelpers.GetExtra(config, "model", "eleven_v3");
        _liveModel = ProviderHelpers.GetExtra(config, "liveModel", "eleven_flash_v2_5");
        // xi-api-key is attached per request, and only for the URL RedLeaf bound it to.
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    }

    // IBackendProvider
    public string Name => "TTS ElevenLabs";
    public string CapabilitySlug => _capabilitySlug;
    public TimeSpan HealthCheckInterval => TimeSpan.FromMinutes(5);
    public int? ProcessId => null;

    public Task<bool> StartAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default) =>
        Task.FromResult(string.IsNullOrWhiteSpace(_apiKey) ? BackendStatus.Stopped : BackendStatus.Running);

    public string? GetProxyTargetUrl() => null;

    public bool LiveSpeechConfigured => !string.IsNullOrWhiteSpace(
        ProviderKeyBindings.Release(_config, new Uri("https://api.elevenlabs.io/v1/text-to-speech")));

    public async Task<HttpResponseMessage> OpenLiveSpeechAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken ct)
    {
        var voice = parameters.GetValueOrDefault("voice")?.ToString();
        var text = parameters.GetValueOrDefault("text")?.ToString();
        if (string.IsNullOrWhiteSpace(text) || !VoiceId.IsValid(voice))
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);

        // The sentence with its inline cues, when it has any. "text" is then the words alone.
        var expressive = parameters.GetValueOrDefault("expressiveText") as string;
        bool performsTags = _liveModel is "eleven_v3" or "eleven_v4" or "eleven_v4_turbo";
        if (!string.IsNullOrWhiteSpace(expressive) && !performsTags && !text.Any(char.IsLetterOrDigit))
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest); // only a sound, which this model can not make

        var target = new Uri($"https://api.elevenlabs.io/v1/text-to-speech/{Uri.EscapeDataString(voice!)}/stream?output_format=pcm_24000");
        var key = ProviderKeyBindings.Release(_config, target);
        if (string.IsNullOrWhiteSpace(key)) return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);

        // Only models with audio-tag support receive delivery cues. Flash still gets plain speech.
        var emotion = parameters.GetValueOrDefault("emotion")?.ToString();
        // The agent placed its own cues. ElevenLabs refuses a text with nothing left once its tags are removed
        // (400 input_text_empty), so a sound alone keeps the wordless text it came with.
        if (performsTags && !string.IsNullOrWhiteSpace(expressive))
            text = text.Any(char.IsLetterOrDigit) ? expressive : $"{expressive} {text}";
        else if (performsTags)
        {
            var tag = emotion is "excited" or "happy" or "sad" or "angry" or "sarcastic" or "curious" or "confident"
                ? emotion
                : Enum.TryParse<VoiceEmotion>(emotion, ignoreCase: true, out var cue) ? cue.ReactionTag() : null;
            if (tag is not null) text = $"[{tag}] {text}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = JsonContent.Create(new { text, model_id = _liveModel }),
        };
        request.Headers.Add("xi-api-key", key);
        var response = await _liveHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode)
        {
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not ("audio/pcm" or "audio/raw" or "application/octet-stream"))
            {
                response.Dispose();
                return new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway);
            }
            response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("audio/pcm; rate=24000");
        }
        return response;
    }

    public async Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default)
    {
        var p = request.Parameters;

        var text = ProviderHelpers.GetParam<string>(p, "text");
        if (string.IsNullOrWhiteSpace(text))
            return new JobResult { Success = false, ErrorMessage = "text is required" };

        var voiceId = ProviderHelpers.GetParam<string>(p, "voice");
        if (string.IsNullOrWhiteSpace(voiceId))
            return new JobResult { Success = false, ErrorMessage = "voice is required" };

        var stability = ProviderHelpers.GetParam<double?>(p, "stability") ?? 0.5;
        var similarityBoost = ProviderHelpers.GetParam<double?>(p, "similarity_boost") ?? 0.75;
        var style = ProviderHelpers.GetParam<double?>(p, "style") ?? 0.5;
        var speed = ProviderHelpers.GetParam<double?>(p, "speed") ?? 1.0;
        var language = ProviderHelpers.GetParam<string>(p, "language");

        var bodyObj = new Dictionary<string, object>
        {
            ["text"] = text,
            ["model_id"] = _model,
            ["voice_settings"] = new Dictionary<string, object>
            {
                ["stability"] = stability,
                ["similarity_boost"] = similarityBoost,
                ["style"] = style,
                ["use_speaker_boost"] = true,
                ["speed"] = speed
            },
            ["apply_text_normalization"] = "auto"
        };
        if (!string.IsNullOrEmpty(language))
            bodyObj["language_code"] = language;

        var json = JsonSerializer.Serialize(bodyObj);
        var requestMsg = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}");
        requestMsg.Headers.Add("Accept", "audio/mpeg");
        requestMsg.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var apiKey = ProviderKeyBindings.Release(_config, requestMsg.RequestUri!);
        if (apiKey is null)
            return new JobResult { Success = false, ErrorMessage = ProviderKeyBindings.MismatchMessage };
        requestMsg.Headers.Add("xi-api-key", apiKey);

        _log($"[tts-elevenlabs] Synthesizing {text.Length} chars with voice {voiceId}");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(requestMsg, ct);
        }
        catch (Exception ex)
        {
            return new JobResult { Success = false, ErrorMessage = $"HTTP error: {ex.Message}" };
        }

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            return new JobResult { Success = false, ErrorMessage = $"ElevenLabs API error {(int)response.StatusCode}: {error}" };
        }

        var audioStream = await response.Content.ReadAsStreamAsync(ct);
        return new JobResult
        {
            Success = true,
            OutputStream = audioStream,
            ContentType = "audio/mpeg"
        };
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        _liveHttp.Dispose();
        return ValueTask.CompletedTask;
    }

    // IPluginProvider
    public static string ProviderTypeName => "TtsElevenLabs";
    public string DisplayName => "TTS ElevenLabs";
    public string ProviderType => "TtsElevenLabs";
    public bool IsProxy => false;
    public bool SupportsProgress => false;
    public bool SupportsRerun => true;

    public Dictionary<string, ParameterSchema> InputParameters => new()
    {
        ["text"] = new ParameterSchema
        {
            Type = "string",
            Required = true,
            Description = "Text to synthesize"
        },
        ["voice"] = new ParameterSchema
        {
            Type = "string",
            Required = true,
            Description = "ElevenLabs voice ID"
        },
        ["stability"] = new ParameterSchema
        {
            Type = "number",
            Required = false,
            Default = 0.5,
            Description = "Voice stability (0-1)",
            Min = 0,
            Max = 1
        },
        ["similarity_boost"] = new ParameterSchema
        {
            Type = "number",
            Required = false,
            Default = 0.75,
            Description = "Voice similarity boost (0-1)",
            Min = 0,
            Max = 1
        },
        ["style"] = new ParameterSchema
        {
            Type = "number",
            Required = false,
            Default = 0.5,
            Description = "Style exaggeration (0-1)",
            Min = 0,
            Max = 1
        },
        ["speed"] = new ParameterSchema
        {
            Type = "number",
            Required = false,
            Default = 1.0,
            Description = "Speaking speed multiplier (0.25-4.0)",
            Min = 0.25,
            Max = 4.0
        },
        ["language"] = new ParameterSchema
        {
            Type = "string",
            Required = false,
            Description = "Language code for multilingual models (e.g. en, fr, de)"
        }
    };

    public ReturnSchema OutputSchema => new()
    {
        ContentType = "audio/mpeg",
        Streaming = false,
        MediaCategory = "audio",
        OutputEndpoint = "/tts/jobs/{id}/output"
    };

    // ICustomEndpointProvider
    public void MapCustomEndpoints(WebApplication app)
    {
        app.MapPost(SoundEffectsPath, GenerateSoundEffectAsync);

        app.MapGet("/tts/elevenlabs/voices", async (HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(_apiKey))
            {
                ctx.Response.StatusCode = 503;
                await ctx.Response.WriteAsJsonAsync(new { error = "ElevenLabs API key not configured" });
                return;
            }

            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
                var apiKey = ProviderKeyBindings.Release(_config, req.RequestUri!);
                if (apiKey is null)
                {
                    ctx.Response.StatusCode = 409;
                    await ctx.Response.WriteAsJsonAsync(new { error = ProviderKeyBindings.MismatchMessage });
                    return;
                }
                req.Headers.Add("xi-api-key", apiKey);
                var resp = await _http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    ctx.Response.StatusCode = (int)resp.StatusCode;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Failed to fetch voices from ElevenLabs" });
                    return;
                }

                var data = await resp.Content.ReadFromJsonAsync<JsonElement>();
                var voices = data.TryGetProperty("voices", out var voicesEl)
                    ? voicesEl.EnumerateArray()
                        .Select(v => new
                        {
                            id = v.TryGetProperty("voice_id", out var id) ? id.GetString() : null,
                            name = v.TryGetProperty("name", out var name) ? name.GetString() : null,
                            category = v.TryGetProperty("category", out var cat) ? cat.GetString() : null
                        })
                        .ToList()
                    : [];

                await ctx.Response.WriteAsJsonAsync(new { voices });
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        });
    }

    public IReadOnlyList<EndpointManifest> GetCustomEndpointManifests() =>
    [
        new EndpointManifest
        {
            Method = "GET",
            Path = "/tts/elevenlabs/voices",
            Description = "List available ElevenLabs voices"
        },
        new EndpointManifest
        {
            Method = "POST",
            Path = SoundEffectsPath,
            Description = "Generate one ElevenLabs sound effect with a signed user execution. Never retry an unknown outcome.",
            RequestBody = new
            {
                text = "Required prompt, 1 to 450 characters",
                duration_seconds = "Required number, 0.5 to 30",
                loop = "Optional boolean, default false",
                prompt_influence = "Optional number, 0 to 1, default 0.35",
                model_id = SoundEffectsModel,
            },
            Response = new { success = "audio/mpeg", failure = "JSON error and outcome (not_sent, rejected or unknown)" }
        }
    ];
}
