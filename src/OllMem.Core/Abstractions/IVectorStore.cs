using OllMem.Core.Domain;

namespace OllMem.Core.Abstractions;

/// <summary>
/// Semantic half of the hybrid datastore (PRD REQ-3.1): stores memory nodes
/// and finds the most similar ones for a query embedding.
/// </summary>
public interface IVectorStore
{
    ValueTask UpsertAsync(MemoryNode node, CancellationToken ct = default);

    ValueTask<MemoryNode?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Return the <paramref name="topK"/> active nodes in the namespace ranked
    /// by raw cosine similarity to <paramref name="queryEmbedding"/>.
    /// </summary>
    ValueTask<IReadOnlyList<(MemoryNode Node, double Similarity)>> SearchAsync(
        Namespace ns,
        float[] queryEmbedding,
        int topK,
        CancellationToken ct = default);

    /// <summary>
    /// Like <see cref="SearchAsync"/>, but spanning every namespace belonging to
    /// any of <paramref name="owners"/> — all scopes and scopeIds — so recall can
    /// reach sibling namespaces and linked identities (see
    /// <see cref="IOwnerLinkStore"/>) without loading the whole store.
    /// Owner matching is case-insensitive, matching <see cref="Namespace.Key"/>.
    /// </summary>
    ValueTask<IReadOnlyList<(MemoryNode Node, double Similarity)>> SearchOwnersAsync(
        IReadOnlySet<string> owners,
        float[] queryEmbedding,
        int topK,
        CancellationToken ct = default);

    /// <summary>
    /// The current (active or deprioritised) nodes in every namespace belonging
    /// to any of <paramref name="owners"/>: the rows <see cref="SearchOwnersAsync"/>
    /// ranks. Recall reads them once and runs both the cosine scan and the
    /// lexical (BM25) pass over them. Owner matching is case-insensitive.
    /// Stores that can filter on status should override this rather than
    /// reading the full history.
    /// </summary>
    async ValueTask<IReadOnlyList<MemoryNode>> ListOwnersActiveAsync(
        IReadOnlySet<string> owners,
        CancellationToken ct = default) =>
        (await ListOwnersHistoryAsync(owners, ct)).Where(n => n.Status.IsCurrent()).ToList();

    /// <summary>All active nodes in a namespace (used by conflict resolution).</summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListActiveAsync(Namespace ns, CancellationToken ct = default);

    /// <summary>
    /// Every node in every namespace regardless of status, tombstones
    /// included. Backs export and migration, which must carry history and
    /// erasures to the target so a forgotten memory can't come back.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListAllAsync(CancellationToken ct = default);

    /// <summary>All active nodes across every namespace (used by the graph visualizer).</summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListAllActiveAsync(CancellationToken ct = default);

    /// <summary>
    /// Every node in a namespace regardless of status — superseded and
    /// consolidated included. Backs as-of recall and relation history, which
    /// have to see facts that are no longer current.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListHistoryAsync(Namespace ns, CancellationToken ct = default);

    /// <summary>
    /// Like <see cref="ListHistoryAsync"/> but spanning every namespace
    /// belonging to any of <paramref name="owners"/>, so as-of recall can reach
    /// sibling namespaces and linked identities. Owner matching is
    /// case-insensitive, matching <see cref="Namespace.Key"/>.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListOwnersHistoryAsync(
        IReadOnlySet<string> owners,
        CancellationToken ct = default);

    /// <summary>
    /// The current dead ends (<see cref="ExperienceOutcome.Abandoned"/>
    /// memories) belonging to any of <paramref name="owners"/>. Backs the
    /// keyword pass that runs before every recall and in the pre-tool-use hook,
    /// so stores that can filter on the outcome should override this rather
    /// than reading every memory.
    /// </summary>
    async ValueTask<IReadOnlyList<MemoryNode>> ListDeadEndsAsync(
        IReadOnlySet<string> owners,
        CancellationToken ct = default) =>
        (await ListOwnersHistoryAsync(owners, ct)).Where(n => n.IsDeadEnd).ToList();
}
