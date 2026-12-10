using System.Text.Json;

namespace OllMem.Core.Hooks;

/// <summary>One tool call a pre-tool-use hook is asked about.</summary>
internal sealed record HookToolCall(string? Name, JsonElement Args);

/// <summary>
/// A hook event reduced to what OllMem needs, whichever agent sent it. The
/// agents name the same things differently: <c>session_id</c> /
/// <c>sessionId</c> / <c>conversation_id</c>, <c>tool_input</c> /
/// <c>toolArgs</c> (which Copilot may send as a JSON string), a single call
/// or Copilot's batched <c>toolCalls</c>, and so on.
/// </summary>
internal sealed record HookInput(
    string? Cwd,
    IReadOnlyList<string> Roots,
    string? SessionId,
    string? TranscriptPath,
    IReadOnlyList<HookToolCall> ToolCalls,
    bool FromCursor)
{
    public static HookInput From(HookClient client, JsonElement root, string home)
    {
        var roots = new List<string>();
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("workspace_roots", out var ws) && ws.ValueKind == JsonValueKind.Array)
        {
            roots.AddRange(ws.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                .Select(r => r.GetString()!));
        }

        var cwd = HookCommand.Str(root, "cwd") ?? roots.FirstOrDefault() ?? client switch
        {
            HookClient.Cursor => Env("CURSOR_PROJECT_DIR"),
            HookClient.Gemini => Env("GEMINI_PROJECT_DIR"),
            _ => null,
        };

        var sessionId = HookCommand.Str(root, "session_id")
                        ?? HookCommand.Str(root, "sessionId")
                        ?? HookCommand.Str(root, "conversation_id");

        var transcript = HookCommand.Str(root, "transcript_path") ?? HookCommand.Str(root, "transcriptPath");
        if (transcript is null && client == HookClient.Cursor)
            transcript = Env("CURSOR_TRANSCRIPT_PATH");

        // Copilot's sessionEnd carries no transcript path, but the session's
        // event log lives at a fixed place under its home directory.
        if (transcript is null && client == HookClient.Copilot && IsSafeId(sessionId))
        {
            var copilotHome = Env("COPILOT_HOME") ?? Path.Combine(home, ".copilot");
            transcript = Path.Combine(copilotHome, "session-state", sessionId!, "events.jsonl");
        }

        return new HookInput(cwd, roots, sessionId, transcript, ReadToolCalls(root),
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cursor_version", out _));
    }

    private static List<HookToolCall> ReadToolCalls(JsonElement root)
    {
        var calls = new List<HookToolCall>();
        if (root.ValueKind != JsonValueKind.Object)
            return calls;

        if (root.TryGetProperty("toolCalls", out var batch) && batch.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in batch.EnumerateArray())
            {
                calls.Add(new HookToolCall(
                    HookCommand.Str(call, "name") ?? HookCommand.Str(call, "toolName"),
                    Args(call, "args", "toolArgs", "arguments")));
            }

            return calls;
        }

        var name = HookCommand.Str(root, "tool_name") ?? HookCommand.Str(root, "toolName");
        if (name is not null)
            calls.Add(new HookToolCall(name, Args(root, "tool_input", "toolArgs")));
        return calls;
    }

    // Arguments as an object; a JSON string is parsed, any other string kept as it is.
    private static JsonElement Args(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var value))
                continue;

            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } s &&
                s.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var parsed = JsonDocument.Parse(s);
                    return parsed.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // Not JSON after all: scan it as text.
                }
            }

            return value.Clone();
        }

        return default;
    }

    private static bool IsSafeId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        !id.Contains("..", StringComparison.Ordinal);

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
