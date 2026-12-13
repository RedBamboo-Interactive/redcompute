using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Streams;
using RedCompute.App.Api;
using Xunit;

namespace RedCompute.App.Tests;

public class ApiTelemetryRetentionTests
{
    [Theory]
    [InlineData(30, 7, 1, 0)]
    [InlineData(7, 7, 0, 0)]
    [InlineData(14, 14, 0, 0)]
    [InlineData(null, 7, 0, 1)]
    public async Task Startup_upgrades_the_old_default_and_first_append_provisions_a_missing_stream(
        int? installedDays, int expectedDays, int expectedPatches, int expectedCreates)
    {
        const string slug = "api-telemetry";
        var existingId = Guid.NewGuid();
        var id = existingId;
        JsonObject? data = installedDays.HasValue
            ? new JsonObject { ["retention_days"] = installedDays.Value, ["description"] = "Existing description" }
            : null;
        var patches = 0;
        var creates = 0;
        var appended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet($"/api/entities/{slug}", () => data is null
            ? Results.NotFound()
            : Results.Ok(new { id, typeSlug = "stream", data = data.ToJsonString() }));
        app.MapPatch($"/api/entities/{existingId:D}/data", (JsonObject patch) =>
        {
            Assert.Equal("retention_days", Assert.Single(patch).Key);
            data!["retention_days"] = patch["retention_days"]!.DeepClone();
            patches++;
            return Results.Ok();
        });
        app.MapPut($"/api/entities/by-slug/{slug}", (JsonElement body) =>
        {
            Assert.Equal("stream", body.GetProperty("type_slug").GetString());
            id = Guid.NewGuid();
            data = JsonNode.Parse(body.GetProperty("data").GetRawText())!.AsObject();
            creates++;
            return Results.Created($"/api/entities/{id:D}", new { id });
        });
        app.MapPost($"/api/streams/{slug}/records", () =>
        {
            appended.TrySetResult();
            return Results.Ok();
        });
        app.Urls.Add("http://127.0.0.1:0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);

        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var jwt = new JwtService(new JwtOptions { SigningKey = new string('a', 64) });
        await using var streams = new RedLeafStreamClient(app.Urls.Single(), "redcompute", jwt);
        streams.DefineStream(RelayServer.ApiTelemetryStream);
        var retry = new RetryProbe();
        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, timeout.Token);

        if (installedDays.HasValue)
            Assert.Equal(expectedDays, data!["retention_days"]!.GetValue<int>());

        streams.Enqueue(slug, new { method = "GET", path = "/synthetic" });
        await appended.Task.WaitAsync(timeout.Token);
        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, timeout.Token);

        Assert.Equal(expectedDays, data!["retention_days"]!.GetValue<int>());
        Assert.Equal(expectedPatches, patches);
        Assert.Equal(expectedCreates, creates);
        Assert.Empty(retry.Diagnostics);
        Assert.Equal(0, retry.Waits);
        if (installedDays.HasValue)
        {
            Assert.Equal(existingId, id);
            Assert.Equal("Existing description", data["description"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("GET", HttpStatusCode.BadRequest)]
    [InlineData("GET", HttpStatusCode.Forbidden)]
    [InlineData("GET", HttpStatusCode.Conflict)]
    [InlineData("PATCH", HttpStatusCode.BadRequest)]
    [InlineData("PATCH", HttpStatusCode.Forbidden)]
    [InlineData("PATCH", HttpStatusCode.Conflict)]
    [InlineData("PATCH", HttpStatusCode.NotFound)]
    public async Task Permanent_response_stops_after_one_diagnostic_without_scheduling_a_retry(string failedMethod, HttpStatusCode status)
    {
        var calls = new List<string>();
        using var http = CreateClient((request, _) =>
        {
            calls.Add(request.Method.Method);
            return Task.FromResult(request.Method.Method == failedMethod ? new HttpResponseMessage(status) : StreamResponse());
        });
        var retry = new RetryProbe();

        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, CancellationToken.None);

        string[] expectedCalls = failedMethod == "GET" ? ["GET"] : ["GET", "PATCH"];
        Assert.Equal(expectedCalls, calls);
        var diagnostic = Assert.Single(retry.Diagnostics);
        Assert.Contains("stopped", diagnostic);
        Assert.Contains($" {(int)status} ", diagnostic);
        Assert.Equal(0, retry.Waits);
    }

    [Fact]
    public async Task Missing_stream_stops_quietly_without_scheduling_a_retry()
    {
        var calls = 0;
        using var http = CreateClient((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var retry = new RetryProbe();

        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Empty(retry.Diagnostics);
        Assert.Equal(0, retry.Waits);
    }

    [Theory]
    [InlineData("{", false)]
    [InlineData("{}", false)]
    [InlineData("[]", true)]
    public async Task Malformed_successful_response_stops_without_scheduling_a_retry(string json, bool streamData)
    {
        var calls = 0;
        using var http = CreateClient((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            calls++;
            return Task.FromResult(streamData ? StreamResponse(json) : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        });
        var retry = new RetryProbe();

        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Contains("stopped", Assert.Single(retry.Diagnostics));
        Assert.Equal(0, retry.Waits);
    }

    [Theory]
    [InlineData("GET", "connection")]
    [InlineData("GET", "timeout")]
    [InlineData("GET", "http-timeout")]
    [InlineData("GET", "server")]
    [InlineData("PATCH", "server")]
    public async Task Transient_failure_recovers_after_one_scheduled_retry(string failedMethod, string failure)
    {
        var calls = new List<string>();
        var injected = false;
        using var http = CreateClient((request, _) =>
        {
            calls.Add(request.Method.Method);
            if (!injected && request.Method.Method == failedMethod)
            {
                injected = true;
                return failure switch
                {
                    "connection" => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
                    "timeout" => throw new TaskCanceledException("Request timed out", new TimeoutException()),
                    "http-timeout" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestTimeout)),
                    "server" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
                    _ => throw new ArgumentOutOfRangeException(nameof(failure)),
                };
            }
            return Task.FromResult(request.Method == HttpMethod.Get ? StreamResponse() : new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var retry = new RetryProbe(retries: 1);

        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, CancellationToken.None);

        string[] expectedCalls = failedMethod == "GET" ? ["GET", "GET", "PATCH"] : ["GET", "PATCH", "GET", "PATCH"];
        Assert.Equal(expectedCalls, calls);
        Assert.Contains("will retry", Assert.Single(retry.Diagnostics));
        Assert.Equal(1, retry.Waits);
    }

    [Fact]
    public async Task Non_transient_transport_failure_stops_without_scheduling_a_retry()
    {
        var calls = 0;
        using var http = CreateClient((_, _) =>
        {
            calls++;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "Certificate validation failed");
        });
        var retry = new RetryProbe();

        await RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Contains("stopped", Assert.Single(retry.Diagnostics));
        Assert.Equal(0, retry.Waits);
    }

    [Fact]
    public async Task Service_cancellation_during_a_request_exits_quietly()
    {
        using var stopping = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = CreateClient(async (_, ct) =>
        {
            requestStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected the request to be cancelled.");
        });
        var retry = new RetryProbe();

        var upgrade = RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, retry.Diagnostics.Add, retry.WaitAsync, stopping.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stopping.Cancel();
        await upgrade.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(retry.Diagnostics);
        Assert.Equal(0, retry.Waits);
    }

    [Fact]
    public async Task Service_cancellation_during_the_retry_wait_prevents_another_request()
    {
        using var stopping = new CancellationTokenSource();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var http = CreateClient((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        var diagnostics = new List<string>();

        var upgrade = RelayServer.UpgradeApiTelemetryRetentionWithRetryAsync(http, diagnostics.Add, async ct =>
        {
            waitStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return true;
        }, stopping.Token);
        await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stopping.Cancel();
        await upgrade.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, calls);
        Assert.Contains("will retry", Assert.Single(diagnostics));
    }

    private static HttpResponseMessage StreamResponse(string data = """{"retention_days":30}""") => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { id = Guid.NewGuid(), typeSlug = "stream", data }),
    };

    private static HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHandler(send)) { BaseAddress = new Uri("http://redleaf.test/") };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class RetryProbe(int retries = 0)
    {
        public List<string> Diagnostics { get; } = [];
        public int Waits { get; private set; }

        public ValueTask<bool> WaitAsync(CancellationToken _) => ValueTask.FromResult(++Waits <= retries);
    }
}
