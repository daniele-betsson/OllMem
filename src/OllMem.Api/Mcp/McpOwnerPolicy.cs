using System.Security.Claims;
using System.Text.Json;
using ModelContextProtocol;

namespace OllMem.Api.Mcp;

/// <summary>
/// Holds an authenticated <c>/mcp</c> caller to the owners its key names.
/// Every ollmem_* tool takes the owner as an argument, so the policy works on
/// the arguments before the tool runs: a blank <c>owner</c> becomes the key's
/// default owner, and an <c>owner</c> or <c>otherOwner</c> the key doesn't name
/// is refused. The tools themselves stay unaware of HTTP.
/// </summary>
public static class McpOwnerPolicy
{
    private static readonly string[] OwnerArguments = ["owner", "otherOwner"];

    /// <summary>The owners a principal may act as; empty for an unauthenticated (local) caller.</summary>
    public static IReadOnlyList<string> AllowedOwners(ClaimsPrincipal? user) =>
        user?.Identity?.AuthenticationType == McpAccess.AuthenticationType
            ? user.FindAll(McpAccess.OwnerClaim).Select(c => c.Value).ToList()
            : [];

    /// <summary>Check and fill the owner arguments in place. Throws <see cref="McpException"/> to refuse.</summary>
    public static void Apply(IDictionary<string, JsonElement>? arguments, IReadOnlyList<string> allowed)
    {
        if (allowed.Count == 0 || arguments is null)
            return;

        foreach (var name in OwnerArguments)
        {
            var given = arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(given))
            {
                // Only the primary owner has a default; otherOwner must be named.
                if (name == "owner")
                    arguments[name] = JsonSerializer.SerializeToElement(allowed[0]);
                continue;
            }

            if (!allowed.Contains(given.Trim(), StringComparer.OrdinalIgnoreCase))
                throw new McpException(
                    $"{name} '{given}' is not an owner this access key may use; it may use: {string.Join(", ", allowed)}.");
        }
    }
}
