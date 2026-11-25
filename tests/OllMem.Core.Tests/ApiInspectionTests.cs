using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OllMem.Core.Tests;

public class ApiInspectionTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<Guid> RememberAsync(string owner, string statement, string subject, string predicate, string @object)
    {
        var res = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement, subject, predicate, @object,
        });
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("memory").GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Memory_by_id_reports_its_chain_and_is_hidden_from_other_owners()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var oldId = await RememberAsync(owner, "User lives in New York", "user", "lives in", "New York");
        var newId = await RememberAsync(owner, "User lives in Berlin", "user", "lives in", "Berlin");

        var res = await _client.GetAsync($"/v1/memories/{oldId}?owner={owner}");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("current").GetBoolean());
        Assert.Equal("Superseded", json.GetProperty("memory").GetProperty("status").GetString());
        Assert.Equal(newId, json.GetProperty("supersededBy").GetProperty("id").GetGuid());

        var stranger = await _client.GetAsync($"/v1/memories/{oldId}?owner=someone-else");
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);

        var missingOwner = await _client.GetAsync($"/v1/memories/{oldId}");
        Assert.Equal(HttpStatusCode.BadRequest, missingOwner.StatusCode);
    }

    [Fact]
    public async Task Memories_can_be_listed_and_filtered_by_status()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await RememberAsync(owner, "User lives in New York", "user", "lives in", "New York");
        await RememberAsync(owner, "User lives in Berlin", "user", "lives in", "Berlin");

        var all = await _client.GetFromJsonAsync<JsonElement>($"/v1/memories?owner={owner}&scope=user&scopeId=u1");
        Assert.Equal(2, all.GetProperty("total").GetInt32());

        var active = await _client.GetFromJsonAsync<JsonElement>(
            $"/v1/memories?owner={owner}&scope=user&scopeId=u1&status=active");
        Assert.Equal(1, active.GetProperty("total").GetInt32());
        Assert.Equal("User lives in Berlin",
            active.GetProperty("memories")[0].GetProperty("statement").GetString());

        var bad = await _client.GetAsync($"/v1/memories?owner={owner}&scope=user&scopeId=u1&status=gone");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Stats_count_memories_by_status()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await RememberAsync(owner, "User lives in New York", "user", "lives in", "New York");
        await RememberAsync(owner, "User lives in Berlin", "user", "lives in", "Berlin");

        var stats = await _client.GetFromJsonAsync<JsonElement>($"/v1/stats?owner={owner}");
        var ns = Assert.Single(stats.GetProperty("namespaces").EnumerateArray());
        Assert.Equal(1, ns.GetProperty("active").GetInt32());
        Assert.Equal(1, ns.GetProperty("superseded").GetInt32());
    }

    [Fact]
    public async Task Recall_reports_weak_matches_and_honours_the_floor()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await RememberAsync(owner, "User likes jazz music", "user", "likes", "jazz");

        var recall = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner, scope = "user", scopeId = "u1", query = "jazz music", topK = 3,
        });
        recall.EnsureSuccessStatusCode();
        var results = await recall.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(results[0].GetProperty("weakMatch").GetBoolean());

        var floored = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner, scope = "user", scopeId = "u1", query = "jazz music", topK = 3, minSimilarity = 1.0,
        });
        floored.EnsureSuccessStatusCode();
        Assert.Equal(0, (await floored.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());

        var invalid = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner, scope = "user", scopeId = "u1", query = "jazz music", minSimilarity = 2.0,
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}
