using OllMem.Core.Domain;

namespace OllMem.Core.Abstractions;

/// <summary>What storing a fact actually did to the namespace.</summary>
public enum RememberOutcome
{
    /// <summary>A new memory was written.</summary>
    Created,

    /// <summary>An existing memory already said this; its recency was refreshed instead.</summary>
    Refreshed,

    /// <summary>A new memory was written and an existing one it contradicted was retired.</summary>
    Superseded
}

/// <summary>Outcome of storing one fact, including whether it replaced another.</summary>
/// <param name="Node">The stored memory node — the existing one when refreshed.</param>
/// <param name="SupersededId">The prior memory it replaced, if a conflict was resolved.</param>
/// <param name="Outcome">Which of the three write paths was taken.</param>
public readonly record struct RememberResult(
    MemoryNode Node,
    Guid? SupersededId,
    RememberOutcome Outcome = RememberOutcome.Created);

/// <summary>Outcome of promoting a session namespace into a durable one.</summary>
/// <param name="Facts">The durable facts the consolidator produced.</param>
/// <param name="Promoted">
/// What storing each fact did in the target namespace. Empty for a dry run.
/// </param>
/// <param name="RetiredSessionIds">Session memories marked consolidated. Empty for a dry run.</param>
/// <param name="DryRun">Whether this was a preview that changed nothing.</param>
public readonly record struct ConsolidateResult(
    IReadOnlyList<ExtractedFact> Facts,
    IReadOnlyList<RememberResult> Promoted,
    IReadOnlyList<Guid> RetiredSessionIds,
    bool DryRun);

/// <summary>One memory with everything known about its place in history.</summary>
/// <param name="Node">The memory itself.</param>
/// <param name="ValidFrom">When it became the current state (its creation).</param>
/// <param name="ValidTo">When it stopped being current; null while it still is.</param>
/// <param name="Successor">The memory that replaced it, if it was superseded or consolidated one for one.</param>
/// <param name="Predecessors">Memories it replaced, oldest first.</param>
public sealed record MemoryDetail(
    MemoryNode Node,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    MemoryNode? Successor,
    IReadOnlyList<MemoryNode> Predecessors);

/// <summary>One page of a namespace's memories, newest first.</summary>
/// <param name="Items">The memories on this page.</param>
/// <param name="Total">How many memories match the filter across all pages.</param>
/// <param name="Offset">The offset this page starts at.</param>
public sealed record MemoryPage(IReadOnlyList<MemoryNode> Items, int Total, int Offset);

/// <summary>Memory counts for one namespace, by status.</summary>
public sealed record NamespaceStats(
    Namespace Namespace,
    int Active,
    int Superseded,
    int Consolidated,
    DateTimeOffset? LastWriteAt)
{
    public int Total => Active + Superseded + Consolidated;
}

/// <summary>
/// High-level orchestrator that ties the hybrid datastore, extraction,
/// encryption, audit and reranking together — the surface the SDKs and API
/// sit on top of.
/// </summary>
public interface IMemoryEngine
{
    /// <summary>Store a single explicit fact, resolving conflicts (REQ-2.2).</summary>
    ValueTask<RememberResult> RememberAsync(
        Namespace ns,
        string statement,
        GraphEdge? edge = null,
        CancellationToken ct = default);

    /// <summary>
    /// Auto-extract facts from a transcript and store them (REQ-2.1). Returns
    /// the results for each fact persisted.
    /// </summary>
    ValueTask<IReadOnlyList<RememberResult>> ExtractAndStoreAsync(
        Namespace ns,
        string transcript,
        CancellationToken ct = default);

    /// <summary>
    /// Hybrid recall: semantic search + time-aware reranking (REQ-4.2).
    /// Updates access stats for returned nodes (feeding the decay model).
    /// </summary>
    /// <param name="asOf">
    /// Answer as the memory stood at this instant instead of now: facts
    /// recorded later are invisible and facts retired since are current again.
    /// A historical read leaves access stats untouched so it cannot distort
    /// the decay model.
    /// </param>
    /// <param name="minSimilarity">
    /// Drop results below this raw similarity, overriding
    /// <c>RecallOptions.MinSimilarity</c> for this call. Null uses the configured floor.
    /// </param>
    ValueTask<IReadOnlyList<ScoredMemory>> RecallAsync(
        Namespace ns,
        string query,
        int topK = 5,
        DateTimeOffset? asOf = null,
        double? minSimilarity = null,
        CancellationToken ct = default);

    /// <summary>
    /// One memory by id, whatever its status, with its validity window and the
    /// memories either side of it in its supersession chain. Returns null when
    /// the id is unknown or belongs to an owner the caller cannot see. Reading
    /// a memory this way does not count as an access.
    /// </summary>
    /// <param name="owner">The caller's owner identity.</param>
    /// <param name="includeLinkedOwners">
    /// Also allow memories of owners linked to <paramref name="owner"/>, as
    /// recall does. Callers authenticated by signature pass false, since
    /// linking is not an authenticated operation.
    /// </param>
    ValueTask<MemoryDetail?> GetAsync(
        string owner,
        Guid id,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Page through one namespace's memories, newest first, optionally filtered
    /// by status. Listing does not count as an access.
    /// </summary>
    ValueTask<MemoryPage> ListAsync(
        Namespace ns,
        MemoryStatus? status = null,
        int offset = 0,
        int limit = 50,
        CancellationToken ct = default);

    /// <summary>
    /// Counts by status for every namespace belonging to <paramref name="owner"/>
    /// (and, optionally, to the owners linked to it).
    /// </summary>
    ValueTask<IReadOnlyList<NamespaceStats>> StatsAsync(
        string owner,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>Graph traversal: outgoing relationships for an entity (REQ-3.1).</summary>
    /// <param name="asOf">Traverse the graph as it stood at this instant instead of now.</param>
    ValueTask<IReadOnlyList<GraphEdge>> NeighborsAsync(
        Namespace ns,
        string subject,
        string? predicate = null,
        DateTimeOffset? asOf = null,
        CancellationToken ct = default);

    /// <summary>
    /// Every version of a relation over time, oldest first, each with the
    /// window during which it was the current state (REQ-4.1 keeps the
    /// superseded versions that make this possible).
    /// </summary>
    ValueTask<IReadOnlyList<MemoryHistoryEntry>> HistoryAsync(
        Namespace ns,
        string subject,
        string? predicate = null,
        CancellationToken ct = default);

    /// <summary>
    /// Promote what a session learned into a durable namespace: the session's
    /// memories are summarised into facts, stored in <paramref name="target"/>
    /// under the usual conflict resolution, and the originals are marked
    /// consolidated so they leave recall but stay in history.
    /// </summary>
    /// <param name="source">A session-scoped namespace to drain.</param>
    /// <param name="target">An agent- or user-scoped namespace owned by the same owner.</param>
    /// <param name="dryRun">Preview the facts without writing anything.</param>
    ValueTask<ConsolidateResult> ConsolidateAsync(
        Namespace source,
        Namespace target,
        bool dryRun = false,
        CancellationToken ct = default);

    /// <summary>
    /// Declare two owner identities as the same caller (e.g. the same person's
    /// two machines/signing keys), widening recall to consider both without
    /// merging or moving either owner's namespaces.
    /// </summary>
    ValueTask LinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default);

    /// <summary>Remove a previously declared owner link.</summary>
    ValueTask UnlinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default);

    /// <summary>The full linked-owner set for <paramref name="owner"/>, including itself.</summary>
    ValueTask<IReadOnlySet<string>> GetLinkedOwnersAsync(string owner, CancellationToken ct = default);

    /// <summary>Every declared owner link, once per pair. For visualisation/administration.</summary>
    ValueTask<IReadOnlyList<OwnerLink>> GetAllOwnerLinksAsync(CancellationToken ct = default);
}
