using System.Globalization;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;

namespace OllMem.Core.Engine;

// Bulk dedupe and background maintenance (roadmap 3.3). Everything here works
// from the stored vectors (nothing is re-embedded) and changes memory only in
// reversible ways: duplicates are archived, contradictions the reconciler
// finds are held as pending conflicts, and the only retirement is of facts
// whose truth window was declared to close. Stale facts are counted, never
// changed: the briefing already invites archiving them.
public sealed partial class OllMemMemoryEngine
{
    private const string WatermarkPrefix = "reconciled through ";

    public async ValueTask<IReadOnlyList<DuplicateCluster>> FindDuplicatesAsync(
        Namespace ns,
        double threshold = 0.92,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (threshold is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "threshold must be within (0, 1].");

        var nodes = (await _vectors.ListActiveAsync(ns, ct)).Where(IsDedupable).ToList();
        return Cluster(nodes, EffectiveDuplicateSimilarity(threshold)).Take(Math.Max(0, limit)).ToList();
    }

    public async ValueTask<MaintenanceReport> RunMaintenanceAsync(
        string? owner = null,
        MaintenanceOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new MaintenanceOptions();
        options.Validate();
        var now = _clock.GetUtcNow();

        var all = string.IsNullOrWhiteSpace(owner)
            ? await _vectors.ListAllAsync(ct)
            : await _vectors.ListOwnersHistoryAsync(new HashSet<string>([owner.Trim()], StringComparer.OrdinalIgnoreCase), ct);

        var duplicates = new List<DuplicateCluster>();
        var expired = new List<MemoryNode>();
        var conflicts = new List<MemoryConflict>();
        var calls = 0;
        var complete = true;
        var staleBefore = now.AddDays(-options.StaleAfterDays);
        var stale = 0;

        var namespaces = all
            .Where(n => n.Status.IsCurrent() && n.Trust != MemoryTrust.Rejected)
            .GroupBy(n => n.Namespace.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in namespaces)
        {
            ct.ThrowIfCancellationRequested();
            var ns = group.First().Namespace;
            var current = group.ToList();

            // 1. Facts whose declared end has passed are no longer true.
            if (options.ExpireEnded)
            {
                foreach (var node in current.Where(n => n.TrueUntil <= now).ToList())
                {
                    expired.Add(node);
                    current.Remove(node);
                    if (options.DryRun)
                        continue;

                    Retire(node, MemoryStatus.Superseded, successor: null);
                    node.UpdatedAt = now;
                    await _vectors.UpsertAsync(node, ct);
                    await _graph.RemoveAsync(ns, node.Id, ct);
                    await _audit.AppendAsync(
                        AuditAction.Lifecycle, ns, node.Id, $"no longer true {node.TrueUntil:O} (maintenance)", ct);
                }
            }

            // 2. Near-duplicates are archived into the memory they repeat.
            if (options.Dedupe)
            {
                foreach (var cluster in Cluster(current.Where(IsDedupable).ToList(), EffectiveDuplicateSimilarity(options.DuplicateSimilarity)))
                {
                    duplicates.Add(cluster);
                    foreach (var dup in cluster.Duplicates)
                        current.Remove(dup.Node);
                    if (!options.DryRun)
                        await MergeAsync(cluster, ct);
                }
            }

            stale += current.Count(n => n.Status == MemoryStatus.Active && n.LastAccessedAt < staleBefore);

            // 3. Pairs nobody reconciled: written before the semantic
            // reconciler existed, or synced in from another machine.
            if (options.Reconcile && complete)
            {
                var (found, used, done) = await ReconcileNamespaceAsync(
                    ns, current, options, options.MaxReconcileCalls - calls, ct);
                conflicts.AddRange(found);
                calls += used;
                complete = done;
            }
        }

        return new MaintenanceReport(
            now, options.DryRun, namespaces.Count, duplicates, expired, conflicts, calls, complete, stale);
    }

    /// <summary>
    /// What dedupe and the maintenance reconciler consider: current, believed,
    /// ordinary facts. Experience records are keyed by their triple (two dead
    /// ends that read alike are both worth keeping), and a document's chunks
    /// or a project profile are structural.
    /// </summary>
    private static bool IsDedupable(MemoryNode n) =>
        n.Status.IsCurrent() &&
        n.Trust != MemoryTrust.Rejected &&
        n.Outcome == ExperienceOutcome.None &&
        n.Embedding.Length > 0 &&
        !n.Edge.Subject.StartsWith("doc:", StringComparison.Ordinal) &&
        !n.Edge.Subject.StartsWith("project:", StringComparison.Ordinal);

    // Accepted over candidate, active over deprioritised, then the most used,
    // then the oldest: the memory a merge keeps.
    private static IOrderedEnumerable<MemoryNode> KeeperOrder(IEnumerable<MemoryNode> nodes) => nodes
        .OrderBy(n => n.Trust == MemoryTrust.Accepted ? 0 : 1)
        .ThenBy(n => n.Status == MemoryStatus.Active ? 0 : 1)
        .ThenByDescending(n => n.AccessCount)
        .ThenBy(n => n.CreatedAt)
        .ThenBy(n => n.Id);

    /// <summary>
    /// Star clustering around keepers, so a chain of slightly-different
    /// statements never merges two ends that don't match each other. Two
    /// memories match when they share a subject and their stored vectors are
    /// at least <paramref name="threshold"/> alike; two that assert different
    /// explicit relations are distinct graph facts and never merge.
    /// </summary>
    private static IEnumerable<DuplicateCluster> Cluster(IReadOnlyList<MemoryNode> nodes, double threshold)
    {
        var taken = new HashSet<Guid>();
        foreach (var keeper in KeeperOrder(nodes))
        {
            if (!taken.Add(keeper.Id))
                continue;

            var matches = new List<DuplicateMatch>();
            foreach (var other in nodes)
            {
                if (taken.Contains(other.Id) || !SameFact(keeper, other))
                    continue;

                // A changed number is an update, not a repeat, however alike.
                if (FactNumbers.Differ(keeper.Statement, other.Statement))
                    continue;

                var similarity = HashingEmbeddingService.CosineSimilarity(keeper.Embedding, other.Embedding);
                if (similarity >= threshold)
                    matches.Add(new DuplicateMatch(other, Math.Round(similarity, 4)));
            }

            if (matches.Count == 0)
                continue;

            foreach (var m in matches)
                taken.Add(m.Node.Id);
            yield return new DuplicateCluster(keeper, matches.OrderByDescending(m => m.Similarity).ToList());
        }
    }

    private static bool SameFact(MemoryNode a, MemoryNode b) =>
        a.Embedding.Length == b.Embedding.Length &&
        string.Equals(a.Edge.Subject, b.Edge.Subject, StringComparison.OrdinalIgnoreCase) &&
        (IsSyntheticEdge(a) || IsSyntheticEdge(b) ||
         string.Equals(a.Edge.RelationKey, b.Edge.RelationKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Archive a cluster's duplicates into its keeper, which takes over their
    /// use (access counts, last use), labels and known truth window. Each
    /// duplicate can be brought back with reinstate.
    /// </summary>
    private async ValueTask MergeAsync(DuplicateCluster cluster, CancellationToken ct)
    {
        var keeper = cluster.Keeper;
        foreach (var (dup, similarity) in cluster.Duplicates)
        {
            keeper.AccessCount += dup.AccessCount;
            if (dup.LastAccessedAt > keeper.LastAccessedAt)
                keeper.LastAccessedAt = dup.LastAccessedAt;
            keeper.Tags = keeper.Tags.Concat(dup.Tags.Where(t => !MemoryLabels.IsReserved(t)))
                .Distinct().Take(MemoryLabels.MaxTags).ToList();
            keeper.Project ??= dup.Project;
            keeper.TrueFrom ??= dup.TrueFrom;

            await ArchiveNodeAsync(dup, $"duplicate of {keeper.Id}", ct);
            await _audit.AppendAsync(
                AuditAction.Maintenance, dup.Namespace, dup.Id,
                $"archived: duplicate of {keeper.Id} (similarity {similarity:0.###})", ct);
        }

        keeper.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(keeper, ct);
        await _audit.AppendAsync(
            AuditAction.Maintenance, keeper.Namespace, keeper.Id,
            $"kept over {cluster.Duplicates.Count} duplicate(s)", ct);
    }

    /// <summary>
    /// Ask the reconciler about each memory written since the namespace's
    /// watermark against the current memories written before it. A
    /// contradiction becomes a pending conflict on the older memory, whatever
    /// the confidence: nobody is writing anything new, so nothing is retired
    /// on the reconciler's word alone. Returns early when out of calls,
    /// moving the watermark only as far as it got.
    /// </summary>
    private async ValueTask<(List<MemoryConflict> Found, int Calls, bool Complete)> ReconcileNamespaceAsync(
        Namespace ns, IReadOnlyList<MemoryNode> current, MaintenanceOptions options, int budget, CancellationToken ct)
    {
        var found = new List<MemoryConflict>();
        var watermark = await ReadWatermarkAsync(ns, ct);
        var eligible = current.Where(IsDedupable).OrderBy(n => n.CreatedAt).ThenBy(n => n.Id).ToList();
        var calls = 0;
        var stopped = false;
        DateTimeOffset? reached = null;

        foreach (var newer in eligible.Where(n => watermark is null || n.CreatedAt > watermark))
        {
            ct.ThrowIfCancellationRequested();

            // Only memories written before it, and only ones it could be about:
            // the band the reconciler judges (both reconcilers also require
            // the same subject), skipping pairs already recorded.
            var candidates = eligible
                .Where(o => o.CreatedAt < newer.CreatedAt && o.Embedding.Length == newer.Embedding.Length)
                .Where(o => string.Equals(o.Edge.Subject, newer.Edge.Subject, StringComparison.OrdinalIgnoreCase))
                .Where(o => o.Conflict?.With != newer.Id)
                .Select(o => (Node: o, Similarity: HashingEmbeddingService.CosineSimilarity(newer.Embedding, o.Embedding)))
                .Where(c => c.Similarity >= _reconciliation.CandidateSimilarity)
                .OrderByDescending(c => c.Similarity)
                .Take(_reconciliation.MaxCandidates)
                .ToList();

            if (candidates.Count > 0)
            {
                if (calls >= budget)
                {
                    stopped = true;
                    break;
                }

                calls++;
                var verdict = await _reconciler.ReconcileAsync(newer.Statement, newer.Edge, candidates, ct);
                var target = candidates.Select(c => c.Node).FirstOrDefault(n => n.Id == verdict.TargetId);
                if (verdict.Kind == ReconcileKind.Supersedes && target is not null && target.Conflict is not { IsPending: true })
                {
                    var record = new ConflictRecord(
                        newer.Id,
                        double.IsFinite(verdict.Confidence) ? Math.Clamp(verdict.Confidence, 0, 1) : Conflicts.UnknownConfidence,
                        ConflictState.Pending,
                        $"maintenance: {verdict.Reason}",
                        _clock.GetUtcNow());
                    found.Add(new MemoryConflict(target, newer, record));

                    if (!options.DryRun)
                    {
                        target.Conflict = record;
                        target.UpdatedAt = _clock.GetUtcNow();
                        await _vectors.UpsertAsync(target, ct);
                        await _audit.AppendAsync(
                            AuditAction.Conflict, ns, target.Id,
                            $"conflict with {newer.Id} found by maintenance, held for review " +
                            $"(confidence {record.Confidence:0.##}; {verdict.Reason})", ct);
                    }
                }
            }

            reached = newer.CreatedAt;
        }

        if (!options.DryRun && reached is { } through)
        {
            await _audit.AppendAsync(
                AuditAction.Maintenance, ns, Guid.Empty,
                WatermarkPrefix + through.ToString("O", CultureInfo.InvariantCulture), ct);
        }

        return (found, calls, !stopped);
    }

    /// <summary>How far an earlier pass rechecked this namespace, from the audit log.</summary>
    private async ValueTask<DateTimeOffset?> ReadWatermarkAsync(Namespace ns, CancellationToken ct)
    {
        DateTimeOffset? latest = null;
        foreach (var entry in await _audit.ReadAsync(ns.Key, ct))
        {
            if (entry.Action != AuditAction.Maintenance || !entry.Detail.StartsWith(WatermarkPrefix, StringComparison.Ordinal))
                continue;
            if (DateTimeOffset.TryParse(entry.Detail[WatermarkPrefix.Length..], CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var at) && (latest is null || at > latest))
                latest = at;
        }

        return latest;
    }
}
