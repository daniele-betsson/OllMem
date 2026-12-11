using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// Lifecycle (deprioritise / archive / reinstate / forget), labels, topic
// suppression and trust. Every change stamps UpdatedAt, so a sync between
// machines keeps the later edit, and is recorded in the audit log without
// memory text.
public sealed partial class OllMemMemoryEngine
{
    private const int MaxTopicLength = 200;

    // Suppressions belong to an owner, not to a memory or namespace, so their
    // audit entries are filed under the owner's default user namespace.
    private static Namespace OwnerAuditNamespace(string owner) => new(owner, MemoryScope.User, "default");

    // ---- Lifecycle ----------------------------------------------------------

    public async ValueTask<LifecycleResult?> DeprioritiseAsync(
        string owner,
        Guid id,
        string reason,
        IReadOnlyList<string>? reinstateHints = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required to deprioritise a memory.", nameof(reason));

        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var previous = node.Status;
        if (!previous.IsCurrent())
            throw new InvalidOperationException(
                $"Only an active memory can be deprioritised; this one is {previous}.");

        node.Status = MemoryStatus.Deprioritised;
        node.StatusReason = reason.Trim();
        if (reinstateHints is not null)
            node.ReinstateHints = MemoryLabels.NormalizeHints(reinstateHints);
        node.UpdatedAt = _clock.GetUtcNow();

        // Still current, so it stays in the graph; only its recall weight drops.
        await _vectors.UpsertAsync(node, ct);
        await _audit.AppendAsync(AuditAction.Lifecycle, node.Namespace, node.Id, $"deprioritised: {node.StatusReason}", ct);
        return new LifecycleResult(node, previous, true);
    }

    public async ValueTask<LifecycleResult?> ArchiveAsync(
        string owner,
        Guid id,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var previous = node.Status;
        if (previous == MemoryStatus.Archived)
            return new LifecycleResult(node, previous, false);
        if (!previous.IsCurrent())
            throw new InvalidOperationException($"Only a current memory can be archived; this one is {previous}.");

        await ArchiveNodeAsync(node, reason, ct);
        await _audit.AppendAsync(
            AuditAction.Lifecycle, node.Namespace, node.Id,
            string.IsNullOrWhiteSpace(reason) ? "archived" : $"archived: {reason.Trim()}", ct);
        return new LifecycleResult(node, previous, true);
    }

    private async ValueTask ArchiveNodeAsync(MemoryNode node, string? reason, CancellationToken ct)
    {
        node.Status = MemoryStatus.Archived;
        node.StatusReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        node.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(node, ct);
        await _graph.RemoveAsync(node.Namespace, node.Id, ct);
    }

    public async ValueTask<LifecycleResult?> ReinstateAsync(
        string owner,
        Guid id,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var previous = node.Status;
        if (previous == MemoryStatus.Active)
            return new LifecycleResult(node, previous, false);
        if (previous.IsRetired())
            throw new InvalidOperationException(
                $"A {previous.ToString().ToLowerInvariant()} memory can't be reinstated; store the fact again instead.");
        if (node.Trust == MemoryTrust.Rejected)
            throw new InvalidOperationException(
                "A person rejected this memory; only they can restore it (ollmem trust restore).");

        await ReinstateNodeAsync(node, ct);
        await _audit.AppendAsync(AuditAction.Lifecycle, node.Namespace, node.Id, $"reinstated from {previous}", ct);
        return new LifecycleResult(node, previous, true);
    }

    private async ValueTask ReinstateNodeAsync(MemoryNode node, CancellationToken ct)
    {
        // While it was archived a newer memory may have taken its relation;
        // reinstating it would leave two current answers to one question.
        if (node.Status == MemoryStatus.Archived && !IsSyntheticEdge(node))
        {
            var holder = await _graph.FindByRelationAsync(node.Namespace, node.Edge.Subject, node.Edge.Predicate, ct);
            if (holder is { } holderId && holderId != node.Id)
                throw new InvalidOperationException(
                    $"Memory {holderId} now holds the relation '{node.Edge.Subject} {node.Edge.Predicate}'; " +
                    "archive or forget it before reinstating this one.");
        }

        var wasArchived = node.Status == MemoryStatus.Archived;
        node.Status = MemoryStatus.Active;
        node.StatusReason = null;
        node.ReinstateHints = [];
        node.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(node, ct);
        if (wasArchived)
            await _graph.AddAsync(node.Namespace, node, ct);
    }

    public async ValueTask<LifecycleResult?> EndValidityAsync(
        string owner,
        Guid id,
        DateTimeOffset? at = null,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var previous = node.Status;
        if (!previous.IsCurrent())
            throw new InvalidOperationException(
                $"Only a current memory can stop being true; this one is {previous.ToString().ToLowerInvariant()}.");

        var now = _clock.GetUtcNow();
        var end = at ?? now;
        if (node.TrueFrom is { } from && end < from)
            throw new ArgumentException(
                $"The end ({end:O}) is before the fact became true ({from:O}).", nameof(at));

        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        node.TrueUntil = end;
        node.UpdatedAt = now;
        if (end <= now)
        {
            // Retired with no successor: out of recall and the graph, still in
            // history, and found by a trueAt recall for any instant before the end.
            Retire(node, MemoryStatus.Superseded, successor: null);
            node.StatusReason = cleanReason;
            await _vectors.UpsertAsync(node, ct);
            await _graph.RemoveAsync(node.Namespace, node.Id, ct);
        }
        else
        {
            await _vectors.UpsertAsync(node, ct);
        }

        await _audit.AppendAsync(
            AuditAction.Lifecycle, node.Namespace, node.Id,
            $"{(end <= now ? "no longer true" : "true until")} {end:O}{(cleanReason is null ? "" : $": {cleanReason}")}", ct);
        return new LifecycleResult(node, previous, true);
    }

    public async ValueTask<ForgetResult?> ForgetAsync(
        string owner,
        Guid id,
        bool includeHistory = false,
        bool dryRun = false,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var targets = new List<MemoryNode>();
        if (node.Status != MemoryStatus.Forgotten)
            targets.Add(node);

        if (includeHistory)
        {
            // Walk back along the supersession chain: everything that this
            // memory (or one of its predecessors) replaced.
            var history = await _vectors.ListHistoryAsync(node.Namespace, ct);
            var chain = new HashSet<Guid> { node.Id };
            var frontier = new Queue<Guid>([node.Id]);
            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                foreach (var predecessor in history.Where(n => n.SupersededBy == current && chain.Add(n.Id)))
                {
                    frontier.Enqueue(predecessor.Id);
                    if (predecessor.Status != MemoryStatus.Forgotten)
                        targets.Add(predecessor);
                }
            }
        }

        if (dryRun || targets.Count == 0)
            return new ForgetResult(targets, dryRun);

        var now = _clock.GetUtcNow();
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            if (target.BlobRef is { } blobRef)
                await _blobs.DeleteAsync(blobRef, ct);
            await _vectors.UpsertAsync(target.ToTombstone(now, cleanReason), ct);
            await _graph.RemoveAsync(target.Namespace, target.Id, ct);
            await _audit.AppendAsync(
                AuditAction.Forget, target.Namespace, target.Id,
                cleanReason is null ? "forgotten" : $"forgotten: {cleanReason}", ct);
        }

        return new ForgetResult(targets, false);
    }

    public async ValueTask<MemoryNode?> RetagAsync(
        string owner,
        Guid id,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<string>? add = null,
        IReadOnlyList<string>? remove = null,
        string? project = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        if (tags is not null && (add is not null || remove is not null))
            throw new ArgumentException("Pass either tags (a full replacement) or add/remove, not both.", nameof(tags));

        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;
        if (node.Status == MemoryStatus.Forgotten)
            throw new InvalidOperationException("A forgotten memory has nothing left to label.");

        // Reserved tags (a person's bless) can't be set or cleared here, and a
        // full replacement keeps them.
        IReadOnlyList<string> newTags;
        if (tags is not null)
        {
            newTags = MemoryLabels.NormalizeTags(
                MemoryLabels.RejectReserved(MemoryLabels.NormalizeTags(tags))
                    .Concat(node.Tags.Where(MemoryLabels.IsReserved)));
        }
        else
        {
            var removed = MemoryLabels.RejectReserved(MemoryLabels.NormalizeTags(remove), nameof(remove));
            newTags = MemoryLabels.NormalizeTags(
                node.Tags.Concat(MemoryLabels.RejectReserved(MemoryLabels.NormalizeTags(add), nameof(add)))
                    .Where(t => !removed.Contains(t)));
        }

        var newProject = project is null ? node.Project : MemoryLabels.NormalizeProject(project);
        if (newTags.SequenceEqual(node.Tags) && newProject == node.Project)
            return node;

        node.Tags = newTags;
        node.Project = newProject;
        node.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(node, ct);
        await _audit.AppendAsync(
            AuditAction.Update, node.Namespace, node.Id,
            $"labels: project={newProject ?? "(none)"} tags=[{string.Join(", ", newTags)}]", ct);
        return node;
    }

    // ---- Topic suppression --------------------------------------------------

    public async ValueTask<TopicSuppression> SuppressTopicAsync(
        string owner, string topic, string? reason = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("owner is required.", nameof(owner));
        var key = NormalizeTopic(topic);

        var suppression = new TopicSuppression(
            owner.Trim().ToLowerInvariant(), key,
            string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), _clock.GetUtcNow());
        await _suppressions.AddAsync(suppression, ct);
        await _audit.AppendAsync(
            AuditAction.Suppress, OwnerAuditNamespace(owner), Guid.Empty, $"suppressed topic '{key}'", ct);
        return suppression;
    }

    public async ValueTask<bool> UnsuppressTopicAsync(string owner, string topic, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("owner is required.", nameof(owner));
        var key = NormalizeTopic(topic);

        var removed = await _suppressions.RemoveAsync(owner, key, ct);
        if (removed)
        {
            await _audit.AppendAsync(
                AuditAction.Suppress, OwnerAuditNamespace(owner), Guid.Empty, $"unsuppressed topic '{key}'", ct);
        }

        return removed;
    }

    public async ValueTask<IReadOnlyList<TopicSuppression>> ListSuppressionsAsync(
        string owner, bool includeLinkedOwners = true, CancellationToken ct = default) =>
        await _suppressions.ListAsync(await VisibleOwnersAsync(owner, includeLinkedOwners, ct), ct);

    private static string NormalizeTopic(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
            throw new ArgumentException("topic is required.", nameof(topic));

        var key = topic.Trim().ToLowerInvariant();
        if (key.Length > MaxTopicLength)
            throw new ArgumentException($"topic must be at most {MaxTopicLength} characters.", nameof(topic));
        return key;
    }

    // ---- Trust --------------------------------------------------------------

    public async ValueTask<IReadOnlyList<MemoryNode>> ListByTrustAsync(
        MemoryTrust trust, string? owner = null, CancellationToken ct = default)
    {
        var nodes = string.IsNullOrWhiteSpace(owner)
            ? await _vectors.ListAllActiveAsync(ct)
            : await _vectors.ListOwnersHistoryAsync(new HashSet<string>([owner], StringComparer.OrdinalIgnoreCase), ct);

        return nodes
            .Where(n => n.Trust == trust && n.Status != MemoryStatus.Forgotten)
            .OrderBy(n => n.Namespace.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.CreatedAt)
            .ToList();
    }

    public async ValueTask<MemoryNode?> ConfirmAsync(Guid id, CancellationToken ct = default)
    {
        var node = await _vectors.GetAsync(id, ct);
        if (node is null || node.Status == MemoryStatus.Forgotten)
            return null;
        if (node.Trust == MemoryTrust.Accepted)
            return node;
        if (node.Trust == MemoryTrust.Rejected)
            throw new InvalidOperationException("This memory was rejected; restore it before confirming it.");

        node.Trust = MemoryTrust.Accepted;
        node.UpdatedAt = _clock.GetUtcNow();
        await _vectors.UpsertAsync(node, ct);
        await _audit.AppendAsync(AuditAction.Trust, node.Namespace, node.Id, "confirmed by a person", ct);
        return node;
    }

    public async ValueTask<MemoryNode?> RejectAsync(Guid id, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required to reject a memory.", nameof(reason));

        var node = await _vectors.GetAsync(id, ct);
        if (node is null || node.Status == MemoryStatus.Forgotten)
            return null;
        if (node.Trust == MemoryTrust.Rejected)
            return node;

        node.Trust = MemoryTrust.Rejected;
        if (node.Status.IsCurrent())
        {
            // Out of recall and the graph, the same way an archived memory is.
            await ArchiveNodeAsync(node, reason, ct);
        }
        else
        {
            node.StatusReason = reason.Trim();
            node.UpdatedAt = _clock.GetUtcNow();
            await _vectors.UpsertAsync(node, ct);
        }

        await _audit.AppendAsync(AuditAction.Trust, node.Namespace, node.Id, $"rejected by a person: {reason.Trim()}", ct);
        return node;
    }

    public async ValueTask<MemoryNode?> RestoreAsync(Guid id, CancellationToken ct = default)
    {
        var node = await _vectors.GetAsync(id, ct);
        if (node is null || node.Status == MemoryStatus.Forgotten)
            return null;
        if (node.Trust != MemoryTrust.Rejected)
            return node;

        node.Trust = DefaultTrust(node.Provenance);
        var detail = $"rejection undone by a person (now {node.Trust})";
        try
        {
            if (node.Status == MemoryStatus.Archived)
                await ReinstateNodeAsync(node, ct);
        }
        catch (InvalidOperationException)
        {
            // A newer memory holds its relation: the rejection is undone, but
            // it stays archived rather than becoming a second current answer.
            detail += "; left archived because a newer memory holds its relation";
        }

        if (node.Status != MemoryStatus.Active)
        {
            node.UpdatedAt = _clock.GetUtcNow();
            await _vectors.UpsertAsync(node, ct);
        }

        await _audit.AppendAsync(AuditAction.Trust, node.Namespace, node.Id, detail, ct);
        return node;
    }
}
