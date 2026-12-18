using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Hooks;

namespace OllMem.Core.Tests;

/// <summary>
/// The Claude Code hook commands, driven the way Claude Code drives them: a
/// JSON event on stdin, a JSON reply (or nothing) on stdout.
/// </summary>
public sealed class HookCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ollmem-hook-{Guid.NewGuid():N}");
    private static readonly Namespace Agent = new("owner1", MemoryScope.Agent, "claude-code");

    public HookCommandTests() => Directory.CreateDirectory(_dir);

    private static async Task<(int Exit, string Out, string Err)> RunAsync(
        IMemoryEngine engine, string stdin, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await new HookCommand(engine, new StringReader(stdin), output, error).RunAsync(args);
        return (exit, output.ToString(), error.ToString());
    }

    private static string Event(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task Session_start_injects_the_briefing_as_additional_context()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl", "debian-slim",
            labels: new WriteLabels("ollmem"));

        var (exit, stdout, _) = await RunAsync(engine,
            Event(new { session_id = "s1", hook_event_name = "SessionStart", source = "startup", cwd = _dir }),
            "session-start", "--owner", "owner1", "--project", "ollmem");

        Assert.Equal(0, exit);
        using var reply = JsonDocument.Parse(stdout);
        var specific = reply.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("SessionStart", specific.GetProperty("hookEventName").GetString());
        var context = specific.GetProperty("additionalContext").GetString()!;
        Assert.Contains("owner 'owner1'", context);
        Assert.Contains("project 'ollmem'", context);
        Assert.Contains("is scope 'user', scopeId 'owner1'", context);
        Assert.Contains("is scope 'agent', scopeId 'claude-code'", context);
        Assert.Contains("onnxruntime on alpine: SIGILL on musl Instead: debian-slim", context);
        Assert.True(context.Length <= HookCommand.MaxContextChars + 100);
    }

    [Fact]
    public async Task Pre_tool_use_denies_a_bash_call_that_repeats_a_dead_end()
    {
        var (engine, _, _) = EngineFactory.Create();
        var dead = await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl", "debian-slim");

        var (exit, stdout, _) = await RunAsync(engine, Event(new
        {
            hook_event_name = "PreToolUse", tool_name = "Bash", cwd = _dir,
            tool_input = new { command = "docker run alpine:3.20 pip install onnxruntime", description = "Try it" },
        }), "pre-tool-use", "--owner", "owner1");

        Assert.Equal(0, exit);
        using var reply = JsonDocument.Parse(stdout);
        var specific = reply.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", specific.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", specific.GetProperty("permissionDecision").GetString());
        var reason = specific.GetProperty("permissionDecisionReason").GetString()!;
        Assert.Contains("'onnxruntime on alpine' was abandoned because SIGILL on musl.", reason);
        Assert.Contains("What worked instead: debian-slim.", reason);
        Assert.Contains(dead.Node.Id.ToString(), reason);
    }

    [Fact]
    public async Task Pre_tool_use_only_warns_on_a_weak_match_and_never_allows()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");

        var (_, stdout, _) = await RunAsync(engine, Event(new
        {
            tool_name = "Write", tool_input = new { file_path = "/repo/Dockerfile", content = "FROM alpine:3.20" },
        }), "pre-tool-use", "--owner", "owner1");

        using var reply = JsonDocument.Parse(stdout);
        var specific = reply.RootElement.GetProperty("hookSpecificOutput");
        Assert.False(specific.TryGetProperty("permissionDecision", out _));
        Assert.Contains("may touch a known dead end", specific.GetProperty("additionalContext").GetString());
    }

    [Fact]
    public async Task Pre_tool_use_is_silent_for_unrelated_calls_and_other_tools()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");

        var unrelated = await RunAsync(engine, Event(new { tool_name = "Bash", tool_input = new { command = "ls -la" } }),
            "pre-tool-use", "--owner", "owner1");
        var read = await RunAsync(engine, Event(new
        {
            tool_name = "Read", tool_input = new { file_path = "/onnxruntime/alpine/notes.md" },
        }), "pre-tool-use", "--owner", "owner1");

        Assert.Equal((0, ""), (unrelated.Exit, unrelated.Out));
        Assert.Equal((0, ""), (read.Exit, read.Out));
    }

    [Fact]
    public async Task An_edit_is_judged_by_its_new_text_so_removing_a_dead_approach_is_allowed()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");

        var removing = await RunAsync(engine, Event(new
        {
            tool_name = "Edit",
            tool_input = new { file_path = "/repo/Dockerfile", old_string = "FROM alpine\nRUN pip install onnxruntime", new_string = "FROM debian:bookworm-slim" },
        }), "pre-tool-use", "--owner", "owner1");
        Assert.Equal("", removing.Out);

        var adding = await RunAsync(engine, Event(new
        {
            tool_name = "Edit",
            tool_input = new { file_path = "/repo/Dockerfile", old_string = "FROM debian", new_string = "FROM alpine\nRUN pip install onnxruntime" },
        }), "pre-tool-use", "--owner", "owner1");
        Assert.Contains("\"deny\"", adding.Out);
    }

    [Fact]
    public async Task Pre_tool_use_uses_the_repository_of_the_cwd_as_the_project()
    {
        var repo = Path.Combine(_dir, "OllMem");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(Path.Combine(repo, "src"));

        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL", labels: new WriteLabels("goliath"));

        var elsewhere = await RunAsync(engine, Event(new
        {
            tool_name = "Bash", cwd = Path.Combine(repo, "src"), tool_input = new { command = "apk add onnxruntime # alpine" },
        }), "pre-tool-use", "--owner", "owner1");
        Assert.Equal("", elsewhere.Out);

        var there = await RunAsync(engine, Event(new
        {
            tool_name = "Bash", cwd = Path.Combine(repo, "src"), tool_input = new { command = "apk add onnxruntime # alpine" },
        }), "pre-tool-use", "--owner", "owner1", "--project", "goliath");
        Assert.Contains("\"deny\"", there.Out);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("[1, 2, 3]")]
    public async Task Bad_input_fails_open(string stdin)
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");

        var (exit, stdout, _) = await RunAsync(engine, stdin, "pre-tool-use", "--owner", "owner1");

        Assert.Equal(0, exit);
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task An_engine_failure_fails_open_and_an_unknown_event_never_exits_2()
    {
        var failing = new ThrowingEngine();
        var (exit, stdout, stderr) = await RunAsync(failing,
            Event(new { tool_name = "Bash", tool_input = new { command = "apk add onnxruntime alpine" } }),
            "pre-tool-use", "--owner", "owner1");
        Assert.Equal(0, exit);
        Assert.Equal("", stdout);
        Assert.Contains("boom", stderr);

        var (unknownExit, unknownOut, _) = await RunAsync(failing, "{}", "pre-compact");
        Assert.Equal(1, unknownExit);
        Assert.Equal("", unknownOut);
    }

    [Fact]
    public async Task Session_end_extracts_the_transcript_into_a_session_and_consolidates_it()
    {
        var (engine, _, _) = EngineFactory.Create();
        var transcript = Path.Combine(_dir, "session.jsonl");
        await File.WriteAllLinesAsync(transcript,
        [
            Event(new { type = "user", message = new { role = "user", content = "I use Rider for C# work" } }),
            Event(new { type = "assistant", message = new { role = "assistant", content = new[] { new { type = "text", text = "I like vim" } } } }),
            Event(new { type = "user", message = new { role = "user", content = new[] { new { type = "tool_result", content = "I like emacs" } } } }),
        ]);

        var (exit, stdout, stderr) = await RunAsync(engine,
            Event(new { session_id = "sess-42", transcript_path = transcript, hook_event_name = "SessionEnd", reason = "other" }),
            "session-end", "--owner", "owner1", "--project", "ollmem");

        Assert.Equal(0, exit);
        Assert.Equal("", stdout);
        Assert.Contains("extracted 1 fact(s)", stderr);

        var promoted = await engine.ListAsync(Agent);
        var fact = Assert.Single(promoted.Items);
        Assert.Equal("User uses Rider for C# work", fact.Statement);
        Assert.Equal("ollmem", fact.Project);
        Assert.Equal(MemoryProvenance.Consolidated, fact.Provenance);

        var session = await engine.ListAsync(new Namespace("owner1", MemoryScope.Session, "sess-42"));
        Assert.All(session.Items, n => Assert.Equal(MemoryStatus.Consolidated, n.Status));
    }

    [Fact]
    public async Task Session_end_without_a_transcript_does_nothing()
    {
        var (engine, _, _) = EngineFactory.Create();
        var (exit, stdout, _) = await RunAsync(engine,
            Event(new { session_id = "s", transcript_path = Path.Combine(_dir, "missing.jsonl") }),
            "session-end", "--owner", "owner1");

        Assert.Equal((0, ""), (exit, stdout));
        Assert.Empty((await engine.ListAsync(Agent)).Items);
    }

    [Fact]
    public async Task Transcript_reader_keeps_only_what_the_user_said()
    {
        var path = Path.Combine(_dir, "t.jsonl");
        await File.WriteAllLinesAsync(path,
        [
            Event(new { type = "user", message = new { content = "First line\n\nSecond line<system-reminder>injected</system-reminder>" } }),
            Event(new { type = "user", isMeta = true, message = new { content = "meta text" } }),
            Event(new { type = "user", isSidechain = true, message = new { content = "subagent prompt" } }),
            Event(new { type = "user", message = new { content = "<command-name>/clear</command-name>" } }),
            Event(new { type = "user", message = new { content = new object[] { new { type = "text", text = "Block text" }, new { type = "image" } } } }),
            Event(new { type = "assistant", message = new { content = "assistant text" } }),
            Event(new { type = "attachment" }),
            "{ broken json",
        ]);

        var text = await SessionTranscript.ReadUserTextAsync(path);
        Assert.Equal("User: First line\nUser: Second line\nUser: Block text", text);

        // A budget keeps the end of the session.
        Assert.Equal("User: Block text", await SessionTranscript.ReadUserTextAsync(path, maxChars: 20));
    }

    [Fact]
    public void Project_resolver_names_the_repository_and_a_worktree_after_its_main_repository()
    {
        var main = Path.Combine(_dir, "Weave.Pam");
        Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "wt1"));
        Directory.CreateDirectory(Path.Combine(main, "src", "deep"));
        Assert.Equal("weave.pam", ProjectResolver.FromDirectory(Path.Combine(main, "src", "deep")));

        var worktree = Path.Combine(_dir, "claude-wt-abc123");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(main, ".git", "worktrees", "wt1")}\n");
        Assert.Equal("weave.pam", ProjectResolver.FromDirectory(worktree));

        var plain = Path.Combine(_dir, "not-a-repo");
        Directory.CreateDirectory(plain);
        Assert.Null(ProjectResolver.FromDirectory(plain));
        Assert.Null(ProjectResolver.FromDirectory(null));
    }

    [Fact]
    public void Tool_text_scans_the_parts_of_each_tool_that_carry_the_approach()
    {
        using var bash = JsonDocument.Parse("""{"command":"make build","description":"Build it","timeout":5}""");
        Assert.Equal("make build\nBuild it", HookCommand.ToolText("Bash", bash.RootElement));

        using var write = JsonDocument.Parse("""{"file_path":"/a/b.txt","content":"hello"}""");
        Assert.Equal("/a/b.txt\nhello", HookCommand.ToolText("Write", write.RootElement));

        using var multi = JsonDocument.Parse("""{"file_path":"/a","edits":[{"old_string":"x","new_string":"one"},{"new_string":"two"}]}""");
        Assert.Equal("/a\none\ntwo", HookCommand.ToolText("MultiEdit", multi.RootElement));

        Assert.Null(HookCommand.ToolText("Glob", bash.RootElement));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>An engine whose every call fails, to prove the hooks fail open.</summary>
    private sealed class ThrowingEngine : IMemoryEngine
    {
        private static T Boom<T>() => throw new InvalidOperationException("boom");

        public ValueTask<IReadOnlyList<DeadEndMatch>> CheckAbandonedAsync(string owner, string text, string? project = null, int limit = 5, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<DeadEndMatch>>>();
        public ValueTask<Briefing> BriefingAsync(string owner, string? project = null, BriefingOptions? options = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<Briefing>>();
        public ValueTask<RememberResult> RememberAsync(Namespace ns, string statement, GraphEdge? edge = null, WriteLabels? labels = null, TruthWindow? truth = null, CancellationToken ct = default) => Boom<ValueTask<RememberResult>>();
        public ValueTask<ProjectProfileResult> SetProjectAsync(Namespace ns, string name, IReadOnlyList<string> domains, string? stack = null, CancellationToken ct = default) => Boom<ValueTask<ProjectProfileResult>>();
        public ValueTask<IReadOnlyList<ProjectProfile>> ListProjectsAsync(string owner, string? domain = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<ProjectProfile>>>();
        public ValueTask<OllMem.Core.Skills.SkillDraft> CompileSkillAsync(string owner, string domain, OllMem.Core.Skills.SkillOptions? options = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<OllMem.Core.Skills.SkillDraft>>();
        public ValueTask<MemoryNode?> BlessAsync(Guid id, bool blessed = true, CancellationToken ct = default) => Boom<ValueTask<MemoryNode?>>();
        public ValueTask<IReadOnlyList<RememberResult>> ExtractAndStoreAsync(Namespace ns, string transcript, WriteLabels? labels = null, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<RememberResult>>>();
        public ValueTask<IReadOnlyList<ScoredMemory>> RecallAsync(Namespace ns, string query, int topK = 5, DateTimeOffset? asOf = null, double? minSimilarity = null, RecallFilter? filter = null, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<ScoredMemory>>>();
        public ValueTask<MemoryDetail?> GetAsync(string owner, Guid id, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<MemoryDetail?>>();
        public ValueTask<OllMem.Core.Portability.MemoryBundle> ExportAsync(IReadOnlyCollection<string>? owners = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<OllMem.Core.Portability.MemoryBundle>>();
        public ValueTask<OllMem.Core.Portability.ImportResult> ImportAsync(OllMem.Core.Portability.MemoryBundle bundle, OllMem.Core.Portability.ImportOptions? options = null, CancellationToken ct = default) => Boom<ValueTask<OllMem.Core.Portability.ImportResult>>();
        public ValueTask<OllMem.Core.Portability.ReembedResult> ReembedAsync(bool all = false, bool dryRun = false, IProgress<int>? progress = null, CancellationToken ct = default) => Boom<ValueTask<OllMem.Core.Portability.ReembedResult>>();
        public ValueTask<DocumentResult> RememberDocumentAsync(Namespace ns, string title, string text, OllMem.Core.Documents.DocumentOptions? options = null, WriteLabels? labels = null, CancellationToken ct = default) => Boom<ValueTask<DocumentResult>>();
        public ValueTask<RecallExplanation?> WhyAsync(string owner, Guid id, string? query = null, int limit = 10, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<RecallExplanation?>>();
        public ValueTask<MemoryPage> ListAsync(Namespace ns, MemoryStatus? status = null, int offset = 0, int limit = 50, MemoryTrust? trust = null, string? project = null, CancellationToken ct = default) => Boom<ValueTask<MemoryPage>>();
        public ValueTask<IReadOnlyList<NamespaceStats>> StatsAsync(string owner, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<NamespaceStats>>>();
        public ValueTask<LifecycleResult?> DeprioritiseAsync(string owner, Guid id, string reason, IReadOnlyList<string>? reinstateHints = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<LifecycleResult?>>();
        public ValueTask<LifecycleResult?> ArchiveAsync(string owner, Guid id, string? reason = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<LifecycleResult?>>();
        public ValueTask<LifecycleResult?> ReinstateAsync(string owner, Guid id, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<LifecycleResult?>>();
        public ValueTask<ForgetResult?> ForgetAsync(string owner, Guid id, bool includeHistory = false, bool dryRun = false, string? reason = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<ForgetResult?>>();
        public ValueTask<MemoryNode?> RetagAsync(string owner, Guid id, IReadOnlyList<string>? tags = null, IReadOnlyList<string>? add = null, IReadOnlyList<string>? remove = null, string? project = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<MemoryNode?>>();
        public ValueTask<RememberResult> LogAbandonedAsync(Namespace ns, string approach, string reason, string? insteadUse = null, int? effort = null, WriteLabels? labels = null, CancellationToken ct = default) => Boom<ValueTask<RememberResult>>();
        public ValueTask<RememberResult> RecordOutcomeAsync(Namespace ns, string task, ExperienceOutcome outcome, int? effort = null, string? summary = null, string? lesson = null, WriteLabels? labels = null, CancellationToken ct = default) => Boom<ValueTask<RememberResult>>();
        public ValueTask<TopicSuppression> SuppressTopicAsync(string owner, string topic, string? reason = null, CancellationToken ct = default) => Boom<ValueTask<TopicSuppression>>();
        public ValueTask<bool> UnsuppressTopicAsync(string owner, string topic, CancellationToken ct = default) => Boom<ValueTask<bool>>();
        public ValueTask<IReadOnlyList<TopicSuppression>> ListSuppressionsAsync(string owner, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<TopicSuppression>>>();
        public ValueTask<IReadOnlyList<DuplicateCluster>> FindDuplicatesAsync(Namespace ns, double threshold = 0.92, int limit = 50, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<DuplicateCluster>>>();
        public ValueTask<MaintenanceReport> RunMaintenanceAsync(string? owner = null, MaintenanceOptions? options = null, CancellationToken ct = default) => Boom<ValueTask<MaintenanceReport>>();
        public ValueTask<LifecycleResult?> EndValidityAsync(string owner, Guid id, DateTimeOffset? at = null, string? reason = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<LifecycleResult?>>();
        public ValueTask<IReadOnlyList<MemoryConflict>> ListConflictsAsync(string owner, ConflictState? state = ConflictState.Pending, int limit = 50, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<MemoryConflict>>>();
        public ValueTask<ConflictResolutionResult?> ResolveConflictAsync(string owner, Guid idA, Guid idB, ConflictResolution resolution, string? reason = null, bool includeLinkedOwners = true, CancellationToken ct = default) => Boom<ValueTask<ConflictResolutionResult?>>();
        public ValueTask<IReadOnlyList<MemoryNode>> ListByTrustAsync(MemoryTrust trust, string? owner = null, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<MemoryNode>>>();
        public ValueTask<MemoryNode?> ConfirmAsync(Guid id, CancellationToken ct = default) => Boom<ValueTask<MemoryNode?>>();
        public ValueTask<MemoryNode?> RejectAsync(Guid id, string reason, CancellationToken ct = default) => Boom<ValueTask<MemoryNode?>>();
        public ValueTask<MemoryNode?> RestoreAsync(Guid id, CancellationToken ct = default) => Boom<ValueTask<MemoryNode?>>();
        public ValueTask<IReadOnlyList<GraphEdge>> NeighborsAsync(Namespace ns, string subject, string? predicate = null, DateTimeOffset? asOf = null, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<GraphEdge>>>();
        public ValueTask<IReadOnlyList<MemoryHistoryEntry>> HistoryAsync(Namespace ns, string subject, string? predicate = null, CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<MemoryHistoryEntry>>>();
        public ValueTask<ConsolidateResult> ConsolidateAsync(Namespace source, Namespace target, bool dryRun = false, WriteLabels? labels = null, CancellationToken ct = default) => Boom<ValueTask<ConsolidateResult>>();
        public ValueTask LinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default) => Boom<ValueTask>();
        public ValueTask UnlinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default) => Boom<ValueTask>();
        public ValueTask<IReadOnlySet<string>> GetLinkedOwnersAsync(string owner, CancellationToken ct = default) => Boom<ValueTask<IReadOnlySet<string>>>();
        public ValueTask<IReadOnlyList<OwnerLink>> GetAllOwnerLinksAsync(CancellationToken ct = default) => Boom<ValueTask<IReadOnlyList<OwnerLink>>>();
    }
}
