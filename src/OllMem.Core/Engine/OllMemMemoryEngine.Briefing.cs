using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// The session-start briefing: one read over an owner's memories (and its
// linked owners'), cut into the few sections an agent needs before it starts.
// It is a read, not a use: no access stats change and nothing is audited, the
// same as stats and list.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<Briefing> BriefingAsync(
        string owner,
        string? project = null,
        BriefingOptions? options = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        options ??= BriefingOptions.Default;
        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var projectKey = MemoryLabels.NormalizeProject(project);
        var suppressions = await _suppressions.ListAsync(owners, ct);
        var now = _clock.GetUtcNow();

        var all = await _vectors.ListOwnersHistoryAsync(owners, ct);
        var byId = all.ToDictionary(n => n.Id);

        // Session memories are working state that session-end consolidation
        // promotes; a briefing is about what lasts.
        bool Shown(MemoryNode n) =>
            n.Trust != MemoryTrust.Rejected && n.Status != MemoryStatus.Forgotten &&
            n.Namespace.Scope != MemoryScope.Session && !IsSuppressed(n, suppressions);
        bool InProject(MemoryNode n) => projectKey is null || n.Project is null || n.Project == projectKey;
        IEnumerable<MemoryNode> Ranked(IEnumerable<MemoryNode> nodes) => nodes
            .OrderByDescending(n => _decay.Weight(n, now))
            .ThenByDescending(n => n.LastAccessedAt)
            .ThenBy(n => n.Id);

        var current = all.Where(n => n.Status.IsCurrent() && Shown(n)).ToList();
        var active = current.Where(n => n.Status == MemoryStatus.Active && !n.IsDeadEnd).ToList();

        var deadEnds = current
            .Where(n => n.IsDeadEnd && InProject(n))
            .OrderByDescending(n => n.CreatedAt)
            .Take(options.DeadEndLimit)
            .ToList();

        var preferences = Ranked(active.Where(n => n.Namespace.Scope == MemoryScope.User && InProject(n)))
            .Take(options.PreferenceLimit)
            .ToList();

        var projectFacts = Ranked(projectKey is null
                ? active.Where(n => n.Namespace.Scope == MemoryScope.Agent && n.Project is null)
                : active.Where(n => n.Namespace.Scope != MemoryScope.User && n.Project == projectKey))
            .Take(options.ProjectFactLimit)
            .ToList();

        var since = now.AddDays(-options.ChangeWindowDays);
        var changes = all
            // A historical fact is stored already retired; that is not a change.
            .Where(n => n.Status == MemoryStatus.Superseded && n.RetiredAt >= since && n.RetiredAt != n.CreatedAt &&
                        Shown(n) && InProject(n))
            .OrderByDescending(n => n.RetiredAt)
            .Select(n =>
            {
                var successor = n.SupersededBy is { } id && byId.TryGetValue(id, out var s) && Shown(s) ? s : null;
                return new BriefingChange(n, successor, n.RetiredAt!.Value);
            })
            // A dead end or outcome recorded again is a recurrence, not a
            // change: nothing the agent believed is different.
            .Where(c => c.Current is null || !IsRecurrence(c.Previous, c.Current))
            .Take(options.ChangeLimit)
            .ToList();

        var staleBefore = now.AddDays(-options.StaleAfterDays);
        var stale = active
            .Where(n => n.LastAccessedAt < staleBefore && InProject(n))
            .OrderBy(n => n.LastAccessedAt)
            .ToList();

        // Pairs held for review, while both sides are still current: a pair
        // whose newer side was archived or superseded since has nothing to decide.
        var conflicts = current
            .Where(n => n.Conflict is { IsPending: true } && InProject(n))
            .Select(n => byId.TryGetValue(n.Conflict!.With, out var newer) && newer.Status.IsCurrent() && Shown(newer)
                ? new MemoryConflict(n, newer, n.Conflict)
                : null)
            .OfType<MemoryConflict>()
            .OrderByDescending(c => c.Record.DetectedAt)
            .ToList();

        // Candidates already listed above are only counted, not repeated.
        var listed = preferences.Concat(projectFacts).Select(n => n.Id).ToHashSet();
        var candidates = current.Where(n => n.Trust == MemoryTrust.Candidate && InProject(n)).ToList();

        return new Briefing(
            owner.Trim(),
            projectKey,
            now,
            deadEnds,
            preferences,
            projectFacts,
            changes,
            stale.Take(options.StaleLimit).ToList(),
            stale.Count,
            candidates.Where(n => !listed.Contains(n.Id)).OrderByDescending(n => n.CreatedAt).Take(options.CandidateLimit).ToList(),
            candidates.Count,
            suppressions,
            options,
            options.SkillSuggestionLimit > 0
                ? SuggestSkills(all, projectKey, suppressions).Take(options.SkillSuggestionLimit).ToList()
                : [],
            conflicts.Take(Math.Max(0, options.ConflictLimit)).ToList(),
            options.ConflictLimit > 0 ? conflicts.Count : 0);
    }

    /// <summary>
    /// Whether <paramref name="later"/> records the same dead end or outcome as
    /// <paramref name="earlier"/> again (see <see cref="Experience.RecurrenceWindow"/>).
    /// </summary>
    internal static bool IsRecurrence(MemoryNode earlier, MemoryNode later) =>
        earlier.Outcome != ExperienceOutcome.None &&
        earlier.Outcome == later.Outcome &&
        earlier.Edge.RelationKey == later.Edge.RelationKey &&
        string.Equals(earlier.Edge.Object, later.Edge.Object, StringComparison.OrdinalIgnoreCase);
}
