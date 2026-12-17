using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Forward;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Runtimes;

/// <summary>
/// A tts-local runtime's voices (transfer ownership, slice 1b): the custom voices the owner trained stay in the folder node
/// zero used (<see cref="RuntimeRegistration.VoicesDirectory"/>) and keep serving the new server. The rule is node zero's
/// (<c>TtsLocalProvider</c>): a voice is a folder holding <c>model/checkpoint/model.safetensors</c>; a name that is not one
/// loads the runtime's own model. The server only names a voice.
/// </summary>
internal static class TtsVoices
{
    public const int MaxName = 64;

    /// <summary>The custom voice names, sorted; none without a voices folder.</summary>
    public static IReadOnlyList<string> Custom(IExecutionHost host, RuntimeRegistration runtime)
    {
        if (string.IsNullOrWhiteSpace(runtime.VoicesDirectory) || !host.Files.DirectoryExists(host.Path(runtime.VoicesDirectory))) return [];
        try
        {
            return host.Files.EnumerateDirectories(host.Path(runtime.VoicesDirectory), "*", SearchOption.TopDirectoryOnly)
                .Select(folder => Path.GetFileName(folder.Value.TrimEnd('/', '\\')))
                .Where(name => IsName(name) && Checkpoint(host, runtime, name) is not null)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static byte[] VoicesAnswer(IExecutionHost host, RuntimeRegistration runtime)
        => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["custom"] = new JsonArray(Custom(host, runtime).Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
        });

    /// <summary>A voice name: 1-64 letters, digits, spaces, <c>_</c>, <c>-</c> or <c>.</c>, not starting with a dot.</summary>
    public static bool IsName(string name)
        => name.Length is > 0 and <= MaxName && name[0] != '.' && !name.Contains("..", StringComparison.Ordinal)
           && name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-' or '.');

    /// <summary>The voice's checkpoint folder, when it is one of the owner's custom voices.</summary>
    private static string? Checkpoint(IExecutionHost host, RuntimeRegistration runtime, string name)
    {
        if (string.IsNullOrWhiteSpace(runtime.VoicesDirectory) || !IsName(name)) return null;
        var folder = host.PathRules.Combine(runtime.VoicesDirectory, name, "model", "checkpoint");
        return host.Files.FileExists(host.Path(host.PathRules.Combine(folder, "model.safetensors"))) ? folder : null;
    }

    /// <summary>
    /// The <c>/model/reload</c> body for the server's <c>{"voice": name}</c>: the custom voice's checkpoint, as WSL sees it
    /// on Windows (node zero converted it the same way), or the runtime's own model for any other name.
    /// </summary>
    public static byte[] ReloadBody(IExecutionHost host, RuntimeRegistration runtime, ReadOnlySpan<byte> request)
    {
        string? voice = null;
        try
        {
            if (JsonNode.Parse(request) is JsonObject body && body.Count == 1 && body["voice"] is JsonValue value
                && value.TryGetValue<string>(out var text))
                voice = text;
        }
        catch (JsonException)
        {
        }
        if (voice is null || !IsName(voice))
            throw new ForwardTargetException(ForwardErrorCodes.RouteNotAllowed, "A voice choice is exactly {\"voice\": \"<name>\"}.");
        var checkpoint = Checkpoint(host, runtime, voice) is { } folder
            ? OperatingSystem.IsWindows() ? RuntimeRecipes.WslPath(folder) : folder
            : runtime.Model;
        if (string.IsNullOrWhiteSpace(checkpoint))
            throw new ForwardTargetException(ForwardErrorCodes.RouteNotAllowed, $"'{voice}' is not a voice of this node, and its runtime names no model.");
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["checkpoint_path"] = checkpoint });
    }
}
