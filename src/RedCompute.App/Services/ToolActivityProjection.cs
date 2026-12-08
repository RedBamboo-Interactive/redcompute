using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

internal static class ToolActivityProjection
{
    private const int MaxActivityBytes = 512;
    private const int MaxArgumentBytes = 4 * 1024;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly HashSet<string> ControlTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "AskUserQuestion", "RequestUserInput", "request_user_input", "ContextCompaction",
    };
    private static readonly HashSet<string> FileTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Read", "Write", "Edit", "MultiEdit", "NotebookEdit", "Grep", "Glob",
    };

    public static bool IsControlTool(string? name, string? messageId, string? provider) =>
        (name is not null && ControlTools.Contains(name))
        || messageId?.StartsWith("compaction-", StringComparison.Ordinal) == true
        || string.Equals(provider, "synthetic", StringComparison.OrdinalIgnoreCase);

    public static bool LooksFailed(string? output) =>
        output?.StartsWith("error", StringComparison.OrdinalIgnoreCase) == true;

    public static ToolActivity? FromLive(string? name, object? input, bool failed)
    {
        var target = name is not null && FileTools.Contains(name) ? ReadTarget(input) : null;
        return Fit(new ToolActivity { Target = target, Outcome = failed ? "failed" : null });
    }

    public static ToolActivity? Fit(ToolActivity activity)
    {
        if (activity is { Name: null, Category: null, Target: null, Outcome: null, JobId: null, TaskId: null, SkillId: null })
            return null;
        if (JsonSerializer.SerializeToUtf8Bytes(activity, WireJson).Length <= MaxActivityBytes)
            return activity;
        if (activity.Target is not null)
            return Fit(activity with { Target = null });
        return activity.Outcome is { } outcome ? new ToolActivity { Outcome = outcome } : null;
    }

    private static ToolActivityTarget? ReadTarget(object? input)
    {
        if (input is JsonElement { ValueKind: JsonValueKind.Object } element
            && JsonMarshal.GetRawUtf8Value(element).Length <= MaxArgumentBytes)
            return ReadTarget(element);
        if (input is not string { Length: <= MaxArgumentBytes } json || Encoding.UTF8.GetByteCount(json) > MaxArgumentBytes)
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return ReadTarget(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ToolActivityTarget? ReadTarget(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in new[] { "file_path", "notebook_path", "path" })
        {
            if (!input.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 512 } path)
                return null;
            int? line = input.TryGetProperty("offset", out var offset) && offset.ValueKind == JsonValueKind.Number
                && offset.TryGetInt32(out var parsed) && parsed > 0 ? parsed : null;
            return new ToolActivityTarget(path, line);
        }
        return null;
    }
}
