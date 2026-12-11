using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Skills;

namespace OllMem.Core.Engine;

// The skill compiler (roadmap 5.1): recurring lessons and dead ends of a
// domain become a SKILL.md whose every rule cites its memories. Compiling is a
// read: it writes nothing and records no access. Writing the file and blessing
// a memory are a person's acts (ollmem-mcp skills ...), never an agent's.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<SkillDraft> CompileSkillAsync(
        string owner,
        string domain,
        SkillOptions? options = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        options ??= SkillOptions.Default;
        options.Validate();

        var key = ProjectDomains.NormalizeDomain(domain);
        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var all = await _vectors.ListOwnersHistoryAsync(owners, ct);
        var suppressions = await _suppressions.ListAsync(owners, ct);
        return CompileSkill(key, all, suppressions, options);
    }

    public async ValueTask<MemoryNode?> BlessAsync(Guid id, bool blessed = true, CancellationToken ct = default)
    {
        var node = await _vectors.GetAsync(id, ct);
        if (node is null || node.Status == MemoryStatus.Forgotten)
            return null;

        var has = node.Tags.Contains(MemoryLabels.BlessedTag);
        if (has == blessed)
            return node;

        if (blessed)
        {
            if (node.Trust != MemoryTrust.Accepted)
                throw new InvalidOperationException(
                    "Only an accepted memory can be blessed; confirm the candidate first (`ollmem-mcp trust confirm`).");
            if (!node.Status.IsCurrent())
                throw new InvalidOperationException($"This memory is {node.Status}; only a current memory can be blessed.");
            if (node.Tags.Count >= MemoryLabels.MaxTags)
                throw new InvalidOperationException($"This memory already has {MemoryLabels.MaxTags} tags; remove one first.");
            node.Tags = [.. node.Tags, MemoryLabels.BlessedTag];
        }
        else
        {
            node.Tags = node.Tags.Where(t => t != MemoryLabels.BlessedTag).ToList();
        }

        node.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(node, ct);
        await _audit.AppendAsync(
            AuditAction.Trust, node.Namespace, node.Id,
            blessed ? "blessed for skills by a person" : "unblessed for skills by a person", ct);
        return node;
    }

    /// <summary>
    /// Compile one domain over memories already read: the evidence is every
    /// accepted, active, durable lesson or dead end of a project declaring the
    /// domain or tagged with it.
    /// </summary>
    private static SkillDraft CompileSkill(
        string domain,
        IReadOnlyList<MemoryNode> all,
        IReadOnlyList<TopicSuppression> suppressions,
        SkillOptions options)
    {
        var profiles = ProfilesFrom(all.Where(n =>
            n.Status.IsCurrent() && n.Trust != MemoryTrust.Rejected && ProjectDomains.IsProfile(n)));
        var projects = ProjectsIn(profiles, domain);

        // An experience recorded again under the same relation supersedes the
        // earlier record; each of those earlier records is a recurrence.
        var predecessors = all
            .Where(n => n.Status == MemoryStatus.Superseded && n.SupersededBy is not null)
            .ToLookup(n => n.SupersededBy!.Value);

        int Recurrences(MemoryNode node)
        {
            if (node.Outcome == ExperienceOutcome.None)
                return 1;

            var count = 1;
            var frontier = new Queue<MemoryNode>([node]);
            var seen = new HashSet<Guid> { node.Id };
            while (frontier.TryDequeue(out var current))
            {
                foreach (var earlier in predecessors[current.Id])
                {
                    if (!seen.Add(earlier.Id) || earlier.Outcome != node.Outcome ||
                        earlier.Edge.RelationKey != node.Edge.RelationKey)
                        continue;
                    count++;
                    frontier.Enqueue(earlier);
                }
            }

            return count;
        }

        var evidence = new List<SkillEvidence>();
        foreach (var node in all)
        {
            // Only what a person stands behind: accepted, active (a
            // deprioritised memory was asked to stop surfacing), durable, not
            // suppressed.
            if (node.Status != MemoryStatus.Active || node.Trust != MemoryTrust.Accepted)
                continue;
            if (node.Namespace.Scope == MemoryScope.Session || ProjectDomains.IsProfile(node))
                continue;
            if (!(node.Project is not null && projects.Contains(node.Project)) && !node.Tags.Contains(domain))
                continue;
            if (IsSuppressed(node, suppressions))
                continue;

            SkillRuleKind? kind = node switch
            {
                { Outcome: ExperienceOutcome.Abandoned } => SkillRuleKind.Avoid,
                { Outcome: ExperienceOutcome.Succeeded or ExperienceOutcome.Pivoted, Lesson: not null } => SkillRuleKind.Prefer,
                { Outcome: ExperienceOutcome.None } when node.Tags.Contains(LessonTag) => SkillRuleKind.Prefer,
                _ => null,
            };
            if (kind is { } k)
                evidence.Add(new SkillEvidence(node, k, Recurrences(node), node.Tags.Contains(MemoryLabels.BlessedTag)));
        }

        return SkillCompiler.Compile(domain, evidence, projects, options);
    }

    /// <summary>A plain memory carrying this tag is a lesson the compiler may turn into a rule.</summary>
    private const string LessonTag = "lesson";

    /// <summary>
    /// The domains whose compiled skill would hold rules: those of
    /// <paramref name="project"/>'s profile, or every declared domain.
    /// </summary>
    private static List<SkillSuggestion> SuggestSkills(
        IReadOnlyList<MemoryNode> all,
        string? project,
        IReadOnlyList<TopicSuppression> suppressions)
    {
        var profiles = ProfilesFrom(all.Where(n =>
            n.Status.IsCurrent() && n.Trust != MemoryTrust.Rejected && ProjectDomains.IsProfile(n)));
        var domains = (project is null ? profiles : profiles.Where(p => p.Name == project))
            .SelectMany(p => p.Domains)
            .Distinct()
            .OrderBy(d => d, StringComparer.Ordinal);

        var suggestions = new List<SkillSuggestion>();
        foreach (var domain in domains)
        {
            var draft = CompileSkill(domain, all, suppressions, SkillOptions.Default);
            if (!draft.IsEmpty)
                suggestions.Add(new SkillSuggestion(domain, draft.Name, draft.Rules.Count, draft.Sources.Count));
        }

        return suggestions;
    }
}
