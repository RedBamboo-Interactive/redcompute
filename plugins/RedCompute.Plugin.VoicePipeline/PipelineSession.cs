using System.Globalization;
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
    private static readonly TimeSpan SpeechAudioTimeout = TimeSpan.FromSeconds(3);

    private enum ItemKind { Acknowledgment, Progress, Spoken }

    private sealed class SpeechItem
    {
        public required ItemKind Kind { get; init; }
        public required IReadOnlyList<string> Sentences { get; init; }
        /// <summary>The sentences that hold cues, as a speech model performs them (see <see cref="SpokenText"/>).</summary>
        public IReadOnlyList<string?>? Performed { get; init; }
        /// <summary>Whether played sentences are committed to the output transcript.</summary>
        public required bool Delta { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required int Epoch { get; init; }
        public required string Voice { get; init; }
        public required string Language { get; init; }
        public required string CaptionId { get; init; }
        public VoiceEmotion Emotion { get; init; }
        public string? DelegationId { get; init; }
        public string? UtteranceId { get; init; }
        public string? UpdateId { get; init; }
        public bool IsAnswer { get; init; }
        public SentenceAudio? Prepared { get; set; }
        public long PlayedAtStart { get; set; }
        /// <summary>The newest detected user turn when this item was created. A newer turn can take its floor.</summary>
        public long AfterTurn { get; init; }
        public long? SoloVersion { get; init; }
        /// <summary>The words of the current sentence that already reached playback.</summary>
        public string? HeardPartial { get; set; }
    }

    private sealed record PendingAnswer(
        IReadOnlyList<string> Sentences, string? VerifiedContent, VoiceEmotion Emotion = VoiceEmotion.Neutral,
        int? PreparedEpoch = null, IReadOnlyList<string?>? Performed = null);

    private sealed record PreparedDraft(string Source, IReadOnlyList<string> Sentences, VoiceEmotion Emotion, int Epoch);

    private sealed class Delegation
    {
        public required string Id { get; init; }
        public required string UtteranceId { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required CallSpeech Settings { get; init; }
        public string? Request { get; set; }
        public string? PendingSteer { get; set; }
        public string? PendingScope { get; set; }
        public bool ScopeUnconfirmed { get; set; }
        public long Turn { get; init; }
        public long? SoloVersion { get; init; }
        public volatile bool Answered;
        /// <summary>When the agent last said something of this unfinished work (the session's clock); its creation before that.</summary>
        public long LastHeardMs { get; set; }
        public string? Finding { get; set; }
        public long? LastFindingAt { get; set; }
        public string? Draft { get; set; }
        public PreparedDraft? Prepared { get; set; }
        public CancellationTokenSource? ProgressRouting { get; set; }
        public CancellationTokenSource? FinalRouting { get; set; }
        public HashSet<string> Updates { get; } = new(StringComparer.Ordinal);
        public PendingAnswer? PendingAnswer { get; set; }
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

    /// <summary>The final of a turn whose every word was already sent as "spoken": it completes the work and says nothing.</summary>
    internal const string NothingNewContent = "<!--leaf-voice-nothing-new-->";

    /// <summary>Host-only event: a user utterance's final text was committed (parallel conversation calls).</summary>
    internal const string HeardEvent = "session.input_transcript.heard";

    private readonly string _id;
    private readonly VoicePipelineSettings _settings;
    private readonly IVoicePeer _peer;
    private readonly VoiceRoomAudience? _audience;
    private readonly SpeechCapabilities _speech;
    private CallSpeech _callSpeech;

    private sealed record CallSpeech(string Voice, VoicePipelineSettings Settings);
    private readonly Func<VoiceProviderEvent, Task> _onEvent;
    private readonly Action<string> _log;
    private readonly Action<string, string, DateTimeOffset>? _trace;
    private readonly PipelineConversation? _conversation;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    // The clock of the response budgets (ClockBudget); _clock above only measures.
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _life = new();
    private readonly Channel<OutgoingEvent> _events = Channel.CreateUnbounded<OutgoingEvent>(new() { SingleReader = true });
    private readonly Channel<VoicePeerFrame> _rx = Channel.CreateBounded<VoicePeerFrame>(new BoundedChannelOptions(150) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<TurnJob> _turns;
    private readonly Channel<SpeechItem> _speechQueue = Channel.CreateUnbounded<SpeechItem>(new() { SingleReader = true });
    private readonly Channel<(string DelegationId, VoiceDelegationUpdate Update)> _updates = Channel.CreateUnbounded<(string, VoiceDelegationUpdate)>(new() { SingleReader = true });
    private int _speakingInputs;
    private bool InputInSpeech => Volatile.Read(ref _speakingInputs) > 0;
    private readonly object _state = new();
    private readonly List<SpeechItem> _cues = new();
    private readonly List<SpeechItem> _pendingCaptions = new();
    private readonly Queue<long> _delegationTimes = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _tasks = new();
    private Task _pump = Task.CompletedTask;
    // One barge-in per stretch of speech: the voice stays "speaking" for a few frames after the cut (the item unwinds), and the
    // user's voice goes on, so without the latch every frame would interrupt again. Re-armed when an item starts to play.
    private int _bargeInLatch;
    private Delegation? _active;
    private readonly Dictionary<string, Delegation> _hybridDelegations = new(StringComparer.Ordinal);
    private CancellationTokenSource? _routing;
    private long? _directRoutingSoloVersion;
    private SpeechItem? _current;
    private VoiceBackendUpdate? _pendingBackendSpeak;
    private readonly HashSet<string> _seenBackendUpdates = new(StringComparer.Ordinal);
    private int _seq, _captionSeq, _delegationSeq, _epoch, _busy, _queuedItems, _turnBusy, _closeStarted;
    private int _sttFailStreak, _ttsFailStreak;
    // Hybrid calls: recognition runs per turn, and the speaking session decides from the floor of committed turns.
    private sealed record CommittedTurn(TurnJob Job, string Text);
    private enum DirectOutcome { Handled, Requeue, Delegate }
    private static readonly TimeSpan NewerTurnWait = TimeSpan.FromMilliseconds(1_500);
    private const long ActivityQuietMs = 1_200, ReactionSpacingMs = 6_000;
    private readonly List<CommittedTurn> _floor = new();
    private readonly bool _parallelConversation;
    private readonly HashSet<long> _committedUserTurns = [];
    private int _pendingWorkIntents;
    private readonly Channel<CommittedTurn[]> _workTurns = Channel.CreateUnbounded<CommittedTurn[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    // Detected turns whose final recognition is running: turn sequence -> detection time. Under _state.
    private readonly SortedDictionary<long, long> _unsettled = new();
    private readonly SemaphoreSlim _floorSignal = new(0, int.MaxValue);
    private long _turnSeq, _lastActivityMs = -1_000_000, _lastReactionMs = -1_000_000;
    private long _lastRateLimitedMs = -1_000_000;
    // A hint waiting for a natural opening: when the oldest unspoken one arrived (-1 = none) and when the latest did.
    private const long HintSettleMs = 400, HintExpiryMs = 20_000;
    private long _hintWakePendingSinceMs = -1, _lastHintMs = -1_000_000;
    private int _delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures, _rateLimited;

    private sealed record TurnJob(string UtteranceId, DetectedTurn Turn, long StartMs, long EndMs,
        DateTimeOffset LastVoicedAt, SttPrefix? Prefix, int PreviewedSamples, string? PreviewText, CallSpeech Speech,
        InputTrack Track, long? SoloVersion, long Seq = 0);

    private sealed record OutgoingEvent(VoiceProviderEvent Event, string? CaptionId, bool CaptionFinal, string? Reason,
        DateTimeOffset OccurredAt);

    public PipelineSession(string id, VoicePipelineSettings settings, IVoicePeer peer, SpeechCapabilities speech,
        Func<VoiceProviderEvent, Task> onEvent, Action<string> log, Action<string, string, DateTimeOffset>? trace = null,
        PipelineConversation? conversation = null, bool parallelConversation = false, TimeProvider? time = null)
    {
        _id = id;
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _peer = peer;
        _speech = speech;
        _callSpeech = new(speech.InitialVoice, settings);
        _turns = Channel.CreateBounded<TurnJob>(
            new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            dropped => EndPreview(dropped.UtteranceId, dropped.Track.Speaker));
        _onEvent = onEvent;
        _log = log;
        _trace = trace;
        _conversation = conversation;
        _parallelConversation = conversation is not null && parallelConversation;
        if (peer.RoomAgentName is { } agentName && !string.IsNullOrWhiteSpace(agentName))
        {
            _audience = new VoiceRoomAudience(agentName);
            peer.OnRoomRoster = RoomRosterChanged;
        }
        peer.OnAudioFrame = frame => _rx.Writer.TryWrite(frame);
        peer.OnOpened = () => Safe.Run(HandleOpened, log);
        peer.OnFailed = code => _ = Safe.RunAsync(() => FailAsync(code, "The voice connection was lost"), log);
    }

    public string Id => _id;
    public Task Closed => _closed.Task;
    public bool IsClosing => Volatile.Read(ref _closeStarted) != 0;

    public Task<bool> RunRoomMediaAsync(System.Net.WebSockets.WebSocket socket, CancellationToken ct)
        => _peer is RoomVoicePeer room && !IsClosing ? room.RunAsync(socket, ct) : Task.FromResult(false);

    public bool TrySetNextVoice(string voice) => TrySetCallSettings(new(voice, null, null, null));

    public bool TrySetCallSettings(VoiceCallSettingsUpdate update)
    {
        lock (_state)
        {
            if (IsClosing) return false;
            var active = _callSpeech;
            var next = active.Settings with
            {
                ListeningLanguage = Language(update.ListeningLanguage, active.Settings.ListeningLanguage),
                ReplyLanguage = Language(update.ReplyLanguage, active.Settings.ReplyLanguage),
                AvatarMode = update.AvatarMode ?? active.Settings.AvatarMode,
            };
            Volatile.Write(ref _callSpeech, new(update.Voice ?? active.Voice, next));
            return true;
        }

        static string? Language(string? changed, string? active) => changed switch
        {
            null => active,
            "" => null,
            _ => changed,
        };
    }

    public PipelineMetrics Metrics => new(_delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures,
        _rateLimited, _closed.Task.IsCompleted);

    private void Mark(string name, string? utteranceId = null, long? atMs = null, string? speechId = null,
        string? delegationId = null, string? detail = null)
    {
        try { _trace?.Invoke(_id, name, DateTimeOffset.UtcNow); } catch { }
        _log($"[voice-pipeline] {_id}: stage={name}{(detail is null ? "" : " " + detail)} elapsedMs={atMs ?? _clock.ElapsedMilliseconds} "
            + $"utteranceId={utteranceId ?? "-"} speechId={speechId ?? "-"} delegationId={delegationId ?? "-"}");
    }

    // ---- life ----

    public void Start()
    {
        _conversation?.Start(_life.Token);
        _pump = Run("events", PumpAsync);
        _tasks.Add(Run("rx", RxLoopAsync));
        _tasks.Add(Run("turns", TurnLoopAsync));
        if (_conversation is not null) _tasks.Add(Run("dialogue", DialogueLoopAsync));
        if (_parallelConversation) _tasks.Add(Run("work-intent", WorkLoopAsync));
        _tasks.Add(Run("speech", SpeechLoopAsync));
        _tasks.Add(Run("updates", UpdateLoopAsync));
        _tasks.Add(Run("backend", BackendLoopAsync));
        _tasks.Add(Run("connect", WatchConnectionAsync));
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
    }

    /// <summary>Gives up on a peer that never opens. An open call has no maximum duration: the coordinator closes an idle one.</summary>
    private async Task WatchConnectionAsync()
    {
        try { await _opened.Task.WaitAsync(TimeSpan.FromMilliseconds(_settings.ConnectTimeoutMs), _life.Token); }
        catch (TimeoutException) { await FailAsync("connect_timeout", "The voice connection did not open"); }
    }

    // ---- events ----

    private void Emit(string type, string? delta = null, long? startMs = null, long? endMs = null, string? delegationId = null,
        long? offsetMs = null, string? errorCode = null, string? errorMessage = null, string? clientEventId = null,
        string? captionId = null, bool captionFinal = false, string? captionReason = null, string? utteranceId = null,
        string? speechId = null, string? updateId = null, VoiceEmotion? emotion = null,
        VoiceProviderSpeaker? speaker = null)
    {
        var evt = new VoiceProviderEvent(type, $"{_id}-{Interlocked.Increment(ref _seq)}", delta, startMs, endMs, delegationId,
            offsetMs, errorCode, errorMessage, clientEventId)
        {
            UtteranceId = utteranceId,
            SpeechId = speechId,
            UpdateId = updateId,
            TranscriptFinal = captionFinal,
            TranscriptReason = captionReason,
            Emotion = emotion,
            Speaker = speaker,
        };
        _events.Writer.TryWrite(new OutgoingEvent(evt, captionId, captionFinal, captionReason, DateTimeOffset.UtcNow));
    }

    private async Task PumpAsync()
    {
        await foreach (var outgoing in _events.Reader.ReadAllAsync())
        {
            var evt = outgoing.Event;
            // The heard signal is for the host only: the browser never sees it.
            if (evt.Type is not ("session.delegation.steer" or HeardEvent))
                Safe.Run(() => _peer.SendText(Serialize(evt, outgoing.CaptionId, outgoing.CaptionFinal, outgoing.Reason,
                    outgoing.OccurredAt)), _log);
            if (evt.Type is "session.input_transcript.preview" or "session.input_transcript.preview_ended"
                or "session.input_transcript.committed" or "session.output_transcript.preview" or "session.avatar.cue") continue;
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception ex) { _log($"[voice-pipeline] {_id}: the host refused {evt.Type} ({ex.GetType().Name})"); }
        }
    }

    /// <summary>The event as the browser reads it on the data channel: the GPT-Live shapes.</summary>
    internal static string Serialize(VoiceProviderEvent evt, string? captionId = null, bool captionFinal = false,
        string? reason = null, DateTimeOffset? occurredAt = null)
    {
        var fields = new Dictionary<string, object?> { ["type"] = evt.Type, ["event_id"] = evt.EventId };
        if (occurredAt is { } timestamp) fields["occurred_at"] = timestamp;
        switch (evt.Type)
        {
            case "session.input_transcript.preview":
            case "session.input_transcript.committed":
            case "session.input_transcript.delta":
            case "session.output_transcript.preview":
            case "session.output_transcript.delta":
                fields["delta"] = evt.Delta;
                if (evt.StartMs is { } s) fields["start_ms"] = s;
                if (evt.EndMs is { } e) fields["end_ms"] = e;
                break;
            case "session.delegation.created":
                fields["delegation"] = new { id = evt.DelegationId };
                if (evt.Delta is not null) fields["background_work"] = true;
                if (evt.OffsetMs is { } o) fields["offset_ms"] = o;
                break;
            case "session.delegation.update.accepted":
                fields["client_event_id"] = evt.ClientEventId;
                break;
            case "session.notice":
                fields["notice"] = new { code = evt.ErrorCode, message = evt.ErrorMessage };
                break;
            case "error":
                fields["error"] = new { code = evt.ErrorCode, message = evt.ErrorMessage, client_event_id = evt.ClientEventId };
                break;
        }
        if (evt.Emotion is { } emotion) fields["emotion"] = emotion.ToString().ToLowerInvariant();
        if (evt.Speaker is { } speaker)
            fields["voice_speaker"] = new { key = speaker.Key, name = speaker.Name, avatarUrl = speaker.AvatarUrl };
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

    private sealed class InputTrack(VoicePipelineSettings settings, VoiceProviderSpeaker? speaker)
    {
        public readonly VoiceProviderSpeaker? Speaker = speaker;
        public readonly TurnDetector Detector = new()
        {
            ThresholdDbfs = settings.VadThresholdDbfs, QuietThresholdDbfs = settings.VadQuietThresholdDbfs,
            HoldMs = settings.VadHoldMs, SilenceMs = settings.SilenceMs,
            MinSpeechMs = settings.MinSpeechMs, MaxTurnMs = settings.MaxTurnMs,
        };
        public long Frames;
        public DateTimeOffset LastVoicedAt;
        public long LastVoicedMs;
        public bool Speaking;
        public SttPrefix? Prefix;
        public string? Utterance;
        public CallSpeech? Speech;
        public long? SoloVersion;
        public string? PreviewText;
        public int PreviewedSamples;
        public SttPreview? Snapshot;
        public SttPrefix? ShownPrefix;
        public CancellationTokenSource? PreviewLife;
        public int NextPreviewMs = Math.Max(500, settings.MinSpeechMs);
    }

    private async Task RxLoopAsync()
    {
        var device = new InputTrack(_settings, null);
        var participants = new Dictionary<string, InputTrack>(StringComparer.Ordinal);
        bool gated = false;
        long seenRoster = -1;
        bool OutputActive()
        {
            lock (_state)
                return (_current is { } item && _peer.Playback.PlayedSamples > item.PlayedAtStart
                        && _peer.Playback.QueuedSamples > 0)
                    || _peer.Playback.HasRecentOutput(TimeSpan.FromMilliseconds(_settings.HalfDuplexTailMs));
        }

        try
        {
            await foreach (var frame in _rx.Reader.ReadAllAsync(_life.Token))
            {
                var roster = _audience?.Current;
                if (roster is not null && roster.Version != seenRoster)
                {
                    seenRoster = roster.Version;
                    foreach (var key in participants.Keys.Where(key => !roster.Participants.Contains(key)).ToArray())
                    {
                        ResetInput(participants[key]);
                        participants.Remove(key);
                    }
                }
                if (frame.Samples.Length != TurnDetector.FrameSamples) continue;
                var track = device;
                if (frame.Speaker is { } speaker)
                {
                    if (roster is not null && !roster.Participants.Contains(speaker.Key)) continue;
                    if (!participants.TryGetValue(speaker.Key, out track!))
                    {
                        track = new InputTrack(_settings, speaker);
                        participants.Add(speaker.Key, track);
                    }
                }
                else if (roster is not null) continue;
                track.Frames++;

                // Half-duplex transport suppresses microphone pickup while speech plays.
                if (!_settings.FullDuplex && OutputActive())
                {
                    if (!gated)
                    {
                        ResetInput(device);
                        foreach (var participant in participants.Values) ResetInput(participant);
                        gated = true;
                    }
                    continue;
                }
                gated = false;

                CaptureFrame(track, frame.Samples);
            }
        }
        finally
        {
            ResetInput(device);
            foreach (var participant in participants.Values) ResetInput(participant);
        }
    }

    private void ResetInput(InputTrack track)
    {
        track.Detector.Reset();
        SetInputSpeaking(track, false);
        EndUtterance(track, discard: true);
    }

    // RxLoopAsync is the sole writer of track state and the aggregate speech count.
    private void SetInputSpeaking(InputTrack track, bool speaking)
    {
        if (track.Speaking == speaking) return;
        Volatile.Write(ref track.Speaking, speaking);
        Interlocked.Add(ref _speakingInputs, speaking ? 1 : -1);
    }

    private void EndUtterance(InputTrack track, bool discard)
    {
        if (discard && track.Utterance is not null && track.PreviewText is not null)
            EndPreview(track.Utterance, track.Speaker);
        if (track.PreviewLife is { } previewLife)
        {
            CancelQuietly(previewLife);
            previewLife.Dispose();
        }
        track.PreviewLife = null;
        track.Snapshot = null;
        track.ShownPrefix = null;
        track.PreviewedSamples = 0;
        track.PreviewText = null;
        track.NextPreviewMs = Math.Max(500, _settings.MinSpeechMs);
        track.Prefix = null;
        track.Utterance = null;
        track.Speech = null;
        track.SoloVersion = null;
    }

    private void CaptureFrame(InputTrack track, short[] frame)
    {
        const int previewIntervalMs = 800;
        var detector = track.Detector;
        bool speaking = IsSpeaking();
        var turn = detector.Feed(frame);
        SetInputSpeaking(track, detector.InSpeech);
        if (detector.LastFrameVoiced)
        {
            track.LastVoicedAt = DateTimeOffset.UtcNow;
            track.LastVoicedMs = _clock.ElapsedMilliseconds;
        }
        var roster = _audience?.Current;
        if (roster is null || roster.IsSolo(track.Speaker?.Key))
        {
            bool waitingForNova;
            lock (_state)
            {
                waitingForNova = _conversation is null && _active is { Answered: false };
                if (_routing is not null && detector.ConsecutiveVoicedMs >= _settings.BargeInMs)
                    CancelQuietly(_routing);
            }
            if (_settings.FullDuplex && (speaking || waitingForNova)
                && detector.ConsecutiveVoicedMs >= _settings.BargeInMs
                && Interlocked.CompareExchange(ref _bargeInLatch, 1, 0) == 0)
                Interrupt("barge_in");
        }
        if (turn is null && !detector.InSpeech)
        {
            EndUtterance(track, discard: true);
            return;
        }

        if (track.Utterance is null && roster?.IsSolo(track.Speaker?.Key) == true)
            track.SoloVersion = roster.Version;
        var utteranceId = track.Utterance ??= $"utt_{Guid.NewGuid():N}";
        var speech = track.Speech ??= Volatile.Read(ref _callSpeech);

        void ShowPreview(int endSample, string recognized)
        {
            if (endSample <= track.PreviewedSamples || string.IsNullOrWhiteSpace(recognized)) return;
            track.PreviewedSamples = endSample;
            if (track.PreviewText == recognized) return;
            track.PreviewText = recognized;
            track.NextPreviewMs = Math.Max(track.NextPreviewMs, detector.VoicedMs + previewIntervalMs);
            EmitPreview(utteranceId, recognized, track.Speaker);
        }

        if (track.Snapshot is { Recognition.IsCompleted: true } snapshot)
        {
            if (snapshot.Recognition.IsCompletedSuccessfully && snapshot.Recognition.Result is { Ok: true, Segments: { } segments })
                ShowPreview(snapshot.EndSample, SpeechCapabilities.PreviewText(snapshot.Prefix, segments));
            track.Snapshot = null;
        }
        if (track.Prefix is { Recognition.IsCompleted: true } prefix && prefix != track.ShownPrefix)
        {
            track.ShownPrefix = prefix;
            ShowPreview(prefix.EndSample, SpeechCapabilities.PreviewText(prefix));
        }

        if (turn is null)
        {
            if (_speech.StartQuietPrefix(detector, track.Prefix, _life.Token, speech.Settings.SttLanguage) is { } next)
            {
                track.Prefix = next;
                Mark("stt_prefix_start", utteranceId);
            }
            else if (detector.LastFrameVoiced && track.Snapshot is null && track.Prefix == track.ShownPrefix
                && _turns.Reader.Count == 0 && detector.VoicedMs >= track.NextPreviewMs)
            {
                track.PreviewLife ??= CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                track.Snapshot = _speech.StartPreview(detector, track.ShownPrefix, track.PreviewLife.Token, speech.Settings.SttLanguage);
                if (track.Snapshot is not null)
                {
                    track.NextPreviewMs = detector.VoicedMs + (track.PreviewText is null
                        ? Math.Max(500, _settings.MinSpeechMs) : previewIntervalMs);
                    Mark("stt_preview_start", utteranceId);
                }
            }
            return;
        }

        long committedAtMs = _clock.ElapsedMilliseconds;
        long endMs = track.Speaker is null ? track.Frames * TurnDetector.FrameMs : committedAtMs;
        long startMs = Math.Max(0, endMs - _settings.SilenceMs - turn.DurationMs);
        Mark("last_voiced_frame", utteranceId, atMs: track.LastVoicedMs);
        _turns.Writer.TryWrite(new TurnJob(utteranceId, turn, startMs, startMs + turn.DurationMs,
            track.LastVoicedAt, track.Prefix, track.PreviewedSamples, track.PreviewText, speech, track,
            track.SoloVersion, Interlocked.Increment(ref _turnSeq)));
        // Numbers only, never the sound: how far the voice stood above the room, and how long it was.
        Mark("turn_detected", utteranceId, atMs: committedAtMs, detail: string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"levelDbfs={turn.LevelDbfs:F0} roomDbfs={turn.RoomDbfs:F0} voicedMs={turn.VoicedMs} durationMs={turn.DurationMs}"));
        EndUtterance(track, discard: false);
    }

    private void RoomRosterChanged(IReadOnlyList<string> participants)
    {
        const string reason = "room_membership_changed";
        lock (_state)
        {
            if (IsClosing || !_audience!.Update(participants)) return;
            _floor.RemoveAll(turn => !AudienceAllows(turn.Job.SoloVersion));
            if (!AudienceAllows(_directRoutingSoloVersion) && _routing is { } routing)
                CancelQuietly(routing);
            var active = _active is { } current ? _hybridDelegations.Values.Append(current).Distinct() : _hybridDelegations.Values;
            foreach (var delegation in active.Where(work => !AudienceAllows(work.SoloVersion)).ToArray())
                CancelTaskSpeech(delegation, reason);
            if (_current is { } playing && !AudienceAllows(playing.SoloVersion))
            {
                CancelQuietly(playing.Cts);
                ClearPlayback();
            }
            foreach (var item in _pendingCaptions.Where(item => !AudienceAllows(item.SoloVersion)).ToArray())
            {
                _pendingCaptions.Remove(item);
                CancelQuietly(item.Cts);
                Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                    captionReason: reason, utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
            }
        }
        // Wake capture to evict departed participants even if no further audio arrives.
        _rx.Writer.TryWrite(new([]));
    }

    private void ClearPlayback()
    {
        _peer.Playback.Clear();
        if (_audience is not null) Emit("session.output_audio.cleared");
    }

    private bool AudienceAllows(long? soloVersion) => _audience?.Allows(soloVersion) != false;

    private TurnJob? AdmitRoomTurn(TurnJob job, string text)
    {
        if (_audience is null) return job;
        if (_audience.Addressed(text)) return job with { SoloVersion = null };
        return job.SoloVersion is not null && AudienceAllows(job.SoloVersion) ? job : null;
    }

    private void EmitPreview(string utteranceId, string text, VoiceProviderSpeaker? speaker)
    {
        Emit("session.input_transcript.preview", delta: text, utteranceId: utteranceId, speaker: speaker);
        Mark("stt_preview", utteranceId);
    }

    private void EndPreview(string utteranceId, VoiceProviderSpeaker? speaker)
        => Emit("session.input_transcript.preview_ended", utteranceId: utteranceId, speaker: speaker);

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
            foreach (var cue in _cues.ToArray()) CancelQuietly(cue.Cts);
            _cues.Clear();
            current = _current;
            foreach (var item in _pendingCaptions)
            {
                // Hybrid calls only: both sessions need the exact point where speech was cut off.
                if (_conversation is not null && reason == "barge_in" && ReferenceEquals(item, current)
                    && item.HeardPartial is { } heard && heard.Trim().Contains(' '))
                    EmitHeardPartial(item, heard);
                if (_conversation is not null && reason == "barge_in" && item.IsAnswer && item.Epoch == _epoch - 1
                    && item.DelegationId is { } id && _hybridDelegations.TryGetValue(id, out var owner)
                    && (!ReferenceEquals(current, item) || _peer.Playback.TryDiscardUnstarted(item.PlayedAtStart)))
                    owner.PendingAnswer ??= new(item.Sentences, null, item.Emotion);
                CancelQuietly(item.Cts);
                Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                    captionReason: reason, utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
            }
            _pendingCaptions.Clear();
            if (countAsBargeIn && _conversation is null && _active is { } delegation)
                CancelDelegation(delegation, reason);
            ClearPlayback();
            if (current is not null) CancelQuietly(current.Cts);
        }
        Mark(reason);
    }

    // Called under _state. The sentence was cut: what reached playback is the last thing said.
    private void EmitHeardPartial(SpeechItem item, string heard)
    {
        item.HeardPartial = null;
        var spoken = heard.TrimEnd().TrimEnd(',', ';', ':') + "… ";
        _conversation?.Remember("assistant", $"{spoken}(cut off here: the rest was not heard)");
        long now = _clock.ElapsedMilliseconds;
        bool cue = item.Kind is ItemKind.Acknowledgment or ItemKind.Progress;
        Emit("session.output_transcript.delta", delta: spoken, startMs: now, endMs: now,
            delegationId: item.DelegationId, captionId: item.CaptionId, captionReason: cue ? PlaybackStage(item.Kind) : null,
            utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
        Mark("speech_cut_heard", item.UtteranceId, speechId: item.CaptionId, delegationId: item.DelegationId);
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
        SuppressTaskSpeech(delegation, reason);
        CancelDelegation(delegation, reason);
    }

    private void SuppressTaskSpeech(Delegation delegation, string reason)
    {
        delegation.PendingAnswer = null;
        delegation.Finding = null;
        delegation.Draft = null;
        delegation.Prepared = null;
        if (delegation.ProgressRouting is { } progress) CancelQuietly(progress);
        if (delegation.FinalRouting is { } final) CancelQuietly(final);
        if (_current?.DelegationId == delegation.Id) ClearPlayback();
        foreach (var filler in _cues.Where(item => item.DelegationId == delegation.Id).ToArray())
            CancelQuietly(filler.Cts);
        foreach (var item in _pendingCaptions.Where(item => item.DelegationId == delegation.Id).ToArray())
        {
            _pendingCaptions.Remove(item);
            CancelQuietly(item.Cts);
            Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                captionReason: reason, utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
        }
    }

    // ---- turns -> delegations ----

    private async Task TurnLoopAsync()
    {
        await foreach (var job in _turns.Reader.ReadAllAsync(_life.Token))
        {
            if (_conversation is not null)
            {
                // Recognition of one turn never holds the next: each one lands on the floor when it is ready.
                lock (_state) _unsettled[job.Seq] = _clock.ElapsedMilliseconds;
                _ = Run("recognition", () => RecognizeAsync(job));
                continue;
            }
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

    /// <summary>Final recognition of one turn. Null when nothing usable was heard.</summary>
    private async Task<string?> TranscribeTurnAsync(TurnJob job)
    {
        Mark("stt_start", job.UtteranceId);
        string? preview = job.PreviewText;
        var stt = await _speech.TranscribeAsync(job.Turn.Pcm, job.Prefix, _life.Token, (samples, text) =>
        {
            if (Volatile.Read(ref job.Track.Speaking) || samples <= job.PreviewedSamples || text.Length == 0 || text == preview) return;
            preview = text;
            EmitPreview(job.UtteranceId, text, job.Track.Speaker);
        }, job.Speech.Settings.SttLanguage, stage => Mark(stage, job.UtteranceId)).ConfigureAwait(false);
        Mark("stt_done", job.UtteranceId);
        if (!stt.Ok)
        {
            EndPreview(job.UtteranceId, job.Track.Speaker);
            await NoteFailureAsync("stt", stt.ErrorCode!).ConfigureAwait(false);
            return null;
        }
        _sttFailStreak = 0;
        var (text, _) = GhostFilter.Filter(stt.Segments!);
        if (text.Length == 0)
        {
            EndPreview(job.UtteranceId, job.Track.Speaker);
            return null;
        }
        Emit("session.input_transcript.committed", delta: text, startMs: job.StartMs, endMs: job.EndMs,
            captionFinal: true, utteranceId: job.UtteranceId, speaker: job.Track.Speaker);
        _trace?.Invoke(_id, "voice_end", job.LastVoicedAt);
        return text;
    }

    /// <summary>A call without a conversation: every turn is delegated, one after the other.</summary>
    private async Task HandleTurnAsync(TurnJob job)
    {
        if (!DelegationAllowed())
        {
            EndPreview(job.UtteranceId, job.Track.Speaker);
            RateLimit();
            return;
        }
        if (await TranscribeTurnAsync(job).ConfigureAwait(false) is not { } text
            || AdmitRoomTurn(job, text) is not { } admitted) return;
        if (!DelegationAllowed())
        {
            RateLimit();
            return;
        }
        StartDelegation(admitted, text, [], null, VoiceEmotion.Neutral);
    }

    private async Task RecognizeAsync(TurnJob job)
    {
        string? text = null;
        try { text = await TranscribeTurnAsync(job).ConfigureAwait(false); }
        finally
        {
            lock (_state)
            {
                _unsettled.Remove(job.Seq);
                if (text is not null && !IsClosing && AdmitRoomTurn(job, text) is { } admitted)
                {
                    // Before the turn reaches the floor and so before any routing; a plain channel write.
                    if (_parallelConversation && AudienceAllows(admitted.SoloVersion))
                    {
                        Emit(HeardEvent, delta: text, startMs: job.StartMs, utteranceId: job.UtteranceId, speaker: job.Track.Speaker);
                        Mark("heard_sent", job.UtteranceId);
                    }
                    _floor.Add(new(admitted, text));
                }
            }
            _floorSignal.Release();
        }
    }

    /// <summary>
    /// The speaking path of a hybrid call. Committed turns wait on the floor while the person is still speaking, or
    /// briefly for a newer turn that is being recognized, then the speaking session decides once for all of them with the newest
    /// first. An older turn that is still being recognized never holds a newer one.
    /// </summary>
    private async Task DialogueLoopAsync()
    {
        while (true)
        {
            await _floorSignal.WaitAsync(_life.Token).ConfigureAwait(false);
            while (true)
            {
                CommittedTurn[]? batch = null;
                bool earlierStillRecognizing = false;
                lock (_state)
                {
                    if (IsClosing || _floor.Count == 0) break;
                    long newest = _floor.Max(turn => turn.Job.Seq);
                    if (!InputInSpeech && _turns.Reader.Count == 0 && !NewerRecognitionHolds(newest))
                    {
                        batch = [.. _floor.OrderBy(turn => turn.Job.Seq)];
                        _floor.Clear();
                        earlierStillRecognizing = _unsettled.Count > 0 && _unsettled.Keys.Min() < newest;
                        Interlocked.Increment(ref _turnBusy); // taken with the floor: no quiet gap before the decision
                    }
                }
                if (batch is null)
                {
                    await Task.Delay(20, _life.Token).ConfigureAwait(false);
                    continue;
                }
                try { await HandleCommittedAsync(batch, earlierStillRecognizing).ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _turnBusy); }
            }
        }
    }

    private async Task HandleCommittedAsync(CommittedTurn[] batch, bool earlierStillRecognizing)
    {
        batch = batch.Where(turn => AudienceAllows(turn.Job.SoloVersion)).ToArray();
        if (batch.Length == 0) return;
        var newest = batch[^1];
        CommittedTurn[] newTurns = [];
        if (_parallelConversation)
        {
            lock (_state)
            {
                if (IsClosing) return;
                newTurns = batch.Where(turn => !_committedUserTurns.Contains(turn.Job.Seq)).ToArray();
                foreach (var turn in newTurns) EmitUser(turn.Job, turn.Text, remember: false);
            }
        }
        var direct = TryDirectAsync(batch, earlierStillRecognizing);
        if (newTurns.Length > 0 && (newTurns.Length != 1
            || (AudibilityReply(newTurns[0].Text, newTurns[0].Job.Speech.Settings.TtsLanguage) is null
                && GreetingFallback(newTurns[0].Text, newTurns[0].Job.Speech.Settings.TtsLanguage) is null)))
        {
            Interlocked.Increment(ref _pendingWorkIntents);
            _workTurns.Writer.TryWrite(newTurns);
        }
        var (outcome, acknowledgment, emotion) = await direct.ConfigureAwait(false);
        switch (outcome)
        {
            case DirectOutcome.Handled:
                return;
            case DirectOutcome.Requeue:
                lock (_state)
                {
                    if (IsClosing) return;
                    _floor.AddRange(batch.Where(turn => AudienceAllows(turn.Job.SoloVersion)));
                }
                Mark("turn_requeued", newest.Job.UtteranceId);
                _floorSignal.Release();
                return;
        }
        if (_parallelConversation)
        {
            lock (_state)
                foreach (var turn in batch) EmitUser(turn.Job, turn.Text);
            return;
        }
        if (!DelegationAllowed())
        {
            lock (_state)
                foreach (var turn in batch) EmitUser(turn.Job, turn.Text, reason: "rate_limited");
            RateLimit();
            return;
        }
        StartDelegation(newest.Job, newest.Text, batch[..^1], acknowledgment, emotion);
    }

    private async Task WorkLoopAsync()
    {
        await foreach (var batch in _workTurns.Reader.ReadAllAsync(_life.Token))
        {
            try { await HandleWorkIntentAsync(batch).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _pendingWorkIntents); }
        }
    }

    private async Task HandleWorkIntentAsync(CommittedTurn[] batch)
    {
        batch = batch.Where(turn => AudienceAllows(turn.Job.SoloVersion)).ToArray();
        if (batch.Length == 0) return;
        Delegation? active;
        lock (_state)
        {
            var candidates = _hybridDelegations.Values.Where(work => !work.Answered).Take(2).ToArray();
            active = candidates.Length == 1 ? candidates[0] : null;
        }
        var choice = await _conversation!.ChooseWorkAsync(batch.Select(turn => SpeakerText(turn.Job, turn.Text)).ToArray(),
            active?.Request, _life.Token).ConfigureAwait(false);
        if (choice.Kind == VoiceWorkKind.None) return;
        var turn = batch[choice.UtteranceIndex];
        lock (_state)
        {
            if (IsClosing || !AudienceAllows(turn.Job.SoloVersion)) return;
            if (choice.Kind == VoiceWorkKind.Start)
            {
                if (DelegationAllowed())
                    StartDelegation(turn.Job, turn.Text, [], null, VoiceEmotion.Neutral, background: true);
                else RateLimit();
            }
            else if (active is not null && OwnsDelegation(active) && !active.Answered)
            {
                if (choice.Kind == VoiceWorkKind.Stop) CancelTaskSpeech(active, "stop");
                else
                {
                    SuppressTaskSpeech(active, "task_steered");
                    active.PendingSteer = turn.Job.UtteranceId;
                    active.ScopeUnconfirmed = true;
                    active.PendingScope = turn.Text;
                    _conversation.NoteActivity("The person changed the task. The update is awaiting delivery.");
                    Emit("session.delegation.steer", delta: turn.Text, delegationId: active.Id, utteranceId: turn.Job.UtteranceId);
                }
            }
        }
    }

    private void StartDelegation(TurnJob job, string text, CommittedTurn[] earlier,
        IReadOnlyList<string>? acknowledgment, VoiceEmotion replyEmotion, bool background = false)
    {
        var delegation = new Delegation
        {
            Id = $"deleg_{Interlocked.Increment(ref _delegationSeq)}_{Guid.NewGuid():N}"[..24],
            UtteranceId = job.UtteranceId,
            Settings = job.Speech,
            Request = background ? SpeakerText(job, text) : null,
            Turn = job.Seq,
            SoloVersion = job.SoloVersion,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
            LastHeardMs = _clock.ElapsedMilliseconds,
        };
        lock (_state)
        {
            if (IsClosing || !AudienceAllows(job.SoloVersion)) { delegation.Cts.Dispose(); return; }
            if (_conversation is null)
            {
                Interrupt("new_delegation", countAsBargeIn: false);
                if (_active is { } previous) CancelDelegation(previous);
            }
            else
                _hybridDelegations.Add(delegation.Id, delegation);
            _active = delegation;
            _delegationTimes.Enqueue(_clock.ElapsedMilliseconds);
            Interlocked.Exchange(ref _bargeInLatch, 0);
            if (!background)
            {
                foreach (var turn in earlier) EmitUser(turn.Job, turn.Text);
                EmitUser(job, text, delegation);
            }
            Emit("session.delegation.created", delta: background ? SpeakerText(job, text) : null, delegationId: delegation.Id, offsetMs: job.EndMs,
                utteranceId: job.UtteranceId);
            Mark("delegation_created", job.UtteranceId, delegationId: delegation.Id);
            // The backend already has its work event. Audio starts on the separate playback queue.
            Mark(acknowledgment is null ? "acknowledgment_unavailable" : "acknowledgment_usable",
                job.UtteranceId, delegationId: delegation.Id);
            if (acknowledgment is null || InputInSpeech || NewerInputWaiting(job.Seq))
                Mark("acknowledgment_queue_skipped", job.UtteranceId, delegationId: delegation.Id);
            else
                EnqueueSpeech(ItemKind.Acknowledgment, acknowledgment, delta: true, delegation, prepare: true,
                    emotion: replyEmotion, afterTurn: job.Seq);
        }
        Interlocked.Increment(ref _delegations);
        _ = Run("delegation-timers", () => WatchDelegationAsync(delegation));
    }

    // Called under _state. A newer turn is waiting to be heard or decided. A newer turn still being recognized
    // counts only during the grace window: a stalled recognition holds nobody's floor for long.
    private bool NewerInputWaiting(long turn)
        => _turns.Reader.Count != 0 || _floor.Any(waiting => waiting.Job.Seq > turn) || NewerRecognitionHolds(turn);

    private bool NewerRecognitionHolds(long turn)
    {
        long now = _clock.ElapsedMilliseconds;
        foreach (var (seq, detected) in _unsettled)
            if (seq > turn && now - detected < NewerTurnWait.TotalMilliseconds) return true;
        return false;
    }

    private static string SpeakerText(TurnJob job, string text)
        => job.Track.Speaker is { } participant ? $"[{participant.Name}] {text}" : text;

    private void EmitUser(TurnJob job, string text, Delegation? delegation = null, string? reason = null, bool remember = true)
    {
        if (!AudienceAllows(job.SoloVersion)) return;
        if (remember) _conversation?.Remember("user", SpeakerText(job, text));
        if (_parallelConversation && !_committedUserTurns.Add(job.Seq)) return;
        Emit("session.input_transcript.delta", delta: text, startMs: job.StartMs, endMs: job.EndMs,
            delegationId: delegation?.Id, captionId: delegation?.Id ?? job.UtteranceId, captionFinal: true,
            captionReason: reason ?? (delegation is null ? "completed" : "delegation"), utteranceId: job.UtteranceId,
            speaker: job.Track.Speaker);
    }

    private void RateLimit()
    {
        Interlocked.Increment(ref _rateLimited);
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastRateLimitedMs <= 60_000) return;
        _lastRateLimitedMs = now;
        Emit("session.notice", errorCode: "rate_limited", errorMessage: "Too many voice turns. Give it a moment.");
    }

    private async Task<(DirectOutcome Outcome, IReadOnlyList<string>? Acknowledgment, VoiceEmotion Emotion)> TryDirectAsync(
        CommittedTurn[] batch, bool earlierStillRecognizing)
    {
        var job = batch[^1].Job;
        var text = batch[^1].Text;
        var earlier = batch[..^1];
        var soloVersion = batch.Select(turn => turn.Job.SoloVersion).FirstOrDefault(version => version.HasValue);
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        var speech = job.Speech;
        int pending;
        lock (_state)
        {
            if (IsClosing) return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
            if (!AudienceAllows(soloVersion)) return (DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
            var active = _hybridDelegations.Values.Where(d => !d.Answered || d.PendingAnswer is not null
                || d.FinalRouting is not null
                || _pendingCaptions.Any(item => item.IsAnswer && item.DelegationId == d.Id)).ToArray();
            pending = active.Length;
            string command = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
            bool stop = command is "stop" or "stop that" or "cancel that" or "arrête" or "annule" or "annule ça";
            bool correction = command.StartsWith("no, i meant ", StringComparison.Ordinal)
                || command.StartsWith("non, je voulais dire ", StringComparison.Ordinal);
            if (stop || correction && !_parallelConversation)
            {
                if (pending == 1)
                {
                    CancelTaskSpeech(active[0], stop ? "stop" : "superseded");
                }
                if (!stop || pending > 1) return (DirectOutcome.Delegate, null, VoiceEmotion.Neutral);
                foreach (var turn in earlier) EmitUser(turn.Job, turn.Text);
                EmitUser(job, text, reason: "stop");
                return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
            }
            // The person has the floor again. Decide once their newer words are in.
            if (InputInSpeech || NewerInputWaiting(job.Seq))
            {
                Mark("model_decision_deferred", job.UtteranceId);
                return (DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
            }
            if (_routing is { } previous) CancelQuietly(previous);
            _routing = routing;
            _directRoutingSoloVersion = soloVersion;
        }
        CancellationTokenSource? firstSentenceLife = null;
        try
        {
            var audibilityReply = _parallelConversation && earlier.Length == 0
                ? AudibilityReply(text, speech.Settings.TtsLanguage) : null;
            Mark(audibilityReply is null ? "model_start" : "direct_audibility_check", job.UtteranceId);
            long decisionStarted = _time.GetTimestamp();
            Task<TurnChoice> Choose() => _conversation!.ChooseAsync(SpeakerText(job, text), pending, routing.Token, speech.Settings,
                earlierStillRecognizing, [.. earlier.Select(turn => SpeakerText(turn.Job, turn.Text))]);
            var choice = audibilityReply is null
                ? await Choose().ConfigureAwait(false)
                : new TurnChoice(audibilityReply, null, true, VoiceEmotion.Neutral);
            routing.Token.ThrowIfCancellationRequested();
            bool asked = false;
            if (!choice.HasDecision)
            {
                MarkDecisionUnavailable(job, choice, attempt: 1);
                // A decision lost to a failed model call is not a decision to stay silent: ask once more while the person
                // is still waiting, unless a greeting already has its answer.
                if (_parallelConversation && audibilityReply is null
                    && GreetingFallback(text, speech.Settings.TtsLanguage) is null
                    && _time.GetElapsedTime(decisionStarted) < DecisionRetryWindow)
                {
                    lock (_state)
                    {
                        if (IsClosing) return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
                        if (InputInSpeech || NewerInputWaiting(job.Seq))
                        {
                            Mark("model_decision_deferred", job.UtteranceId);
                            return (DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
                        }
                    }
                    Mark("model_decision_retry", job.UtteranceId);
                    asked = true;
                    choice = await Choose().ConfigureAwait(false);
                    routing.Token.ThrowIfCancellationRequested();
                    if (!choice.HasDecision) MarkDecisionUnavailable(job, choice, attempt: 2);
                }
            }
            // On a one-to-one call a wrongly silent turn costs more than answering an aside: one independent second look.
            if (choice.Listen && !asked && _audience is null && audibilityReply is null
                && _time.GetElapsedTime(decisionStarted) < DecisionRetryWindow)
            {
                lock (_state)
                {
                    if (IsClosing) return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
                    if (InputInSpeech || NewerInputWaiting(job.Seq))
                    {
                        Mark("model_decision_deferred", job.UtteranceId);
                        return (DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
                    }
                }
                Mark("model_listen_retry", job.UtteranceId);
                choice = await Choose().ConfigureAwait(false);
                routing.Token.ThrowIfCancellationRequested();
                if (!choice.HasDecision) MarkDecisionUnavailable(job, choice, attempt: 2);
            }
            if (choice.Listen)
            {
                lock (_state)
                {
                    if (IsClosing) return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
                    routing.Token.ThrowIfCancellationRequested();
                    foreach (var turn in batch) EmitUser(turn.Job, turn.Text);
                }
                Mark("model_listen", job.UtteranceId);
                return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
            }
            var sentences = choice.Reply ?? (_parallelConversation ? choice.Acknowledgment : null);
            if (sentences is null && _parallelConversation && !choice.HasDecision)
            {
                sentences = GreetingFallback(text, speech.Settings.TtsLanguage);
                // A person on a one-to-one call who spoke to us never gets silence. A room keeps today's behaviour.
                if (sentences is null && _audience is null && !DelegationStartedFor(batch))
                {
                    sentences = HoldingLine(speech.Settings.TtsLanguage);
                    if (sentences is not null) Mark("model_holding_line", job.UtteranceId);
                }
            }
            if (sentences is null)
            {
                Mark(_parallelConversation ? "model_no_speech" : "model_delegate", job.UtteranceId);
                return (DirectOutcome.Delegate, choice.Acknowledgment, choice.Emotion);
            }
            Mark("model_speak", job.UtteranceId);
            var emotion = choice.Emotion;

            // Admit a direct reply only after its verified text produces playable audio.
            // The queue takes ownership of the same stream after admission.
            firstSentenceLife = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            var audio = StartSentence(sentences[0], speech.Voice, speech.Settings.TtsLanguage, firstSentenceLife.Token,
                () => Mark("direct_first_tts_audio", job.UtteranceId), directFirstSentence: true, emotion: emotion);
            using var budget = new ClockBudget(routing.Token, SpeechAudioTimeout, _time);
            if (!await audio.Reader.WaitToReadAsync(budget.Token).ConfigureAwait(false))
            {
                Mark("direct_audio_fallback", job.UtteranceId);
                return (DirectOutcome.Delegate, null, VoiceEmotion.Neutral);
            }
            lock (_state)
            {
                if (IsClosing) return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
                routing.Token.ThrowIfCancellationRequested();
                if (InputInSpeech || NewerInputWaiting(job.Seq))
                    return (DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
                foreach (var turn in batch) EmitUser(turn.Job, turn.Text);
                EnqueueSpeech(ItemKind.Spoken, sentences, delta: true,
                    utteranceId: job.UtteranceId, speech: speech, firstSentence: (audio, firstSentenceLife), emotion: emotion,
                    afterTurn: job.Seq, soloVersion: soloVersion);
                firstSentenceLife = null;
            }
            return (DirectOutcome.Handled, null, VoiceEmotion.Neutral);
        }
        catch (Exception) when (!routing.IsCancellationRequested)
        {
            Mark("direct_audio_fallback", job.UtteranceId);
            return (DirectOutcome.Delegate, null, VoiceEmotion.Neutral);
        }
        catch (Exception) when (routing.IsCancellationRequested)
        {
            // Fresh speech took the floor. The turn is decided again together with what comes next.
            Mark("model_decision_cancelled", job.UtteranceId, detail: "reason=cancelled");
            return (IsClosing ? DirectOutcome.Handled : DirectOutcome.Requeue, null, VoiceEmotion.Neutral);
        }
        finally
        {
            if (firstSentenceLife is not null)
            {
                CancelQuietly(firstSentenceLife);
                firstSentenceLife.Dispose();
            }
            lock (_state)
            {
                if (ReferenceEquals(_routing, routing)) _routing = null;
                _directRoutingSoloVersion = null;
            }
        }
    }

    private static readonly TimeSpan DecisionRetryWindow = TimeSpan.FromSeconds(4);

    private void MarkDecisionUnavailable(TurnJob job, TurnChoice choice, int attempt)
        => Mark("model_decision_unavailable", job.UtteranceId,
            detail: $"reason={choice.Unavailable ?? "unspecified"} len={choice.RawLength}" + (attempt > 1 ? $" attempt={attempt}" : ""));

    /// <summary>A delegation (background work) for any of these turns is already running: it will speak for them.</summary>
    private bool DelegationStartedFor(CommittedTurn[] batch)
    {
        lock (_state)
            return _hybridDelegations.Values.Any(work => batch.Any(turn => turn.Job.Seq == work.Turn));
    }

    private static IReadOnlyList<string>? HoldingLine(string language) => language switch
    {
        "English" => ["Mmh, go on."],
        "French" => ["Mmh, je t'écoute."],
        _ => null,
    };

    private static IReadOnlyList<string>? AudibilityReply(string text, string language)
    {
        var phrase = text.Trim().TrimEnd('.', '!', '?').Replace(",", "").Replace('’', '\'').ToLowerInvariant();
        return (language, phrase) switch
        {
            ("English", "can you hear me" or "hello can you hear me" or "hey can you hear me"
                or "did you hear me" or "nova can you hear me") => ["Yes, I hear you."],
            ("French", "tu m'entends" or "est-ce que tu m'entends" or "salut tu m'entends"
                or "bonjour tu m'entends") => ["Oui, je t'entends."],
            _ => null,
        };
    }

    private static IReadOnlyList<string>? GreetingFallback(string text, string language)
    {
        string greeting = text.Trim().TrimEnd('.', '!', '?').Replace(",", "").ToLowerInvariant();
        if (language == "English" && greeting is ("hi" or "hello" or "hey" or "hello nova"
            or "hello nova how are you" or "hello noval how are you" or "how are you"))
            return ["Hey, I'm here."];
        if (language == "French" && greeting is ("salut" or "bonjour" or "salut nova" or "bonjour nova" or "ça va"))
            return ["Salut, je suis là."];
        return null;
    }

    /// <summary>Updates the visual call status if work exceeds the response budget.</summary>
    private async Task WatchDelegationAsync(Delegation d)
    {
        try { await WatchCoreAsync(d).ConfigureAwait(false); }
        finally { d.Cts.Dispose(); } // the timers are the last user of the delegation's token
    }

    private async Task WatchCoreAsync(Delegation d)
    {
        long wait = _settings.NovaTimeoutMs;
        while (true)
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(wait), d.Cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            lock (_state)
            {
                if (!OwnsDelegation(d) || d.Answered) return;
                // Words the agent said meanwhile start the wait again.
                wait = d.LastHeardMs + _settings.NovaTimeoutMs - _clock.ElapsedMilliseconds;
                if (wait > 0) continue;
                Emit("session.notice", delegationId: d.Id, errorCode: "taking_longer",
                    errorMessage: "Nova is still working on your request.");
                return;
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
            if (update.Mode == VoiceBackendUpdateModes.Activity)
            {
                // The speaking session sees new work activity immediately and may mention it in a quiet moment.
                _conversation?.NoteActivity(update.Content);
                _lastActivityMs = _clock.ElapsedMilliseconds;
                Mark("sol_activity");
                return true;
            }
            if (update.Mode == VoiceBackendUpdateModes.Hint)
            {
                // Context for the fast layer's next reply, never verified and never spoken on its own. When the moment
                // is quiet the fast layer gets one chance to weave it in (HintWakeDue); bursts coalesce into one wake.
                _conversation?.RememberHint(update.Content);
                Mark("hint_received");
                if (_parallelConversation)
                {
                    _lastHintMs = _clock.ElapsedMilliseconds;
                    _hintWakePendingSinceMs = _hintWakePendingSinceMs >= 0 ? _hintWakePendingSinceMs : _lastHintMs;
                }
                return true;
            }
            _conversation?.RememberVerified(update.Content);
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
                    var answer = Read(update.Content);
                    QueueAnswer(d, answer.Sentences, verifiedContent: update.Content, performed: answer.Performed);
                    break;
                case "spoken" when _conversation is null:
                    SpeakInterim(d, Read(update.Content));
                    break;
                case "failed":
                    QueueAnswer(d, [], notice: "work_failed");
                    break;
                case "steered":
                case "steer_unavailable":
                    lock (_state)
                    {
                        if (!OwnsDelegation(d) || d.PendingSteer != update.Content) break;
                        d.PendingSteer = null;
                        d.ScopeUnconfirmed = update.Kind != "steered";
                        if (!d.ScopeUnconfirmed && d.PendingScope is { } scope) d.Request = d.Request + "\nUpdated scope: " + scope;
                        d.PendingScope = null;
                        _conversation?.NoteActivity(d.ScopeUnconfirmed
                            ? "The running task could not receive the change."
                            : "The change reached the running task.");
                    }
                    break;
                case "progress":
                    lock (_state)
                        if (!d.Answered && !d.ScopeUnconfirmed && OwnsDelegation(d)) d.Finding = update.Content;
                    break;
                case "draft":
                    lock (_state)
                        if (!d.Answered && !d.ScopeUnconfirmed && OwnsDelegation(d)) d.Draft = update.Content;
                    break;
            }
        }
    }

    // Without a fast layer the agent speaks for itself, sounds included. Elsewhere brackets stay the words they are.
    private SpokenText Read(string content)
        => _conversation is null ? Oralizer.OralizeWithCues(content) : new(Oralizer.Oralize(content), null);

    /// <summary>The agent's own words while its turn goes on: said in order with the answer, and the work stays open.</summary>
    private void SpeakInterim(Delegation d, SpokenText words)
    {
        lock (_state)
        {
            if (IsClosing || !OwnsDelegation(d)) return;
            d.LastHeardMs = _clock.ElapsedMilliseconds;
            Mark("interim_ready", d.UtteranceId, delegationId: d.Id);
            EnqueueSpeech(ItemKind.Spoken, words.Sentences, delta: true, d, prepare: NextAfterInterim(d), performed: words.Performed);
        }
    }

    // Called under _state. Only an interim line of this work is ahead, so what follows it can be synthesized while it plays.
    private bool NextAfterInterim(Delegation d) => _queuedItems == 0
        && _current is { Kind: ItemKind.Spoken, IsAnswer: false } current && current.DelegationId == d.Id
        && !current.Cts.IsCancellationRequested;

    private async Task<bool> SpeakProgressAsync()
    {
        if (_conversation is null) return false;

        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        Delegation delegation;
        string note;
        int epoch;
        lock (_state)
        {
            if (IsClosing || _routing is not null || !UserQuiet() || IsSpeaking()
                || _hybridDelegations.Values.Any(d => d.PendingAnswer is not null)
                || _active is not { Answered: false, Finding: { } finding } active
                || (active.LastFindingAt is { } last && _clock.ElapsedMilliseconds - last < ReactionSpacingMs))
                return false;
            delegation = active;
            note = finding;
            delegation.Finding = null;
            delegation.LastFindingAt = _clock.ElapsedMilliseconds;
            delegation.ProgressRouting = _routing = routing;
            epoch = _epoch;
        }
        try
        {
            var clean = Oralizer.Oralize(note, new() { MaxSentences = 1, MinSentenceChars = 0 }).FirstOrDefault();
            if (clean is null || clean.Length > 180) return true;
            var (sentences, emotion) = await _conversation.DescribeProgressAsync(clean, routing.Token, delegation.Settings.Settings).ConfigureAwait(false);
            lock (_state)
            {
                if (sentences is null || routing.IsCancellationRequested || epoch != _epoch || IsClosing
                    || !OwnsDelegation(delegation) || !ReferenceEquals(_active, delegation)
                    || delegation.Answered || !UserQuiet()) return true;
                EnqueueSpeech(ItemKind.Progress, sentences, delta: true, delegation, emotion: emotion);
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
        return true;
    }

    private async Task<bool> PrepareDraftAsync()
    {
        if (_conversation is null) return false;
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        Delegation delegation;
        string draft;
        PreparedDraft? earlier;
        int epoch;
        lock (_state)
        {
            if (IsClosing || _routing is not null || !UserQuiet()
                || _hybridDelegations.Values.Any(d => d.PendingAnswer is not null)
                || _active is not { Answered: false, Draft: { } source } active) return false;
            delegation = active;
            draft = source.ReplaceLineEndings("\n").Trim();
            delegation.Draft = null;
            earlier = delegation.Prepared;
            epoch = _epoch;
            delegation.ProgressRouting = _routing = routing;
        }
        try
        {
            var extension = earlier is { Epoch: var preparedEpoch } && preparedEpoch == epoch
                ? DraftRemainder(draft, earlier.Source) : null;
            var excerpt = extension ?? draft;
            var plain = Oralizer.Oralize(excerpt);
            if (plain.Count == 0) return true;
            var (delivery, emotion) = await _conversation.DeliverFinalAsync(excerpt, plain, routing.Token,
                delegation.Settings.Settings, preparing: true).ConfigureAwait(false);
            lock (_state)
            {
                if (delivery is { Count: > 0 } && !routing.IsCancellationRequested && epoch == _epoch
                    && OwnsDelegation(delegation) && !delegation.Answered)
                {
                    delegation.Prepared = new(draft,
                        extension is null ? delivery : [.. earlier!.Sentences, .. delivery],
                        extension is null ? emotion : earlier!.Emotion, epoch);
                    Mark("final_draft_prepared", delegation.UtteranceId, delegationId: delegation.Id);
                }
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
        return true;
    }

    private static string? DraftRemainder(string full, string prefix)
        => full == prefix ? "" : full.StartsWith(prefix + "\n\n", StringComparison.Ordinal)
            ? full[(prefix.Length + 2)..].TrimStart() : null;

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void QueueAnswer(Delegation d, IReadOnlyList<string> sentences,
        string? verifiedContent = null, string? notice = null, IReadOnlyList<string?>? performed = null)
    {
        lock (_state)
        {
            if (!OwnsDelegation(d) || IsClosing || (_conversation is not null && d.Answered)) return;
            d.Answered = true;
            if (d.ProgressRouting is { } progress) CancelQuietly(progress);
            CancelQuietly(d.Cts);
            CancelUnstartedCues(d);
            Mark("result_ready", d.UtteranceId, delegationId: d.Id);
            if (verifiedContent?.Trim() == NothingNewContent) return;
            if (notice is null && d.ScopeUnconfirmed)
            {
                Emit("session.notice", delegationId: d.Id, errorCode: "answer_in_chat",
                    errorMessage: "The earlier answer is in chat.");
                return;
            }
            if (verifiedContent is not null) _conversation?.RememberVerified(verifiedContent);
            if (sentences.Count == 0)
            {
                Emit("session.notice", delegationId: d.Id, errorCode: notice ?? "answer_in_chat",
                    errorMessage: notice is null ? "Your answer is in chat." : "Nova could not finish this request.");
            }
            else if (_conversation is null) EnqueueAnswer(d, sentences, performed: performed);
            else
            {
                var prepared = d.Prepared;
                var prefix = verifiedContent is not null && prepared is not null && prepared.Epoch == _epoch
                    && DraftRemainder(verifiedContent.ReplaceLineEndings("\n").Trim(), prepared.Source) is not null
                    ? Oralizer.Oralize(prepared.Source) : [];
                // A provisional rendition can go to playback only after the settled receipt confirms its source.
                d.PendingAnswer = prefix.Count > 0 && sentences.Take(prefix.Count).SequenceEqual(prefix)
                    ? new([.. prepared!.Sentences, .. sentences.Skip(prefix.Count)], verifiedContent, prepared.Emotion, _epoch)
                    : new(sentences, verifiedContent);
                d.Prepared = null;
                if (!UserQuiet()) Mark("result_held_for_user", d.UtteranceId, delegationId: d.Id);
            }
        }
    }

    private bool OwnsDelegation(Delegation delegation) => AudienceAllows(delegation.SoloVersion)
        && (_conversation is null ? ReferenceEquals(_active, delegation) : _hybridDelegations.ContainsKey(delegation.Id));

    // Called under _state. A turn being recognized holds the floor only briefly: a stalled recognition must not
    // hold every answer behind it.
    private bool UserQuiet() => !InputInSpeech && Volatile.Read(ref _turnBusy) == 0
        && Volatile.Read(ref _pendingWorkIntents) == 0
        && _rx.Reader.Count == 0 && _turns.Reader.Count == 0 && _floor.Count == 0
        && !_unsettled.Values.Any(detected => _clock.ElapsedMilliseconds - detected < NewerTurnWait.TotalMilliseconds);

    private void EnqueueAnswer(Delegation delegation, IReadOnlyList<string> sentences, VoiceEmotion emotion = VoiceEmotion.Neutral,
        IReadOnlyList<string?>? performed = null)
        => EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, delegation,
            prepare: NextAfterInterim(delegation) || _queuedItems == 0 && _current is { } current && !current.Cts.IsCancellationRequested
                && (current.Kind != ItemKind.Spoken || (_conversation is not null && current.DelegationId is null)),
            isAnswer: true, emotion: emotion, performed: performed);

    // The buffer serializes this decision with Take, including the very first frame of a clip.
    private void CancelUnstartedCues(Delegation delegation)
    {
        if (!OwnsDelegation(delegation)) return;
        // Cancellation can synchronously unwind the player and remove the item.
        foreach (var item in _cues.ToArray())
        {
            if (item.DelegationId != delegation.Id) continue;
            if (!ReferenceEquals(_current, item) || _peer.Playback.TryDiscardUnstarted(item.PlayedAtStart))
            {
                _pendingCaptions.Remove(item); // No samples or transcript deltas reached the listener.
                CancelQuietly(item.Cts);
            }
        }
    }

    // Called under _state. The detector also numbers sounds discarded by recognition.
    // Unresolved speech still gets priority, even after the short floor grace expires.
    private bool HasNewerInput(Delegation work) =>
        _committedUserTurns.Any(turn => turn > work.Turn) || _unsettled.Keys.Any(turn => turn > work.Turn);

    private async Task BackendLoopAsync()
    {
        while (!_life.IsCancellationRequested)
        {
            await Task.Delay(40, _life.Token).ConfigureAwait(false);
            if (await SpeakProgressAsync().ConfigureAwait(false)) continue;
            if (await PrepareDraftAsync().ConfigureAwait(false)) continue;
            if (ReactionDue()) _ = Run("reaction", ReactToActivityAsync);
            else if (HintWakeDue()) _ = Run("hint-wake", WakeOnHintAsync);
            using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            Delegation? delegation;
            VoiceBackendUpdate? update = null;
            PendingAnswer? answer;
            lock (_state)
            {
                if (!UserQuiet() || _routing is not null) continue;
                delegation = _hybridDelegations.Values.FirstOrDefault(d => d.PendingAnswer is not null);
                if (delegation?.PendingAnswer is { } pending && _queuedItems == 0)
                {
                    delegation.PendingAnswer = null;
                    answer = pending.PreparedEpoch is { } epoch
                        && (epoch != _epoch || (_parallelConversation && HasNewerInput(delegation)))
                        ? new(Oralizer.Oralize(pending.VerifiedContent), pending.VerifiedContent) : pending;
                }
                else if (delegation is null && _pendingBackendSpeak is { } latest && !IsSpeaking())
                {
                    update = latest;
                    _pendingBackendSpeak = null;
                    var words = Read(latest.Content);
                    if (words.Sentences.Count == 0) continue;
                    answer = new(words.Sentences, latest.Content, Performed: words.Performed);
                }
                else continue;

                if (answer.PreparedEpoch is null && answer.VerifiedContent is not null && _conversation is not null)
                {
                    _routing = routing;
                    if (delegation is not null) delegation.FinalRouting = routing;
                }
            }

            IReadOnlyList<string>? delivered = answer.Sentences;
            var emotion = answer.Emotion;
            var speech = delegation?.Settings ?? Volatile.Read(ref _callSpeech);
            if (answer.PreparedEpoch is null && answer.VerifiedContent is { } content && _conversation is not null)
            {
                Mark("final_delivery_start", delegation?.UtteranceId, delegationId: delegation?.Id);
                try
                {
                    (delivered, emotion) = await _conversation.DeliverFinalAsync(content, answer.Sentences, routing.Token,
                        speech.Settings, allowPlainFallback: !_parallelConversation || delegation is null).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (routing.IsCancellationRequested) { }
            }

            lock (_state)
            {
                if (ReferenceEquals(_routing, routing)) _routing = null;
                if (delegation is not null) delegation.FinalRouting = null;
                if (IsClosing) return;
                // Decide fallback after delivery, while we can see any correction that came
                // in during composition. Only the current, verified answer can use plain speech.
                if (delivered is null && _parallelConversation && delegation is not null
                    && !HasNewerInput(delegation) && !routing.IsCancellationRequested)
                {
                    delivered = answer.Sentences;
                    emotion = VoiceEmotion.Neutral;
                }
                if (answer.PreparedEpoch is null && answer.VerifiedContent is not null && _conversation is not null)
                    Mark(delivered is null ? "final_left_in_discussion"
                        : ReferenceEquals(delivered, answer.Sentences) ? "final_delivery_plain" : "final_delivery_cued",
                        delegation?.UtteranceId, delegationId: delegation?.Id);
                if (delegation is not null)
                {
                    if (!OwnsDelegation(delegation) || delegation.ScopeUnconfirmed) continue;
                    if (!UserQuiet() || routing.IsCancellationRequested)
                    {
                        delegation.PendingAnswer = answer;
                        Mark("answer_deferred_for_user", delegation.UtteranceId, delegationId: delegation.Id);
                    }
                    else if (delivered is null)
                        // The conversation has moved on. The written answer is already in the discussion.
                        Emit("session.notice", delegationId: delegation.Id, errorCode: "answer_in_chat",
                            errorMessage: "Your answer is in chat.");
                    else EnqueueAnswer(delegation, delivered, emotion);
                }
                else if (update is not null && delivered is not null && UserQuiet() && !IsSpeaking()
                    && !routing.IsCancellationRequested)
                    EnqueueSpeech(ItemKind.Spoken, delivered, delta: true, updateId: update.UpdateId, emotion: emotion, speech: speech,
                        performed: answer.Performed);
            }
        }
    }

    // Called by the backend loop. New work activity has settled for a moment, the person is waiting
    // on a task and nobody is talking: the agent may comment or stay quiet.
    private bool ReactionDue()
    {
        if (_conversation is null || !_conversation.HasUnseenActivity) return false;
        lock (_state)
        {
            long now = _clock.ElapsedMilliseconds;
            if (IsClosing || _routing is not null || now - _lastActivityMs < ActivityQuietMs
                || now - _lastReactionMs < ReactionSpacingMs || !UserQuiet() || IsSpeaking()
                || !_hybridDelegations.Values.Any(d => !d.Answered)) return false;
            _lastReactionMs = now;
            return true;
        }
    }

    // A note from the deeper session is waiting and the moment is quiet: nobody speaking, nothing being recognized or
    // decided, nothing playing. It shares the reaction slot and its spacing; a hint that waits too long is only context.
    private bool HintWakeDue()
    {
        if (!_parallelConversation || _conversation is null || Volatile.Read(ref _hintWakePendingSinceMs) < 0) return false;
        lock (_state)
        {
            long now = _clock.ElapsedMilliseconds;
            if (IsClosing || !_conversation.HasUnseenHint || now - _hintWakePendingSinceMs > HintExpiryMs)
            {
                _hintWakePendingSinceMs = -1; // a decision already saw it, or the moment has passed
                return false;
            }
            if (_routing is not null || now - _lastHintMs < HintSettleMs || now - _lastReactionMs < ReactionSpacingMs
                || !UserQuiet() || _unsettled.Count > 0 || IsSpeaking()) return false;
            _hintWakePendingSinceMs = -1;
            _lastReactionMs = now;
            return true;
        }
    }

    private async Task WakeOnHintAsync()
    {
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        int epoch;
        lock (_state)
        {
            if (IsClosing || _routing is not null || !UserQuiet() || _unsettled.Count > 0 || IsSpeaking()) return;
            _routing = routing; // fresh speech cancels it, and interactive speech preempts it
            epoch = _epoch;
        }
        try
        {
            Mark("hint_wake");
            var (sentences, emotion) = await _conversation!.ReactToHintAsync(routing.Token, Volatile.Read(ref _callSpeech).Settings)
                .ConfigureAwait(false);
            lock (_state)
            {
                if (sentences is null || routing.IsCancellationRequested || epoch != _epoch || IsClosing
                    || !UserQuiet() || _unsettled.Count > 0 || IsSpeaking())
                {
                    Mark("hint_listen");
                    return;
                }
                EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, emotion: emotion);
                Mark("hint_spoken");
            }
        }
        catch (OperationCanceledException) when (routing.IsCancellationRequested) { Mark("hint_listen"); }
        finally
        {
            lock (_state)
                if (ReferenceEquals(_routing, routing)) _routing = null;
        }
    }

    private async Task ReactToActivityAsync()
    {
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        Delegation? delegation;
        int epoch;
        lock (_state)
        {
            if (IsClosing || _routing is not null || !UserQuiet() || IsSpeaking()) return;
            delegation = _hybridDelegations.Values.Where(d => !d.Answered).MaxBy(d => d.Turn);
            if (delegation is null) return;
            _routing = routing; // fresh speech cancels it, and interactive speech preempts it
            epoch = _epoch;
        }
        try
        {
            Mark("reaction_start", delegation.UtteranceId, delegationId: delegation.Id);
            var (sentences, emotion) = await _conversation!.ReactToActivityAsync(routing.Token, delegation.Settings.Settings).ConfigureAwait(false);
            lock (_state)
            {
                if (sentences is null || routing.IsCancellationRequested || epoch != _epoch || IsClosing
                    || !OwnsDelegation(delegation) || delegation.Answered || !UserQuiet() || IsSpeaking())
                {
                    Mark("reaction_quiet", delegation.UtteranceId, delegationId: delegation.Id);
                    return;
                }
                EnqueueSpeech(ItemKind.Progress, sentences, delta: true, delegation, emotion: emotion);
            }
        }
        catch (OperationCanceledException) when (routing.IsCancellationRequested) { }
        finally
        {
            lock (_state)
                if (ReferenceEquals(_routing, routing)) _routing = null;
        }
    }

    // ---- speaking ----

    private void EnqueueSpeech(ItemKind kind, IReadOnlyList<string> sentences, bool delta,
        Delegation? delegation = null, bool prepare = false, string? utteranceId = null, string? updateId = null,
        bool isAnswer = false, CallSpeech? speech = null,
        (SentenceAudio Audio, CancellationTokenSource Life)? firstSentence = null, VoiceEmotion emotion = VoiceEmotion.Neutral,
        long? afterTurn = null, long? soloVersion = null, IReadOnlyList<string?>? performed = null)
    {
        lock (_state)
        {
            if (IsClosing || sentences.Count == 0 || !AudienceAllows(soloVersion)
                || (delegation is not null && !OwnsDelegation(delegation)))
            {
                if (kind == ItemKind.Acknowledgment)
                    Mark("acknowledgment_queue_rejected", delegation?.UtteranceId, delegationId: delegation?.Id);
                if (firstSentence is { } unused)
                {
                    CancelQuietly(unused.Life);
                    unused.Life.Dispose();
                }
                return;
            }
            var voice = speech ?? delegation?.Settings ?? _callSpeech;
            var item = new SpeechItem
            {
                Kind = kind, Sentences = sentences, Performed = performed, Delta = delta,
                Voice = voice.Voice,
                Language = voice.Settings.TtsLanguage,
                CaptionId = $"output_{++_captionSeq}",
                DelegationId = delegation?.Id,
                UtteranceId = utteranceId ?? delegation?.UtteranceId,
                UpdateId = updateId,
                IsAnswer = isAnswer,
                Epoch = _epoch, Cts = firstSentence?.Life ?? CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
                Prepared = firstSentence?.Audio,
                Emotion = emotion,
                AfterTurn = afterTurn ?? delegation?.Turn ?? Interlocked.Read(ref _turnSeq),
                SoloVersion = soloVersion ?? delegation?.SoloVersion,
            };
            if (prepare) item.Prepared = PrepareFirstSentence(item);
            if (kind != ItemKind.Spoken) _cues.Add(item);
            Interlocked.Increment(ref _queuedItems);
            if (_speechQueue.Writer.TryWrite(item))
            {
                if (item.Delta) _pendingCaptions.Add(item);
                if (kind == ItemKind.Acknowledgment)
                    Mark("acknowledgment_queue_admitted", item.UtteranceId,
                        speechId: item.CaptionId, delegationId: item.DelegationId);
                return;
            }
            if (kind == ItemKind.Acknowledgment)
                Mark("acknowledgment_queue_rejected", item.UtteranceId,
                    speechId: item.CaptionId, delegationId: item.DelegationId);
            Interlocked.Decrement(ref _queuedItems);
            _cues.Remove(item);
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
                if (item.Cts.IsCancellationRequested || item.Epoch != _epoch || IsClosing || !AudienceAllows(item.SoloVersion))
                {
                    _cues.Remove(item);
                    item.Cts.Dispose();
                    continue;
                }
                if (DeferForUser(item))
                {
                    _cues.Remove(item);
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
                    _cues.Remove(item);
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
                : !InputInSpeech && !NewerInputWaiting(item.AfterTurn))) return false;
        if (item.IsAnswer && item.DelegationId is { } id && _hybridDelegations.TryGetValue(id, out var delegation))
            delegation.PendingAnswer ??= new(item.Sentences, null, item.Emotion);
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
            int queuedSamples = 0;
            int shown = 0;
            var audio = current;
            string text = sentences[i];
            var glyphs = item.Delta ? StringInfo.ParseCombiningCharacters(text) : [];
            bool spokenCue = item.Kind is ItemKind.Acknowledgment or ItemKind.Progress;
            void Preview(int samples)
            {
                lock (_state)
                {
                    if (item.Epoch != _epoch || ct.IsCancellationRequested || IsClosing ||
                        !_pendingCaptions.Contains(item) || glyphs.Length <= 1) return;

                    int duration = audio.TotalSamples;
                    // A streaming provider may still be generating the sentence. Until its duration is
                    // available, advance at a conservative reading pace using only audio that played.
                    int count = duration > 0
                        ? (int)((long)samples * glyphs.Length / duration)
                        : (int)((long)samples * 13 / PlaybackBuffer.SampleRate);
                    // Only the completed-sentence event publishes the entire sentence.
                    count = Math.Clamp(count, 1, glyphs.Length - 1);
                    if (count <= shown) return;
                    shown = count;
                    var preview = text[..glyphs[count]];
                    item.HeardPartial = preview;
                    Emit("session.output_transcript.preview", delta: preview, delegationId: item.DelegationId,
                        captionId: item.CaptionId, captionReason: spokenCue ? stage : null,
                        utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
                }
            }

            try
            {
                await foreach (var chunk in audio.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    lock (_state)
                    {
                        if (item.Epoch != _epoch || ct.IsCancellationRequested || IsClosing) return;
                        bool first = !any && i == 0;
                        if (first && DeferForUser(item)) return;
                        int offset = queuedSamples;
                        _peer.Playback.Enqueue(chunk, !any ? () =>
                        {
                            if (first) RecordFirstSpeechFrame(item, stage);
                            if (item.Delta) Preview(1);
                        } : null, item.Delta ? samples => Preview(offset + samples) : null);
                        queuedSamples += chunk.Length;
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
            if (any) _ttsFailStreak = 0;
            else if (text.Length > 0) throw new TtsFailure("tts_no_audio");
            if (i + 1 < sentences.Count)
                current = StartSentence(sentences[i + 1], item.Voice, item.Language, ct,
                    emotion: item.Emotion.ReactionTag() is null ? item.Emotion : VoiceEmotion.Neutral, performed: item.Performed?[i + 1]);
            Interlocked.Increment(ref _sentences);
            var final = i == sentences.Count - 1;
            if (item.Delta || final)
            {
                var spoken = text + " ";
                _peer.Playback.NotifyWhenPlayed(() =>
                {
                    lock (_state)
                    {
                        if (item.Epoch != _epoch || ct.IsCancellationRequested || IsClosing) return;
                        if (final) Mark($"{stage}_playback_complete", item.UtteranceId,
                            speechId: item.CaptionId, delegationId: item.DelegationId);
                        if (!item.Delta || !_pendingCaptions.Contains(item)) return;
                        item.HeardPartial = null;
                        if (final) _pendingCaptions.Remove(item);
                        if (text.Length == 0)
                        {
                            // A sound alone: the clip ended, and there are no words to report.
                            Emit("session.output_transcript.ended", delegationId: item.DelegationId, captionId: item.CaptionId,
                                captionReason: "completed", utteranceId: item.UtteranceId, speechId: item.CaptionId, updateId: item.UpdateId);
                            return;
                        }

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
        _ => "speech",
    };

    private void RecordFirstSpeechFrame(SpeechItem item, string stage)
    {
        Mark($"{stage}_first_tx_frame", item.UtteranceId, speechId: item.CaptionId, delegationId: item.DelegationId);
        lock (_state)
        {
            if (!item.Delta || item.Epoch != _epoch || item.Cts.IsCancellationRequested || IsClosing) return;
            Emit("session.avatar.cue", captionId: item.CaptionId, speechId: item.CaptionId,
                emotion: item.Emotion.ReactionTag() is null ? item.Emotion : VoiceEmotion.Neutral);
        }
    }

    private SentenceAudio PrepareFirstSentence(SpeechItem item) =>
        StartSentence(item.Sentences[0], item.Voice, item.Language, item.Cts.Token,
            () => Mark($"{PlaybackStage(item.Kind)}_audio_ready", item.UtteranceId,
                speechId: item.CaptionId, delegationId: item.DelegationId),
            directFirstSentence: item.Kind == ItemKind.Acknowledgment, emotion: item.Emotion, performed: item.Performed?[0]);

    private SentenceAudio StartSentence(string text, string voice, string language, CancellationToken ct,
        Action? onFirstAudio = null, bool directFirstSentence = false, VoiceEmotion emotion = VoiceEmotion.Neutral,
        string? performed = null)
    {
        var channel = Channel.CreateUnbounded<short[]>(new() { SingleWriter = true });
        var audio = new SentenceAudio(channel.Reader);
        _ = Task.Run(async () =>
        {
            try
            {
                using var budget = directFirstSentence ? new ClockBudget(ct, SpeechAudioTimeout, _time) : null;
                var synthesisToken = budget?.Token ?? ct;
                int remaining = directFirstSentence ? 12 * PlaybackBuffer.SampleRate : int.MaxValue;
                int produced = 0;
                await using var stream = await _speech.OpenSpeechAsync(text, voice, synthesisToken, emotion, language, performed).ConfigureAwait(false);
                if (!stream.Success) throw new TtsFailure(stream.ErrorCode!);
                await foreach (var chunk in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, synthesisToken).ConfigureAwait(false))
                {
                    if (chunk.Length > remaining) throw new TtsFailure("tts_audio_too_long");
                    remaining -= chunk.Length;
                    produced += chunk.Length;
                    synthesisToken.ThrowIfCancellationRequested();
                    // Keep the deadline on audio progress so a reply can finish as PCM arrives.
                    budget?.Restart(SpeechAudioTimeout);
                    onFirstAudio?.Invoke();
                    onFirstAudio = null;
                    channel.Writer.TryWrite(chunk);
                }
                audio.TotalSamples = produced;
                if (produced == 0 && text.Length == 0) Mark("sound_skipped", detail: "reason=tts_no_audio");
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (directFirstSentence && !ct.IsCancellationRequested)
            {
                channel.Writer.TryComplete(new TtsFailure("tts_timeout"));
            }
            // A sound that could not be made is no failed reply: no word was lost. Only the log says so.
            catch (Exception ex) when (text.Length == 0 && !ct.IsCancellationRequested)
            {
                Mark("sound_skipped", detail: $"reason={(ex is TtsFailure ? ex.Message : ex.GetType().Name)}");
                channel.Writer.TryComplete();
            }
            catch (Exception ex) { channel.Writer.TryComplete(ex); }
        }, CancellationToken.None);
        return audio;
    }

    private sealed class SentenceAudio(ChannelReader<short[]> reader)
    {
        private int _totalSamples;
        public ChannelReader<short[]> Reader { get; } = reader;
        public int TotalSamples
        {
            get => Volatile.Read(ref _totalSamples);
            set => Volatile.Write(ref _totalSamples, value);
        }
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
        Emit("session.notice", errorCode: isStt ? "stt_failed" : "tts_failed",
            errorMessage: isStt ? "Speech recognition missed that turn." : "This reply could not play.");
        return Task.CompletedTask;
    }
}
