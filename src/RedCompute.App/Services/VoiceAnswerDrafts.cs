using System.Text;
using Microsoft.Extensions.Caching.Memory;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

/// <summary>Short-lived final-answer text for a signed, exact-turn Voice receipt.</summary>
internal sealed class VoiceAnswerDrafts
{
    private readonly MemoryCache _drafts = new(new MemoryCacheOptions { SizeLimit = 256 });
    private const int MaxChars = 3_800;

    private sealed class Draft(UnifiedStreamEvent first)
    {
        public string? ItemId { get; } = first.MessageId;
        public string? Epoch { get; } = first.Epoch;
        public long Sequence { get; set; }
        public StringBuilder Text { get; } = new();
    }

    internal void Observe(string sessionId, UnifiedStreamEvent frame)
    {
        if (frame is not { Type: "text", Phase: "final_answer", IsPartial: true, ParentToolUseId: null,
            TurnId: { Length: > 0 } turnId, MessageId: { Length: > 0 }, Sequence: { } sequence,
            Content: { Length: > 0 } text }
            || !turnId.StartsWith("voice:", StringComparison.Ordinal)
            || !turnId.EndsWith(":user", StringComparison.Ordinal)) return;

        lock (_drafts)
        {
            var key = (sessionId, turnId);
            if (!_drafts.TryGetValue<Draft>(key, out var draft) || draft is null || draft.Epoch != frame.Epoch)
            {
                draft = new(frame);
                _drafts.Set(key, draft, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
                });
            }
            if (draft.ItemId != frame.MessageId || sequence <= draft.Sequence) return;
            draft.Sequence = sequence;
            int remaining = MaxChars - draft.Text.Length;
            if (remaining > 0) draft.Text.Append(text.AsSpan(0, Math.Min(text.Length, remaining)));
        }
    }

    internal string? Read(string sessionId, string turnId)
    {
        lock (_drafts)
        {
            if (!_drafts.TryGetValue<Draft>((sessionId, turnId), out var draft) || draft is null) return null;
            var text = draft.Text.ToString().ReplaceLineEndings("\n");
            int boundary = text.LastIndexOf("\n\n", StringComparison.Ordinal);
            if (boundary < 1) return null;
            var ready = text[..boundary].Trim();
            return ready.Length > 0 && !ready.Contains("```", StringComparison.Ordinal)
                && !ready.Contains("~~~", StringComparison.Ordinal) ? ready : null;
        }
    }
}
