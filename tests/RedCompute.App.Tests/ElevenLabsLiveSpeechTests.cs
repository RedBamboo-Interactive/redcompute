using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.TtsElevenLabs;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ElevenLabsLiveSpeechTests
{
    [Theory]
    [InlineData("audio/pcm", HttpStatusCode.OK)]
    [InlineData("application/octet-stream", HttpStatusCode.OK)]
    [InlineData("audio/mpeg", HttpStatusCode.BadGateway)]
    public async Task Request_uses_bound_key_and_live_PCM_contract(string type, HttpStatusCode status)
    {
        var handler = new LiveSpeechHandler(type);
        await using var provider = new TtsElevenLabsProvider(Config("https://api.elevenlabs.io:443"), "tts", _ => { }, new HttpClient(handler));
        Assert.True(provider.LiveSpeechConfigured);
        using var response = await provider.OpenLiveSpeechAsync(new Dictionary<string, object?>
        {
            ["text"] = "Fixture speech.",
            ["emotion"] = "happy",
            ["voice"] = "FixtureVoice",
        }, default);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("/v1/text-to-speech/FixtureVoice/stream?output_format=pcm_24000", handler.Path);
        Assert.Equal("eleven_flash_v2_5", handler.Model);
        if (response.IsSuccessStatusCode)
        {
            Assert.Equal("audio/pcm; rate=24000", response.Content.Headers.ContentType!.ToString());
            Assert.Equal(new byte[] { 1, 0, 2, 0 }, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal("audio/mpeg", provider.OutputSchema.ContentType);
    }

    [Theory]
    [InlineData("happy", "[happy] Fixture speech.")]
    [InlineData("chuckles", "[chuckles] Fixture speech.")]
    [InlineData("clearsthroat", "[clears throat] Fixture speech.")]
    [InlineData("neutral", "Fixture speech.")]
    [InlineData("unknown", "Fixture speech.")]
    public async Task Configured_tag_capable_model_gets_only_supported_delivery_hints(string cue, string expectedText)
    {
        var handler = new LiveSpeechHandler("audio/pcm", expectedText);
        var config = Config("https://api.elevenlabs.io:443");
        config.Extra = new() { ["liveModel"] = "eleven_v4_turbo" };
        await using var provider = new TtsElevenLabsProvider(config, "tts", _ => { }, new HttpClient(handler));
        using var response = await provider.OpenLiveSpeechAsync(new Dictionary<string, object?>
        {
            ["voice"] = "FixtureVoice",
            ["text"] = "Fixture speech.",
            ["emotion"] = cue,
        }, default);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("eleven_v4_turbo", handler.Model);
    }

    [Theory]
    [InlineData("eleven_v3", "Oh, okay.", "Oh, [sighs] okay.", "Oh, [sighs] okay.")]
    [InlineData("eleven_v4_turbo", "…", "[laughs]", "[laughs] …")] // a tag alone answers 400 input_text_empty
    [InlineData("eleven_flash_v2_5", "Oh, okay.", "Oh, [sighs] okay.", "Oh, okay.")]
    [InlineData("eleven_flash_v2_5", "…", "[laughs]", null)]
    public async Task Inline_cues_reach_only_a_model_that_performs_them_and_never_beside_an_emotion(
        string model, string text, string expressive, string? expected)
    {
        var handler = new LiveSpeechHandler("audio/pcm", expected ?? "");
        var config = Config("https://api.elevenlabs.io:443");
        config.Extra = new() { ["liveModel"] = model };
        await using var provider = new TtsElevenLabsProvider(config, "tts", _ => { }, new HttpClient(handler));
        using var response = await provider.OpenLiveSpeechAsync(new Dictionary<string, object?>
        {
            ["voice"] = "FixtureVoice",
            ["text"] = text,
            ["expressiveText"] = expressive,
            ["emotion"] = "happy",
        }, default);
        Assert.Equal(expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected is null ? null : model, handler.Model); // a sound alone is not sent to a model that would read it
    }

    [Fact]
    public async Task Binding_mismatch_blocks_outbound_request()
    {
        var handler = new LiveSpeechHandler("audio/pcm");
        await using var provider = new TtsElevenLabsProvider(Config("https://elsewhere.invalid:443"), "tts", _ => { }, new HttpClient(handler));
        Assert.False(provider.LiveSpeechConfigured);
        using var result = await provider.OpenLiveSpeechAsync(new Dictionary<string, object?> { ["voice"] = "Voice", ["text"] = "Fixture." }, default);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Null(handler.Path);
    }

    private static ProviderConfig Config(string destination) => new()
    {
        Type = "TtsElevenLabs",
        ApiKey = "fixture-key",
        KeyBinding = new ProviderKeyBinding("fixture-key", destination),
    };

    private sealed class LiveSpeechHandler(string contentType, string expectedText = "Fixture speech.") : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public string? Model { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.elevenlabs.io", request.RequestUri!.Host);
            Assert.Equal("fixture-key", Assert.Single(request.Headers.GetValues("xi-api-key")));
            Path = request.RequestUri.PathAndQuery;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(expectedText, body.RootElement.GetProperty("text").GetString());
            Model = body.RootElement.GetProperty("model_id").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 0, 2, 0]) { Headers = { ContentType = MediaTypeHeaderValue.Parse(contentType) } },
            };
        }
    }
}
