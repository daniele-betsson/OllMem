# Remote access: `/mcp`, OAuth and the admin API

How the HTTP server (`src/OllMem.Api`) exposes OllMem beyond `/v1`: the MCP
tools over HTTP, the OAuth 2.1 server in front of them, and the admin panel's
API. For setting them up, see [Using OllMem → remote MCP](../user-guide/usage.md#use-it-from-anywhere-remote-mcp)
and [Configuration → Remote MCP and the admin panel](../user-guide/configuration.md#remote-mcp-and-the-admin-panel).

There are three ways in, each with its own authentication. They never share
credentials:

| Surface | Who it's for | Authentication |
|---|---|---|
| `/v1/*` | programs | none, or Ed25519 request signatures (`OllMem:RequireSignature`) |
| `/mcp` | agents | none (local, no keys configured), or a bearer token: an access key or an OAuth access token |
| `/admin/api/*` | a person | the `X-OllMem-Admin` header: the admin key, or any value from loopback when no key is set |

## `/mcp`: one tool surface, two transports

The tools are the static methods of `OllMemMemoryTools` in
`src/OllMem.Mcp.Tools`, split across partial files by area (memory, lifecycle,
experience, documents, explain). They take `IMemoryEngine` from DI and every
other parameter from the call, and know nothing about transport:

- `src/OllMem.Mcp` registers them with `WithStdioServerTransport()`.
- `src/OllMem.Api/Mcp/McpEndpoint.cs` registers them with
  `WithHttpTransport(o => o.Stateless = true)` and maps them at `/mcp`.
  Stateless means no MCP session is kept between requests, so any instance
  behind a load balancer can answer any call.

Adding a tool means adding a method to `OllMemMemoryTools`; both transports
pick it up. Keep `CLAUDE.md`, `~/.claude/CLAUDE.md` and `ServerInstructions`
in step.

### Who may call it

`McpAccess` decides, from `OllMem:Mcp` (`McpEndpointOptions`) and
`OllMem:RequireSignature`:

| Access keys configured | `RequireSignature` | `/mcp` |
|---|---|---|
| none | false | open, like `/v1` on a laptop |
| none | true | closed: every call gets 401 (this is what `install.sh --deploy-firebase` produces until you add a key) |
| one or more | either | a bearer token is required |

A small middleware in front of `/mcp` reads `Authorization: Bearer <token>`.
The token is either an access key, compared by SHA-256 in constant time with
each configured `KeySha256`, or an OAuth access token issued for one. On
success it sets `HttpContext.User` to a principal with one `ollmem:owner`
claim per owner the key names. On failure it answers 401 with
`WWW-Authenticate: Bearer realm="ollmem", resource_metadata="<base>/.well-known/oauth-protected-resource"`,
which is how an OAuth client discovers where to sign in.

### Owners: `McpOwnerPolicy`

Every tool takes the owner as an argument, so instead of changing the tools a
call-tool filter rewrites the arguments before the tool runs:

- `owner` blank or missing → the key's first owner;
- `owner` or `otherOwner` not among the key's owners (case-insensitive) →
  refused with an `McpException`, which reaches the client as a tool error;
- an unauthenticated (local) caller → arguments untouched.

So a key can only create owner links among its own owners. Links made
elsewhere (by the stdio server, say) still widen recall for the key's owners,
as they do on `/v1`; links are the operator's declaration that owners are one
person.

## The OAuth 2.1 server

`McpEndpoint.MapOAuth` is a minimal authorization server, offered only while
access keys are configured and `OllMem:Mcp:OAuth:Enabled` is true. Its only
"user login" is pasting an access key, so an OAuth grant is just a key
delegated to a client.

| Endpoint | Standard | What it does |
|---|---|---|
| `GET /.well-known/oauth-protected-resource` (and `…/mcp`) | RFC 9728 | Names `<base>/mcp` as the resource and `<base>` as its authorization server |
| `GET /.well-known/oauth-authorization-server` | RFC 8414 | Endpoints, `S256`, `authorization_code` + `refresh_token`, public clients only |
| `POST /oauth/register` | RFC 7591 | Dynamic client registration; refuses redirect URIs not allowed (below); 201 with a `client_id` |
| `GET /oauth/authorize` | OAuth 2.1 | Validates the request and shows the sign-in page |
| `POST /oauth/authorize` | | Checks the pasted key; redirects with `code` (and `state`) or `error=access_denied` |
| `POST /oauth/token` | OAuth 2.1 | `authorization_code` (with `code_verifier`) or `refresh_token`, form-encoded |

Design points:

- **Stateless.** Client ids, codes, access and refresh tokens are all
  `ollmem.<base64url JSON>.<base64url HMAC-SHA256>`. The JSON carries a type
  (`client`, `code`, `access`, `refresh`), the key's name, the client id, an
  expiry, and for a code the redirect URI and PKCE challenge. Nothing is
  stored except the ids of redeemed codes, for their five-minute life. With
  several instances a code could be redeemed once per instance; PKCE still
  binds it to the client that started the flow.
- **The HMAC key** is `OllMem:Mcp:OAuth:SigningKeyBase64`, else derived from
  the master key with HKDF (`info = "ollmem-mcp-oauth"`), else random per
  process (tokens die on restart, and a warning is logged).
- **Revocation** is by removing the key from configuration: every token names
  its key, and a token whose key is gone is refused, as are codes and refresh
  tokens.
- **Redirect URIs** must be in `AllowedRedirectUris` (exact match; claude.ai
  and claude.com callbacks by default) or, with `AllowLoopbackRedirects`, be
  `http://localhost` or `http://127.0.0.1` on any port. Until the client and
  redirect URI check out, errors are shown on a page, never redirected.
- **PKCE S256 is mandatory**; `plain` is refused.
- **The sign-in page** can't be framed (`X-Frame-Options: DENY`,
  `frame-ancestors 'none'`), isn't cached, sends no referrer, and waits half a
  second after a wrong key.
- **Lifetimes**: access tokens `AccessTokenMinutes` (60), refresh tokens
  `RefreshTokenDays` (30); a refresh returns a new pair.
- **The public base URL** in metadata is `OllMem:Mcp:PublicBaseUrl` when set,
  otherwise the request's host and scheme, honouring `X-Forwarded-Proto` (which
  Cloud Run sets). Set it when a proxy rewrites the host.

## The admin API

`src/OllMem.Api/Admin/AdminEndpoints.cs` serves `GET /admin` (the page,
`wwwroot/admin.html`) and the API under `/admin/api`. Every API call needs the
`X-OllMem-Admin` header. With `OllMem:Admin:KeySha256` (or `Key`) set, the
header must be that key; without one, any value is accepted but only from a
loopback address with no `X-Forwarded-For` or `Forwarded` header (403
otherwise). A browser can't add a custom header to a cross-site form or image
request, so the header also stops cross-site request forgery; the page keeps
the key in `sessionStorage`, never in a cookie.

The admin API acts across all owners and includes the person-only trust
decisions, so it is never reachable with an MCP access key or a `/v1`
signature. Listing and searching here never count as recall.

| Method & path | What it does |
|---|---|
| `GET /admin/api/overview` | Owners with counts per namespace, owner links, dead-end and document counts |
| `GET /admin/api/memories` | Filter by `owner`, `scope`, `scopeId`, `status` (`current` or a status), `trust`, `project`, `q` (text, tags or id prefix); `offset`, `limit` (≤ 500) |
| `GET /admin/api/memories/{id}` | One memory with its validity window, successor and predecessors |
| `POST /admin/api/memories/{id}/{action}` | `deprioritise` (`reason`, `reinstateHints`), `archive` (`reason`), `reinstate`, `forget` (`confirm`, `includeHistory`, `reason`; previews without `confirm`), `confirm`, `reject` (`reason`), `restore`, `retag` (`tags`, `project`), `why` (`query`) |
| `GET /admin/api/audit` | Entries newest first, by `owner` (and `scope`, `scopeId`) or `nodeId`, `limit` ≤ 2000, with `chainIntact` |
| `POST /admin/api/links` | `{ ownerA, ownerB, unlink }` |
| `GET /admin/api/suppressions?owner=` / `POST /admin/api/suppressions` | List; `{ owner, topic, reason, remove }` |
| `GET /admin/api/export?owner=` | Download a signed bundle (whole store without `owner`) |
| `POST /admin/api/import?dryRun=&asCandidates=` | Body: a bundle file. `dryRun` defaults to **true** here |

A transition the memory's state doesn't allow is 409; bad input is 400; an
unknown id is 404.

## Testing

`tests/OllMem.Core.Tests/McpHttpEndpointTests.cs` drives `/mcp` through
`WebApplicationFactory`: challenges, owner policy, the whole OAuth flow
(registration, consent page headers, wrong key, PKCE failure, code replay,
refresh tokens bound to their client) and the closed configuration.
`AdminEndpointTests.cs` covers the header gate, the proxy refusal, the key,
trust actions and the forget preview. Streamable HTTP answers as server-sent
events: read the `data:` line.
