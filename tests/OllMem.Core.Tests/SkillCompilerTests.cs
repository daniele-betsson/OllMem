using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Engine;
using OllMem.Core.Skills;

namespace OllMem.Core.Tests;

public class SkillCompilerTests
{
    private static readonly Namespace ClaudeCode = EngineFactory.AgentNamespace(agentId: "claude-code");
    private static readonly Namespace Cursor = EngineFactory.AgentNamespace(agentId: "cursor");

    private static async Task<OllMemMemoryEngine> DockerProjectsAsync()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.SetProjectAsync(ClaudeCode, "inference", ["docker", "python"]);
        await engine.SetProjectAsync(ClaudeCode, "gateway", ["docker", "go"]);
        await engine.SetProjectAsync(ClaudeCode, "website", ["typescript"]);
        return engine;
    }

    [Fact]
    public async Task A_dead_end_recorded_twice_becomes_an_avoid_rule_citing_both_memories()
    {
        var engine = await DockerProjectsAsync();
        var a = await engine.LogAbandonedAsync(
            ClaudeCode, "onnxruntime on alpine", "SIGILL on musl", "debian-slim base image", 4, new WriteLabels("inference"));
        var b = await engine.LogAbandonedAsync(
            Cursor, "onnxruntime alpine image", "no musl wheels", null, 2, new WriteLabels("gateway"));

        // Once only, in the domain: waits for another recording.
        await engine.LogAbandonedAsync(ClaudeCode, "buildkit inline cache", "cache never hit", labels: new WriteLabels("gateway"));

        // Twice, but in a project that doesn't declare docker.
        await engine.LogAbandonedAsync(ClaudeCode, "vite proxy websockets", "drops upgrades", labels: new WriteLabels("website"));
        await engine.LogAbandonedAsync(Cursor, "vite proxy websockets", "drops upgrades", labels: new WriteLabels("website"));

        var draft = await engine.CompileSkillAsync("owner1", "Docker");

        Assert.Equal("docker", draft.Domain);
        Assert.Equal("ollmem-docker", draft.Name);
        Assert.Equal(["gateway", "inference"], draft.Projects);
        var rule = Assert.Single(draft.Rules);
        Assert.Equal(SkillRuleKind.Avoid, rule.Kind);
        Assert.Equal("onnxruntime on alpine", rule.Text); // the hardest-won speaks for the rule
        Assert.Equal("SIGILL on musl", rule.Reason);
        Assert.Equal("debian-slim base image", rule.Instead);
        Assert.Equal(2, rule.Support);
        Assert.Equal(4, rule.Effort);
        Assert.Equal([a.Node.Id, b.Node.Id], rule.Sources.Select(s => s.Id));
        Assert.Contains(draft.BelowThreshold, r => r.Text == "buildkit inline cache");
        Assert.Equal(3, draft.EvidenceCount);

        var md = draft.Markdown;
        Assert.StartsWith("---\nname: ollmem-docker\ndescription: Rules for docker work", md, StringComparison.Ordinal);
        Assert.Contains(SkillCompiler.MarkerPrefix + " domain=docker digest=sha256:", md);
        Assert.Contains("## Avoid", md);
        Assert.DoesNotContain("## Prefer", md);
        Assert.Contains("1. **Onnxruntime on alpine**: SIGILL on musl. Instead: Debian-slim base image. *(recorded 2 times; effort 4/5)*", md);
        Assert.Contains($"[{SkillCompiler.ShortId(a.Node.Id)}]", md);
        Assert.Contains($"| `{SkillCompiler.ShortId(b.Node.Id)}` | `{b.Node.Id}` |", md);
        Assert.DoesNotContain("vite", md);
        Assert.DoesNotContain("buildkit", md);
    }

    [Fact]
    public async Task Logging_the_same_dead_end_again_with_a_new_reason_counts_as_a_recurrence()
    {
        var engine = await DockerProjectsAsync();
        await engine.LogAbandonedAsync(ClaudeCode, "docker compose watch", "misses renames", labels: new WriteLabels("gateway"));
        Assert.Empty((await engine.CompileSkillAsync("owner1", "docker")).Rules);

        var again = await engine.LogAbandonedAsync(
            ClaudeCode, "docker compose watch", "misses renames on macOS", labels: new WriteLabels("gateway"));
        Assert.Equal(RememberOutcome.Superseded, again.Outcome);

        var rule = Assert.Single((await engine.CompileSkillAsync("owner1", "docker")).Rules);
        Assert.Equal(2, rule.Support);
        Assert.Equal("misses renames on macOS", rule.Reason);
        Assert.Equal([again.Node.Id], rule.Sources.Select(s => s.Id));
    }

    [Fact]
    public async Task The_same_outcome_recorded_again_later_counts_and_its_newest_lesson_speaks()
    {
        var (engine, clock, _) = EngineFactory.Create();
        await engine.SetProjectAsync(ClaudeCode, "inference", ["docker"]);
        var labels = new WriteLabels("inference");
        await engine.RecordOutcomeAsync(
            ClaudeCode, "shrink the image", ExperienceOutcome.Succeeded, 3, lesson: "use multi-stage builds", labels: labels);

        // A retried call is not a second recording.
        await engine.RecordOutcomeAsync(
            ClaudeCode, "shrink the image", ExperienceOutcome.Succeeded, 3, lesson: "use multi-stage builds", labels: labels);
        Assert.Empty((await engine.CompileSkillAsync("owner1", "docker")).Rules);

        clock.Advance(TimeSpan.FromDays(3));
        var again = await engine.RecordOutcomeAsync(
            ClaudeCode, "shrink the image", ExperienceOutcome.Succeeded, 3,
            lesson: "use multi-stage builds and copy only the venv", labels: labels);

        var rule = Assert.Single((await engine.CompileSkillAsync("owner1", "docker")).Rules);
        Assert.Equal(SkillRuleKind.Prefer, rule.Kind);
        Assert.Equal(2, rule.Support);
        Assert.Equal("use multi-stage builds and copy only the venv", rule.Text);
        Assert.Equal([again.Node.Id], rule.Sources.Select(s => s.Id));

        // A recurrence is not a change of mind, so the briefing doesn't list it as one.
        var briefing = await engine.BriefingAsync("owner1", "inference");
        Assert.Empty(briefing.RecentChanges);
    }

    [Fact]
    public async Task Lessons_from_outcomes_and_lesson_tagged_memories_become_prefer_rules()
    {
        var engine = await DockerProjectsAsync();
        await engine.RecordOutcomeAsync(
            ClaudeCode, "shrink the inference image", ExperienceOutcome.Succeeded, 5,
            lesson: "use multi-stage builds and copy only the venv", labels: new WriteLabels("inference"));
        await engine.RememberAsync(
            Cursor, "Use multi-stage builds and copy only the venv into the image.",
            labels: new WriteLabels("gateway", ["lesson"]));

        // An outcome without a lesson, and a plain fact, are not lessons.
        await engine.RecordOutcomeAsync(ClaudeCode, "tag the images", ExperienceOutcome.Succeeded, 2, labels: new WriteLabels("gateway"));
        await engine.RememberAsync(ClaudeCode, "the gateway image is 40 MB", labels: new WriteLabels("gateway"));

        var draft = await engine.CompileSkillAsync("owner1", "docker");
        var rule = Assert.Single(draft.Rules);
        Assert.Equal(SkillRuleKind.Prefer, rule.Kind);
        Assert.Equal("use multi-stage builds and copy only the venv", rule.Text);
        Assert.Equal("shrink the inference image", rule.Context);
        Assert.Equal(2, rule.Support);
        Assert.Contains("## Prefer", draft.Markdown);
        Assert.Contains("1. Use multi-stage builds and copy only the venv. (from: shrink the inference image)", draft.Markdown);
        Assert.Equal(2, draft.EvidenceCount);
    }

    [Fact]
    public async Task Only_accepted_active_durable_unsuppressed_memories_count()
    {
        var (engine, _, _) = EngineFactory.Create(trust: new TrustOptions { AcceptDerivedFacts = false });
        await engine.SetProjectAsync(ClaudeCode, "gateway", ["go"]);

        await engine.LogAbandonedAsync(ClaudeCode, "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        var deprioritised = await engine.LogAbandonedAsync(Cursor, "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        await engine.DeprioritiseAsync("owner1", deprioritised.Node.Id, "noise");
        await engine.LogAbandonedAsync(
            EngineFactory.SessionNamespace(), "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        Assert.Empty((await engine.CompileSkillAsync("owner1", "go")).Rules);

        var other = await engine.LogAbandonedAsync(
            EngineFactory.AgentNamespace(agentId: "codex"), "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        Assert.Single((await engine.CompileSkillAsync("owner1", "go")).Rules);

        await engine.RejectAsync(other.Node.Id, "wrong");
        Assert.Empty((await engine.CompileSkillAsync("owner1", "go")).Rules);

        await engine.ReinstateAsync("owner1", deprioritised.Node.Id);
        Assert.Single((await engine.CompileSkillAsync("owner1", "go")).Rules);

        await engine.SuppressTopicAsync("owner1", "cgo");
        Assert.Empty((await engine.CompileSkillAsync("owner1", "go")).Rules);
    }

    [Fact]
    public async Task A_domain_tag_counts_without_any_project_profile()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(ClaudeCode, "helm hooks for migrations", "race with rollout", labels: new WriteLabels(null, ["k8s-ops"]));
        await engine.LogAbandonedAsync(Cursor, "helm hooks for db migrations", "race with rollout", labels: new WriteLabels(null, ["k8s-ops"]));

        var draft = await engine.CompileSkillAsync("owner1", "k8s-ops");
        Assert.Single(draft.Rules);
        Assert.Empty(draft.Projects);
    }

    [Fact]
    public async Task A_person_can_bless_one_memory_into_a_rule_and_agents_cannot_fake_a_bless()
    {
        var engine = await DockerProjectsAsync();
        var once = await engine.LogAbandonedAsync(
            ClaudeCode, "docker desktop file sharing", "slow bind mounts", "orbstack", labels: new WriteLabels("gateway"));
        Assert.Empty((await engine.CompileSkillAsync("owner1", "docker")).Rules);

        // Agents can't set, clear or carry the reserved tag.
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RetagAsync("owner1", once.Node.Id, add: [MemoryLabels.BlessedTag]));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RetagAsync("owner1", once.Node.Id, tags: ["Skill:Blessed"]));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RememberAsync(ClaudeCode, "x", labels: new WriteLabels(null, [MemoryLabels.BlessedTag])));

        var blessed = await engine.BlessAsync(once.Node.Id);
        Assert.Contains(MemoryLabels.BlessedTag, blessed!.Tags);
        var rule = Assert.Single((await engine.CompileSkillAsync("owner1", "docker")).Rules);
        Assert.True(rule.Blessed);
        Assert.Equal(1, rule.Support);
        Assert.Contains("*(recorded once; blessed)*", (await engine.CompileSkillAsync("owner1", "docker")).Markdown);

        // A full retag by an agent keeps the bless; removing it is refused.
        var retagged = await engine.RetagAsync("owner1", once.Node.Id, tags: ["devx"]);
        Assert.Equal(["devx", MemoryLabels.BlessedTag], retagged!.Tags);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RetagAsync("owner1", once.Node.Id, remove: [MemoryLabels.BlessedTag]));

        var unblessed = await engine.BlessAsync(once.Node.Id, blessed: false);
        Assert.DoesNotContain(MemoryLabels.BlessedTag, unblessed!.Tags);
        Assert.Empty((await engine.CompileSkillAsync("owner1", "docker")).Rules);
    }

    [Fact]
    public async Task Candidates_cannot_be_blessed()
    {
        var (engine, _, _) = EngineFactory.Create(trust: new TrustOptions { AcceptDerivedFacts = false });
        var extracted = await engine.ExtractAndStoreAsync(ClaudeCode, "User: I live in Valletta.");
        var candidate = Assert.Single(extracted).Node;
        Assert.Equal(MemoryTrust.Candidate, candidate.Trust);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.BlessAsync(candidate.Id));
        Assert.Null(await engine.BlessAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Compiling_is_deterministic_and_the_marker_detects_hand_edits()
    {
        var engine = await DockerProjectsAsync();
        await engine.LogAbandonedAsync(ClaudeCode, "onnxruntime on alpine", "SIGILL on musl", labels: new WriteLabels("inference"));
        await engine.LogAbandonedAsync(Cursor, "onnxruntime on alpine", "SIGILL | musl", labels: new WriteLabels("gateway"));

        var first = (await engine.CompileSkillAsync("owner1", "docker")).Markdown;
        var second = (await engine.CompileSkillAsync("owner1", "docker")).Markdown;
        Assert.Equal(first, second);
        Assert.Contains("SIGILL \\| musl", first); // table cells are escaped

        Assert.Equal((true, false), SkillCompiler.Inspect(first));
        Assert.Equal((true, false), SkillCompiler.Inspect(first.Replace("\n", "\r\n")));
        Assert.Equal((true, true), SkillCompiler.Inspect(first + "\n- my own rule\n"));
        Assert.Equal((false, false), SkillCompiler.Inspect("---\nname: docker\n---\n# Handwritten\n"));
    }

    [Fact]
    public async Task Compiling_is_a_read_that_records_no_access()
    {
        var (engine, _, audit) = EngineFactory.Create();
        await engine.SetProjectAsync(ClaudeCode, "gateway", ["go"]);
        var a = await engine.LogAbandonedAsync(ClaudeCode, "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        await engine.LogAbandonedAsync(Cursor, "cgo with musl", "linker errors", labels: new WriteLabels("gateway"));
        var before = (await audit.ReadAsync()).Count;

        await engine.CompileSkillAsync("owner1", "go");

        Assert.Equal(before, (await audit.ReadAsync()).Count);
        Assert.Equal(0, (await engine.GetAsync("owner1", a.Node.Id))!.Node.AccessCount);
    }

    [Fact]
    public async Task The_briefing_suggests_domains_with_rules_but_never_loads_them()
    {
        var engine = await DockerProjectsAsync();
        await engine.LogAbandonedAsync(ClaudeCode, "onnxruntime on alpine", "SIGILL on musl", labels: new WriteLabels("inference"));
        await engine.LogAbandonedAsync(Cursor, "onnxruntime on alpine", "SIGILL on musl", labels: new WriteLabels("inference"));

        var briefing = await engine.BriefingAsync("owner1", "inference");
        // inference works in docker and python, so both domains would compile the rule.
        Assert.Equal(
            [new SkillSuggestion("docker", "ollmem-docker", 1, 2), new SkillSuggestion("python", "ollmem-python", 1, 2)],
            briefing.SkillSuggestions);
        var text = briefing.ToText();
        Assert.Contains("Skills ready to compile", text);
        Assert.Contains("docker: 1 rule(s) from 2 memories, as ollmem-docker", text);
        Assert.DoesNotContain("## Avoid", text);

        // The website project doesn't work in docker.
        Assert.Empty((await engine.BriefingAsync("owner1", "website")).SkillSuggestions);
        Assert.Empty((await engine.BriefingAsync("owner1", "inference", new BriefingOptions { SkillSuggestionLimit = 0 })).SkillSuggestions);
    }

    [Fact]
    public void Options_are_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkillOptions { MinSupport = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkillOptions { TermOverlap = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkillOptions { MaxRules = 0 }.Validate());
    }

    [Fact]
    public void The_line_diff_shows_changes_with_context()
    {
        Assert.Equal("", LineDiff.Render("a\nb\n", "a\nb\n"));
        Assert.Equal("+ a\n+ b\n", LineDiff.Render(null, "a\nb"));

        var diff = LineDiff.Render("1\n2\n3\n4\n5\n6\n7\n8", "1\n2\n3\n4\n5\nsix\n7\n8", context: 1);
        Assert.Equal("  ...\n  5\n- 6\n+ six\n  7\n  ...\n", diff);
    }
}
