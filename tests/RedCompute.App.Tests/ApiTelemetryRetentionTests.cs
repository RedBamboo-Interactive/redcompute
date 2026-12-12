using System.Net.Http;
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
        await RelayServer.UpgradeApiTelemetryRetentionAsync(http, timeout.Token);

        if (installedDays.HasValue)
            Assert.Equal(expectedDays, data!["retention_days"]!.GetValue<int>());

        streams.Enqueue(slug, new { method = "GET", path = "/synthetic" });
        await appended.Task.WaitAsync(timeout.Token);
        await RelayServer.UpgradeApiTelemetryRetentionAsync(http, timeout.Token);

        Assert.Equal(expectedDays, data!["retention_days"]!.GetValue<int>());
        Assert.Equal(expectedPatches, patches);
        Assert.Equal(expectedCreates, creates);
        if (installedDays.HasValue)
        {
            Assert.Equal(existingId, id);
            Assert.Equal("Existing description", data["description"]!.GetValue<string>());
        }
    }
}
