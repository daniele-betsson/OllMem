using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace OllMem.Core.Tests;

public class AdminEndpointTests(ApiIntegrationTests.OfflineFactory factory) : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private HttpRequestMessage Admin(HttpMethod method, string path, object? body = null, string header = "local")
    {
        var request = new HttpRequestMessage(method, "/admin/api" + path);
        request.Headers.Add("X-OllMem-Admin", header);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    [Fact]
    public async Task The_panel_lists_and_resolves_conflicts()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var ids = new List<Guid>();
        foreach (var city in new[] { "Lisbon", "Porto" })
        {
            var res = await _client.PostAsJsonAsync("/v1/remember", new
            {
                owner, scope = "user", scopeId = "u1", statement = $"User lives in {city}",
                subject = "user", predicate = "lives in", @object = city,
            });
            ids.Add((await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory").GetProperty("id").GetGuid());
        }

        var list = await (await _client.SendAsync(Admin(HttpMethod.Get, "/conflicts?state=applied"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(list.GetProperty("conflicts").EnumerateArray(), c => c.GetProperty("older").GetProperty("id").GetGuid() == ids[0]);

        var resolve = await _client.SendAsync(Admin(HttpMethod.Post, "/conflicts/resolve",
            new { older = ids[0], newer = ids[1], outcome = "supersedes" }));
        resolve.EnsureSuccessStatusCode();
        Assert.Equal("confirmed", (await resolve.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        var refused = await _client.SendAsync(Admin(HttpMethod.Post, "/conflicts/resolve",
            new { older = ids[0], newer = ids[1], outcome = "false_positive" }));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task The_panel_page_is_served_and_its_api_needs_the_admin_header()
    {
        var page = await _client.GetAsync("/admin");
        page.EnsureSuccessStatusCode();
        Assert.Contains("OllMem admin", await page.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/admin/api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(Admin(HttpMethod.Get, "/overview"))).StatusCode);
    }

    [Fact]
    public async Task Without_a_key_requests_through_a_proxy_are_refused()
    {
        var request = Admin(HttpMethod.Get, "/overview");
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_person_confirms_a_candidate_and_reads_why_and_the_audit_trail()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        (await _client.PostAsJsonAsync("/v1/extract", new { owner, scope = "user", scopeId = "u1", transcript = "User: I live in Berlin." }))
            .EnsureSuccessStatusCode();

        var list = await (await _client.SendAsync(Admin(HttpMethod.Get, $"/memories?owner={owner}&trust=candidate")))
            .Content.ReadFromJsonAsync<JsonElement>();
        var id = list.GetProperty("memories")[0].GetProperty("id").GetGuid();

        var confirmed = await _client.SendAsync(Admin(HttpMethod.Post, $"/memories/{id}/confirm", new { }));
        confirmed.EnsureSuccessStatusCode();
        Assert.Equal("Accepted",
            (await confirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memory").GetProperty("trust").GetString());

        var why = await _client.SendAsync(Admin(HttpMethod.Post, $"/memories/{id}/why", new { }));
        why.EnsureSuccessStatusCode();

        var audit = await (await _client.SendAsync(Admin(HttpMethod.Get, $"/audit?nodeId={id}")))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(audit.GetProperty("chainIntact").GetBoolean());
        Assert.Contains(audit.GetProperty("entries").EnumerateArray(), e => e.GetProperty("action").GetString() == "Trust");

        var unknown = await _client.SendAsync(Admin(HttpMethod.Post, $"/memories/{id}/explode", new { }));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Forget_previews_until_confirmed()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var stored = await (await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "User's PIN is 1234", subject = "user", predicate = "pin", @object = "1234",
        })).Content.ReadFromJsonAsync<JsonElement>();
        var id = stored.GetProperty("memory").GetProperty("id").GetGuid();

        var preview = await (await _client.SendAsync(Admin(HttpMethod.Post, $"/memories/{id}/forget", new { })))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(preview.GetProperty("dryRun").GetBoolean());

        (await _client.SendAsync(Admin(HttpMethod.Post, $"/memories/{id}/forget", new { confirm = true }))).EnsureSuccessStatusCode();
        var detail = await (await _client.SendAsync(Admin(HttpMethod.Get, $"/memories/{id}"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Forgotten", detail.GetProperty("memory").GetProperty("status").GetString());
        Assert.Equal("", detail.GetProperty("memory").GetProperty("statement").GetString());
    }
}

public class AdminKeyTests(AdminKeyTests.KeyedFactory factory) : IClassFixture<AdminKeyTests.KeyedFactory>
{
    public sealed class KeyedFactory : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllMem:Ollama:Enabled"] = "false",
                ["OllMem:Admin:Key"] = "admin-secret",
            }));
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public async Task With_a_key_configured_only_that_key_opens_the_api()
    {
        var client = factory.CreateClient();

        async Task<HttpStatusCode> Get(string header)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/admin/api/overview");
            request.Headers.Add("X-OllMem-Admin", header);
            request.Headers.Add("X-Forwarded-For", "203.0.113.9");
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Get("local"));
        Assert.Equal(HttpStatusCode.OK, await Get("admin-secret"));
    }
}
