using System.Net.WebSockets;
using System.Collections.Concurrent;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>The provider is at its limit of simultaneous sessions.</summary>
public sealed class VoicePipelineBusyException(int limit)
    : InvalidOperationException($"voice pipeline: at most {limit} simultaneous sessions");

/// <summary>
/// Voice Session provider that does its own WebRTC (libdatachannel) and Opus (Concentus), and is a client of the
/// <c>stt</c> and <c>tts</c> capabilities through <see cref="IVoiceCapabilityCalls"/>: it detects the end of each turn of
/// the user, delegates it to Nova, and says Nova's replies a sentence at a time. See the design note (v0.6) and
/// <see cref="PipelineSession"/>.
/// </summary>
public sealed partial class VoicePipelineProvider : IPluginProvider, IVoiceRoomSessionProvider, IVoicePipelineOptions, IVoiceRelayProvider, IRoomSpeechProvider
{
    public static string ProviderTypeName => "VoicePipeline";

    private readonly SessionSlots _slots;

    private readonly ProviderConfig _config;
    private readonly Action<string> _log;
    private readonly IVoiceCapabilityCalls? _calls;
    private readonly Func<VoicePipelineSettings, IVoicePeer> _peerFactory;
    private readonly Func<string, string, bool, CancellationToken, Task<VoiceRelayCredentials>> _mintRelay;
    private readonly Func<bool> _nativeAvailable;
    private readonly ConcurrentDictionary<string, PipelineSession> _sessions = new(StringComparer.Ordinal);
    private volatile bool _started;

    public VoicePipelineProvider(ProviderConfig config, string capabilitySlug, Action<string> log, IVoiceCapabilityCalls? calls = null)
        : this(config, log, calls, settings => new WebRtcPeer(settings, log))
    {
        CapabilitySlug = capabilitySlug;
    }

    internal VoicePipelineProvider(ProviderConfig config, Action<string> log, IVoiceCapabilityCalls? calls,
        Func<VoicePipelineSettings, IVoicePeer> peerFactory, SessionSlots? slots = null,
        Func<string, string, bool, CancellationToken, Task<VoiceRelayCredentials>>? mintRelay = null,
        Func<bool>? nativeAvailable = null)
    {
        _slots = slots ?? SessionSlots.Shared; // the native library is process-wide, so is the limit (tests give their own)
        _config = config;
        _log = log;
        _calls = calls;
        _peerFactory = peerFactory;
        _mintRelay = mintRelay ?? CloudflareTurn.MintAsync;
        _nativeAvailable = nativeAvailable ?? (() => NativeRuntime.IsAvailable(out _));
        NativeRuntime.SetLogSink(log);
    }

    /// <summary>Measures of the pipeline (bench): session id, mark, time. Never any content.</summary>
    internal Action<string, string, DateTimeOffset>? Trace { get; set; }

    /// <summary>The clock of each session's response budgets (tests give one that does not move).</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public string Name => _config.DisplayName ?? "Leaf Voice";
    public string DisplayName => Name;
    public string ProviderType => ProviderTypeName;
    public string VoiceProviderId => _config.EntitySlug ?? "voice-pipeline";
    public string DefaultModel => "pipeline";
    public VoiceInferenceTarget? InferenceTarget => VoicePipelineSettings.From(_config).InferenceTarget;
    /// <summary>Encodes <c>tts-provider/voice</c>; without the provider part, the setting <c>ttsProvider</c> serves.</summary>
    public string DefaultVoice => "Serena";
    public string SpeechToTextProvider => VoicePipelineSettings.From(_config).SttProvider;
    public string DefaultSpeechProvider => VoicePipelineSettings.From(_config).TtsProvider;
    public string? DefaultListeningLanguage => VoicePipelineSettings.From(_config).SttLanguage;

    public bool AllowsSpeechProvider(string provider)
        => VoicePipelineSettings.From(_config).AllowsTtsProvider(provider);

    public Task SetNextVoiceAsync(string providerSessionId, string voice, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(providerSessionId, out var session) || !session.TrySetNextVoice(voice))
            throw new KeyNotFoundException("Voice session is not connected");
        return Task.CompletedTask;
    }
    public Task SetCallSettingsAsync(string providerSessionId, VoiceCallSettingsUpdate update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(providerSessionId, out var session) || !session.TrySetCallSettings(update))
            throw new KeyNotFoundException("The voice session is closed");
        return Task.CompletedTask;
    }

    public string CapabilitySlug { get; private set; } = "voice-session";
    public Dictionary<string, ParameterSchema> InputParameters => new();
    public ReturnSchema OutputSchema => new() { ContentType = "application/json" };
    public bool IsProxy => false;
    public bool SupportsProgress => false;
    public bool SupportsRerun => false;
    public TimeSpan HealthCheckInterval => TimeSpan.FromMinutes(1);
    public bool SupportsBackendUpdates => true;
    public bool SupportsDelegationCancellation => true;
    public bool SupportsExactTurnResults => true;

    public bool RelayAvailable => RelayKey(VoicePipelineSettings.From(_config)) is not null;

    private string? RelayKey(VoicePipelineSettings settings)
        => _started && _calls is not null && settings.TurnEnabled && settings.Problem() is null
            && CloudflareTurn.ValidKeyId(settings.TurnKeyId) && _nativeAvailable()
            ? ProviderKeyBindings.Release(_config, CloudflareTurn.Origin)
            : null;

    public Task<VoiceRelayCredentials> MintRelayCredentialsAsync(CancellationToken ct)
        => MintRelayCredentialsAsync(supportsAlternateTurnPorts: false, ct);

    public async Task<VoiceRelayCredentials> MintRelayCredentialsAsync(bool supportsAlternateTurnPorts, CancellationToken ct)
    {
        var settings = VoicePipelineSettings.From(_config);
        var secret = RelayKey(settings) ?? throw new InvalidOperationException("TURN relay is unavailable");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        return await _mintRelay(settings.TurnKeyId, secret, supportsAlternateTurnPorts, timeout.Token)
            .WaitAsync(timeout.Token).ConfigureAwait(false);
    }

    public string? StatusDetail { get; private set; }

    public Task<bool> StartAsync(CancellationToken ct = default)
    {
        _started = true;
        return Task.FromResult(true);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _started = false;
        foreach (var id in _sessions.Keys.ToArray())
        {
            try { await CloseVoiceSessionAsync(id, ct).ConfigureAwait(false); }
            catch { }
        }
        // Not rtcCleanup: the library is shared by the whole process (and by the provider that replaces this one).
    }

    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default)
    {
        StatusDetail = null;
        if (!_started) return Task.FromResult(BackendStatus.Stopped);
        if (VoicePipelineSettings.From(_config).Problem() is { } problem) { StatusDetail = problem; return Task.FromResult(BackendStatus.Error); }
        if (_calls is null) { StatusDetail = "this host does not provide the speech capabilities (IVoiceCapabilityCalls)"; return Task.FromResult(BackendStatus.Error); }
        if (!NativeRuntime.IsAvailable(out var detail))
        {
            StatusDetail = detail;
            return Task.FromResult(OperatingSystem.IsWindows() ? BackendStatus.Error : BackendStatus.Unsupported);
        }
        return Task.FromResult(BackendStatus.Running);
    }

    public string? GetProxyTargetUrl() => null;
    public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default) => Task.FromResult<JobResult?>(null);

    public async Task<VoiceSessionCreateResult> CreateVoiceSessionAsync(VoiceSessionCreateRequest request,
        Func<VoiceProviderEvent, Task> onEvent, CancellationToken ct)
    {
        if (!_started) throw new InvalidOperationException("voice pipeline: the provider is not started");
        if (_calls is null) throw new InvalidOperationException("voice pipeline: the host provides no speech capabilities");
        if (request.CallAuthorization is null) throw new InvalidOperationException("voice pipeline: the session carries no call authorization");
        if (request.RoomAgentName is null && (string.IsNullOrWhiteSpace(request.OfferSdp) || request.OfferSdp.Length > 256_000))
            throw new ArgumentException("A valid SDP offer is required", nameof(request));
        if (request.RoomAgentName is { } roomName && (string.IsNullOrWhiteSpace(roomName) || roomName.Length > 100))
            throw new ArgumentException("A room requires a valid Agent name", nameof(request));
        var settings = VoicePipelineSettings.From(_config) with
        {
            ListeningLanguage = request.ListeningLanguage,
            ReplyLanguage = request.ReplyLanguage,
            AvatarMode = request.AvatarMode,
            RelayIceServer = request.RelayIceServer,
        };
        if (settings.Problem() is { } problem) throw new InvalidOperationException($"voice pipeline: {problem}");
        var (ttsProvider, voice) = ParseVoice(request.Voice, settings);
        settings = settings with { TtsProvider = ttsProvider };

        if (!_slots.TryAcquire(settings.MaxSessions)) throw new VoicePipelineBusyException(settings.MaxSessions);
        IVoicePeer? peer = null;
        PipelineSession? session = null;
        var registered = false;
        try
        {
            peer = request.RoomAgentName is { } agentName ? new RoomVoicePeer(agentName) : _peerFactory(settings);
            var providerSessionId = $"vp_{Guid.NewGuid():N}"[..19];
            var conversation = request.AcceptsExactTurnResults && settings.InferenceTarget is not null
                ? new PipelineConversation(_calls, request, settings,
                    stage => _log($"[voice-pipeline] {providerSessionId}: stage={stage}"), Time) : null;
            var speech = new SpeechCapabilities(_calls, request.CallAuthorization, settings, ttsProvider, voice,
                parallelFinals: conversation is not null);
            session = new PipelineSession(providerSessionId, settings, peer, speech, onEvent, _log, Trace, conversation,
                request.ParallelConversation, Time);
            var answer = await peer.NegotiateAsync(request.OfferSdp, ct).ConfigureAwait(false);
            if (!_sessions.TryAdd(providerSessionId, session)) throw new InvalidOperationException("duplicate session id");
            registered = true;
            _ = session.Closed.ContinueWith(_ => RemoveClosedSession(session), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            session.Start();
            return new VoiceSessionCreateResult(providerSessionId, answer);
        }
        catch
        {
            if (registered)
                await CloseVoiceSessionAsync(session!.Id, ct).ConfigureAwait(false);
            else
            {
                // Never started: release what was taken.
                try { peer?.Dispose(); } catch { }
                _slots.Release();
            }
            throw;
        }
    }

    /// <summary>
    /// <c>provider/voice</c> (the opaque voice key of Voice Session) or a bare voice. The key comes from the client side, so the
    /// provider it names must be the configured <c>ttsProvider</c> or one of <c>ttsProviders</c>; any other is refused.
    /// </summary>
    internal static (string Provider, string Voice) ParseVoice(string? key, VoicePipelineSettings settings)
    {
        key = key?.Trim() ?? "";
        int slash = key.IndexOf('/');
        if (slash > 0 && slash < key.Length - 1)
        {
            var named = key[..slash];
            if (!settings.AllowsTtsProvider(named))
                throw new ArgumentException("The voice key names a text-to-speech provider that is not configured for this provider", nameof(key));
            return (named, key[(slash + 1)..]);
        }
        return (settings.TtsProvider, key.Length > 0 ? key : "Serena");
    }

    /// <summary>Records the update and returns: it never awaits the host, which holds its gate while it calls this.</summary>
    public Task SendDelegationUpdateAsync(string providerSessionId, string delegationId, VoiceDelegationUpdate update, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(providerSessionId, out var session) || !session.OnDelegationUpdate(delegationId, update))
            throw new KeyNotFoundException("Voice session is not connected");
        return Task.CompletedTask;
    }

    public Task SendBackendUpdateAsync(string providerSessionId, VoiceBackendUpdate update, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(providerSessionId, out var session) || !session.OnBackendUpdate(update))
            throw new KeyNotFoundException("Voice session is not connected");
        return Task.CompletedTask;
    }

    /// <summary>Idempotent: a session already closed (or unknown) is not an error.</summary>
    public async Task CloseVoiceSessionAsync(string providerSessionId, CancellationToken ct)
    {
        PipelineSession? session;
        lock (_sessions)
            if (!_sessions.TryGetValue(providerSessionId, out session)) return;
        await session.CloseAsync().ConfigureAwait(false);
        if (session.Closed.IsCompletedSuccessfully) RemoveClosedSession(session);
    }

    private void RemoveClosedSession(PipelineSession session)
    {
        // A concurrent explicit close must see the slot released when it sees the session removed.
        lock (_sessions)
            if (_sessions.TryRemove(new KeyValuePair<string, PipelineSession>(session.Id, session)))
                _slots.Release();
    }

    public Task<bool> RunRoomMediaAsync(string providerSessionId, WebSocket socket, CancellationToken ct)
        => _sessions.TryGetValue(providerSessionId, out var session)
            ? session.RunRoomMediaAsync(socket, ct) : Task.FromResult(false);

    internal PipelineMetrics? MetricsOf(string providerSessionId)
        => _sessions.TryGetValue(providerSessionId, out var s) ? s.Metrics : null;

    internal int LiveSessions => _slots.Count;

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>The live sessions of a process and their limit. One shared instance in production; a test gives its own.</summary>
internal sealed class SessionSlots
{
    public static readonly SessionSlots Shared = new();
    private int _count;
    public int Count => Volatile.Read(ref _count);

    public bool TryAcquire(int max)
    {
        if (Interlocked.Increment(ref _count) <= max) return true;
        Interlocked.Decrement(ref _count);
        return false;
    }

    public void Release() => Interlocked.Decrement(ref _count);
}
