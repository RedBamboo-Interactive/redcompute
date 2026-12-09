using System.Text;
using System.Text.Json;

namespace RedCompute.Plugin.Codex;

/// <summary>Projects Codex terminal interactions without inventing additional command executions.</summary>
internal sealed class CodexTerminalActivity
{
    private const int MaxPreviewChars = 16 * 1024;
    private readonly Dictionary<string, StringBuilder> _output = new(StringComparer.Ordinal);
    private readonly HashSet<string> _truncated = new(StringComparer.Ordinal);

    public IEnumerable<CodexStreamEvent> Observe(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return [];

        if (method is "item/started" or "item/completed"
            && parameters.TryGetProperty("item", out var item)
            && item.ValueKind == JsonValueKind.Object
            && CodexEventMapper.NormaliseItemType(Read(item, "type")) == "commandExecution"
            && Read(item, "id") is { Length: > 0 } commandId)
        {
            if (method == "item/started") _output.TryAdd(commandId, new StringBuilder());
            else
            {
                _output.Remove(commandId);
                _truncated.Remove(commandId);
            }
            return [];
        }

        if (Read(parameters, "itemId") is not { Length: > 0 } parentId) return [];

        if (method == "item/commandExecution/outputDelta"
            && _output.TryGetValue(parentId, out var output)
            && Read(parameters, "delta") is { Length: > 0 } delta)
        {
            var remaining = MaxPreviewChars - output.Length;
            if (delta.Length > remaining) _truncated.Add(parentId);
            if (remaining > 0)
            {
                var length = Math.Min(remaining, delta.Length);
                if (length < delta.Length && char.IsHighSurrogate(delta[length - 1])) length--;
                output.Append(delta.AsSpan(0, length));
            }
            return [];
        }

        if (method != "item/commandExecution/terminalInteraction"
            || Read(parameters, "stdin") is not { } stdin) return [];

        var id = $"terminal-{Guid.NewGuid():N}";
        if (stdin.Length > 0)
        {
            // Stdin may hold passwords or escape sequences. The recorded action identifies the
            // command without copying its raw input into a new transcript field.
            return [new()
            {
                Type = "tool_use",
                ToolName = "TerminalInput",
                MessageId = id,
                ToolInput = new { commandId = parentId },
            }];
        }

        var poll = new CodexStreamEvent
        {
            Type = "tool_use",
            ToolName = "TerminalPoll",
            MessageId = id,
            ParentToolUseId = parentId,
        };
        if (!_output.TryGetValue(parentId, out var captured) || captured.Length == 0) return [poll];

        // The protocol reports terminal output and polling on separate notifications. This is
        // the observed terminal stream between polls, not an exact copy of the tool response.
        var preview = captured.ToString();
        if (_truncated.Remove(parentId)) preview += "\n[More output may be available in the command result.]";
        captured.Clear();
        return [poll, new()
        {
            Type = "tool_result",
            ToolName = "TerminalPoll",
            MessageId = id,
            ParentToolUseId = parentId,
            Content = preview,
            ToolResult = preview,
        }];
    }

    private static string? Read(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
