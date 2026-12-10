namespace OllMem.Api.Mcp;

/// <summary>
/// The remote MCP endpoint (<c>/mcp</c>, streamable HTTP), bound from the
/// <c>OllMem:Mcp</c> configuration section.
/// </summary>
/// <remarks>
/// Who may call it:
/// <list type="bullet">
///   <item>No <see cref="AccessKeys"/> and <c>OllMem:RequireSignature</c> false (local development):
///   anyone who can reach the port, exactly like <c>/v1</c>.</item>
///   <item>Access keys configured: a bearer token is required, either an access key itself
///   or an OAuth access token issued for one (the built-in OAuth 2.1 server is what
///   claude.ai custom connectors sign in through). A key names the owners its holder
///   may act as; the first is the default.</item>
///   <item>No keys but <c>RequireSignature</c> true: nobody, since there is no way to authenticate.</item>
/// </list>
/// </remarks>
public sealed class McpEndpointOptions
{
    /// <summary>Serve <c>/mcp</c> at all. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The keys that may call <c>/mcp</c>. Empty means none are required (see remarks).</summary>
    public List<McpAccessKey> AccessKeys { get; set; } = [];

    /// <summary>
    /// The public URL clients reach this server at, e.g. <c>https://ollmem-xyz.a.run.app</c>.
    /// Used in OAuth metadata. When unset it is taken from the request
    /// (honouring <c>X-Forwarded-Proto</c>, which Cloud Run sets).
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    public McpOAuthOptions OAuth { get; set; } = new();
}

/// <summary>One access key. Give its SHA-256 (hex), or the key itself for local setups.</summary>
public sealed class McpAccessKey
{
    /// <summary>A label for the key, shown on the sign-in page and carried in OAuth tokens.</summary>
    public string Name { get; set; } = "";

    /// <summary>SHA-256 of the key, hex: <c>printf %s "$KEY" | shasum -a 256</c>.</summary>
    public string? KeySha256 { get; set; }

    /// <summary>The key in clear, as an alternative to <see cref="KeySha256"/>. Avoid in shared config.</summary>
    public string? Key { get; set; }

    /// <summary>
    /// The owners the key's holder may act as; the first is used when a tool
    /// call leaves <c>owner</c> blank. Owner links are only created between these.
    /// </summary>
    public List<string> Owners { get; set; } = [];
}

/// <summary>The built-in OAuth 2.1 authorization server in front of <c>/mcp</c>.</summary>
public sealed class McpOAuthOptions
{
    /// <summary>Offer OAuth sign-in when access keys are configured. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// HMAC key (base64, 32 bytes or more) that signs client ids, codes and
    /// tokens. When unset it is derived from <c>OllMem:MasterKeyBase64</c>; with
    /// neither, a random key is used and every token dies with the process.
    /// </summary>
    public string? SigningKeyBase64 { get; set; }

    /// <summary>Redirect URIs a client may register, matched exactly.</summary>
    public List<string> AllowedRedirectUris { get; set; } =
    [
        "https://claude.ai/api/mcp/auth_callback",
        "https://claude.com/api/mcp/auth_callback",
    ];

    /// <summary>
    /// Also allow <c>http://localhost:*</c> and <c>http://127.0.0.1:*</c>
    /// redirects, which desktop clients such as Claude Code use. Default true.
    /// </summary>
    public bool AllowLoopbackRedirects { get; set; } = true;

    public int AccessTokenMinutes { get; set; } = 60;

    public int RefreshTokenDays { get; set; } = 30;
}
