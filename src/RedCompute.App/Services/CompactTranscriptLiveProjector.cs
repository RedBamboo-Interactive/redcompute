using Microsoft.Extensions.Caching.Memory;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

internal readonly record struct DurableToolDetails(bool HasArguments, bool Failed);

/// <summary>Projects the shared browser frame once, after transcript write and access decisions.</summary>
internal sealed class CompactTranscriptLiveProjector
{
    // Some providers omit the name on results. Keep only the invocation classification,
    // scoped to the logical session, origin provider and rollback epoch.
    private readonly MemoryCache _calls = new(new MemoryCacheOptions { SizeLimit = 4096 });

    public UnifiedStreamEvent Project(string provider, string sessionId, UnifiedStreamEvent evt, DurableToolDetails? durable)
    {
        var origin = evt.OriginProvider ?? provider;
        var control = ToolActivityProjection.IsControlTool(evt.ToolName, evt.MessageId, origin)
            || evt.RequestId is not null || evt.Kind is not null || evt.Permission is not null || evt.Decision is not null;
        var hasOrigin = evt.MessageId is { Length: > 0 and <= 256 };
        var named = !string.IsNullOrWhiteSpace(evt.ToolName);
        var key = (origin, sessionId, evt.Epoch, evt.MessageId);
        if (hasOrigin && ((evt.Type == "tool_use" && (control || named))
            || (evt.Type == "question" && ToolActivityProjection.IsControlTool(evt.ToolName, evt.MessageId, origin))))
        {
            _calls.Set(key, control, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
            });
        }

        if (evt.Type is not ("tool_use" or "tool_result") || control)
            return evt;

        if (evt.Type == "tool_result")
        {
            bool? pairedControl = hasOrigin && _calls.TryGetValue<bool>(key, out var known) ? known : null;
            if (pairedControl == true || (!named && pairedControl is null))
                return evt;
        }

        var output = evt.Type == "tool_result" ? evt.PayloadRef : null;
        var payload = output is { Kind: "tool-output", RecordId: > 0 } ? output : null;
        var activity = ToolActivityProjection.FromLive(evt.ToolName, evt.ToolInput,
            evt.Type == "tool_result" && (durable?.Failed == true || ToolActivityProjection.LooksFailed(evt.ToolResult ?? evt.Content)));
        return new UnifiedStreamEvent
        {
            Type = evt.Type,
            OriginProvider = evt.OriginProvider,
            Content = evt.Type == "tool_use" ? evt.Content : null,
            ToolName = evt.ToolName,
            PayloadRef = evt.PayloadRef,
            Projection = TranscriptPageCursorCodec.CompactProjection,
            ToolInputRef = payload is not null && durable?.HasArguments == true
                ? new(payload.RecordId, "arguments", "available") : null,
            ToolResultRef = payload is not null
                ? new(payload.RecordId, "result", payload.Available ? "available" : "expired", payload.Length) : null,
            ToolActivity = activity,
            IsPartial = evt.IsPartial,
            MessageId = evt.MessageId,
            Phase = evt.Phase,
            MessageUid = evt.MessageUid,
            ParentToolUseId = evt.ParentToolUseId,
            TurnOrigin = evt.TurnOrigin,
            Epoch = evt.Epoch,
            Sequence = evt.Sequence,
            Attachments = evt.Attachments,
        };
    }
}
