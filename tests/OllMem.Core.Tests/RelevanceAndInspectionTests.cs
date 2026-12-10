using OllMem.Core.Domain;
using OllMem.Core.Retrieval;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

public class RelevanceAndInspectionTests
{
    // ---- Relevance floor ------------------------------------------------------

    [Fact]
    public async Task Min_similarity_drops_results_below_the_floor()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));
        await engine.RememberAsync(ns, "The deploy pipeline runs nightly on Cloud Run",
            GraphEdge.Create("pipeline", "runs on", "Cloud Run"));

        var all = await engine.RecallAsync(ns, "jazz music", topK: 5);
        Assert.Equal(2, all.Count);
        Assert.Contains("jazz", all[0].Node.Statement);

        var between = (all[0].Similarity + all[1].Similarity) / 2;
        var filtered = await engine.RecallAsync(ns, "jazz music", topK: 5, minSimilarity: between);

        var only = Assert.Single(filtered);
        Assert.Contains("jazz", only.Node.Statement);
    }

    [Fact]
    public async Task Configured_floor_applies_and_a_per_call_value_overrides_it()
    {
        var (engine, _, _) = EngineFactory.Create(recall: new RecallOptions { MinSimilarity = 0.99 });
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));

        Assert.Empty(await engine.RecallAsync(ns, "what music does the user like", topK: 5));
        Assert.Single(await engine.RecallAsync(ns, "what music does the user like", topK: 5, minSimilarity: 0));
    }

    [Fact]
    public async Task Floor_reads_raw_similarity_so_decay_never_drops_a_relevant_memory()
    {
        var (engine, clock, _) = EngineFactory.Create(new SoftDecayOptions { Floor = 0.3, HalfLifeDays = 5 });
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));

        var fresh = Assert.Single(await engine.RecallAsync(ns, "jazz music", topK: 1));
        clock.Advance(TimeSpan.FromDays(365));

        // The floor sits just under the raw similarity but far above the decayed final score.
        var floor = fresh.Similarity - 0.01;
        var stale = Assert.Single(await engine.RecallAsync(ns, "jazz music", topK: 1, minSimilarity: floor));
        Assert.True(stale.FinalScore < floor, "the memory is decayed well below the floor");
    }

    [Fact]
    public async Task Min_similarity_outside_zero_to_one_is_rejected()
    {
        var (engine, _, _) = EngineFactory.Create();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await engine.RecallAsync(EngineFactory.UserNamespace(), "anything", minSimilarity: 1.5));
    }

    [Fact]
    public void Invalid_recall_options_are_rejected_at_construction()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineFactory.Create(recall: new RecallOptions { WeakRelativeToTop = 2 }));
    }

    // ---- Weak matches -------------------------------------------------------

    [Fact]
    public async Task Best_result_is_never_a_relative_weak_match()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));
        await engine.RememberAsync(ns, "The deploy pipeline runs nightly on Cloud Run",
            GraphEdge.Create("pipeline", "runs on", "Cloud Run"));

        var results = await engine.RecallAsync(ns, "jazz music", topK: 5);

        Assert.False(results[0].WeakMatch);
        foreach (var r in results)
            Assert.Equal(r.Similarity < results.Max(x => x.Similarity) * 0.75, r.WeakMatch);
    }

    [Fact]
    public async Task Absolute_threshold_flags_weak_matches_and_they_do_not_count_as_access()
    {
        var (engine, _, _) = EngineFactory.Create(recall: new RecallOptions { WeakSimilarity = 1.0 });
        var ns = EngineFactory.UserNamespace();
        var stored = await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));

        // "concert" is in no memory, so this is not an exact-token match, which
        // would never be flagged weak.
        var hit = Assert.Single(await engine.RecallAsync(ns, "jazz concert", topK: 1));

        Assert.False(hit.LexicalMatch);
        Assert.True(hit.WeakMatch);
        var detail = await engine.GetAsync(ns.Owner, stored.Node.Id);
        Assert.Equal(0, detail!.Node.AccessCount);
    }

    [Fact]
    public async Task Strong_matches_still_count_as_access()
    {
        var (engine, _, _) = EngineFactory.Create(recall: new RecallOptions { WeakRelativeToTop = 0 });
        var ns = EngineFactory.UserNamespace();
        var stored = await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));

        var hit = Assert.Single(await engine.RecallAsync(ns, "jazz music", topK: 1));

        Assert.False(hit.WeakMatch);
        Assert.Equal(1, (await engine.GetAsync(ns.Owner, stored.Node.Id))!.Node.AccessCount);
    }

    // ---- Get by id ----------------------------------------------------------

    [Fact]
    public async Task Get_returns_the_supersession_chain_and_validity_window()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var first = await engine.RememberAsync(ns, "User lives in New York", GraphEdge.Create("user", "lives in", "New York"));
        clock.Advance(TimeSpan.FromDays(10));
        var second = await engine.RememberAsync(ns, "User lives in Berlin", GraphEdge.Create("user", "lives in", "Berlin"));

        var old = await engine.GetAsync(ns.Owner, first.Node.Id);
        Assert.NotNull(old);
        Assert.Equal(MemoryStatus.Superseded, old.Node.Status);
        Assert.Equal(second.Node.Id, old.Successor?.Id);
        Assert.Equal(second.Node.CreatedAt, old.ValidTo);
        Assert.Empty(old.Predecessors);

        var current = await engine.GetAsync(ns.Owner, second.Node.Id);
        Assert.NotNull(current);
        Assert.Null(current.ValidTo);
        Assert.Null(current.Successor);
        Assert.Equal(first.Node.Id, Assert.Single(current.Predecessors).Id);
    }

    [Fact]
    public async Task Get_does_not_count_as_an_access()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var stored = await engine.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));

        await engine.GetAsync(ns.Owner, stored.Node.Id);

        Assert.Equal(0, (await engine.GetAsync(ns.Owner, stored.Node.Id))!.Node.AccessCount);
    }

    [Fact]
    public async Task Get_never_crosses_into_an_unlinked_owner()
    {
        var (engine, _, _) = EngineFactory.Create();
        var alice = EngineFactory.UserNamespace("alice");
        var stored = await engine.RememberAsync(alice, "Alice's secret", GraphEdge.Create("alice", "has", "secret"));

        Assert.Null(await engine.GetAsync("mallory", stored.Node.Id));
        Assert.Null(await engine.GetAsync("alice", Guid.NewGuid()));
        Assert.NotNull(await engine.GetAsync("ALICE", stored.Node.Id));
    }

    [Fact]
    public async Task Get_follows_owner_links_only_when_asked_to()
    {
        var (engine, _, _) = EngineFactory.Create(ownerLinks: new InMemoryOwnerLinkStore());
        var laptop = EngineFactory.UserNamespace("laptop");
        var stored = await engine.RememberAsync(laptop, "Deploys run on Cloud Run", GraphEdge.Create("deploys", "run on", "Cloud Run"));
        await engine.LinkOwnersAsync("laptop", "desktop");

        Assert.NotNull(await engine.GetAsync("desktop", stored.Node.Id));
        Assert.Null(await engine.GetAsync("desktop", stored.Node.Id, includeLinkedOwners: false));
    }

    // ---- List and stats -----------------------------------------------------

    [Fact]
    public async Task List_pages_newest_first_and_filters_by_status()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User lives in New York", GraphEdge.Create("user", "lives in", "New York"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await engine.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await engine.RememberAsync(ns, "User lives in Berlin", GraphEdge.Create("user", "lives in", "Berlin"));

        var first = await engine.ListAsync(ns, limit: 2);
        Assert.Equal(3, first.Total);
        Assert.Equal(["User lives in Berlin", "User likes jazz"], first.Items.Select(n => n.Statement));

        var second = await engine.ListAsync(ns, offset: 2, limit: 2);
        Assert.Equal("User lives in New York", Assert.Single(second.Items).Statement);

        var superseded = await engine.ListAsync(ns, MemoryStatus.Superseded);
        Assert.Equal(1, superseded.Total);
        Assert.Equal("User lives in New York", superseded.Items[0].Statement);

        Assert.Equal(0, (await engine.ListAsync(EngineFactory.UserNamespace(userId: "other"))).Total);
    }

    [Fact]
    public async Task Stats_count_by_status_per_namespace_including_linked_owners()
    {
        var (engine, _, _) = EngineFactory.Create(ownerLinks: new InMemoryOwnerLinkStore());
        var user = EngineFactory.UserNamespace("laptop");
        var agent = EngineFactory.AgentNamespace("desktop");
        await engine.RememberAsync(user, "User lives in New York", GraphEdge.Create("user", "lives in", "New York"));
        await engine.RememberAsync(user, "User lives in Berlin", GraphEdge.Create("user", "lives in", "Berlin"));
        await engine.RememberAsync(agent, "Builds use dotnet 10", GraphEdge.Create("builds", "use", "dotnet 10"));
        await engine.RememberAsync(EngineFactory.UserNamespace("stranger"), "Unrelated", GraphEdge.Create("x", "y", "z"));

        Assert.Single(await engine.StatsAsync("laptop"));

        await engine.LinkOwnersAsync("laptop", "desktop");
        var stats = await engine.StatsAsync("laptop");

        Assert.Equal(2, stats.Count);
        var userStats = stats.Single(s => s.Namespace == user);
        Assert.Equal((1, 1, 0, 2), (userStats.Active, userStats.Superseded, userStats.Consolidated, userStats.Total));
        Assert.Equal(1, stats.Single(s => s.Namespace == agent).Active);
        Assert.Single(await engine.StatsAsync("laptop", includeLinkedOwners: false));
    }
}
