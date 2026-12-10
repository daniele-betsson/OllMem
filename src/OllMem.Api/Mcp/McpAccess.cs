using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;

namespace OllMem.Api.Mcp;

/// <summary>
/// Decides who may call <c>/mcp</c>: verifies access keys, and issues and
/// checks the OAuth client ids, codes and tokens. Everything OAuth hands out
/// is a stateless token, <c>ollmem.&lt;payload&gt;.&lt;hmac&gt;</c>, so the
/// server keeps nothing but the set of codes already redeemed. Removing a key
/// from configuration revokes every token issued for it.
/// </summary>
public sealed class McpAccess
{
    public const string OwnerClaim = "ollmem:owner";
    public const string KeyClaim = "ollmem:key";
    public const string AuthenticationType = "ollmem-mcp";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly McpEndpointOptions _options;
    private readonly TimeProvider _clock;
    private readonly byte[] _hmacKey;
    private readonly List<(McpAccessKey Key, byte[] Hash)> _keys;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _redeemedCodes = new();

    public McpAccess(McpEndpointOptions options, string? masterKeyBase64, TimeProvider clock, bool requireSignature, ILogger<McpAccess> log)
    {
        _options = options;
        _clock = clock;
        RequireSignature = requireSignature;

        _keys = options.AccessKeys
            .Where(k => k.Owners.Count > 0 && (!string.IsNullOrWhiteSpace(k.KeySha256) || !string.IsNullOrEmpty(k.Key)))
            .Select(k => (k, Hash: string.IsNullOrWhiteSpace(k.KeySha256)
                ? SHA256.HashData(Encoding.UTF8.GetBytes(k.Key!))
                : Convert.FromHexString(k.KeySha256.Trim())))
            .ToList();

        var dropped = options.AccessKeys.Count - _keys.Count;
        if (dropped > 0)
            log.LogWarning("{Count} MCP access key(s) ignored: each needs Owners and KeySha256 (or Key).", dropped);

        if (!string.IsNullOrWhiteSpace(options.OAuth.SigningKeyBase64))
            _hmacKey = Convert.FromBase64String(options.OAuth.SigningKeyBase64);
        else if (!string.IsNullOrWhiteSpace(masterKeyBase64))
            _hmacKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromBase64String(masterKeyBase64), 32,
                info: Encoding.UTF8.GetBytes("ollmem-mcp-oauth"));
        else
        {
            _hmacKey = RandomNumberGenerator.GetBytes(32);
            if (KeysRequired && OAuthEnabled)
                log.LogWarning("No OAuth signing key or master key is configured: MCP OAuth tokens end with this process.");
        }

        if (!KeysRequired && requireSignature && options.Enabled)
            log.LogWarning("RequireSignature is on but no MCP access keys are configured, so /mcp refuses every call.");
    }

    public bool RequireSignature { get; }

    /// <summary>Whether callers must authenticate.</summary>
    public bool KeysRequired => _keys.Count > 0;

    /// <summary>Whether nobody can authenticate, so every call is refused.</summary>
    public bool Closed => !KeysRequired && RequireSignature;

    public bool OAuthEnabled => KeysRequired && _options.OAuth.Enabled;

    public McpEndpointOptions Options => _options;

    /// <summary>The principal for a bearer token (an access key or an OAuth access token), or null.</summary>
    public ClaimsPrincipal? Authenticate(string bearer)
    {
        var key = FindKey(bearer);
        if (key is null && TryReadToken(bearer, "access", out var token))
            key = _keys.Select(k => k.Key).FirstOrDefault(k => k.Name == token.Key);

        return key is null ? null : Principal(key);
    }

    /// <summary>The configured key a presented secret matches, compared in constant time.</summary>
    public McpAccessKey? FindKey(string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return null;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        McpAccessKey? match = null;
        foreach (var (key, expected) in _keys)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, expected))
                match = key;
        }

        return match;
    }

    public McpAccessKey? KeyByName(string name) => _keys.Select(k => k.Key).FirstOrDefault(k => k.Name == name);

    public static ClaimsPrincipal Principal(McpAccessKey key) =>
        new(new ClaimsIdentity(
            key.Owners.Select(o => new Claim(OwnerClaim, o.Trim())).Append(new Claim(KeyClaim, key.Name)),
            AuthenticationType));

    // ---- OAuth tokens ---------------------------------------------------------

    public string IssueClient(IReadOnlyList<string> redirectUris, string? name) =>
        Seal(new OAuthToken("client", Uris: redirectUris, Name: name));

    public string IssueCode(string keyName, string clientId, string redirectUri, string challenge) =>
        Seal(new OAuthToken(
            "code", keyName, clientId, redirectUri, challenge,
            Exp: _clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(),
            Jti: Convert.ToHexString(RandomNumberGenerator.GetBytes(12))));

    public (string Access, string Refresh, int ExpiresIn) IssueTokens(string keyName, string clientId)
    {
        var now = _clock.GetUtcNow();
        var minutes = Math.Max(1, _options.OAuth.AccessTokenMinutes);
        var access = Seal(new OAuthToken("access", keyName, clientId, Exp: now.AddMinutes(minutes).ToUnixTimeSeconds()));
        var refresh = Seal(new OAuthToken(
            "refresh", keyName, clientId, Exp: now.AddDays(Math.Max(1, _options.OAuth.RefreshTokenDays)).ToUnixTimeSeconds()));
        return (access, refresh, minutes * 60);
    }

    /// <summary>Read a token of the given type, checking its HMAC and expiry.</summary>
    public bool TryReadToken(string text, string type, out OAuthToken token)
    {
        token = default!;
        var parts = text.Split('.');
        if (parts is not ["ollmem", var payload, var mac])
            return false;

        byte[] payloadBytes, macBytes;
        try
        {
            payloadBytes = WebEncoders.Base64UrlDecode(payload);
            macBytes = WebEncoders.Base64UrlDecode(mac);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_hmacKey, payloadBytes), macBytes))
            return false;

        OAuthToken? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<OAuthToken>(payloadBytes, Json);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is null || parsed.Typ != type)
            return false;
        if (parsed.Exp is { } exp && _clock.GetUtcNow().ToUnixTimeSeconds() >= exp)
            return false;

        token = parsed;
        return true;
    }

    /// <summary>
    /// Mark a code redeemed; false if it already was. Codes live five minutes,
    /// so the set stays small. On several instances a code could be redeemed
    /// once per instance; PKCE still binds it to the client that asked.
    /// </summary>
    public bool TryRedeem(OAuthToken code)
    {
        var now = _clock.GetUtcNow();
        foreach (var (jti, expires) in _redeemedCodes)
        {
            if (expires < now)
                _redeemedCodes.TryRemove(jti, out _);
        }

        return code.Jti is not null
               && _redeemedCodes.TryAdd(code.Jti, DateTimeOffset.FromUnixTimeSeconds(code.Exp ?? 0));
    }

    public bool RedirectAllowed(string uri)
    {
        if (_options.OAuth.AllowedRedirectUris.Contains(uri, StringComparer.Ordinal))
            return true;

        return _options.OAuth.AllowLoopbackRedirects
               && Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
               && parsed.Scheme == Uri.UriSchemeHttp
               && parsed.Host is "localhost" or "127.0.0.1"
               && string.IsNullOrEmpty(parsed.UserInfo)
               && string.IsNullOrEmpty(parsed.Fragment);
    }

    /// <summary>The public base URL, for OAuth metadata.</summary>
    public string BaseUrl(HttpRequest request)
    {
        if (!string.IsNullOrWhiteSpace(_options.PublicBaseUrl))
            return _options.PublicBaseUrl.TrimEnd('/');

        var proto = request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim();
        var scheme = proto is "https" or "http" ? proto : request.Scheme;
        return $"{scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
    }

    private string Seal(OAuthToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(token, Json);
        var mac = HMACSHA256.HashData(_hmacKey, payload);
        return $"ollmem.{WebEncoders.Base64UrlEncode(payload)}.{WebEncoders.Base64UrlEncode(mac)}";
    }
}

/// <summary>What an OAuth client id, code or token says.</summary>
/// <param name="Typ">client, code, access or refresh.</param>
/// <param name="Key">The access key's name the grant was made with.</param>
/// <param name="Cid">The client id it was issued to.</param>
/// <param name="Ruri">The redirect URI a code was issued for.</param>
/// <param name="Cc">The PKCE S256 code challenge a code was issued for.</param>
/// <param name="Exp">Unix seconds after which it is void; null for a client id.</param>
/// <param name="Jti">A code's unique id, so it is redeemed once.</param>
/// <param name="Uris">A client's registered redirect URIs.</param>
/// <param name="Name">A client's name, as it registered.</param>
public sealed record OAuthToken(
    string Typ,
    string? Key = null,
    string? Cid = null,
    string? Ruri = null,
    string? Cc = null,
    long? Exp = null,
    string? Jti = null,
    IReadOnlyList<string>? Uris = null,
    string? Name = null);
