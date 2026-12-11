using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// Project profiles (roadmap 3.5): a project declares the work-type domains it
// belongs to, so a recall filtered by domain, and the skill compiler, reach
// every project that declares it. Profiles are ordinary triple memories (see
// ProjectDomains), so nothing in the storage layer knows about them.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<ProjectProfileResult> SetProjectAsync(
        Namespace ns,
        string name,
        IReadOnlyList<string> domains,
        string? stack = null,
        CancellationToken ct = default)
    {
        var project = MemoryLabels.NormalizeProject(name)
            ?? throw new ArgumentException("A project name is required.", nameof(name));
        var normalized = ProjectDomains.NormalizeDomains(domains);
        if (normalized.Count == 0)
            throw new ArgumentException("Declare at least one domain, e.g. ['rust', 'docker'].", nameof(domains));

        var stackText = string.IsNullOrWhiteSpace(stack) ? null : stack.Trim();
        if (stackText?.Length > ProjectDomains.MaxStackLength)
            throw new ArgumentException($"stack must be at most {ProjectDomains.MaxStackLength} characters.", nameof(stack));

        // Profile triples are keyed by their relation alone: two projects'
        // profiles read alike, and must never refresh or retire each other.
        var origin = new FactOrigin(
            MemoryProvenance.Remembered,
            MemoryTrust.Accepted,
            new NormalizedLabels(project, [ProjectDomains.ProfileTag]),
            Structural: true);
        var subject = ProjectDomains.Subject(project);
        var domainList = string.Join(", ", normalized);

        var domainsResult = await StoreFactAsync(
            ns,
            $"Project '{project}' works in the domains: {domainList}.",
            GraphEdge.Create(subject, ProjectDomains.DomainsPredicate, domainList),
            true, origin, ct);

        RememberResult? stackResult = null;
        if (stackText is not null)
        {
            stackResult = await StoreFactAsync(
                ns,
                $"Project '{project}' uses the stack: {stackText}.",
                GraphEdge.Create(subject, ProjectDomains.StackPredicate, stackText),
                true, origin, ct);
        }

        var profile = (await ProfilesAsync(await _ownerLinks.GetLinkedOwnersAsync(ns.Owner, ct), ct))
            .First(p => p.Name == project);
        return new ProjectProfileResult(profile, domainsResult, stackResult);
    }

    public async ValueTask<IReadOnlyList<ProjectProfile>> ListProjectsAsync(
        string owner,
        string? domain = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var profiles = await ProfilesAsync(owners, ct);
        if (string.IsNullOrWhiteSpace(domain))
            return profiles;

        var key = ProjectDomains.NormalizeDomain(domain);
        return profiles.Where(p => p.Domains.Contains(key)).ToList();
    }

    /// <summary>
    /// Every current project profile visible to <paramref name="owners"/>,
    /// sorted by name. When linked owners (or two namespaces) declared the same
    /// project, the most recent declaration of each relation wins.
    /// </summary>
    private async ValueTask<List<ProjectProfile>> ProfilesAsync(IReadOnlySet<string> owners, CancellationToken ct)
    {
        var nodes = (await _vectors.ListOwnersActiveAsync(owners, ct))
            .Where(n => n.Status.IsCurrent() && n.Trust != MemoryTrust.Rejected && ProjectDomains.IsProfile(n));
        return ProfilesFrom(nodes);
    }

    private static List<ProjectProfile> ProfilesFrom(IEnumerable<MemoryNode> profileNodes) =>
        profileNodes
            .GroupBy(n => ProjectDomains.ProjectOf(n.Edge)!, StringComparer.Ordinal)
            .Select(g =>
            {
                var domains = g.Where(n => n.Edge.Predicate == ProjectDomains.DomainsPredicate)
                    .OrderByDescending(n => n.CreatedAt).FirstOrDefault();
                var stack = g.Where(n => n.Edge.Predicate == ProjectDomains.StackPredicate)
                    .OrderByDescending(n => n.CreatedAt).FirstOrDefault();
                var used = new[] { domains, stack }.OfType<MemoryNode>().ToList();
                return new ProjectProfile(
                    g.Key,
                    domains is null ? [] : ProjectDomains.ParseDomains(domains.Edge.Object),
                    stack?.Edge.Object,
                    used.Max(n => n.UpdatedAt ?? n.CreatedAt),
                    used);
            })
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>The projects among <paramref name="profiles"/> that declare <paramref name="domain"/>.</summary>
    private static HashSet<string> ProjectsIn(IEnumerable<ProjectProfile> profiles, string domain) =>
        profiles.Where(p => p.Domains.Contains(domain)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
}
