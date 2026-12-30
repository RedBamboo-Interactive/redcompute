using System.Text;
using System.Text.RegularExpressions;

namespace RedCompute.Plugin.VoicePipeline.Text;

/// <summary>
/// What is said of one text. <see cref="Sentences"/> are the words alone: captions, transcripts and models without audio
/// tags. <see cref="Performed"/> holds, for a sentence with cues, the same sentence with them; null where there is none.
/// </summary>
internal readonly record struct SpokenText(IReadOnlyList<string> Sentences, IReadOnlyList<string?>? Performed);

/// <summary>
/// Sounds the agent writes in square brackets where they happen ("[chuckles] Okay, yeah."). They leave the text before
/// it is split into sentences, so they count for no length, and return to their place in the performed variant only.
/// </summary>
internal static class SpeechCues
{
    // Letters, spaces, hyphens and apostrophes, at least one letter. "[label](address)" is a link.
    private static readonly Regex Cue = new(@"\[(?=[^\]]*\p{L})([\p{L}\p{M} '’-]{1,40})\](?!\()", RegexOptions.Compiled);

    private static readonly Regex Touching = new(Cue + @"(?=\[\p{L})", RegexOptions.Compiled);

    // A private-use character stands for each cue while the text around it is cleaned.
    private const char FirstMark = '\uE000';

    /// <summary>A cue and the number of spoken characters (spaces apart) before it.</summary>
    internal readonly record struct Placed(int Offset, string Tag);

    /// <summary>"[laughs][gasps]" is a reference link to the Markdown parser, which then loses a bracket: a space keeps both cues.</summary>
    public static string Separate(string markdown) => Touching.Replace(markdown, "$0 ");

    /// <summary>Replaces each cue with a mark and adds it to <paramref name="tags"/>.</summary>
    public static string Mark(string text, List<string> tags) => Cue.Replace(text, match =>
    {
        tags.Add($"[{match.Groups[1].Value.Trim()}]");
        return ((char)(FirstMark + tags.Count - 1)).ToString();
    });

    /// <summary>The words without the marks, with the spacing they would have had, and where each cue stood.</summary>
    public static (string Words, List<Placed> Cues) Extract(string marked, List<string> tags)
    {
        var cues = new List<Placed>();
        var words = new StringBuilder(marked.Length);
        int spoken = 0;
        bool space = false, afterCue = false;
        foreach (char c in marked)
        {
            int index = c - FirstMark;
            if (index >= 0 && index < tags.Count)
            {
                cues.Add(new(spoken, tags[index]));
                (space, afterCue) = (false, true);
                continue;
            }
            if (c == ' ') { space = true; continue; }
            if (words.Length == 0 && c == ',') continue; // it followed an opening cue
            if (words.Length > 0 && (space || afterCue && !Closes(c)) && !(afterCue && words[^1] is '(' or '“'))
                words.Append(' ');
            words.Append(c);
            spoken++;
            space = afterCue = false;
        }
        var text = words.ToString();
        // "[laughs]." is a sound, not a sentence made of a full stop.
        return cues.Count > 0 && !text.Any(char.IsLetterOrDigit) ? ("", [.. cues.Select(cue => cue with { Offset = 0 })]) : (text, cues);
    }

    /// <summary>
    /// Puts the cues back in the sentences. One that stood between two sentences opens the second; one after the last
    /// closes it. Without any sentence the cues are said alone.
    /// </summary>
    public static SpokenText Place(IReadOnlyList<string> sentences, IReadOnlyList<Placed> cues)
    {
        if (cues.Count == 0) return new(sentences, null);
        if (sentences.Count == 0) return new([""], [string.Join(' ', cues.Select(cue => cue.Tag))]);
        var performed = new string?[sentences.Count];
        int next = 0, spoken = 0;
        for (int i = 0; i < sentences.Count; i++)
        {
            int before = next;
            var text = new StringBuilder();
            foreach (char c in sentences[i])
            {
                if (c != ' ')
                {
                    bool placed = false;
                    for (; next < cues.Count && cues[next].Offset <= spoken; next++, placed = true) Append(text, cues[next].Tag);
                    if (placed && !Closes(c)) text.Append(' ');
                    spoken++;
                }
                text.Append(c);
            }
            if (i == sentences.Count - 1)
                for (; next < cues.Count && cues[next].Offset <= spoken; next++) Append(text, cues[next].Tag);
            if (next > before) performed[i] = text.ToString();
        }
        return new(sentences, performed);
    }

    public static int CountSpoken(string text) => text.Count(c => c != ' ');

    private static void Append(StringBuilder text, string tag)
    {
        if (text.Length > 0 && text[^1] != ' ') text.Append(' ');
        text.Append(tag);
    }

    private static bool Closes(char c) => c is '.' or ',' or ';' or ':' or '!' or '?' or '…' or ')' or '”';
}
