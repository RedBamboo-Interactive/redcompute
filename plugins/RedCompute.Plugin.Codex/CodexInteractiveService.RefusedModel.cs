using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// Applies <see cref="RefusedModels"/> to Codex, which answers <c>modelNotFound</c> for ordinary turns and
/// for the compaction before one alike.
/// </summary>
public sealed partial class CodexInteractiveService
{
    internal const string ModelChangeTool = RefusedModels.ChangeTool;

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

        if (!RefusedModels.TryReplace(_qualityModes, refused, info.QualityTier, info.ProviderEntity ?? "codex",
                model => RunsDifferentModel(refused, model), ref error, out var mode))
        {
            _log($"[Codex] Session {info.Id} stays on refused model {refused}: {error}", null);
            return false;
        }

        // A second refusal within one input ends it: the tier's own model is refused too.
        var input = session.RepeatableInput;
        session.RepeatableInput = null;
        try
        {
            TrySetInferenceSettings(info.Id, mode!.Model, mode.Effort ?? info.Effort, info.QualityTier);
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
            ToolInput = RefusedModels.ChangeInput(refused, mode.Model, info.Effort, info.QualityTier),
        });
        Emit(session, new CodexStreamEvent
        {
            Type = "tool_result", MessageId = changeId,
            Content = RefusedModels.ChangeResult(refused, mode.Model, info.QualityTier),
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
