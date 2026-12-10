using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OllMem.Core.Hooks;

/// <summary>
/// Reads an agent's session transcript into the "User: ..." lines the fact
/// extractors expect. Only the user's own text is kept: the extractors mine
/// facts the user states, tool results are machine output, and leaving the
/// rest out keeps the model call small.
/// </summary>
/// <remarks>
/// One reader handles every supported agent, because their records differ in
/// only a few places (checked against real files on 2026-11-26):
/// <list type="bullet">
/// <item><b>Claude Code</b> JSONL: <c>{"type":"user","message":{"content": string | blocks}}</c>,
/// with <c>isSidechain</c> / <c>isMeta</c> records to skip.</item>
/// <item><b>Cursor</b> JSONL: <c>{"role":"user","message":{"content":[{"type":"text","text":"&lt;user_query&gt;…"}]}}</c>.</item>
/// <item><b>Copilot CLI</b> <c>events.jsonl</c>: <c>{"type":"user.message","data":{"content": string}}</c>;
/// a message with a <c>parentAgentTaskId</c> was written for a subagent.</item>
/// <item><b>Gemini CLI</b>: one JSON document whose <c>messages</c> are
/// <c>{"type":"user","content": string | parts}</c>; its format is not
/// documented, so this is best effort.</item>
/// </list>
/// Records of any other kind and unparseable lines are skipped, so a format
/// change degrades to "nothing extracted" rather than an error.
/// </remarks>
public static partial class SessionTranscript
{
    /// <summary>Default cap on the text handed to the extractor: the end of the session matters most.</summary>
    public const int DefaultMaxChars = 16_000;

    // A whole-document transcript bigger than this is not read at all.
    private const long MaxDocumentBytes = 64L * 1024 * 1024;

    [GeneratedRegex(@"<system-reminder>.*?</system-reminder>", RegexOptions.Singleline)]
    private static partial Regex SystemReminder();

    [GeneratedRegex(@"<user_query>(.*?)</user_query>", RegexOptions.Singleline)]
    private static partial Regex UserQuery();

    public static async Task<string> ReadUserTextAsync(
        string path, int maxChars = DefaultMaxChars, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return "";

        var lines = new List<string>();
        void Add(string text)
        {
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                    lines.Add("User: " + trimmed);
            }
        }

        if (await IsJsonLinesAsync(path, ct))
        {
            await foreach (var raw in File.ReadLinesAsync(path, ct))
            {
                if (raw.Length == 0 || !raw.Contains("user", StringComparison.Ordinal))
                    continue;
                foreach (var text in TextsOfLine(raw))
                    Add(text);
            }
        }
        else if (new FileInfo(path).Length <= MaxDocumentBytes)
        {
            try
            {
                await using var stream = File.OpenRead(path);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                foreach (var text in Records(doc.RootElement).SelectMany(UserTexts))
                    Add(text);
            }
            catch (JsonException)
            {
                return "";
            }
        }

        // Keep whole lines from the end until the budget is spent.
        var kept = new List<string>();
        var total = 0;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (total + lines[i].Length + 1 > maxChars)
                break;
            kept.Add(lines[i]);
            total += lines[i].Length + 1;
        }

        kept.Reverse();
        return kept.Count == 0 ? "" : string.Join('\n', kept);
    }

    // JSONL when the first non-empty line is a JSON object on its own; a
    // pretty-printed document starts with a bare "{" or "[" instead.
    private static async Task<bool> IsJsonLinesAsync(string path, CancellationToken ct)
    {
        await foreach (var raw in File.ReadLinesAsync(path, ct))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (line is "{" or "[" || line.StartsWith('['))
                return false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> TextsOfLine(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            return Records(doc.RootElement).SelectMany(UserTexts).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A record, or a document holding its records in an array.
    private static IEnumerable<JsonElement> Records(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array)
            return e.EnumerateArray();
        if (e.ValueKind == JsonValueKind.Object && !IsUserRecord(e))
        {
            foreach (var name in (string[])["messages", "history", "conversation"])
            {
                if (e.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array)
                    return items.EnumerateArray();
            }
        }

        return [e];
    }

    private static bool IsUserRecord(JsonElement e) =>
        IsString(e, "type", "user") || IsString(e, "role", "user") || IsString(e, "type", "user.message");

    private static IEnumerable<string> UserTexts(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object || !IsUserRecord(record) ||
            IsTrue(record, "isSidechain") || IsTrue(record, "isMeta"))
            return [];

        JsonElement content;
        if (IsString(record, "type", "user.message"))
        {
            // Copilot CLI: a subagent's prompt carries the task that spawned it.
            if (!record.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                (data.TryGetProperty("parentAgentTaskId", out var parent) && parent.ValueKind == JsonValueKind.String) ||
                !data.TryGetProperty("content", out content))
                return [];
        }
        else if (!TryContent(record, out content))
        {
            return [];
        }

        return Texts(content).Select(Clean).OfType<string>().ToList();
    }

    private static bool TryContent(JsonElement record, out JsonElement content)
    {
        if (record.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
        {
            if (message.TryGetProperty("content", out content) || message.TryGetProperty("parts", out content))
                return true;
        }

        return record.TryGetProperty("content", out content) || record.TryGetProperty("parts", out content);
    }

    // A string, or blocks of which only text blocks count (tool results,
    // images and thinking are not something the user said).
    private static IEnumerable<string> Texts(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            yield return content.GetString()!;
            yield break;
        }

        if (content.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.String)
            {
                yield return block.GetString()!;
            }
            else if (block.ValueKind == JsonValueKind.Object &&
                     (!block.TryGetProperty("type", out _) || IsString(block, "type", "text")) &&
                     block.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            {
                yield return t.GetString()!;
            }
        }
    }

    // Harness-injected text (system reminders, slash-command echoes, local
    // command output, Cursor's context blocks) is not something the user said.
    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var queries = UserQuery().Matches(text);
        if (queries.Count > 0)
        {
            var inner = new StringBuilder();
            foreach (Match query in queries)
                inner.AppendLine(query.Groups[1].Value);
            text = inner.ToString();
        }

        var cleaned = SystemReminder().Replace(text, "").Trim();
        if (cleaned.Length == 0 ||
            cleaned.StartsWith("<command-", StringComparison.Ordinal) ||
            cleaned.StartsWith("<local-command-", StringComparison.Ordinal) ||
            cleaned.StartsWith("Caveat:", StringComparison.Ordinal))
            return null;
        return cleaned;
    }

    private static bool IsString(JsonElement e, string name, string value) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == value;

    private static bool IsTrue(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
}
