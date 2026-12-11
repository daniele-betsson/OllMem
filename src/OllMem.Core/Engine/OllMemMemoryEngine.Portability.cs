using System.Text;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Portability;

namespace OllMem.Core.Engine;

// Export and import: a portable bundle of memory that moves between machines
// and storage backends. Import merges by id under three rules: a forgotten
// tombstone is never brought back, trust is never raised, and the later edit
// of a memory's metadata wins.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<MemoryBundle> ExportAsync(
        IReadOnlyCollection<string>? owners = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        IReadOnlyList<MemoryNode> nodes;
        IReadOnlySet<string> ownerSet;
        if (owners is null || owners.Count == 0)
        {
            nodes = await _vectors.ListAllAsync(ct);
            ownerSet = new HashSet<string>(
                nodes.Select(n => n.Namespace.Owner)
                    .Concat((await _ownerLinks.GetAllLinksAsync(ct)).SelectMany(l => new[] { l.OwnerA, l.OwnerB })),
                StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var owner in owners)
                set.UnionWith(await VisibleOwnersAsync(owner, includeLinkedOwners, ct));
            ownerSet = set;
            nodes = await _vectors.ListOwnersHistoryAsync(ownerSet, ct);
        }

        // Only links between two exported owners travel: a link to an owner
        // left out would point at memory the bundle doesn't carry.
        var links = (await _ownerLinks.GetAllLinksAsync(ct))
            .Where(l => ownerSet.Contains(l.OwnerA) && ownerSet.Contains(l.OwnerB))
            .Select(l => new BundleOwnerLink(l.OwnerA, l.OwnerB))
            .ToList();

        var suppressions = (await _suppressions.ListAsync(ownerSet, ct))
            .Select(s => new BundleSuppression(s.Owner, s.Topic, s.Reason, s.CreatedAt))
            .ToList();

        return new MemoryBundle
        {
            CreatedAt = _clock.GetUtcNow(),
            Owners = owners is null || owners.Count == 0
                ? []
                : ownerSet.OrderBy(o => o, StringComparer.OrdinalIgnoreCase).ToList(),
            EmbeddingDimensions = nodes.Select(n => n.Embedding.Length).FirstOrDefault(l => l > 0),
            Memories = nodes
                .OrderBy(n => n.CreatedAt)
                .ThenBy(n => n.Id)
                .Select(BundleMemory.From)
                .ToList(),
            OwnerLinks = links,
            Suppressions = suppressions,
        };
    }

    public async ValueTask<ImportResult> ImportAsync(
        MemoryBundle bundle,
        ImportOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new ImportOptions();
        var dry = options.DryRun;
        var restrict = string.IsNullOrWhiteSpace(options.RestrictToOwner) ? null : options.RestrictToOwner.Trim();
        var now = _clock.GetUtcNow();

        int created = 0, updated = 0, unchanged = 0, erased = 0, skippedForgotten = 0, skippedOwners = 0, reembedded = 0;
        var touched = new List<MemoryNode>();

        // Parse everything first, so a malformed bundle changes nothing.
        var incoming = bundle.Memories.Select(m => m.ToNode()).ToList();

        foreach (var node in incoming)
        {
            ct.ThrowIfCancellationRequested();
            if (restrict is not null && !string.Equals(node.Namespace.Owner, restrict, StringComparison.OrdinalIgnoreCase))
            {
                skippedOwners++;
                continue;
            }

            var existing = await _vectors.GetAsync(node.Id, ct);
            if (existing is not null && !string.Equals(
                    existing.Namespace.Key, node.Namespace.Key, StringComparison.Ordinal))
            {
                // Ids are global, so the same id in another namespace is not
                // the same memory: refuse rather than move it.
                skippedOwners++;
                continue;
            }

            if (existing is null)
            {
                if (node.Status != MemoryStatus.Forgotten && (options.Reembed || NeedsEmbedding(node)))
                    reembedded++;
                created++;
                if (!dry)
                    touched.Add(await CreateImportedAsync(node, options, ct));
                continue;
            }

            // Never bring back what was erased here, whatever the bundle says.
            if (existing.Status == MemoryStatus.Forgotten)
            {
                skippedForgotten++;
                continue;
            }

            // An erasure elsewhere travels: forget the memory here too.
            if (node.Status == MemoryStatus.Forgotten)
            {
                erased++;
                if (!dry)
                    await EraseImportedAsync(existing, node, now, ct);
                continue;
            }

            if (MergeInto(existing, node))
            {
                updated++;
                if (!dry)
                {
                    await _vectors.UpsertAsync(existing, ct);
                    if (existing.Status.IsCurrent())
                        await _graph.AddAsync(existing.Namespace, existing, ct);
                    else
                        await _graph.RemoveAsync(existing.Namespace, existing.Id, ct);
                    await _audit.AppendAsync(
                        AuditAction.Update, existing.Namespace, existing.Id,
                        $"merged from import (status {existing.Status}, trust {existing.Trust})", ct);
                    touched.Add(existing);
                }
            }
            else
            {
                unchanged++;
            }
        }

        var superseded = dry ? 0 : await ResolveImportedRelationsAsync(touched, ct);

        var linksAdded = 0;
        if (restrict is null)
        {
            foreach (var link in bundle.OwnerLinks)
            {
                var linked = await _ownerLinks.GetLinkedOwnersAsync(link.OwnerA, ct);
                if (linked.Contains(link.OwnerB, StringComparer.OrdinalIgnoreCase))
                    continue;
                linksAdded++;
                if (!dry)
                    await _ownerLinks.LinkAsync(link.OwnerA, link.OwnerB, ct);
            }
        }

        var suppressionsAdded = 0;
        foreach (var s in bundle.Suppressions)
        {
            if (restrict is not null && !string.Equals(s.Owner, restrict, StringComparison.OrdinalIgnoreCase))
                continue;
            var existing = await _suppressions.ListAsync(new HashSet<string>([s.Owner], StringComparer.OrdinalIgnoreCase), ct);
            if (existing.Any(e => string.Equals(e.Topic, s.Topic, StringComparison.OrdinalIgnoreCase)))
                continue;
            suppressionsAdded++;
            if (!dry)
            {
                await _suppressions.AddAsync(new TopicSuppression(s.Owner, s.Topic, s.Reason, s.CreatedAt), ct);
                await _audit.AppendAsync(
                    AuditAction.Suppress, OwnerAuditNamespace(s.Owner), Guid.Empty,
                    $"suppressed topic '{s.Topic}' (imported)", ct);
            }
        }

        return new ImportResult(
            created, updated, unchanged, erased, skippedForgotten, skippedOwners, reembedded,
            superseded, linksAdded, suppressionsAdded, dry);
    }

    public async ValueTask<ReembedResult> ReembedAsync(
        bool all = false,
        bool dryRun = false,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        // Some embedders (Ollama's) only learn their dimensions from a first
        // embedding, so ask for one rather than trusting Dimensions up front.
        var dimensions = (await _embeddings.EmbedAsync("dimensions probe", ct)).Length;

        var nodes = await _vectors.ListAllAsync(ct);
        var before = new SortedDictionary<int, int>();
        int scanned = 0, reembedded = 0, kept = 0;
        foreach (var node in nodes)
        {
            if (node.Status == MemoryStatus.Forgotten || string.IsNullOrEmpty(node.Statement))
                continue;

            scanned++;
            before[node.Embedding.Length] = before.GetValueOrDefault(node.Embedding.Length) + 1;
            if (!all && node.Embedding.Length == dimensions)
            {
                kept++;
                continue;
            }

            reembedded++;
            if (!dryRun)
            {
                var vector = await _embeddings.EmbedAsync(node.Statement, ct);
                await _vectors.UpsertAsync(node.WithEmbedding(vector), ct);
            }
            progress?.Report(reembedded);
        }

        return new ReembedResult(scanned, reembedded, kept, dimensions, before, dryRun);
    }

    private bool NeedsEmbedding(MemoryNode node) =>
        node.Embedding.Length == 0 || node.Embedding.Length != _embeddings.Dimensions;

    private async ValueTask<MemoryNode> CreateImportedAsync(MemoryNode node, ImportOptions options, CancellationToken ct)
    {
        if (node.Status == MemoryStatus.Forgotten)
        {
            // Keep the tombstone, so a later sync or import can't resurrect it.
            var tombstone = node.ToTombstone(node.RetiredAt ?? _clock.GetUtcNow(), node.StatusReason);
            await _vectors.UpsertAsync(tombstone, ct);
            await _audit.AppendAsync(AuditAction.Forget, node.Namespace, node.Id, "tombstone imported", ct);
            return tombstone;
        }

        var embedding = options.Reembed || NeedsEmbedding(node)
            ? await _embeddings.EmbedAsync(node.Statement, ct)
            : node.Embedding;

        // The payload is encrypted again under this store's key: the source's
        // key, if it had another, never needs to travel.
        var blobRef = await _blobs.PutAsync(_cipher.Encrypt(node.Namespace.Key, Encoding.UTF8.GetBytes(node.Statement)), ct);

        var trust = options.AsCandidates && node.Trust == MemoryTrust.Accepted ? MemoryTrust.Candidate : node.Trust;
        var stored = new MemoryNode
        {
            Id = node.Id,
            Namespace = node.Namespace,
            Statement = node.Statement,
            Edge = node.Edge,
            Embedding = embedding,
            BlobRef = blobRef,
            CreatedAt = node.CreatedAt,
            LastAccessedAt = node.LastAccessedAt,
            AccessCount = node.AccessCount,
            Status = node.Status,
            SupersededBy = node.SupersededBy,
            RetiredAt = node.RetiredAt,
            Project = node.Project,
            Tags = node.Tags,
            Provenance = node.Provenance,
            Trust = trust,
            ReinstateHints = node.ReinstateHints,
            StatusReason = node.StatusReason,
            UpdatedAt = trust != node.Trust ? _clock.GetUtcNow() : node.UpdatedAt,
            Outcome = node.Outcome,
            Effort = node.Effort,
            Lesson = node.Lesson,
            Conflict = node.Conflict,
            TrueFrom = node.TrueFrom,
            TrueUntil = node.TrueUntil,
        };

        await _vectors.UpsertAsync(stored, ct);
        if (stored.Status.IsCurrent())
            await _graph.AddAsync(stored.Namespace, stored, ct);
        await _audit.AppendAsync(
            AuditAction.Create, stored.Namespace, stored.Id,
            $"imported ({stored.Provenance}, {stored.Trust}, {stored.Status}) {ContentDigest(stored.Statement)}", ct);
        return stored;
    }

    private async ValueTask EraseImportedAsync(MemoryNode existing, MemoryNode incoming, DateTimeOffset now, CancellationToken ct)
    {
        if (existing.BlobRef is { } blobRef)
            await _blobs.DeleteAsync(blobRef, ct);
        await _vectors.UpsertAsync(existing.ToTombstone(incoming.RetiredAt ?? now, incoming.StatusReason), ct);
        await _graph.RemoveAsync(existing.Namespace, existing.Id, ct);
        await _audit.AppendAsync(AuditAction.Forget, existing.Namespace, existing.Id, "forgotten by import", ct);
    }

    // Content is fixed per id, so only metadata merges. The later edit wins;
    // access stats take the larger of the two, and trust takes the less
    // believed, so an import can't confirm what a person here hasn't.
    private static bool MergeInto(MemoryNode existing, MemoryNode incoming)
    {
        var changed = false;

        if (incoming.AccessCount > existing.AccessCount)
        {
            existing.AccessCount = incoming.AccessCount;
            changed = true;
        }

        if (incoming.LastAccessedAt > existing.LastAccessedAt)
        {
            existing.LastAccessedAt = incoming.LastAccessedAt;
            changed = true;
        }

        var trust = LessBelieved(existing.Trust, incoming.Trust);
        if (LastChanged(incoming) > LastChanged(existing))
        {
            changed |= existing.Status != incoming.Status
                       || existing.SupersededBy != incoming.SupersededBy
                       || existing.RetiredAt != incoming.RetiredAt
                       || existing.Project != incoming.Project
                       || !existing.Tags.SequenceEqual(incoming.Tags)
                       || !existing.ReinstateHints.SequenceEqual(incoming.ReinstateHints)
                       || existing.StatusReason != incoming.StatusReason
                       || existing.Outcome != incoming.Outcome
                       || existing.Effort != incoming.Effort
                       || existing.Lesson != incoming.Lesson
                       || existing.Conflict != incoming.Conflict
                       || existing.TrueUntil != incoming.TrueUntil;

            existing.Status = incoming.Status;
            existing.SupersededBy = incoming.SupersededBy;
            existing.RetiredAt = incoming.RetiredAt;
            existing.Project = incoming.Project;
            existing.Tags = incoming.Tags;
            existing.ReinstateHints = incoming.ReinstateHints;
            existing.StatusReason = incoming.StatusReason;
            existing.Outcome = incoming.Outcome;
            existing.Effort = incoming.Effort;
            existing.Lesson = incoming.Lesson;
            existing.Conflict = incoming.Conflict;
            existing.TrueUntil = incoming.TrueUntil;
            existing.UpdatedAt = incoming.UpdatedAt ?? existing.UpdatedAt;
        }

        if (trust != existing.Trust)
        {
            existing.Trust = trust;
            changed = true;
        }

        return changed;
    }

    private static DateTimeOffset LastChanged(MemoryNode n)
    {
        var last = n.CreatedAt;
        if (n.RetiredAt is { } retired && retired > last)
            last = retired;
        if (n.UpdatedAt is { } updated && updated > last)
            last = updated;
        return last;
    }

    // Rejected < Candidate < Accepted in how far OllMem believes a memory.
    private static MemoryTrust LessBelieved(MemoryTrust a, MemoryTrust b)
    {
        static int Belief(MemoryTrust t) => t switch
        {
            MemoryTrust.Rejected => 0,
            MemoryTrust.Candidate => 1,
            _ => 2,
        };

        return Belief(a) <= Belief(b) ? a : b;
    }

    // An import can leave two current memories holding one relation: one
    // written here, one brought in. The newer keeps it and the older is
    // superseded, as a remember would have done.
    private async ValueTask<int> ResolveImportedRelationsAsync(IReadOnlyList<MemoryNode> touched, CancellationToken ct)
    {
        var superseded = 0;
        foreach (var group in touched
                     .Where(n => n.Status.IsCurrent() && !IsSyntheticEdge(n))
                     .GroupBy(n => n.Namespace.Key))
        {
            var ns = group.First().Namespace;
            var current = (await _vectors.ListActiveAsync(ns, ct))
                .Where(n => n.Status.IsCurrent() && !IsSyntheticEdge(n))
                .GroupBy(n => n.Edge.RelationKey, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);

            foreach (var relation in current)
            {
                var ordered = relation.OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id).ToList();
                var winner = ordered[0];
                foreach (var loser in ordered.Skip(1))
                {
                    Retire(loser, MemoryStatus.Superseded, winner.Id);
                    loser.Conflict = new ConflictRecord(
                        winner.Id, Conflicts.RelationConfidence, ConflictState.Applied,
                        "import: same subject and predicate", _clock.GetUtcNow());
                    await _vectors.UpsertAsync(loser, ct);
                    await _graph.RemoveAsync(ns, loser.Id, ct);
                    await _audit.AppendAsync(
                        AuditAction.Supersede, ns, loser.Id,
                        $"superseded by {winner.Id} (import: same subject and predicate)", ct);
                    superseded++;
                }

                // The graph's relation index may point at the loser.
                await _graph.AddAsync(ns, winner, ct);
            }
        }

        return superseded;
    }
}
