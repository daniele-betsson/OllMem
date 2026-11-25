using OllMem.Core.Abstractions;
using OllMem.Core.Administration;
using OllMem.Core.Domain;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

/// <summary>
/// Phase 1: memory is not binary. Deprioritise, archive, reinstate and forget;
/// labels and project/tag filters; topic suppression; provenance and trust.
/// </summary>
public class LifecycleTests
{
    private const string Owner = "owner1";

    private static async Task<Guid> Store(IMemoryEngine engine, Namespace ns, string statement, string s, string p, string o,
        string? project = null, params string[] tags) =>
        (await engine.RememberAsync(ns, statement, GraphEdge.Create(s, p, o),
            project is null && tags.Length == 0 ? null : new WriteLabels(project, tags))).Node.Id;

    // ---- Deprioritise -------------------------------------------------------

    [Fact]
    public async Task Deprioritised_memory_ranks_lower_but_stays_current()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var jazz = await Store(engine, ns, "User likes jazz music", "user", "likes", "jazz");

        var before = Assert.Single(await engine.RecallAsync(ns, "jazz music"));
        var result = await engine.DeprioritiseAsync(Owner, jazz, "user said to stop bringing it up");

        Assert.NotNull(result);
        Assert.True(result.Changed);
        Assert.Equal(MemoryStatus.Active, result.PreviousStatus);

        var after = Assert.Single(await engine.RecallAsync(ns, "jazz music"));
        Assert.Equal(MemoryStatus.Deprioritised, after.Node.Status);
        Assert.Equal(0.2, after.LifecycleWeight, 6);
        Assert.True(after.FinalScore < before.FinalScore);
        Assert.False(after.ReinstateSuggested);

        // Still true, so still in the graph.
        Assert.Equal("jazz", Assert.Single(await engine.NeighborsAsync(ns, "user")).Object);
    }

    [Fact]
    public async Task A_reinstate_hint_in_the_query_lifts_the_memory_back_to_full_weight()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var id = await Store(engine, ns, "Docker builds use binfmt emulation", "docker builds", "use", "binfmt");
        await engine.DeprioritiseAsync(Owner, id, "only relevant for arm64 work", ["arm64"]);

        var plain = Assert.Single(await engine.RecallAsync(ns, "docker builds"));
        var hinted = Assert.Single(await engine.RecallAsync(ns, "docker builds for ARM64 runners"));

        Assert.False(plain.ReinstateSuggested);
        Assert.True(hinted.ReinstateSuggested);
        Assert.Equal(1.0, hinted.LifecycleWeight);
    }

    [Fact]
    public async Task Deprioritise_needs_a_reason_and_a_current_memory()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var old = await Store(engine, ns, "User lives in New York", "user", "lives in", "New York");
        await Store(engine, ns, "User lives in Berlin", "user", "lives in", "Berlin");

        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.DeprioritiseAsync(Owner, old, " "));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.DeprioritiseAsync(Owner, old, "stale"));
        Assert.Null(await engine.DeprioritiseAsync("mallory", old, "not yours"));
    }

    // ---- Archive and reinstate ----------------------------------------------

    [Fact]
    public async Task Archived_memory_leaves_recall_and_the_graph_until_reinstated()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var id = await Store(engine, ns, "User likes jazz music", "user", "likes", "jazz");

        var archived = await engine.ArchiveAsync(Owner, id, "out of date");
        Assert.True(archived!.Changed);
        Assert.Empty(await engine.RecallAsync(ns, "jazz music"));
        Assert.Empty(await engine.NeighborsAsync(ns, "user"));
        Assert.False((await engine.ArchiveAsync(Owner, id))!.Changed);

        var reinstated = await engine.ReinstateAsync(Owner, id);
        Assert.Equal(MemoryStatus.Archived, reinstated!.PreviousStatus);
        Assert.Equal(MemoryStatus.Active, reinstated.Node.Status);
        Assert.Null(reinstated.Node.StatusReason);
        Assert.Single(await engine.RecallAsync(ns, "jazz music"));
        Assert.Single(await engine.NeighborsAsync(ns, "user"));
    }

    [Fact]
    public async Task Reinstating_is_refused_when_a_newer_memory_holds_the_relation()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var lisbon = await Store(engine, ns, "User lives in Lisbon", "user", "lives in", "Lisbon");
        await engine.ArchiveAsync(Owner, lisbon);
        await Store(engine, ns, "User lives in Porto", "user", "lives in", "Porto");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.ReinstateAsync(Owner, lisbon));
        Assert.Contains("holds the relation", ex.Message);
    }

    [Fact]
    public async Task Superseded_memories_cannot_be_reinstated()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var old = await Store(engine, ns, "User lives in New York", "user", "lives in", "New York");
        await Store(engine, ns, "User lives in Berlin", "user", "lives in", "Berlin");

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.ReinstateAsync(Owner, old));
    }

    // ---- Forget -------------------------------------------------------------

    [Fact]
    public async Task Forget_previews_by_default_and_erases_only_when_asked()
    {
        var blobs = new InMemoryBlobStore();
        var (engine, _, audit) = EngineFactory.Create(blobs: blobs);
        var ns = EngineFactory.UserNamespace();
        var stored = await engine.RememberAsync(ns, "User's bank is Acme Bank", GraphEdge.Create("user", "banks with", "Acme Bank"));

        var preview = await engine.ForgetAsync(Owner, stored.Node.Id, dryRun: true);
        Assert.True(preview!.DryRun);
        Assert.Equal("User's bank is Acme Bank", Assert.Single(preview.Targets).Statement);
        Assert.Single(await engine.RecallAsync(ns, "bank"));

        var done = await engine.ForgetAsync(Owner, stored.Node.Id, reason: "user asked");
        Assert.False(done!.DryRun);

        Assert.Empty(await engine.RecallAsync(ns, "bank"));
        Assert.Empty(await engine.NeighborsAsync(ns, "user"));
        Assert.Null(await blobs.GetAsync(stored.Node.BlobRef!));

        var tombstone = (await engine.GetAsync(Owner, stored.Node.Id))!.Node;
        Assert.Equal(MemoryStatus.Forgotten, tombstone.Status);
        Assert.Equal("", tombstone.Statement);
        Assert.Empty(tombstone.Embedding);
        Assert.DoesNotContain("Acme", tombstone.Edge.Object);
        Assert.Equal("user asked", tombstone.StatusReason);

        // Nothing in the hash-chained log can hold the erased words.
        var entries = await audit.ReadAsync();
        Assert.Contains(entries, e => e.Action == AuditAction.Forget && e.NodeId == stored.Node.Id);
        Assert.DoesNotContain(entries, e => e.Detail.Contains("Acme"));
        Assert.True(await audit.VerifyAsync());
    }

    [Fact]
    public async Task Forget_with_history_erases_every_earlier_version_too()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var first = await Store(engine, ns, "User lives in New York", "user", "lives in", "New York");
        clock.Advance(TimeSpan.FromDays(1));
        var second = await Store(engine, ns, "User lives in Berlin", "user", "lives in", "Berlin");
        clock.Advance(TimeSpan.FromDays(1));
        var third = await Store(engine, ns, "User lives in Lisbon", "user", "lives in", "Lisbon");

        var currentOnly = await engine.ForgetAsync(Owner, third, dryRun: true);
        Assert.Single(currentOnly!.Targets);

        var all = await engine.ForgetAsync(Owner, third, includeHistory: true);
        Assert.Equal([third, second, first], all!.Targets.Select(n => n.Id));

        Assert.Empty(await engine.HistoryAsync(ns, "user", "lives in"));
        Assert.Empty(await engine.RecallAsync(ns, "where does the user live", asOf: clock.GetUtcNow().AddDays(-2)));
    }

    [Fact]
    public async Task Forget_is_scoped_to_the_callers_owner()
    {
        var (engine, _, _) = EngineFactory.Create();
        var id = await Store(engine, EngineFactory.UserNamespace("alice"), "Alice's secret", "alice", "has", "secret");

        Assert.Null(await engine.ForgetAsync("mallory", id));
        Assert.Equal(MemoryStatus.Active, (await engine.GetAsync("alice", id))!.Node.Status);
    }

    // ---- Labels -------------------------------------------------------------

    [Fact]
    public async Task Remember_stores_normalised_labels_and_a_restatement_adds_to_them()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var first = await engine.RememberAsync(ns, "Builds run on dotnet 10", GraphEdge.Create("builds", "run on", "dotnet 10"),
            new WriteLabels(" OllMem ", ["CI", "dotnet", "ci"]));

        Assert.Equal("ollmem", first.Node.Project);
        Assert.Equal(["ci", "dotnet"], first.Node.Tags);
        Assert.Equal(MemoryProvenance.Remembered, first.Node.Provenance);
        Assert.Equal(MemoryTrust.Accepted, first.Node.Trust);

        var again = await engine.RememberAsync(ns, "Builds run on dotnet 10", GraphEdge.Create("builds", "run on", "dotnet 10"),
            new WriteLabels("other", ["build"]));
        Assert.Equal(RememberOutcome.Refreshed, again.Outcome);
        Assert.Equal("ollmem", again.Node.Project);
        Assert.Equal(["ci", "dotnet", "build"], again.Node.Tags);
    }

    [Fact]
    public async Task Retag_replaces_or_adjusts_tags_and_project()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var id = await Store(engine, ns, "Builds run on dotnet 10", "builds", "run on", "dotnet 10", "ollmem", "ci");

        var adjusted = await engine.RetagAsync(Owner, id, add: ["Docker"], remove: ["ci"]);
        Assert.Equal(["docker"], adjusted!.Tags);
        Assert.Equal("ollmem", adjusted.Project);

        var replaced = await engine.RetagAsync(Owner, id, tags: [], project: "");
        Assert.Empty(replaced!.Tags);
        Assert.Null(replaced.Project);
        Assert.NotNull(replaced.UpdatedAt);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RetagAsync(Owner, id, tags: ["a"], add: ["b"]));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.RetagAsync(Owner, id, tags: Enumerable.Range(0, 21).Select(i => $"t{i}").ToList()));
    }

    [Fact]
    public async Task Project_filter_keeps_unscoped_memories_unless_strict_and_tags_match_any()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await Store(engine, ns, "Deploys go through Cloud Run", "deploys", "go through", "Cloud Run", "weave", "deploy");
        await Store(engine, ns, "Deploys go through Firebase Hosting", "deploys", "go to", "Firebase", "goliath", "deploy");
        await Store(engine, ns, "User prefers small deploys", "user", "prefers", "small deploys");

        var weave = await engine.RecallAsync(ns, "how do deploys go", topK: 10, filter: new RecallFilter("Weave"));
        Assert.Equal(2, weave.Count);
        Assert.DoesNotContain(weave, r => r.Node.Project == "goliath");

        var strict = await engine.RecallAsync(ns, "how do deploys go", topK: 10, filter: new RecallFilter("weave", StrictProject: true));
        Assert.Equal("weave", Assert.Single(strict).Node.Project);

        var tagged = await engine.RecallAsync(ns, "how do deploys go", topK: 10, filter: new RecallFilter(Tags: ["deploy"]));
        Assert.Equal(2, tagged.Count);

        var page = await engine.ListAsync(ns, project: "goliath");
        Assert.Equal(1, page.Total);
    }

    // ---- Suppression --------------------------------------------------------

    [Fact]
    public async Task Suppressed_topics_leave_recall_and_the_graph_until_lifted()
    {
        var (engine, _, audit) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await Store(engine, ns, "Mirror packages from pisource.org", "packages", "mirror from", "pisource.org");
        await Store(engine, ns, "User likes jazz music", "user", "likes", "jazz");

        var s = await engine.SuppressTopicAsync(Owner, " PiSource.org ", "site is gone");
        Assert.Equal("pisource.org", s.Topic);

        var results = await engine.RecallAsync(ns, "where do packages mirror from", topK: 5);
        Assert.DoesNotContain(results, r => r.Node.Statement.Contains("pisource"));
        Assert.Empty(await engine.NeighborsAsync(ns, "packages"));
        Assert.Equal("pisource.org", Assert.Single(await engine.ListSuppressionsAsync(Owner)).Topic);

        Assert.True(await engine.UnsuppressTopicAsync(Owner, "pisource.org"));
        Assert.False(await engine.UnsuppressTopicAsync(Owner, "pisource.org"));
        Assert.Contains(await engine.RecallAsync(ns, "where do packages mirror from", topK: 5),
            r => r.Node.Statement.Contains("pisource"));

        Assert.Contains(await audit.ReadAsync(), e => e.Action == AuditAction.Suppress);
    }

    [Fact]
    public async Task A_linked_owners_suppression_applies_to_both()
    {
        var (engine, _, _) = EngineFactory.Create(ownerLinks: new InMemoryOwnerLinkStore());
        var laptop = EngineFactory.UserNamespace("laptop");
        await Store(engine, laptop, "Mirror packages from pisource.org", "packages", "mirror from", "pisource.org");
        await engine.LinkOwnersAsync("laptop", "desktop");

        await engine.SuppressTopicAsync("desktop", "pisource");

        Assert.Empty(await engine.RecallAsync(laptop, "packages mirror pisource"));
        Assert.Single(await engine.ListSuppressionsAsync("laptop"));
        Assert.Empty(await engine.ListSuppressionsAsync("laptop", includeLinkedOwners: false));
    }

    // ---- Provenance and trust -----------------------------------------------

    [Fact]
    public async Task Extracted_facts_start_as_candidates_and_rank_a_little_lower()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();

        var extracted = await engine.ExtractAndStoreAsync(ns, "User: I live in Lisbon.", new WriteLabels("home"));
        var fact = Assert.Single(extracted).Node;
        Assert.Equal(MemoryProvenance.Extracted, fact.Provenance);
        Assert.Equal(MemoryTrust.Candidate, fact.Trust);
        Assert.Equal("home", fact.Project);

        var hit = Assert.Single(await engine.RecallAsync(ns, "where does the user live"));
        Assert.Equal(0.9, hit.TrustWeight, 6);
    }

    [Fact]
    public async Task Accepting_derived_facts_is_a_configuration_choice()
    {
        var (engine, _, _) = EngineFactory.Create(trust: new TrustOptions { AcceptDerivedFacts = true });
        var fact = Assert.Single(await engine.ExtractAndStoreAsync(EngineFactory.UserNamespace(), "User: I live in Lisbon.")).Node;
        Assert.Equal(MemoryTrust.Accepted, fact.Trust);
    }

    [Fact]
    public async Task Consolidation_keeps_accepted_pass_throughs_and_inherits_the_shared_project()
    {
        var (engine, _, _) = EngineFactory.Create();
        var session = EngineFactory.SessionNamespace();
        await engine.RememberAsync(session, "User prefers bun", GraphEdge.Create("user", "prefers", "bun"), new WriteLabels("ollmem"));

        var result = await engine.ConsolidateAsync(session, EngineFactory.AgentNamespace());
        var promoted = Assert.Single(result.Promoted).Node;

        Assert.Equal(MemoryProvenance.Consolidated, promoted.Provenance);
        Assert.Equal(MemoryTrust.Accepted, promoted.Trust);
        Assert.Equal("ollmem", promoted.Project);
    }

    [Fact]
    public async Task A_rephrased_consolidation_is_a_candidate()
    {
        var (engine, _, _) = EngineFactory.Create(consolidator: new RephrasingConsolidator());
        var session = EngineFactory.SessionNamespace();
        await engine.RememberAsync(session, "User prefers bun", GraphEdge.Create("user", "prefers", "bun"));

        var promoted = Assert.Single((await engine.ConsolidateAsync(session, EngineFactory.AgentNamespace())).Promoted).Node;
        Assert.Equal(MemoryTrust.Candidate, promoted.Trust);
    }

    private sealed class RephrasingConsolidator : IMemoryConsolidator
    {
        public ValueTask<IReadOnlyList<ExtractedFact>> ConsolidateAsync(
            IReadOnlyList<MemoryNode> sessionMemories, CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<ExtractedFact>>(
                [new ExtractedFact("The user's package manager of choice is bun", GraphEdge.Create("user", "prefers", "bun"))]);
    }

    [Fact]
    public async Task Rejection_hides_a_memory_and_only_restore_brings_it_back()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var fact = Assert.Single(await engine.ExtractAndStoreAsync(ns, "User: I live in Lisbon.")).Node;

        var rejected = await engine.RejectAsync(fact.Id, "they live in Porto");
        Assert.Equal(MemoryTrust.Rejected, rejected!.Trust);
        Assert.Equal(MemoryStatus.Archived, rejected.Status);
        Assert.Empty(await engine.RecallAsync(ns, "where does the user live"));
        Assert.Empty(await engine.RecallAsync(ns, "where does the user live", asOf: DateTimeOffset.MaxValue.AddDays(-1)));

        // An agent can't undo a person's rejection.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.ReinstateAsync(Owner, fact.Id));
        Assert.Single(await engine.ListByTrustAsync(MemoryTrust.Rejected, Owner));

        var restored = await engine.RestoreAsync(fact.Id);
        Assert.Equal(MemoryTrust.Candidate, restored!.Trust);
        Assert.Equal(MemoryStatus.Active, restored.Status);

        var confirmed = await engine.ConfirmAsync(fact.Id);
        Assert.Equal(MemoryTrust.Accepted, confirmed!.Trust);
        Assert.Empty(await engine.ListByTrustAsync(MemoryTrust.Candidate));
    }

    [Fact]
    public async Task Stats_count_every_status_and_open_candidates()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var a = await Store(engine, ns, "User likes jazz", "user", "likes", "jazz");
        var b = await Store(engine, ns, "User likes tea", "user", "drinks", "tea");
        var c = await Store(engine, ns, "User runs Linux", "user", "runs", "Linux");
        await engine.ExtractAndStoreAsync(ns, "User: I live in Lisbon.");
        await engine.DeprioritiseAsync(Owner, a, "noise");
        await engine.ArchiveAsync(Owner, b);
        await engine.ForgetAsync(Owner, c);

        var stats = Assert.Single(await engine.StatsAsync(Owner));
        Assert.Equal((1, 1, 1, 1, 1, 4),
            (stats.Active, stats.Deprioritised, stats.Archived, stats.Forgotten, stats.Candidates, stats.Total));
    }

    // ---- The person-only trust command --------------------------------------

    private static async Task<(int Code, string Output)> RunTrust(
        IMemoryEngine engine, IVectorStore store, bool interactive, string typed, params string[] args)
    {
        var output = new StringWriter();
        var code = await new TrustCommand(engine, store, new StringReader(typed + "\n"), output, interactive).RunAsync(args);
        return (code, output.ToString());
    }

    [Fact]
    public async Task Trust_command_refuses_without_a_terminal_and_needs_the_typed_suffix()
    {
        var store = new InMemoryVectorStore();
        var (engine, _, _) = EngineFactory.Create(vectors: store);
        var fact = Assert.Single(await engine.ExtractAndStoreAsync(EngineFactory.UserNamespace(), "User: I live in Lisbon.")).Node;
        var suffix = fact.Id.ToString("N")[^6..];

        var (code, output) = await RunTrust(engine, store, interactive: false, suffix, "confirm", fact.Id.ToString());
        Assert.Equal(3, code);
        Assert.Contains("interactive terminal", output);
        Assert.Equal(MemoryTrust.Candidate, (await store.GetAsync(fact.Id))!.Trust);

        (code, _) = await RunTrust(engine, store, interactive: true, "nope", "confirm", fact.Id.ToString());
        Assert.Equal(4, code);
        Assert.Equal(MemoryTrust.Candidate, (await store.GetAsync(fact.Id))!.Trust);

        (code, output) = await RunTrust(engine, store, interactive: true, suffix, "confirm", fact.Id.ToString());
        Assert.Equal(0, code);
        Assert.Contains("Accepted", output);
        Assert.Equal(MemoryTrust.Accepted, (await store.GetAsync(fact.Id))!.Trust);
    }

    [Fact]
    public async Task Trust_command_lists_rejects_and_confirms_in_bulk()
    {
        var store = new InMemoryVectorStore();
        var (engine, _, _) = EngineFactory.Create(vectors: store);
        var ns = EngineFactory.UserNamespace();
        await engine.ExtractAndStoreAsync(ns, "User: I live in Lisbon.\nUser: I prefer tea.");

        var (code, output) = await RunTrust(engine, store, interactive: false, "", "list");
        Assert.Equal(0, code);
        Assert.Contains("2 candidate(s)", output);

        var lisbon = (await engine.ListByTrustAsync(MemoryTrust.Candidate)).First(n => n.Statement.Contains("Lisbon"));
        (code, _) = await RunTrust(engine, store, interactive: true, lisbon.Id.ToString("N")[^6..],
            "reject", lisbon.Id.ToString(), "--reason", "wrong city");
        Assert.Equal(0, code);
        Assert.Equal(MemoryTrust.Rejected, (await store.GetAsync(lisbon.Id))!.Trust);

        (code, output) = await RunTrust(engine, store, interactive: true, "1", "confirm-all", "--owner", Owner);
        Assert.Equal(0, code);
        Assert.Contains("Confirmed 1", output);
        Assert.Empty(await engine.ListByTrustAsync(MemoryTrust.Candidate));

        (code, output) = await RunTrust(engine, store, interactive: true, "", "reject", lisbon.Id.ToString());
        Assert.Equal(1, code);
        Assert.Contains("--reason", output);
    }
}
