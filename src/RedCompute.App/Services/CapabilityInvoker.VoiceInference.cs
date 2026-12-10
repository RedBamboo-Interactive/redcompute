using System.Text.Json;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public sealed partial class CapabilityInvoker
{
    private const string VoiceHandoff = "__LEAF_DELEGATE__";
    private static readonly ResponseSchema VoiceDecisionSchema = CreateVoiceDecisionSchema();

    private const string CodexVoiceOutput = """
        Your ordinary output goes directly to speech. For a conversational reply, write only the words to say,
        in one or two short plain sentences. No JSON, labels, quotes around the answer, or stage directions.
        A request to remember, save, or recall information about the person is work, even if you could guess
        or give general advice. A greeting or social aside does not change the work route.
        If the request requires work, write __LEAF_DELEGATE__ on the first line and one short, natural
        acknowledgment on the second line. Make it specific to the request. The deep session handles the work
        while the acknowledgment is spoken. Acknowledge the intent without stating a result, inventing progress,
        or making an external commitment. Never read the handoff marker aloud.
        """;
    internal Func<string, string, IReadOnlyList<(string Role, string Content)>, CancellationToken, Task<string?>>
        OllamaVoiceCompletion { get; init; } =
            static (model, system, messages, ct) => OllamaVoiceResponder.CompleteAsync(model, system, messages, ct);

    private static ResponseSchema CreateVoiceDecisionSchema()
    {
        using var json = JsonDocument.Parse("""
            {"type":"object","additionalProperties":false,"required":["route","text"],"properties":{
              "route":{"type":"string","enum":["speak","delegate"]},
              "text":{"type":"string","maxLength":240}
            }}
            """);
        if (!ResponseSchema.TryParse(json.RootElement, out var schema, out _))
            throw new InvalidOperationException("Invalid voice decision schema");
        return schema!;
    }

    public async Task<IVoiceConversationModel?> OpenVoiceConversationAsync(VoiceCallAuthorization authorization,
        CancellationToken ct)
    {
        var grant = _voice?.Authorize(authorization);
        if (grant?.InferenceTarget is not { } target || string.IsNullOrWhiteSpace(target.Model)
            || _registry?.Get("ai-session")?.Providers.TryGetValue(target.Provider, out var backend) != true
            || backend is not IReusableToolFreeCompletionProvider provider)
            return null;

        using var start = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.SessionToken);
        start.CancelAfter(TimeSpan.FromSeconds(12));
        if (await backend.GetStatusAsync(start.Token).ConfigureAwait(false) != BackendStatus.Running)
            return null;
        var runtime = await provider.OpenToolFreeCompletionAsync(target.Model, start.Token).ConfigureAwait(false);
        return runtime is null ? null : new ReusableVoiceConversation(runtime, target, grant.SessionToken);
    }

    private sealed class ReusableVoiceConversation(IReusableToolFreeCompletion runtime, VoiceInferenceTarget target,
        CancellationToken sessionToken) : IVoiceConversationModel
    {
        public async Task<VoiceConversationDecision?> DecideAsync(string system,
            IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        {
            if (!ValidVoicePrompt(system, messages)) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await runtime.GenerateAsync(VoiceGenerateRequest(target, system, messages), budget.Token)
                .ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            return result.Success && result.Isolation == SessionIsolation.VerifiedToolFree
                ? ReadVoiceDecision(target, result.Text) : null;
        }

        public ValueTask DisposeAsync() => runtime.DisposeAsync();
    }

    private static bool ValidVoicePrompt(string system, IReadOnlyList<VoiceHistoryMessage> messages)
        => system.Length <= 5_000 && messages.Count is >= 1 and <= 16 && messages[^1].Role == "user"
            && messages.All(message => message.Role is ("user" or "assistant") && message.Content is { Length: <= 1_500 });

    private static SessionGenerateRequest VoiceGenerateRequest(VoiceInferenceTarget target, string system,
        IReadOnlyList<VoiceHistoryMessage> messages)
    {
        bool plainSpeech = target.Provider == "codex";
        var outputInstructions = plainSpeech ? CodexVoiceOutput : VoiceDecisionSchema.PromptInstruction();
        return new(target.Model, system + "\n\n" + outputInstructions,
            JsonSerializer.Serialize(messages, JsonSerializerOptions.Web), 120, target.Effort,
            RequireToolFree: true, ResponseSchema: plainSpeech ? null : VoiceDecisionSchema);
    }

    public async Task<VoiceConversationDecision?> DecideVoiceTurnAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
    {
        var grant = _voice?.Authorize(authorization);
        if (grant?.InferenceTarget is not { } target || string.IsNullOrWhiteSpace(target.Model)
            || !ValidVoicePrompt(system, messages))
            return null;

        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.SessionToken);
        call.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            call.Token.ThrowIfCancellationRequested();
            if (string.Equals(target.Provider, "ollama-local", StringComparison.Ordinal))
            {
                var bounded = messages.Select(message => (message.Role, message.Content)).ToArray();
                var decisionText = await OllamaVoiceCompletion(target.Model, system, bounded, call.Token).ConfigureAwait(false);
                call.Token.ThrowIfCancellationRequested();
                return ReadVoiceDecision(target, decisionText);
            }
            if (_registry?.Get("ai-session")?.Providers.TryGetValue(target.Provider, out var backend) != true
                || backend is not ISessionProvider provider
                || !provider.Capabilities.HasFlag(SessionCapabilities.Generate | SessionCapabilities.ToolFreeGenerate))
                return null;
            if (await backend.GetStatusAsync(call.Token).ConfigureAwait(false) != BackendStatus.Running) return null;
            call.Token.ThrowIfCancellationRequested();
            // The same provider contract and schema validation as /ai-session/generate, without a job or transcript write.
            var request = VoiceGenerateRequest(target, system, messages);
            var result = await provider.GenerateAsync(request, call.Token).ConfigureAwait(false);
            call.Token.ThrowIfCancellationRequested();
            return result.Success && result.Isolation == SessionIsolation.VerifiedToolFree
                ? ReadVoiceDecision(target, result.Text) : null;
        }
        catch (Exception)
        {
            // Provider errors can include model input. The pipeline records only a content-free fallback stage.
            return null;
        }
    }

    internal static VoiceConversationDecision? ReadCodexVoiceDecision(string? raw)
    {
        var text = raw?.Trim();
        if (text == VoiceHandoff) return new(null);
        if (text is null) return null;

        int lineEnd = text.IndexOf('\n');
        if (lineEnd >= 0 && text[..lineEnd].TrimEnd('\r') == VoiceHandoff)
        {
            var acknowledgment = text[(lineEnd + 1)..].Trim();
            return new(null) { Acknowledgment = IsPlainVoiceText(acknowledgment, 120) ? acknowledgment : null };
        }
        return IsPlainVoiceText(text, 240) ? new(text) : null;
    }

    private static bool IsPlainVoiceText(string text, int maximumLength)
        => text.Length > 0 && text.Length <= maximumLength && text[0] is not ('{' or '[')
            && !text.Contains(VoiceHandoff, StringComparison.OrdinalIgnoreCase) && !text.Any(char.IsControl)
            && !text.Contains('`') && !text.Contains("://", StringComparison.Ordinal);

    private static VoiceConversationDecision? ReadVoiceDecision(VoiceInferenceTarget target, string? raw)
    {
        if (target.Provider == "codex") return ReadCodexVoiceDecision(raw);
        if (raw is null or { Length: > 1_500 }
            || !ResponseSchema.TryExtractJson(raw, out var json, out _)
            || VoiceDecisionSchema.Validate(json).Count != 0
            || json.EnumerateObject().Count() != 2)
            return null;

        var text = json.GetProperty("text").GetString()!.Trim();
        return json.GetProperty("route").GetString() switch
        {
            "speak" when text.Length > 0 => new(text),
            "delegate" when text.Length == 0 => new(null),
            _ => null,
        };
    }
}
