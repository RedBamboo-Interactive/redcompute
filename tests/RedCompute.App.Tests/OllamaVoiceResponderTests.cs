using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using RedCompute.App.Services;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class OllamaVoiceResponderTests
{
    private const string Model = "qwen3.5:4b";
    private const string LocalTags = """{"models":[{"name":"qwen3.5:4b","model":"qwen3.5:4b","size":3400000000}]}""";
    private const string Reply = """ {"route":"speak","text":"Salut !"} """;
    private static readonly (string Role, string Content)[] Messages = [("user", "Ça va ?")];
    private static readonly TimeSpan TestBudget = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Checks_loopback_inventory_then_sends_a_bounded_tool_free_chat_and_returns_raw_content()
    {
        var messages = new[] { ("user", "Bonjour."), ("assistant", "Salut."), ("user", "Ça va ?") };
        using var handler = new FixtureHandler(async (request, ct) =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Empty(request.Headers);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("http://127.0.0.1:11434/api/tags", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Content);
                return Json(LocalTags);
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://127.0.0.1:11434/api/chat", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            var body = json.RootElement;
            Assert.Equal(Model + ":local", body.GetProperty("model").GetString());
            Assert.False(body.GetProperty("stream").GetBoolean());
            Assert.False(body.GetProperty("think").GetBoolean());
            Assert.False(body.TryGetProperty("tools", out _));
            Assert.Equal(120, body.GetProperty("options").GetProperty("num_predict").GetInt32());

            var wireMessages = body.GetProperty("messages").EnumerateArray().Select(m =>
                (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!));
            Assert.Equal(new[] { ("system", "Use French. Capture the route."), messages[0], messages[1], messages[2] },
                wireMessages);

            var schema = body.GetProperty("format");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(new[] { "route", "text" },
                schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
            var properties = schema.GetProperty("properties");
            Assert.Equal(new[] { "speak", "delegate" },
                properties.GetProperty("route").GetProperty("enum").EnumerateArray().Select(p => p.GetString()));
            Assert.Equal(240, properties.GetProperty("text").GetProperty("maxLength").GetInt32());
            return Json(ChatBody(Reply));
        });

        Assert.Equal(Reply, await OllamaVoiceResponder.CompleteAsync(handler, TestBudget,
            Model, "Use French. Capture the route.", messages, CancellationToken.None));
        Assert.Equal(new[] { "/api/tags", "/api/chat" }, handler.Paths);
    }

    [Fact]
    public void Production_transport_disables_proxy_redirects_and_cookies()
    {
        using var handler = OllamaVoiceResponder.CreateLoopbackHandler();
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseDefaultCredentials);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("qwen3.5:cloud")]
    [InlineData("qwen3.5:4b:cloud")]
    [InlineData("qwen3.5:4b-CLOUD")]
    [InlineData("qwen3.5-cloud:latest")]
    [InlineData("http://example.invalid/qwen3.5:4b")]
    public async Task Missing_cloud_and_url_selections_make_no_request(string model)
    {
        using var handler = new FixtureHandler(_ => throw new InvalidOperationException("Unexpected request"));
        Assert.Null(await CompleteAsync(handler, model));
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData("""{"models":[]}""")]
    [InlineData("""{"models":[{"model":"qwen3.5:40b","size":3400000000}]}""")]
    [InlineData("""{"models":[{"model":"qwen3.5:4b","size":0}]}""")]
    [InlineData("""{"models":[{"model":"qwen3.5:4b"}]}""")]
    [InlineData("""{"models":[{"model":"qwen3.5:4b","size":123,"remote_host":"https://ollama.com"}]}""")]
    [InlineData("""{"models":[{"model":"qwen3.5:4b","size":123,"remote_model":"gpt-oss:120b"}]}""")]
    [InlineData("""{"models":{},"model":"qwen3.5:4b","size":123}""")]
    [InlineData("""{"models":""")]
    public async Task Requires_an_exact_tag_with_local_bytes_and_no_remote_source(string tags)
    {
        using var handler = new FixtureHandler(_ => Json(tags));
        Assert.Null(await CompleteAsync(handler));
        Assert.Equal("/api/tags", Assert.Single(handler.Paths));
    }

    [Fact]
    public async Task Rejects_excess_input_and_other_message_roles_before_sending()
    {
        using var handler = new FixtureHandler(_ => throw new InvalidOperationException("Unexpected request"));
        var ct = CancellationToken.None;
        Assert.Null(await OllamaVoiceResponder.CompleteAsync(handler, TestBudget, Model, new string('a', 5_001), Messages, ct));
        Assert.Null(await OllamaVoiceResponder.CompleteAsync(handler, TestBudget, Model, "System",
            [("user", new string('x', 1_501))], ct));
        Assert.Null(await OllamaVoiceResponder.CompleteAsync(handler, TestBudget, Model, "System",
            [("tool", "private output"), Messages[0]], ct));
        Assert.Null(await OllamaVoiceResponder.CompleteAsync(handler, TestBudget, Model, "System",
            Enumerable.Repeat(Messages[0], 17).ToArray(), ct));
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_redirects_without_retrying_or_contacting_destination(bool redirectChat)
    {
        using var handler = new FixtureHandler(request =>
        {
            if (redirectChat && request.Method == HttpMethod.Get)
                return Json(LocalTags);

            var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirect.Headers.Location = new Uri("https://example.invalid/collect");
            return redirect;
        });
        Assert.Null(await CompleteAsync(handler));
        Assert.Equal(redirectChat ? new[] { "/api/tags", "/api/chat" } : ["/api/tags"], handler.Paths);
    }

    [Theory]
    [InlineData("""{"error":"could not load model"}""")]
    [InlineData("""{"done":false,"message":{"role":"assistant","content":"{}"}}""")]
    [InlineData("""{"done":true,"done_reason":"length","message":{"role":"assistant","content":"{}"}}""")]
    [InlineData("""{"done":true,"done_reason":false,"message":{"role":"assistant","content":"{}"}}""")]
    [InlineData("""{"done":true,"remote_model":"foreign","message":{"role":"assistant","content":"{}"}}""")]
    [InlineData("""{"done":true,"message":{"role":"assistant","content":{}}}""")]
    [InlineData("""{"done":true,"message":{"role":"assistant","content":"\uD800"}}""")]
    [InlineData("""{"done":true,"message":""")]
    public async Task Fails_closed_on_incomplete_or_malformed_chat_envelopes(string chat)
    {
        using var handler = new FixtureHandler(request => Json(request.Method == HttpMethod.Get ? LocalTags : chat));
        Assert.Null(await CompleteAsync(handler));
        Assert.Equal(new[] { "/api/tags", "/api/chat" }, handler.Paths);
    }

    [Fact]
    public async Task Returns_invalid_inner_decision_for_the_callers_validator()
    {
        const string decision = """{"route":"unexpected","text":""}""";
        using var handler = new FixtureHandler(request =>
            Json(request.Method == HttpMethod.Get ? LocalTags : ChatBody(decision)));
        Assert.Equal(decision, await CompleteAsync(handler));
    }

    [Theory]
    [InlineData(false, 131_072)]
    [InlineData(true, 16_384)]
    public async Task Rejects_an_oversized_body_with_or_without_content_length(bool chat, int cap)
    {
        var valid = chat ? ChatBody(Reply) : LocalTags;
        // Extra JSON whitespace keeps the envelope valid so only the byte cap can reject it.
        var oversized = valid.PadRight(cap + 1);
        var bytes = Encoding.UTF8.GetBytes(oversized);
        using var known = OversizedFixture(chat, () => new StringContent(oversized));
        using var unknown = OversizedFixture(chat, () => new StreamingContent((stream, ct) =>
            stream.WriteAsync(bytes.AsMemory(), ct).AsTask()));

        Assert.Null(await CompleteAsync(known));
        Assert.Null(await CompleteAsync(unknown));
        string[] expected = chat ? ["/api/tags", "/api/chat"] : ["/api/tags"];
        Assert.Equal(expected, known.Paths);
        Assert.Equal(expected, unknown.Paths);
    }

    [Fact]
    public async Task Rejects_oversized_model_content_inside_a_small_chat_envelope()
    {
        using var handler = new FixtureHandler(request =>
            Json(request.Method == HttpMethod.Get ? LocalTags : ChatBody(new string('a', 1_501))));
        Assert.Null(await CompleteAsync(handler));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Returns_null_on_transport_or_http_failure(bool transportFailure)
    {
        using var handler = new FixtureHandler(request => request.Method == HttpMethod.Get ? Json(LocalTags)
            : transportFailure ? throw new HttpRequestException("Unavailable")
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        Assert.Null(await CompleteAsync(handler));
        Assert.Equal(new[] { "/api/tags", "/api/chat" }, handler.Paths);
    }

    [Fact]
    public async Task Caller_cancellation_during_chat_propagates_to_retire_the_turn()
    {
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new FixtureHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(LocalTags);

            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected cancellation.");
        });
        var pending = CompleteAsync(handler, ct: caller.Token);
        await started.Task.WaitAsync(TestBudget);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompleteAsync(handler, ct: caller.Token));
        Assert.Equal(new[] { "/api/tags", "/api/chat" }, handler.Paths);
    }

    [Fact]
    public async Task Adapter_deadline_bounds_the_body_read_and_returns_null_for_fallback()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamingContent((_, ct) =>
            {
                reading.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }),
        });
        var ct = CancellationToken.None;
        var pending = OllamaVoiceResponder.CompleteAsync(handler, TimeSpan.FromMilliseconds(250),
            Model, "System", Messages, ct);
        await reading.Task.WaitAsync(TestBudget);
        Assert.Null(await pending.WaitAsync(TestBudget));
        Assert.Equal("/api/tags", Assert.Single(handler.Paths));
    }

    private static Task<string?> CompleteAsync(FixtureHandler handler, string model = Model, CancellationToken ct = default)
        => OllamaVoiceResponder.CompleteAsync(handler, TestBudget, model, "System", Messages, ct);

    private static FixtureHandler OversizedFixture(bool chat, Func<HttpContent> content)
        => new(request => chat && request.Method == HttpMethod.Get ? Json(LocalTags)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string ChatBody(string reply)
        => JsonSerializer.Serialize(new { done = true, done_reason = "stop", message = new { role = "assistant", content = reply } });

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        public FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> reply)
            : this((request, _) => Task.FromResult(reply(request))) { }

        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return reply(request, ct);
        }
    }

    private sealed class StreamingContent(Func<Stream, CancellationToken, Task> write) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => write(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
            => write(stream, ct);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
