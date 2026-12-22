using System.Text.Json;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public sealed partial class CapabilityInvoker
{
    internal enum VoiceInferenceKind { Conversation, SpokenDelivery, WorkIntent }

    private const string VoiceHandoff = "__LEAF_DELEGATE__";
    private const string VoiceListen = "__LEAF_LISTEN__";
    private const string VoiceEmotionPrefix = "__LEAF_EMOTION__:";
    private static readonly Dictionary<string, VoiceEmotion> VoiceEmotions = Enum.GetValues<VoiceEmotion>()
        .ToDictionary(cue => JsonNamingPolicy.SnakeCaseLower.ConvertName(cue.ToString()));
    private static readonly string CodexEmotionOutput = $"""
        For a spoken reply, put {VoiceEmotionPrefix} followed by one value on a separate final line.
        Default to neutral. Select a voice reaction only when the voice prompt offers it.
        Allowed values: {string.Join(", ", VoiceEmotions.Keys)}. The cue line is metadata.
        """;
    private const int MaxDeliveryChars = 640;
    // The speaking prompt carries the persona (up to 3,000 characters) and the live call context.
    internal const int MaxVoiceSystemChars = 8_000;
    private static readonly ResponseSchema VoiceDecisionSchema = CreateVoiceDecisionSchema(240);
    private static readonly ResponseSchema VoiceDeliverySchema = CreateVoiceDecisionSchema(MaxDeliveryChars);

    private const string CodexVoiceOutput = """
        Write a conversational reply in one or two short plain sentences. Keep the spoken words
        free of JSON, labels, quotes around the answer, and stage directions.
        A request to remember, save, or recall information about the person is work, even if you could guess
        or give general advice. A greeting or social aside does not change the work route.
        If the request requires work, write __LEAF_DELEGATE__ on the first line and one short, natural
        acknowledgment on the second line. Make it specific to the request. Your work proceeds while the acknowledgment is spoken. Acknowledge the intent in the first person and keep
        internal session details out of speech. Avoid unverified results, invented progress, or external commitments.
        If the words were addressed to someone else, are an unfinished thought, or need no reply at all,
        write exactly __LEAF_LISTEN__ and nothing else. You keep listening and nobody hears anything.
        """;
    // One-to-one calls: a statement addressed to the agent is never "no reply at all".
    private const string CodexVoiceOutputOneToOne = """
        Write a conversational reply in one or two short plain sentences. Keep the spoken words
        free of JSON, labels, quotes around the answer, and stage directions.
        A request to remember, save, or recall information about the person is work, even if you could guess
        or give general advice. A greeting or social aside does not change the work route.
        If the request requires work, write __LEAF_DELEGATE__ on the first line and one short, natural
        acknowledgment on the second line. Make it specific to the request. Your work proceeds while the acknowledgment is spoken. Acknowledge the intent in the first person and keep
        internal session details out of speech. Avoid unverified results, invented progress, or external commitments.
        A statement, news, a story or a correction addressed to you gets a short spoken reply, even when it asks nothing.
        Only if the words were clearly addressed to someone else, or are clearly an unfinished thought,
        write exactly __LEAF_LISTEN__ and nothing else. You keep listening and nobody hears anything.
        """;
    private const string CodexDeliveryListen = """
        If the conversation has moved on so that saying this result now would interrupt or confuse it,
        write exactly __LEAF_LISTEN__ instead. The written result stays in the discussion.
        """;
    internal Func<string, string, IReadOnlyList<(string Role, string Content)>, CancellationToken, Task<string?>>
        OllamaVoiceCompletion { get; init; } =
            static (model, system, messages, ct) => OllamaVoiceResponder.CompleteAsync(model, system, messages, ct);

    private static ResponseSchema CreateVoiceDecisionSchema(int maxLength)
    {
        using var json = JsonDocument.Parse($$$"""
            {"type":"object","additionalProperties":false,"required":["route","text"],"properties":{
              "route":{"type":"string","enum":["speak","delegate","listen"]},
              "text":{"type":"string","maxLength":{{{maxLength}}}},
              "emotion":{"type":"string","enum":{{{JsonSerializer.Serialize(VoiceEmotions.Keys)}}}}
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
        LogVoiceInference(grant, target, runtime is null ? "warm_unavailable" : "warm_ready");
        return runtime is null ? null : new ReusableVoiceConversation(runtime, target, grant.SessionToken,
            stage => LogVoiceInference(grant, target, stage));
    }

    private sealed class ReusableVoiceConversation(IReusableToolFreeCompletion runtime, VoiceInferenceTarget target,
        CancellationToken sessionToken, Action<string> report) : IVoiceConversationModel
    {
        public Task<VoiceConversationDecision?> DecideAsync(string system,
            IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
            => GenerateAsync(system, messages, ct, VoiceInferenceKind.Conversation);

        public Task<VoiceConversationDecision?> ComposeDeliveryAsync(string system,
            IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
            => GenerateAsync(system, messages, ct, VoiceInferenceKind.SpokenDelivery);

        private async Task<VoiceConversationDecision?> GenerateAsync(string system,
            IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct, VoiceInferenceKind kind)
        {
            if (!ValidVoicePrompt(system, messages, kind))
            {
                report("invalid_prompt");
                return VoiceConversationDecision.NoDecision("invalid_prompt");
            }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await runtime.GenerateAsync(VoiceGenerateRequest(target, system, messages, kind), budget.Token)
                .ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            return CompleteVoiceDecision(target, result, kind, report);
        }

        public ValueTask DisposeAsync() => runtime.DisposeAsync();
    }

    private void LogVoiceInference(VoiceCallGrant grant, VoiceInferenceTarget target, string stage)
        => _log($"[voice-inference] {grant.SessionId}: stage={stage} provider={target.Provider} model={target.Model} effort={target.Effort}", null);

    private static VoiceConversationDecision? CompleteVoiceDecision(VoiceInferenceTarget target,
        SessionGenerateResult result, VoiceInferenceKind kind, Action<string> report)
    {
        if (!result.Success)
        {
            report("provider_failed");
            return VoiceConversationDecision.NoDecision("provider_error");
        }
        if (result.Isolation != SessionIsolation.VerifiedToolFree)
        {
            report("isolation_rejected");
            return VoiceConversationDecision.NoDecision("isolation_rejected");
        }
        var decision = ReadVoiceDecision(target, result.Text, kind);
        if (decision is not null) return decision;
        var reason = DiagnoseVoiceFailure(target, result.Text, kind);
        report(reason == "empty" ? "empty_reply" : "invalid_reply");
        return VoiceConversationDecision.NoDecision(reason, result.Text?.Length ?? 0);
    }

    /// <summary>Why a raw model output produced no decision. Never returns or logs the text.</summary>
    internal static string DiagnoseVoiceFailure(VoiceInferenceTarget target, string? raw, VoiceInferenceKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "empty";
        if (kind == VoiceInferenceKind.WorkIntent) return "invalid_format";
        if (target.Provider == "codex")
            return string.IsNullOrWhiteSpace(ReadCodexEmotion(raw).Text) ? "no_speech" : "invalid_format";
        if (raw.Length > 1_500 || !ResponseSchema.TryExtractJson(raw, out var json, out _)) return "unparseable";
        var schema = kind == VoiceInferenceKind.SpokenDelivery ? VoiceDeliverySchema : VoiceDecisionSchema;
        return schema.Validate(json).Count != 0 ? "schema_invalid" : "invalid_route";
    }

    private static bool ValidVoicePrompt(string system, IReadOnlyList<VoiceHistoryMessage> messages, VoiceInferenceKind kind)
        => system.Length <= MaxVoiceSystemChars && messages.Count is >= 1 and <= 16 && messages[^1].Role == "user"
            && messages.Take(messages.Count - 1).All(message => message.Role is ("user" or "assistant") && message.Content is { Length: <= 1_500 })
            && messages[^1].Content.Length <= (kind == VoiceInferenceKind.SpokenDelivery ? 4_700 : 1_500);

    internal static SessionGenerateRequest VoiceGenerateRequest(VoiceInferenceTarget target, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, VoiceInferenceKind kind)
    {
        var history = JsonSerializer.Serialize(messages, JsonSerializerOptions.Web);
        if (kind == VoiceInferenceKind.WorkIntent)
            return new(target.Model, system, history, 64, target.Effort, RequireToolFree: true);

        bool delivery = kind == VoiceInferenceKind.SpokenDelivery;
        bool plainSpeech = target.Provider == "codex";
        var schema = plainSpeech ? null : delivery ? VoiceDeliverySchema : VoiceDecisionSchema;
        var outputInstructions = schema?.PromptInstruction() ?? (delivery
            ? $"Write the complete spoken reply in one paragraph, up to {MaxDeliveryChars} characters. Return only the words to speak.\n{CodexDeliveryListen}"
            : system.Contains(VoiceCallPrompts.RoomCallMarker, StringComparison.Ordinal) ? CodexVoiceOutput : CodexVoiceOutputOneToOne);
        if (plainSpeech) outputInstructions += "\n\n" + CodexEmotionOutput;
        return new(target.Model, system + "\n\n" + outputInstructions,
            history, delivery ? 220 : 120, target.Effort,
            RequireToolFree: true, ResponseSchema: schema);
    }

    public Task<VoiceConversationDecision?> DecideVoiceTurnAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => GenerateVoiceAsync(authorization, system, messages, ct, VoiceInferenceKind.Conversation);

    public Task<VoiceConversationDecision?> ComposeVoiceDeliveryAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => GenerateVoiceAsync(authorization, system, messages, ct, VoiceInferenceKind.SpokenDelivery);

    public Task<VoiceConversationDecision?> ClassifyVoiceWorkAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => GenerateVoiceAsync(authorization, system, messages, ct, VoiceInferenceKind.WorkIntent);

    private async Task<VoiceConversationDecision?> GenerateVoiceAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct, VoiceInferenceKind kind)
    {
        var grant = _voice?.Authorize(authorization);
        if (grant?.InferenceTarget is not { } target || string.IsNullOrWhiteSpace(target.Model))
            return null;
        if (!ValidVoicePrompt(system, messages, kind))
            return VoiceConversationDecision.NoDecision("invalid_prompt");

        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.SessionToken);
        call.CancelAfter(TimeSpan.FromSeconds(kind == VoiceInferenceKind.WorkIntent ? 12 : 5));
        try
        {
            call.Token.ThrowIfCancellationRequested();
            if (string.Equals(target.Provider, "ollama-local", StringComparison.Ordinal))
            {
                var bounded = messages.Select(message => (message.Role, message.Content)).ToArray();
                var decisionText = await OllamaVoiceCompletion(target.Model, system, bounded, call.Token).ConfigureAwait(false);
                call.Token.ThrowIfCancellationRequested();
                return ReadVoiceDecision(target, decisionText, kind)
                    ?? VoiceConversationDecision.NoDecision(DiagnoseVoiceFailure(target, decisionText, kind), decisionText?.Length ?? 0);
            }
            if (_registry?.Get("ai-session")?.Providers.TryGetValue(target.Provider, out var backend) != true
                || backend is not ISessionProvider provider
                || !provider.Capabilities.HasFlag(SessionCapabilities.Generate | SessionCapabilities.ToolFreeGenerate))
                return null;
            if (await backend.GetStatusAsync(call.Token).ConfigureAwait(false) != BackendStatus.Running) return null;
            call.Token.ThrowIfCancellationRequested();
            // The same provider contract and schema validation as /ai-session/generate, without a job or transcript write.
            var request = VoiceGenerateRequest(target, system, messages, kind);
            var result = await provider.GenerateAsync(request, call.Token).ConfigureAwait(false);
            call.Token.ThrowIfCancellationRequested();
            return CompleteVoiceDecision(target, result, kind, stage => LogVoiceInference(grant, target, stage));
        }
        catch (OperationCanceledException)
        {
            // The caller's token firing is a cancel (fresh speech, session end); the call's own bound is a timeout.
            var cancelled = ct.IsCancellationRequested || grant.SessionToken.IsCancellationRequested;
            LogVoiceInference(grant, target, cancelled ? "cancelled" : "timeout");
            return VoiceConversationDecision.NoDecision(cancelled ? "cancelled" : "timeout");
        }
        catch (Exception)
        {
            // Provider errors can include model input.
            LogVoiceInference(grant, target, "provider_exception");
            return VoiceConversationDecision.NoDecision("provider_error");
        }
    }

    internal static VoiceConversationDecision? ReadCodexVoiceDecision(string? raw)
    {
        var (text, emotion) = ReadCodexEmotion(raw);
        if (text == VoiceListen) return new(null) { Listen = true, Emotion = emotion };
        if (text == VoiceHandoff) return new(null) { Emotion = emotion };
        if (text is null) return null;

        int lineEnd = text.IndexOf('\n');
        if (lineEnd >= 0 && text[..lineEnd].TrimEnd('\r') == VoiceHandoff)
        {
            var acknowledgment = text[(lineEnd + 1)..].Trim();
            return new(null) { Acknowledgment = IsPlainVoiceText(acknowledgment, 120) ? acknowledgment : null, Emotion = emotion };
        }
        if (IsPlainVoiceText(text, 240)) return new(text) { Emotion = emotion };
        return SpeechBeforeTrailingListen(text, 240) is { } spoken ? new(spoken) { Emotion = emotion } : null;
    }

    /// <summary>
    /// A good reply followed by a stray trailing <c>__LEAF_LISTEN__</c> is the reply: the token is salvaged away when it is
    /// only a trailing token and what remains is plain voice text. Null otherwise (the token elsewhere stays invalid).
    /// </summary>
    private static string? SpeechBeforeTrailingListen(string text, int maximumLength)
    {
        var trimmed = text.TrimEnd();
        if (!trimmed.EndsWith(VoiceListen, StringComparison.Ordinal)) return null;
        var rest = trimmed[..^VoiceListen.Length].TrimEnd();
        return rest.Length > 0 && IsPlainVoiceText(rest, maximumLength) ? rest : null;
    }

    private static (string? Text, VoiceEmotion Emotion) ReadCodexEmotion(string? raw)
    {
        var text = raw?.Trim();
        if (text is null) return (null, VoiceEmotion.Neutral);

        int marker = text.LastIndexOf(VoiceEmotionPrefix, StringComparison.Ordinal);
        if (marker < 0 || (marker > 0 && !char.IsWhiteSpace(text[marker - 1])))
            return (text, VoiceEmotion.Neutral);

        var value = text[(marker + VoiceEmotionPrefix.Length)..].Trim();
        // An inline marker is metadata only when it ends in a recognized emotion.
        if (marker > 0 && text[marker - 1] != '\n' && !VoiceEmotions.ContainsKey(value))
            return (text, VoiceEmotion.Neutral);

        return (text[..marker].TrimEnd(), ParseVoiceEmotion(value));
    }

    private static VoiceEmotion ParseVoiceEmotion(string? value)
        => value is not null && VoiceEmotions.TryGetValue(value, out var emotion) ? emotion : VoiceEmotion.Neutral;

    private static bool IsPlainVoiceText(string text, int maximumLength)
        => text.Length > 0 && text.Length <= maximumLength && text[0] is not ('{' or '[')
            && !text.Contains(VoiceHandoff, StringComparison.OrdinalIgnoreCase)
            && !text.Contains(VoiceListen, StringComparison.OrdinalIgnoreCase)
            && !text.Contains(VoiceEmotionPrefix, StringComparison.OrdinalIgnoreCase) && !text.Any(char.IsControl)
            && !text.Contains('`') && !text.Contains("://", StringComparison.Ordinal);

    internal static VoiceConversationDecision? ReadVoiceDecision(VoiceInferenceTarget target, string? raw, VoiceInferenceKind kind)
    {
        if (kind == VoiceInferenceKind.WorkIntent)
        {
            var intent = raw?.Trim();
            return intent is { Length: > 0 and <= 32 } ? new(intent) : null;
        }

        bool delivery = kind == VoiceInferenceKind.SpokenDelivery;
        if (target.Provider == "codex")
        {
            if (!delivery) return ReadCodexVoiceDecision(raw);
            var (spoken, emotion) = ReadCodexEmotion(raw);
            if (spoken == VoiceListen) return new(null) { Listen = true, Emotion = emotion };
            if (spoken is not null && IsPlainVoiceText(spoken, MaxDeliveryChars)) return new(spoken) { Emotion = emotion };
            return spoken is not null && SpeechBeforeTrailingListen(spoken, MaxDeliveryChars) is { } salvaged
                ? new(salvaged) { Emotion = emotion } : null;
        }

        var schema = delivery ? VoiceDeliverySchema : VoiceDecisionSchema;
        if (raw is null or { Length: > 1_500 }
            || !ResponseSchema.TryExtractJson(raw, out var json, out _)
            || schema.Validate(json).Count != 0)
            return null;

        var text = json.GetProperty("text").GetString()!.Trim();
        var tone = json.TryGetProperty("emotion", out var value) ? ParseVoiceEmotion(value.GetString()) : VoiceEmotion.Neutral;
        return json.GetProperty("route").GetString() switch
        {
            "speak" when text.Length > 0 => new(text) { Emotion = tone },
            "delegate" when text.Length == 0 => new(null) { Emotion = tone },
            "listen" when text.Length == 0 => new(null) { Listen = true, Emotion = tone },
            _ => null,
        };
    }
}
