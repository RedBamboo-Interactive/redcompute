namespace RedCompute.PluginSdk;

/// <summary>Ephemeral speech processing for one turn on a server-controlled voice connection.</summary>
public interface IRoomSpeechProvider
{
    Task<RoomSpeechOutput> ProcessRoomTurnAsync(RoomSpeechTurn turn,
        VoiceCallAuthorization authorization, CancellationToken ct);
}

/// <summary>Input is mono 16 kHz signed 16-bit PCM or reviewed reply text. Neither means validate only.</summary>
public sealed record RoomSpeechTurn(string Voice, string? ListeningLanguage, string? ReplyLanguage,
    byte[]? Pcm, string? Text);

/// <summary>Output is recognized text or mono 48 kHz signed 16-bit PCM.</summary>
public sealed record RoomSpeechOutput(string? Text, byte[]? Pcm);
