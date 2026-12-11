using System.Text;

namespace OllMem.Core.Domain;

/// <summary>
/// Conventions for project profiles: which work-type domains (rust, docker,
/// python, ...) a project declares, so recall and the skill compiler can reach
/// every project that works in a domain. A profile is stored as ordinary
/// memories, the triples (project:&lt;name&gt;, works_in_domains, "a, b") and
/// (project:&lt;name&gt;, uses_stack, "..."), so every storage backend, sync,
/// export and history carries it without a schema change, and declaring a
/// project again supersedes the old profile.
/// </summary>
public static class ProjectDomains
{
    /// <summary>Predicate of the domains triple.</summary>
    public const string DomainsPredicate = "works_in_domains";

    /// <summary>Predicate of the stack triple.</summary>
    public const string StackPredicate = "uses_stack";

    /// <summary>Prefix of a profile triple's subject.</summary>
    public const string SubjectPrefix = "project:";

    /// <summary>Tag every profile memory carries.</summary>
    public const string ProfileTag = "project-profile";

    public const int MaxDomains = 20;
    public const int MaxDomainLength = 40;
    public const int MaxStackLength = 300;

    // Common short forms, so "py" and "python" name the same domain. Keys and
    // values are already normalised (lower case, separators folded to '-').
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["py"] = "python", ["python3"] = "python",
        ["js"] = "javascript", ["node"] = "nodejs", ["node-js"] = "nodejs", ["node.js"] = "nodejs",
        ["ts"] = "typescript",
        ["cs"] = "csharp", ["c#"] = "csharp", ["c-sharp"] = "csharp",
        [".net"] = "dotnet", ["net"] = "dotnet", ["asp-net"] = "aspnet", ["asp.net"] = "aspnet",
        ["golang"] = "go",
        ["rs"] = "rust",
        ["k8s"] = "kubernetes", ["kube"] = "kubernetes",
        ["tf"] = "terraform",
        ["pg"] = "postgresql", ["postgres"] = "postgresql",
        ["mssql"] = "sqlserver", ["sql-server"] = "sqlserver",
        ["gcloud"] = "gcp", ["google-cloud"] = "gcp",
        ["gha"] = "github-actions",
        ["rb"] = "ruby",
        ["kt"] = "kotlin",
        ["sh"] = "bash", ["shell"] = "bash",
        ["yml"] = "yaml",
        ["docker-compose"] = "docker",
    };

    /// <summary>The graph subject of a project's profile triples.</summary>
    public static string Subject(string normalizedProject) => SubjectPrefix + normalizedProject;

    /// <summary>The project a profile triple's subject names, or null for any other subject.</summary>
    public static string? ProjectOf(GraphEdge edge) =>
        edge.Subject.StartsWith(SubjectPrefix, StringComparison.Ordinal) && edge.Subject.Length > SubjectPrefix.Length
            ? edge.Subject[SubjectPrefix.Length..]
            : null;

    /// <summary>Whether a memory is one of a project's profile triples.</summary>
    public static bool IsProfile(MemoryNode node) =>
        node.Edge.Predicate is DomainsPredicate or StackPredicate && ProjectOf(node.Edge) is not null;

    /// <summary>
    /// Lower-case a domain, fold spaces and underscores to '-', and resolve a
    /// known alias ("py" to "python", "k8s" to "kubernetes", ".NET" to "dotnet").
    /// </summary>
    public static string NormalizeDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("A domain must not be blank.", nameof(domain));

        var sb = new StringBuilder(domain.Length);
        foreach (var c in domain.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '.' or '#' or '+')
                sb.Append(c);
            else if (c is '-' or '_' or ' ' or '/' && sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }

        var value = sb.ToString().Trim('-');
        if (value.Length == 0)
            throw new ArgumentException($"'{domain}' is not a usable domain name.", nameof(domain));
        if (value.Length > MaxDomainLength)
            throw new ArgumentException($"each domain must be at most {MaxDomainLength} characters.", nameof(domain));

        return Aliases.TryGetValue(value, out var canonical) ? canonical : value;
    }

    /// <summary>Normalise, de-duplicate and sort a list of domains.</summary>
    public static IReadOnlyList<string> NormalizeDomains(IEnumerable<string>? domains)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var domain in domains ?? [])
        {
            if (string.IsNullOrWhiteSpace(domain))
                continue;

            // "rust, docker" as one argument is two domains.
            foreach (var part in domain.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                result.Add(NormalizeDomain(part));
        }

        if (result.Count > MaxDomains)
            throw new ArgumentException($"at most {MaxDomains} domains are allowed.", nameof(domains));
        return result.ToList();
    }

    /// <summary>The domains a domains triple's object lists.</summary>
    public static IReadOnlyList<string> ParseDomains(string @object) =>
        @object.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(d => d.Length > 0)
            .ToList();

    /// <summary>
    /// A domain as a file-system-safe slug: what a compiled skill's directory
    /// and name use ("c++" becomes "cpp", "node.js" becomes "node-js").
    /// </summary>
    public static string Slug(string normalizedDomain)
    {
        var sb = new StringBuilder(normalizedDomain.Length + 4);
        foreach (var c in normalizedDomain)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                sb.Append(c);
            else if (c == '+')
                sb.Append('p');
            else if (c == '#')
                sb.Append("sharp");
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "domain" : slug;
    }
}

/// <summary>A project's declared domains and stack, read back from its profile memories.</summary>
/// <param name="Name">The project, normalised.</param>
/// <param name="Domains">Its domains, normalised and sorted.</param>
/// <param name="Stack">Its stack, free text; null if none was declared.</param>
/// <param name="UpdatedAt">When the profile last changed.</param>
/// <param name="Memories">The profile memories it was read from.</param>
public sealed record ProjectProfile(
    string Name,
    IReadOnlyList<string> Domains,
    string? Stack,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<MemoryNode> Memories);
