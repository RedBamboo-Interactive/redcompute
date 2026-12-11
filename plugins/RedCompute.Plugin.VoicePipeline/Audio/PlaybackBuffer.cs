namespace RedCompute.Plugin.VoicePipeline.Audio;

/// <summary>
/// What the provider says, as 48 kHz mono PCM waiting for the 20 ms transmit clock. It also answers "has this been
/// played yet" (a callback once everything queued so far was handed to the transport) and "stop now" (a barge-in
/// empties it and drops those callbacks, so a sentence that was cut is never reported as spoken).
/// </summary>
internal sealed class PlaybackBuffer
{
    public const int SampleRate = 48000;
    public const int FrameSamples = 960; // 20 ms

    private readonly object _lock = new();
    private readonly Queue<short[]> _chunks = new();
    private int _headOffset;
    private long _queued, _enqueued, _played;
    private readonly List<(long Target, Action Callback)> _markers = new();
    private long _lastTakeTicks = long.MinValue;
    private bool _wasEmpty = true;
    private int _silenceOwed;

    /// <summary>Silent frames sent after a cut, so the browser's jitter buffer and decoder do not stretch the last sound.</summary>
    public const int SilenceFramesAfterClear = 4;

    /// <summary>Raised when audio starts again after the buffer was empty (the first frame is about to leave).</summary>
    public Action? PlaybackStarted { get; set; }

    public long QueuedSamples { get { lock (_lock) return _queued; } }
    public long PlayedSamples { get { lock (_lock) return _played; } }
    public TimeSpan Queued => TimeSpan.FromSeconds((double)QueuedSamples / SampleRate);

    public void Enqueue(short[] pcm48k, Action? onFirstFrame = null, Action<int>? onProgress = null)
    {
        if (pcm48k.Length == 0) return;
        lock (_lock)
        {
            if (onFirstFrame is not null) _markers.Add((_enqueued + 1, onFirstFrame));
            if (onProgress is not null)
            {
                const int interval = 4 * FrameSamples;
                for (int offset = interval; offset < pcm48k.Length; offset += interval)
                {
                    int consumed = offset;
                    _markers.Add((_enqueued + consumed, () => onProgress(consumed)));
                }
                _markers.Add((_enqueued + pcm48k.Length, () => onProgress(pcm48k.Length)));
            }
            _chunks.Enqueue(pcm48k);
            _queued += pcm48k.Length;
            _enqueued += pcm48k.Length;
        }
    }

    /// <summary>Runs <paramref name="callback"/> once all audio queued so far was played; at once if there is none.</summary>
    public void NotifyWhenPlayed(Action callback)
    {
        lock (_lock)
        {
            if (_played < _enqueued) { _markers.Add((_enqueued, callback)); return; }
        }
        callback();
    }

    /// <summary>Takes the next 20 ms frame (padded with silence at the end of the audio). False when there is nothing to play.</summary>
    public bool Take(Span<short> frame)
    {
        List<Action>? due = null;
        bool started = false;
        lock (_lock)
        {
            if (_queued == 0)
            {
                _wasEmpty = true;
                if (_silenceOwed <= 0) return false;
                _silenceOwed--;
                frame.Clear(); // not playback: nothing played, no marker, no started event
                return true;
            }
            _silenceOwed = 0;
            if (_wasEmpty) { started = true; _wasEmpty = false; }
            int filled = 0;
            while (filled < frame.Length && _chunks.Count > 0)
            {
                var head = _chunks.Peek();
                int n = Math.Min(frame.Length - filled, head.Length - _headOffset);
                head.AsSpan(_headOffset, n).CopyTo(frame.Slice(filled));
                filled += n;
                _headOffset += n;
                if (_headOffset >= head.Length) { _chunks.Dequeue(); _headOffset = 0; }
            }
            if (filled < frame.Length) frame.Slice(filled).Clear();
            _queued -= filled;
            _played += filled;
            _lastTakeTicks = Environment.TickCount64;
            for (int i = 0; i < _markers.Count;)
            {
                if (_markers[i].Target <= _played) { (due ??= new()).Add(_markers[i].Callback); _markers.RemoveAt(i); }
                else i++;
            }
        }
        if (started) { try { PlaybackStarted?.Invoke(); } catch { } }
        if (due != null) foreach (var callback in due) { try { callback(); } catch { } }
        return true;
    }

    /// <summary>Drops everything not played and the callbacks waiting for it. Returns the samples dropped.</summary>
    public long Clear()
    {
        lock (_lock)
        {
            long dropped = _queued;
            if (dropped > 0) _silenceOwed = SilenceFramesAfterClear;
            DiscardQueued();
            return dropped;
        }
    }

    /// <summary>Drop the sole owner's audio only if the transmit clock has never taken a sample from it.</summary>
    public bool TryDiscardUnstarted(long playedAtStart)
    {
        lock (_lock)
        {
            if (_played != playedAtStart) return false;
            DiscardQueued();
            return true;
        }
    }

    private void DiscardQueued()
    {
        _chunks.Clear();
        _headOffset = 0;
        _queued = 0;
        _enqueued = _played;
        _markers.Clear();
        _wasEmpty = true;
    }

    public bool HasRecentOutput(TimeSpan tail)
    {
        lock (_lock)
            return _lastTakeTicks != long.MinValue && Environment.TickCount64 - _lastTakeTicks < tail.TotalMilliseconds;
    }

    /// <summary>Audio is queued, or a frame left less than <paramref name="tail"/> ago.</summary>
    public bool IsActive(TimeSpan tail)
    {
        lock (_lock)
        {
            if (_queued > 0) return true;
            return _lastTakeTicks != long.MinValue && Environment.TickCount64 - _lastTakeTicks < tail.TotalMilliseconds;
        }
    }
}
