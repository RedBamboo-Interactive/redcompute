using System.Runtime.InteropServices;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

public sealed partial class VoicePipelineProvider
{
    // A room speaks only text already cleared by the external conversation's egress review.
    // Do not start the local assistant, browser peer, fast replies or delegation pipeline here.
    public async Task<RoomSpeechOutput> ProcessRoomTurnAsync(RoomSpeechTurn turn,
        VoiceCallAuthorization authorization, CancellationToken ct)
    {
        if (!_started || _calls == null) throw new InvalidOperationException("Voice Pipeline is unavailable.");
        var settings = VoicePipelineSettings.From(_config) with
            { ListeningLanguage = turn.ListeningLanguage, ReplyLanguage = turn.ReplyLanguage };
        if (settings.Problem() != null) throw new InvalidOperationException("Invalid voice settings.");
        var (provider, voice) = ParseVoice(turn.Voice, settings);
        if (turn.Pcm == null && turn.Text == null) return new(null, null);
        if (!_slots.TryAcquire(settings.MaxSessions)) throw new VoicePipelineBusyException(settings.MaxSessions);
        try
        {
            var speech = new SpeechCapabilities(_calls, authorization, settings, provider, voice);
            if (turn.Pcm != null)
            {
                var samples = MemoryMarshal.Cast<byte, short>(turn.Pcm.AsSpan()).ToArray();
                var result = await speech.TranscribeAsync(samples, null, ct);
                if (!result.Ok) throw new InvalidOperationException("Recognition failed.");
                return new(GhostFilter.Filter(result.Segments!).Text, null);
            }
            await using var stream = await speech.OpenSpeechAsync(turn.Text!, voice, ct);
            if (stream.Body == null) throw new InvalidOperationException("Speech synthesis failed.");
            using var bytes = new MemoryStream();
            await foreach (var frame in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, ct))
            {
                if (bytes.Length + frame.Length * 2 > 60 * 48000 * 2)
                    throw new InvalidOperationException("Reply exceeds the playback limit.");
                bytes.Write(MemoryMarshal.AsBytes(frame.AsSpan()));
            }
            if (bytes.Length == 0) throw new InvalidOperationException("Empty speech synthesis.");
            return new(null, bytes.ToArray());
        }
        finally { _slots.Release(); }
    }
}
