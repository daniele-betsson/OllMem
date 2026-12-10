using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OllMem.Core.Tests;

public class ApiExperienceTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Dead_ends_can_be_logged_checked_and_come_first_in_recall()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var logged = await _client.PostAsJsonAsync("/v1/abandoned", new
        {
            owner, scope = "agent", scopeId = "claude-code", approach = "onnxruntime on alpine",
            reason = "SIGILL on musl", insteadUse = "debian-slim", effort = 4, project = "ollmem",
        });
        logged.EnsureSuccessStatusCode();
        var memory = (await logged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory");
        Assert.Equal("Abandoned", memory.GetProperty("outcome").GetString());
        Assert.Equal(4, memory.GetProperty("effort").GetInt32());
        Assert.Equal("debian-slim", memory.GetProperty("lesson").GetString());
        Assert.Equal("abandoned_because", memory.GetProperty("edge").GetProperty("predicate").GetString());

        var check = await _client.PostAsJsonAsync("/v1/abandoned/check", new
        {
            owner, text = "FROM alpine; pip install onnxruntime", project = "ollmem",
        });
        check.EnsureSuccessStatusCode();
        var dead = (await check.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deadEnds")[0];
        Assert.True(dead.GetProperty("strong").GetBoolean());
        Assert.Equal("SIGILL on musl", dead.GetProperty("reason").GetString());
        Assert.Equal("debian-slim", dead.GetProperty("insteadUse").GetString());

        var recall = await _client.PostAsJsonAsync("/v1/recall", new
        {
            owner, scope = "agent", scopeId = "claude-code", query = "install onnxruntime on alpine", topK = 3,
        });
        recall.EnsureSuccessStatusCode();
        var first = (await recall.Content.ReadFromJsonAsync<JsonElement>())[0];
        Assert.True(first.GetProperty("deadEndWarning").GetBoolean());
        Assert.Equal(1.0, first.GetProperty("experienceWeight").GetDouble());
    }

    [Fact]
    public async Task Outcomes_are_recorded_and_bad_input_is_a_400()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var ok = await _client.PostAsJsonAsync("/v1/outcomes", new
        {
            owner, scope = "agent", scopeId = "a1", task = "migrate to dotnet 10", outcome = "Succeeded", effort = 5,
            summary = "green",
        });
        ok.EnsureSuccessStatusCode();
        var memory = (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory");
        Assert.Equal("Succeeded", memory.GetProperty("outcome").GetString());
        Assert.Equal("succeeded", memory.GetProperty("edge").GetProperty("object").GetString());

        var badOutcome = await _client.PostAsJsonAsync("/v1/outcomes", new
        {
            owner, scope = "agent", scopeId = "a1", task = "x y", outcome = "maybe",
        });
        Assert.Equal(HttpStatusCode.BadRequest, badOutcome.StatusCode);

        var badEffort = await _client.PostAsJsonAsync("/v1/abandoned", new
        {
            owner, scope = "agent", scopeId = "a1", approach = "kaniko builds", reason = "slow", effort = 9,
        });
        Assert.Equal(HttpStatusCode.BadRequest, badEffort.StatusCode);
    }

    [Fact]
    public async Task Briefing_returns_sections_and_the_compact_text()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        (await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "User prefers tabs", subject = "user",
            predicate = "prefers", @object = "tabs",
        })).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/v1/abandoned", new
        {
            owner, scope = "agent", scopeId = "a1", approach = "kaniko builds", reason = "slow cache", project = "ollmem",
        })).EnsureSuccessStatusCode();

        var res = await _client.GetAsync($"/v1/briefing?owner={owner}&project=ollmem");
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("ollmem", json.GetProperty("project").GetString());
        Assert.Equal(1, json.GetProperty("preferences").GetArrayLength());
        Assert.Equal(1, json.GetProperty("deadEnds").GetArrayLength());
        Assert.Contains("kaniko builds: slow cache", json.GetProperty("text").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/v1/briefing")).StatusCode);
    }
}
