using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace RedCompute.Plugin.VoicePipeline.Text;

internal sealed record OralizerOptions
{
    /// <summary>The total spoken, cut at the end of a sentence.</summary>
    public int MaxSpokenChars { get; init; } = 520;
    public int MaxSentences { get; init; } = 6;
    /// <summary>A longer sentence is cut at a comma, a colon or a space.</summary>
    public int MaxSentenceChars { get; init; } = 200;
    /// <summary>A shorter fragment is merged with its neighbour.</summary>
    public int MinSentenceChars { get; init; } = 24;
}

/// <summary>Projects speakable prose from a canonical Markdown answer without adding words.</summary>
internal static class Oralizer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseAutoLinks().UseTaskLists().Build();

    // Nova's own marker when it cut its reply (VoiceSessionService, TruncateForVoice): English, a pointer to the chat.
    private static readonly Regex TruncationMarker = new(@"\[The full answer remains available in chat\.\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Url = new(@"(?:https?://|www\.)[^\s<>()\[\]""']+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex LeftoverMarkup = new(@"(?<![\p{L}\p{N}])[*_~#>|`]+|[*~`|]+(?![\p{L}\p{N}])", RegexOptions.Compiled);

    private static readonly HashSet<string> TitleAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "Mme", "Mlle", "Mr", "Me", "Dr", "Pr", "St", "Ste", "cf", "vs", "fig", "art", "p", "pp", "n", "no", "tel", "réf", "ref", "av", "apr",
    };

    public static IReadOnlyList<string> Oralize(string? markdown, OralizerOptions? options = null)
        => Oralize(markdown, options ?? new(), null);

    /// <summary>The same reading for a text whose square-bracket cues are performed: they are in no sentence and no limit.</summary>
    public static SpokenText OralizeWithCues(string? markdown)
    {
        var cues = new List<SpeechCues.Placed>();
        return SpeechCues.Place(Oralize(markdown is null ? null : SpeechCues.Separate(markdown), new(), cues), cues);
    }

    private static IReadOnlyList<string> Oralize(string? markdown, OralizerOptions options, List<SpeechCues.Placed>? cues)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        var text = TruncationMarker.Replace(markdown, "").TrimEnd();

        var units = new List<string>();
        Walk(Markdown.Parse(text, Pipeline), units, cues);

        var sentences = new List<string>();
        foreach (var unit in units) sentences.AddRange(Segment(unit, options));
        sentences = Merge(sentences, options);

        var spoken = new List<string>();
        int chars = 0;
        int taken = 0;
        foreach (var sentence in sentences)
        {
            if (taken > 0 && (chars + sentence.Length > options.MaxSpokenChars || taken >= options.MaxSentences)) break;
            spoken.Add(sentence);
            chars += sentence.Length;
            taken++;
        }
        return spoken;
    }

    private static void Walk(ContainerBlock container, List<string> units, List<SpeechCues.Placed>? cues)
    {
        foreach (var block in container)
        {
            switch (block)
            {
                case Table or CodeBlock:
                    break;
                case HtmlBlock or ThematicBreakBlock or LinkReferenceDefinitionGroup or LinkReferenceDefinition:
                    break;
                case HeadingBlock heading:
                    AddUnit(units, heading.Inline, cues);
                    break;
                case LeafBlock leaf:
                    AddUnit(units, leaf.Inline, cues);
                    break;
                case ContainerBlock inner:
                    Walk(inner, units, cues);
                    break;
            }
        }
    }

    private static void AddUnit(List<string> units, ContainerInline? inline, List<SpeechCues.Placed>? cues)
    {
        if (inline is null) return;
        var citation = FindCitationTail(inline, cues is not null);
        var text = RenderInline(inline, citation);
        if (cues is null) text = Clean(text);
        else
        {
            var tags = new List<string>();
            (text, var found) = SpeechCues.Extract(Clean(SpeechCues.Mark(text, tags)), tags);
            int before = units.Sum(SpeechCues.CountSpoken);
            cues.AddRange(found.Select(cue => cue with { Offset = before + cue.Offset }));
        }
        if (citation is not null) text = text.TrimEnd(' ', '(', '[');
        if (text.Length == 0) return;
        char last = text[^1];
        if (last is ':' or ';' or ',') text = text[..^1].TrimEnd() + ".";
        else if (last is not ('.' or '!' or '?' or '…' or '»' or '"' or ')')) text += ".";
        units.Add(text);
    }

    // A paragraph can end with one or more source links after a complete sentence.
    // Keep an anchor's label when it supplies words in the sentence itself.
    private static Inline? FindCitationTail(ContainerInline container, bool performsCues)
    {
        Inline? citation = null;
        for (var child = container.LastChild; child is not null; child = child.PreviousSibling)
        {
            if (child is LinkInline { IsImage: false } or AutolinkInline)
            {
                citation = child;
                continue;
            }
            if (child is LineBreakInline)
            {
                if (citation is not null) return child;
                continue;
            }

            var separator = child switch
            {
                LiteralInline literal => literal.Content.ToString(),
                HtmlEntityInline entity => entity.Transcoded.ToString(),
                HtmlInline => "",
                _ => null,
            };
            if (separator is null || separator.Any(c => !char.IsWhiteSpace(c)
                && c is not ('.' or ',' or ';' or '|' or '·' or '(' or ')' or '[' or ']'))) break;
        }

        if (citation is null) return null;
        // The punctuation can be inside an emphasis node or in a separate literal.
        var before = RenderInline(container, citation);
        var tags = new List<string>();
        var prefix = (performsCues ? SpeechCues.Extract(Clean(SpeechCues.Mark(before, tags)), tags).Words : Clean(before))
            .TrimEnd(' ', '(', '[');
        if (prefix.TrimEnd(':').TrimEnd().ToLowerInvariant() is "source" or "sources" or "references" or "références")
            return container.FirstChild;
        var sentence = prefix.TrimEnd(' ', ')', ']', '»', '"', '”');
        return sentence.Length == 0 || sentence[^1] is '.' or '!' or '?' or '…' ? citation : null;
    }

    private static string RenderInline(ContainerInline? container, Inline? stop = null)
    {
        if (container is null) return "";
        var sb = new StringBuilder();
        for (var child = container.FirstChild; child is not null && child != stop; child = child.NextSibling)
        {
            switch (child)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.ToString());
                    break;
                case CodeInline inlineCode:
                    if (inlineCode.Content.Length <= 30 && !inlineCode.Content.Contains('\n')) sb.Append(inlineCode.Content);
                    break;
                case AutolinkInline:
                    break;
                case LinkInline link:
                {
                    var label = Clean(RenderInline(link));
                    if (!link.IsImage && !link.IsAutoLink && label.Length > 0) sb.Append(label);
                    break;
                }
                case LineBreakInline:
                    sb.Append(' ');
                    break;
                case HtmlInline:
                    break;
                case HtmlEntityInline entity:
                    sb.Append(entity.Transcoded.ToString());
                    break;
                case ContainerInline nested: // emphasis, task list items and the like
                    sb.Append(RenderInline(nested));
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Clean(string text)
    {
        text = Url.Replace(text, "");
        text = text.Replace("→", ", ").Replace("⇒", ", ").Replace("➜", ", ");
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            if (!IsEmojiOrFormatting(rune)) sb.Append(rune.ToString());
        text = LeftoverMarkup.Replace(sb.ToString(), " ");
        return Spaces.Replace(text, " ").Trim(' ', ',');
    }

    private static bool IsEmojiOrFormatting(Rune r)
    {
        int v = r.Value;
        return v is >= 0x1F000 and <= 0x1FAFF
            or >= 0x2600 and <= 0x27BF
            or >= 0x2B00 and <= 0x2BFF
            or >= 0xE0020 and <= 0xE007F
            or 0xFE0F or 0xFE0E or 0x200D or 0x20E3 or 0x2B50 or 0x2B55 or 0x231A or 0x231B or 0x23E9 or 0x23F0 or 0x23F3;
    }

    // ---- sentence segmentation ----

    internal static IReadOnlyList<string> Segment(string text, OralizerOptions? options = null)
    {
        options ??= new();
        var result = new List<string>();
        text = Spaces.Replace(text, " ").Trim();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is not ('.' or '!' or '?' or '…')) continue;
            int end = i;
            while (end + 1 < text.Length && text[end + 1] is '.' or '!' or '?' or '…') end++;
            while (end + 1 < text.Length && text[end + 1] is '»' or '"' or ')' or '”') end++;
            bool atEnd = end + 1 >= text.Length;
            if (!atEnd && text[end + 1] != ' ') { i = end; continue; }
            if (!atEnd && !IsBoundary(text, start, i, end)) { i = end; continue; }
            AddSentence(result, text.Substring(start, end - start + 1), options);
            start = end + 1;
            while (start < text.Length && text[start] == ' ') start++;
            i = Math.Max(i, start - 1);
        }
        if (start < text.Length) AddSentence(result, text[start..], options);
        return result;
    }

    private static bool IsBoundary(string text, int sentenceStart, int punctuation, int end)
    {
        char mark = text[punctuation];
        int next = end + 1;
        while (next < text.Length && text[next] == ' ') next++;
        if (next >= text.Length) return true;
        char following = text[next];
        if (mark is '!' or '?') return true;
        if (!(char.IsUpper(following) || char.IsDigit(following) || following is '«' or '"' or '“' or '(' or '[')) return false;
        if (end != punctuation) return true; // "..." then a capital: a boundary

        // The token before the dot.
        int tokenStart = punctuation;
        while (tokenStart > sentenceStart && text[tokenStart - 1] != ' ') tokenStart--;
        var token = text[tokenStart..punctuation].TrimStart('(', '[', '"', '«');
        if (token.Length == 1 && char.IsLetter(token[0])) return false;          // an initial: "J. Dupont", "v. 3"
        if (TitleAbbreviations.Contains(token)) return false;                  // "M. Dupont", "cf. page 3"
        if (token.Length > 0 && token.All(char.IsDigit) && tokenStart == sentenceStart) return false; // "1. Item"
        return true;
    }

    private static void AddSentence(List<string> result, string sentence, OralizerOptions options)
    {
        sentence = sentence.Trim();
        if (sentence.Length == 0) return;
        while (sentence.Length > options.MaxSentenceChars)
        {
            int cut = FindCut(sentence, options.MaxSentenceChars);
            result.Add(sentence[..cut].Trim());
            sentence = sentence[cut..].Trim();
        }
        if (sentence.Length > 0) result.Add(sentence);
    }

    private static int FindCut(string sentence, int max)
    {
        int best = -1;
        foreach (var separator in new[] { ", ", "; ", ": ", " — ", " - ", " (" })
        {
            int at = sentence.LastIndexOf(separator, Math.Min(max, sentence.Length - 1), StringComparison.Ordinal);
            if (at >= max / 3 && at > best) best = at + (separator[0] == ' ' ? 0 : 1);
        }
        if (best > 0) return best;
        int space = sentence.LastIndexOf(' ', Math.Min(max, sentence.Length - 1));
        return space > 0 ? space : Math.Min(max, sentence.Length);
    }

    private static List<string> Merge(List<string> sentences, OralizerOptions options)
    {
        var merged = new List<string>();
        foreach (var sentence in sentences)
        {
            if (merged.Count > 0 && merged[^1].Length < options.MinSentenceChars
                && merged[^1].Length + 1 + sentence.Length <= options.MaxSentenceChars)
                merged[^1] = merged[^1] + " " + sentence;
            else merged.Add(sentence);
        }
        if (merged.Count > 1 && merged[^1].Length < options.MinSentenceChars
            && merged[^2].Length + 1 + merged[^1].Length <= options.MaxSentenceChars)
        {
            merged[^2] = merged[^2] + " " + merged[^1];
            merged.RemoveAt(merged.Count - 1);
        }
        return merged;
    }
}
