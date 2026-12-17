using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Plugin.LocalWsl;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.TtsLocal;

public class TtsLocalProvider : IPluginProvider, ICustomEndpointProvider, IServiceProxyClient, ILiveSpeechSynthesis
{
    private readonly LocalWslProvider _inner;
    private readonly ProviderConfig _config;
    private readonly string _capabilitySlug;
    private readonly string _voicesBasePath;
    private readonly Action<string> _log;

    private static readonly string[] BuiltinVoices = ["Serena", "Aiden", "Ryan", "Vivian"];

    public TtsLocalProvider(ProviderConfig config, string capabilitySlug, Action<string> log,
        IExecutionHost? host = null)
    {
        _config = config;
        _capabilitySlug = capabilitySlug;
        _log = log;
        Host = host ?? LocalExecutionHost.Shared;
        _inner = new LocalWslProvider(config, capabilitySlug, log, Host);
        _voicesBasePath = config.VoicesBasePath ?? "";
        _nodeVoices = config.Extra?.GetValueOrDefault("NodeVoices") is true;
    }

    /// <summary>
    /// A node's runtime (transfer ownership, slice 1b): its custom voices stay in its owner's folder on that machine. The
    /// node lists them (<c>GET /leaf-node/voices</c>) and loads one by name (<c>POST /leaf-node/voice</c>); this server
    /// never sees or names a path.
    /// </summary>
    private readonly bool _nodeVoices;
    private IReadOnlyList<string> _nodeCustomVoices = [];
    private DateTimeOffset _nodeVoicesReadAt = DateTimeOffset.MinValue;
    private int _nodeVoicesReading;
    private static readonly TimeSpan NodeVoicesFresh = TimeSpan.FromSeconds(30);

    /// <summary>The host the backend and its voice files are on.</summary>
    private IExecutionHost Host { get; }

    public HttpClient ProxyClient => _inner.ProxyClient;

    // IBackendProvider delegation
    public string Name => "TTS Local";
    public string CapabilitySlug => _capabilitySlug;
    public Task<bool> StartAsync(CancellationToken ct = default) => _inner.StartAsync(ct);
    public Task StopAsync(CancellationToken ct = default) => _inner.StopAsync(ct);
    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default) => _inner.GetStatusAsync(ct);
    public string? GetProxyTargetUrl() => _inner.GetProxyTargetUrl();
    public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default) => Task.FromResult<JobResult?>(null);
    public TimeSpan HealthCheckInterval => _inner.HealthCheckInterval;
    public int? ProcessId => _inner.ProcessId;
    public string? StatusDetail => _inner.StatusDetail;
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    // IPluginProvider properties
    public static string ProviderTypeName => "TtsLocal";
    public string DisplayName => "TTS Local (Qwen3-TTS)";
    public string ProviderType => "TtsLocal";
    public bool IsProxy => true;
    public string ProxyGeneratePath => "/synthesize/wav";
    public bool LiveSpeechConfigured => true;
    public bool SupportsProgress => false;

    public async Task<HttpResponseMessage> OpenLiveSpeechAsync(
        IReadOnlyDictionary<string, object?> parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (GetProxyTargetUrl() is not { } baseUrl)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var body = TransformParameters(new Dictionary<string, object?>(parameters));
        var error = await PrepareAsync(body, baseUrl, ct);
        ct.ThrowIfCancellationRequested();
        if (error is not null)
            return new HttpResponseMessage(HttpStatusCode.BadGateway);

        // The live reader consumes mono 24 kHz s16le samples, without the worker's adaptive framing.
        body["adaptive_buffer"] = false;
        var response = await RequestSpeechAsync(baseUrl, "/synthesize/stream", body, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            response.Dispose();
            return await RequestSpeechAsync(baseUrl, ProxyGeneratePath, body, ct);
        }

        if (response.IsSuccessStatusCode)
        {
            if (response.Content.Headers.ContentType?.MediaType != "audio/pcm")
            {
                response.Dispose();
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/pcm; rate=24000");
        }
        return response;
    }
    private async Task<HttpResponseMessage> RequestSpeechAsync(string baseUrl, string path,
        Dictionary<string, object?> body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path)
        {
            Content = JsonContent.Create(body)
        };
        return await ProxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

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
            Required = false,
            Default = "Serena",
            Description = "Voice name",
            Enum = GetVoiceNames()
        },
        ["language"] = new ParameterSchema
        {
            Type = "string",
            Required = false,
            Default = "English",
            Description = "Language for synthesis",
            Enum = ["English", "Chinese", "French", "Japanese", "Korean"]
        },
        ["emotion"] = new ParameterSchema
        {
            Type = "string",
            Required = false,
            Default = "neutral",
            Description = "Emotional tone",
            Enum = ["neutral", "excited", "happy", "sad", "angry", "sarcastic", "curious", "confident"]
        },
        ["instruct"] = new ParameterSchema
        {
            Type = "string",
            Required = false,
            Description = "Free-form instruction for voice style"
        },
        ["speed"] = new ParameterSchema
        {
            Type = "number",
            Required = false,
            Default = 1.0,
            Description = "Playback speed multiplier",
            Min = 0.5,
            Max = 2.0
        },
        ["stream"] = new ParameterSchema
        {
            Type = "boolean",
            Required = false,
            Default = false,
            Description = "Stream audio chunks as they are generated"
        }
    };

    public ReturnSchema OutputSchema => new()
    {
        ContentType = "audio/wav",
        Streaming = false,
        MediaCategory = "audio",
        OutputEndpoint = "/tts/jobs/{id}/output"
    };

    // ICustomEndpointProvider
    public void MapCustomEndpoints(WebApplication app)
    {
        app.MapGet("/tts/voices", () =>
        {
            var builtin = new[] { "Serena", "Aiden", "Ryan", "Vivian" };
            var custom = GetVoiceNames().Skip(builtin.Length).ToList();
            return Results.Json(new { builtin, custom });
        });
    }

    public IReadOnlyList<EndpointManifest> GetCustomEndpointManifests() =>
    [
        new EndpointManifest
        {
            Method = "GET",
            Path = "/tts/voices",
            Description = "List available TTS voices (built-in and custom)"
        }
    ];

    private List<string> GetVoiceNames()
    {
        var voices = new List<string> { "Serena", "Aiden", "Ryan", "Vivian" };
        if (_nodeVoices)
        {
            if (DateTimeOffset.UtcNow - _nodeVoicesReadAt > NodeVoicesFresh) _ = ReadNodeVoicesAsync(CancellationToken.None);
            voices.AddRange(_nodeCustomVoices.Where(name => !voices.Contains(name, StringComparer.OrdinalIgnoreCase)));
            return voices;
        }
        if (!string.IsNullOrEmpty(_voicesBasePath) && Host.Files.DirectoryExists(Host.Path(_voicesBasePath)))
        {
            foreach (var dir in Host.Files.EnumerateDirectories(Host.Path(_voicesBasePath), "*", SearchOption.TopDirectoryOnly))
            {
                var safetensorsPath = Host.PathRules.Combine(dir.Value, "model", "checkpoint", "model.safetensors");
                if (Host.Files.FileExists(Host.Path(safetensorsPath)))
                    voices.Add(Path.GetFileName(dir.Value));
            }
        }
        return voices;
    }

    /// <summary>The node's custom voices, kept for the parameter list (read at most every 30 s, one read at a time).</summary>
    internal async Task<IReadOnlyList<string>> ReadNodeVoicesAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _nodeVoicesReading, 1) == 1) return _nodeCustomVoices;
        try
        {
            if (GetProxyTargetUrl() is not { } baseUrl) return _nodeCustomVoices;
            using var http = _inner.CreateServiceClient(TimeSpan.FromSeconds(10));
            http.BaseAddress = new Uri(baseUrl);
            using var response = await http.GetAsync("/leaf-node/voices", ct);
            if (!response.IsSuccessStatusCode) return _nodeCustomVoices;
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (answer.TryGetProperty("custom", out var custom) && custom.ValueKind == JsonValueKind.Array)
            {
                _nodeCustomVoices = custom.EnumerateArray()
                    .Where(name => name.ValueKind == JsonValueKind.String)
                    .Select(name => name.GetString()!)
                    .Where(name => name.Length is > 0 and <= 64)
                    .Take(256)
                    .ToList();
                _nodeVoicesReadAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
                                          or InvalidOperationException or NotSupportedException)
        {
            // An older node, or one that is not reachable now: the built-in voices only.
        }
        finally
        {
            Interlocked.Exchange(ref _nodeVoicesReading, 0);
        }
        return _nodeCustomVoices;
    }

    public Dictionary<string, object?> TransformParameters(Dictionary<string, object?> parameters)
    {
        // Backend expects 'speaker' not 'voice'
        if (parameters.TryGetValue("voice", out var voice))
        {
            parameters["speaker"] = voice;
            parameters.Remove("voice");
        }
        return parameters;
    }

    public async Task<string?> PrepareAsync(Dictionary<string, object?> body, string proxyUrl, CancellationToken ct)
    {
        var speaker = body.GetValueOrDefault("speaker")?.ToString();
        if (string.IsNullOrEmpty(speaker)) return null;

        // An attached node's owner starts its service with the checkpoint already loaded, unless the node chooses voices.
        if (_config.Extra?.GetValueOrDefault("AttachedNodeRuntime") is true && !_nodeVoices) return null;

        using var http = _inner.CreateServiceClient(TimeSpan.FromSeconds(10));
        http.BaseAddress = new Uri(proxyUrl);

        try
        {
            var infoResp = await http.GetAsync("/model/info", ct);
            if (!infoResp.IsSuccessStatusCode) return null;

            var info = await infoResp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (info.TryGetProperty("speakers", out var speakersEl) && speakersEl.ValueKind == JsonValueKind.Array)
            {
                var loaded = speakersEl.EnumerateArray().Select(s => s.GetString()).ToList();
                if (loaded.Contains(speaker, StringComparer.OrdinalIgnoreCase))
                    return null;
            }
        }
        catch
        {
            return null;
        }

        if (_nodeVoices)
        {
            // The node resolves the voice to its own checkpoint (its owner's voices folder, or its model).
            try
            {
                using var choose = _inner.CreateServiceClient(TimeSpan.FromSeconds(120));
                choose.BaseAddress = new Uri(proxyUrl);
                using var chosen = await choose.PostAsJsonAsync("/leaf-node/voice", new { voice = speaker }, ct);
                if (chosen.IsSuccessStatusCode)
                {
                    _log($"[tts] Model switched to '{speaker}' on the node");
                    return null;
                }
                return $"Failed to load voice '{speaker}' on the node ({(int)chosen.StatusCode}).";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return $"Model reload on the node failed: {ex.Message}";
            }
        }

        string checkpointPath;
        if (BuiltinVoices.Contains(speaker, StringComparer.OrdinalIgnoreCase))
        {
            checkpointPath = _config.Model ?? "";
        }
        else
        {
            var windowsPath = Host.Path(Host.PathRules.Combine(_voicesBasePath, speaker, "model", "checkpoint"));
            checkpointPath = ConvertToWslPath(windowsPath.Value);
        }

        if (string.IsNullOrEmpty(checkpointPath))
            return $"Cannot determine checkpoint path for voice '{speaker}'";

        _log($"[tts] Switching model for voice '{speaker}': {checkpointPath}");

        try
        {
            using var reloadHttp = _inner.CreateServiceClient(TimeSpan.FromSeconds(120));
            reloadHttp.BaseAddress = new Uri(proxyUrl);
            var reloadResp = await reloadHttp.PostAsJsonAsync("/model/reload",
                new { checkpoint_path = checkpointPath }, ct);

            if (!reloadResp.IsSuccessStatusCode)
            {
                var error = await reloadResp.Content.ReadAsStringAsync(ct);
                return $"Failed to load voice '{speaker}': {error}";
            }

            _log($"[tts] Model switched to '{speaker}'");
            return null;
        }
        catch (Exception ex)
        {
            return $"Model reload failed: {ex.Message}";
        }
    }

    private static string ConvertToWslPath(string windowsPath)
    {
        var path = windowsPath.Replace("\\", "/");
        if (path.Length >= 2 && path[1] == ':')
            path = $"/mnt/{char.ToLower(path[0])}/{path[2..].TrimStart('/')}";
        return path;
    }
}
