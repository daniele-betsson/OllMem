using Microsoft.Extensions.Logging.Abstractions;
using OllMem.Api;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Portability;
using OllMem.Core.Reconciliation;
using OllMem.Storage.Git;

namespace OllMem.Core.Tests;

/// <summary>
/// Valid time (roadmap 3.4): when a fact was true in the world, next to when
/// OllMem believed it; and maintenance (3.3): dedupe from stored vectors,
/// expiry of ended facts, and a reconciler recheck of older pairs.
/// </summary>
public sealed class TruthAndMaintenanceTests
{
    private static readonly Namespace Ns = EngineFactory.UserNamespace();
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset Utc(int y, int m = 1, int d = 1) => new(y, m, d, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A reconciler a test can switch: unrelated while seeding, then whatever the test needs.</summary>
    private sealed class Switchable : IFactReconciler
    {
        public Func<IReadOnlyList<(MemoryNode Node, double Similarity)>, ReconcileVerdict> Verdict { get; set; } =
            _ => ReconcileVerdict.Unrelated;

        public int Calls { get; private set; }

        public ValueTask<ReconcileVerdict> ReconcileAsync(
            string statement, GraphEdge edge, IReadOnlyList<(MemoryNode Node, double Similarity)> candidates,
            CancellationToken ct = default)
        {
            Calls++;
            return ValueTask.FromResult(Verdict(candidates));
        }
    }

    private static (Engine.OllMemMemoryEngine Engine, TestClock Clock, Switchable Reconciler) Create()
    {
        var reconciler = new Switchable();
        var (engine, clock, _) = EngineFactory.Create(
            reconciler: reconciler,
            reconciliation: new ReconciliationOptions { CandidateSimilarity = 0.0, DuplicateSimilarity = 0.99 });
        return (engine, clock, reconciler);
    }

    private static async Task<IReadOnlyList<Guid>> RecallIdsAsync(
        Engine.OllMemMemoryEngine engine, string query, DateTimeOffset? trueAt = null) =>
        (await engine.RecallAsync(Ns, query, topK: 10, filter: trueAt is null ? null : new RecallFilter(TrueAt: trueAt)))
        .Select(r => r.Node.Id).ToList();

    // ---- Natural-language dates --------------------------------------------

    [Theory]
    [InlineData("2024", 2024, 1, 1)]
    [InlineData("2024-03", 2024, 3, 1)]
    [InlineData("2024-03-15", 2024, 3, 15)]
    [InlineData("March 2024", 2024, 3, 1)]
    [InlineData("since Mar 2024", 2024, 3, 1)]
    [InlineData("15 March 2024", 2024, 3, 15)]
    [InlineData("March 15th, 2024", 2024, 3, 15)]
    [InlineData("2024 march", 2024, 3, 1)]
    [InlineData("yesterday", 2025, 12, 31)]
    [InlineData("3 days ago", 2025, 12, 29)]
    [InlineData("a week ago", 2025, 12, 25)]
    [InlineData("last month", 2025, 12, 1)]
    [InlineData("last year", 2025, 1, 1)]
    [InlineData("this year", 2026, 1, 1)]
    [InlineData("next month", 2026, 2, 1)]
    [InlineData("in 2 weeks", 2026, 1, 15)]
    [InlineData("until 2027", 2027, 1, 1)]
    public void Dates_parse_as_people_write_them(string text, int y, int m, int d) =>
        Assert.Equal(Utc(y, m, d), Truth.ParseDate(text, Now.AddHours(13)));

    [Theory]
    [InlineData("soonish")]
    [InlineData("Smarch 2024")]
    [InlineData("31 February 2024")]
    [InlineData("2024-13")]
    public void Dates_it_cannot_read_are_refused(string text) =>
        Assert.Throws<ArgumentException>(() => Truth.ParseDate(text, Now));

    // ---- Valid time -----------------------------------------------------------

    [Fact]
    public async Task TrueAt_recall_answers_what_was_true_then_superseded_facts_included()
    {
        var (engine, _, _) = Create();
        var lisbon = await engine.RememberAsync(Ns, "User lives in Lisbon", GraphEdge.Create("user", "lives in", "Lisbon"),
            truth: new TruthWindow(From: Utc(2019)));
        var porto = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"),
            truth: new TruthWindow(From: Utc(2024, 3)));
        Assert.Equal(MemoryStatus.Superseded, lisbon.Node.Status);

        // Now: only the current answer. In 2022: the replaced one. In 2018: neither.
        Assert.Equal([porto.Node.Id], await RecallIdsAsync(engine, "where does the user live"));
        Assert.Equal([lisbon.Node.Id], await RecallIdsAsync(engine, "where does the user live", Utc(2022)));
        Assert.Equal([porto.Node.Id], await RecallIdsAsync(engine, "where does the user live", Utc(2025)));
        Assert.Empty(await RecallIdsAsync(engine, "where does the user live", Utc(2018)));

        // A look at the past doesn't count as a use.
        Assert.Equal(0, lisbon.Node.AccessCount);
    }

    [Fact]
    public async Task A_superseded_fact_with_no_known_start_ends_when_it_was_replaced()
    {
        var (engine, clock, _) = Create();
        var npm = await engine.RememberAsync(Ns, "The build uses npm", GraphEdge.Create("build", "uses", "npm"));
        clock.Advance(TimeSpan.FromDays(30));
        await engine.RememberAsync(Ns, "The build uses bun", GraphEdge.Create("build", "uses", "bun"));

        Assert.Contains(npm.Node.Id, await RecallIdsAsync(engine, "build tool", Now.AddDays(10)));
        Assert.DoesNotContain(npm.Node.Id, await RecallIdsAsync(engine, "build tool", Now.AddDays(31)));
    }

    [Fact]
    public async Task A_historical_fact_never_replaces_the_current_answer()
    {
        var (engine, _, _) = Create();
        var porto = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"));
        var lisbon = await engine.RememberAsync(Ns, "User lived in Lisbon", GraphEdge.Create("user", "lives in", "Lisbon"),
            truth: new TruthWindow(Utc(2019), Utc(2021)));

        Assert.Equal(RememberOutcome.Created, lisbon.Outcome);
        Assert.Equal(MemoryStatus.Active, porto.Node.Status);
        Assert.Equal(MemoryStatus.Superseded, lisbon.Node.Status);
        Assert.Equal("Porto", Assert.Single(await engine.NeighborsAsync(Ns, "user")).Object);
        Assert.Contains(lisbon.Node.Id, await RecallIdsAsync(engine, "lisbon", Utc(2020)));
        Assert.DoesNotContain(lisbon.Node.Id, await RecallIdsAsync(engine, "lisbon"));

        // Stored as history, not a change the briefing should report.
        Assert.Empty((await engine.BriefingAsync(Ns.Owner)).RecentChanges);
    }

    [Fact]
    public async Task Ending_validity_now_retires_the_fact_but_keeps_its_past()
    {
        var (engine, clock, _) = Create();
        var traefik = await engine.RememberAsync(Ns, "We use Traefik as the ingress", GraphEdge.Create("we", "ingress", "Traefik"));
        clock.Advance(TimeSpan.FromDays(10));

        var ended = await engine.EndValidityAsync(Ns.Owner, traefik.Node.Id, reason: "moved to a cloud load balancer");

        Assert.True(ended!.Changed);
        Assert.Equal(MemoryStatus.Superseded, ended.Node.Status);
        Assert.Null(ended.Node.SupersededBy);
        Assert.Equal(clock.GetUtcNow(), ended.Node.TrueUntil);
        Assert.Empty(await engine.NeighborsAsync(Ns, "we"));
        Assert.DoesNotContain(traefik.Node.Id, await RecallIdsAsync(engine, "ingress traefik"));
        Assert.Contains(traefik.Node.Id, await RecallIdsAsync(engine, "ingress traefik", Now.AddDays(5)));

        // Not current any more, so it can't end twice; and nothing ends before it began.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.EndValidityAsync(Ns.Owner, traefik.Node.Id).AsTask());
        var dated = await engine.RememberAsync(Ns, "We run Postgres 16", GraphEdge.Create("we", "database", "Postgres 16"),
            truth: new TruthWindow(From: Utc(2025, 6)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.EndValidityAsync(Ns.Owner, dated.Node.Id, Utc(2024)).AsTask());
    }

    [Fact]
    public async Task A_future_end_keeps_the_fact_current_until_maintenance_finds_it_passed()
    {
        var (engine, clock, _) = Create();
        var contract = await engine.RememberAsync(Ns, "The hosting contract is with Hetzner",
            GraphEdge.Create("hosting contract", "with", "Hetzner"));
        await engine.EndValidityAsync(Ns.Owner, contract.Node.Id, Now.AddDays(30));
        Assert.Equal(MemoryStatus.Active, contract.Node.Status);

        Assert.Empty((await engine.RunMaintenanceAsync(Ns.Owner)).Expired);

        clock.Advance(TimeSpan.FromDays(31));
        var preview = await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { DryRun = true });
        Assert.Single(preview.Expired);
        Assert.Equal(MemoryStatus.Active, contract.Node.Status);

        var report = await engine.RunMaintenanceAsync(Ns.Owner);
        Assert.Equal(contract.Node.Id, Assert.Single(report.Expired).Id);
        Assert.Equal(MemoryStatus.Superseded, contract.Node.Status);
    }

    [Fact]
    public async Task A_restatement_adds_a_truth_window_the_memory_lacked()
    {
        var (engine, _, _) = Create();
        var first = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"));
        var again = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"),
            truth: new TruthWindow(From: Utc(2024, 3)));

        Assert.Equal(RememberOutcome.Refreshed, again.Outcome);
        Assert.Equal(Utc(2024, 3), first.Node.TrueFrom);
    }

    [Fact]
    public async Task TrueAt_and_asOf_are_separate_questions_and_a_window_must_be_ordered()
    {
        var (engine, _, _) = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => engine.RecallAsync(
            Ns, "anything", asOf: Now, filter: new RecallFilter(TrueAt: Now)).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => engine.RememberAsync(
            Ns, "User lives in Porto", truth: new TruthWindow(Utc(2025), Utc(2024))).AsTask());
    }

    [Fact]
    public void A_git_document_and_a_bundle_carry_the_truth_window()
    {
        var node = new MemoryNode
        {
            Id = Guid.NewGuid(), Namespace = Ns, Statement = "User lived in Lisbon",
            Edge = GraphEdge.Create("user", "lives in", "Lisbon"), Embedding = [1f, 0f],
            TrueFrom = Utc(2019), TrueUntil = Utc(2021),
        };

        var viaGit = MemoryNodeDocument.From(node).ToNode();
        var viaBundle = BundleMemory.From(node).ToNode();
        Assert.Equal((node.TrueFrom, node.TrueUntil), (viaGit.TrueFrom, viaGit.TrueUntil));
        Assert.Equal((node.TrueFrom, node.TrueUntil), (viaBundle.TrueFrom, viaBundle.TrueUntil));
    }

    // ---- Duplicates -----------------------------------------------------------

    private static async Task<(RememberResult Kept, RememberResult Dup)> SeedDuplicatesAsync(Engine.OllMemMemoryEngine engine)
    {
        // The seeding reconciler says "unrelated", as memories written before
        // the semantic reconciler would have been stored.
        var kept = await engine.RememberAsync(Ns, "User prefers dark mode in every editor");
        var dup = await engine.RememberAsync(Ns, "User prefers dark mode in every editor.");

        // The more used one is kept (the in-memory store hands back its own nodes).
        kept.Node.AccessCount = 5;
        dup.Node.AccessCount = 2;
        return (kept, dup);
    }

    [Fact]
    public async Task Duplicates_are_found_from_stored_vectors_around_the_memory_a_merge_keeps()
    {
        var (engine, _, _) = Create();
        var (kept, dup) = await SeedDuplicatesAsync(engine);
        await engine.RememberAsync(Ns, "User drinks green tea every morning");

        var cluster = Assert.Single(await engine.FindDuplicatesAsync(Ns));
        Assert.Equal(kept.Node.Id, cluster.Keeper.Id);
        Assert.Equal(dup.Node.Id, Assert.Single(cluster.Duplicates).Node.Id);
        Assert.True(cluster.Duplicates[0].Similarity >= 0.92);
        Assert.Empty(await engine.FindDuplicatesAsync(EngineFactory.UserNamespace(userId: "u2")));
    }

    [Fact]
    public async Task Distinct_relations_and_experience_records_are_never_duplicates()
    {
        var (engine, _, _) = Create();
        await engine.RememberAsync(Ns, "User prefers bun", GraphEdge.Create("user", "prefers", "bun"));
        await engine.RememberAsync(Ns, "User prefers bun", GraphEdge.Create("user", "installs", "bun"));
        await engine.LogAbandonedAsync(Ns, "redis cluster on k8s", "split brain");
        await engine.LogAbandonedAsync(Ns, "redis cluster on k8s nodes", "split brain");

        Assert.Empty(await engine.FindDuplicatesAsync(Ns, threshold: 0.5));
    }

    [Fact]
    public async Task Maintenance_archives_duplicates_into_the_keeper_and_reinstate_undoes_it()
    {
        var (engine, _, _) = Create();
        var (kept, dup) = await SeedDuplicatesAsync(engine);
        var uses = kept.Node.AccessCount + dup.Node.AccessCount;

        var preview = await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { DryRun = true, Reconcile = false });
        Assert.Equal(1, preview.Archived);
        Assert.Equal(MemoryStatus.Active, dup.Node.Status);

        var report = await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { Reconcile = false });
        Assert.Equal(1, report.Archived);
        Assert.Equal(MemoryStatus.Archived, dup.Node.Status);
        Assert.Equal($"duplicate of {kept.Node.Id}", dup.Node.StatusReason);
        Assert.Equal(uses, kept.Node.AccessCount);

        // Done: a second pass finds nothing, and the duplicate can come back.
        Assert.Equal(0, (await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { Reconcile = false })).Archived);
        await engine.ReinstateAsync(Ns.Owner, dup.Node.Id);
        Assert.Equal(MemoryStatus.Active, dup.Node.Status);
    }

    // ---- Reconciler recheck -----------------------------------------------------

    [Fact]
    public async Task Maintenance_holds_contradictions_in_older_pairs_for_review_and_remembers_how_far_it_got()
    {
        var (engine, clock, reconciler) = Create();
        var npm = await engine.RememberAsync(Ns, "User uses npm for every project");
        clock.Advance(TimeSpan.FromMinutes(1));
        var bun = await engine.RememberAsync(Ns, "User switched to bun for every project");
        clock.Advance(TimeSpan.FromMinutes(1));

        // Now the reconciler would call it a confident supersession.
        reconciler.Verdict = candidates => new ReconcileVerdict(
            ReconcileKind.Supersedes, candidates[0].Node.Id, "changed tool", 0.99);
        var before = reconciler.Calls;

        var report = await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { Dedupe = false });

        Assert.Equal(1, report.ReconcilerCalls);
        Assert.True(report.ReconcileComplete);
        var conflict = Assert.Single(report.Conflicts);
        Assert.Equal((npm.Node.Id, bun.Node.Id), (conflict.Older.Id, conflict.Newer.Id));

        // Held, not applied, however confident: nobody wrote anything new.
        Assert.Equal(MemoryStatus.Active, npm.Node.Status);
        Assert.Equal(ConflictState.Pending, npm.Node.Conflict!.State);
        Assert.Single(await engine.ListConflictsAsync(Ns.Owner));

        // The next pass starts from the watermark: nothing new, so no calls.
        Assert.Equal(0, (await engine.RunMaintenanceAsync(Ns.Owner, new MaintenanceOptions { Dedupe = false })).ReconcilerCalls);
        Assert.Equal(before + 1, reconciler.Calls);
    }

    [Fact]
    public async Task A_capped_pass_stops_early_and_the_next_one_carries_on()
    {
        var (engine, clock, reconciler) = Create();
        foreach (var tool in new[] { "npm", "yarn", "pnpm", "bun" })
        {
            await engine.RememberAsync(Ns, $"User installs packages with {tool}");
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        reconciler.Verdict = _ => ReconcileVerdict.Unrelated;
        var options = new MaintenanceOptions { Dedupe = false, MaxReconcileCalls = 2 };

        var first = await engine.RunMaintenanceAsync(Ns.Owner, options);
        Assert.Equal(2, first.ReconcilerCalls);
        Assert.False(first.ReconcileComplete);

        var second = await engine.RunMaintenanceAsync(Ns.Owner, options);
        Assert.Equal(1, second.ReconcilerCalls);
        Assert.True(second.ReconcileComplete);
    }

    [Fact]
    public async Task Maintenance_counts_stale_facts_without_touching_them()
    {
        var (engine, clock, _) = Create();
        var old = await engine.RememberAsync(Ns, "User once tried Arch Linux");
        clock.Advance(TimeSpan.FromDays(120));

        var report = await engine.RunMaintenanceAsync(Ns.Owner);
        Assert.Equal(1, report.StaleCount);
        Assert.Equal(MemoryStatus.Active, old.Node.Status);
    }

    [Fact]
    public async Task The_background_service_runs_a_pass_over_the_whole_store()
    {
        var (engine, _, _) = Create();
        await SeedDuplicatesAsync(engine);
        var service = new MaintenanceService(engine, new MaintenanceServiceOptions(), NullLogger<MaintenanceService>.Instance);

        var report = await service.RunOnceAsync(CancellationToken.None);

        Assert.NotNull(report);
        Assert.Equal(1, report.Archived);
    }
}
