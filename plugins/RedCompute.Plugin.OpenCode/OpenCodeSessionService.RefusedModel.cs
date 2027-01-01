using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.OpenCode;

/// <summary>An error OpenCode's ACP server answered a request with, in its own words when it gave any.</summary>
internal sealed class OpenCodeAcpException(JsonElement error) : Exception($"ACP error: {Text(error, "message") ?? error.ToString()}")
{
    private readonly int? _code = error.ValueKind == JsonValueKind.Object
        && error.TryGetProperty("code", out var code) && code.TryGetInt32(out var number) ? number : null;
    private readonly string? _message = Text(error, "message");
    private readonly string? _errorName = error.ValueKind == JsonValueKind.Object
        && error.TryGetProperty("data", out var data) ? Text(data, "errorName") : null;

    /// <summary>
    /// Whether the provider answered that it does not have <paramref name="model"/>. OpenCode 1.19.6 gives
    /// no type for it, only the provider's sentence, so the whole sentence must match and name this very
    /// model (Ollama, 2027-01-01: "Internal error: model 'x' not found"). Other wordings are not guessed.
    /// </summary>
    public bool RefusesModel(string? model)
        => model is not null && _code == -32603 && _errorName == "APIError"
            && _message == $"Internal error: model '{model[(model.IndexOf('/') + 1)..]}' not found";

    private static string? Text(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text)
            && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
}

/// <summary>
/// Applies <see cref="RefusedModels"/> to OpenCode. Two refusals are explicit: the provider's answer to a
/// turn, and a Provider entity that no longer declares the model of a session being reopened. OpenCode
/// keeps the refused message, so it is told to carry on and never given the message twice.
/// </summary>
public partial class OpenCodeSessionService
{
    /// <summary>Resolves a session's quality tier. Null in hosts without tiers, where no model is ever replaced.</summary>
    internal IProviderQualityModeResolver? QualityModes { get; init; }

    private static void MarkTurnEnded(ManagedSession session, string outcome, string? error = null)
    {
        session.Info.LastTurnOutcome = outcome;
        session.Info.LastTurnEndedAt = DateTimeOffset.UtcNow;
        session.Info.LastTurnError = outcome == SessionTurnOutcomes.Failed ? SessionTurnErrors.Clip(error) : null;
    }

    private ProviderQualityMode? ReplacementFor(OpenCodeSessionInfo info, ref string? error)
    {
        if (info.Model is not { } refused) return null;
        if (RefusedModels.TryReplace(QualityModes, refused, info.QualityTier, info.ProviderEntity ?? "opencode",
                model => Qualify(refused, model) != refused, ref error, out var replacement))
            return replacement! with { Model = Qualify(refused, replacement!.Model) };
        _log($"[OpenCode] Session {info.Id} stays on refused model {refused}: {error}", null);
        return null;
    }

    /// <summary>A tier may name a model without its OpenCode provider; a session always stores both.</summary>
    private static string Qualify(string sibling, string model)
        => model.Contains('/') || sibling.IndexOf('/') is not (> 0 and var slash) ? model : sibling[..(slash + 1)] + model;

    /// <summary>A tier's effort that its model does not know must not keep the conversation closed.</summary>
    private async Task<SessionInferenceOptions?> SelectReplacementAsync(ManagedSession session, string model, string? effort)
        => await SelectInferenceOptionsAsync(session, model, effort)
            ?? (effort is null ? null : await SelectInferenceOptionsAsync(session, model, null));

    /// <summary>Changes the model of the running OpenCode process and has it answer the refused message.</summary>
    private async Task<bool> ContinueOnReplacementAsync(ManagedSession session, ProviderQualityMode replacement)
    {
        var info = session.Info;
        var refused = info.Model!;
        IAsyncDisposable? lease = null;
        await session.AdmissionLock.WaitAsync(session.Cts.Token);
        try
        {
            var confirmed = await SelectReplacementAsync(session, replacement.Model, replacement.Effort);
            if (confirmed is null) return false;
            AcceptInferenceOptions(info, confirmed);
            info.InferenceSettingsPinned = true;
            info.ContextWindow = null;
            session.InferenceStateUnknown = false;
            PersistSessionRecord(info);
            SessionUpdated?.Invoke(info);
            RecordModelChange(session, refused);

            if (!session.StopAsked)
            {
                lease = await AcquireForModelAsync(info.Model, session.Cts.Token);
                var response = await WritePromptAsync(session, [new { type = "text", text = RefusedModels.Continuation }]);
                _ = HandlePromptResponse(session, response, lease);
                lease = null;
                // A stop that went out just before this prompt found nothing to cancel.
                if (session.StopAsked)
                {
                    // The prompt is running and ends the turn itself, whether or not this gets through.
                    try { await SendNotification(session, "session/cancel", new { sessionId = session.AcpSessionId }); }
                    catch (Exception ex) { _log($"[OpenCode] Could not repeat the stop for {info.Id}: {ex.Message}", null); }
                }
                return true;
            }
            MarkTurnEnded(session, SessionTurnOutcomes.Interrupted);
            info.Status = "Idle";
            StreamEvent?.Invoke(info.Id, new OpenCodeStreamEvent { Type = "status", Content = "interrupted" });
            PersistSessionRecord(info);
            SessionUpdated?.Invoke(info);
            return true;
        }
        catch (Exception ex)
        {
            _log($"[OpenCode] Session {info.Id} could not continue after its model was refused: {ex.Message}", null);
            return false;
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync();
            session.AdmissionLock.Release();
        }
    }

    /// <summary>Gives a session being reopened its tier's model when its Provider entity dropped the old one.</summary>
    /// <param name="closed">Why the session stays closed, when there is no model to give it.</param>
    private string? ReplaceWithdrawnModel(OpenCodeSessionInfo info, out string? closed)
    {
        closed = null;
        if (info.ProviderEntity is not { } reference || info.Model is not { } refused
            || DeclaredInferenceModels(_resolveSharedProfile?.Invoke(reference)) is not { Count: > 0 } declared
            || declared.Contains(refused))
            return null;
        string? error = null;
        if (ReplacementFor(info, ref error) is not { } replacement || !declared.Contains(replacement.Model))
        {
            // A closed session has no settings to choose a model in, so the advice differs from a running one's.
            closed = $"The OpenCode provider '{reference}' no longer declares {refused}, and "
                + (string.IsNullOrWhiteSpace(info.QualityTier) ? "the session has no recorded quality tier to choose another model from."
                    : $"the session's quality tier '{info.QualityTier}' has no model it declares.")
                + " Declare the model again, or start a new session.";
            return null;
        }
        info.Model = replacement.Model;
        info.Effort = replacement.Effort;
        info.InferenceSettingsPinned = true;
        info.ContextWindow = null;
        return refused;
    }

    private void RecordModelChange(ManagedSession session, string refused)
    {
        var info = session.Info;
        _log($"[OpenCode] Session {info.Id} moved from {refused} to {info.Model} (quality tier '{info.QualityTier}'): the provider refused the model", null);
        var changeId = Guid.NewGuid().ToString("N");
        var input = RefusedModels.ChangeInput(refused, info.Model!, info.Effort, info.QualityTier);
        var result = RefusedModels.ChangeResult(refused, info.Model!, info.QualityTier);
        EmitLive(session, new OpenCodeStreamEvent { Type = "tool_use", ToolName = RefusedModels.ChangeTool, ToolInput = input, MessageId = changeId });
        EmitLive(session, new OpenCodeStreamEvent { Type = "tool_result", ToolName = RefusedModels.ChangeTool, ToolResult = result, Content = result, MessageId = changeId });
        OpenCodeMessageRecord Row(string type) => new()
        {
            SessionId = info.Id, Role = "assistant", EventType = type, ToolName = RefusedModels.ChangeTool,
            ToolInput = type == "tool_use" ? JsonSerializer.Serialize(input) : null,
            ToolResult = type == "tool_result" ? result : null,
            MessageId = changeId, MessageUid = session.CurrentAssistantUid,
            ProviderPartId = $"model-change:{changeId}:{type}", Timestamp = DateTimeOffset.UtcNow,
        };
        _store.AddMessages([Row("tool_use"), Row("tool_result")]);
    }
}
