namespace RedCompute.Plugin.VoicePipeline.Audio;

/// <summary>One finished turn of the user: 16 kHz mono PCM, with what the detector measured.</summary>
internal sealed record DetectedTurn(short[] Pcm, int VoicedMs, int DurationMs, long FirstFrame, long LastActiveFrame)
{
    /// <summary>How loud the voice arrived, and the room around it. Numbers only, for the call's log.</summary>
    public double LevelDbfs { get; init; }
    public double RoomDbfs { get; init; }
}

/// <summary>
/// Energy VAD with a hold, and the end-of-turn rule: a turn starts after a short run of voiced frames (the audio just
/// before it is kept), a dip below the threshold shorter than the hold does not count as silence, and the turn ends
/// after <see cref="SilenceMs"/> of silence, or at <see cref="MaxTurnMs"/>. A turn with less than
/// <see cref="MinSpeechMs"/> of voice (a click, a cough) is dropped. Frames are 20 ms at 16 kHz and time is counted in
/// frames, so the detector is deterministic.
/// Faint sound, which stands out from a quiet room without reaching <see cref="ThresholdDbfs"/>, never starts a turn and
/// never counts as voice. It only keeps what belongs to a voice: the weak words just before it, and the ones after it,
/// each for <see cref="EdgeMs"/> at most.
/// </summary>
internal sealed class TurnDetector
{
    public const int FrameMs = 20;
    public const int SampleRate = 16000;
    public const int FrameSamples = SampleRate * FrameMs / 1000; // 320

    public double ThresholdDbfs { get; init; } = -45;
    /// <summary>The lowest level of a faint sound, reached in a quiet room. At or above <see cref="ThresholdDbfs"/>, faint sound is ignored.</summary>
    public double QuietThresholdDbfs { get; init; } = -55;
    public int HoldMs { get; init; } = 120;
    public int SilenceMs { get; init; } = 700;
    public int MinSpeechMs { get; init; } = 300;
    public int MaxTurnMs { get; init; } = 30_000;
    public int PreRollMs { get; init; } = 200;
    public int StartMs { get; init; } = 40;

    /// <summary>How long faint sound is kept before a voice, and how long it holds the turn open after one.</summary>
    public const int EdgeMs = 800;
    private const int EdgeGapMs = 200; // a longer gap before the voice, and the faint sound was something else

    // A faint sound stands this far above the room. The room is the level one frame in ten stays under, over three seconds:
    // the gaps between words are enough to measure it, so it holds while somebody speaks.
    private const double VoiceOverRoomDb = 10;
    private const int RoomFrames = 3000 / FrameMs, MinRoomFrames = 10;
    private readonly double[] _room = new double[RoomFrames], _sorted = new double[RoomFrames];
    private int _roomCount, _roomNext;
    private double _voicedPower;

    private readonly List<(short[] Pcm, bool Faint)> _preRoll = new();
    private readonly List<short[]> _turn = new();
    private bool _inSpeech;
    private int _hold, _voicedFrames, _silenceFrames, _consecutiveVoiced, _sinceVoice;
    private long _frameIndex, _firstFrame, _lastActiveFrame;

    public bool InSpeech => _inSpeech;
    public bool LastFrameVoiced { get; private set; }
    public int ConsecutiveVoicedMs => _consecutiveVoiced * FrameMs;
    public int VoicedMs => _voicedFrames * FrameMs;
    public int CapturedSamples => _turn.Count * FrameSamples;
    public int Discarded { get; private set; }
    public long FrameIndex => _frameIndex;

    // The same cut used by the final turn after enough quiet frames have arrived.
    private int TailFrames => Math.Max(1, PreRollMs / FrameMs);
    private int EdgeFrames => QuietThresholdDbfs < ThresholdDbfs ? EdgeMs / FrameMs : 0;
    public int QuietPrefixSamples => _inSpeech && _voicedFrames * FrameMs >= MinSpeechMs && _silenceFrames >= TailFrames
        ? (_turn.Count - _silenceFrames + TailFrames) * FrameSamples
        : 0;

    public short[] CopySpeechSlice(int firstSample, int endSample)
    {
        var pcm = new short[endSample - firstSample];
        int firstFrame = firstSample / FrameSamples;
        int endFrame = endSample / FrameSamples;
        for (int frame = firstFrame; frame < endFrame; frame++)
            _turn[frame].CopyTo(pcm, (frame - firstFrame) * FrameSamples);
        return pcm;
    }

    public static double Dbfs(ReadOnlySpan<short> frame)
    {
        if (frame.Length == 0) return -180;
        double sum = 0;
        foreach (var s in frame) { double v = s / 32768.0; sum += v * v; }
        double rms = Math.Sqrt(sum / frame.Length);
        return rms <= 1e-9 ? -180 : 20 * Math.Log10(rms);
    }

    /// <summary>The level of the room without the voice, or null before there is enough sound to tell.</summary>
    public double? RoomDbfs { get; private set; }

    /// <summary>Adds one level to what is known of the room, and returns the level above which a sound stands out from it.</summary>
    private double FaintThreshold(double level)
    {
        _room[_roomNext] = level;
        _roomNext = (_roomNext + 1) % RoomFrames;
        if (_roomCount < RoomFrames) _roomCount++;
        if (_roomCount < MinRoomFrames) return ThresholdDbfs;
        Array.Copy(_room, _sorted, _roomCount);
        Array.Sort(_sorted, 0, _roomCount);
        double room = _sorted[_roomCount / 10];
        RoomDbfs = room;
        return Math.Min(ThresholdDbfs, Math.Max(QuietThresholdDbfs, room + VoiceOverRoomDb));
    }

    /// <summary>Forgets the open turn. What is known of the room stays: it is the same room.</summary>
    public void Reset()
    {
        _voicedPower = 0;
        _preRoll.Clear();
        _turn.Clear();
        _inSpeech = false;
        _hold = _voicedFrames = _silenceFrames = _consecutiveVoiced = _sinceVoice = 0;
    }

    /// <summary>The first kept frame of a turn: back over the faint sound that leads to the voice, then the pre-roll.</summary>
    private int TurnStart(int firstVoiced)
    {
        int start = firstVoiced, gap = 0;
        for (int i = firstVoiced - 1; i >= Math.Max(0, firstVoiced - EdgeFrames) && gap < EdgeGapMs / FrameMs; i--)
        {
            if (_preRoll[i].Faint) { start = i; gap = 0; }
            else gap++;
        }
        return Math.Max(0, start - TailFrames);
    }

    /// <summary>Feeds one frame. Returns the turn this frame finished, if it did.</summary>
    public DetectedTurn? Feed(short[] frame)
    {
        _frameIndex++;
        double level = Dbfs(frame);
        bool faint = level > FaintThreshold(level);
        bool voiced = level > ThresholdDbfs;
        LastFrameVoiced = voiced;
        if (voiced) { _hold = Math.Max(1, HoldMs / FrameMs); _consecutiveVoiced++; }
        else { if (_hold > 0) _hold--; _consecutiveVoiced = 0; }
        bool active = voiced || _hold > 0;
        _sinceVoice = active ? 0 : _sinceVoice + 1;
        active |= faint && _sinceVoice <= EdgeFrames;

        if (!_inSpeech)
        {
            _preRoll.Add((frame, faint));
            int startFrames = Math.Max(1, StartMs / FrameMs);
            int keep = EdgeFrames + TailFrames + startFrames;
            while (_preRoll.Count > keep) _preRoll.RemoveAt(0);
            if (_consecutiveVoiced * FrameMs >= StartMs)
            {
                _inSpeech = true;
                for (int i = TurnStart(_preRoll.Count - startFrames); i < _preRoll.Count; i++) _turn.Add(_preRoll[i].Pcm);
                _preRoll.Clear();
                _voicedFrames = _consecutiveVoiced;
                _voicedPower = _voicedFrames * Math.Pow(10, level / 10);
                _silenceFrames = 0;
                _firstFrame = _frameIndex - _turn.Count + 1;
                _lastActiveFrame = _frameIndex;
            }
            return null;
        }

        _turn.Add(frame);
        if (active) { _silenceFrames = 0; _lastActiveFrame = _frameIndex; if (voiced) { _voicedFrames++; _voicedPower += Math.Pow(10, level / 10); } }
        else _silenceFrames++;

        if (_silenceFrames * FrameMs < SilenceMs && _turn.Count * FrameMs < MaxTurnMs) return null;

        int voicedMs = _voicedFrames * FrameMs;
        int trailing = Math.Max(0, _silenceFrames - TailFrames); // keep a little tail
        var frames = trailing > 0 ? _turn.GetRange(0, _turn.Count - trailing) : _turn;
        DetectedTurn? result = null;
        if (voicedMs >= MinSpeechMs)
        {
            var pcm = new short[frames.Count * FrameSamples];
            for (int i = 0; i < frames.Count; i++) frames[i].CopyTo(pcm, i * FrameSamples);
            result = new DetectedTurn(pcm, voicedMs, frames.Count * FrameMs, _firstFrame, _lastActiveFrame)
            {
                LevelDbfs = 10 * Math.Log10(_voicedPower / _voicedFrames), RoomDbfs = RoomDbfs ?? -180,
            };
        }
        else Discarded++;
        Reset();
        return result;
    }
}
