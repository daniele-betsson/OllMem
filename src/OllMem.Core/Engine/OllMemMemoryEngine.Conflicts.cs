using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// The conflict review queue (roadmap 3.2). A write that supersedes a memory
// records it there with its confidence; one the reconciler isn't sure of is
// held as pending, both memories staying current. A review confirms the
// replacement, undoes it, archives both or reopens it. Every outcome is
// reversible and audited; none touches trust, which stays a person's call.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<IReadOnlyList<MemoryConflict>> ListConflictsAsync(
        string owner,
        ConflictState? state = ConflictState.Pending,
        int limit = 50,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var suppressions = await _suppressions.ListAsync(owners, ct);
        var all = await _vectors.ListOwnersHistoryAsync(owners, ct);
        var byId = all.ToDictionary(n => n.Id);

        bool Shown(MemoryNode n) =>
            n.Status != MemoryStatus.Forgotten && n.Trust != MemoryTrust.Rejected && !IsSuppressed(n, suppressions);

        return all
            .Where(n => n.Conflict is { } c && (state is null || c.State == state) && Shown(n))
            .Select(n => byId.TryGetValue(n.Conflict!.With, out var newer) && Shown(newer)
                ? new MemoryConflict(n, newer, n.Conflict)
                : null)
            .OfType<MemoryConflict>()
            .OrderByDescending(c => c.Record.DetectedAt)
            .ThenBy(c => c.Older.Id)
            .Take(limit)
            .ToList();
    }

    public async ValueTask<ConflictResolutionResult?> ResolveConflictAsync(
        string owner,
        Guid idA,
        Guid idB,
        ConflictResolution resolution,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var a = await FindVisibleAsync(owner, idA, includeLinkedOwners, ct);
        var b = await FindVisibleAsync(owner, idB, includeLinkedOwners, ct);
        if (a is null || b is null)
            return null;

        // The ids may come in either order; the record names the newer one.
        var (older, newer) =
            a.Conflict?.With == b.Id ? (a, b) :
            b.Conflict?.With == a.Id ? (b, a) :
            throw new InvalidOperationException(
                $"No conflict is recorded between {idA} and {idB}; ollmem_conflicts lists the recorded ones.");

        if (older.Status == MemoryStatus.Forgotten || newer.Status == MemoryStatus.Forgotten)
            throw new InvalidOperationException("One of the two memories was forgotten; there is nothing left to resolve.");

        var record = older.Conflict!;
        var previous = record.State;
        var note = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var supersededByNewer = older.Status == MemoryStatus.Superseded && older.SupersededBy == newer.Id;
        var statusBefore = (older.Status, newer.Status);
        var steps = new List<string>();

        ConflictState target;
        switch (resolution)
        {
            case ConflictResolution.Supersedes:
                RequireCurrent(newer, "replace the other");
                if (!supersededByNewer)
                {
                    RequireCurrent(older, "be replaced");
                    Retire(older, MemoryStatus.Superseded, newer.Id);
                    await _graph.RemoveAsync(older.Namespace, older.Id, ct);
                    steps.Add($"superseded by {newer.Id}");
                }

                target = ConflictState.Confirmed;
                break;

            case ConflictResolution.BothValid:
            case ConflictResolution.FalsePositive:
                if (supersededByNewer)
                {
                    await UnsupersedeAsync(older, ct);
                    steps.Add("supersession undone");
                }
                else
                {
                    RequireCurrent(older, "stay current");
                }

                target = resolution == ConflictResolution.BothValid ? ConflictState.BothValid : ConflictState.FalsePositive;
                break;

            case ConflictResolution.BothWrong:
                if (supersededByNewer || older.Status.IsCurrent())
                {
                    // Straight to archived: no reason to make it current
                    // first, and no relation check, since it leaves the graph.
                    older.Status = MemoryStatus.Archived;
                    older.SupersededBy = null;
                    older.RetiredAt = null;
                    older.StatusReason = note ?? "both wrong (conflict review)";
                    await _graph.RemoveAsync(older.Namespace, older.Id, ct);
                    steps.Add("archived");
                }
                else if (older.Status != MemoryStatus.Archived)
                {
                    RequireCurrent(older, "be archived");
                }

                if (newer.Status.IsCurrent())
                {
                    await ArchiveNodeAsync(newer, note ?? "both wrong (conflict review)", ct);
                    await _audit.AppendAsync(
                        AuditAction.Lifecycle, newer.Namespace, newer.Id,
                        $"archived: both wrong, in review of the conflict with {older.Id}", ct);
                }

                target = ConflictState.BothWrong;
                break;

            case ConflictResolution.Reopened:
                RequireCurrent(newer, "be reviewed");
                if (supersededByNewer)
                {
                    await UnsupersedeAsync(older, ct);
                    steps.Add("supersession undone");
                }
                else
                {
                    RequireCurrent(older, "be reviewed");
                }

                target = ConflictState.Pending;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(resolution), resolution, null);
        }

        var changed = previous != target || statusBefore != (older.Status, newer.Status);
        if (changed)
        {
            older.Conflict = record with { State = target };
            older.UpdatedAt = _clock.GetUtcNow();
            await _vectors.UpsertAsync(older, ct);

            var detail = $"conflict with {newer.Id}: {Conflicts.ToWireName(previous)} -> {Conflicts.ToWireName(target)}";
            if (steps.Count > 0)
                detail += $" ({string.Join("; ", steps)})";
            if (note is not null)
                detail += $": {note}";
            await _audit.AppendAsync(AuditAction.Conflict, older.Namespace, older.Id, detail, ct);
        }

        return new ConflictResolutionResult(new MemoryConflict(older, newer, older.Conflict!), previous, changed);
    }

    private static void RequireCurrent(MemoryNode node, string toWhat)
    {
        if (node.Status.IsCurrent())
            return;

        var hint = node.Status == MemoryStatus.Archived ? " Reinstate it with ollmem_reinstate first." : "";
        throw new InvalidOperationException(
            $"Memory {node.Id} is {node.Status.ToString().ToLowerInvariant()}, so it can't {toWhat}.{hint}");
    }

    /// <summary>
    /// Make a superseded memory current again. The one transition out of a
    /// retired state, and only for a supersession a review found wrong.
    /// </summary>
    private async ValueTask UnsupersedeAsync(MemoryNode node, CancellationToken ct)
    {
        if (node.Trust == MemoryTrust.Rejected)
            throw new InvalidOperationException(
                "A person rejected this memory; only they can restore it (ollmem trust restore).");

        // A supersession by exact relation can't be undone while the newer
        // memory holds that relation: it would leave two current answers to
        // one question. The same check guards reinstating an archived memory.
        if (!IsSyntheticEdge(node))
        {
            var holder = await _graph.FindByRelationAsync(node.Namespace, node.Edge.Subject, node.Edge.Predicate, ct);
            if (holder is { } holderId && holderId != node.Id)
                throw new InvalidOperationException(
                    $"Memory {holderId} holds the relation '{node.Edge.Subject} {node.Edge.Predicate}', so this one " +
                    "can't be current beside it. Resolve the pair as both_wrong, or archive or forget that memory first.");
        }

        node.Status = MemoryStatus.Active;
        node.SupersededBy = null;
        node.RetiredAt = null;
        node.StatusReason = null;
        await _graph.AddAsync(node.Namespace, node, ct);
    }
}
