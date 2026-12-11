using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Portability;
using OllMem.Core.Reconciliation;
using OllMem.Storage.Git;

namespace OllMem.Core.Tests;

/// <summary>
/// The conflict review queue (roadmap 3.2): supersessions are recorded with
/// their confidence, unsure ones are held as pending with both memories
/// current, and a review can confirm, undo, archive or reopen each pair.
/// </summary>
public sealed class ConflictQueueTests
{
    private static readonly Namespace Ns = EngineFactory.UserNamespace();

    // The offline embedder scores rephrasings low, so a wide band keeps every
    // earlier memory a candidate and these tests about what happens to a verdict.
    private static ReconciliationOptions Band(double autoSupersede = 0.8) => new()
    {
        DuplicateSimilarity = 0.99,
        CandidateSimilarity = 0.0,
        AutoSupersedeConfidence = autoSupersede,
    };

    /// <summary>Judges every new note to supersede the nearest current memory, with a fixed confidence.</summary>
    private sealed class Supersedes(double confidence) : IFactReconciler
    {
        public ValueTask<ReconcileVerdict> ReconcileAsync(
            string statement, GraphEdge edge, IReadOnlyList<(MemoryNode Node, double Similarity)> candidates,
            CancellationToken ct = default)
        {
            var target = candidates.Select(c => c.Node).FirstOrDefault(n => n.Status.IsCurrent());
            return ValueTask.FromResult(target is null
                ? ReconcileVerdict.Unrelated
                : new ReconcileVerdict(ReconcileKind.Supersedes, target.Id, "changed tool", confidence));
        }
    }

    private static (Engine.OllMemMemoryEngine Engine, TestClock Clock, IAuditLog Audit) Create(double confidence) =>
        EngineFactory.Create(reconciler: new Supersedes(confidence), reconciliation: Band());

    private static async Task<(RememberResult Older, RememberResult Newer)> PairAsync(
        Engine.OllMemMemoryEngine engine, TestClock clock)
    {
        var older = await engine.RememberAsync(Ns, "User uses npm for every project");
        clock.Advance(TimeSpan.FromMinutes(5));
        var newer = await engine.RememberAsync(Ns, "User switched to bun for every project");
        return (older, newer);
    }

    private static async Task<bool> IsInRecallAsync(Engine.OllMemMemoryEngine engine, Guid id) =>
        (await engine.RecallAsync(Ns, "which package manager does the user use", topK: 10))
        .Any(r => r.Node.Id == id);

    // ---- Recording ----------------------------------------------------------

    [Fact]
    public async Task An_unsure_supersession_keeps_both_current_and_waits_in_the_queue()
    {
        var (engine, clock, audit) = Create(confidence: 0.55);
        var (older, newer) = await PairAsync(engine, clock);

        Assert.Equal(RememberOutcome.Contested, newer.Outcome);
        Assert.Equal(older.Node.Id, newer.ContestedId);
        Assert.Null(newer.SupersededId);
        Assert.Equal(MemoryStatus.Active, older.Node.Status);
        Assert.True(await IsInRecallAsync(engine, older.Node.Id));

        var conflict = Assert.Single(await engine.ListConflictsAsync(Ns.Owner));
        Assert.Equal(older.Node.Id, conflict.Older.Id);
        Assert.Equal(newer.Node.Id, conflict.Newer.Id);
        Assert.Equal(new ConflictRecord(newer.Node.Id, 0.55, ConflictState.Pending, "semantic: changed tool", clock.GetUtcNow()),
            conflict.Record);

        Assert.Contains(await audit.ReadAsync(), e =>
            e.Action == AuditAction.Conflict && e.NodeId == older.Node.Id && e.Detail.Contains("held for review"));
    }

    [Fact]
    public async Task A_confident_supersession_is_applied_and_recorded_but_not_pending()
    {
        var (engine, clock, _) = Create(confidence: 0.9);
        var (older, newer) = await PairAsync(engine, clock);

        Assert.Equal(RememberOutcome.Superseded, newer.Outcome);
        Assert.Equal(MemoryStatus.Superseded, older.Node.Status);
        Assert.Equal(ConflictState.Applied, older.Node.Conflict!.State);
        Assert.Equal(0.9, older.Node.Conflict.Confidence);

        Assert.Empty(await engine.ListConflictsAsync(Ns.Owner));
        Assert.Single(await engine.ListConflictsAsync(Ns.Owner, ConflictState.Applied));
        Assert.Single(await engine.ListConflictsAsync(Ns.Owner, state: null));
    }

    [Fact]
    public async Task An_exact_relation_supersession_is_recorded_with_full_confidence()
    {
        var (engine, _, _) = EngineFactory.Create();
        var older = await engine.RememberAsync(Ns, "User lives in Lisbon", GraphEdge.Create("user", "lives in", "Lisbon"));
        var newer = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"));

        Assert.Equal(RememberOutcome.Superseded, newer.Outcome);
        Assert.Equal(ConflictState.Applied, older.Node.Conflict!.State);
        Assert.Equal(Conflicts.RelationConfidence, older.Node.Conflict.Confidence);
        Assert.Equal(newer.Node.Id, older.Node.Conflict.With);
    }

    [Fact]
    public async Task A_recurring_dead_end_is_a_new_version_not_a_conflict()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var first = await engine.LogAbandonedAsync(Ns, "redis cluster on k8s", "split brain");
        clock.Advance(TimeSpan.FromDays(1));
        var again = await engine.LogAbandonedAsync(Ns, "redis cluster on k8s", "split brain");

        Assert.Equal(RememberOutcome.Superseded, again.Outcome);
        Assert.Null(first.Node.Conflict);
        Assert.Empty(await engine.ListConflictsAsync(Ns.Owner, state: null));
    }

    [Fact]
    public async Task Auto_supersede_threshold_zero_applies_every_supersession()
    {
        var (engine, clock, _) = EngineFactory.Create(reconciler: new Supersedes(0.01), reconciliation: Band(autoSupersede: 0));
        var (older, newer) = await PairAsync(engine, clock);

        Assert.Equal(RememberOutcome.Superseded, newer.Outcome);
        Assert.Equal(MemoryStatus.Superseded, older.Node.Status);
    }

    // ---- Resolving ----------------------------------------------------------

    [Fact]
    public async Task Supersedes_retires_a_pending_older_memory_and_is_idempotent()
    {
        var (engine, clock, audit) = Create(confidence: 0.5);
        var (older, newer) = await PairAsync(engine, clock);

        // The ids may come in either order.
        var result = await engine.ResolveConflictAsync(Ns.Owner, newer.Node.Id, older.Node.Id, ConflictResolution.Supersedes, "user confirmed");

        Assert.NotNull(result);
        Assert.True(result.Changed);
        Assert.Equal(ConflictState.Pending, result.PreviousState);
        Assert.Equal(ConflictState.Confirmed, result.Conflict.Record.State);
        Assert.Equal(MemoryStatus.Superseded, result.Conflict.Older.Status);
        Assert.Equal(newer.Node.Id, result.Conflict.Older.SupersededBy);
        Assert.False(await IsInRecallAsync(engine, older.Node.Id));
        Assert.Contains(await audit.ReadAsync(), e =>
            e.Action == AuditAction.Conflict && e.Detail.Contains("pending -> confirmed") && e.Detail.Contains("user confirmed"));

        var again = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.Supersedes);
        Assert.False(again!.Changed);
    }

    [Theory]
    [InlineData(ConflictResolution.BothValid, ConflictState.BothValid)]
    [InlineData(ConflictResolution.FalsePositive, ConflictState.FalsePositive)]
    public async Task Both_valid_and_false_positive_undo_an_applied_supersession(
        ConflictResolution resolution, ConflictState expected)
    {
        var (engine, clock, audit) = Create(confidence: 0.95);
        var (older, newer) = await PairAsync(engine, clock);
        Assert.Equal(MemoryStatus.Superseded, older.Node.Status);

        var result = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, resolution);

        var restored = result!.Conflict.Older;
        Assert.Equal(expected, result.Conflict.Record.State);
        Assert.Equal(ConflictState.Applied, result.PreviousState);
        Assert.Equal(MemoryStatus.Active, restored.Status);
        Assert.Null(restored.SupersededBy);
        Assert.Null(restored.RetiredAt);
        Assert.Equal(MemoryStatus.Active, result.Conflict.Newer.Status);
        Assert.True(await IsInRecallAsync(engine, older.Node.Id));
        Assert.Contains(await audit.ReadAsync(), e => e.Detail.Contains("supersession undone"));
    }

    [Fact]
    public async Task Undoing_a_relation_supersession_is_refused_while_the_newer_memory_holds_the_relation()
    {
        var (engine, _, _) = EngineFactory.Create();
        var older = await engine.RememberAsync(Ns, "User lives in Lisbon", GraphEdge.Create("user", "lives in", "Lisbon"));
        var newer = await engine.RememberAsync(Ns, "User lives in Porto", GraphEdge.Create("user", "lives in", "Porto"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.BothValid).AsTask());
        Assert.Contains("holds the relation", ex.Message);
        Assert.Equal(MemoryStatus.Superseded, older.Node.Status);

        // Both wrong needs no relation check: both leave the graph.
        var result = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.BothWrong);
        Assert.Equal(MemoryStatus.Archived, result!.Conflict.Older.Status);
        Assert.Equal(MemoryStatus.Archived, result.Conflict.Newer.Status);
        Assert.Empty(await engine.NeighborsAsync(Ns, "user"));
    }

    [Fact]
    public async Task Both_wrong_archives_both_and_reopening_then_needs_a_reinstate()
    {
        var (engine, clock, _) = Create(confidence: 0.5);
        var (older, newer) = await PairAsync(engine, clock);

        var result = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.BothWrong);
        Assert.Equal(ConflictState.BothWrong, result!.Conflict.Record.State);
        Assert.Equal(MemoryStatus.Archived, result.Conflict.Older.Status);
        Assert.Equal(MemoryStatus.Archived, result.Conflict.Newer.Status);
        Assert.False(await IsInRecallAsync(engine, older.Node.Id));
        Assert.False(await IsInRecallAsync(engine, newer.Node.Id));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.Reopened).AsTask());
        Assert.Contains("ollmem_reinstate", ex.Message);

        await engine.ReinstateAsync(Ns.Owner, older.Node.Id);
        await engine.ReinstateAsync(Ns.Owner, newer.Node.Id);
        var reopened = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.Reopened);
        Assert.Equal(ConflictState.Pending, reopened!.Conflict.Record.State);
        Assert.Single(await engine.ListConflictsAsync(Ns.Owner));
    }

    [Fact]
    public async Task Reopening_an_applied_supersession_makes_it_pending_with_both_current()
    {
        var (engine, clock, _) = Create(confidence: 0.95);
        var (older, newer) = await PairAsync(engine, clock);

        var result = await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.Reopened);

        Assert.Equal(ConflictState.Pending, result!.Conflict.Record.State);
        Assert.Equal(MemoryStatus.Active, result.Conflict.Older.Status);
        Assert.Single(await engine.ListConflictsAsync(Ns.Owner));
        Assert.True(await IsInRecallAsync(engine, older.Node.Id));
    }

    [Fact]
    public async Task Resolving_refuses_pairs_with_no_recorded_conflict_and_hides_other_owners()
    {
        var (engine, clock, _) = Create(confidence: 0.5);
        var (older, newer) = await PairAsync(engine, clock);
        // In another namespace, so the reconciler never pairs it with either.
        var stranger = await engine.RememberAsync(EngineFactory.UserNamespace(userId: "u2"), "User drinks green tea");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, stranger.Node.Id, ConflictResolution.BothValid).AsTask());

        Assert.Null(await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, Guid.NewGuid(), ConflictResolution.BothValid));
        Assert.Null(await engine.ResolveConflictAsync("someone-else", older.Node.Id, newer.Node.Id, ConflictResolution.BothValid));
        Assert.Empty(await engine.ListConflictsAsync("someone-else"));
    }

    [Fact]
    public async Task A_memory_a_person_rejected_is_not_brought_back_by_a_review()
    {
        var (engine, clock, _) = Create(confidence: 0.95);
        var (older, newer) = await PairAsync(engine, clock);
        await engine.RejectAsync(older.Node.Id, "never true");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.BothValid).AsTask());
        Assert.Contains("rejected", ex.Message);
        Assert.Empty(await engine.ListConflictsAsync(Ns.Owner, state: null));
    }

    [Fact]
    public async Task Forgetting_either_side_drops_the_pair_from_the_queue()
    {
        var (engine, clock, _) = Create(confidence: 0.5);
        var (_, newer) = await PairAsync(engine, clock);

        await engine.ForgetAsync(Ns.Owner, newer.Node.Id);
        Assert.Empty(await engine.ListConflictsAsync(Ns.Owner, state: null));
    }

    [Fact]
    public async Task The_briefing_lists_pending_conflicts_with_both_ids()
    {
        var (engine, clock, _) = Create(confidence: 0.5);
        var (older, newer) = await PairAsync(engine, clock);

        var briefing = await engine.BriefingAsync(Ns.Owner);
        Assert.Equal(1, briefing.ConflictCount);
        var text = briefing.ToText();
        Assert.Contains("Conflicts awaiting review", text);
        Assert.Contains($"[{older.Node.Id} / {newer.Node.Id}]", text);

        await engine.ResolveConflictAsync(Ns.Owner, older.Node.Id, newer.Node.Id, ConflictResolution.BothValid);
        Assert.Equal(0, (await engine.BriefingAsync(Ns.Owner)).ConflictCount);
    }

    // ---- Parsing ------------------------------------------------------------

    [Theory]
    [InlineData("supersedes", ConflictResolution.Supersedes)]
    [InlineData("both_valid", ConflictResolution.BothValid)]
    [InlineData("Both-Wrong", ConflictResolution.BothWrong)]
    [InlineData("FalsePositive", ConflictResolution.FalsePositive)]
    [InlineData("reopen", ConflictResolution.Reopened)]
    public void Resolutions_parse_in_every_spelling(string value, ConflictResolution expected) =>
        Assert.Equal(expected, Conflicts.ParseResolution(value));

    [Fact]
    public void Unknown_resolutions_and_states_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Conflicts.ParseResolution("maybe"));
        Assert.Throws<ArgumentException>(() => Conflicts.ParseStateFilter("open"));
        Assert.Null(Conflicts.ParseStateFilter("all"));
        Assert.Equal(ConflictState.BothValid, Conflicts.ParseStateFilter("both_valid"));
    }

    // ---- Sync and portability ----------------------------------------------

    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static MemoryNodeDocument Doc(Guid id, MemoryStatus status, DateTimeOffset? retiredAt, Guid? supersededBy,
        ConflictRecord? conflict, DateTimeOffset? updatedAt) =>
        new(id, "owner", MemoryScope.User, "u1", "User uses npm", "user", "note", "User uses npm",
            Convert.ToBase64String(new byte[16]), null, Epoch, Epoch, 0, status, supersededBy, retiredAt,
            UpdatedAt: updatedAt, Conflict: conflict);

    [Fact]
    public void A_git_merge_keeps_a_review_that_undid_the_supersession_after_it_happened()
    {
        var id = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var applied = new ConflictRecord(newer, 0.9, ConflictState.Applied, "changed tool", Epoch.AddHours(1));

        // Machine A superseded it; machine B pulled that, then a review undid it.
        var retired = Doc(id, MemoryStatus.Superseded, Epoch.AddHours(1), newer, applied, null);
        var reversed = Doc(id, MemoryStatus.Active, null, null, applied with { State = ConflictState.BothValid }, Epoch.AddHours(2));

        foreach (var merged in new[] { MemoryNodeDocument.Merge(retired, reversed), MemoryNodeDocument.Merge(reversed, retired) })
        {
            Assert.Equal(MemoryStatus.Active, merged.Status);
            Assert.Null(merged.SupersededBy);
            Assert.Null(merged.RetiredAt);
            Assert.Equal(ConflictState.BothValid, merged.Conflict!.State);
        }
    }

    [Fact]
    public void A_git_merge_keeps_a_retirement_made_after_the_review()
    {
        var id = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var pending = new ConflictRecord(newer, 0.5, ConflictState.Pending, "changed tool", Epoch.AddHours(1));

        // B still has it pending; A confirmed it later, which retired it.
        var held = Doc(id, MemoryStatus.Active, null, null, pending, Epoch.AddHours(1));
        var confirmed = Doc(id, MemoryStatus.Superseded, Epoch.AddHours(3), newer,
            pending with { State = ConflictState.Confirmed }, Epoch.AddHours(3));

        foreach (var merged in new[] { MemoryNodeDocument.Merge(held, confirmed), MemoryNodeDocument.Merge(confirmed, held) })
        {
            Assert.Equal(MemoryStatus.Superseded, merged.Status);
            Assert.Equal(newer, merged.SupersededBy);
            Assert.Equal(ConflictState.Confirmed, merged.Conflict!.State);
        }
    }

    [Fact]
    public void A_git_document_and_a_bundle_carry_the_conflict()
    {
        var node = Doc(Guid.NewGuid(), MemoryStatus.Active, null, null,
            new ConflictRecord(Guid.NewGuid(), 0.42, ConflictState.Pending, "changed tool", Epoch), Epoch).ToNode();

        Assert.Equal(node.Conflict, MemoryNodeDocument.From(node).ToNode().Conflict);
        Assert.Equal(node.Conflict, BundleMemory.From(node).ToNode().Conflict);
    }
}
