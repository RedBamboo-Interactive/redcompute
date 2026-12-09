using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.App.Services;

/// <summary>Completes a voice turn through an already running local-only Ollama process.</summary>
internal static class OllamaVoiceResponder
{
    private static readonly Uri Origin = new("http://127.0.0.1:11434/");
    private static readonly HttpClient Client = new(CreateLoopbackHandler());
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    private const int MaxTagsBytes = 128 * 1024;
    private const int MaxChatBytes = 16 * 1024;
    private const int MaxReplyChars = 1_500;
    private static readonly Regex ModelTag = new(
        @"\A(?:[A-Za-z0-9_.-]+(?::[0-9]+)?/)?(?:[A-Za-z0-9_.-]+/)?[A-Za-z0-9_.-]+(?::[A-Za-z0-9_.-]+)?\z");
    private static readonly JsonElement DecisionSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","additionalProperties":false,"required":["route","text"],"properties":{
          "route":{"type":"string","enum":["speak","delegate"]},
          "text":{"type":"string","maxLength":240}
        }}
        """);

    // The caller supplies the host-admin selection and validates the returned decision.
    // Cancellation by the caller retires the turn. An adapter timeout returns null for fallback.
    internal static Task<string?> CompleteAsync(string model, string system,
        IReadOnlyList<(string Role, string Content)> messages, CancellationToken ct)
        => CompleteAsync(Client, Budget, model, system, messages, ct);

    internal static async Task<string?> CompleteAsync(HttpMessageHandler handler, TimeSpan budget,
        string model, string system, IReadOnlyList<(string Role, string Content)> messages, CancellationToken ct)
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        return await CompleteAsync(client, budget, model, system, messages, ct).ConfigureAwait(false);
    }

    internal static HttpClientHandler CreateLoopbackHandler()
    {
        var serviceHandler = LocalExecutionHost.Shared.Network.CreateServiceHandler(Origin);
        if (serviceHandler is not HttpClientHandler handler)
        {
            serviceHandler.Dispose();
            throw new InvalidOperationException("The local Ollama transport cannot be configured.");
        }

        handler.UseProxy = false;
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return handler;
    }

    private static async Task<string?> CompleteAsync(HttpClient client, TimeSpan budget,
        string model, string system, IReadOnlyList<(string Role, string Content)> messages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsLocalTag(model) || system.Length > 5_000 || messages.Count is < 1 or > 16
            || messages[^1].Role != "user")
            return null;

        var chat = new List<ChatMessage>(messages.Count + 1) { new("system", system) };
        foreach (var (role, content) in messages)
        {
            if (role is not ("user" or "assistant") || content is null or { Length: > 1_500 })
                return null;
            chat.Add(new(role, content));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var token = deadline.Token;
        try
        {
            using var tags = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, "api/tags"));
            using var inventory = await ReadJsonAsync(client, tags, MaxTagsBytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (inventory is null || !IsInstalled(inventory.RootElement, model))
                return null;

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Origin, "api/chat"));
            request.Content = JsonContent.Create(new
            {
                // Ollama also enforces local resolution if an admin replaces the tag after listing it.
                model = model + ":local",
                messages = chat,
                stream = false,
                think = false,
                options = new { num_predict = 120 },
                format = DecisionSchema,
            });
            using var response = await ReadJsonAsync(client, request, MaxChatBytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return response is null ? null : ReadReply(response.RootElement);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool IsLocalTag(string model)
    {
        if (string.IsNullOrEmpty(model) || model.Length > 256 || !ModelTag.IsMatch(model))
            return false;

        var name = model.AsSpan(model.LastIndexOf('/') + 1);
        var colon = name.IndexOf(':');
        var tag = colon < 0 ? ReadOnlySpan<char>.Empty : name[(colon + 1)..];
        return !tag.Equals("cloud", StringComparison.OrdinalIgnoreCase)
            && !tag.Equals("local", StringComparison.OrdinalIgnoreCase)
            && !tag.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase)
            && !(colon < 0 ? name : name[..colon]).EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInstalled(JsonElement root, string model)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var entry in models.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if ((StringProperty(entry, "model") ?? StringProperty(entry, "name")) == model
                && entry.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number
                && size.TryGetInt64(out var bytes) && bytes > 0
                && !HasRemoteSource(entry))
                return true;
        }

        return false;
    }

    private static string? ReadReply(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || HasRemoteSource(root)
            || !root.TryGetProperty("done", out var done) || done.ValueKind != JsonValueKind.True
            || (root.TryGetProperty("done_reason", out var reason)
                && (reason.ValueKind != JsonValueKind.String || !reason.ValueEquals("stop")))
            || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || StringProperty(message, "role") != "assistant")
            return null;

        var content = StringProperty(message, "content");
        return content?.Length <= MaxReplyChars && !string.IsNullOrWhiteSpace(content) ? content : null;
    }

    private static bool HasRemoteSource(JsonElement entry)
        => IsPopulated(entry, "remote_model") || IsPopulated(entry, "remote_host");

    private static bool IsPopulated(JsonElement entry, string property)
        => entry.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            && (value.ValueKind != JsonValueKind.String || !value.ValueEquals(""));

    private static string? StringProperty(JsonElement entry, string property)
        => entry.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static async Task<JsonDocument?> ReadJsonAsync(HttpClient client, HttpRequestMessage request,
        int maxBytes, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
            return null;

        await response.Content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private sealed record ChatMessage(string Role, string Content);
}
