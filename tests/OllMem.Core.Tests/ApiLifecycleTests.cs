using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OllMem.Core.Tests;

public class ApiLifecycleTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<JsonElement> RememberAsync(string owner, string statement, string subject, string predicate,
        string @object, string? project = null, string[]? tags = null)
    {
        var res = await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement, subject, predicate, @object, project, tags,
        });
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory");
    }

    private async Task<JsonElement> RecallAsync(object body)
    {
        var res = await _client.PostAsJsonAsync("/v1/recall", body);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Remember_carries_labels_and_recall_filters_on_them()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var memory = await RememberAsync(owner, "Deploys go through Cloud Run", "deploys", "go through", "Cloud Run",
            "Weave", ["Deploy"]);
        Assert.Equal("weave", memory.GetProperty("project").GetString());
        Assert.Equal("deploy", memory.GetProperty("tags")[0].GetString());
        Assert.Equal("Remembered", memory.GetProperty("provenance").GetString());
        Assert.Equal("Accepted", memory.GetProperty("trust").GetString());
        await RememberAsync(owner, "Deploys go to Firebase", "deploys", "go to", "Firebase", "goliath");

        var weave = await RecallAsync(new
        {
            owner, scope = "user", scopeId = "u1", query = "how do deploys go", topK = 5, project = "weave",
        });
        Assert.Equal(1, weave.GetArrayLength());
        Assert.Equal("weave", weave[0].GetProperty("memory").GetProperty("project").GetString());
    }

    [Fact]
    public async Task Lifecycle_endpoints_deprioritise_archive_reinstate_and_refuse_bad_transitions()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var id = (await RememberAsync(owner, "User likes jazz music", "user", "likes", "jazz")).GetProperty("id").GetGuid();

        var dep = await _client.PostAsJsonAsync($"/v1/memories/{id}/deprioritise",
            new { owner, reason = "noise", reinstateHints = new[] { "concert" } });
        dep.EnsureSuccessStatusCode();
        var depJson = await dep.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Deprioritised", depJson.GetProperty("memory").GetProperty("status").GetString());

        var hinted = await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "jazz concert" });
        Assert.True(hinted[0].GetProperty("reinstateSuggested").GetBoolean());

        (await _client.PostAsJsonAsync($"/v1/memories/{id}/archive", new { owner })).EnsureSuccessStatusCode();
        Assert.Equal(0, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "jazz" })).GetArrayLength());

        var noReason = await _client.PostAsJsonAsync($"/v1/memories/{id}/deprioritise", new { owner, reason = "x" });
        Assert.Equal(HttpStatusCode.Conflict, noReason.StatusCode);

        (await _client.PostAsJsonAsync($"/v1/memories/{id}/reinstate", new { owner })).EnsureSuccessStatusCode();
        Assert.Equal(1, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "jazz" })).GetArrayLength());

        var stranger = await _client.PostAsJsonAsync($"/v1/memories/{id}/archive", new { owner = "someone-else" });
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
    }

    [Fact]
    public async Task Forget_previews_unless_confirmed_and_labels_can_be_changed()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var id = (await RememberAsync(owner, "User's bank is Acme Bank", "user", "banks with", "Acme Bank"))
            .GetProperty("id").GetGuid();

        var labels = await _client.PostAsJsonAsync($"/v1/memories/{id}/labels", new { owner, add = new[] { "finance" } });
        labels.EnsureSuccessStatusCode();
        Assert.Equal("finance", (await labels.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tags")[0].GetString());

        var preview = await (await _client.PostAsJsonAsync($"/v1/memories/{id}/forget", new { owner }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "bank" })).GetArrayLength());

        var done = await _client.PostAsJsonAsync($"/v1/memories/{id}/forget", new { owner, confirm = true });
        done.EnsureSuccessStatusCode();
        Assert.Equal(0, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "bank" })).GetArrayLength());

        var get = await _client.GetFromJsonAsync<JsonElement>($"/v1/memories/{id}?owner={owner}");
        Assert.Equal("Forgotten", get.GetProperty("memory").GetProperty("status").GetString());
        Assert.Equal("", get.GetProperty("memory").GetProperty("statement").GetString());
    }

    [Fact]
    public async Task Suppressions_can_be_added_listed_and_removed()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        await RememberAsync(owner, "Mirror packages from pisource.org", "packages", "mirror from", "pisource.org");

        (await _client.PostAsJsonAsync("/v1/suppressions", new { owner, topic = "pisource.org", reason = "gone" }))
            .EnsureSuccessStatusCode();
        Assert.Equal(0, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "packages mirror" }))
            .GetArrayLength());

        var list = await _client.GetFromJsonAsync<JsonElement>($"/v1/suppressions?owner={owner}");
        Assert.Equal("pisource.org", list.GetProperty("suppressions")[0].GetProperty("topic").GetString());

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/v1/suppressions?owner={owner}&topic=pisource.org")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.DeleteAsync($"/v1/suppressions?owner={owner}&topic=pisource.org")).StatusCode);
        Assert.Equal(1, (await RecallAsync(new { owner, scope = "user", scopeId = "u1", query = "packages mirror" }))
            .GetArrayLength());
    }

    [Fact]
    public async Task There_is_no_trust_endpoint_for_agents()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var id = (await RememberAsync(owner, "User likes jazz", "user", "likes", "jazz")).GetProperty("id").GetGuid();

        foreach (var verb in new[] { "confirm", "reject", "restore", "trust" })
        {
            var res = await _client.PostAsJsonAsync($"/v1/memories/{id}/{verb}", new { owner });
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }
}
