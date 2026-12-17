using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.TtsLocal;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// Transfer ownership, slice 1b: a TTS runtime on a node (a former node zero) keeps serving the owner's custom voices,
/// which stay in its own folder there. The server's provider lists them from the node and chooses one by name; it never
/// names a checkpoint path. The node is a stand-in answering its voice routes.
/// </summary>
public sealed class TtsNodeVoicesTests : IAsyncLifetime
{
    private WebApplication _node = null!;
    private int _port;
    private readonly List<string> _requests = [];
    private readonly List<string> _chosen = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _node = builder.Build();
        _node.Use(async (context, next) =>
        {
            lock (_requests) _requests.Add($"{context.Request.Method} {context.Request.Path}");
            await next();
        });
        _node.MapGet("/leaf-node/voices", () => Results.Text("""{"custom":["Laurent","Narrator"]}""", "application/json"));
        _node.MapGet("/model/info", () => Results.Text("""{"speakers":["Serena"]}""", "application/json"));
        _node.MapPost("/leaf-node/voice", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var text = await reader.ReadToEndAsync();
            lock (_chosen) _chosen.Add(text);
            return Results.Text("""{"status":"ok"}""", "application/json");
        });
        await _node.StartAsync();
        _port = new Uri(_node.Urls.Single()).Port;
    }

    public async Task DisposeAsync()
    {
        await _node.StopAsync();
        await _node.DisposeAsync();
    }

    private TtsLocalProvider Provider()
    {
        var config = RemoteProviderConfig.For("TtsLocal", new ProviderConfig { Type = "TtsLocal", VoicesBasePath = @"C:\Voices", Model = "Qwen/x" },
            new HostRuntime("tts-local", "tts-local", "TTS", HostRuntimeManagement.Spawn, true, Core.Providers.BackendStatus.Running, null,
                "cuda:0", ["tts"], [_port], DateTimeOffset.UtcNow));
        return new TtsLocalProvider(config, "tts", _ => { });
    }

    [Fact]
    public void A_node_runtime_is_configured_for_voices_by_name_and_no_path()
    {
        var remote = RemoteProviderConfig.For("TtsLocal", new ProviderConfig { Type = "TtsLocal", VoicesBasePath = @"C:\Voices" },
            new HostRuntime("tts-local", "tts-local", "TTS", HostRuntimeManagement.Spawn, true, Core.Providers.BackendStatus.Running, null,
                "cuda:0", ["tts"], [_port], null));
        Assert.Equal(true, remote.Extra!["NodeVoices"]);
        Assert.Null(remote.VoicesBasePath);
        Assert.Null(remote.Model);
    }

    [Fact]
    public async Task Its_custom_voices_are_listed_from_the_node_and_chosen_by_name()
    {
        var tts = Provider();
        Assert.Equal(["Laurent", "Narrator"], await tts.ReadNodeVoicesAsync(CancellationToken.None));
        Assert.Equal(["Serena", "Aiden", "Ryan", "Vivian", "Laurent", "Narrator"], tts.InputParameters["voice"].Enum);

        // A voice already loaded: nothing is chosen.
        Assert.Null(await tts.PrepareAsync(new Dictionary<string, object?> { ["speaker"] = "Serena" }, tts.GetProxyTargetUrl()!, CancellationToken.None));
        Assert.Empty(_chosen);

        // Another: chosen by name on the node; no checkpoint path, no /model/reload from here.
        Assert.Null(await tts.PrepareAsync(new Dictionary<string, object?> { ["speaker"] = "Laurent" }, tts.GetProxyTargetUrl()!, CancellationToken.None));
        Assert.Equal("Laurent", JsonDocument.Parse(Assert.Single(_chosen)).RootElement.GetProperty("voice").GetString());
        Assert.DoesNotContain(_requests, request => request.Contains("/model/reload"));
        await tts.DisposeAsync();
    }
}
