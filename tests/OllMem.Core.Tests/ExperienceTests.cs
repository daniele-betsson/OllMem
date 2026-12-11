using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Retrieval;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

public class ExperienceTests
{
    private static readonly Namespace Agent = EngineFactory.AgentNamespace();

    [Fact]
    public async Task Log_abandoned_stores_a_dead_end_with_a_real_triple_and_labels()
    {
        var (engine, _, audit) = EngineFactory.Create();

        var result = await engine.LogAbandonedAsync(
            Agent, "onnxruntime on Alpine", "SIGILL on musl.", "debian-slim base image", effort: 4,
            new WriteLabels("OllMem", ["Docker"]));

        var node = result.Node;
        Assert.Equal(RememberOutcome.Created, result.Outcome);
        Assert.Equal(new GraphEdge("onnxruntime on alpine", "abandoned_because", "SIGILL on musl."), node.Edge);
        Assert.Equal(ExperienceOutcome.Abandoned, node.Outcome);
        Assert.Equal(4, node.Effort);
        Assert.Equal("debian-slim base image", node.Lesson);
        Assert.Equal("ollmem", node.Project);
        Assert.Equal(["docker"], node.Tags);
        Assert.True(node.IsDeadEnd);
        Assert.Equal(
            "Abandoned approach 'onnxruntime on Alpine' because SIGILL on musl. What worked instead: debian-slim base image.",
            node.Statement);

        // The audit log holds a digest, never the text.
        Assert.DoesNotContain(await audit.ReadAsync(), e => e.Detail.Contains("onnxruntime"));
    }

    [Fact]
    public async Task Logging_the_same_dead_end_again_refreshes_it_and_a_new_reason_supersedes_it()
    {
        var (engine, _, _) = EngineFactory.Create();
        var first = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "split brain", effort: 2);

        var again = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "split brain", "redis sentinel", effort: 4);
        Assert.Equal(RememberOutcome.Refreshed, again.Outcome);
        Assert.Equal(first.Node.Id, again.Node.Id);
        Assert.Equal(4, again.Node.Effort);
        Assert.Equal("redis sentinel", again.Node.Lesson);

        var changed = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "operator unmaintained");
        Assert.Equal(RememberOutcome.Superseded, changed.Outcome);
        Assert.Equal(first.Node.Id, changed.SupersededId);
    }

    [Fact]
    public async Task The_same_dead_end_or_outcome_recorded_again_later_is_a_recurrence_kept_in_history()
    {
        var (engine, clock, audit) = EngineFactory.Create();
        var first = await engine.RecordOutcomeAsync(
            Agent, "shrink the image", ExperienceOutcome.Succeeded, 3, lesson: "multi-stage builds");

        // Inside the window it is the same occurrence (a retried call).
        clock.Advance(Experience.RecurrenceWindow - TimeSpan.FromSeconds(1));
        var retry = await engine.RecordOutcomeAsync(
            Agent, "shrink the image", ExperienceOutcome.Succeeded, 3, lesson: "multi-stage builds");
        Assert.Equal(RememberOutcome.Refreshed, retry.Outcome);
        Assert.Equal(first.Node.Id, retry.Node.Id);

        // Later, it happened again: a new version, the earlier lesson kept.
        clock.Advance(TimeSpan.FromDays(2));
        var again = await engine.RecordOutcomeAsync(
            Agent, "shrink the image", ExperienceOutcome.Succeeded, 2, lesson: "copy only the venv");
        Assert.Equal(RememberOutcome.Superseded, again.Outcome);
        Assert.Equal(first.Node.Id, again.SupersededId);
        Assert.Equal("copy only the venv", again.Node.Lesson);
        Assert.Contains("Lesson: copy only the venv", again.Node.Statement, StringComparison.OrdinalIgnoreCase);

        var history = await engine.HistoryAsync(Agent, "shrink the image", Experience.OutcomePredicate);
        Assert.Equal(["multi-stage builds", "copy only the venv"], history.Select(v => v.Node.Lesson));
        Assert.Contains(await audit.ReadAsync(), e => e.Detail.Contains("(recorded again)"));

        // The same for a dead end.
        var deadEnd = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "split brain");
        clock.Advance(TimeSpan.FromDays(1));
        var repeated = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "split brain");
        Assert.Equal(RememberOutcome.Superseded, repeated.Outcome);
        Assert.Equal(deadEnd.Node.Id, repeated.SupersededId);
        Assert.Single(await engine.CheckAbandonedAsync("owner1", "redis cluster"));
    }

    [Fact]
    public async Task A_plain_fact_stated_again_later_still_refreshes()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var edge = GraphEdge.Create("user", "prefers_package_manager", "bun");
        var first = await engine.RememberAsync(Agent, "The user prefers bun.", edge);
        clock.Advance(TimeSpan.FromDays(30));

        var again = await engine.RememberAsync(Agent, "The user prefers bun.", edge);
        Assert.Equal(RememberOutcome.Refreshed, again.Outcome);
        Assert.Equal(first.Node.Id, again.Node.Id);
    }

    [Fact]
    public async Task Experience_writes_bypass_semantic_reconciliation()
    {
        // A reconciler that calls everything a duplicate would fold a plain
        // remember into the dead end; a second dead end must still be kept.
        var (engine, _, _) = EngineFactory.Create(reconciler: new AlwaysDuplicate());
        var a = await engine.LogAbandonedAsync(Agent, "redis cluster on k8s", "split brain");
        var b = await engine.LogAbandonedAsync(Agent, "redis sentinel on k8s", "failover too slow");

        Assert.Equal(RememberOutcome.Created, b.Outcome);
        Assert.NotEqual(a.Node.Id, b.Node.Id);
        Assert.Equal(2, (await engine.CheckAbandonedAsync("owner1", "redis on k8s")).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task Effort_outside_one_to_five_is_refused(int effort)
    {
        var (engine, _, _) = EngineFactory.Create();
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            engine.LogAbandonedAsync(Agent, "some approach", "some reason", effort: effort).AsTask());
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            engine.RecordOutcomeAsync(Agent, "some task", ExperienceOutcome.Succeeded, effort: effort).AsTask());
    }

    [Fact]
    public async Task Blank_or_unmatchable_approaches_are_refused()
    {
        var (engine, _, _) = EngineFactory.Create();
        await Assert.ThrowsAsync<ArgumentException>(() => engine.LogAbandonedAsync(Agent, " ", "why").AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => engine.LogAbandonedAsync(Agent, "approach", " ").AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => engine.LogAbandonedAsync(Agent, "do it", "why").AsTask());
    }

    [Fact]
    public async Task Record_outcome_keeps_one_current_outcome_per_task()
    {
        var (engine, _, _) = EngineFactory.Create();

        var abandoned = await engine.RecordOutcomeAsync(Agent, "self-hosted runner on arm64", ExperienceOutcome.Abandoned,
            effort: 3, summary: "qemu too slow");
        Assert.Equal(new GraphEdge("self-hosted runner on arm64", "outcome", "abandoned"), abandoned.Node.Edge);
        Assert.Single(await engine.CheckAbandonedAsync("owner1", "set up a self-hosted runner on arm64"));

        var succeeded = await engine.RecordOutcomeAsync(Agent, "self-hosted runner on arm64", ExperienceOutcome.Succeeded,
            effort: 5, summary: "native arm64 host", lesson: "skip emulation");
        Assert.Equal(RememberOutcome.Superseded, succeeded.Outcome);
        Assert.Equal(abandoned.Node.Id, succeeded.SupersededId);
        Assert.Contains("succeeded (effort 5/5)", succeeded.Node.Statement);
        Assert.Contains("Lesson: skip emulation.", succeeded.Node.Statement);

        // The task finally worked, so it is no longer a dead end.
        Assert.Empty(await engine.CheckAbandonedAsync("owner1", "set up a self-hosted runner on arm64"));
    }

    [Fact]
    public async Task An_abandoned_outcome_needs_a_summary()
    {
        var (engine, _, _) = EngineFactory.Create();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.RecordOutcomeAsync(Agent, "some task", ExperienceOutcome.Abandoned).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.RecordOutcomeAsync(Agent, "some task", ExperienceOutcome.None).AsTask());
    }

    [Fact]
    public async Task Check_abandoned_matches_by_keyword_and_says_how_strongly()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");

        var strong = Assert.Single(await engine.CheckAbandonedAsync("owner1", "docker build: FROM alpine:3.20 && pip install onnxruntime"));
        Assert.True(strong.Strong);
        Assert.Equal(1.0, strong.Coverage);
        Assert.Equal(["alpine", "onnxruntime"], strong.MatchedTerms);
        Assert.Equal("SIGILL on musl", strong.Reason);

        var weak = Assert.Single(await engine.CheckAbandonedAsync("owner1", "use an alpine base image"));
        Assert.False(weak.Strong);

        Assert.Empty(await engine.CheckAbandonedAsync("owner1", "write the README"));
        Assert.Empty(await engine.CheckAbandonedAsync("owner1", ""));
    }

    [Fact]
    public async Task A_single_word_approach_only_ever_warns()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "traefik", "too much config");

        var match = Assert.Single(await engine.CheckAbandonedAsync("owner1", "helm install traefik"));
        Assert.False(match.Strong);
    }

    [Fact]
    public async Task Dead_ends_follow_the_project_filter()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "sqlite fts5 tokenizer", "plaintext index", labels: new WriteLabels("ollmem"));
        await engine.LogAbandonedAsync(Agent, "sqlite wal on nfs", "corruption", labels: new WriteLabels("goliath"));
        await engine.LogAbandonedAsync(Agent, "sqlite in memory shared cache", "flaky tests");

        var ollmem = await engine.CheckAbandonedAsync("owner1", "sqlite fts5 tokenizer wal nfs memory shared cache", "OllMem");
        Assert.Equal(2, ollmem.Count);
        Assert.DoesNotContain(ollmem, m => m.Node.Project == "goliath");

        var everywhere = await engine.CheckAbandonedAsync("owner1", "sqlite fts5 tokenizer wal nfs memory shared cache");
        Assert.Equal(3, everywhere.Count);
    }

    [Fact]
    public async Task Check_abandoned_sees_linked_owners_but_not_strangers_and_honours_suppressions()
    {
        var links = new InMemoryOwnerLinkStore();
        var (engine, _, _) = EngineFactory.Create(ownerLinks: links);
        await engine.LogAbandonedAsync(new Namespace("laptop", MemoryScope.Agent, "a"), "podman compose", "missing healthchecks");
        await engine.LogAbandonedAsync(new Namespace("stranger", MemoryScope.Agent, "a"), "docker swarm", "deprecated");

        Assert.Empty(await engine.CheckAbandonedAsync("desktop", "podman compose up"));
        await engine.LinkOwnersAsync("desktop", "laptop");
        Assert.Single(await engine.CheckAbandonedAsync("desktop", "podman compose up"));
        Assert.Empty(await engine.CheckAbandonedAsync("desktop", "docker swarm init"));

        await engine.SuppressTopicAsync("desktop", "podman");
        Assert.Empty(await engine.CheckAbandonedAsync("desktop", "podman compose up"));
    }

    [Fact]
    public async Task Check_abandoned_writes_nothing()
    {
        var (engine, _, audit) = EngineFactory.Create();
        var dead = await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");
        var entries = (await audit.ReadAsync()).Count;

        await engine.CheckAbandonedAsync("owner1", "onnxruntime alpine");

        Assert.Equal(entries, (await audit.ReadAsync()).Count);
        Assert.Equal(0, (await engine.GetAsync("owner1", dead.Node.Id))!.Node.AccessCount);
    }

    [Fact]
    public async Task Archived_rejected_and_forgotten_dead_ends_stop_matching()
    {
        var (engine, _, _) = EngineFactory.Create();
        var archived = await engine.LogAbandonedAsync(Agent, "kaniko builds", "slow cache");
        var rejected = await engine.LogAbandonedAsync(Agent, "buildah builds", "rootless issues");
        var forgotten = await engine.LogAbandonedAsync(Agent, "img builds", "unmaintained", "buildkit");

        await engine.ArchiveAsync("owner1", archived.Node.Id);
        await engine.RejectAsync(rejected.Node.Id, "it works now");
        await engine.ForgetAsync("owner1", forgotten.Node.Id);

        Assert.Empty(await engine.CheckAbandonedAsync("owner1", "kaniko buildah img builds"));

        // The tombstone keeps nothing of the experience either.
        var tombstone = (await engine.GetAsync("owner1", forgotten.Node.Id))!.Node;
        Assert.Equal(ExperienceOutcome.None, tombstone.Outcome);
        Assert.Null(tombstone.Lesson);
        Assert.Null(tombstone.Effort);
    }

    [Fact]
    public async Task Recall_lists_a_matching_dead_end_first_and_counts_it_toward_top_k()
    {
        var (engine, _, _) = EngineFactory.Create();
        for (var i = 0; i < 5; i++)
            await engine.RememberAsync(Agent, $"Alpine images keep builds small, note {i}");
        var dead = await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl", "debian-slim");

        var results = await engine.RecallAsync(Agent, "how do we install onnxruntime on alpine", topK: 3);

        Assert.Equal(3, results.Count);
        Assert.True(results[0].DeadEndWarning);
        Assert.Equal(dead.Node.Id, results[0].Node.Id);
        Assert.False(results[0].WeakMatch);
        Assert.All(results.Skip(1), r => Assert.False(r.DeadEndWarning));
        Assert.Equal(1, results.Select(r => r.Node.Id).Distinct().Count(id => id == dead.Node.Id));
    }

    [Fact]
    public async Task Filler_after_a_warning_is_judged_against_the_warning_similarity()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl");
        await engine.RememberAsync(Agent, "Quarterly planning happens in January");

        var results = await engine.RecallAsync(Agent, "install onnxruntime on alpine", topK: 2);

        Assert.True(results[0].DeadEndWarning);
        Assert.True(results[1].WeakMatch);
    }

    [Fact]
    public async Task Recall_warnings_follow_the_project_filter_and_can_be_turned_off()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL", labels: new WriteLabels("goliath"));

        var other = await engine.RecallAsync(Agent, "onnxruntime on alpine", topK: 3, filter: new RecallFilter("ollmem"));
        Assert.DoesNotContain(other, r => r.DeadEndWarning);

        var same = await engine.RecallAsync(Agent, "onnxruntime on alpine", topK: 3, filter: new RecallFilter("goliath"));
        Assert.True(same[0].DeadEndWarning);

        var (quiet, _, _) = EngineFactory.Create(recall: new RecallOptions { MaxDeadEndWarnings = 0 });
        await quiet.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL");
        Assert.DoesNotContain(await quiet.RecallAsync(Agent, "onnxruntime on alpine"), r => r.DeadEndWarning);
    }

    [Fact]
    public async Task A_historical_recall_carries_no_warnings()
    {
        var (engine, clock, _) = EngineFactory.Create();
        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL");
        clock.Advance(TimeSpan.FromHours(1));

        var past = await engine.RecallAsync(Agent, "onnxruntime on alpine", asOf: clock.GetUtcNow());
        Assert.DoesNotContain(past, r => r.DeadEndWarning);
    }

    [Fact]
    public async Task Hard_won_successes_rank_higher_and_dead_ends_are_not_amplified()
    {
        var (engine, _, _) = EngineFactory.Create(recall: new RecallOptions { ExperienceMaxBoost = 1.3, MaxDeadEndWarnings = 0 });
        var easy = await engine.RecordOutcomeAsync(Agent, "cache nuget packages in ci", ExperienceOutcome.Succeeded, effort: 1);
        var hard = await engine.RecordOutcomeAsync(Agent, "cache docker layers in ci", ExperienceOutcome.Succeeded, effort: 5);
        var pivot = await engine.RecordOutcomeAsync(Agent, "cache npm modules in ci", ExperienceOutcome.Pivoted, effort: 5);
        var dead = await engine.RecordOutcomeAsync(Agent, "cache gradle in ci", ExperienceOutcome.Abandoned, effort: 5, summary: "too big");

        var results = await engine.RecallAsync(Agent, "caching in ci", topK: 10);
        double Weight(RememberResult r) => results.Single(s => s.Node.Id == r.Node.Id).ExperienceWeight;

        Assert.Equal(1.0, Weight(easy), 6);
        Assert.Equal(1.3, Weight(hard), 6);
        Assert.Equal(1.15, Weight(pivot), 6);
        Assert.Equal(1.0, Weight(dead), 6);

        var h = results.Single(s => s.Node.Id == hard.Node.Id);
        Assert.Equal(h.Similarity * h.DecayWeight * h.NamespaceAffinity * h.LifecycleWeight * h.TrustWeight * 1.3,
            h.FinalScore, 9);
    }

    [Fact]
    public void Experience_boost_is_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineFactory.Create(recall: new RecallOptions { ExperienceMaxBoost = 0.5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineFactory.Create(recall: new RecallOptions { MaxDeadEndWarnings = -1 }));
    }

    [Fact]
    public void Terms_drop_short_and_common_words_and_plurals()
    {
        var terms = Experience.Terms("Using the Docker containers on ARM64 via qemu, v2");
        Assert.Equal(new HashSet<string> { "docker", "container", "arm64", "qemu" }, terms);
    }

    private sealed class AlwaysDuplicate : IFactReconciler
    {
        public ValueTask<ReconcileVerdict> ReconcileAsync(
            string statement, GraphEdge edge, IReadOnlyList<(MemoryNode Node, double Similarity)> candidates,
            CancellationToken ct = default) =>
            ValueTask.FromResult(candidates.Count == 0
                ? ReconcileVerdict.Unrelated
                : new ReconcileVerdict(ReconcileKind.Duplicate, candidates[0].Node.Id, "always"));
    }
}
