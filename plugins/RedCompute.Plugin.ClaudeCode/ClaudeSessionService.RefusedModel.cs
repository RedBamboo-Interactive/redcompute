using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.ClaudeCode;

/// <summary>
/// Applies <see cref="RefusedModels"/> to Claude Code. The CLI ends the turn with a synthetic assistant
/// record whose typed <c>error</c> is <c>model_not_found</c>, and keeps the refused message in the
/// conversation (2.1.332, 2027-01-01). So the message is not sent again: the same CLI process changes
/// model and is told to carry on, which also continues a turn that had already done work.
/// </summary>
public partial class ClaudeSessionService
{
    private const string ModelNotFound = "model_not_found";

    /// <summary>
    /// Notes whether the main loop's latest assistant record is the provider's typed answer that a model does
    /// not exist for this account, and whether that is the session's. Only the type says that it is a refusal.
    /// The sentence names the model: a command can run its turn on one of its own, and a turn started before
    /// the session moved names the old one. A subagent's model is not the session's.
    /// </summary>
    private void ObserveModelRefusal(ManagedSession session, JsonElement assistant)
    {
        if (ParentToolUseId(assistant) is not null) return;
        session.ModelRefused = ReadOptionalString(assistant, "error") != ModelNotFound ? null
            : (RefusedModelName().Match(assistant.GetRawText()) is not { Success: true } named
                || !RunsDifferentModel(WithoutContextSuffix(session.Info.Model), WithoutContextSuffix(named.Groups[1].Value)));
    }

    private static string? WithoutContextSuffix(string? model)
        => model?.EndsWith("[1m]", StringComparison.Ordinal) == true ? model[..^4] : model;

    [GeneratedRegex(@"selected model \(([^()\s]+)\)")]
    private static partial Regex RefusedModelName();

    /// <summary>
    /// Handles the failed result of a turn whose model was refused. True when the session is moving to the
    /// tier's current model, so the turn has not ended. Otherwise the turn fails, and
    /// <paramref name="error"/> says what to do. Called on the read thread, which also delivers the
    /// confirmation the move waits for.
    /// </summary>
    private bool ContinueAfterRefusedModel(ManagedSession session, ref string error)
    {
        var info = session.Info;
        if (LaunchModel(info.Model, _config.Model) is not { } refused) return false;

        string? explained = error;
        var moves = RefusedModels.TryReplace(_qualityModes, refused, info.QualityTier,
            info.ProviderEntity ?? "claude-code", model => RunsDifferentModel(refused, model),
            ref explained, out var replacement);
        error = explained!;
        if (!moves)
        {
            _log($"[Claude] Session {info.Id} stays on refused model {refused}: {error}", null);
            return false;
        }
        lock (session.SteerGate)
        {
            // Steered in just now: its turn is next and meets the refusal, with this message before it.
            if (!session.PendingSteers.IsEmpty) return true;
            session.ChangingModel = true;
        }
        // The continuation is a turn still to come, like a message the CLI has not taken.
        session.UserInputUnconsumed = true;
        var failure = error;
        _ = DetachedWork.Start(() => MoveFromRefusedModelAsync(session, refused, replacement!, failure));
        return true;
    }

    private async Task MoveFromRefusedModelAsync(
        ManagedSession session, string refused, ProviderQualityMode replacement, string error)
    {
        var info = session.Info;
        try
        {
            if (!await ApplyReplacementAsync(session, replacement))
            {
                EndRefusedTurn(session, SessionTurnOutcomes.Failed,
                    $"{error} The session could not change to {replacement.Model}. Choose a model in the session's settings to continue.");
                return;
            }

            _log($"[Claude] Session {info.Id} moved from {refused} to {replacement.Model} (quality tier '{info.QualityTier}'): the provider refused the model", null);
            var changeId = Guid.NewGuid().ToString("N");
            Publish(session, new ClaudeStreamEvent
            {
                Type = "tool_use", ToolName = RefusedModels.ChangeTool, MessageId = changeId,
                ToolInput = JsonSerializer.SerializeToElement(
                    RefusedModels.ChangeInput(refused, replacement.Model, info.Effort, info.QualityTier)),
            });
            var result = RefusedModels.ChangeResult(refused, replacement.Model, info.QualityTier);
            Publish(session, new ClaudeStreamEvent
            {
                Type = "tool_result", MessageId = changeId, Content = result, ToolResult = result,
            });

            if (session.InterruptPending)
            {
                EndRefusedTurn(session, SessionTurnOutcomes.Interrupted, null);
                return;
            }
            // isSynthetic: the CLI then records it as its own note, so a rewind never takes it for
            // something a person wrote. It is not echoed back, unlike a user message.
            await WriteControlLineAsync(session, new
            {
                type = "user",
                message = new { role = "user", content = RefusedModels.Continuation },
                parent_tool_use_id = (string?)null,
                isSynthetic = true,
                uuid = Guid.NewGuid().ToString(),
            });
        }
        catch (Exception ex)
        {
            _log($"[Claude] Session {info.Id} could not continue after its model was refused: {ex.Message}", null);
            EndRefusedTurn(session, SessionTurnOutcomes.Failed, error);
        }
        finally { session.ChangingModel = false; }
    }

    private async Task<bool> ApplyReplacementAsync(ManagedSession session, ProviderQualityMode replacement)
    {
        var info = session.Info;
        await session.AccessGate.WaitAsync(session.Cts.Token);
        try
        {
            // The same rule as a person's choice: Auto access needs a model that supports it.
            if (info.Access.AccessLevel == SessionAccessLevels.Auto
                && !(await ReadInferenceModelsAsync(session, session.Cts.Token)).Any(candidate =>
                    (candidate.Option.Id == replacement.Model || candidate.Alias == replacement.Model) && candidate.SupportsAuto))
                return false;
            return await ApplyInferenceSettingsAsync(session, replacement.Model, replacement.Effort ?? info.Effort,
                info.QualityTier, session.Cts.Token);
        }
        finally { session.AccessGate.Release(); }
    }

    private void EndRefusedTurn(ManagedSession session, string outcome, string? error)
    {
        // A stop, a kill or a restart that came first has already settled the session.
        if (session.Cts.IsCancellationRequested || session.RestartPending
            || !_sessions.TryGetValue(session.Info.Id, out var current) || !ReferenceEquals(current, session))
            return;
        session.UserInputUnconsumed = false;
        session.InterruptPending = false;
        session.InterruptCompletion?.TrySetResult(true);
        session.InterruptCompletion = null;
        session.Info.Status = SessionStatus.Idle;
        MarkTurnEnded(session, outcome, error);
        PersistSessionRecord(session.Info);
        SessionUpdated?.Invoke(session.Info);
        Publish(session, outcome == SessionTurnOutcomes.Interrupted
            ? new ClaudeStreamEvent { Type = "status", Content = "interrupted" }
            : new ClaudeStreamEvent { Type = "error", Content = error });
    }
}
