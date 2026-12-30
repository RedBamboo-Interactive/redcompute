using System.Text.Json;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>What a call of the speech capabilities gave: the content, or a stable code (never a message of the call).</summary>
internal sealed record SttOutcome(IReadOnlyList<(string? Text, double NoSpeechProb)>? Segments, string? ErrorCode)
{
    public bool Ok => ErrorCode is null;
}

/// <summary>One non-overlapping phrase already submitted for recognition during the open microphone turn.</summary>
internal sealed record SttPrefix(int EndSample, Task<SttOutcome> Recognition, SttPrefix? Previous);

/// <summary>A provisional snapshot of audio after an already recognized quiet prefix.</summary>
internal sealed record SttPreview(int EndSample, SttPrefix? Prefix, Task<SttOutcome> Recognition);

/// <summary>
/// The pipeline's side of <see cref="IVoiceCapabilityCalls"/>, for one voice session: speech to text and text to
/// speech with the session's authorization, with each provider named exactly (there is no fallback to the active
/// provider of the capability, which could be a cloud service).
/// </summary>
internal sealed class SpeechCapabilities
{
    private readonly IVoiceCapabilityCalls _calls;
    private readonly VoiceCallAuthorization _authorization;
    private readonly VoicePipelineSettings _settings;
    private readonly string _ttsProvider;
    // Optional previews and quiet prefixes share one lane and never wait. Final recognition has its own lane, so a
    // slow final decode of one turn does not queue the next turn's final behind it inside the pipeline.
    private readonly SemaphoreSlim _recognizer = new(1);
    private readonly SemaphoreSlim _finals = new(FinalLanes);
    private const int FinalLanes = 2;
    private int _finalsRunning;
    private readonly bool _parallelFinals;
    public string InitialVoice { get; }

    public SpeechCapabilities(IVoiceCapabilityCalls calls, VoiceCallAuthorization authorization,
        VoicePipelineSettings settings, string ttsProvider, string voice, bool parallelFinals = false)
    {
        _parallelFinals = parallelFinals;
        _calls = calls;
        _authorization = authorization;
        _settings = settings;
        _ttsProvider = ttsProvider;
        InitialVoice = voice;
    }

    public SttPrefix? StartQuietPrefix(TurnDetector detector, SttPrefix? previous, CancellationToken ct, string? language = null)
    {
        // Only the configured local faster-whisper gets partial microphone turns.
        if (_settings.SttProvider != "stt-local" || ct.IsCancellationRequested) return null;
        int start = previous?.EndSample ?? 0;
        int end = detector.QuietPrefixSamples;
        int minimum = Math.Max(300, _settings.MinSpeechMs) * TurnDetector.SampleRate / 1000;
        if (end - start < minimum || (previous is not null &&
            (!previous.Recognition.IsCompletedSuccessfully || !HasSpeech(previous.Recognition.Result)))) return null;
        if (Volatile.Read(ref _finalsRunning) != 0 || !_recognizer.Wait(0)) return null;

        var pcm = detector.CopySpeechSlice(start, end);
        var work = Task.Run(() => TranscribeAcquiredAsync(pcm, Math.Min(2500, _settings.SttTimeoutMs), ct, language));
        return new(end, work, previous);
    }

    public SttPreview? StartPreview(TurnDetector detector, SttPrefix? prefix, CancellationToken ct, string? language = null)
    {
        if (_settings.SttProvider != "stt-local" || ct.IsCancellationRequested) return null;
        int end = detector.CapturedSamples;
        if (prefix is not null &&
            (!prefix.Recognition.IsCompletedSuccessfully || !HasSpeech(prefix.Recognition.Result))) prefix = null;
        int start = prefix?.EndSample ?? 0;
        if (end <= start || Volatile.Read(ref _finalsRunning) != 0 || !_recognizer.Wait(0)) return null;
        var pcm = detector.CopySpeechSlice(start, end);
        var recognition = Task.Run(() => TranscribeAcquiredAsync(pcm, Math.Min(2000, _settings.SttTimeoutMs), ct, language, preview: true));
        return new(end, prefix, recognition);
    }

    public static string PreviewText(SttPrefix? prefix,
        IReadOnlyList<(string? Text, double NoSpeechProb)>? tail = null)
    {
        var ordered = new Stack<SttPrefix>();
        for (var part = prefix; part is not null; part = part.Previous) ordered.Push(part);
        var segments = new List<(string? Text, double NoSpeechProb)>();
        foreach (var part in ordered)
        {
            if (!part.Recognition.IsCompletedSuccessfully || !HasSpeech(part.Recognition.Result)) return "";
            segments.AddRange(part.Recognition.Result.Segments!);
        }
        if (tail is not null) segments.AddRange(tail);
        return GhostFilter.Filter(segments).Text;
    }

    public async Task<SttOutcome> TranscribeAsync(short[] pcm16k, SttPrefix? prefix, CancellationToken ct,
        Action<int, string>? onPrefix = null, string? language = null, Action<string>? onStage = null)
    {
        if (prefix is not null && prefix.EndSample <= pcm16k.Length)
        {
            var ordered = new Stack<SttPrefix>();
            for (var item = prefix; item is not null; item = item.Previous) ordered.Push(item);
            var segments = new List<(string? Text, double NoSpeechProb)>();
            bool usable = true;
            foreach (var item in ordered)
            {
                if (!item.Recognition.IsCompleted) onStage?.Invoke("stt_prefix_wait");
                var result = await item.Recognition.WaitAsync(ct).ConfigureAwait(false);
                if (!HasSpeech(result))
                {
                    usable = false;
                    break;
                }
                segments.AddRange(result.Segments!);
                if (item.EndSample < pcm16k.Length)
                    onPrefix?.Invoke(item.EndSample, GhostFilter.Filter(segments).Text);
            }
            if (usable && prefix.EndSample == pcm16k.Length) return new(segments, null);
            if (usable)
            {
                onStage?.Invoke("stt_tail_start");
                var tail = await TranscribeWholeAsync(pcm16k[prefix.EndSample..], ct, language, onStage).ConfigureAwait(false);
                if (HasSpeech(tail))
                {
                    segments.AddRange(tail.Segments!);
                    return new(segments, null);
                }
            }
        }
        onStage?.Invoke("stt_whole_start");
        return await TranscribeWholeAsync(pcm16k, ct, language, onStage).ConfigureAwait(false);
    }

    private static bool HasSpeech(SttOutcome outcome)
        => outcome is { Ok: true, Segments: { } segments } && GhostFilter.Filter(segments).Text.Length != 0;

    private async Task<SttOutcome> TranscribeWholeAsync(short[] pcm16k, CancellationToken ct, string? language,
        Action<string>? onStage)
    {
        if (!_parallelFinals)
        {
            // Calls without a conversation keep a single recognition lane shared with previews and prefixes.
            await _recognizer.WaitAsync(ct).ConfigureAwait(false);
            return await TranscribeAcquiredAsync(pcm16k, _settings.SttTimeoutMs, ct, language).ConfigureAwait(false);
        }
        if (!_finals.Wait(0))
        {
            onStage?.Invoke("stt_final_queued");
            await _finals.WaitAsync(ct).ConfigureAwait(false);
        }
        Interlocked.Increment(ref _finalsRunning);
        try
        {
            onStage?.Invoke("stt_decode_start");
            return await InvokeTranscriptionAsync(pcm16k, _settings.SttTimeoutMs, ct, language).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _finalsRunning);
            _finals.Release();
        }
    }

    private async Task<SttOutcome> TranscribeAcquiredAsync(short[] pcm16k, int timeoutMs, CancellationToken ct, string? language,
        bool preview = false)
    {
        try { return await InvokeTranscriptionAsync(pcm16k, timeoutMs, ct, language, preview).ConfigureAwait(false); }
        finally { _recognizer.Release(); }
    }

    /// <summary>
    /// The listening language is a preference, not an order: a recognizer forced to one language translates speech in
    /// another. The speech decides, and the preference settles a detection that is too unsure to trust.
    /// </summary>
    private async Task<SttOutcome> InvokeTranscriptionAsync(short[] pcm16k, int timeoutMs, CancellationToken ct, string? language,
        bool preview = false)
    {
        var preferred = language ?? _settings.SttLanguage;
        var audio = Convert.ToBase64String(Wav.Encode(pcm16k, TurnDetector.SampleRate));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        var detected = await InvokeRecognizerAsync(audio, "auto", preview, timeout.Token, ct).ConfigureAwait(false);
        if (!detected.Unsure(preferred)) return detected.Outcome;
        var settled = await InvokeRecognizerAsync(audio, preferred, preview, timeout.Token, ct).ConfigureAwait(false);
        return settled.Outcome.Ok ? settled.Outcome : detected.Outcome;
    }

    private sealed record Recognition(SttOutcome Outcome, string? Language = null, double Probability = 1)
    {
        /// <summary>
        /// Measured on faster-whisper large-v3-turbo with English and French clips: every wrong guess was on a scrap
        /// under 0.8 s and stayed at 0.76 or below. Longer speech was always right, nearly always at 0.84 or above.
        /// </summary>
        private const double TrustedProbability = 0.8;

        public bool Unsure(string preferred)
            => !string.Equals(preferred, "auto", StringComparison.OrdinalIgnoreCase)
                && Language is not null
                && !string.Equals(Language, preferred, StringComparison.OrdinalIgnoreCase)
                && (Probability < TrustedProbability || !VoiceSessionLanguages.CanListen(Language))
                && HasSpeech(Outcome);
    }

    private async Task<Recognition> InvokeRecognizerAsync(string audio, string language, bool preview, CancellationToken budget, CancellationToken ct)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["audio_base64"] = audio,
            ["language"] = language,
            ["vad_filter"] = true,
        };
        if (preview) parameters["preview"] = true;
        var invocation = new EphemeralInvocation
        {
            CapabilitySlug = "stt",
            ProviderName = _settings.SttProvider,
            Authorization = _authorization,
            Parameters = parameters,
        };
        EphemeralResult result;
        try { result = await _calls.InvokeEphemeralAsync(invocation, budget).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(new(null, "stt_timeout")); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(new(null, EphemeralErrorCodes.InternalError)); }
        if (!result.Success) return new(new(null, result.ErrorCode));
        try
        {
            using var doc = JsonDocument.Parse(result.Data);
            var segments = new List<(string?, double)>();
            if (doc.RootElement.TryGetProperty("segments", out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var s in array.EnumerateArray())
                    segments.Add((s.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                        s.TryGetProperty("no_speech_prob", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0));
            else if (doc.RootElement.TryGetProperty("text", out var whole) && whole.ValueKind == JsonValueKind.String)
                segments.Add((whole.GetString(), 0));
            var heard = doc.RootElement.TryGetProperty("language", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() : null;
            var probability = doc.RootElement.TryGetProperty("language_probability", out var sure) && sure.ValueKind == JsonValueKind.Number
                ? sure.GetDouble() : 1;
            return new(new(segments, null), heard, probability);
        }
        catch (JsonException) { return new(new(null, "stt_bad_response")); }
    }

    /// <summary>Opens the streamed synthesis of one sentence. The caller reads and disposes the stream (disposing cuts the call).</summary>
    /// <param name="performed">The same sentence with its cues. Only the provider knows if its model performs them, so it gets both.</param>
    public async Task<EphemeralStream> OpenSpeechAsync(string text, string voice, CancellationToken ct,
        VoiceEmotion emotion = VoiceEmotion.Neutral, string? language = null, string? performed = null)
    {
        bool performs = performed is not null && _ttsProvider == "elevenlabs";
        // A cue alone has no words: nothing for a provider that can only read them.
        if (text.Length == 0 && !performs) return new EphemeralStream { ErrorCode = EphemeralErrorCodes.ValidationFailed };
        var parameters = new Dictionary<string, object?>
        {
            ["text"] = text.Length == 0 ? "…" : text, // the capability requires a text; it has no word to read
            ["voice"] = voice,
            ["language"] = language ?? _settings.TtsLanguage,
            ["stream"] = true,
        };
        if (emotion != VoiceEmotion.Neutral &&
            (_ttsProvider == "elevenlabs" || (_ttsProvider is "tts-local" or "local-wsl" && emotion.ReactionTag() is null)))
            parameters["emotion"] = emotion.ToString().ToLowerInvariant();
        if (performs) parameters["expressiveText"] = performed;
        var invocation = new EphemeralInvocation
        {
            CapabilitySlug = "tts",
            ProviderName = _ttsProvider,
            Authorization = _authorization,
            Parameters = parameters,
        };
        return await _calls.InvokeEphemeralStreamAsync(invocation, ct).ConfigureAwait(false);
    }
}
