using System.Text.Json;
using System.Text.Json.Nodes;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Hooks;

namespace OllMem.Core.Tests;

/// <summary>
/// The hooks for Cursor, the GitHub Copilot CLI and the Gemini CLI, driven
/// with the event shapes those agents send (taken from their documentation
/// and, for Cursor and Copilot, real event logs), and install-hooks for each.
/// </summary>
public sealed class MultiClientHookTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ollmem-clients-{Guid.NewGuid():N}");
    private string Home => Path.Combine(_dir, "home");
    private string Work => Path.Combine(_dir, "work");
    private static readonly Namespace Agent = new("owner1", MemoryScope.Agent, "claude-code");
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero));

    public MultiClientHookTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Work);
    }

    private async Task<(int Exit, string Out, string Err)> HookAsync(IMemoryEngine engine, string stdin, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await new HookCommand(engine, new StringReader(stdin), output, error, Home).RunAsync(args);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<(int Exit, string Out)> InstallAsync(params string[] args)
    {
        var output = new StringWriter();
        var exit = await new InstallHooksCommand(output, Home, Work, _clock).RunAsync(args);
        return (exit, output.ToString());
    }

    private static string Event(object value) => JsonSerializer.Serialize(value);
    private static JsonObject Load(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static async Task<IMemoryEngine> EngineWithDeadEndAsync()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl", "debian-slim");
        return engine;
    }

    // ---- hook replies -------------------------------------------------------

    [Fact]
    public async Task Cursor_gets_flat_replies_and_always_an_answer_from_pre_tool_use()
    {
        var engine = await EngineWithDeadEndAsync();

        var start = await HookAsync(engine, Event(new { hook_event_name = "sessionStart", session_id = "c1", workspace_roots = new[] { Work } }),
            "session-start", "--client", "cursor", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(start.Out))
        {
            var context = reply.RootElement.GetProperty("additional_context").GetString();
            Assert.Contains("owner 'owner1'", context);
            Assert.Contains("is scope 'agent', scopeId 'cursor'", context);
        }

        var deny = await HookAsync(engine, Event(new
        {
            hook_event_name = "preToolUse", tool_name = "Shell", cursor_version = "2.1",
            tool_input = new { command = "docker run alpine pip install onnxruntime", working_directory = Work },
        }), "pre-tool-use", "--client", "cursor", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(deny.Out))
        {
            Assert.Equal("deny", reply.RootElement.GetProperty("permission").GetString());
            Assert.Contains("What worked instead: debian-slim.", reply.RootElement.GetProperty("agent_message").GetString());
            Assert.Contains("onnxruntime on alpine", reply.RootElement.GetProperty("user_message").GetString());
        }

        // Cursor reads silence from a permission hook as a block: "{}" means no decision.
        var unrelated = await HookAsync(engine, Event(new { tool_name = "Shell", tool_input = new { command = "ls" } }),
            "pre-tool-use", "--client", "cursor", "--owner", "owner1");
        Assert.Equal("{}", unrelated.Out.Trim());

        var weak = await HookAsync(engine, Event(new { tool_name = "Write", tool_input = new { file_path = "/r/Dockerfile", content = "FROM alpine" } }),
            "pre-tool-use", "--client", "cursor", "--owner", "owner1");
        Assert.Equal("{}", weak.Out.Trim());

        var broken = await HookAsync(engine, "not json", "pre-tool-use", "--client", "cursor", "--owner", "owner1");
        Assert.Equal((0, "{}"), (broken.Exit, broken.Out.Trim()));
        Assert.Equal("{}", HookCommand.NoDecisionReply(["pre-tool-use", "--client", "cursor"]));
        Assert.Null(HookCommand.NoDecisionReply(["pre-tool-use", "--client", "copilot"]));
        Assert.Null(HookCommand.NoDecisionReply(["session-start", "--client", "cursor"]));
    }

    [Fact]
    public async Task Copilot_parses_string_and_batched_tool_args_and_judges_edits_by_their_new_text()
    {
        var engine = await EngineWithDeadEndAsync();

        var start = await HookAsync(engine, Event(new { sessionId = "s1", cwd = Work, source = "new", timestamp = 1 }),
            "session-start", "--client", "copilot", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(start.Out))
            Assert.Contains("owner 'owner1'", reply.RootElement.GetProperty("additionalContext").GetString());

        var stringArgs = await HookAsync(engine, Event(new
        {
            sessionId = "s1", cwd = Work, toolName = "bash",
            toolArgs = JsonSerializer.Serialize(new { command = "apk add onnxruntime # alpine", description = "x" }),
        }), "pre-tool-use", "--client", "copilot", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(stringArgs.Out))
        {
            Assert.Equal("deny", reply.RootElement.GetProperty("permissionDecision").GetString());
            Assert.Contains("SIGILL on musl", reply.RootElement.GetProperty("permissionDecisionReason").GetString());
        }

        var batched = await HookAsync(engine, Event(new
        {
            sessionId = "s1", cwd = Work,
            toolCalls = new object[]
            {
                new { id = "1", name = "view", args = new { path = "/onnxruntime/alpine" } },
                new { id = "2", name = "create", args = new { path = "/r/Dockerfile", file_text = "FROM alpine\nRUN pip install onnxruntime" } },
            },
        }), "pre-tool-use", "--client", "copilot", "--owner", "owner1");
        Assert.Contains("\"deny\"", batched.Out);

        var removing = await HookAsync(engine, Event(new
        {
            toolName = "edit", toolArgs = new { path = "/r/Dockerfile", old_str = "FROM alpine\nRUN pip install onnxruntime", new_str = "FROM debian:bookworm-slim" },
        }), "pre-tool-use", "--client", "copilot", "--owner", "owner1");
        Assert.Equal("", removing.Out);

        // A weak match has nowhere to go in Copilot: no context field for preToolUse.
        var weak = await HookAsync(engine, Event(new { toolName = "create", toolArgs = new { path = "/r/Dockerfile", file_text = "FROM alpine" } }),
            "pre-tool-use", "--client", "copilot", "--owner", "owner1");
        Assert.Equal("", weak.Out);
    }

    [Fact]
    public async Task Gemini_blocks_with_a_decision_and_injects_context_like_claude()
    {
        var engine = await EngineWithDeadEndAsync();

        var start = await HookAsync(engine, Event(new { session_id = "g1", hook_event_name = "SessionStart", source = "startup", cwd = Work }),
            "session-start", "--client", "gemini", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(start.Out))
        {
            var specific = reply.RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("SessionStart", specific.GetProperty("hookEventName").GetString());
            Assert.Contains("owner 'owner1'", specific.GetProperty("additionalContext").GetString());
        }

        var deny = await HookAsync(engine, Event(new
        {
            hook_event_name = "BeforeTool", tool_name = "run_shell_command", cwd = Work,
            tool_input = new { command = "docker run alpine pip install onnxruntime", description = "try" },
        }), "pre-tool-use", "--client", "gemini", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(deny.Out))
        {
            Assert.Equal("deny", reply.RootElement.GetProperty("decision").GetString());
            Assert.Contains("debian-slim", reply.RootElement.GetProperty("reason").GetString());
        }

        var replacing = await HookAsync(engine, Event(new
        {
            tool_name = "replace", tool_input = new { file_path = "/r/Dockerfile", old_string = "FROM alpine # onnxruntime", new_string = "FROM debian" },
        }), "pre-tool-use", "--client", "gemini", "--owner", "owner1");
        Assert.Equal("", replacing.Out);
    }

    [Fact]
    public async Task The_claude_hook_run_by_cursor_speaks_cursor_and_steps_aside_for_native_cursor_hooks()
    {
        var engine = await EngineWithDeadEndAsync();
        var cursorEvent = Event(new
        {
            cursor_version = "2.1", tool_name = "Shell", workspace_roots = new[] { Work },
            tool_input = new { command = "apk add onnxruntime # alpine" },
        });

        // Imported from ~/.claude/settings.json, no native Cursor hooks: answer as Cursor.
        var imported = await HookAsync(engine, cursorEvent, "pre-tool-use", "--owner", "owner1");
        using (var reply = JsonDocument.Parse(imported.Out))
            Assert.Equal("deny", reply.RootElement.GetProperty("permission").GetString());

        // With OllMem's own Cursor hooks installed, the imported copy does nothing.
        Assert.Equal(0, (await InstallAsync("--client", "cursor", "--owner", "owner1")).Exit);
        var skipped = await HookAsync(engine, cursorEvent, "pre-tool-use", "--owner", "owner1");
        Assert.Equal("{}", skipped.Out.Trim());
        Assert.Contains("skipping the Claude Code copy", skipped.Err);

        var native = await HookAsync(engine, cursorEvent, "pre-tool-use", "--client", "cursor", "--owner", "owner1");
        Assert.Contains("\"deny\"", native.Out);
    }

    [Fact]
    public async Task Copilot_session_end_reads_the_event_log_named_by_the_session_id()
    {
        var (engine, _, _) = EngineFactory.Create();
        var log = Path.Combine(Home, ".copilot", "session-state", "sess-7", "events.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllLinesAsync(log,
        [
            Event(new { type = "session.start", data = new { sessionId = "sess-7" } }),
            Event(new { type = "user.message", data = new { content = "I use Rider for C# work", parentAgentTaskId = (string?)null } }),
            Event(new { type = "user.message", data = new { content = "I like emacs", parentAgentTaskId = "task-1" } }),
            Event(new { type = "assistant.message", data = new { content = "I like vim" } }),
        ]);

        var (exit, _, stderr) = await HookAsync(engine,
            Event(new { sessionId = "sess-7", reason = "complete", cwd = Work, timestamp = 1 }),
            "session-end", "--client", "copilot", "--owner", "owner1", "--project", "ollmem");

        Assert.Equal(0, exit);
        Assert.Contains("extracted 1 fact(s)", stderr);
        var fact = Assert.Single((await engine.ListAsync(new Namespace("owner1", MemoryScope.Agent, "copilot-cli"))).Items);
        Assert.Equal("User uses Rider for C# work", fact.Statement);

        // A session id that could climb out of the session-state folder is not used.
        var (_, _, evil) = await HookAsync(engine, Event(new { sessionId = "../../etc" }),
            "session-end", "--client", "copilot", "--owner", "owner1");
        Assert.DoesNotContain("extracted", evil);
    }

    [Fact]
    public async Task Transcript_reader_understands_cursor_copilot_and_gemini_files()
    {
        var cursor = Path.Combine(_dir, "cursor.jsonl");
        await File.WriteAllLinesAsync(cursor,
        [
            Event(new { role = "user", message = new { content = new[] { new { type = "text", text = "<user_query>\nUse pnpm here\n</user_query>" } } } }),
            Event(new { role = "assistant", message = new { content = new[] { new { type = "text", text = "Sure" } } } }),
        ]);
        Assert.Equal("User: Use pnpm here", await SessionTranscript.ReadUserTextAsync(cursor));

        var gemini = Path.Combine(_dir, "gemini.json");
        await File.WriteAllTextAsync(gemini, JsonSerializer.Serialize(new
        {
            sessionId = "g",
            messages = new object[]
            {
                new { type = "user", content = "Deploys go through ArgoCD" },
                new { type = "gemini", content = "Noted" },
                new { role = "user", parts = new object[] { new { text = "Never force-push" }, new { functionResponse = new { } } } },
            },
        }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.Equal("User: Deploys go through ArgoCD\nUser: Never force-push", await SessionTranscript.ReadUserTextAsync(gemini));

        var minified = Path.Combine(_dir, "gemini-min.json");
        await File.WriteAllTextAsync(minified, JsonSerializer.Serialize(new { messages = new[] { new { type = "user", content = "One line" } } }));
        Assert.Equal("User: One line", await SessionTranscript.ReadUserTextAsync(minified));
    }

    [Fact]
    public void Tool_text_covers_every_agents_tools_and_skips_replaced_text()
    {
        using var patch = JsonDocument.Parse(JsonSerializer.Serialize(
            "*** Begin Patch\n*** Update File: Dockerfile\n-FROM alpine\n+FROM debian\n*** End Patch"));
        Assert.Equal("*** Begin Patch\n*** Update File: Dockerfile\nFROM debian\n*** End Patch",
            HookCommand.ToolText("apply_patch", patch.RootElement));

        using var write = JsonDocument.Parse("""{"file_path":"/a","content":"x"}""");
        Assert.Equal("/a\nx", HookCommand.ToolText("write_file", write.RootElement));
        Assert.Null(HookCommand.ToolText("read_file", write.RootElement));
        Assert.Null(HookCommand.ToolText("view", write.RootElement));
    }

    // ---- install-hooks ------------------------------------------------------

    [Fact]
    public async Task Cursor_install_keeps_other_hooks_and_the_version_and_is_idempotent()
    {
        var path = Path.Combine(Home, ".cursor", "hooks.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            { "hooks": { "preToolUse": [ { "command": "/bin/sh orca.sh", "timeout": 10 } ],
                         "stop": [ { "command": "/bin/sh orca.sh" } ] }, "version": 1 }
            """);

        var (exit, output) = await InstallAsync("--client", "cursor", "--owner", "me", "--command", "/x/ollmem-mcp");
        Assert.Equal(0, exit);
        Assert.Contains("for Cursor", output);

        var root = Load(path);
        Assert.Equal(1, root["version"]!.GetValue<int>());
        var pre = root["hooks"]!["preToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count);
        Assert.Equal("/bin/sh orca.sh", pre[0]!["command"]!.GetValue<string>());
        Assert.Equal("/x/ollmem-mcp hook pre-tool-use --client cursor --owner me", pre[1]!["command"]!.GetValue<string>());
        Assert.Equal("Shell|Write|Edit|MultiEdit|StrReplace", pre[1]!["matcher"]!.GetValue<string>());
        Assert.Equal(60, root["hooks"]!["sessionEnd"]![0]!["timeout"]!.GetValue<int>());

        var text = await File.ReadAllTextAsync(path);
        Assert.Contains("already installed", (await InstallAsync("--client", "cursor", "--owner", "me", "--command", "/x/ollmem-mcp")).Out);
        Assert.Equal(text, await File.ReadAllTextAsync(path));

        await InstallAsync("--client", "cursor", "--remove");
        var after = Load(path);
        Assert.Equal("/bin/sh orca.sh", Assert.Single(after["hooks"]!["preToolUse"]!.AsArray())!["command"]!.GetValue<string>());
        Assert.Null(after["hooks"]!["sessionStart"]);
    }

    [Fact]
    public async Task Copilot_install_writes_its_own_file_and_remove_deletes_it()
    {
        var path = Path.Combine(Home, ".copilot", "hooks", "ollmem.json");

        var (exit, _) = await InstallAsync("--client", "copilot", "--owner", "me");
        Assert.Equal(0, exit);
        var root = Load(path);
        Assert.Equal("version", root.First().Key);
        var pre = Assert.Single(root["hooks"]!["preToolUse"]!.AsArray())!.AsObject();
        Assert.Equal("ollmem-mcp hook pre-tool-use --client copilot --owner me || true", pre["bash"]!.GetValue<string>());
        Assert.Equal(10, pre["timeoutSec"]!.GetValue<int>());
        Assert.Null(pre["matcher"]);
        Assert.Equal("ollmem-mcp hook session-start --client copilot --owner me",
            root["hooks"]!["sessionStart"]![0]!["bash"]!.GetValue<string>());

        var (removed, output) = await InstallAsync("--client", "copilot", "--remove");
        Assert.Equal(0, removed);
        Assert.Contains("deleted", output);
        Assert.False(File.Exists(path));

        var (project, _) = await InstallAsync("--client", "copilot", "--owner", "me", "--project");
        Assert.Equal(0, project);
        Assert.True(File.Exists(Path.Combine(Work, ".github", "hooks", "ollmem.json")));
    }

    [Fact]
    public async Task Gemini_install_uses_groups_milliseconds_and_named_hooks()
    {
        var path = Path.Combine(Home, ".gemini", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{ "mcpServers": { "ollmem": { "command": "/x/ollmem-mcp" } } }""");

        Assert.Equal(0, (await InstallAsync("--client", "gemini", "--owner", "me")).Exit);

        var root = Load(path);
        Assert.NotNull(root["mcpServers"]!["ollmem"]);
        Assert.Null(root["version"]);
        var before = Assert.Single(root["hooks"]!["BeforeTool"]!.AsArray())!.AsObject();
        Assert.Equal("run_shell_command|write_file|replace", before["matcher"]!.GetValue<string>());
        var handler = Assert.Single(before["hooks"]!.AsArray())!.AsObject();
        Assert.Equal("ollmem-pre-tool-use", handler["name"]!.GetValue<string>());
        Assert.Equal(10_000, handler["timeout"]!.GetValue<int>());
        Assert.Equal("ollmem-mcp hook pre-tool-use --client gemini --owner me", handler["command"]!.GetValue<string>());
        Assert.Equal(60_000, root["hooks"]!["SessionEnd"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>());

        await InstallAsync("--client", "gemini", "--remove");
        var after = Load(path);
        Assert.Null(after["hooks"]);
        Assert.NotNull(after["mcpServers"]);
    }

    [Fact]
    public async Task An_unknown_client_is_refused_and_installs_for_one_agent_leave_the_others_alone()
    {
        var (exit, output) = await InstallAsync("--client", "vim", "--owner", "me");
        Assert.Equal(2, exit);
        Assert.Contains("unknown client 'vim'", output);

        await InstallAsync("--owner", "me");
        await InstallAsync("--client", "cursor", "--owner", "me");
        await InstallAsync("--client", "cursor", "--remove");

        var claude = Load(Path.Combine(Home, ".claude", "settings.json"));
        Assert.Equal("ollmem-mcp hook session-start --owner me",
            claude["hooks"]!["SessionStart"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
