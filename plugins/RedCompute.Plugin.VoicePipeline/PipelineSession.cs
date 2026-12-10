using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>What the pipeline counted, for tests and measures. Numbers only.</summary>
internal sealed record PipelineMetrics(int Delegations, int Interrupts, int StaleUpdatesIgnored, int SentencesSpoken,
    int SpeechFailures, int TranscriptionFailures, int RateLimited, bool Closed);

/// <summary>
/// One voice session of the pipeline: the user's turns, detected on the energy of the microphone, are transcribed
/// (STT), sent to Nova as a delegation, and Nova's replies are said (TTS) a sentence at a time.
/// <para>
/// Rules that keep it safe inside RedCompute's process and its coordinator:
/// every event goes through one queue and one pump (<c>onEvent</c> is awaited by the pump only, never by a caller, so
/// <see cref="OnDelegationUpdate"/> returns at once while the coordinator holds its gate); every background task goes
/// through <see cref="Safe"/> and a failure closes the session with an <c>error</c> event; closing is idempotent.
/// </para>
/// </summary>
internal sealed class PipelineSession
{
    private enum ItemKind { Filler, Acknowledgment, Progress, Spoken }

    private sealed class SpeechItem
    {
        public required ItemKind Kind { get; init; }
        public required IReadOnlyList<string> Sentences { get; init; }
        /// <summary>Whether each sentence said is reported as <c>session.output_transcript.delta</c> (a filler is audio only).</summary>
        public required bool Delta { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required int Epoch { get; init; }
        public required string Voice { get; init; }
        public required string CaptionId { get; init; }
        public string? DelegationId { get; init; }
        public string? UtteranceId { get; init; }
        public string? UpdateId { get; init; }
        public bool IsAnswer { get; init; }
        public Task<short[]?>? Precomputed { get; init; }
        public ChannelReader<short[]>? Prepared { get; set; }
        public long PlayedAtStart { get; set; }
    }

    private sealed class Delegation
    {
        public required string Id { get; init; }
        public required string UtteranceId { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public string Voice { get; set; } = "";
        public volatile bool Answered;
        public bool FillerSpoken, ThinkingSpoken, AcknowledgmentStarted, ProgressRequested;
        public CancellationTokenSource? ProgressRouting { get; set; }
        public CancellationTokenSource? FinalRouting { get; set; }
        public HashSet<string> Updates { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string>? PendingAnswer { get; set; }
    }

    private sealed class TtsFailure(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    private static readonly HashSet<string> FatalCodes = new(StringComparer.Ordinal)
    {
        EphemeralErrorCodes.SessionNotAuthorized, EphemeralErrorCodes.CapabilityNotAllowed,
        EphemeralErrorCodes.ProviderNotFound, EphemeralErrorCodes.ProviderNotSupported, EphemeralErrorCodes.ValidationFailed,
    };

    private readonly string _id;
    private readonly VoicePipelineSettings _settings;
    private readonly IVoicePeer _peer;
    private readonly SpeechCapabilities _speech;
    private string _nextVoice;
    private readonly Func<VoiceProviderEvent, Task> _onEvent;
    private readonly Action<string> _log;
    private readonly Action<string, string, DateTimeOffset>? _trace;
    private readonly PipelineConversation? _conversation;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _life = new();
    private readonly Channel<OutgoingEvent> _events = Channel.CreateUnbounded<OutgoingEvent>(new() { SingleReader = true });
    private readonly Channel<short[]> _rx = Channel.CreateBounded<short[]>(new BoundedChannelOptions(150) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<TurnJob> _turns = Channel.CreateBounded<TurnJob>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<SpeechItem> _speechQueue = Channel.CreateUnbounded<SpeechItem>(new() { SingleReader = true });
    private readonly Channel<(string DelegationId, VoiceDelegationUpdate Update)> _updates = Channel.CreateUnbounded<(string, VoiceDelegationUpdate)>(new() { SingleReader = true });
    private readonly TurnDetector _detector;
    private readonly object _state = new();
    private readonly List<SpeechItem> _fillers = new();
    private readonly List<SpeechItem> _pendingCaptions = new();
    private readonly Queue<long> _delegationTimes = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _tasks = new();
    private Task _pump = Task.CompletedTask;
    private Task<short[]?>? _waitAudio;
    // One barge-in per stretch of speech: the voice stays "speaking" for a few frames after the cut (the item unwinds), and the
    // user's voice goes on, so without the latch every frame would interrupt again. Re-armed when an item starts to play.
    private int _bargeInLatch;
    private Delegation? _active;
    private readonly Dictionary<string, Delegation> _hybridDelegations = new(StringComparer.Ordinal);
    private CancellationTokenSource? _routing;
    private SpeechItem? _current;
    private VoiceBackendUpdate? _pendingBackendSpeak;
    private readonly HashSet<string> _seenBackendUpdates = new(StringComparer.Ordinal);
    private readonly VoicePhrasing _phrasing;
    private string WaitPhrase => _settings.WaitPhrase == Phrases.Wait ? _phrasing.Wait : _settings.WaitPhrase;
    private int _seq, _captionSeq, _delegationSeq, _epoch, _busy, _queuedItems, _turnBusy, _closeStarted;
    private int _sttFailStreak, _ttsFailStreak;
    private long _audioFrames, _lastVoicedMs, _lastRateLimitedMs = -1_000_000;
    private DateTimeOffset _lastVoiced;
    private int _delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures, _rateLimited;

    private sealed record TurnJob(string UtteranceId, DetectedTurn Turn, long StartMs, long EndMs,
        DateTimeOffset LastVoicedAt, SttPrefix? Prefix);

    private sealed record OutgoingEvent(VoiceProviderEvent Event, string? CaptionId, bool CaptionFinal, string? Reason);

    public PipelineSession(string id, VoicePipelineSettings settings, IVoicePeer peer, SpeechCapabilities speech,
        Func<VoiceProviderEvent, Task> onEvent, Action<string> log, Action<string, string, DateTimeOffset>? trace = null,
        PipelineConversation? conversation = null)
    {
        _id = id;
        _settings = settings;
        _phrasing = VoicePhrasing.ForLanguage(settings.ReplyLanguage);
        _peer = peer;
        _speech = speech;
        _nextVoice = speech.InitialVoice;
        _onEvent = onEvent;
        _log = log;
        _trace = trace;
        _conversation = conversation;
        _detector = new TurnDetector
        {
            ThresholdDbfs = settings.VadThresholdDbfs, HoldMs = settings.VadHoldMs, SilenceMs = settings.SilenceMs,
            MinSpeechMs = settings.MinSpeechMs, MaxTurnMs = settings.MaxTurnMs,
        };
        peer.OnAudioFrame = frame => _rx.Writer.TryWrite(frame);
        peer.OnOpened = () => Safe.Run(HandleOpened, log);
        peer.OnFailed = code => _ = Safe.RunAsync(() => FailAsync(code, "The voice connection was lost"), log);
    }

    public string Id => _id;
    public Task Closed => _closed.Task;
    public bool IsClosing => Volatile.Read(ref _closeStarted) != 0;

    public bool TrySetNextVoice(string voice)
    {
        lock (_state)
        {
            if (IsClosing) return false;
            _nextVoice = voice;
            return true;
        }
    }

    public PipelineMetrics Metrics => new(_delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures,
        _rateLimited, _closed.Task.IsCompleted);

    private void Mark(string name, string? utteranceId = null, long? atMs = null, string? speechId = null,
        string? delegationId = null)
    {
        try { _trace?.Invoke(_id, name, DateTimeOffset.UtcNow); } catch { }
        _log($"[voice-pipeline] {_id}: stage={name} elapsedMs={atMs ?? _clock.ElapsedMilliseconds} "
            + $"utteranceId={utteranceId ?? "-"} speechId={speechId ?? "-"} delegationId={delegationId ?? "-"}");
    }

    // ---- life ----

    public void Start()
    {
        _conversation?.Start(_life.Token);
        _pump = Run("events", PumpAsync);
        _tasks.Add(Run("rx", RxLoopAsync));
        _tasks.Add(Run("turns", TurnLoopAsync));
        _tasks.Add(Run("speech", SpeechLoopAsync));
        _tasks.Add(Run("updates", UpdateLoopAsync));
        _tasks.Add(Run("backend", BackendLoopAsync));
        _tasks.Add(Run("limits", LimitsAsync));
    }

    private Task Run(string name, Func<Task> body) => DetachedWork.Start(async () =>
    {
        try { await body().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log($"[voice-pipeline] {_id}: task {name} failed ({ex.GetType().Name})");
            if (!IsClosing) _ = Safe.RunAsync(() => FailAsync("internal_error", "The voice pipeline failed"), _log);
        }
    });

    private void HandleOpened()
    {
        if (!_opened.TrySetResult()) return;
        Emit("session.started");
        // Warm the voice: the waiting phrase is synthesized now, so it costs nothing when it is needed.
        var wait = WaitPhrase;
        _waitAudio = Task.Run(async () =>
        {
            try { return await SynthesizeAsync(wait, _speech.InitialVoice, _life.Token).ConfigureAwait(false); }
            catch { return null; }
        });
    }

    private async Task LimitsAsync()
    {
        var connect = Task.Delay(_settings.ConnectTimeoutMs, _life.Token);
        var first = await Task.WhenAny(connect, _opened.Task);
        if (_life.IsCancellationRequested) return;
        if (first == connect && !_opened.Task.IsCompleted)
        {
            await FailAsync("connect_timeout", "The voice connection did not open");
            return;
        }
        await Task.Delay(TimeSpan.FromMinutes(_settings.MaxSessionMinutes), _life.Token);
        await CloseAsync(); // the end of life, not an error
    }

    // ---- events ----

    private void Emit(string type, string? delta = null, long? startMs = null, long? endMs = null, string? delegationId = null,
        long? offsetMs = null, string? errorCode = null, string? errorMessage = null, string? clientEventId = null,
        string? captionId = null, bool captionFinal = false, string? captionReason = null, string? utteranceId = null,
        string? speechId = null, string? updateId = null)
    {
        var evt = new VoiceProviderEvent(type, $"{_id}-{Interlocked.Increment(ref _seq)}", delta, startMs, endMs, delegationId,
            offsetMs, errorCode, errorMessage, clientEventId)
        {
            UtteranceId = utteranceId,
            SpeechId = speechId,
            UpdateId = updateId,
            TranscriptFinal = captionFinal,
            TranscriptReason = captionReason,
        };
        _events.Writer.TryWrite(new OutgoingEvent(evt, captionId, captionFinal, captionReason));
    }

    private async Task PumpAsync()
    {
        await foreach (var outgoing in _events.Reader.ReadAllAsync())
        {
            var evt = outgoing.Event;
            Safe.Run(() => _peer.SendText(Serialize(evt, outgoing.CaptionId, outgoing.CaptionFinal, outgoing.Reason)), _log);
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception ex) { _log($"[voice-pipeline] {_id}: the host refused {evt.Type} ({ex.GetType().Name})"); }
        }
    }

    /// <summary>The event as the browser reads it on the data channel: the GPT-Live shapes.</summary>
    internal static string Serialize(VoiceProviderEvent evt, string? captionId = null, bool captionFinal = false, string? reason = null)
    {
        var fields = new Dictionary<string, object?> { ["type"] = evt.Type, ["event_id"] = evt.EventId };
        switch (evt.Type)
        {
            case "session.input_transcript.delta":
            case "session.output_transcript.delta":
                fields["delta"] = evt.Delta;
                if (evt.StartMs is { } s) fields["start_ms"] = s;
                if (evt.EndMs is { } e) fields["end_ms"] = e;
                break;
            case "session.delegation.created":
                fields["delegation"] = new { id = evt.DelegationId };
                if (evt.OffsetMs is { } o) fields["offset_ms"] = o;
                break;
            case "session.delegation.update.accepted":
                fields["client_event_id"] = evt.ClientEventId;
                break;
            case "error":
                fields["error"] = new { code = evt.ErrorCode, message = evt.ErrorMessage, client_event_id = evt.ClientEventId };
                break;
        }
        if (captionId is not null) fields["caption_id"] = captionId;
        if (captionFinal) fields["caption_final"] = true;
        if (reason is not null) fields["caption_reason"] = reason;
        if (evt.UtteranceId is not null) fields["utterance_id"] = evt.UtteranceId;
        if (evt.DelegationId is not null && evt.Type != "session.delegation.created")
            fields["delegation_id"] = evt.DelegationId;
        return JsonSerializer.Serialize(fields);
    }

    // ---- closing ----

    /// <summary>Idempotent: a second call waits for the first.</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
        {
            try { await _closed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch (TimeoutException) { }
            return;
        }
        try
        {
            bool channelOpen = _opened.Task.IsCompleted;
            Interrupt("closed", countAsBargeIn: false);
            Emit("session.closed");
            _events.Writer.TryComplete();
            try { _life.Cancel(); } catch (ObjectDisposedException) { }
            // The pump delivers session.closed to the coordinator and to the browser; do not wait for a stuck host forever.
            await Task.WhenAny(_pump, Task.Delay(3000)).ConfigureAwait(false);
            if (channelOpen) await Task.Delay(100).ConfigureAwait(false); // let the last message leave the data channel
            Safe.Run(_peer.Dispose, _log);
            await Task.WhenAny(Task.WhenAll(_tasks), Task.Delay(2000)).ConfigureAwait(false);
            if (_conversation is not null)
                await _conversation.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { _log($"[voice-pipeline] {_id}: closing failed ({ex.GetType().Name})"); }
        finally { _closed.TrySetResult(); }
    }

    /// <summary>An error closes the session: an <c>error</c> event, then <c>session.closed</c>.</summary>
    private async Task FailAsync(string code, string message)
    {
        if (!IsClosing) Emit("error", errorCode: code, errorMessage: message);
        await CloseAsync().ConfigureAwait(false);
    }

    // ---- the user's voice ----

    private async Task RxLoopAsync()
    {
        bool gated = false;
        SttPrefix? prefix = null;
        string? utterance = null;
        await foreach (var frame in _rx.Reader.ReadAllAsync(_life.Token))
        {
            _audioFrames++;
            bool speaking = IsSpeaking();
            if (!_settings.FullDuplex)
            {
                // Half-duplex: no echo cancellation is assumed, so the provider does not listen while it speaks.
                bool output;
                lock (_state)
                    output = (_current is { } item && _peer.Playback.PlayedSamples > item.PlayedAtStart
                            && _peer.Playback.QueuedSamples > 0)
                        || _peer.Playback.HasRecentOutput(TimeSpan.FromMilliseconds(_settings.HalfDuplexTailMs));
                if (output)
                {
                    if (!gated)
                    {
                        _detector.Reset();
                        prefix = null;
                        utterance = null;
                        gated = true;
                    }
                    continue;
                }
                gated = false;
            }
            var turn = _detector.Feed(frame);
            if (_detector.LastFrameVoiced)
            {
                _lastVoiced = DateTimeOffset.UtcNow;
                _lastVoicedMs = _clock.ElapsedMilliseconds;
            }
            bool waitingForNova;
            lock (_state)
            {
                waitingForNova = _conversation is null && _active is { Answered: false };
                if (_routing is not null && _detector.ConsecutiveVoicedMs >= _settings.BargeInMs)
                    CancelQuietly(_routing);
            }
            if (_settings.FullDuplex && (speaking || waitingForNova)
                && _detector.ConsecutiveVoicedMs >= _settings.BargeInMs
                && Interlocked.CompareExchange(ref _bargeInLatch, 1, 0) == 0)
                Interrupt("barge_in");
            if (turn is null)
            {
                if (!_detector.InSpeech)
                {
                    prefix = null;
                    utterance = null;
                }
                else if (_speech.StartQuietPrefix(_detector, prefix, _life.Token) is { } next)
                {
                    prefix = next;
                    utterance ??= $"utt_{Guid.NewGuid():N}";
                    Mark("stt_prefix_start", utterance);
                }
                continue;
            }
            long endMs = _audioFrames * TurnDetector.FrameMs;
            long startMs = Math.Max(0, endMs - _settings.SilenceMs - turn.DurationMs);
            string utteranceId = utterance ?? $"utt_{Guid.NewGuid():N}";
            long committedAtMs = _clock.ElapsedMilliseconds;
            Mark("last_voiced_frame", utteranceId, atMs: _lastVoicedMs);
            _turns.Writer.TryWrite(new TurnJob(utteranceId, turn, startMs, startMs + turn.DurationMs, _lastVoiced, prefix));
            Mark("turn_detected", utteranceId, atMs: committedAtMs);
            prefix = null;
            utterance = null;
        }
    }

    private bool IsSpeaking()
        => Volatile.Read(ref _busy) > 0 || Volatile.Read(ref _queuedItems) > 0 || _peer.Playback.QueuedSamples > 0;

    /// <summary>The user spoke over the voice: cut what is playing and forget what was waiting to be said.</summary>
    private void Interrupt(string reason, bool countAsBargeIn = true)
    {
        if (countAsBargeIn) Interlocked.Increment(ref _interrupts);
        SpeechItem? current;
        lock (_state)
        {
            Interlocked.Increment(ref _epoch);
            foreach (var filler in _fillers.ToArray()) CancelQuietly(filler.Cts);
            _fillers.Clear();
            current = _current;
            foreach (var item in _pendingCaptions)
            {
                if (_conversation is not null && reason == "barge_in" && item.IsAnswer && item.Epoch == _epoch - 1
                    && item.DelegationId is { } id && _hybridDelegations.TryGetValue(id, out var owner)
                    && (!ReferenceEquals(current, item) || _peer.Playback.TryDiscardUnstarted(item.PlayedAtStart)))
                    owner.PendingAnswer ??= item.Sentences;
                CancelQuietly(item.Cts);
                Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                    captionReason: reason, utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
            }
            _pendingCaptions.Clear();
            if (countAsBargeIn && _conversation is null && _active is { } delegation)
                CancelDelegation(delegation, reason);
            _peer.Playback.Clear();
            if (current is not null) CancelQuietly(current.Cts);
        }
        Mark(reason);
    }

    // Called under _state so a cancellation cannot overtake creation of this delegation.
    private void CancelDelegation(Delegation delegation, string reason = "new_delegation")
    {
        if (ReferenceEquals(_active, delegation)) _active = null;
        _hybridDelegations.Remove(delegation.Id);
        if (delegation.ProgressRouting is { } progress) CancelQuietly(progress);
        if (delegation.FinalRouting is { } final) CancelQuietly(final);
        CancelQuietly(delegation.Cts);
        Emit("session.delegation.cancelled", delegationId: delegation.Id,
            captionReason: delegation.Answered && reason == "barge_in" ? "retired" : reason,
            utteranceId: delegation.UtteranceId);
    }

    // Stop or correction owns a particular task. Other tasks' queued audio remains in place.
    private void CancelTaskSpeech(Delegation delegation, string reason)
    {
        if (_current?.DelegationId == delegation.Id) _peer.Playback.Clear();
        foreach (var filler in _fillers.Where(item => item.DelegationId == delegation.Id).ToArray())
            CancelQuietly(filler.Cts);
        foreach (var item in _pendingCaptions.Where(item => item.DelegationId == delegation.Id).ToArray())
        {
            _pendingCaptions.Remove(item);
            CancelQuietly(item.Cts);
            Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                captionReason: reason, utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
        }
        CancelDelegation(delegation, reason);
    }

    // ---- turns -> delegations ----

    private async Task TurnLoopAsync()
    {
        await foreach (var job in _turns.Reader.ReadAllAsync(_life.Token))
        {
            Interlocked.Increment(ref _turnBusy);
            try { await HandleTurnAsync(job).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _turnBusy); }
        }
    }

    private bool DelegationAllowed()
    {
        long now = _clock.ElapsedMilliseconds;
        while (_delegationTimes.Count > 0 && now - _delegationTimes.Peek() > 60_000) _delegationTimes.Dequeue();
        return _delegationTimes.Count < _settings.MaxDelegationsPerMinute;
    }

    private async Task HandleTurnAsync(TurnJob job)
    {
        if (_conversation is null && !DelegationAllowed())
        {
            RateLimit();
            return;
        }

        Mark("stt_start", job.UtteranceId);
        var stt = await _speech.TranscribeAsync(job.Turn.Pcm, job.Prefix, _life.Token).ConfigureAwait(false);
        Mark("stt_done", job.UtteranceId);
        if (!stt.Ok) { await NoteFailureAsync("stt", stt.ErrorCode!).ConfigureAwait(false); return; }
        _sttFailStreak = 0;
        var (text, _) = GhostFilter.Filter(stt.Segments!);
        if (text.Length == 0) return;
        _trace?.Invoke(_id, "voice_end", job.LastVoicedAt);
        IReadOnlyList<string>? acknowledgment = null;
        if (_conversation is not null)
        {
            bool handled;
            (handled, acknowledgment) = await TryDirectAsync(job, text).ConfigureAwait(false);
            if (handled) return;
        }
        if (!DelegationAllowed())
        {
            if (_conversation is not null) EmitUser(job, text, reason: "rate_limited");
            RateLimit();
            return;
        }

        var delegation = new Delegation
        {
            Id = $"deleg_{Interlocked.Increment(ref _delegationSeq)}_{Guid.NewGuid():N}"[..24],
            UtteranceId = job.UtteranceId,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
        };
        lock (_state)
        {
            if (IsClosing) { delegation.Cts.Dispose(); return; }
            if (_conversation is null)
            {
                Interrupt("new_delegation", countAsBargeIn: false);
                if (_active is { } previous) CancelDelegation(previous);
            }
            else
                _hybridDelegations.Add(delegation.Id, delegation);
            delegation.Voice = _nextVoice;
            _active = delegation;
            _delegationTimes.Enqueue(_clock.ElapsedMilliseconds);
            Interlocked.Exchange(ref _bargeInLatch, 0);
            // The coordinator needs the user's transcript before the delegation that carries it.
            EmitUser(job, text, delegation);
            Emit("session.delegation.created", delegationId: delegation.Id, offsetMs: job.EndMs,
                utteranceId: job.UtteranceId);
            Mark("delegation_created", job.UtteranceId, delegationId: delegation.Id);
            // The backend already has its work event. Audio starts on the separate playback queue.
            if (acknowledgment is not null && !_detector.InSpeech && _turns.Reader.Count == 0)
                EnqueueSpeech(ItemKind.Acknowledgment, acknowledgment, delta: true, precomputed: null,
                    delegation, prepare: true);
        }
        Interlocked.Increment(ref _delegations);
        _ = Run("delegation-timers", () => WatchDelegationAsync(delegation));
    }

    private void EmitUser(TurnJob job, string text, Delegation? delegation = null, string? reason = null)
    {
        _conversation?.Remember("user", text);
        Emit("session.input_transcript.delta", delta: text, startMs: job.StartMs, endMs: job.EndMs,
            delegationId: delegation?.Id, captionId: delegation?.Id ?? job.UtteranceId, captionFinal: true,
            captionReason: reason ?? (delegation is null ? "completed" : "delegation"), utteranceId: job.UtteranceId);
    }

    private void RateLimit()
    {
        Interlocked.Increment(ref _rateLimited);
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastRateLimitedMs <= 60_000) return;
        _lastRateLimitedMs = now;
        EnqueueSpeech(ItemKind.Filler, _phrasing.RateLimited, delta: false, precomputed: null);
    }

    private async Task<(bool Handled, IReadOnlyList<string>? Acknowledgment)> TryDirectAsync(TurnJob job, string text)
    {
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        string voice;
        int pending;
        lock (_state)
        {
            if (IsClosing) return (true, null);
            var active = _hybridDelegations.Values.Where(d => !d.Answered || d.PendingAnswer is not null
                || d.FinalRouting is not null
                || _pendingCaptions.Any(item => item.IsAnswer && item.DelegationId == d.Id)).ToArray();
            pending = active.Length;
            string command = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
            bool stop = command is "stop" or "stop that" or "cancel that" or "arrête" or "annule" or "annule ça";
            bool correction = command.StartsWith("no, i meant ", StringComparison.Ordinal)
                || command.StartsWith("non, je voulais dire ", StringComparison.Ordinal);
            if (stop || correction)
            {
                if (pending == 1)
                {
                    CancelTaskSpeech(active[0], stop ? "stop" : "superseded");
                }
                if (!stop || pending > 1) return default;
                EmitUser(job, text);
                return (true, null);
            }
            // This utterance has already committed. A newer microphone turn can preempt fast
            // speech, but the exact deep path still owns any request the fast path hasn't answered.
            if (_turns.Reader.Count != 0 || _detector.InSpeech) return default;
            if (_routing is { } previous) CancelQuietly(previous);
            _routing = routing;
            voice = _nextVoice;
        }
        CancellationTokenSource? firstSentenceLife = null;
        try
        {
            Mark("model_start", job.UtteranceId);
            var (sentences, acknowledgment) = await _conversation!.ChooseAsync(text, pending, routing.Token).ConfigureAwait(false);
            routing.Token.ThrowIfCancellationRequested();
            Mark(sentences is null ? "model_delegate" : "model_speak", job.UtteranceId);
            if (sentences is null) return (false, acknowledgment);

            // Admit a direct reply only after its verified text produces playable audio.
            // The queue takes ownership of the same stream after admission.
            firstSentenceLife = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            var audio = StartSentence(sentences[0], voice, null, firstSentenceLife.Token,
                () => Mark("direct_first_tts_audio", job.UtteranceId), directFirstSentence: true);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(routing.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            if (!await audio.WaitToReadAsync(budget.Token).ConfigureAwait(false))
            {
                Mark("direct_audio_fallback", job.UtteranceId);
                return default;
            }
            lock (_state)
            {
                if (IsClosing) return (true, null);
                routing.Token.ThrowIfCancellationRequested();
                if (_turns.Reader.Count != 0 || _detector.InSpeech) return default;
                EmitUser(job, text);
                EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, precomputed: null,
                    utteranceId: job.UtteranceId, voice: voice, firstSentence: (audio, firstSentenceLife));
                firstSentenceLife = null;
            }
            return (true, null);
        }
        catch (Exception) when (!routing.IsCancellationRequested)
        {
            Mark("direct_audio_fallback", job.UtteranceId);
            return default;
        }
        catch (Exception) when (routing.IsCancellationRequested)
        {
            return (IsClosing, null);
        }
        finally
        {
            if (firstSentenceLife is not null)
            {
                CancelQuietly(firstSentenceLife);
                firstSentenceLife.Dispose();
            }
            lock (_state)
                if (ReferenceEquals(_routing, routing)) _routing = null;
        }
    }

    /// <summary>The waiting phrase (audio only) after a delay without reply, then the failure phrase if Nova stays silent.</summary>
    private async Task WatchDelegationAsync(Delegation d)
    {
        try { await WatchCoreAsync(d).ConfigureAwait(false); }
        finally { d.Cts.Dispose(); } // the timers are the last user of the delegation's token
    }

    private async Task WatchCoreAsync(Delegation d)
    {
        try { await Task.Delay(_settings.WaitPhraseDelayMs, d.Cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_state)
        {
            if (!d.Answered && !HasAcknowledgment(d) && (_conversation is null || UserQuiet()))
            {
                d.FillerSpoken = true;
                var precomputed = d.Voice == _speech.InitialVoice && _waitAudio is { IsCompletedSuccessfully: true, Result: not null }
                    && _settings.WaitPhrase == Phrases.Wait ? _waitAudio : null;
                EnqueueSpeech(ItemKind.Filler, WaitPhrase, delta: false, precomputed, d);
            }
        }
        try { await Task.Delay(Math.Max(0, _settings.NovaTimeoutMs - _settings.WaitPhraseDelayMs), d.Cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_state)
        {
            if (!d.Answered && (_conversation is null || UserQuiet()))
            {
                CancelUnstartedFillers(d);
                EnqueueSpeech(ItemKind.Spoken, _phrasing.NoReply, delta: true, precomputed: null, d);
            }
        }
    }

    // ---- Nova's replies ----

    /// <summary>Called by the provider under the coordinator's gate: it records the update and returns at once.</summary>
    public bool OnDelegationUpdate(string delegationId, VoiceDelegationUpdate update)
    {
        if (IsClosing) return false;
        Emit("session.delegation.update.accepted", clientEventId: update.EventId);
        return _updates.Writer.TryWrite((delegationId, update));
    }

    public bool OnBackendUpdate(VoiceBackendUpdate update)
    {
        if (IsClosing) return false;
        Emit("session.delegation.update.accepted", clientEventId: update.EventId);
        lock (_state)
        {
            if (!_seenBackendUpdates.Add(update.UpdateId)) return true;
            _conversation?.Remember("assistant", $"Verified discussion update (written): {update.Content}");
            // Said only when nobody is speaking or being listened to. Newer speech can replace pending speech.
            if (update.Mode == VoiceBackendUpdateModes.Speak) _pendingBackendSpeak = update;
        }
        return true;
    }

    private async Task UpdateLoopAsync()
    {
        await foreach (var (delegationId, update) in _updates.Reader.ReadAllAsync(_life.Token))
        {
            Mark("update_received");
            Delegation? d;
            lock (_state)
                d = _conversation is null ? _active : _hybridDelegations.GetValueOrDefault(delegationId);
            if (d is null || d.Id != delegationId || !d.Updates.Add(update.EventId))
            { Interlocked.Increment(ref _stale); continue; }
            switch (update.Kind)
            {
                case "commentary":
                {
                    var sentences = Oralizer.Oralize(update.Content, phrasing: _phrasing);
                    if (sentences.Count > 0)
                        await QueueAnswerAsync(d, sentences, livelyDelivery: true).ConfigureAwait(false);
                    break;
                }
                case "failed":
                    await QueueAnswerAsync(d, Oralizer.Segment(_phrasing.Failed), livelyDelivery: false)
                        .ConfigureAwait(false);
                    break;
                case "progress":
                    _ = Run("progress", () => SpeakProgressAsync(d, update.Content));
                    break;
                case "thinking":
                    lock (_state)
                    {
                        if (!d.Answered && !d.ThinkingSpoken && !d.FillerSpoken && !HasAcknowledgment(d) && UserQuiet())
                        {
                            d.ThinkingSpoken = true;
                            EnqueueSpeech(ItemKind.Filler, _phrasing.Thinking, delta: false, precomputed: null, d);
                        }
                    }
                    break;
            }
        }
    }

    private async Task SpeakProgressAsync(Delegation delegation, string note)
    {
        if (_conversation is null) return;
        // Progress uses the opening sentence; Oralizer's chat pointer belongs to full answers.
        var clean = Oralizer.Oralize(note, new() { MaxSentences = 1, MinSentenceChars = 0 }, _phrasing)
            .FirstOrDefault();
        if (clean is null || clean == _phrasing.RepliedInChat || clean.Length > 180) return;

        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        int epoch;
        lock (_state)
        {
            if (IsClosing || !OwnsDelegation(delegation) || delegation.Answered
                || !ReferenceEquals(_active, delegation) || delegation.ProgressRequested || _routing is not null
                || !UserQuiet()) return;
            delegation.ProgressRequested = true;
            delegation.ProgressRouting = _routing = routing;
            epoch = _epoch;
        }
        try
        {
            var sentences = await _conversation.DescribeProgressAsync(clean, routing.Token).ConfigureAwait(false);
            lock (_state)
            {
                if (sentences is null || routing.IsCancellationRequested || epoch != _epoch || IsClosing
                    || !OwnsDelegation(delegation) || !ReferenceEquals(_active, delegation)
                    || delegation.Answered || !UserQuiet()) return;
                EnqueueSpeech(ItemKind.Progress, sentences, delta: true, precomputed: null, delegation);
            }
        }
        catch (OperationCanceledException) when (routing.IsCancellationRequested) { }
        finally
        {
            lock (_state)
            {
                if (ReferenceEquals(_routing, routing)) _routing = null;
                delegation.ProgressRouting = null;
            }
        }
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task QueueAnswerAsync(Delegation d, IReadOnlyList<string> sentences, bool livelyDelivery)
    {
        using var routing = livelyDelivery && _conversation is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(_life.Token) : null;
        bool render;
        lock (_state)
        {
            if (!OwnsDelegation(d) || IsClosing || (_conversation is not null && d.Answered)) return;
            d.Answered = true;
            if (d.ProgressRouting is { } progress) CancelQuietly(progress);
            CancelQuietly(d.Cts);
            CancelUnstartedFillers(d);
            Mark("result_ready", d.UtteranceId, delegationId: d.Id);
            _conversation?.Remember("assistant", $"Verified delegated result (written): {string.Join(' ', sentences)}");
            render = routing is not null && UserQuiet()
                && (_routing is null || ReferenceEquals(_routing, d.ProgressRouting));
            if (render) d.FinalRouting = _routing = routing;
        }

        var delivered = sentences;
        if (render)
        {
            Mark("final_delivery_start", d.UtteranceId, delegationId: d.Id);
            try { delivered = await _conversation!.DeliverFinalAsync(sentences, routing!.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (routing!.IsCancellationRequested) { }
        }

        lock (_state)
        {
            if (render)
            {
                if (ReferenceEquals(_routing, routing)) _routing = null;
                d.FinalRouting = null;
                if (routing!.IsCancellationRequested) delivered = sentences;
                Mark(ReferenceEquals(delivered, sentences) ? "final_delivery_plain" : "final_delivery_cued",
                    d.UtteranceId, delegationId: d.Id);
            }
            if (!OwnsDelegation(d) || IsClosing) return;
            if (_conversation is not null && !UserQuiet())
            {
                Mark("result_held_for_user", d.UtteranceId, delegationId: d.Id);
                d.PendingAnswer = delivered;
            }
            else EnqueueAnswer(d, delivered);
        }
    }

    private bool OwnsDelegation(Delegation delegation) => _conversation is null ? ReferenceEquals(_active, delegation)
        : _hybridDelegations.ContainsKey(delegation.Id);

    // Called under _state. A failed or skipped acknowledgment leaves the existing wait cue available.
    private bool HasAcknowledgment(Delegation delegation) => delegation.AcknowledgmentStarted
        || _fillers.Any(item => item.Kind == ItemKind.Acknowledgment && item.DelegationId == delegation.Id
            && !item.Cts.IsCancellationRequested);

    private bool UserQuiet() => !_detector.InSpeech && Volatile.Read(ref _turnBusy) == 0
        && _rx.Reader.Count == 0 && _turns.Reader.Count == 0;

    private void EnqueueAnswer(Delegation delegation, IReadOnlyList<string> sentences)
        => EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, precomputed: null, delegation,
            prepare: _queuedItems == 0 && _current is { } current && !current.Cts.IsCancellationRequested
                && (current.Kind != ItemKind.Spoken || (_conversation is not null && current.DelegationId is null)),
            isAnswer: true);

    // The buffer serializes this decision with Take, including the very first frame of a clip.
    private void CancelUnstartedFillers(Delegation delegation)
    {
        if (!OwnsDelegation(delegation)) return;
        // Cancellation can synchronously unwind the player and remove the item.
        foreach (var item in _fillers.ToArray())
        {
            if (item.DelegationId != delegation.Id) continue;
            if (!ReferenceEquals(_current, item) || _peer.Playback.TryDiscardUnstarted(item.PlayedAtStart))
            {
                _pendingCaptions.Remove(item); // No samples or transcript deltas reached the listener.
                CancelQuietly(item.Cts);
            }
        }
    }

    private async Task BackendLoopAsync()
    {
        while (!_life.IsCancellationRequested)
        {
            await Task.Delay(100, _life.Token).ConfigureAwait(false);
            lock (_state)
            {
                if (!UserQuiet()) continue;
                var delegation = _hybridDelegations.Values.FirstOrDefault(d => d.PendingAnswer is not null);
                if (delegation?.PendingAnswer is { } answer && _queuedItems == 0)
                {
                    delegation.PendingAnswer = null;
                    EnqueueAnswer(delegation, answer);
                }
                if (_pendingBackendSpeak is not { } update || IsSpeaking()) continue;
                _pendingBackendSpeak = null;
                var sentences = Oralizer.Oralize(update.Content, phrasing: _phrasing);
                if (sentences.Count > 0)
                    EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, precomputed: null, updateId: update.UpdateId);
            }
        }
    }

    // ---- speaking ----

    private void EnqueueSpeech(ItemKind kind, string text, bool delta, Task<short[]?>? precomputed,
        Delegation? delegation = null)
        => EnqueueSpeech(kind, Oralizer.Segment(text), delta, precomputed, delegation);

    private void EnqueueSpeech(ItemKind kind, IReadOnlyList<string> sentences, bool delta, Task<short[]?>? precomputed,
        Delegation? delegation = null, bool prepare = false, string? utteranceId = null, string? updateId = null,
        bool isAnswer = false, string? voice = null,
        (ChannelReader<short[]> Audio, CancellationTokenSource Life)? firstSentence = null)
    {
        lock (_state)
        {
            if (IsClosing || sentences.Count == 0 || (delegation is not null && !OwnsDelegation(delegation)))
            {
                if (firstSentence is { } unused)
                {
                    CancelQuietly(unused.Life);
                    unused.Life.Dispose();
                }
                return;
            }
            var item = new SpeechItem
            {
                Kind = kind, Sentences = sentences, Delta = delta, Precomputed = precomputed,
                Voice = voice ?? delegation?.Voice ?? _nextVoice,
                CaptionId = $"output_{++_captionSeq}",
                DelegationId = delegation?.Id,
                UtteranceId = utteranceId ?? delegation?.UtteranceId,
                UpdateId = updateId,
                IsAnswer = isAnswer,
                Epoch = _epoch, Cts = firstSentence?.Life ?? CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
                Prepared = firstSentence?.Audio,
            };
            if (prepare) item.Prepared = PrepareFirstSentence(item);
            if (kind != ItemKind.Spoken) _fillers.Add(item);
            Interlocked.Increment(ref _queuedItems);
            if (_speechQueue.Writer.TryWrite(item))
            {
                if (item.Delta) _pendingCaptions.Add(item);
                return;
            }
            Interlocked.Decrement(ref _queuedItems);
            _fillers.Remove(item);
            CancelQuietly(item.Cts);
            item.Cts.Dispose();
        }
    }

    private async Task SpeechLoopAsync()
    {
        await foreach (var item in _speechQueue.Reader.ReadAllAsync(_life.Token))
        {
            Interlocked.Decrement(ref _queuedItems);
            lock (_state)
            {
                if (item.Cts.IsCancellationRequested || item.Epoch != _epoch || IsClosing)
                {
                    _fillers.Remove(item);
                    item.Cts.Dispose();
                    continue;
                }
                if (DeferForUser(item))
                {
                    _fillers.Remove(item);
                    CancelQuietly(item.Cts);
                    item.Cts.Dispose();
                    continue;
                }
                Interlocked.Exchange(ref _bargeInLatch, 0);
                Interlocked.Increment(ref _busy);
                item.PlayedAtStart = _peer.Playback.PlayedSamples;
                _current = item;
            }
            try { await PlayAsync(item).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (TtsFailure failure)
            {
                EndFailedCaption(item);
                await NoteFailureAsync("tts", failure.Code).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                EndFailedCaption(item);
                _log($"[voice-pipeline] {_id}: speaking failed ({ex.GetType().Name})");
                await NoteFailureAsync("tts", ex is NotSupportedException ? "tts_bad_audio" : "tts_failed").ConfigureAwait(false);
            }
            finally
            {
                // Keep the item as the sole buffer owner through its last frame, even after synthesis returns.
                var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _peer.Playback.NotifyWhenPlayed(() => drained.TrySetResult());
                try { await drained.Task.WaitAsync(item.Cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                lock (_state)
                {
                    _current = null;
                    _fillers.Remove(item);
                }
                Interlocked.Decrement(ref _busy);
                item.Cts.Dispose();
            }
        }
    }

    private void EndFailedCaption(SpeechItem item)
    {
        if (!item.Delta) return;
        _peer.Playback.NotifyWhenPlayed(() =>
        {
            lock (_state)
            {
                if (_pendingCaptions.Remove(item))
                    Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                        captionReason: "error", utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
            }
        });
    }

    // Called under _state before any audio is submitted for the item. A verified task answer
    // can wait for the new turn. An obsolete direct answer or cue must not take the floor.
    private bool DeferForUser(SpeechItem item)
    {
        if (_conversation is null || (item.IsAnswer
                ? UserQuiet()
                : !_detector.InSpeech && _turns.Reader.Count == 0)) return false;
        if (item.IsAnswer && item.DelegationId is { } id && _hybridDelegations.TryGetValue(id, out var delegation))
            delegation.PendingAnswer ??= item.Sentences;
        if (_pendingCaptions.Remove(item))
            Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                captionReason: "user_speaking", utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
        CancelQuietly(item.Cts);
        return true;
    }

    /// <summary>
    /// Says the sentences of one item. The audio of each arrives as the backend produces it and goes to the playback
    /// buffer at once; the next sentence is requested as soon as the previous one has arrived, so it is ready while the
    /// previous one plays. A sentence is reported as said only when its audio was played.
    /// </summary>
    private async Task PlayAsync(SpeechItem item)
    {
        var ct = item.Cts.Token;
        var sentences = item.Sentences;
        var current = item.Prepared ?? PrepareFirstSentence(item);
        string stage = PlaybackStage(item.Kind);
        for (int i = 0; i < sentences.Count; i++)
        {
            bool any = false;
            try
            {
                await foreach (var chunk in current.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    lock (_state)
                    {
                        if (item.Epoch != _epoch || ct.IsCancellationRequested || IsClosing) return;
                        bool first = !any && i == 0;
                        if (first && DeferForUser(item)) return;
                        _peer.Playback.Enqueue(chunk, first ? () => RecordFirstSpeechFrame(item, stage) : null);
                    }
                    any = true;
                }
            }
            catch (ChannelClosedException closed) when (closed.InnerException is { } cause)
            {
                // The producer failed: a channel completed with an error reports it wrapped.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
            }
            ct.ThrowIfCancellationRequested();
            if (!any) throw new TtsFailure("tts_no_audio");
            _ttsFailStreak = 0;
            if (i + 1 < sentences.Count) current = StartSentence(sentences[i + 1], item.Voice, null, ct);
            Interlocked.Increment(ref _sentences);
            var final = i == sentences.Count - 1;
            if (item.Delta || final)
            {
                var spoken = sentences[i] + " ";
                _peer.Playback.NotifyWhenPlayed(() =>
                {
                    lock (_state)
                    {
                        if (item.Epoch != _epoch || ct.IsCancellationRequested || IsClosing) return;
                        if (final) Mark($"{stage}_playback_complete", item.UtteranceId,
                            speechId: item.CaptionId, delegationId: item.DelegationId);
                        if (!item.Delta || !_pendingCaptions.Contains(item)) return;
                        if (final) _pendingCaptions.Remove(item);
                        var spokenCue = item.Kind is ItemKind.Acknowledgment or ItemKind.Progress;
                        _conversation?.Remember("assistant", spokenCue || (item.DelegationId is null && item.UpdateId is null)
                            ? spoken : $"Verified result emitted as speech: {spoken}");
                        long now = _clock.ElapsedMilliseconds;
                        Emit("session.output_transcript.delta", delta: spoken, startMs: now, endMs: now,
                            delegationId: item.DelegationId, captionId: item.CaptionId, captionFinal: final,
                            captionReason: spokenCue ? stage : null, utteranceId: item.UtteranceId,
                            speechId: item.CaptionId, updateId: item.UpdateId);
                    }
                });
            }
        }
    }

    private static string PlaybackStage(ItemKind kind) => kind switch
    {
        ItemKind.Acknowledgment => "acknowledgment",
        ItemKind.Progress => "progress",
        ItemKind.Filler => "cue",
        _ => "speech",
    };

    private void RecordFirstSpeechFrame(SpeechItem item, string stage)
    {
        if (item.Kind == ItemKind.Acknowledgment && item.DelegationId is { } id)
        {
            lock (_state)
                if (_hybridDelegations.TryGetValue(id, out var delegation))
                    delegation.AcknowledgmentStarted = true;
        }
        Mark($"{stage}_first_tx_frame", item.UtteranceId, speechId: item.CaptionId, delegationId: item.DelegationId);
    }

    private ChannelReader<short[]> PrepareFirstSentence(SpeechItem item) =>
        StartSentence(item.Sentences[0], item.Voice, item.Precomputed, item.Cts.Token,
            () => Mark($"{PlaybackStage(item.Kind)}_audio_ready", item.UtteranceId,
                speechId: item.CaptionId, delegationId: item.DelegationId),
            directFirstSentence: item.Kind == ItemKind.Acknowledgment);

    private ChannelReader<short[]> StartSentence(string text, string voice, Task<short[]?>? precomputed, CancellationToken ct,
        Action? onFirstAudio = null, bool directFirstSentence = false)
    {
        var channel = Channel.CreateUnbounded<short[]>(new() { SingleWriter = true });
        _ = Task.Run(async () =>
        {
            try
            {
                if (precomputed != null && await precomputed.WaitAsync(ct).ConfigureAwait(false) is { } ready)
                {
                    onFirstAudio?.Invoke();
                    channel.Writer.TryWrite(ready);
                }
                else
                {
                    using var budget = directFirstSentence ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
                    budget?.CancelAfter(TimeSpan.FromSeconds(3));
                    var synthesisToken = budget?.Token ?? ct;
                    int remaining = directFirstSentence ? 12 * PlaybackBuffer.SampleRate : int.MaxValue;
                    await using var stream = await _speech.OpenSpeechAsync(text, voice, synthesisToken).ConfigureAwait(false);
                    if (!stream.Success) throw new TtsFailure(stream.ErrorCode!);
                    await foreach (var chunk in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, synthesisToken).ConfigureAwait(false))
                    {
                        if (chunk.Length > remaining) throw new TtsFailure("tts_audio_too_long");
                        remaining -= chunk.Length;
                        onFirstAudio?.Invoke();
                        onFirstAudio = null;
                        channel.Writer.TryWrite(chunk);
                    }
                }
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (directFirstSentence && !ct.IsCancellationRequested)
            {
                channel.Writer.TryComplete(new TtsFailure("tts_timeout"));
            }
            catch (Exception ex) { channel.Writer.TryComplete(ex); }
        }, CancellationToken.None);
        return channel.Reader;
    }

    private async Task<short[]?> SynthesizeAsync(string text, string voice, CancellationToken ct)
    {
        await using var stream = await _speech.OpenSpeechAsync(text, voice, ct).ConfigureAwait(false);
        if (!stream.Success) return null;
        var all = new List<short>();
        await foreach (var chunk in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, ct).ConfigureAwait(false))
            all.AddRange(chunk);
        return all.Count == 0 ? null : all.ToArray();
    }

    // ---- failures of the speech capabilities ----

    private Task NoteFailureAsync(string capability, string code)
    {
        if (IsClosing || _life.IsCancellationRequested) return Task.CompletedTask;
        bool isStt = capability == "stt";
        if (isStt) { Interlocked.Increment(ref _sttFailures); _sttFailStreak++; }
        else { Interlocked.Increment(ref _speechFailures); _ttsFailStreak++; }
        int streak = isStt ? _sttFailStreak : _ttsFailStreak;
        _log($"[voice-pipeline] {_id}: {capability} failed ({code}), {streak} in a row");
        if (FatalCodes.Contains(code) || streak >= _settings.FatalFailureStreak)
        {
            _ = Safe.RunAsync(() => FailAsync($"{capability}_unavailable", $"The {(isStt ? "speech-to-text" : "text-to-speech")} capability is unavailable ({code})"), _log);
            return Task.CompletedTask;
        }
        // A transient failure: say it when the voice can still speak, so the user does not wait in silence.
        if (isStt) EnqueueSpeech(ItemKind.Filler, _phrasing.NotHeard, delta: false, precomputed: null);
        return Task.CompletedTask;
    }
}
