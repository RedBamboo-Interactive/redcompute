using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Providers;
using RedCompute.Plugin.Kev;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// Transfer ownership, slice 1b: a former node zero's Kev keeps serving the model it had, and the new server records that
/// revision with each decision, not its own config's. The node reports Kev's model and revisions in <c>runtime.list</c>
/// (carried from node zero's config, or set by the owner); the server takes them over its own config, keeps them through
/// its node cache, and rebuilds the provider when they change.
/// </summary>
public sealed class KevNodeModelTests
{
    private const string NodeRevision = "1111111111111111111111111111111111111111";
    private const string NodeBase = "22222222222222222222222222222222abcdef22";
    private const string ServerRevision = "2629c06a5aeb0feb3b9783bafed17ed8f39ecf5c";
    private const string ServerBase = "68c46c4b3498877f3ef123c856ecfde50c39f404";

    private static JsonObject Report(JsonObject? model, string kind = "kev-local-quality")
    {
        var report = new JsonObject
        {
            ["id"] = "kev", ["kind"] = kind, ["label"] = "Kev", ["managed"] = "spawn", ["enabled"] = true, ["status"] = "running",
            ["accelerator"] = "cuda:0", ["capabilities"] = new JsonArray("decision", "tts"), ["ports"] = new JsonArray(8008),
        };
        if (model is not null) report["model"] = model;
        return report;
    }

    private static HostRuntime? Parse(JsonObject report) => RemoteRuntimeReport.Parse(JsonSerializer.SerializeToElement(report));

    private static ProviderConfig ServerConfig() => new()
    {
        Type = "KevLocalQuality", Endpoint = "http://127.0.0.1:8008", Model = "kev-server", ModelRevision = ServerRevision,
        CalibrationRevision = "server-calibration",
        Extra = new() { ["BaseModelRevision"] = ServerBase, ["_pollTimeoutSeconds"] = 5 },
    };

    [Fact]
    public void The_node_reports_what_its_Kev_serves_and_the_server_reads_only_pinned_revisions()
    {
        var runtime = Parse(Report(new JsonObject
        {
            ["name"] = "kev-old-pc", ["revision"] = NodeRevision, ["calibrationRevision"] = "old-calibration", ["baseRevision"] = NodeBase,
        }))!;
        Assert.Equal(("kev-old-pc", NodeRevision, "old-calibration", NodeBase),
            (runtime.Model, runtime.ModelRevision, runtime.CalibrationRevision, runtime.BaseModelRevision));

        // A branch name, an upper-case SHA or a control character is dropped: the server's own config fills it in.
        var loose = Parse(Report(new JsonObject
        {
            ["name"] = "kev\nold", ["revision"] = "main", ["calibrationRevision"] = new string('c', 201), ["baseRevision"] = NodeBase.ToUpperInvariant(),
        }))!;
        Assert.Equal((null, null, null, null), (loose.Model, loose.ModelRevision, loose.CalibrationRevision, loose.BaseModelRevision));
        Assert.Null(Parse(Report(new JsonObject { ["revision"] = NodeRevision }, "tts-local"))!.ModelRevision);
        Assert.Null(Parse(Report(null))!.ModelRevision);
    }

    [Fact]
    public void The_cache_keeps_the_reported_model()
    {
        var runtime = Parse(Report(new JsonObject { ["name"] = "kev-old-pc", ["revision"] = NodeRevision, ["baseRevision"] = NodeBase }))!;
        var cached = NodeRegistry.CachedRuntime.From(runtime);
        var json = JsonSerializer.Serialize(cached.ToJson(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var back = RemoteRuntimeReport.Parse(JsonDocument.Parse(json).RootElement)!;
        Assert.Equal((runtime.Model, runtime.ModelRevision, runtime.CalibrationRevision, runtime.BaseModelRevision),
            (back.Model, back.ModelRevision, back.CalibrationRevision, back.BaseModelRevision));
        Assert.Null(NodeRegistry.CachedRuntime.From(Parse(Report(null))!).Model);
    }

    [Fact]
    public void The_provider_takes_the_nodes_model_over_the_servers_config()
    {
        var reported = Parse(Report(new JsonObject
        {
            ["name"] = "kev-old-pc", ["revision"] = NodeRevision, ["calibrationRevision"] = "old-calibration", ["baseRevision"] = NodeBase,
        }))!;
        var config = RemoteProviderConfig.For("KevLocalQuality", ServerConfig(), reported);
        Assert.Equal(("kev-old-pc", NodeRevision, "old-calibration", (object?)NodeBase),
            (config.Model, config.ModelRevision, config.CalibrationRevision, config.Extra!["BaseModelRevision"]));
        Assert.Equal(5, config.Extra["_pollTimeoutSeconds"]);

        // A node that says nothing: the server's own pinned model, as before.
        var silent = RemoteProviderConfig.For("KevLocalQuality", ServerConfig(), Parse(Report(null))!);
        Assert.Equal(("kev-server", ServerRevision, "server-calibration", (object?)ServerBase),
            (silent.Model, silent.ModelRevision, silent.CalibrationRevision, silent.Extra!["BaseModelRevision"]));
    }

    [Fact]
    public async Task A_decision_records_the_revision_the_old_pc_runs()
    {
        var reported = Parse(Report(new JsonObject { ["revision"] = NodeRevision, ["baseRevision"] = NodeBase }))!;
        var handler = new Answer();
        await using var kev = new KevLocalQualityProvider(RemoteProviderConfig.For("KevLocalQuality", ServerConfig(), reported), "decision",
            _ => { }, new HttpClient(handler));
        Assert.True(await kev.StartAsync());
        var status = JsonNode.Parse(JsonSerializer.Serialize(await kev.GetStatusDetailsAsync()))!;
        Assert.Equal(NodeRevision, status["modelRevision"]!.GetValue<string>());
        Assert.Equal(NodeBase, status["configured"]!["baseModelRevision"]!.GetValue<string>());
        Assert.Equal("kev-server", status["model"]!.GetValue<string>()); // the node named no model: the server's
    }

    private sealed class Answer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"models":[{"id":"kev-server","device":"cuda:0","dtype":"bfloat16"}]}""", Encoding.UTF8, "application/json"),
            });
    }
}
