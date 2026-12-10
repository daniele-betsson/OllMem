using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// Experience and the graveyard: dead ends ("approach X was abandoned because
// Y") and the outcome and effort of work, stored as ordinary memories with a
// real triple so history, supersession, labels, sync and forget all apply.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<RememberResult> LogAbandonedAsync(
        Namespace ns,
        string approach,
        string reason,
        string? insteadUse = null,
        int? effort = null,
        WriteLabels? labels = null,
        CancellationToken ct = default)
    {
        var cleanApproach = Experience.Require(approach, nameof(approach));
        var cleanReason = Experience.Require(reason, nameof(reason));
        var instead = Experience.Optional(insteadUse, nameof(insteadUse));
        if (Experience.Terms(cleanApproach).Count == 0)
            throw new ArgumentException(
                "approach needs at least one distinctive word (three or more letters) so it can be matched later.",
                nameof(approach));

        var statement = $"Abandoned approach '{cleanApproach}' because {Sentence(cleanReason)}" +
                        (instead is null ? "" : $" What worked instead: {Sentence(instead)}");

        return await StoreFactAsync(
            ns, statement, GraphEdge.Create(cleanApproach, Experience.AbandonedBecause, cleanReason), true,
            new FactOrigin(
                MemoryProvenance.Remembered, MemoryTrust.Accepted, Normalize(labels),
                new ExperienceRecord(ExperienceOutcome.Abandoned, Experience.ValidateEffort(effort), instead)),
            ct);
    }

    public async ValueTask<RememberResult> RecordOutcomeAsync(
        Namespace ns,
        string task,
        ExperienceOutcome outcome,
        int? effort = null,
        string? summary = null,
        string? lesson = null,
        WriteLabels? labels = null,
        CancellationToken ct = default)
    {
        if (outcome == ExperienceOutcome.None || !Enum.IsDefined(outcome))
            throw new ArgumentException("outcome must be one of: succeeded, pivoted, abandoned.", nameof(outcome));

        var cleanTask = Experience.Require(task, nameof(task));
        var cleanSummary = Experience.Optional(summary, nameof(summary));
        var cleanLesson = Experience.Optional(lesson, nameof(lesson));
        var cleanEffort = Experience.ValidateEffort(effort);
        if (outcome == ExperienceOutcome.Abandoned && cleanSummary is null)
            throw new ArgumentException("summary (why it was abandoned) is required for an abandoned outcome.", nameof(summary));

        var word = outcome.ToString().ToLowerInvariant();
        var statement = $"Outcome of '{cleanTask}': {word}" +
                        (cleanEffort is { } e ? $" (effort {e}/{Experience.MaxEffort})." : ".") +
                        (cleanSummary is null ? "" : $" {Sentence(cleanSummary)}") +
                        (cleanLesson is null ? "" : $" Lesson: {Sentence(cleanLesson)}");

        // One current outcome per task: recording a new one (a pivot that
        // later succeeded) supersedes the old, so a task that finally worked
        // stops counting as a dead end.
        return await StoreFactAsync(
            ns, statement, GraphEdge.Create(cleanTask, Experience.OutcomePredicate, word), true,
            new FactOrigin(
                MemoryProvenance.Remembered, MemoryTrust.Accepted, Normalize(labels),
                new ExperienceRecord(outcome, cleanEffort, cleanLesson)),
            ct);
    }

    public async ValueTask<IReadOnlyList<DeadEndMatch>> CheckAbandonedAsync(
        string owner,
        string text,
        string? project = null,
        int limit = 5,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var suppressions = await _suppressions.ListAsync(owners, ct);
        var filter = new LabelFilter(MemoryLabels.NormalizeProject(project), [], false);

        // A pure lookup: it writes nothing (no access stats, no audit entry),
        // so a hook can run it before every tool call cheaply.
        return (await FindDeadEndsAsync(owners, text, filter, suppressions, ct))
            .Take(Math.Clamp(limit, 1, 50))
            .ToList();
    }

    /// <summary>
    /// The current dead ends visible to <paramref name="owners"/> whose
    /// approach <paramref name="text"/> mentions, best match first. Keyword
    /// matching only: no embedding call.
    /// </summary>
    private async ValueTask<List<DeadEndMatch>> FindDeadEndsAsync(
        IReadOnlySet<string> owners,
        string text,
        LabelFilter filter,
        IReadOnlyList<TopicSuppression> suppressions,
        CancellationToken ct)
    {
        var terms = Experience.Terms(text);
        if (terms.Count == 0)
            return [];

        var matches = new List<DeadEndMatch>();
        foreach (var node in await _vectors.ListDeadEndsAsync(owners, ct))
        {
            if (!node.IsDeadEnd || node.Trust == MemoryTrust.Rejected)
                continue;
            if (!filter.Matches(node) || IsSuppressed(node, suppressions))
                continue;
            if (DeadEndMatch.Find(node, terms) is { } match)
                matches.Add(match);
        }

        return matches
            .OrderByDescending(m => m.Strong)
            .ThenByDescending(m => m.Coverage)
            .ThenByDescending(m => m.MatchedTerms.Count)
            .ThenByDescending(m => m.Node.CreatedAt)
            .ToList();
    }

    // End a clause with exactly one full stop, whatever the caller typed.
    private static string Sentence(string text) => text.TrimEnd('.', ' ') + ".";
}
