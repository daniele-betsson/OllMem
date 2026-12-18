using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OllMem.Mcp;

namespace OllMem.Core.Tests;

public class McpHttpEndpointTests(McpHttpEndpointTests.KeyedFactory factory) : IClassFixture<McpHttpEndpointTests.KeyedFactory>
{
    public const string Key = "test-access-key-0123456789";
    private const string Redirect = "http://localhost:8765/callback";

    public sealed class KeyedFactory : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllMem:Ollama:Enabled"] = "false",
                ["OllMem:Mcp:AccessKeys:0:Name"] = "laptop",
                ["OllMem:Mcp:AccessKeys:0:KeySha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))),
                ["OllMem:Mcp:AccessKeys:0:Owners:0"] = "alice",
                ["OllMem:Mcp:AccessKeys:0:Owners:1"] = "alice-work",
                ["OllMem:Mcp:OAuth:SigningKeyBase64"] = Convert.ToBase64String(new byte[32]),
            }));
            return base.CreateHost(builder);
        }
    }

    private readonly HttpClient _client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    internal static async Task<(HttpStatusCode Status, JsonElement? Message)> CallAsync(
        HttpClient client, string? bearer, string method, object @params)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, null);

        // Streamable HTTP answers as server-sent events or as plain JSON.
        var data = body.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal));
        return (response.StatusCode, JsonDocument.Parse(data is null ? body : data["data: ".Length..]).RootElement.Clone());
    }

    internal static Task<(HttpStatusCode, JsonElement?)> CallToolAsync(HttpClient client, string? bearer, string tool, object arguments) =>
        CallAsync(client, bearer, "tools/call", new { name = tool, arguments });

    private static string ToolText(JsonElement? message) =>
        message!.Value.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    private static bool IsToolError(JsonElement? message) =>
        message!.Value.GetProperty("result").TryGetProperty("isError", out var e) && e.GetBoolean();

    [Fact]
    public async Task Calls_without_a_valid_bearer_token_are_challenged()
    {
        var (status, _) = await CallAsync(_client, null, "tools/list", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        var (wrong, _) = await CallAsync(_client, "not-a-key", "tools/list", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong);

        var response = await _client.PostAsJsonAsync("/mcp", new { });
        var challenge = response.Headers.WwwAuthenticate.ToString();
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource\"", challenge);
    }

    [Fact]
    public async Task An_access_key_lists_the_tools_and_defaults_the_owner()
    {
        var (status, tools) = await CallAsync(_client, Key, "tools/list", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        var names = tools!.Value.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("ollmem_recall", names);
        Assert.Contains("ollmem_why", names);
        Assert.Contains("ollmem_remember_document", names);

        var statement = $"Alice likes tea {Guid.NewGuid():N}";
        var (_, stored) = await CallToolAsync(_client, Key, "ollmem_remember",
            new { owner = "", scope = "user", scopeId = "u1", statement });
        Assert.False(IsToolError(stored));

        var (_, recalled) = await CallToolAsync(_client, Key, "ollmem_recall",
            new { owner = "ALICE", scope = "user", scopeId = "u1", query = statement });
        Assert.Contains(statement, ToolText(recalled));

        // The key's default owner is filled in before required arguments are checked.
        var (_, ownerless) = await CallToolAsync(_client, Key, "ollmem_recall", new { query = statement });
        Assert.Contains(statement, ToolText(ownerless));
    }

    [Fact]
    public async Task Owners_the_key_does_not_name_are_refused()
    {
        var (_, other) = await CallToolAsync(_client, Key, "ollmem_recall",
            new { owner = "bob", scope = "user", scopeId = "u1", query = "anything" });
        Assert.True(IsToolError(other));
        Assert.Contains("not an owner this access key may use", ToolText(other));

        var (_, link) = await CallToolAsync(_client, Key, "ollmem_link_owners",
            new { owner = "alice", otherOwner = "bob" });
        Assert.True(IsToolError(link));

        var (_, ownLink) = await CallToolAsync(_client, Key, "ollmem_link_owners",
            new { owner = "alice", otherOwner = "alice-work" });
        Assert.False(IsToolError(ownLink));
    }

    [Fact]
    public async Task The_oauth_flow_issues_tokens_that_reach_the_tools()
    {
        var metadata = await _client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        Assert.Equal("http://localhost/oauth/token", metadata.GetProperty("token_endpoint").GetString());
        var resource = await _client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal("http://localhost/mcp", resource.GetProperty("resource").GetString());

        var clientId = await RegisterAsync();
        var (verifier, challenge) = Pkce();

        var consent = await _client.GetAsync(AuthorizeUrl(clientId, challenge));
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        Assert.Equal("DENY", consent.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("Test client", await consent.Content.ReadAsStringAsync());

        var wrong = await AuthorizeAsync(clientId, challenge, "wrong-key");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("isn&#39;t one this server knows", await wrong.Content.ReadAsStringAsync());

        var allowed = await AuthorizeAsync(clientId, challenge, Key);
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        var location = allowed.Headers.Location!.ToString();
        Assert.StartsWith(Redirect + "?", location);
        var query = QueryHelpers.ParseQuery(new Uri(location).Query);
        Assert.Equal("s1", query["state"].ToString());

        var badVerifier = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = query["code"]!, ["client_id"] = clientId,
            ["redirect_uri"] = Redirect, ["code_verifier"] = Pkce().Verifier,
        });
        Assert.Equal(HttpStatusCode.BadRequest, badVerifier.StatusCode);

        var tokens = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = query["code"]!, ["client_id"] = clientId,
            ["redirect_uri"] = Redirect, ["code_verifier"] = verifier,
        });
        tokens.EnsureSuccessStatusCode();
        var json = await tokens.Content.ReadFromJsonAsync<JsonElement>();
        var access = json.GetProperty("access_token").GetString()!;
        var refresh = json.GetProperty("refresh_token").GetString()!;

        var replay = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = query["code"]!, ["client_id"] = clientId,
            ["redirect_uri"] = Redirect, ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        var (status, _) = await CallAsync(_client, access, "tools/list", new { });
        Assert.Equal(HttpStatusCode.OK, status);

        // A refresh token is not an access token, and refreshes for its own client only.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(_client, refresh, "tools/list", new { })).Status);
        var stolen = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = "other" });
        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
        var refreshed = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });
        refreshed.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Unlisted_redirects_and_unknown_clients_are_refused()
    {
        var evil = await _client.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { "https://evil.example/cb" } });
        Assert.Equal(HttpStatusCode.BadRequest, evil.StatusCode);

        var (_, challenge) = Pkce();
        var unknown = await _client.GetAsync(AuthorizeUrl("ollmem.forged.client", challenge));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var clientId = await RegisterAsync();
        var otherRedirect = await _client.GetAsync(AuthorizeUrl(clientId, challenge).Replace("8765", "9999"));
        Assert.Equal(HttpStatusCode.BadRequest, otherRedirect.StatusCode);

        var noPkce = await _client.GetAsync(AuthorizeUrl(clientId, challenge).Replace("S256", "plain"));
        Assert.Equal(HttpStatusCode.BadRequest, noPkce.StatusCode);
    }

    private async Task<string> RegisterAsync()
    {
        var res = await _client.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { Redirect }, client_name = "Test client" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private static string AuthorizeUrl(string clientId, string challenge) =>
        QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = Redirect,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = "s1",
        });

    private Task<HttpResponseMessage> AuthorizeAsync(string clientId, string challenge, string key) =>
        _client.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = Redirect,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = "s1",
            ["decision"] = "allow", ["access_key"] = key,
        }));

    private Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form) =>
        _client.PostAsync("/oauth/token", new FormUrlEncodedContent(form));

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        return (verifier, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }
}

public class McpHttpAnonymousTests(ApiIntegrationTests.OfflineFactory factory) : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Without_keys_a_local_server_serves_mcp_openly_and_offers_no_oauth()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var (status, stored) = await McpHttpEndpointTests.CallToolAsync(_client, null, "ollmem_remember",
            new { owner, scope = "user", scopeId = "u1", statement = "Bob likes coffee" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Bob likes coffee", stored!.Value.GetRawText());

        var metadata = await _client.GetAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
    }

    private async Task<(bool IsError, string Text)> ToolAsync(string tool, object arguments)
    {
        var (status, message) = await McpHttpEndpointTests.CallToolAsync(_client, null, tool, arguments);
        Assert.Equal(HttpStatusCode.OK, status);
        var result = message!.Value.GetProperty("result");
        return (result.TryGetProperty("isError", out var e) && e.GetBoolean(),
            result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    [Fact]
    public async Task Recall_without_a_scope_searches_every_scope_and_ranks_agent_first()
    {
        // Arrange
        var owner = $"owner-{Guid.NewGuid():N}";
        const string statement = "Deploys run through the blue pipeline";
        await ToolAsync("ollmem_remember", new { owner, scope = "user", scopeId = owner, statement });
        await ToolAsync("ollmem_remember", new { owner, scope = "agent", scopeId = "cursor", statement });

        // Act
        var (isError, text) = await ToolAsync("ollmem_recall", new { owner, query = "blue pipeline deploys", compact = true });

        // Assert
        Assert.False(isError, text);
        using var hits = JsonDocument.Parse(text);
        Assert.Equal([$"{owner}/agent/cursor", $"{owner}/user/{owner}"],
            hits.RootElement.EnumerateArray().Select(h => h.GetProperty("namespace").GetString()!));
    }

    [Fact]
    public async Task A_call_missing_required_arguments_is_told_which_and_how_to_choose_them()
    {
        // Act
        var (isError, text) = await ToolAsync("ollmem_remember", new { owner = "someone", statement = "x" });
        var (nothingError, nothing) = await ToolAsync("ollmem_recall", new { });

        // Assert
        Assert.True(isError);
        Assert.StartsWith("ollmem_remember needs scope, scopeId.", text);
        Assert.Contains(ScopeGuide.Scope, text);
        Assert.Contains(ScopeGuide.ScopeId, text);
        Assert.True(nothingError);
        Assert.StartsWith("ollmem_recall needs owner, query.", nothing);
    }

    [Fact]
    public async Task An_unknown_scope_is_told_how_to_choose_one()
    {
        // Act
        var (isError, text) = await ToolAsync("ollmem_remember",
            new { owner = "someone", scope = "project", scopeId = "x", statement = "x" });

        // Assert
        Assert.True(isError);
        Assert.Contains("scope must be one of: user, agent, session.", text);
        Assert.Contains(ScopeGuide.Scope, text);
    }
}

public class McpHttpClosedTests(McpHttpClosedTests.SignedFactory factory) : IClassFixture<McpHttpClosedTests.SignedFactory>
{
    public sealed class SignedFactory : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllMem:Ollama:Enabled"] = "false",
                ["OllMem:RequireSignature"] = "true",
            }));
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public async Task Requiring_signatures_with_no_keys_closes_mcp()
    {
        var (status, _) = await McpHttpEndpointTests.CallAsync(factory.CreateClient(), "anything", "tools/list", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }
}
