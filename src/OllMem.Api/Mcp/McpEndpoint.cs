using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Server;
using OllMem.Mcp;

namespace OllMem.Api.Mcp;

/// <summary>
/// Wires the remote MCP endpoint: the ollmem_* tools over streamable HTTP at
/// <c>/mcp</c>, bearer authentication, the owner policy, and a minimal OAuth
/// 2.1 authorization server (RFC 8414 metadata, RFC 9728 protected-resource
/// metadata, RFC 7591 dynamic client registration, authorization code with
/// PKCE S256, refresh tokens) so a claude.ai custom connector can sign in
/// with an OllMem access key.
/// </summary>
public static class McpEndpoint
{
    public const string Path = "/mcp";

    private const string HttpInstructions = """

        This server is reached over HTTP. When it was given an access key, the key decides which owners you may
        act as: leave owner blank to use the key's default owner, and expect a refusal for any other.
        """;

    public static IServiceCollection AddOllMemMcpEndpoint(
        this IServiceCollection services, IConfiguration configuration, bool requireSignature)
    {
        var options = configuration.GetSection("OllMem:Mcp").Get<McpEndpointOptions>() ?? new McpEndpointOptions();
        services.AddSingleton(options);
        services.AddSingleton(sp => new McpAccess(
            options,
            configuration["OllMem:MasterKeyBase64"],
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            requireSignature,
            sp.GetRequiredService<ILogger<McpAccess>>()));

        if (!options.Enabled)
            return services;

        services
            .AddMcpServer(o => o.ServerInstructions = ServerInstructions.Text + HttpInstructions)
            .WithHttpTransport(o => o.Stateless = true)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, ct) =>
            {
                McpOwnerPolicy.Apply(context.Params?.Arguments, McpOwnerPolicy.AllowedOwners(context.User));
                return await next(context, ct);
            }))
            // After the owner policy, which fills in the key's default owner.
            .WithOllMemTools();

        return services;
    }

    public static WebApplication MapOllMemMcpEndpoint(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<McpEndpointOptions>();
        if (!options.Enabled)
            return app;

        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments(Path))
            {
                await next();
                return;
            }

            var access = ctx.RequestServices.GetRequiredService<McpAccess>();
            if (access.KeysRequired || access.Closed)
            {
                var header = ctx.Request.Headers.Authorization.ToString();
                var principal = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && !access.Closed
                    ? access.Authenticate(header["Bearer ".Length..].Trim())
                    : null;
                if (principal is null)
                {
                    await Challenge(ctx, access, header.Length == 0 ? null : "invalid_token");
                    return;
                }

                ctx.User = principal;
            }

            await next();
        });

        app.MapMcp(Path);
        MapOAuth(app);
        return app;
    }

    private static async Task Challenge(HttpContext ctx, McpAccess access, string? error)
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        var challenge = new StringBuilder("Bearer realm=\"ollmem\"");
        if (access.OAuthEnabled)
            challenge.Append($", resource_metadata=\"{access.BaseUrl(ctx.Request)}/.well-known/oauth-protected-resource\"");
        if (error is not null)
            challenge.Append($", error=\"{error}\"");
        ctx.Response.Headers.WWWAuthenticate = challenge.ToString();
        await ctx.Response.WriteAsJsonAsync(new
        {
            error = "unauthorized",
            detail = access.Closed
                ? "No MCP access keys are configured on this server."
                : "Send an OllMem access key, or an OAuth access token, as a bearer token.",
        });
    }

    // ---- OAuth 2.1 ---------------------------------------------------------------

    private static void MapOAuth(WebApplication app)
    {
        IResult Disabled() => Results.NotFound();

        object ResourceMetadata(HttpRequest req, McpAccess access)
        {
            var baseUrl = access.BaseUrl(req);
            return new Dictionary<string, object>
            {
                ["resource"] = baseUrl + Path,
                ["authorization_servers"] = new[] { baseUrl },
                ["bearer_methods_supported"] = new[] { "header" },
                ["scopes_supported"] = new[] { "ollmem" },
                ["resource_name"] = "OllMem memory",
            };
        }

        app.MapGet("/.well-known/oauth-protected-resource", (HttpRequest req, McpAccess access) =>
            access.OAuthEnabled ? Results.Json(ResourceMetadata(req, access)) : Disabled());
        app.MapGet("/.well-known/oauth-protected-resource" + Path, (HttpRequest req, McpAccess access) =>
            access.OAuthEnabled ? Results.Json(ResourceMetadata(req, access)) : Disabled());

        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest req, McpAccess access) =>
        {
            if (!access.OAuthEnabled)
                return Disabled();
            var baseUrl = access.BaseUrl(req);
            return Results.Json(new Dictionary<string, object>
            {
                ["issuer"] = baseUrl,
                ["authorization_endpoint"] = baseUrl + "/oauth/authorize",
                ["token_endpoint"] = baseUrl + "/oauth/token",
                ["registration_endpoint"] = baseUrl + "/oauth/register",
                ["response_types_supported"] = new[] { "code" },
                ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
                ["code_challenge_methods_supported"] = new[] { "S256" },
                ["token_endpoint_auth_methods_supported"] = new[] { "none" },
                ["scopes_supported"] = new[] { "ollmem" },
            });
        });

        // RFC 7591. The client id is itself a signed token carrying the
        // redirect URIs, so registration stores nothing.
        app.MapPost("/oauth/register", (RegistrationRequest req, McpAccess access) =>
        {
            if (!access.OAuthEnabled)
                return Disabled();
            var uris = req.RedirectUris ?? [];
            if (uris.Count == 0)
                return OAuthError("invalid_redirect_uri", "redirect_uris is required.");
            if (uris.FirstOrDefault(u => !access.RedirectAllowed(u)) is { } refused)
                return OAuthError("invalid_redirect_uri", $"Redirect URI not allowed on this server: {refused}");

            var name = string.IsNullOrWhiteSpace(req.ClientName) ? null : req.ClientName.Trim()[..Math.Min(80, req.ClientName.Trim().Length)];
            return Results.Json(new Dictionary<string, object?>
            {
                ["client_id"] = access.IssueClient(uris, name),
                ["client_id_issued_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["client_name"] = name,
                ["redirect_uris"] = uris,
                ["token_endpoint_auth_method"] = "none",
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
            }, statusCode: StatusCodes.Status201Created);
        });

        app.MapGet("/oauth/authorize", (HttpRequest req, McpAccess access) =>
        {
            if (!access.OAuthEnabled)
                return Disabled();
            var q = AuthorizeParams.From(req.Query);
            return q.Validate(access, out var client) is { } problem
                ? ErrorPage(problem)
                : ConsentPage(q, client, null);
        });

        app.MapPost("/oauth/authorize", async (HttpRequest req, McpAccess access) =>
        {
            if (!access.OAuthEnabled)
                return Disabled();
            var form = await req.ReadFormAsync();
            var q = AuthorizeParams.From(form);
            if (q.Validate(access, out var client) is { } problem)
                return ErrorPage(problem);

            if (form["decision"] == "deny")
                return Results.Redirect(q.Redirect(("error", "access_denied")));

            var key = access.FindKey(form["access_key"].ToString().Trim());
            if (key is null)
            {
                // Slow down guessing.
                await Task.Delay(500);
                return ConsentPage(q, client, "That access key isn't one this server knows.");
            }

            var code = access.IssueCode(key.Name, q.ClientId, q.RedirectUri, q.CodeChallenge);
            return Results.Redirect(q.Redirect(("code", code)));
        });

        app.MapPost("/oauth/token", async (HttpRequest req, McpAccess access) =>
        {
            if (!access.OAuthEnabled)
                return Disabled();
            if (!req.HasFormContentType)
                return OAuthError("invalid_request", "Send the token request as application/x-www-form-urlencoded.");

            var form = await req.ReadFormAsync();
            var clientId = form["client_id"].ToString();
            switch (form["grant_type"].ToString())
            {
                case "authorization_code":
                {
                    if (!access.TryReadToken(form["code"].ToString(), "code", out var code))
                        return OAuthError("invalid_grant", "The code is invalid or expired.");
                    if (code.Cid != clientId || code.Ruri != form["redirect_uri"].ToString())
                        return OAuthError("invalid_grant", "The code was issued to another client or redirect URI.");
                    var verifier = form["code_verifier"].ToString();
                    if (verifier.Length is < 43 or > 128 || S256(verifier) != code.Cc)
                        return OAuthError("invalid_grant", "PKCE verification failed.");
                    if (access.KeyByName(code.Key!) is null)
                        return OAuthError("invalid_grant", "The access key behind this code has been removed.");
                    if (!access.TryRedeem(code))
                        return OAuthError("invalid_grant", "The code has already been used.");
                    return TokenResponse(access.IssueTokens(code.Key!, clientId));
                }
                case "refresh_token":
                {
                    if (!access.TryReadToken(form["refresh_token"].ToString(), "refresh", out var refresh))
                        return OAuthError("invalid_grant", "The refresh token is invalid or expired.");
                    if (refresh.Cid != clientId)
                        return OAuthError("invalid_grant", "The refresh token was issued to another client.");
                    if (access.KeyByName(refresh.Key!) is null)
                        return OAuthError("invalid_grant", "The access key behind this token has been removed.");
                    return TokenResponse(access.IssueTokens(refresh.Key!, clientId));
                }
                default:
                    return OAuthError("unsupported_grant_type", "Use authorization_code or refresh_token.");
            }
        }).DisableAntiforgery();
    }

    private static IResult TokenResponse((string Access, string Refresh, int ExpiresIn) t) =>
        Results.Json(new Dictionary<string, object>
        {
            ["access_token"] = t.Access,
            ["token_type"] = "Bearer",
            ["expires_in"] = t.ExpiresIn,
            ["refresh_token"] = t.Refresh,
            ["scope"] = "ollmem",
        });

    private static IResult OAuthError(string error, string description) =>
        Results.Json(new { error, error_description = description }, statusCode: StatusCodes.Status400BadRequest);

    private static string S256(string verifier) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    // ---- Pages -------------------------------------------------------------------

    private static IResult ConsentPage(AuthorizeParams q, OAuthToken client, string? error)
    {
        var host = Uri.TryCreate(q.RedirectUri, UriKind.Absolute, out var u) ? u.Host : q.RedirectUri;
        var who = client.Name is { Length: > 0 } name ? $"{Encode(name)} ({Encode(host)})" : Encode(host);
        var hidden = string.Concat(q.Fields().Select(f =>
            $"<input type=\"hidden\" name=\"{f.Name}\" value=\"{Encode(f.Value)}\">"));
        var problem = error is null ? "" : $"<p class=\"error\">{Encode(error)}</p>";

        return Page($"""
            <h1>Connect to OllMem</h1>
            <p><strong>{who}</strong> wants to read and write memory on this OllMem server.</p>
            <p>Enter an OllMem access key to allow it. The connection acts as the owners that key names,
               and stops working when the key is removed from the server.</p>
            {problem}
            <form method="post" action="/oauth/authorize" autocomplete="off">
              {hidden}
              <label for="key">Access key</label>
              <input id="key" name="access_key" type="password" required autofocus>
              <div class="buttons">
                <button type="submit" name="decision" value="allow">Allow</button>
                <button type="submit" name="decision" value="deny" formnovalidate class="secondary">Deny</button>
              </div>
            </form>
            """);
    }

    private static IResult ErrorPage(string problem) =>
        Page($"<h1>Can't connect</h1><p class=\"error\">{Encode(problem)}</p>", StatusCodes.Status400BadRequest);

    private static IResult Page(string body, int status = StatusCodes.Status200OK)
    {
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>OllMem sign-in</title>
            <style>
              body { font: 15px/1.5 system-ui, sans-serif; max-width: 30rem; margin: 4rem auto; padding: 0 1rem; color: #1d1d1f; }
              h1 { font-size: 1.4rem; } label { display: block; font-weight: 600; margin: 1rem 0 .3rem; }
              input[type=password] { width: 100%; padding: .55rem; font: inherit; border: 1px solid #aaa; border-radius: 6px; box-sizing: border-box; }
              .buttons { display: flex; gap: .6rem; margin-top: 1rem; }
              button { padding: .5rem 1.2rem; font: inherit; border-radius: 6px; border: 1px solid #1d4ed8; background: #1d4ed8; color: #fff; cursor: pointer; }
              button.secondary { background: transparent; color: #1d4ed8; }
              .error { color: #b91c1c; }
              @media (prefers-color-scheme: dark) { body { background: #111; color: #eee; } input[type=password] { background: #222; color: #eee; } }
            </style></head><body>{{body}}</body></html>
            """;
        return new HtmlPageResult(html, status);
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    // Framing the sign-in page would let another site dress it up, so it can't be framed.
    private sealed class HtmlPageResult(string html, int status) : IResult
    {
        public async Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.XFrameOptions = "DENY";
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            await ctx.Response.WriteAsync(html);
        }
    }

    public sealed record RegistrationRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("redirect_uris")]
        public List<string>? RedirectUris { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("client_name")]
        public string? ClientName { get; init; }
    }

    private sealed record AuthorizeParams(
        string ResponseType, string ClientId, string RedirectUri, string CodeChallenge, string Method, string? State)
    {
        public static AuthorizeParams From(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> source)
        {
            var d = source.ToDictionary(p => p.Key, p => p.Value.ToString());
            return new AuthorizeParams(
                d.GetValueOrDefault("response_type", ""),
                d.GetValueOrDefault("client_id", ""),
                d.GetValueOrDefault("redirect_uri", ""),
                d.GetValueOrDefault("code_challenge", ""),
                d.GetValueOrDefault("code_challenge_method", ""),
                d.TryGetValue("state", out var state) && state.Length > 0 ? state : null);
        }

        // Problems are shown on a page, never redirected: until the client and
        // redirect URI check out, the redirect URI can't be trusted.
        public string? Validate(McpAccess access, out OAuthToken client)
        {
            if (!access.TryReadToken(ClientId, "client", out client))
                return "Unknown client. Register it with this server first.";
            if (string.IsNullOrEmpty(RedirectUri) || client.Uris?.Contains(RedirectUri, StringComparer.Ordinal) != true
                || !access.RedirectAllowed(RedirectUri))
                return "The redirect URI isn't one this client registered.";
            if (ResponseType != "code")
                return "Only the authorization code flow is supported (response_type=code).";
            if (Method != "S256" || CodeChallenge.Length is < 43 or > 128)
                return "PKCE with code_challenge_method=S256 is required.";
            return null;
        }

        public IEnumerable<(string Name, string Value)> Fields()
        {
            yield return ("response_type", ResponseType);
            yield return ("client_id", ClientId);
            yield return ("redirect_uri", RedirectUri);
            yield return ("code_challenge", CodeChallenge);
            yield return ("code_challenge_method", Method);
            if (State is not null)
                yield return ("state", State);
        }

        public string Redirect((string Name, string Value) result)
        {
            var query = new Dictionary<string, string?> { [result.Name] = result.Value };
            if (State is not null)
                query["state"] = State;
            return QueryHelpers.AddQueryString(RedirectUri, query);
        }
    }
}
