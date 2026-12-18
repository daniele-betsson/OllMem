using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllMem.Mcp.Setup;

/// <summary>
/// Registers the MCP server with the AI tools install.sh knows (Claude Desktop,
/// Claude Code, Cursor, VS Code, GitHub Copilot, Gemini CLI, Codex), and takes it
/// out again. JSON configs are edited in place, keeping everything else and a .bak.
/// </summary>
internal sealed class McpClients(SetupConsole ui)
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions Lenient = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public List<string> Registered { get; } = [];
    public List<string> ManualHints { get; } = [];

    private enum Shape { McpServers, VsCode, Copilot }

    /// <summary>The MCP server's own entry in a client config.</summary>
    private static JsonObject Entry(Shape shape, string command, IReadOnlyDictionary<string, string>? env)
    {
        var entry = new JsonObject();
        if (shape == Shape.VsCode)
            entry["type"] = "stdio";
        if (shape == Shape.Copilot)
            entry["type"] = "local";
        entry["command"] = command;
        entry["args"] = new JsonArray();
        if (shape == Shape.Copilot)
            entry["tools"] = new JsonArray("*");
        if (env is { Count: > 0 })
        {
            var e = new JsonObject();
            foreach (var (k, v) in env)
                e[k] = v;
            entry["env"] = e;
        }

        return entry;
    }

    /// <summary>
    /// Registers OllMem with every client found on this machine; the rest become
    /// manual hints. <paramref name="env"/> is set on the server where a client supports it.
    /// </summary>
    public async Task RegisterAsync(string mcpCommand, string snippetPath, IReadOnlyDictionary<string, string>? env)
    {
        // Claude Desktop
        if (Directory.Exists(Path.GetDirectoryName(SetupPaths.ClaudeDesktopConfig)))
        {
            await RegisterJsonAsync("Claude Desktop", SetupPaths.ClaudeDesktopConfig, "mcpServers", Entry(Shape.McpServers, mcpCommand, env));
            if (File.Exists(SetupPaths.ClaudeDesktopConfig))
                ui.Note("restart Claude Desktop to load it");
        }
        else
        {
            ManualHints.Add($"Claude Desktop: merge {snippetPath} into {SetupPaths.ClaudeDesktopConfig}");
        }

        // Claude Code (CLI-based registration)
        if (SetupConsole.OnPath("claude"))
        {
            if (ui.Confirm("Register OllMem with Claude Code (claude mcp add)?"))
                await RegisterClaudeCodeAsync(mcpCommand, env);
        }
        else
        {
            ManualHints.Add($"Claude Code: claude mcp add -s user ollmem {mcpCommand}");
        }

        // Cursor
        if (Directory.Exists(Path.Combine(SetupPaths.Home, ".cursor")))
            await RegisterJsonAsync("Cursor", SetupPaths.CursorMcpConfig, "mcpServers", Entry(Shape.McpServers, mcpCommand, env));
        else
            ManualHints.Add($"Cursor: merge {snippetPath} into ~/.cursor/mcp.json");

        // VS Code (GitHub Copilot agent mode reads the user-level mcp.json)
        var vsCodeConfig = Path.Combine(SetupPaths.VsCodeUserDir, "mcp.json");
        if (Directory.Exists(SetupPaths.VsCodeUserDir))
            await RegisterJsonAsync("VS Code (GitHub Copilot)", vsCodeConfig, "servers", Entry(Shape.VsCode, mcpCommand, env));
        else
            ManualHints.Add($"VS Code (GitHub Copilot): add to {vsCodeConfig} under \"servers\" with \"type\": \"stdio\"");

        // GitHub Copilot CLI / desktop app
        if (Directory.Exists(Path.Combine(SetupPaths.Home, ".copilot")) || SetupConsole.OnPath("copilot"))
            await RegisterJsonAsync("GitHub Copilot (CLI / desktop app)", SetupPaths.CopilotMcpConfig, "mcpServers", Entry(Shape.Copilot, mcpCommand, env));
        else
            ManualHints.Add("GitHub Copilot (CLI / desktop app): add to ~/.copilot/mcp-config.json under \"mcpServers\"");

        // Gemini CLI
        if (Directory.Exists(Path.Combine(SetupPaths.Home, ".gemini")) || SetupConsole.OnPath("gemini"))
            await RegisterJsonAsync("Gemini CLI", SetupPaths.GeminiConfig, "mcpServers", Entry(Shape.McpServers, mcpCommand, env));
        else
            ManualHints.Add($"Gemini CLI: merge {snippetPath} into ~/.gemini/settings.json");

        // OpenAI Codex CLI
        var codex = SetupPaths.CodexConfig;
        if (Directory.Exists(Path.GetDirectoryName(codex)) || SetupConsole.OnPath("codex"))
        {
            if (ui.Confirm($"Register OllMem with Codex ({codex})?"))
            {
                if (CodexAdd(mcpCommand, env))
                {
                    Registered.Add($"Codex ({codex})");
                }
                else
                {
                    ui.Warn($"could not update {codex}");
                    ManualHints.Add($"Codex: add [mcp_servers.ollmem] with command = \"{mcpCommand}\" to {codex}");
                }
            }
        }
        else
        {
            ManualHints.Add($"Codex: add [mcp_servers.ollmem] with command = \"{mcpCommand}\" to {codex}");
        }
    }

    /// <summary>The snippet install.sh leaves in the install directory, for clients set up by hand.</summary>
    public static async Task WriteSnippetAsync(string path, string mcpCommand, IReadOnlyDictionary<string, string>? env)
    {
        var root = new JsonObject { ["mcpServers"] = new JsonObject { ["ollmem"] = Entry(Shape.McpServers, mcpCommand, env) } };
        await File.WriteAllTextAsync(path, root.ToJsonString(Pretty) + "\n");
        SetupPaths.Restrict(path);
    }

    /// <summary>
    /// Takes OllMem out of every client config (uninstall) — only where the 'ollmem'
    /// server runs the installation at <paramref name="prefix"/>, so uninstalling one
    /// installation leaves another's registrations alone.
    /// </summary>
    public async Task UnregisterAsync(string prefix)
    {
        foreach (var file in new[] { SetupPaths.ClaudeDesktopConfig, SetupPaths.CursorMcpConfig, SetupPaths.CopilotMcpConfig, SetupPaths.GeminiConfig })
        {
            if (File.Exists(file) && !await EditJsonAsync(file, root => Remove(root, "mcpServers", prefix)))
                ui.Warn($"could not update {file} — remove the 'ollmem' entry manually");
        }

        var vsCode = Path.Combine(SetupPaths.VsCodeUserDir, "mcp.json");
        if (File.Exists(vsCode) && !await EditJsonAsync(vsCode, root => Remove(root, "servers", prefix)))
            ui.Warn($"could not update {vsCode} — remove the 'ollmem' entry manually");

        if (SetupConsole.OnPath("claude"))
        {
            var (code, output) = await SetupConsole.RunAsync("claude", ["mcp", "get", "ollmem"]);
            if (code == 0 && ClaudeCodeEntry(output) is var (command, envFile) && SetupPaths.RunsInstallation(command, envFile, prefix))
                await SetupConsole.RunAsync("claude", ["mcp", "remove", "-s", "user", "ollmem"]);
        }

        if (!CodexRemove(prefix))
            ui.Warn($"could not update {SetupPaths.CodexConfig} — remove the [mcp_servers.ollmem] table manually");
    }

    /// <summary>The command and OLLMEM_ENV_FILE of <c>claude mcp get ollmem</c>'s answer.</summary>
    internal static (string Command, string? EnvFile) ClaudeCodeEntry(string output)
    {
        string command = "";
        string? envFile = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Command:", StringComparison.Ordinal))
                command = line["Command:".Length..].Trim();
            else if (line.StartsWith("OLLMEM_ENV_FILE=", StringComparison.Ordinal))
                envFile = line["OLLMEM_ENV_FILE=".Length..].Trim();
        }

        return (command, envFile);
    }

    // ---------------------------------------------------------------- clients

    private async Task RegisterJsonAsync(string label, string file, string serversKey, JsonObject entry)
    {
        if (!ui.Confirm($"Register OllMem with {label}?"))
            return;
        if (await EditJsonAsync(file, root =>
            {
                if (root[serversKey] is not JsonObject servers)
                    root[serversKey] = servers = new JsonObject();
                servers["ollmem"] = entry;
            }))
        {
            Registered.Add($"{label} ({file})");
        }
        else
        {
            ui.Warn($"{file} exists but isn't valid JSON — left untouched");
            ManualHints.Add($"{label}: add the 'ollmem' server to {file} by hand");
        }
    }

    private async Task RegisterClaudeCodeAsync(string command, IReadOnlyDictionary<string, string>? env)
    {
        List<string> args = ["mcp", "add", "-s", "user"];
        foreach (var (k, v) in env ?? new Dictionary<string, string>())
            args.AddRange(["-e", $"{k}={v}"]);
        args.AddRange(["ollmem", command]);

        var (code, output) = await SetupConsole.RunAsync("claude", args);
        if (code != 0 && output.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            // A re-run: replace the earlier registration.
            await SetupConsole.RunAsync("claude", ["mcp", "remove", "-s", "user", "ollmem"]);
            (code, _) = await SetupConsole.RunAsync("claude", args);
        }

        if (code == 0)
            Registered.Add("Claude Code (user scope)");
        else
            ui.Warn($"claude mcp add failed — run it yourself: claude mcp add -s user ollmem {command}");
    }

    private static void Remove(JsonObject root, string serversKey, string prefix)
    {
        if (root[serversKey] is JsonObject servers && servers["ollmem"] is JsonObject entry && RunsInstallation(entry, prefix))
            servers.Remove("ollmem");
    }

    /// <summary>Whether a JSON server entry starts the installation at <paramref name="prefix"/>.</summary>
    internal static bool RunsInstallation(JsonObject entry, string prefix)
    {
        var command = entry["command"]?.GetValueKind() == JsonValueKind.String ? entry["command"]!.GetValue<string>() : "";
        var envFile = entry["env"] is JsonObject env && env["OLLMEM_ENV_FILE"]?.GetValueKind() == JsonValueKind.String
            ? env["OLLMEM_ENV_FILE"]!.GetValue<string>()
            : null;
        return SetupPaths.RunsInstallation(command, envFile, prefix);
    }

    /// <summary>
    /// Applies an edit to a JSON file, creating it when missing and keeping a .bak of
    /// an existing one. False when the file exists but isn't valid JSON (left untouched).
    /// </summary>
    private static async Task<bool> EditJsonAsync(string file, Action<JsonObject> edit)
    {
        JsonObject root;
        var existing = File.Exists(file) ? await File.ReadAllTextAsync(file) : "";
        if (existing.Trim().Length > 0)
        {
            try
            {
                if (JsonNode.Parse(existing, documentOptions: Lenient) is not JsonObject parsed)
                    return false;
                root = parsed;
            }
            catch (JsonException)
            {
                return false;
            }
        }
        else
        {
            root = new JsonObject();
        }

        edit(root);
        if (existing.Trim().Length > 0)
            File.Copy(file, file + ".bak", overwrite: true);
        else
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, root.ToJsonString(Pretty) + "\n");
        SetupPaths.Restrict(file);
        return true;
    }

    // ------------------------------------------------------------------ Codex

    // Codex keeps its MCP servers in TOML ([mcp_servers.NAME] tables). CodexAdd
    // appends the table, replacing one that starts something else (another
    // installation, an older launcher); CodexRemove deletes it (and its sub-tables
    // such as [mcp_servers.ollmem.env]). Both keep a .bak.
    private static bool CodexAdd(string command, IReadOnlyDictionary<string, string>? env)
    {
        var file = SetupPaths.CodexConfig;
        try
        {
            var existing = File.Exists(file) ? File.ReadAllText(file) : "";
            if (existing.Split('\n').Any(l => l.TrimEnd('\r') == "[mcp_servers.ollmem]"))
            {
                var (oldCommand, oldEnvFile) = CodexEntry(existing.Split('\n'));
                if (oldCommand == command && oldEnvFile == env?.GetValueOrDefault("OLLMEM_ENV_FILE"))
                    return true;
                if (!CodexRemove(prefix: null))
                    return false;
                existing = File.ReadAllText(file);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (File.Exists(file))
                File.Copy(file, file + ".bak", overwrite: true);

            var table = (existing.Length > 0 ? "\n" : "") +
                        $"[mcp_servers.ollmem]\ncommand = \"{TomlEscape(command)}\"\nargs = []\n";
            if (env is { Count: > 0 })
            {
                table += "\n[mcp_servers.ollmem.env]\n";
                foreach (var (k, v) in env)
                    table += $"{k} = \"{TomlEscape(v)}\"\n";
            }

            File.AppendAllText(file, table);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes the ollmem tables when they start the installation at <paramref name="prefix"/> (null: whatever they start).</summary>
    private static bool CodexRemove(string? prefix)
    {
        var file = SetupPaths.CodexConfig;
        if (!File.Exists(file))
            return true;
        var lines = File.ReadAllLines(file);
        static bool IsOllMemTable(string l) => l.StartsWith("[mcp_servers.ollmem]", StringComparison.Ordinal)
                                               || l.StartsWith("[mcp_servers.ollmem.", StringComparison.Ordinal);
        if (!lines.Any(IsOllMemTable))
            return true;
        var (command, envFile) = CodexEntry(lines);
        if (prefix is not null && !SetupPaths.RunsInstallation(command, envFile, prefix))
            return true;
        try
        {
            var kept = new List<string>();
            var skip = false;
            foreach (var line in lines)
            {
                if (line.StartsWith('['))
                    skip = IsOllMemTable(line);
                if (!skip)
                    kept.Add(line);
            }

            File.Copy(file, file + ".bak", overwrite: true);
            File.WriteAllText(file, kept.Count == 0 ? "" : string.Join("\n", kept) + "\n");
            SetupPaths.Restrict(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The command and OLLMEM_ENV_FILE of the [mcp_servers.ollmem] tables (basic strings, as CodexAdd writes them).</summary>
    internal static (string Command, string? EnvFile) CodexEntry(IEnumerable<string> lines)
    {
        string command = "";
        string? envFile = null;
        string? table = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                table = line;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq].Trim();
            var value = TomlUnescape(line[(eq + 1)..].Trim());
            if (table == "[mcp_servers.ollmem]" && key == "command")
                command = value;
            else if (table == "[mcp_servers.ollmem.env]" && key == "OLLMEM_ENV_FILE")
                envFile = value;
        }

        return (command, envFile);
    }

    private static string TomlUnescape(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\")
            : value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : value;

    private static string TomlEscape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
