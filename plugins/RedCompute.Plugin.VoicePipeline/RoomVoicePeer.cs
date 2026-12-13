using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>Media from a RedLeaf extension, bound to a single VoicePipeline session.</summary>
internal sealed class RoomVoicePeer(string agentName) : IVoicePeer
{
    private const int MaxMessageBytes = 48_000;
    private const int MaxParticipants = 64;

    private readonly object _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<string> _events = Channel.CreateBounded<string>(256);
    private readonly Dictionary<string, VoiceProviderSpeaker> _speakers = new(StringComparer.Ordinal);
    private bool _attached, _disposed;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public PlaybackBuffer Playback { get; } = new();
    public string RoomAgentName { get; } = agentName;
    public Action<VoicePeerFrame>? OnAudioFrame { get; set; }
    public Action<IReadOnlyList<string>>? OnRoomRoster { get; set; }
    public Action? OnOpened { get; set; }
    public Action<string>? OnFailed { get; set; }

    public Task<string> NegotiateAsync(string offerSdp, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(string.Empty);
    }

    public bool SendText(string json)
    {
        if (_events.Writer.TryWrite(json)) return true;
        OnFailed?.Invoke("room_media_congested");
        return false;
    }

    public async Task<bool> RunAsync(WebSocket socket, CancellationToken ct)
    {
        CancellationTokenSource life;
        lock (_gate)
        {
            if (_attached || _disposed) return false;
            _attached = true;
            life = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, ct);
        }

        using (life)
        {
            OnOpened?.Invoke();
            var receiving = ReceiveAsync(socket, life.Token);
            var sending = SendAsync(socket, life.Token);
            var disconnectReason = "room_media_closed";
            try
            {
                var finished = await Task.WhenAny(receiving, sending).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { }
            catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidDataException)
            {
                disconnectReason = "room_media_failed";
            }
            finally
            {
                if (!life.IsCancellationRequested) OnFailed?.Invoke(disconnectReason);
                await life.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(receiving, sending).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or JsonException or InvalidDataException) { }
            }
        }
        return true;
    }

    private async Task ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[MaxMessageBytes];
        while (!ct.IsCancellationRequested)
        {
            int size = 0;
            ValueWebSocketReceiveResult frame;
            do
            {
                if (size == buffer.Length) throw new InvalidDataException("Room message is too large.");
                frame = await socket.ReceiveAsync(buffer.AsMemory(size), ct).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return;
                if (frame.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Expected a room media message.");
                size += frame.Count;
            }
            while (!frame.EndOfMessage);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, size));
            ReceiveMessage(document.RootElement);
        }
    }

    private void ReceiveMessage(JsonElement message)
    {
        switch (String(message, "type"))
        {
            case "roster":
                ApplyRoster(message);
                break;
            case "audio":
                if (String(message, "speaker") is not { } id || !_speakers.TryGetValue(id, out var speaker))
                    break;
                if (message.TryGetProperty("pcm", out var pcm) && pcm.ValueKind == JsonValueKind.String
                    && pcm.TryGetBytesFromBase64(out var data) && data.Length == TurnDetector.FrameSamples * sizeof(short))
                {
                    var samples = new short[TurnDetector.FrameSamples];
                    for (var i = 0; i < samples.Length; i++)
                        samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i * sizeof(short)));
                    OnAudioFrame?.Invoke(new(samples, speaker));
                }
                else throw new InvalidDataException("Invalid room audio frame.");
                break;
            default:
                throw new InvalidDataException("Unknown room media message.");
        }
    }

    private void ApplyRoster(JsonElement message)
    {
        if (!message.TryGetProperty("participants", out var participants) || participants.ValueKind != JsonValueKind.Array
            || participants.GetArrayLength() > MaxParticipants)
            throw new InvalidDataException("Invalid room roster.");
        _speakers.Clear();
        foreach (var entry in participants.EnumerateArray())
        {
            var avatarUrl = String(entry, "avatarUrl");
            if (String(entry, "key") is not { Length: > 0 and <= 96 } key
                || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
                || String(entry, "name") is not { Length: > 0 and <= 100 } name
                || string.IsNullOrWhiteSpace(name) || avatarUrl?.Length > 512
                || !_speakers.TryAdd(key, new(key, name, avatarUrl)))
                throw new InvalidDataException("Invalid room participant.");
        }
        OnRoomRoster?.Invoke(_speakers.Keys.ToArray());
    }

    private static string? String(JsonElement value, string property)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private async Task SendAsync(WebSocket socket, CancellationToken ct)
    {
        var samples = new short[PlaybackBuffer.FrameSamples];
        var bytes = new byte[samples.Length * sizeof(short)];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        do
        {
            // Give playback a slot even when a burst of captions is in flight.
            for (var i = 0; i < 8 && _events.Reader.TryRead(out var json); i++)
                await socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, ct)
                    .ConfigureAwait(false);
            if (!Playback.Take(samples)) continue;
            for (var i = 0; i < samples.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short)), samples[i]);
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _closed.Cancel();
        _events.Writer.TryComplete();
        _closed.Dispose();
    }
}
