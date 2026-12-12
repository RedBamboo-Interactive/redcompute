using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

public sealed class VoiceRoomSpeechTests
{
    [Fact]
    public async Task Signed_room_requires_exact_app_and_call_and_revokes_authority()
    {
        var calls = new FakeCalls();
        var config = Config();
        config.EntitySlug = "voice-pipeline";
        var provider = NewProvider(config, _ => { }, calls, _ => throw new InvalidOperationException("Peer"));
        await provider.StartAsync();
        var registry = new CapabilityRegistry();
        registry.Register("voice-session", new() { Slug = "voice-session", DisplayName = "Voice" },
            new() { Providers = new() { ["pipeline-instance"] = config } },
            new() { ["pipeline-instance"] = provider }, "pipeline-instance");
        registry.Register("tts", new() { Slug = "tts", DisplayName = "TTS" },
            new() { Providers = new() { ["tts-test"] = new() { Type = "tts" } } },
            new() { ["tts-test"] = new FakeProxyProvider("tts", "http://127.0.0.1:1") }, "tts-test");
        using var http = new HttpClient();
        var coordinator = new VoiceSessionCoordinator(http, (_, _) => { }, "http://127.0.0.1:1");
        var options = new JwtOptions { SigningKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") };
        var jwt = new JwtService(options);
        var issuer = new ExecutionTokenIssuer(jwt, options);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        VoiceSessionEndpoints.Map(new EndpointRegistry(app), registry, coordinator);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == VoiceSessionEndpoints.RoomSpeechRoute);
        var call = Guid.NewGuid().ToString("N");
        var agent = Guid.NewGuid().ToString();
        var user = Guid.NewGuid().ToString();
        async Task<int> Post(string origin, string scope, int size)
        {
            var identity = new ExecutionIdentity(ExecutionIdentity.CurrentSchemaVersion, Guid.NewGuid().ToString(),
                new(origin, "Discord"), new("agent", agent, "Test Agent", agent), new("user", user),
                [new ExecutionContextReference("voice-call", scope)]);
            var ctx = new DefaultHttpContext { RequestServices = app.Services };
            ctx.User = jwt.ValidateToken(issuer.Issue(identity, new ExecutionPrincipal(user, "test@example.test", "Test", ["admin"])).AccessToken)!;
            ctx.Request.Method = "POST";
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new {
                operation = "listen", callId = call, pcm = new byte[size], voice = "sample", speechProvider = "tts-test"
            }));
            ctx.Request.ContentLength = ctx.Request.Body.Length;
            ctx.Response.Body = new MemoryStream();
            using var scopeHandle = ExecutionContextScope.Push(identity);
            await endpoint.RequestDelegate!(ctx);
            Assert.Contains("no-store", ctx.Response.Headers.CacheControl.ToString());
            return ctx.Response.StatusCode;
        }
        Assert.Equal(403, await Post("nova", call, 640));
        Assert.Equal(403, await Post("leaf-discord", "other", 640));
        Assert.Equal(422, await Post("leaf-discord", call, 641));
        Assert.Empty(calls.SttCalls);
        Assert.Equal(200, await Post("leaf-discord", call, 640));
        Assert.Null(coordinator.Authorize(Assert.Single(calls.SttCalls).Authorization));
        await provider.StopAsync();
    }

    [Theory]
    [InlineData("check", null, null, true)]
    [InlineData("listen", null, "AQID", true)]
    [InlineData("speak", "Hi", null, true)]
    [InlineData("listen", "Hi", "AQID", false)]
    [InlineData("check", null, "AQID", false)]
    [InlineData("speak", " ", null, false)]
    [InlineData("other", null, null, false)]
    public void Room_only_accepts_one_direction(string op, string? text, string? pcm, bool accepted)
        => Assert.Equal(accepted, VoiceSessionEndpoints.ValidRoomTurn(op, text, pcm));

    [Fact]
    public void Unsigned_call_has_no_room_authority()
        => Assert.Null(VoiceSessionEndpoints.RoomIdentity(new DefaultHttpContext()));

    [Fact]
    public async Task Speech_is_ephemeral_and_never_uses_the_browser_or_agent_pipeline()
    {
        var calls = new FakeCalls();
        var provider = NewProvider(Config(), _ => { }, calls, _ => throw new InvalidOperationException("Browser peer"));
        await provider.StartAsync();
        try
        {
            var check = new RoomSpeechTurn("tts-test/voice", "auto", "en", null, null);
            var permit = new FakeAuthorization();
            await provider.ProcessRoomTurnAsync(check, permit, default);
            Assert.Empty(calls.SttCalls);
            Assert.Empty(calls.TtsCalls);
            var input = await provider.ProcessRoomTurnAsync(check with { Pcm = new byte[6400] }, permit, default);
            Assert.Equal("Bonjour Nova", input.Text);
            Assert.Equal("auto", Assert.Single(calls.SttCalls).Parameters["language"]);
            var output = await provider.ProcessRoomTurnAsync(check with { Text = "Good morning." }, permit, default);
            Assert.NotEmpty(output.Pcm!);
            Assert.Equal(0, output.Pcm!.Length % 2);
            var tts = Assert.Single(calls.TtsCalls);
            Assert.Equal("English", tts.Parameters["language"]);
            Assert.Equal("Good morning.", tts.Parameters["text"]);
            Assert.Same(permit, tts.Authorization);
        }
        finally { await provider.StopAsync(); }
    }
}
