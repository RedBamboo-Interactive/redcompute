namespace RedCompute.PluginSdk;

/// <summary>
/// A session keeps its model for life, and a provider can stop offering that model. On 2026-12-31 every
/// turn of a session on gpt-5.6-sol failed, and the person writing to it saw only silence. This is the one
/// rule every session provider follows then: the session moves to the model its own quality tier resolves
/// to now. The tier never changes.
/// </summary>
/// <remarks>
/// Only the provider's explicit answer that the model is not available may lead here: never a usage or
/// rate limit, a network error, an expired login, or a newer model. Recognising that answer, changing the
/// model and continuing the turn belong to each provider, because their protocols differ.
/// </remarks>
public static class RefusedModels
{
    /// <summary>The transcript's record of the move, a tool pair like ContextCompaction: activity, never reply text.</summary>
    public const string ChangeTool = "ModelChange";

    /// <summary>
    /// What a provider whose history keeps the refused message sends to get it answered. Sending the
    /// message again would make the model read it twice (checked against Claude Code 2.1.332 and
    /// OpenCode 1.19.6 on 2027-01-01).
    /// </summary>
    public const string Continuation =
        "<system-reminder>The model that was handling the message above is no longer available, and you replace it. "
        + "Carry on with that message from where the conversation stands. Do not mention this note.</system-reminder>";

    /// <summary>
    /// The model the session's tier resolves to now. False when there is none to move to;
    /// <paramref name="error"/> is then the turn's error completed with what to do about it.
    /// </summary>
    public static bool TryReplace(IProviderQualityModeResolver? modes, string refused, string? qualityTier,
        string provider, Func<string, bool> isOtherModel, ref string? error, out ProviderQualityMode? replacement)
    {
        replacement = null;
        if (string.IsNullOrWhiteSpace(qualityTier))
        {
            error = $"{error} This session has no recorded quality tier to choose another model from. Choose a model in the session's settings to continue.";
            return false;
        }
        if (modes is null || !modes.TryResolveRequested(qualityTier, provider, out var mode) || mode is null
            || !isOtherModel(mode.Model))
        {
            error = $"{error} The session's quality tier '{qualityTier}' has no other model for '{provider}'. Update the tier or choose a model in the session's settings to continue.";
            return false;
        }
        replacement = mode;
        return true;
    }

    public static object ChangeInput(string refused, string model, string? effort, string? qualityTier)
        => new { from = refused, to = model, effort, qualityTier };

    public static string ChangeResult(string refused, string model, string? qualityTier)
        => $"The provider no longer offers {refused} for this account. The session continues on {model}, the current model of its '{qualityTier}' quality tier.";
}
