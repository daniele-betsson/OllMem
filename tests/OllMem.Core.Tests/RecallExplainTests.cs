using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Tests;

public class RecallExplainTests
{
    [Fact]
    public async Task Why_reports_each_recall_with_its_rank_and_score_breakdown()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var jazz = (await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"))).Node;
        await engine.RememberAsync(ns, "The deploy pipeline runs nightly", GraphEdge.Create("pipeline", "runs", "nightly"));

        var first = await engine.RecallAsync(ns, "jazz music", topK: 2);
        clock.Advance(TimeSpan.FromMinutes(5));
        await engine.RecallAsync(ns, "What   MUSIC does the user like?", topK: 2);

        var why = await engine.WhyAsync(ns.Owner, jazz.Id);

        Assert.NotNull(why);
        Assert.Equal(2, why.TimesRecalled);
        Assert.Equal(2, why.Traces.Count);
        Assert.True(why.Traces[0].At > why.Traces[1].At, "newest first");

        var traced = why.Traces[1];
        var scored = first.Single(s => s.Node.Id == jazz.Id);
        Assert.Equal(1, traced.Rank);
        Assert.Equal(Math.Round(scored.Similarity, 4), traced.Similarity, 4);
        Assert.Equal(Math.Round(scored.FinalScore, 4), traced.FinalScore, 4);
        Assert.Equal(1.0, traced.NamespaceAffinity);
        Assert.NotEqual(why.Traces[0].TraceId, traced.TraceId);
    }

    [Fact]
    public async Task Why_filters_by_query_digest_ignoring_case_and_spacing()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var jazz = (await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"))).Node;

        await engine.RecallAsync(ns, "jazz music", topK: 1);
        await engine.RecallAsync(ns, "favourite genre", topK: 1);

        var why = await engine.WhyAsync(ns.Owner, jazz.Id, query: "  JAZZ   music ");

        Assert.NotNull(why);
        var only = Assert.Single(why.Traces);
        Assert.Equal(RecallTrace.DigestQuery("jazz music"), only.QueryDigest);
        Assert.Equal(why.QueryDigest, only.QueryDigest);
    }

    [Fact]
    public async Task The_audit_log_keeps_a_digest_of_the_query_never_its_text()
    {
        var (engine, _, audit) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"));

        await engine.RecallAsync(ns, "does the user enjoy saxophone records", topK: 1);

        var entries = await audit.ReadAsync();
        Assert.Contains(entries, e => e.Action == AuditAction.Access && e.Detail.Contains("trace="));
        Assert.DoesNotContain(entries, e => e.Detail.Contains("saxophone"));
        Assert.True(await audit.VerifyAsync());
    }

    [Fact]
    public async Task Historical_and_weak_recalls_are_traced_without_counting_as_use()
    {
        var (engine, clock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var jazz = (await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"))).Node;
        var at = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromDays(1));

        await engine.RecallAsync(ns, "jazz music", topK: 1, asOf: at.AddMinutes(1));

        var why = await engine.WhyAsync(ns.Owner, jazz.Id);
        var trace = Assert.Single(why!.Traces);
        Assert.Equal(at.AddMinutes(1), trace.AsOf);
        Assert.Equal(0, why.Node.AccessCount);
    }

    [Fact]
    public async Task Why_hides_memories_of_other_owners_and_counts_untraced_recalls()
    {
        var (engine, _, audit) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var jazz = (await engine.RememberAsync(ns, "User likes jazz music", GraphEdge.Create("user", "likes", "jazz"))).Node;

        // An access entry written before traces existed.
        await audit.AppendAsync(AuditAction.Access, ns, jazz.Id, "recalled");

        Assert.Null(await engine.WhyAsync("someone-else", jazz.Id));
        var why = await engine.WhyAsync(ns.Owner, jazz.Id);
        Assert.Equal(1, why!.TimesRecalled);
        Assert.Empty(why.Traces);
    }

    [Fact]
    public void Old_style_and_other_access_details_do_not_parse_as_traces()
    {
        Assert.Null(RecallTrace.TryParse(DateTimeOffset.UtcNow, "recalled"));
        Assert.Null(RecallTrace.TryParse(DateTimeOffset.UtcNow, "duplicate fact refreshed"));
    }
}

public class ApiRecallExplainTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Why_endpoint_explains_a_recall_and_404s_for_strangers()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var remember = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "User likes jazz music",
            subject = "user", predicate = "likes", @object = "jazz",
        });
        var id = (await remember.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory").GetProperty("id").GetGuid();
        (await _client.PostAsJsonAsync("/v1/recall", new { owner, scope = "user", scopeId = "u1", query = "jazz" }))
            .EnsureSuccessStatusCode();

        var res = await _client.PostAsJsonAsync($"/v1/memories/{id}/why", new { owner, query = "jazz" });
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("timesRecalled").GetInt32());
        Assert.Equal(1, json.GetProperty("recalls")[0].GetProperty("rank").GetInt32());

        var stranger = await _client.PostAsJsonAsync($"/v1/memories/{id}/why", new { owner = "someone-else" });
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
    }
}
