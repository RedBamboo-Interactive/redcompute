using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.TtsElevenLabs;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ElevenLabsSoundEffectTests
{
    private const string Path = "/tts/elevenlabs/sound-effects";
    private const string Origin = "https://api.elevenlabs.io:443";
    private const string Valid = """{"text":"Thunder","duration_seconds":4}""";
    private static readonly byte[] Audio = "ID3fixture"u8.ToArray();

    [Fact]
    public async Task Mapped_operation_forwards_only_the_recipe_and_bound_key()
    {
        const string recipe = """
            {"text":"Rustling leaves","duration_seconds":30,"loop":true,"prompt_influence":0.6,"model_id":"eleven_text_to_sound_v3"}
            """;
        var handler = new Handler(() => Mp3(Audio));
        await using var provider = Provider(handler);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        provider.MapCustomEndpoints(app);
        Assert.Contains(provider.GetCustomEndpointManifests(), entry => entry.Path == Path && entry.Method == "POST");
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == Path);
        Assert.Contains("POST", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        var ctx = Request(recipe);
        ctx.RequestServices = app.Services;
        ctx.Request.Headers.Authorization = "Bearer never-forward";
        ctx.Request.Headers["xi-api-key"] = "never-forward";
        await endpoint.RequestDelegate!(ctx);
        Assert.Equal(1, handler.Calls);
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(recipe).RootElement, handler.Body));
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal("audio/mpeg", ctx.Response.ContentType);
        Assert.Equal("no-store", ctx.Response.Headers.CacheControl);
        Assert.Equal(Audio, ((MemoryStream)ctx.Response.Body).ToArray());
    }

    [Theory]
    [InlineData("anonymous", 403)]
    [InlineData("local", 403)]
    [InlineData("ordinary", 403)]
    [InlineData("mixed", 400)]
    [InlineData("wrong-subject", 400)]
    public async Task Requires_verified_user_execution(string kind, int status)
    {
        var ctx = Request();
        switch (kind)
        {
            case "anonymous": ctx.User = new ClaimsPrincipal(); break;
            case "local": ctx.User = new ClaimsPrincipal(new ClaimsIdentity(ctx.User.Claims, "LocalDefault")); break;
            case "ordinary": ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1")], "Bearer")); break;
            case "mixed": ctx.Request.Headers["X-Compute-Provenance"] = "legacy"; break;
            case "wrong-subject":
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(ctx.User.Claims.Where(c => c.Type != "sub")
                    .Append(new Claim("sub", "user-2")), "Bearer"));
                break;
        }
        await AssertNotSent(ctx, status);
    }

    [Theory]
    [InlineData(null, 503)]
    [InlineData("", 409)]
    [InlineData("https://other.example:443", 409)]
    [InlineData("http://api.elevenlabs.io:80", 409)]
    [InlineData("https://api.elevenlabs.io:444", 409)]
    public Task Requires_live_destination_binding(string? origin, int status) => AssertNotSent(Request(), status, origin);

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"text":"thunder"}""")]
    [InlineData("""{"text":" ","duration_seconds":10}""")]
    [InlineData("""{"text":"rain","duration_seconds":0.49}""")]
    [InlineData("""{"text":"rain","duration_seconds":30.1}""")]
    [InlineData("""{"text":"rain","duration_seconds":8,"prompt_influence":1.1}""")]
    [InlineData("""{"text":"rain","duration_seconds":8,"loop":"false"}""")]
    [InlineData("""{"text":"rain","duration_seconds":8,"model_id":"other"}""")]
    [InlineData("""{"text":"rain","duration_seconds":8,"url":"https://other.example"}""")]
    [InlineData("""{"text":"rain","duration_seconds":8,"api_key":"never-forward"}""")]
    public Task Invalid_request_never_charges(string json) => AssertNotSent(Request(json), 400);

    [Fact]
    public async Task Limits_apply_without_a_content_length()
    {
        await AssertNotSent(Request(new string(' ', 8193)), 413);
        await AssertNotSent(Request(JsonSerializer.Serialize(new { text = new string('a', 451), duration_seconds = 1 })), 400);
        var ctx = Request();
        ctx.Request.ContentType = "text/plain";
        await AssertNotSent(ctx, 415);
    }

    [Theory]
    [InlineData(401, "missing_permissions", "missing_permissions")]
    [InlineData(403, "missing_permissions", "missing_permissions")]
    [InlineData(401, "invalid_api_key", "invalid_api_key")]
    [InlineData(401, "quota_exceeded", "quota_exceeded")]
    [InlineData(429, "rate_limit_exceeded", "rate_limit_exceeded")]
    [InlineData(403, "fixture-key", "provider_rejected")]
    [InlineData(403, "insufficient_permissions", "insufficient_permissions")]
    [InlineData(403, "subscription_required", "subscription_required")]
    [InlineData(402, "insufficient_credits", "insufficient_credits")]
    public async Task Rejection_exposes_only_allowlisted_codes(int status, string detail, string expected)
    {
        var handler = new Handler(() => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                detail = status == 401
                    ? (object)new { status = detail, message = "fixture-key" }
                    : new { code = detail, status = "legacy", message = "fixture-key" }
            }))
        });
        await using var provider = Provider(handler);
        var ctx = Request();
        await provider.GenerateSoundEffectAsync(ctx);
        Assert.Equal(1, handler.Calls);
        CheckError(ctx, status, "rejected", expected);
    }

    [Fact]
    public async Task Cancelled_before_submission_never_charges()
    {
        var ctx = Request();
        ctx.RequestAborted = new CancellationToken(canceled: true);
        var handler = new Handler(() => Mp3(Audio));
        await using var provider = Provider(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GenerateSoundEffectAsync(ctx));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("timeout", 504)]
    [InlineData("transport", 502)]
    [InlineData("redirect", 502)]
    [InlineData("server", 502)]
    [InlineData("content", 502)]
    [InlineData("oversize", 502)]
    [InlineData("empty", 502)]
    [InlineData("malformed", 502)]
    public async Task Uncertain_outcome_does_not_repeat_submission(string mode, int status)
    {
        var handler = new Handler(() => mode switch
        {
            "timeout" => throw new TaskCanceledException("fixture-key"),
            "transport" => throw new HttpRequestException("fixture-key"),
            "redirect" => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://other.example") } },
            "server" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "content" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture-key") },
            "oversize" => Mp3(new byte[1024 * 1024 + 1]),
            "empty" => Mp3([]),
            _ => Mp3("fixture-key"u8.ToArray())
        });
        await using var provider = Provider(handler);
        var ctx = Request();
        await provider.GenerateSoundEffectAsync(ctx);
        Assert.Equal(1, handler.Calls);
        Assert.False(handler.Body.GetProperty("loop").GetBoolean());
        Assert.Equal(0.35, handler.Body.GetProperty("prompt_influence").GetDouble());
        Assert.Equal("eleven_text_to_sound_v3", handler.Body.GetProperty("model_id").GetString());
        CheckError(ctx, status, "unknown");
    }

    private static async Task AssertNotSent(DefaultHttpContext ctx, int status, string? origin = Origin)
    {
        var handler = new Handler(() => throw new InvalidOperationException("Unexpected submission"));
        await using var provider = Provider(handler, origin);
        await provider.GenerateSoundEffectAsync(ctx);
        Assert.Equal(0, handler.Calls);
        CheckError(ctx, status, "not_sent");
    }

    private static void CheckError(DefaultHttpContext ctx, int status, string outcome, string? error = null)
    {
        Assert.Equal(status, ctx.Response.StatusCode);
        var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
        Assert.DoesNotContain("fixture-key", body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(outcome, json.RootElement.GetProperty("outcome").GetString());
        if (error != null) Assert.Equal(error, json.RootElement.GetProperty("error").GetString());
    }

    private static TtsElevenLabsProvider Provider(Handler handler, string? origin = Origin)
        => new(new ProviderConfig
        {
            Type = "TtsElevenLabs",
            ApiKey = origin == null ? null : "fixture-key",
            KeyBinding = string.IsNullOrEmpty(origin) ? null : new ProviderKeyBinding("fixture-key", origin),
        }, "tts", _ => { }, new HttpClient(handler));

    private static DefaultHttpContext Request(string json = Valid)
    {
        var options = new JwtOptions { SigningKey = "sound-effects-fixture-signing-key-for-local-tests-only" };
        var jwt = new JwtService(options);
        var identity = new ExecutionIdentity(ExecutionIdentity.CurrentSchemaVersion, Guid.NewGuid().ToString(),
            new ExecutionAppIdentity("nova", "Nova", null, null, null),
            new ExecutionActorIdentity("agent", "nova", "Nova", null, null),
            new ExecutionBeneficiaryIdentity("user", "user-1", "User", null),
            [new ExecutionContextReference("discussion", "fixture")]);
        var token = new ExecutionTokenIssuer(jwt, options).Issue(identity,
            new ExecutionPrincipal("user-1", "user@example.test", "User", []));
        var ctx = new DefaultHttpContext { User = jwt.ValidateToken(token.AccessToken)! };
        ctx.Request.Method = "POST";
        ctx.Request.Path = Path;
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static HttpResponseMessage Mp3(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("audio/mpeg") } }
    };

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.elevenlabs.io/v1/sound-generation?output_format=mp3_44100_128", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-key", Assert.Single(request.Headers.GetValues("xi-api-key")));
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Compute-Provenance"));
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Body = doc.RootElement.Clone();
            return respond();
        }
    }
}
