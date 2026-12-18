using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Hooks;

/// <summary>
/// <c>ollmem-mcp hook &lt;event&gt; [--client …]</c>: the hook commands for
/// Claude Code, Cursor, the GitHub Copilot CLI and the Gemini CLI. The agent
/// pipes a JSON object describing the event to stdin and reads a JSON reply
/// from stdout; <see cref="HookClients"/> says how each agent shapes both.
/// <list type="bullet">
/// <item><b>session-start</b> injects the briefing as additional context.</item>
/// <item><b>pre-tool-use</b> denies a shell or file-writing call that repeats
/// a known dead end, saying what failed and what worked instead, and (where
/// the agent supports it) adds a warning to the context for a weaker match.</item>
/// <item><b>session-end</b> extracts facts from the session transcript into a
/// session scope, then consolidates them into the agent scope.</item>
/// </list>
/// Every hook fails open: any error, bad input or unknown event leaves the
/// agent's own decision alone (no output, or the agent's "no decision" reply)
/// and exits 0 (never 2, which would block a tool call), with a one-line note
/// on stderr. No hook ever answers "allow", which would skip the user's
/// permission prompt.
/// </summary>
public sealed class HookCommand(
    IMemoryEngine engine, TextReader input, TextWriter output, TextWriter error, string? homeDirectory = null)
{
    public const string SessionStart = "session-start";
    public const string PreToolUse = "pre-tool-use";
    public const string SessionEnd = "session-end";

    public static readonly IReadOnlyList<string> Events = [SessionStart, PreToolUse, SessionEnd];

    /// <summary>Claude Code caps injected context at 10,000 characters; stay under it everywhere.</summary>
    public const int MaxContextChars = 9_000;

    // Tool input beyond this is not scanned: dead ends are named by a few words.
    private const int MaxScannedChars = 20_000;

    public const string Usage = """
        Usage: ollmem-mcp hook <session-start|pre-tool-use|session-end> [--client <name>] [--owner <owner>] [--project <name>] [--agent-id <id>]

        The coding agent runs these with the hook's JSON event on stdin; see `ollmem-mcp install-hooks`.
          --client    claude (default), cursor, copilot or gemini: which agent's hook protocol to speak.
          --owner     Owner identity (default: $OLLMEM_OWNER). Required.
          --project   Project label (default: the git repository name of the session's cwd).
          --agent-id  Agent scopeId that session-start names and session-end consolidates into
                      (default: claude-code, cursor, copilot-cli or gemini-cli, by client).
        """;

    // Shell tools are judged by their command; file tools by everything they
    // write (but not what they replace). Names cover every supported agent.
    private static readonly HashSet<string> ShellTools =
        new(StringComparer.Ordinal) { "Bash", "PowerShell", "Shell", "bash", "powershell", "run_shell_command" };

    private static readonly HashSet<string> FileTools = new(StringComparer.Ordinal)
    {
        "Edit", "Write", "MultiEdit", "StrReplace",                 // Claude Code, Cursor
        "edit", "create", "str_replace", "str_replace_editor", "apply_patch", // Copilot CLI
        "write_file", "replace",                                     // Gemini CLI
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private bool _wrote;

    /// <summary>
    /// What a hook must print when it has nothing to say, or null for nothing
    /// at all. Cursor treats an empty reply to a permission hook as invalid
    /// and blocks the call, so its pre-tool-use always answers <c>{}</c>.
    /// </summary>
    public static string? NoDecisionReply(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0] == PreToolUse && ClientOf(args) == HookClient.Cursor ? "{}" : null;

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        if (args.Count == 0 || !Events.Contains(args[0]))
        {
            await error.WriteLineAsync(Usage);
            return 1;
        }

        var client = ClientOf(args);
        try
        {
            if (HookCommand.Option(args, "--client") is { } name && !HookClients.TryParse(name, out _))
            {
                await error.WriteLineAsync($"ollmem hook: unknown client '{name}'; skipping.");
                return 0;
            }

            var owner = Option(args, "--owner") ?? Environment.GetEnvironmentVariable("OLLMEM_OWNER");
            if (string.IsNullOrWhiteSpace(owner))
            {
                await error.WriteLineAsync("ollmem hook: no owner (pass --owner or set OLLMEM_OWNER); skipping.");
                return 0;
            }

            var raw = await input.ReadToEndAsync(ct);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            var hookInput = HookInput.From(client, doc.RootElement, _home);

            // Cursor also runs the hooks in ~/.claude/settings.json (its
            // third-party import, on by default). Answer in Cursor's dialect,
            // unless OllMem's own Cursor hooks are installed too: then they
            // do the work, and this copy stays out of the way.
            if (client == HookClient.Claude && hookInput.FromCursor)
            {
                if (CursorHooksInstalled(hookInput.Roots))
                {
                    await error.WriteLineAsync("ollmem hook: Cursor runs OllMem's own Cursor hooks; skipping the Claude Code copy.");
                    if (args[0] == PreToolUse)
                        await WriteAsync(new JsonObject());
                    return 0;
                }

                client = HookClient.Cursor;
            }

            var project = Option(args, "--project") ?? ProjectResolver.FromDirectory(hookInput.Cwd);

            switch (args[0])
            {
                case SessionStart:
                    await SessionStartAsync(
                        client, owner, project, Option(args, "--agent-id") ?? client.DefaultAgentId(), ct);
                    break;
                case PreToolUse:
                    await PreToolUseAsync(client, owner, project, hookInput, ct);
                    break;
                case SessionEnd:
                    await SessionEndAsync(owner, project, Option(args, "--agent-id") ?? client.DefaultAgentId(), hookInput, ct);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Failing open is the contract: memory must never stop the agent.
            await error.WriteLineAsync($"ollmem hook {args[0]}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (!_wrote && args[0] == PreToolUse && client == HookClient.Cursor)
                await WriteAsync(new JsonObject());
        }

        return 0;
    }

    private static HookClient ClientOf(IReadOnlyList<string> args) =>
        HookClients.TryParse(Option(args, "--client"), out var client) ? client : HookClient.Claude;

    // ---- session-start ------------------------------------------------------

    private async Task SessionStartAsync(
        HookClient client, string owner, string? project, string agentId, CancellationToken ct)
    {
        var briefing = await engine.BriefingAsync(owner, project, ct: ct);

        var header =
            $"OllMem memory is attached. Use owner '{owner}' on every ollmem_* call" +
            (project is null ? "" : $" and project '{project}' for facts about this repository") +
            $". Choose scope by who a memory is about: the person (preferences, environment) is scope 'user', scopeId " +
            $"'{owner}'; the work (project facts, decisions, lessons, dead ends) is scope 'agent', scopeId '{agentId}'; " +
            "if unsure, use agent. Ids your own instructions give win" +
            ". When you give up on an approach, record it with ollmem_log_abandoned so it is not retried; " +
            "record how substantial work ended with ollmem_record_outcome.\n\n";

        var context = header + briefing.ToText();
        if (context.Length > MaxContextChars)
            context = context[..MaxContextChars].TrimEnd() + "\n…(briefing truncated; call ollmem_briefing for all of it)";

        await WriteAsync(client switch
        {
            HookClient.Cursor => new JsonObject { ["additional_context"] = context },
            HookClient.Copilot => new JsonObject { ["additionalContext"] = context },
            _ => new JsonObject
            {
                ["hookSpecificOutput"] = new JsonObject
                {
                    ["hookEventName"] = "SessionStart",
                    ["additionalContext"] = context,
                },
            },
        });
    }

    // ---- pre-tool-use -------------------------------------------------------

    private async Task PreToolUseAsync(
        HookClient client, string owner, string? project, HookInput hookInput, CancellationToken ct)
    {
        var text = Join(hookInput.ToolCalls.Select(c => ToolText(c.Name, c.Args)).ToArray());
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (text.Length > MaxScannedChars)
            text = text[..MaxScannedChars];

        var matches = await engine.CheckAbandonedAsync(owner, text, project, limit: 3, ct: ct);
        if (matches.Count == 0)
            return;

        var strong = matches.FirstOrDefault(m => m.Strong);
        if (strong is not null)
        {
            // Never "allow": that would skip the user's permission prompt. A
            // dead end only ever denies, or leaves the decision alone.
            var reason = DenyReason(strong);
            await WriteAsync(client switch
            {
                HookClient.Cursor => new JsonObject
                {
                    ["permission"] = "deny",
                    ["user_message"] = $"OllMem blocked this call: it repeats the known dead end '{strong.Approach}'.",
                    ["agent_message"] = reason,
                },
                HookClient.Copilot => new JsonObject
                {
                    ["permissionDecision"] = "deny",
                    ["permissionDecisionReason"] = reason,
                },
                HookClient.Gemini => new JsonObject
                {
                    ["decision"] = "deny",
                    ["reason"] = reason,
                },
                _ => new JsonObject
                {
                    ["hookSpecificOutput"] = new JsonObject
                    {
                        ["hookEventName"] = "PreToolUse",
                        ["permissionDecision"] = "deny",
                        ["permissionDecisionReason"] = reason,
                    },
                },
            });
            return;
        }

        // Only Claude Code takes extra context from a pre-tool-use hook; the
        // others document no such field, so a weak match stays quiet there.
        if (client != HookClient.Claude)
            return;

        await WriteAsync(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["additionalContext"] = "OllMem: this may touch a known dead end. " +
                    string.Join(" ", matches.Select(Describe)),
            },
        });
    }

    /// <summary>The part of a tool call that says what approach it takes, or null for a tool that is not checked.</summary>
    internal static string? ToolText(string? toolName, JsonElement toolInput)
    {
        if (toolName is null)
            return null;

        string? text;
        if (ShellTools.Contains(toolName))
        {
            text = toolInput.ValueKind switch
            {
                JsonValueKind.Object => Join(Str(toolInput, "command"), Str(toolInput, "description")),
                JsonValueKind.String => toolInput.GetString(),
                _ => null,
            };
        }
        else if (FileTools.Contains(toolName))
        {
            // Only the new text: removing code that uses a dead approach is
            // exactly what should be allowed, so old_string / old_str are skipped.
            text = toolInput.ValueKind switch
            {
                JsonValueKind.Object => Join(WrittenStrings(toolInput).ToArray()),
                JsonValueKind.String => AddedLines(toolInput.GetString()),
                _ => null,
            };
        }
        else
        {
            return null;
        }

        return text is { Length: > MaxScannedChars } ? text[..MaxScannedChars] : text;
    }

    private static IEnumerable<string> WrittenStrings(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                yield return e.GetString()!;
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    foreach (var s in WrittenStrings(item))
                        yield return s;
                break;
            case JsonValueKind.Object:
                foreach (var property in e.EnumerateObject())
                {
                    if (property.Name.StartsWith("old", StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (var s in WrittenStrings(property.Value))
                        yield return s;
                }

                break;
        }
    }

    // A patch (Copilot's apply_patch): the file headers and the lines it adds.
    private static string? AddedLines(string? patch)
    {
        if (string.IsNullOrWhiteSpace(patch))
            return null;

        var kept = patch.Split('\n')
            .Where(l => (l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)) ||
                        l.StartsWith("*** ", StringComparison.Ordinal))
            .Select(l => l.StartsWith('+') ? l[1..] : l);
        return Join(kept.ToArray());
    }

    internal static string DenyReason(DeadEndMatch match) =>
        "OllMem blocked this call: it repeats a known dead end. " + Describe(match) +
        " Take a different approach. If this case really is different, explain why to the user; if the dead end " +
        $"is out of date, archive it with ollmem_archive (id {match.Node.Id}).";

    private static string Describe(DeadEndMatch match) =>
        $"'{match.Approach}' was abandoned because {match.Reason.TrimEnd('.')}." +
        (match.Node.Lesson is { } lesson ? $" What worked instead: {lesson.TrimEnd('.')}." : "");

    // ---- session-end --------------------------------------------------------

    private async Task SessionEndAsync(
        string owner, string? project, string agentId, HookInput hookInput, CancellationToken ct)
    {
        var path = hookInput.TranscriptPath;
        if (string.IsNullOrWhiteSpace(path))
            return;

        var transcript = await SessionTranscript.ReadUserTextAsync(path, ct: ct);
        if (transcript.Length == 0)
            return;

        var session = new Namespace(owner, MemoryScope.Session,
            string.IsNullOrWhiteSpace(hookInput.SessionId) ? agentId : hookInput.SessionId);
        var target = new Namespace(owner, MemoryScope.Agent, agentId);
        var labels = project is null ? null : new WriteLabels(project);

        var extracted = await engine.ExtractAndStoreAsync(session, transcript, labels, ct);
        var consolidated = await engine.ConsolidateAsync(session, target, dryRun: false, labels, ct);

        // Session-end output is not read by any agent; stderr reaches the user's log.
        await error.WriteLineAsync(
            $"ollmem: extracted {extracted.Count} fact(s) from the session, promoted " +
            $"{consolidated.Promoted.Count(r => r.Outcome != RememberOutcome.Refreshed)} new into {target.Key}.");
    }

    // ---- Cursor double-run guard --------------------------------------------

    private bool CursorHooksInstalled(IReadOnlyList<string> roots)
    {
        var files = roots.Select(r => Path.Combine(r, ".cursor", "hooks.json"))
            .Prepend(Path.Combine(_home, ".cursor", "hooks.json"));
        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file) is var text &&
                    text.Contains("ollmem", StringComparison.OrdinalIgnoreCase) &&
                    text.Contains("--client cursor", StringComparison.Ordinal))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable: treat as not installed.
            }
        }

        return false;
    }

    // ---- helpers ------------------------------------------------------------

    private async Task WriteAsync(JsonNode node)
    {
        _wrote = true;
        await output.WriteLineAsync(node.ToJsonString(Json));
        await output.FlushAsync();
    }

    private static string? Join(params string?[] parts)
    {
        var present = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return present.Count == 0 ? null : string.Join('\n', present);
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    internal static string? Option(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == name && !string.IsNullOrWhiteSpace(args[i + 1]))
                return args[i + 1];
        }

        return null;
    }
}
