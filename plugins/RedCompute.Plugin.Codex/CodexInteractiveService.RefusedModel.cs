using System.Text.Json;
using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// A session keeps its model for life, and a provider can stop offering that model. On 2026-12-31 every
/// turn of a session on gpt-5.6-sol failed with <c>modelNotFound</c>, ordinary turns and the compaction
/// before one alike, and the person writing to it saw only silence.
/// </summary>
/// <remarks>
/// Only that explicit refusal moves a session, to the model its own quality tier resolves to now. The
/// tier never changes, and no other failure, preference or newer model gets here.
/// </remarks>
public sealed partial class CodexInteractiveService
{
    /// <summary>The transcript's record of the move, a tool pair like ContextCompaction: activity, never reply text.</summary>
    internal const string ModelChangeTool = "ModelChange";

    /// <summary>
    /// Handles a turn that failed because the provider refused its model. True when the same input is
    /// being run again on the tier's current model, so the turn has not ended. Otherwise the turn
    /// fails, and <paramref name="error"/> says what happened. Called under the session's TurnGate.
    /// </summary>
    private bool ContinueAfterRefusedModel(ManagedSession session, string? refusedTurnId, ref string? error)
    {
        var info = session.Info;
        var refused = session.TurnModel ?? info.Model;
        // The person already chose another model while this turn ran: the next turn uses it.
        if (string.IsNullOrWhiteSpace(refused) || refused != info.Model) return false;

        if (string.IsNullOrWhiteSpace(info.QualityTier))
        {
            error = $"{error} This session has no recorded quality tier to choose another model from. Choose a model in the session's settings to continue.";
            _log($"[Codex] Session {info.Id} stays on refused model {refused}: no recorded quality tier", null);
            return false;
        }

        var provider = info.ProviderEntity ?? "codex";
        if (!_qualityModes.TryResolveRequested(info.QualityTier, provider, out var mode) || mode is null
            || !RunsDifferentModel(refused, mode.Model))
        {
            error = $"{error} The session's quality tier '{info.QualityTier}' has no other model for '{provider}'. Update the tier or choose a model in the session's settings to continue.";
            _log($"[Codex] Session {info.Id} stays on refused model {refused}: tier '{info.QualityTier}' resolves to {mode?.Model ?? "no model"}", null);
            return false;
        }

        // A second refusal within one input ends it: the tier's own model is refused too.
        var input = session.RepeatableInput;
        session.RepeatableInput = null;
        try
        {
            TrySetInferenceSettings(info.Id, mode.Model, mode.Effort ?? info.Effort, info.QualityTier);
        }
        catch (Exception ex)
        {
            _log($"[Codex] Session {info.Id} could not leave refused model {refused}: {ex.Message}", null);
            return false;
        }

        _log($"[Codex] Session {info.Id} moved from {refused} to {mode.Model} (quality tier '{info.QualityTier}'): the provider refused the model", null);
        if (session.OpenCompactionId is { } compaction)
        {
            session.OpenCompactionId = null;
            Emit(session, new CodexStreamEvent { Type = "tool_result", Content = "Not compacted: the model was refused", MessageId = compaction });
        }
        var changeId = Guid.NewGuid().ToString("N");
        Emit(session, new CodexStreamEvent
        {
            Type = "tool_use", ToolName = ModelChangeTool, MessageId = changeId,
            ToolInput = new { from = refused, to = mode.Model, effort = info.Effort, qualityTier = info.QualityTier },
        });
        Emit(session, new CodexStreamEvent
        {
            Type = "tool_result", MessageId = changeId,
            Content = $"The provider no longer offers {refused} for this account. The session continues on {mode.Model}, the current model of its '{info.QualityTier}' quality tier.",
        });

        if (input is null)
        {
            error = $"{error} The session now uses {mode.Model}. This turn had already started work, so it was not repeated. Send a message to continue.";
            return false;
        }

        session.TurnModel = info.Model;
        session.ActiveTurnId = null;
        session.MessagePhases.Clear();
        // Off the connection's read loop, which delivers the replies this waits for.
        _ = Task.Run(() => RepeatInputAsync(session, refusedTurnId, input));
        return true;
    }

    private async Task RepeatInputAsync(ManagedSession session, string? refusedTurnId, object[] input)
    {
        // Codex keeps the refused turn's user message. Without this the model would read it twice.
        if (refusedTurnId is not null && SupportsRollback(session.Info.HistoryMode))
        {
            try
            {
                await session.Connection.SendRequestAsync("thread/revert",
                    new { threadId = session.Info.ThreadId, beforeTurnId = refusedTurnId }, timeoutSeconds: 120);
            }
            catch (Exception ex)
            {
                _log($"[Codex] Refused turn {refusedTurnId} stays in the history of {session.Info.Id}: {ex.Message}", null);
            }
        }

        lock (session.TurnGate)
        {
            if (!IsCurrentConnection(session.Info.Id, session.Connection) || session.Info.Status != "Active") return;
            if (session.InterruptRequested)
            {
                SettleTurn(session, SessionTurnOutcomes.Interrupted, null, null);
                return;
            }
            session.PendingTurnUid = session.InputMessageUid;
        }
        await StartTurnAsync(session, input, draftTurn: null, repeated: true);
    }

    /// <summary>
    /// Tracks what a refused turn leaves behind. Anything beyond the input and a compaction is work
    /// that running the input again could do twice.
    /// </summary>
    private static void ObserveTurnItem(ManagedSession session, string itemMethod, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
        {
            session.RepeatableInput = null;
            return;
        }
        switch (CodexEventMapper.NormaliseItemType(Str(item, "type")))
        {
            case "contextCompaction":
                session.OpenCompactionId = itemMethod == "item/started" ? Str(item, "id") : null;
                break;
            case "userMessage":
                break;
            default:
                session.RepeatableInput = null;
                break;
        }
    }
}
