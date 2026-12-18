using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OllMem.Core.Hooks;

/// <summary>
/// <c>ollmem-mcp install-hooks [--client …]</c>: merges OllMem's three hook
/// entries into a coding agent's hook configuration:
/// <list type="bullet">
/// <item>Claude Code: <c>~/.claude/settings.json</c> (<c>./.claude/settings.json</c> with <c>--project</c>)</item>
/// <item>Cursor: <c>~/.cursor/hooks.json</c> (<c>./.cursor/hooks.json</c>)</item>
/// <item>GitHub Copilot CLI: <c>~/.copilot/hooks/ollmem.json</c>, or under
/// <c>$COPILOT_HOME</c> (<c>./.github/hooks/ollmem.json</c>)</item>
/// <item>Gemini CLI: <c>~/.gemini/settings.json</c> (<c>./.gemini/settings.json</c>)</item>
/// </list>
/// Everything else in the file is left as it is, a timestamped backup is
/// written beside it before any change, and running it again changes nothing.
/// </summary>
/// <remarks>
/// The file is parsed and rewritten as JSON, so property order and values are
/// kept but its whitespace is normalised to two-space indentation, and any
/// comments are dropped (all four agents' files are plain JSON).
/// </remarks>
/// <param name="windows">
/// Whether the agents run the hooks on Windows (default: this OS). There a path is
/// double-quoted, which bash, cmd and PowerShell (after <c>&amp;</c>) all read, and
/// Copilot also gets the <c>powershell</c> command it runs on Windows.
/// </param>
public sealed partial class InstallHooksCommand(TextWriter output, string homeDirectory, string workingDirectory, TimeProvider? clock = null, bool? windows = null)
{
    public const string Usage = """
        Usage: ollmem-mcp install-hooks [--client <name>] [--owner <owner>] [--project] [--dry-run] [--command <path>] [--settings <file>]
               ollmem-mcp install-hooks --remove [--client <name>] [--project] [--dry-run] [--settings <file>]

        Adds OllMem's session-start, pre-tool-use and session-end hooks to a coding agent's hook configuration.
          --client    claude (default), cursor, copilot or gemini.
          --owner     Owner identity the hooks use (default: $OLLMEM_OWNER). Required unless --remove.
          --remove    Take OllMem's hooks out again; other hooks are left as they are.
          --project   Write the project's file instead of the user's:
                        claude  ./.claude/settings.json   (user: ~/.claude/settings.json)
                        cursor  ./.cursor/hooks.json      (user: ~/.cursor/hooks.json)
                        copilot ./.github/hooks/ollmem.json (user: ~/.copilot/hooks/ollmem.json)
                        gemini  ./.gemini/settings.json   (user: ~/.gemini/settings.json)
          --dry-run   Print the merged file without writing anything.
          --command   The OllMem MCP launcher to run (default: $OLLMEM_LAUNCHER, else ollmem-mcp on PATH).
          --settings  Write this file instead.
        """;

    /// <summary>One hook entry: event, matcher (null for every source), subcommand, timeout in seconds.</summary>
    internal sealed record Entry(string Event, string? Matcher, string Subcommand, int TimeoutSeconds);

    /// <summary>How one agent's hook file is laid out.</summary>
    internal sealed record Layout(
        HookClient Client,
        IReadOnlyList<Entry> Entries,
        bool Grouped,          // event -> [{matcher, hooks: [handler]}]; otherwise event -> [handler]
        string CommandKey,     // "command", or "bash" for Copilot
        string TimeoutKey,     // "timeout", or "timeoutSec" for Copilot
        bool Milliseconds,     // Gemini's timeouts
        bool Versioned,        // a top-level "version": 1
        bool Windows = false); // hooks run on Windows

    // Session-end hooks get the most room: extraction and consolidation go
    // through a local model. (Claude Code gives a SessionEnd hook 1.5 s unless
    // its own timeout, up to 60 s, says otherwise.)
    internal static readonly IReadOnlyList<Entry> Entries =
    [
        new("SessionStart", null, HookCommand.SessionStart, 15),
        new("PreToolUse", "Edit|Write|MultiEdit|Bash|PowerShell", HookCommand.PreToolUse, 10),
        new("SessionEnd", null, HookCommand.SessionEnd, 60),
    ];

    internal static Layout LayoutFor(HookClient client) => client switch
    {
        HookClient.Cursor => new(client,
        [
            new("sessionStart", null, HookCommand.SessionStart, 15),
            // Cursor's tool types; the extra edit names cost nothing if unused.
            new("preToolUse", "Shell|Write|Edit|MultiEdit|StrReplace", HookCommand.PreToolUse, 10),
            new("sessionEnd", null, HookCommand.SessionEnd, 60),
        ], Grouped: false, "command", "timeout", Milliseconds: false, Versioned: true),

        // Copilot documents no matcher for preToolUse, so the hook itself
        // ignores the tools it does not check.
        HookClient.Copilot => new(client,
        [
            new("sessionStart", null, HookCommand.SessionStart, 15),
            new("preToolUse", null, HookCommand.PreToolUse, 10),
            new("sessionEnd", null, HookCommand.SessionEnd, 60),
        ], Grouped: false, "bash", "timeoutSec", Milliseconds: false, Versioned: true),

        HookClient.Gemini => new(client,
        [
            new("SessionStart", null, HookCommand.SessionStart, 15),
            new("BeforeTool", "run_shell_command|write_file|replace", HookCommand.PreToolUse, 10),
            new("SessionEnd", null, HookCommand.SessionEnd, 60),
        ], Grouped: true, "command", "timeout", Milliseconds: true, Versioned: false),

        _ => new(client, Entries, Grouped: true, "command", "timeout", Milliseconds: false, Versioned: false),
    };

    private static readonly JsonSerializerOptions Write = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions Read = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The file install-hooks writes for a client, user-level or (with <paramref name="project"/>) in the working directory.</summary>
    public static string DefaultPath(HookClient client, bool project, string homeDirectory, string workingDirectory) =>
        (client, project) switch
        {
            (HookClient.Cursor, false) => Path.Combine(homeDirectory, ".cursor", "hooks.json"),
            (HookClient.Cursor, true) => Path.Combine(workingDirectory, ".cursor", "hooks.json"),
            (HookClient.Copilot, false) => Path.Combine(
                Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } copilotHome
                    ? copilotHome
                    : Path.Combine(homeDirectory, ".copilot"),
                "hooks", "ollmem.json"),
            (HookClient.Copilot, true) => Path.Combine(workingDirectory, ".github", "hooks", "ollmem.json"),
            (HookClient.Gemini, false) => Path.Combine(homeDirectory, ".gemini", "settings.json"),
            (HookClient.Gemini, true) => Path.Combine(workingDirectory, ".gemini", "settings.json"),
            (_, false) => Path.Combine(homeDirectory, ".claude", "settings.json"),
            (_, true) => Path.Combine(workingDirectory, ".claude", "settings.json"),
        };

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        if (args.Contains("-h") || args.Contains("--help"))
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        var client = HookClient.Claude;
        if (HookCommand.Option(args, "--client") is { } clientName && !HookClients.TryParse(clientName, out client))
        {
            await output.WriteLineAsync($"error: unknown client '{clientName}' (claude, cursor, copilot or gemini).\n\n{Usage}");
            return 2;
        }

        var remove = args.Contains("--remove");
        var owner = HookCommand.Option(args, "--owner") ?? Environment.GetEnvironmentVariable("OLLMEM_OWNER");
        if (!remove && string.IsNullOrWhiteSpace(owner))
        {
            await output.WriteLineAsync($"error: an owner is required (--owner or OLLMEM_OWNER).\n\n{Usage}");
            return 2;
        }

        var layout = LayoutFor(client) with { Windows = windows ?? OperatingSystem.IsWindows() };
        var launcher = HookCommand.Option(args, "--command")
                       ?? Environment.GetEnvironmentVariable("OLLMEM_LAUNCHER")
                       ?? "ollmem-mcp";
        var path = HookCommand.Option(args, "--settings") is { } explicitPath
            ? Path.GetFullPath(explicitPath, workingDirectory)
            : DefaultPath(client, args.Contains("--project"), homeDirectory, workingDirectory);
        var dryRun = args.Contains("--dry-run");
        var who = client.DisplayName();

        string? original = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        if (remove && original is null)
        {
            await output.WriteLineAsync($"No OllMem hooks to remove: {path} does not exist.");
            return 0;
        }

        JsonObject root;
        try
        {
            root = Parse(original);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            await output.WriteLineAsync($"error: {path} is not a JSON object ({ex.Message}); nothing changed.");
            return 1;
        }

        var before = root.ToJsonString(Write);
        try
        {
            if (remove)
                Remove(root, layout);
            else
                Merge(root, owner!.Trim(), launcher.Trim(), layout);
        }
        catch (InvalidOperationException ex)
        {
            await output.WriteLineAsync($"error: {ex.Message}; nothing changed.");
            return 1;
        }

        var after = root.ToJsonString(Write) + "\n";
        if (original is not null && after == before + "\n")
        {
            await output.WriteLineAsync(remove
                ? $"No OllMem hooks in {path}; nothing changed."
                : $"OllMem hooks for {who} are already installed in {path}; nothing changed.");
            return 0;
        }

        // A hooks-only file (Cursor's, Copilot's) that held nothing but
        // OllMem's hooks goes, rather than being left behind as an empty
        // shell. A settings file stays, even when empty: it is the agent's.
        var deleteFile = remove && layout.Versioned &&
                         (root.Count == 0 || (root.Count == 1 && root["version"] is not null));

        if (dryRun)
        {
            await output.WriteLineAsync(deleteFile
                ? $"Dry run: {path} would be deleted (it holds only OllMem's hooks)."
                : $"Dry run: {path} would become:\n{after}");
            return 0;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (original is not null)
        {
            var backup = $"{path}.ollmem-backup-{_clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            File.Copy(path, backup, overwrite: true);
            await output.WriteLineAsync($"Backed up {path} to {backup}.");
        }

        if (deleteFile)
        {
            File.Delete(path);
            await output.WriteLineAsync($"Removed OllMem hooks for {who}: deleted {path}, which held nothing else.");
            return 0;
        }

        // Write beside the target, then move over it, so an interrupted write
        // never leaves the agent a half-written file.
        var temp = path + ".ollmem-tmp";
        await File.WriteAllTextAsync(temp, after, ct);
        File.Move(temp, path, overwrite: true);

        await output.WriteLineAsync(remove
            ? $"Removed OllMem hooks for {who} from {path}."
            : $"Installed OllMem hooks for {who} (session-start, pre-tool-use, session-end) for owner '{owner!.Trim()}' in {path}.");
        return 0;
    }

    internal static void Remove(JsonObject root) => Remove(root, LayoutFor(HookClient.Claude));

    /// <summary>
    /// Take OllMem's handlers out of <c>root.hooks</c>. A matcher group left
    /// empty goes, then an event left with nothing, then <c>hooks</c> itself
    /// if nothing is left in it. Other hooks are never touched.
    /// </summary>
    internal static void Remove(JsonObject root, Layout layout)
    {
        switch (root["hooks"])
        {
            case null:
                return;
            case not JsonObject:
                throw new InvalidOperationException("\"hooks\" in the settings file is not an object");
        }

        var hooks = root["hooks"]!.AsObject();
        foreach (var entry in layout.Entries)
        {
            if (hooks[entry.Event] is not JsonArray items)
                continue;

            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (!layout.Grouped)
                {
                    if (IsOurs(items[i], entry.Subcommand))
                        items.RemoveAt(i);
                    continue;
                }

                if (items[i] is not JsonObject group || group["hooks"] is not JsonArray handlers)
                    continue;

                var ours = handlers.Where(h => IsOurs(h, entry.Subcommand)).ToList();
                if (ours.Count == 0)
                    continue;
                foreach (var handler in ours)
                    handlers.Remove(handler);
                if (handlers.Count == 0)
                    items.RemoveAt(i);
            }

            if (items.Count == 0)
                hooks.Remove(entry.Event);
        }

        if (hooks.Count == 0)
            root.Remove("hooks");
    }

    private static JsonObject Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new JsonObject();

        return JsonNode.Parse(text, documentOptions: Read) as JsonObject
               ?? throw new InvalidOperationException("the top level is not an object");
    }

    internal static void Merge(JsonObject root, string owner, string launcher) =>
        Merge(root, owner, launcher, LayoutFor(HookClient.Claude));

    /// <summary>
    /// Put OllMem's entries into <c>root.hooks</c>. An existing OllMem handler
    /// is updated where it stands; one that shares a matcher group with other
    /// hooks is taken out of that group and given its own. Other hooks are
    /// never touched.
    /// </summary>
    internal static void Merge(JsonObject root, string owner, string launcher, Layout layout)
    {
        if (layout.Versioned && root["version"] is null)
        {
            // A new file reads best with the version first.
            var existing = root.ToList();
            root.Clear();
            root["version"] = 1;
            foreach (var (key, value) in existing)
                root[key] = value?.DeepClone();
        }

        var hooks = root["hooks"] switch
        {
            null => (JsonObject)(root["hooks"] = new JsonObject()),
            JsonObject existing => existing,
            _ => throw new InvalidOperationException("\"hooks\" in the settings file is not an object"),
        };

        foreach (var entry in layout.Entries)
        {
            var items = hooks[entry.Event] switch
            {
                null => (JsonArray)(hooks[entry.Event] = new JsonArray()),
                JsonArray existing => existing,
                _ => throw new InvalidOperationException($"\"hooks.{entry.Event}\" is not an array"),
            };

            if (!layout.Grouped)
            {
                MergeFlat(items, Handler(entry, owner, launcher, layout), entry.Subcommand);
                continue;
            }

            var replaced = false;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject group || group["hooks"] is not JsonArray handlers)
                    continue;

                var ours = handlers.Where(h => IsOurs(h, entry.Subcommand)).ToList();
                if (ours.Count == 0)
                    continue;

                if (!replaced && ours.Count == handlers.Count)
                {
                    // A group holding only our handler: replace it in place, so
                    // a re-run leaves the file exactly as it was.
                    items[i] = Group(entry, owner, launcher, layout);
                    replaced = true;
                    continue;
                }

                foreach (var handler in ours)
                    handlers.Remove(handler);
                if (handlers.Count == 0)
                {
                    items.RemoveAt(i);
                    i--;
                }
            }

            if (!replaced)
                items.Add(Group(entry, owner, launcher, layout));
        }
    }

    // A flat list: the first OllMem handler is replaced where it stands, any
    // others go, and one is appended if there was none.
    private static void MergeFlat(JsonArray items, JsonObject handler, string subcommand)
    {
        var replaced = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (!IsOurs(items[i], subcommand))
                continue;
            if (!replaced)
            {
                items[i] = handler;
                replaced = true;
                continue;
            }

            items.RemoveAt(i);
            i--;
        }

        if (!replaced)
            items.Add(handler);
    }

    private static JsonObject Group(Entry entry, string owner, string launcher, Layout layout)
    {
        var group = new JsonObject();
        if (entry.Matcher is not null)
            group["matcher"] = entry.Matcher;
        group["hooks"] = new JsonArray(Handler(entry, owner, launcher, layout));
        return group;
    }

    private static JsonObject Handler(Entry entry, string owner, string launcher, Layout layout)
    {
        var command = Command(entry.Subcommand, owner, launcher, layout.Client, layout.Windows);

        var handler = new JsonObject();
        if (layout.Client == HookClient.Gemini)
            handler["name"] = $"ollmem-{entry.Subcommand}";
        handler["type"] = "command";
        handler[layout.CommandKey] = command;
        // Copilot runs "bash" on macOS and Linux and "powershell" on Windows.
        if (layout.Client == HookClient.Copilot && layout.Windows)
            handler["powershell"] = PowerShellCommand(entry.Subcommand, owner, launcher);
        if (!layout.Grouped && entry.Matcher is not null)
            handler["matcher"] = entry.Matcher;
        handler[layout.TimeoutKey] = layout.Milliseconds ? entry.TimeoutSeconds * 1000 : entry.TimeoutSeconds;
        if (layout.Client == HookClient.Gemini)
            handler["description"] = Description(entry.Subcommand);
        return handler;
    }

    /// <summary>The shell command a hook entry runs.</summary>
    internal static string Command(string subcommand, string owner, string launcher, HookClient client, bool windows = false)
    {
        // Claude Code's command carries no --client, so installs made before
        // other agents were supported are still "already installed".
        var command = $"{Quote(launcher, windows)} hook {subcommand}" +
                      (client == HookClient.Claude ? "" : $" --client {client.Name()}") +
                      $" --owner {Quote(owner, windows)}";

        // Copilot denies a tool call whose preToolUse hook exits non-zero, so
        // a launcher that cannot start must not stop the agent.
        if (client == HookClient.Copilot && subcommand == HookCommand.PreToolUse)
            command += " || true";
        return command;
    }

    /// <summary>Copilot's Windows command: PowerShell runs a quoted path only after <c>&amp;</c>.</summary>
    internal static string PowerShellCommand(string subcommand, string owner, string launcher)
    {
        var command = $"& {PowerShellQuote(launcher)} hook {subcommand} --client {HookClient.Copilot.Name()} --owner {PowerShellQuote(owner)}";

        // As with bash's "|| true": a launcher that cannot start must not stop the agent.
        if (subcommand == HookCommand.PreToolUse)
            command += "; exit 0";
        return command;
    }

    private static string PowerShellQuote(string word) => "'" + word.Replace("'", "''") + "'";

    private static string Description(string subcommand) => subcommand switch
    {
        HookCommand.SessionStart => "OllMem: inject the memory briefing",
        HookCommand.PreToolUse => "OllMem: block a call that repeats a known dead end",
        _ => "OllMem: extract and consolidate the session's facts",
    };

    /// <summary>A command hook that runs <c>ollmem… hook &lt;subcommand&gt;</c>.</summary>
    internal static bool IsOurs(JsonNode? handler, string subcommand) =>
        handler is JsonObject h &&
        (h["type"] is null || (h["type"]!.GetValueKind() == JsonValueKind.String && h["type"]!.GetValue<string>() == "command")) &&
        (CommandText(h, "command") ?? CommandText(h, "bash")) is { } command &&
        command.Contains("ollmem", StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(command, $@"\bhook\s+{Regex.Escape(subcommand)}(\s|$)");

    private static string? CommandText(JsonObject h, string key) =>
        h[key]?.GetValueKind() == JsonValueKind.String ? h[key]!.GetValue<string>() : null;

    [GeneratedRegex(@"^[A-Za-z0-9_./@:=+,%-]+$")]
    private static partial Regex ShellSafe();

    /// <summary>
    /// Quote a shell word unless it is plainly safe: single quotes for a POSIX shell,
    /// double quotes on Windows, where agents may run hooks through cmd, which has no
    /// single quotes (bash keeps a backslash before a letter inside double quotes).
    /// </summary>
    internal static string Quote(string word, bool windows = false) =>
        word.Length > 0 && ShellSafe().IsMatch(word) ? word
        : windows ? "\"" + word.Replace("\"", "") + "\""
        : "'" + word.Replace("'", "'\\''") + "'";
}
