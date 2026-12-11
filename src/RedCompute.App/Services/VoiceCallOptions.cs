using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

internal sealed record VoiceSpeechChoice(string Id, string Name, string? UnavailableReason, string? DefaultVoice);
internal sealed record VoiceProviderChoice(string Id, string Name, string? UnavailableReason, string DefaultVoice,
    string? DefaultSpeechProvider, VoiceSpeechChoice[]? SpeechProviders, string? DefaultListeningLanguage = null)
{
    public string[]? TalkQualityTiers { get; init; }
}
internal sealed record VoiceCallChoices(string? DefaultProvider, VoiceProviderChoice[] Providers)
{
    public string? DefaultQualityTier { get; init; }
    public QualityTier[]? QualityTiers { get; init; }
}
internal sealed record VoiceSpeechRoute(string Reference, IBackendProvider Backend);

internal static class VoiceCallOptions
{
    internal const string DefaultTalkQualityTier = "fast";

    public static async Task<VoiceCallChoices> ReadAsync(CapabilityRegistry registry, CancellationToken ct,
        QualityModeService? qualityModes = null)
    {
        var voiceEntry = registry.Get("voice-session");
        if (voiceEntry is null) return new(null, []);
        var tiers = qualityModes?.GetTiers().ToArray();
        var choices = new List<VoiceProviderChoice>();
        foreach (var backend in voiceEntry.Providers.Values)
        {
            if (backend is not IVoiceSessionProvider provider) continue;
            var reason = await UnavailableAsync(registry, "voice-session", backend, ct);
            if (provider is not IVoicePipelineOptions pipeline)
            {
                choices.Add(new(provider.VoiceProviderId, backend.Name, reason, provider.DefaultVoice, null, null));
                continue;
            }

            var stt = registry.Get("stt") is { } sttEntry
                ? CapabilityPreflight.FindProviderByReference(sttEntry, pipeline.SpeechToTextProvider) : null;
            reason ??= stt is not IPluginProvider { IsProxy: true }
                ? "Configure a local speech-to-text provider in Voice Pipeline settings."
                : await UnavailableAsync(registry, "stt", stt, ct);
            var speech = new List<VoiceSpeechChoice>();
            string? defaultSpeech = null;
            if (registry.Get("tts") is { } tts)
            {
                foreach (var (name, engine) in tts.Providers)
                {
                    var id = tts.Config.Providers.GetValueOrDefault(name)?.EntitySlug ?? name;
                    var isDefault = pipeline.DefaultSpeechProvider == id || pipeline.DefaultSpeechProvider == name;
                    if (isDefault) defaultSpeech = id;
                    var issue = !SupportsLiveSpeech(engine) ? "This provider does not support live synthesis."
                        : ResolveSpeech(registry, pipeline, id) is null ? "Allow this provider in Voice Pipeline settings."
                        : await UnavailableAsync(registry, "tts", engine, ct);
                    speech.Add(new(id, engine.Name, issue, isDefault && engine is IPluginProvider { IsProxy: true }
                        ? provider.DefaultVoice : null));
                }
            }
            var target = provider.InferenceTarget;
            choices.Add(new(provider.VoiceProviderId, backend.Name, reason, provider.DefaultVoice, defaultSpeech,
                [.. speech], pipeline.DefaultListeningLanguage)
            {
                TalkQualityTiers = tiers?.Where(tier => ResolveTalkTarget(registry, qualityModes, target, tier.Slug) is not null)
                    .Select(tier => tier.Slug).ToArray(),
            });
        }
        return new((voiceEntry.ActiveProvider as IVoiceSessionProvider)?.VoiceProviderId, [.. choices])
        {
            DefaultQualityTier = qualityModes?.DefaultTierSlug,
            QualityTiers = tiers,
        };
    }

    internal static VoiceInferenceTarget? ResolveTalkTarget(CapabilityRegistry registry, QualityModeService? qualityModes,
        VoiceInferenceTarget? configured, string tier)
    {
        if (configured is null || qualityModes is null
            || registry.Get("ai-session")?.Providers.GetValueOrDefault(configured.Provider) is not ISessionProvider backend
            || !backend.Capabilities.HasFlag(SessionCapabilities.Generate | SessionCapabilities.ToolFreeGenerate)
            || !qualityModes.TryResolveRequested(tier, configured.Provider, out var mode, out _)
            || mode?.Model is not { Length: > 0 } model)
            return null;

        return new(configured.Provider, model, mode.Effort);
    }

    public static VoiceSpeechRoute? ResolveSpeech(CapabilityRegistry registry, IVoicePipelineOptions pipeline, string id)
    {
        if (registry.Get("tts") is not { } entry || CapabilityPreflight.FindProviderByReference(entry, id) is not { } engine
            || !SupportsLiveSpeech(engine)) return null;
        if (pipeline.AllowsSpeechProvider(id)) return new(id, engine);
        foreach (var (name, backend) in entry.Providers)
        {
            if (!ReferenceEquals(engine, backend)) continue;
            if (pipeline.AllowsSpeechProvider(name)) return new(name, engine);
            var slug = entry.Config.Providers.GetValueOrDefault(name)?.EntitySlug;
            if (slug is not null && pipeline.AllowsSpeechProvider(slug)) return new(slug, engine);
        }
        return null;
    }

    private static bool SupportsLiveSpeech(IBackendProvider provider)
        => provider is IPluginProvider { IsProxy: true } or ILiveSpeechSynthesis;

    public static async Task<string?> UnavailableAsync(CapabilityRegistry registry, string capability,
        IBackendProvider provider, CancellationToken ct)
    {
        if (capability == "tts" && provider is ILiveSpeechSynthesis { LiveSpeechConfigured: false })
            return $"Configure credentials for {provider.Name} in Extensions.";
        if (registry.Get(capability)?.IsSleeping == true) return $"Wake {capability} in Extensions.";
        var status = await CapabilityPreflight.AdmitAsync(registry, provider, ct);
        return status == BackendStatus.Running ? null : $"{provider.Name} is {status.ToString().ToLowerInvariant()}. Check Extensions.";
    }
}
