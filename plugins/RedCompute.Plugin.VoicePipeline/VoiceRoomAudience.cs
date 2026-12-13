using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace RedCompute.Plugin.VoicePipeline;

internal sealed class VoiceRoomAudience(string agentName)
{
    public sealed record Roster(long Version, ImmutableHashSet<string> Participants)
    {
        public bool IsSolo(string? speaker) => speaker is not null && Participants.Count == 1
            && Participants.Contains(speaker);
    }

    private readonly Regex _addressed = new(
        @"^\s*(?:(?:hey|hi|hello|salut|bonjour|dis|coucou|ok)[\s,!.]+)?"
        + Regex.Escape(agentName.Trim()) + @"(?=\W|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private Roster _current = new(0, ImmutableHashSet.Create<string>(StringComparer.Ordinal));

    public Roster Current => Volatile.Read(ref _current);

    // The session serializes roster changes with reply admission and playback cancellation.
    public bool Update(IReadOnlyList<string> participants)
    {
        var current = Current;
        if (current.Participants.SetEquals(participants)) return false;
        Volatile.Write(ref _current, new Roster(current.Version + 1,
            participants.ToImmutableHashSet(StringComparer.Ordinal)));
        return true;
    }

    public bool Allows(long? soloVersion) => soloVersion is null || Current.Version == soloVersion;

    public bool Addressed(string text) => _addressed.IsMatch(text);
}
