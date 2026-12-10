namespace OllMem.Core.Hooks;

/// <summary>The coding agents whose hook systems OllMem plugs into.</summary>
public enum HookClient
{
    Claude,
    Cursor,
    Copilot,
    Gemini,
}

/// <summary>
/// What differs between the agents' hook systems: where the configuration
/// lives, how it is shaped, what each event is called and how a hook's reply
/// must look. Checked against each agent's documentation and real event logs
/// on 2026-11-26:
/// <list type="bullet">
/// <item><b>Claude Code</b>: <c>~/.claude/settings.json</c>, events grouped
/// under matchers, timeouts in seconds, replies in <c>hookSpecificOutput</c>.</item>
/// <item><b>Cursor</b>: <c>~/.cursor/hooks.json</c> (<c>version: 1</c>), a flat
/// list per camelCase event, timeouts in seconds, flat replies
/// (<c>additional_context</c>, <c>permission</c>). A permission hook's reply
/// must be valid JSON, so pre-tool-use always prints at least <c>{}</c>.</item>
/// <item><b>GitHub Copilot CLI</b>: <c>~/.copilot/hooks/*.json</c>
/// (<c>version: 1</c>), a flat list per camelCase event with the command under
/// <c>bash</c> and <c>timeoutSec</c>, flat replies (<c>additionalContext</c>,
/// <c>permissionDecision</c>). Any non-zero exit of a preToolUse hook denies
/// the call, so that command ends in <c>|| true</c>.</item>
/// <item><b>Gemini CLI</b>: <c>~/.gemini/settings.json</c>, Claude-style
/// matcher groups but <c>BeforeTool</c> and timeouts in milliseconds; a block
/// is <c>{"decision":"deny","reason":…}</c>.</item>
/// </list>
/// </summary>
public static class HookClients
{
    public static readonly IReadOnlyList<HookClient> All =
        [HookClient.Claude, HookClient.Cursor, HookClient.Copilot, HookClient.Gemini];

    /// <summary>The name used on the command line (<c>--client cursor</c>).</summary>
    public static string Name(this HookClient client) => client switch
    {
        HookClient.Cursor => "cursor",
        HookClient.Copilot => "copilot",
        HookClient.Gemini => "gemini",
        _ => "claude",
    };

    public static string DisplayName(this HookClient client) => client switch
    {
        HookClient.Cursor => "Cursor",
        HookClient.Copilot => "GitHub Copilot CLI",
        HookClient.Gemini => "Gemini CLI",
        _ => "Claude Code",
    };

    /// <summary>The agent scopeId session-end consolidates into unless told otherwise.</summary>
    public static string DefaultAgentId(this HookClient client) => client switch
    {
        HookClient.Cursor => "cursor",
        HookClient.Copilot => "copilot-cli",
        HookClient.Gemini => "gemini-cli",
        _ => "claude-code",
    };

    public static bool TryParse(string? text, out HookClient client)
    {
        client = HookClient.Claude;
        switch (text?.Trim().ToLowerInvariant())
        {
            case "claude" or "claude-code":
                return true;
            case "cursor":
                client = HookClient.Cursor;
                return true;
            case "copilot" or "copilot-cli" or "github-copilot":
                client = HookClient.Copilot;
                return true;
            case "gemini" or "gemini-cli":
                client = HookClient.Gemini;
                return true;
            default:
                return false;
        }
    }
}
