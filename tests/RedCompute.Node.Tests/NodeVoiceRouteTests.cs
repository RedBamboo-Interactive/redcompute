using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using RedCompute.Node.Runtimes;
using RedCompute.NodeLink.Forward;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// Transfer ownership, slice 1b: what a former node zero keeps where it was. Its custom voices: listed by the node and
/// loaded by name (the node resolves the checkpoint; the server never names a path, and <c>/model/reload</c> itself stays
/// off the allowlist). Its ComfyUI: launched with the output, input, temp and user folders and the database it had.
/// </summary>
public sealed class NodeVoiceRouteTests : IAsyncLifetime
{
    private readonly NodeHome _home = new("voices");
    private WebApplication _tts = null!;
    private int _port;
    private readonly List<string> _reloads = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _tts = builder.Build();
        _tts.MapGet("/model/info", () => Results.Text("""{"speakers":["Serena"]}""", "application/json"));
        _tts.MapPost("/model/reload", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var text = await reader.ReadToEndAsync();
            lock (_reloads) _reloads.Add(text);
            return Results.Text("""{"status":"ok"}""", "application/json");
        });
        await _tts.StartAsync();
        _port = new Uri(_tts.Urls.Single()).Port;
    }

    public async Task DisposeAsync()
    {
        await _tts.StopAsync();
        await _tts.DisposeAsync();
        _home.Dispose();
    }

    private string Voices()
    {
        var root = Path.Combine(_home.Root, "Qwen3-TTS", "voices");
        foreach (var name in new[] { "Laurent", "Unfinished" })
            Directory.CreateDirectory(Path.Combine(root, name, "model", "checkpoint"));
        File.WriteAllText(Path.Combine(root, "Laurent", "model", "checkpoint", "model.safetensors"), "");
        return root;
    }

    [Theory]
    [InlineData("GET", "/model/info", "", true)]
    [InlineData("GET", "/leaf-node/voices", "", true)]
    [InlineData("POST", "/leaf-node/voice", "", true)]
    [InlineData("POST", "/model/reload", "", false)]
    [InlineData("GET", "/leaf-node/voices", "x=1", false)]
    [InlineData("GET", "/model/info/../reload", "", false)]
    public void Voice_routes_are_on_the_tts_allowlist_and_reload_itself_is_not(string method, string path, string query, bool allowed)
    {
        var route = RuntimeRoutes.Http(RuntimeKinds.TtsLocal, method, path, query, out _);
        Assert.Equal(allowed, route is not null);
        if (path == "/leaf-node/voice" && route is not null)
            Assert.Equal(("/model/reload", BodyRule.VoiceSelect), (route.Path, route.Body));
        if (path.StartsWith("/leaf-node", StringComparison.Ordinal) || path.StartsWith("/model", StringComparison.Ordinal))
            Assert.Null(RuntimeRoutes.Http(RuntimeKinds.SttLocal, method, path, query, out _));
    }

    [Fact]
    public async Task The_node_lists_its_owners_voices_and_loads_one_by_name()
    {
        var voices = Voices();
        var registry = new RuntimeRegistry(_home.Host, _home.Paths);
        registry.Add(new RuntimeRegistration
        {
            Id = "tts-local", Kind = RuntimeKinds.TtsLocal, Managed = HostRuntimeManagement.Attach, Port = _port,
            VoicesDirectory = voices, Model = "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
        });
        await using var manager = new RuntimeManager(_home.Environment(), probe: (_, _) => Task.FromResult(true));
        manager.Load();
        await manager.ProbeOnceAsync();
        var target = new RuntimeForwardTarget(manager);

        var listed = await ExchangeAsync(target, "GET", "/leaf-node/voices");
        Assert.Equal(200, listed.Status);
        Assert.Equal("""{"custom":["Laurent"]}""", listed.Body);

        Assert.Equal(200, (await ExchangeAsync(target, "POST", "/leaf-node/voice", """{"voice":"Laurent"}""")).Status);
        var custom = Path.Combine(voices, "Laurent", "model", "checkpoint");
        Assert.Equal(OperatingSystem.IsWindows() ? RuntimeRecipes.WslPath(custom) : custom,
            JsonDocument.Parse(_reloads[^1]).RootElement.GetProperty("checkpoint_path").GetString());

        // A built-in voice (or a folder without a checkpoint) loads the runtime's own model.
        await ExchangeAsync(target, "POST", "/leaf-node/voice", """{"voice":"Unfinished"}""");
        Assert.Equal("Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice", JsonDocument.Parse(_reloads[^1]).RootElement.GetProperty("checkpoint_path").GetString());

        // Never a path or anything else from the server.
        foreach (var body in new[] { """{"voice":"../../etc"}""", """{"checkpoint_path":"/tmp/x"}""", """{"voice":"Laurent","checkpoint_path":"/x"}""", "[]" })
            await Assert.ThrowsAsync<ForwardTargetException>(() => ExchangeAsync(target, "POST", "/leaf-node/voice", body));
        Assert.Equal(2, _reloads.Count);
    }

    [Fact]
    public void ComfyUI_launches_with_the_folders_and_database_node_zero_used()
    {
        var manager = new RuntimeManager(_home.Environment());
        var comfy = new RuntimeRegistration
        {
            Id = "comfyui", Kind = RuntimeKinds.ComfyUi, Managed = HostRuntimeManagement.Spawn, Port = 8188, WslDistro = "Ubuntu",
            ServerPath = @"T:\ComfyUI", VenvPath = "/home/me/venv", AcceptedGraphsRunInstalledNodes = true, ModelsDirectory = @"T:\Models",
            OutputDirectory = @"T:\Comfy\output", InputDirectory = @"T:\Comfy\input", TempDirectory = @"T:\Comfy\temp", UserDirectory = @"T:\Comfy\user",
        };
        var spec = manager.DefaultSpec(comfy);
        var expected = RuntimeRecipes.ComfyUi(new ComfyUiRecipe
        {
            Host = "127.0.0.1", Port = 8188, WslDistro = "Ubuntu", ServerPath = @"T:\ComfyUI", VenvPath = "/home/me/venv",
            ModelsDirectory = @"T:\Models", OutputDirectory = @"T:\Comfy\output", InputDirectory = @"T:\Comfy\input",
            TempDirectory = @"T:\Comfy\temp", UserDirectory = @"T:\Comfy\user",
        }, _home.Host);
        Assert.Equal(expected.ArgumentList, spec.ArgumentList);
        var command = spec.ArgumentList!.Last();
        Assert.Contains("--output-directory /mnt/t/Comfy/output", command);
        Assert.Contains("--database-url sqlite:////mnt/t/Comfy/user/comfyui.db", command);
    }

    private static async Task<(int Status, string Body)> ExchangeAsync(RuntimeForwardTarget target, string method, string path, string? body = null)
    {
        var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var open = ForwardOpen.Http("tts-local", method, path, "", body is null ? [] : [new("content-type", "application/json")], bytes.Length);
        var decision = target.Decide(open);
        if (decision.RefusalCode is { } code) throw new ForwardTargetException(code, decision.RefusalMessage ?? "");
        var answer = await target.ExchangeAsync(open, decision, new MemoryStream(bytes), CancellationToken.None);
        using var reader = new StreamReader(answer.Body);
        return (answer.Status, await reader.ReadToEndAsync());
    }
}
