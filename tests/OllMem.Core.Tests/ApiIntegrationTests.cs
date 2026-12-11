using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using OllMem.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace OllMem.Core.Tests;

public class ApiIntegrationTests : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client;
    private readonly OfflineFactory _factory;

    public ApiIntegrationTests(OfflineFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    /// <summary>
    /// Pins the deterministic offline components so results don't depend on
    /// whether the developer machine happens to run an Ollama server.
    /// </summary>
    public sealed class OfflineFactory : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllMem:Ollama:Enabled"] = "false"
            }));
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public async Task Conflicts_are_listed_and_resolved_over_rest()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        async Task<Guid> Remember(string statement, string city)
        {
            var res = await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope = "user", scopeId = "u1", statement, subject = "user", predicate = "lives in", @object = city,
            });
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory").GetProperty("id").GetGuid();
        }

        var older = await Remember("User lives in Lisbon", "Lisbon");
        var newer = await Remember("User lives in Porto", "Porto");

        // A relation supersession is applied, so the default (pending) list is empty.
        var pending = await _client.GetFromJsonAsync<JsonElement>($"/v1/conflicts?owner={owner}");
        Assert.Equal(0, pending.GetProperty("count").GetInt32());

        var applied = await _client.GetFromJsonAsync<JsonElement>($"/v1/conflicts?owner={owner}&state=applied");
        var conflict = Assert.Single(applied.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(older, conflict.GetProperty("older").GetProperty("id").GetGuid());
        Assert.Equal(newer, conflict.GetProperty("newer").GetProperty("id").GetGuid());
        Assert.Equal(1.0, conflict.GetProperty("confidence").GetDouble());

        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.GetAsync($"/v1/conflicts?owner={owner}&state=open")).StatusCode);

        // Undoing it would leave two current answers to one relation.
        var refused = await _client.PostAsJsonAsync("/v1/conflicts/resolve", new { owner, idA = older, idB = newer, outcome = "both_valid" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        var bad = await _client.PostAsJsonAsync("/v1/conflicts/resolve", new { owner, idA = older, idB = newer, outcome = "maybe" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var unknown = await _client.PostAsJsonAsync("/v1/conflicts/resolve", new { owner, idA = older, idB = Guid.NewGuid(), outcome = "both_wrong" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var resolved = await _client.PostAsJsonAsync("/v1/conflicts/resolve", new { owner, idA = newer, idB = older, outcome = "both_wrong", reason = "user moved away" });
        resolved.EnsureSuccessStatusCode();
        var body = await resolved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("changed").GetBoolean());
        Assert.Equal("applied", body.GetProperty("previousState").GetString());
        Assert.Equal("both_wrong", body.GetProperty("conflict").GetProperty("state").GetString());
        Assert.Equal("Archived", body.GetProperty("conflict").GetProperty("older").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Truth_windows_end_validity_and_maintenance_over_rest()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var remember = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "We use Traefik as the ingress",
            subject = "we", predicate = "ingress", @object = "Traefik", trueFrom = "March 2024",
        });
        remember.EnsureSuccessStatusCode();
        var memory = (await remember.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory");
        var id = memory.GetProperty("id").GetGuid();
        Assert.Equal(new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero), memory.GetProperty("trueFrom").GetDateTimeOffset());

        var badDate = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "x", trueFrom = "soonish",
        });
        Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);

        var ended = await _client.PostAsJsonAsync($"/v1/memories/{id}/end", new { owner, at = "2025-06-01", reason = "moved" });
        ended.EnsureSuccessStatusCode();
        Assert.Equal("Superseded", (await ended.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory").GetProperty("status").GetString());

        async Task<int> Recall(string? trueAt) =>
            (await (await _client.PostAsJsonAsync("/v1/recall", new
            {
                owner, scope = "user", scopeId = "u1", query = "ingress traefik", trueAt,
            })).Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength();

        Assert.Equal(0, await Recall(null));
        Assert.Equal(1, await Recall("2024-12"));
        Assert.Equal(0, await Recall("2023"));

        var duplicates = await _client.GetFromJsonAsync<JsonElement>($"/v1/duplicates?owner={owner}&scope=user&scopeId=u1");
        Assert.Equal(0, duplicates.GetProperty("count").GetInt32());

        var maintenance = await _client.PostAsJsonAsync("/v1/maintenance", new { owner, dryRun = true });
        maintenance.EnsureSuccessStatusCode();
        Assert.True((await maintenance.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dryRun").GetBoolean());

        var bad = await _client.PostAsJsonAsync("/v1/maintenance", new { owner, duplicateSimilarity = 3.0 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Health_returns_ok()
    {
        var res = await _client.GetAsync("/health");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Remember_then_recall_roundtrip()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        var remember = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner,
            scope = "user",
            scopeId = "u1",
            statement = "User lives in San Francisco",
            subject = "user",
            predicate = "lives in",
            @object = "San Francisco"
        });
        remember.EnsureSuccessStatusCode();

        var recall = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner,
            scope = "user",
            scopeId = "u1",
            query = "where does the user live",
            topK = 3
        });
        recall.EnsureSuccessStatusCode();

        var results = await recall.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(results.GetArrayLength() >= 1);
        Assert.Contains("San Francisco",
            results[0].GetProperty("memory").GetProperty("statement").GetString());
    }

    [Fact]
    public async Task Extract_stores_facts_and_resolves_conflict()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        object Body(string t) => new { owner, scope = "user", scopeId = "u1", transcript = t };

        await _client.PostAsJsonAsync("/v1/extract", Body("User: I live in NY."));
        await _client.PostAsJsonAsync("/v1/extract", Body("User: I moved to SF."));

        var neighbors = await _client.GetAsync(
            $"/v1/neighbors?owner={owner}&scope=user&scopeId=u1&subject=user&predicate=lives%20in");
        neighbors.EnsureSuccessStatusCode();

        var edges = await neighbors.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, edges.GetArrayLength());
        Assert.Equal("SF", edges[0].GetProperty("object").GetString());
    }

    [Fact]
    public async Task Audit_chain_is_intact()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "User likes tea"
        });

        var audit = await _client.GetAsync("/v1/audit");
        audit.EnsureSuccessStatusCode();
        var json = await audit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("chainIntact").GetBoolean());
    }

    [Fact]
    public async Task Missing_owner_is_rejected()
    {
        var res = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner = "", scope = "user", scopeId = "u1", query = "x"
        });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Graph_returns_entities_and_memory_edges()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        object Fact(string statement, string predicate, string @object) => new
        {
            owner, scope = "user", scopeId = "u1",
            statement, subject = "user", predicate, @object
        };

        await _client.PostAsJsonAsync("/v1/remember", Fact("User lives in San Francisco", "lives in", "San Francisco"));
        await _client.PostAsJsonAsync("/v1/remember", Fact("User works at Acme", "works at", "Acme"));

        var res = await _client.GetAsync($"/v1/graph?owner={owner}&scope=user&scopeId=u1");
        res.EnsureSuccessStatusCode();

        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("namespaces").GetArrayLength());
        Assert.Equal(2, json.GetProperty("edges").GetArrayLength());
        // Entities: user, San Francisco, Acme.
        Assert.Equal(3, json.GetProperty("nodes").GetArrayLength());

        var user = json.GetProperty("nodes").EnumerateArray()
            .Single(n => n.GetProperty("id").GetString() == "user");
        Assert.Equal(2, user.GetProperty("degree").GetInt32());
    }

    [Fact]
    public async Task Graph_without_parameters_spans_all_namespaces()
    {
        var ownerA = $"owner-{Guid.NewGuid():N}";
        var ownerB = $"owner-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner = ownerA, scope = "user", scopeId = "u1",
            statement = "A likes tea", subject = "user", predicate = "likes", @object = "tea"
        });
        await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner = ownerB, scope = "agent", scopeId = "bot",
            statement = "B likes coffee", subject = "user", predicate = "likes", @object = "coffee"
        });

        var res = await _client.GetAsync("/v1/graph");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();

        var keys = json.GetProperty("namespaces").EnumerateArray()
            .Select(n => n.GetProperty("key").GetString()).ToList();
        Assert.Contains($"{ownerA}/user/u1", keys);
        Assert.Contains($"{ownerB}/agent/bot", keys);

        // Entities never merge across namespaces: each owner keeps its own "user".
        var userNodes = json.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("id").GetString() == "user")
            .Select(n => n.GetProperty("ns").GetString()).ToList();
        Assert.Contains($"{ownerA}/user/u1", userNodes);
        Assert.Contains($"{ownerB}/agent/bot", userNodes);

        // Every edge is tagged with its namespace so the UI can filter.
        Assert.All(json.GetProperty("edges").EnumerateArray(),
            e => Assert.False(string.IsNullOrEmpty(e.GetProperty("ns").GetString())));
    }

    [Fact]
    public async Task Graph_reports_owner_links_and_reachability_from_a_viewpoint()
    {
        var laptop = $"laptop-{Guid.NewGuid():N}";
        var desktop = $"desktop-{Guid.NewGuid():N}";
        var stranger = $"stranger-{Guid.NewGuid():N}";

        foreach (var (owner, scope, scopeId) in new[]
                 { (laptop, "user", "u1"), (laptop, "agent", "a1"), (desktop, "user", "u1"), (stranger, "user", "u1") })
        {
            await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope, scopeId,
                statement = "likes tea", subject = "user", predicate = "likes", @object = "tea"
            });
        }

        // Linking is engine-side only — the HTTP API deliberately exposes no
        // endpoint for it, so drive it through the host's own engine instance.
        var engine = _factory.Services.GetRequiredService<IMemoryEngine>();
        await engine.LinkOwnersAsync(laptop, desktop);

        var res = await _client.GetAsync($"/v1/graph?fromOwner={laptop}&fromScope=user&fromScopeId=u1");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();

        var pairs = json.GetProperty("ownerLinks").EnumerateArray()
            .Select(l => (l.GetProperty("ownerA").GetString(), l.GetProperty("ownerB").GetString()))
            .ToList();
        Assert.Contains(pairs, p => p == OrderedPair(laptop, desktop));

        var byKey = json.GetProperty("namespaces").EnumerateArray()
            .ToDictionary(n => n.GetProperty("key").GetString()!, n => n.GetProperty("affinity"));

        // The viewpoint itself, a sibling scope, a linked owner, and a stranger.
        Assert.Equal(1.0, byKey[$"{laptop}/user/u1"].GetDouble());
        Assert.Equal(0.75, byKey[$"{laptop}/agent/a1"].GetDouble());
        Assert.Equal(0.9, byKey[$"{desktop}/user/u1"].GetDouble());
        Assert.Equal(JsonValueKind.Null, byKey[$"{stranger}/user/u1"].ValueKind);
    }

    [Fact]
    public async Task Graph_without_a_viewpoint_leaves_affinity_unset()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1",
            statement = "likes tea", subject = "user", predicate = "likes", @object = "tea"
        });

        var res = await _client.GetAsync("/v1/graph");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();

        // The default view is "everything, unscored" — the UI relies on this.
        Assert.All(json.GetProperty("namespaces").EnumerateArray(),
            n => Assert.Equal(JsonValueKind.Null, n.GetProperty("affinity").ValueKind));
    }

    private static (string, string) OrderedPair(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    [Fact]
    public async Task Graph_visualizer_page_is_served()
    {
        var res = await _client.GetAsync("/graph");
        res.EnsureSuccessStatusCode();
        Assert.Contains("text/html", res.Content.Headers.ContentType!.ToString());
        var html = await res.Content.ReadAsStringAsync();
        Assert.Contains("/v1/graph", html);
    }

    [Fact]
    public async Task Keypair_endpoint_returns_hex_keys()
    {
        var res = await _client.PostAsync("/v1/keypair", content: null);
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(64, json.GetProperty("publicKeyHex").GetString()!.Length);
    }

    [Fact]
    public async Task Remember_reports_which_write_path_was_taken()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        async Task<JsonElement> Remember(string statement, string obj)
        {
            var res = await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope = "user", scopeId = "u1",
                statement, subject = "user", predicate = "lives in", @object = obj,
            });
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadFromJsonAsync<JsonElement>();
        }

        var created = await Remember("User lives in Berlin", "Berlin");
        var refreshed = await Remember("User lives in Berlin", "Berlin");
        var superseded = await Remember("User lives in Munich", "Munich");

        Assert.Equal("Created", created.GetProperty("outcome").GetString());
        Assert.Equal("Refreshed", refreshed.GetProperty("outcome").GetString());
        Assert.Equal("Superseded", superseded.GetProperty("outcome").GetString());
        Assert.NotEqual(Guid.Empty, superseded.GetProperty("supersededId").GetGuid());
    }

    [Fact]
    public async Task History_and_as_of_recall_expose_the_old_answer()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        foreach (var city in new[] { "Berlin", "Munich" })
        {
            var res = await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope = "user", scopeId = "u1",
                statement = $"User lives in {city}", subject = "user", predicate = "lives in", @object = city,
            });
            res.EnsureSuccessStatusCode();
        }

        var historyRes = await _client.GetAsync(
            $"/v1/history?owner={owner}&scope=user&scopeId=u1&subject=user&predicate=lives%20in");
        historyRes.EnsureSuccessStatusCode();
        var history = await historyRes.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(2, history.GetProperty("count").GetInt32());
        var entries = history.GetProperty("entries");
        var first = entries[0];
        Assert.Contains("Berlin", first.GetProperty("memory").GetProperty("statement").GetString()!);
        Assert.False(first.GetProperty("current").GetBoolean());
        Assert.True(entries[1].GetProperty("current").GetBoolean());

        // The instant Berlin stopped being true is the viewpoint to look before.
        var changedAt = first.GetProperty("validTo").GetDateTimeOffset();
        var recall = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner, scope = "user", scopeId = "u1",
            query = "where does the user live", topK = 3,
            asOf = changedAt.AddTicks(-1),
        });
        recall.EnsureSuccessStatusCode();
        var results = await recall.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, results.GetArrayLength());
        Assert.Contains("Berlin", results[0].GetProperty("memory").GetProperty("statement").GetString()!);
    }

    [Fact]
    public async Task Neighbors_can_be_traversed_as_of_a_past_instant()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        foreach (var city in new[] { "Berlin", "Munich" })
        {
            var res = await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope = "user", scopeId = "u1",
                statement = $"User lives in {city}", subject = "user", predicate = "lives in", @object = city,
            });
            res.EnsureSuccessStatusCode();
        }

        var historyRes = await _client.GetAsync(
            $"/v1/history?owner={owner}&scope=user&scopeId=u1&subject=user");
        var history = await historyRes.Content.ReadFromJsonAsync<JsonElement>();
        var changedAt = history.GetProperty("entries")[0].GetProperty("validTo").GetDateTimeOffset();

        var res2 = await _client.GetAsync(
            $"/v1/neighbors?owner={owner}&scope=user&scopeId=u1&subject=user" +
            $"&asOf={Uri.EscapeDataString(changedAt.AddTicks(-1).ToString("O"))}");
        res2.EnsureSuccessStatusCode();
        var edges = await res2.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, edges.GetArrayLength());
        Assert.Equal("Berlin", edges[0].GetProperty("object").GetString());
    }

    [Fact]
    public async Task Consolidate_previews_then_promotes_a_session()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var remember = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "session", scopeId = "s1",
            statement = "User prefers bun", subject = "user", predicate = "prefers", @object = "bun",
        });
        remember.EnsureSuccessStatusCode();

        var preview = await _client.PostAsJsonAsync("/v1/consolidate", new
        {
            owner, sessionId = "s1", targetScope = "agent", targetScopeId = "a1", dryRun = true,
        });
        preview.EnsureSuccessStatusCode();
        var previewBody = await preview.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(previewBody.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, previewBody.GetProperty("facts").GetArrayLength());
        Assert.Equal(0, previewBody.GetProperty("promoted").GetArrayLength());

        // Nothing moved yet.
        var beforeEdges = await _client.GetAsync($"/v1/neighbors?owner={owner}&scope=agent&scopeId=a1&subject=user");
        Assert.Equal(0, (await beforeEdges.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());

        var real = await _client.PostAsJsonAsync("/v1/consolidate", new
        {
            owner, sessionId = "s1", targetScope = "agent", targetScopeId = "a1",
        });
        real.EnsureSuccessStatusCode();
        var body = await real.Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(body.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, body.GetProperty("promoted").GetArrayLength());
        Assert.Equal(1, body.GetProperty("retiredSessionMemories").GetArrayLength());

        var afterEdges = await _client.GetAsync($"/v1/neighbors?owner={owner}&scope=agent&scopeId=a1&subject=user");
        var edges = await afterEdges.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("bun", edges[0].GetProperty("object").GetString());

        // The session view is empty, but the memory is still on record.
        var sessionEdges = await _client.GetAsync($"/v1/neighbors?owner={owner}&scope=session&scopeId=s1&subject=user");
        Assert.Equal(0, (await sessionEdges.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());

        var sessionHistory = await _client.GetAsync(
            $"/v1/history?owner={owner}&scope=session&scopeId=s1&subject=user");
        var entry = (await sessionHistory.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries")[0];
        Assert.Equal("Consolidated", entry.GetProperty("memory").GetProperty("status").GetString());
        Assert.False(entry.GetProperty("current").GetBoolean());
    }

    [Fact]
    public async Task Consolidate_rejects_a_session_target()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        var res = await _client.PostAsJsonAsync("/v1/consolidate", new
        {
            owner, sessionId = "s1", targetScope = "session", targetScopeId = "s2",
        });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Consolidate_requires_a_session_id()
    {
        var owner = $"owner-{Guid.NewGuid():N}";

        var res = await _client.PostAsJsonAsync("/v1/consolidate", new { owner, sessionId = "" });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }
}
