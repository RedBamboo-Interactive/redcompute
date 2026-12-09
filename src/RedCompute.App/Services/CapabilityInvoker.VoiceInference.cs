using System.Text.Json;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public sealed partial class CapabilityInvoker
{
    private static readonly ResponseSchema VoiceDecisionSchema = CreateVoiceDecisionSchema();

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

    public async Task<VoiceConversationDecision?> DecideVoiceTurnAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
    {
        var grant = _voice?.Authorize(authorization);
        if (grant?.InferenceTarget is not { } target || string.IsNullOrWhiteSpace(target.Model)
            || system.Length > 5_000 || messages.Count is < 1 or > 16 || messages[^1].Role != "user"
            || messages.Any(m => m.Role is not ("user" or "assistant") || m.Content.Length > 1_500)
            || _registry?.Get("ai-session")?.Providers.TryGetValue(target.Provider, out var backend) != true
            || backend is not ISessionProvider provider
            || !provider.Capabilities.HasFlag(SessionCapabilities.Generate | SessionCapabilities.ToolFreeGenerate))
            return null;

        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.SessionToken);
        call.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (await backend.GetStatusAsync(call.Token).ConfigureAwait(false) != BackendStatus.Running) return null;
            call.Token.ThrowIfCancellationRequested();
            // The same provider contract and schema validation as /ai-session/generate, without a job or transcript write.
            var request = new SessionGenerateRequest(target.Model, system + "\n\n" + VoiceDecisionSchema.PromptInstruction(),
                JsonSerializer.Serialize(messages, JsonSerializerOptions.Web), 120, target.Effort,
                RequireToolFree: true, ResponseSchema: VoiceDecisionSchema);
            var result = await provider.GenerateAsync(request, call.Token).ConfigureAwait(false);
            call.Token.ThrowIfCancellationRequested();
            return ReadVoiceDecision(result);
        }
        catch (Exception)
        {
            // Provider errors can include model input. The pipeline records only a content-free fallback stage.
            return null;
        }
    }

    internal static VoiceConversationDecision? ReadVoiceDecision(SessionGenerateResult result)
    {
        if (!result.Success || result.Isolation != SessionIsolation.VerifiedToolFree
            || result.Text is null or { Length: > 1_500 }
            || !ResponseSchema.TryExtractJson(result.Text, out var json, out _)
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
