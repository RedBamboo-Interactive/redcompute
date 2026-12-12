using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// Reads the app-server <c>error</c> notification Codex sends when a model request inside a turn failed
/// and Codex will retry it itself (<c>willRetry: true</c>). Only the normalized
/// <see cref="SessionProviderRetry"/> leaves this class; a terminal error (<c>willRetry: false</c>) is not
/// read here and keeps going through <see cref="CodexTurnFailure"/> and turn completion.
/// </summary>
/// <remarks>
/// Wire shape (app-server v2 <c>ErrorNotification</c>, codex-cli 0.177):
/// <c>{ "error": { "message": "Reconnecting... 2/5", "codexErrorInfo": ..., "additionalDetails": "..." },
/// "willRetry": true, "threadId": "...", "turnId": "..." }</c>. The message carries the retry counter and
/// <c>additionalDetails</c> the cause. <c>codexErrorInfo</c> is a kind string such as
/// <c>serverOverloaded</c> or an object such as <c>{ "responseStreamDisconnected": { "httpStatusCode": 429 } }</c>.
/// The notification does not carry the backoff delay, so a Codex retry has no RetryAt: clients show the
/// time waited so far instead of a countdown. (Codex logs the delay only in its own local log database,
/// which RedCompute may not read past the execution host boundary.)
/// </remarks>
internal static partial class CodexRetryNotice
{
    public static SessionProviderRetry? Read(JsonElement parameters, string? model, DateTimeOffset now)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return null;
        var error = Property(parameters, "error");
        if (!WillRetry(parameters) && !WillRetry(error)) return null;

        var message = error.ValueKind == JsonValueKind.String ? error.GetString() : Text(error, "message");
        var details = Text(error, "additionalDetails");
        var info = Property(error, "codexErrorInfo");
        var (nativeKind, httpStatus) = ReadInfo(info);

        int? attempt = null, maxAttempts = null;
        if (message is not null && Counter().Match(message) is { Success: true } counter)
        {
            attempt = int.Parse(counter.Groups[1].Value);
            maxAttempts = int.Parse(counter.Groups[2].Value);
        }
        httpStatus ??= details is not null && HttpStatusText().Match(details) is { Success: true } status
            ? int.Parse(status.Groups[1].Value) : null;

        // "Reconnecting... 2/5" says only that a retry is coming; the cause lives in additionalDetails.
        var cause = !string.IsNullOrWhiteSpace(details) ? details
            : message is not null && !Reconnecting().IsMatch(message) ? message : null;
        var reason = SessionProviderRetryReasons.Classify(httpStatus, nativeKind, cause ?? message);
        if (reason == SessionProviderRetryReasons.Other && message is not null && WaitingForNetwork().IsMatch(message))
            reason = SessionProviderRetryReasons.Transport;

        return new SessionProviderRetry
        {
            Reason = reason,
            Attempt = attempt,
            MaxAttempts = maxAttempts,
            HttpStatus = httpStatus,
            ObservedAt = now,
            Message = SessionProviderRetryReasons.SafeMessage(cause),
            Model = model,
            Service = "OpenAI",
            ProviderTurnId = Text(parameters, "turnId"),
        };
    }

    private static bool WillRetry(JsonElement value)
        => Property(value, "willRetry").ValueKind == JsonValueKind.True
            || Property(Property(value, "data"), "willRetry").ValueKind == JsonValueKind.True;

    private static (string? Kind, int? HttpStatus) ReadInfo(JsonElement info)
    {
        if (info.ValueKind == JsonValueKind.String) return (info.GetString(), null);
        if (info.ValueKind != JsonValueKind.Object) return (null, null);
        foreach (var variant in info.EnumerateObject())
        {
            var status = Property(variant.Value, "httpStatusCode");
            return (variant.Name, status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var code) ? code : null);
        }
        return (null, null);
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    [GeneratedRegex(@"(\d{1,3})\s*/\s*(\d{1,3})", RegexOptions.CultureInvariant)]
    private static partial Regex Counter();

    [GeneratedRegex(@"\A\s*Reconnecting\b[.\s…]*(?:\d{1,3}\s*/\s*\d{1,3}|waiting for network)?\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reconnecting();

    [GeneratedRegex(@"waiting for network", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WaitingForNetwork();

    [GeneratedRegex(@"\b(?:status(?: code)?:?\s*|HTTP\s*)([1-5]\d{2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusText();
}
