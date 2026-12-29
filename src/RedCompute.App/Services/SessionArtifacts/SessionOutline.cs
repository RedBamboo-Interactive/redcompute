using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services.SessionArtifacts;

/// <summary>One message a person wrote, and how much work and text followed it before their next one.</summary>
public sealed class SessionOutlineItem
{
    public string? MessageUid { get; init; }
    public long Sequence { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    /// <summary>The start of the message as one line of text; empty when it holds only attachments.</summary>
    public required string Preview { get; init; }
    /// <summary>The first images of the message, as the targets the artifacts read returns.</summary>
    public required IReadOnlyList<string> Images { get; init; }
    public int ImageCount { get; init; }
    public int Steps { get; init; }
    public int Words { get; init; }
}

public sealed class SessionOutlinePage
{
    public required string SessionId { get; init; }
    public required string Epoch { get; init; }
    public long ThroughSequence { get; init; }
    public required IReadOnlyList<SessionOutlineItem> Items { get; init; }
}

internal sealed record SessionOutlineSnapshot(long ThroughSequence, IReadOnlyList<SessionOutlineItem> Items);

/// <summary>
/// Folds canonical records into the outline. Notes from other agents, host events, task notifications and
/// RedCompute's own continuations and retries arrive as user records too, but no person wrote them: they
/// neither open an item nor count as text.
/// </summary>
internal sealed partial class SessionOutlineAccumulator
{
    internal const int MaxPreviewLength = 200;
    internal const int MaxImages = 3;

    private sealed class Entry
    {
        public required UnifiedMessageRecord Record { get; init; }
        public required string Preview { get; init; }
        public required IReadOnlyList<string> Images { get; init; }
        public required int ImageCount { get; init; }
        public int Steps { get; set; }
        public int Words { get; set; }
    }

    private readonly List<Entry> _entries = [];

    public void Add(UnifiedMessageRecord record, IReadOnlyList<ArtifactCandidate> candidates)
    {
        switch (record.EventType)
        {
            case "text" when record.Role == "user" && record.ParentToolUseId is null:
                if (IsServiceInput(record)) return;
                var text = Preview(SessionArtifactExtractor.VisibleText(record));
                var images = candidates.Where(candidate => candidate.Kind == ArtifactKinds.Image)
                    .Select(candidate => candidate.Target).ToList();
                var attached = candidates.Any(candidate => candidate.Origin == ArtifactOrigins.UserAttachment);
                if (text.Length == 0 && images.Count == 0 && !attached) return;
                _entries.Add(new Entry
                {
                    Record = record, Preview = text, Images = images.Take(MaxImages).ToList(), ImageCount = images.Count,
                });
                break;
            case "text" when record.Role == "assistant" && _entries.Count > 0:
                _entries[^1].Words += CountWords(record.Content);
                break;
            case "tool_use" when _entries.Count > 0:
                _entries[^1].Steps++;
                break;
        }
    }

    public List<SessionOutlineItem> Items() => _entries.Select(entry => new SessionOutlineItem
    {
        MessageUid = entry.Record.MessageUid,
        Sequence = entry.Record.Sequence ?? entry.Record.Id,
        Timestamp = entry.Record.Timestamp,
        Preview = entry.Preview,
        Images = entry.Images,
        ImageCount = entry.ImageCount,
        Steps = entry.Steps,
        Words = entry.Words,
    }).ToList();

    /// <summary>An input RedCompute wrote into the session itself, by the source it stamped on it.</summary>
    private static bool IsServiceInput(UnifiedMessageRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.AttachmentsJson)) return false;
        try
        {
            using var json = JsonDocument.Parse(record.AttachmentsJson);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String
                && source.GetString() is RestartContinuations.Trigger or TransientTurnRetries.Trigger;
        }
        catch (JsonException) { return false; }
    }

    private static string Preview(string text)
    {
        // An image is shown as a picture, so its Markdown is not part of the words.
        var line = Whitespace().Replace(MarkdownImage().Replace(text, " "), " ").Trim();
        if (line.Length <= MaxPreviewLength) return line;
        var end = char.IsHighSurrogate(line[MaxPreviewLength - 1]) ? MaxPreviewLength - 1 : MaxPreviewLength;
        return line[..end];
    }

    private static int CountWords(string? text)
    {
        var count = 0;
        var inWord = false;
        foreach (var character in text ?? "")
        {
            var space = char.IsWhiteSpace(character);
            if (!space && !inWord) count++;
            inWord = !space;
        }
        return count;
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
