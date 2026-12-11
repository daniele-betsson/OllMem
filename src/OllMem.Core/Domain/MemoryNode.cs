namespace OllMem.Core.Domain;

/// <summary>
/// The lifecycle status of a memory. Conflicting facts are never destructively
/// deleted; they are <see cref="Superseded"/> so history is preserved
/// (PRD REQ-2.2, REQ-4.1).
/// </summary>
public enum MemoryStatus
{
    Active = 0,
    Superseded = 1,

    /// <summary>
    /// Promoted out of a session namespace into a durable one by
    /// <c>ConsolidateAsync</c>. Like <see cref="Superseded"/> the row survives
    /// for history and as-of recall; it is simply no longer current.
    /// </summary>
    Consolidated = 2,

    /// <summary>
    /// Still true and still current, but turned down in recall (by
    /// <c>RecallOptions.DeprioritisedWeight</c>) because it should stop
    /// surfacing. Reversible; a query matching one of its reinstate hints lifts
    /// it back to full weight.
    /// </summary>
    Deprioritised = 3,

    /// <summary>
    /// Kept for history but out of recall and out of the graph. Reversible.
    /// </summary>
    Archived = 4,

    /// <summary>
    /// Erased on request. Only a tombstone remains: the statement, triple and
    /// embedding are cleared and the encrypted payload is deleted. The
    /// tombstone exists so a sync from another machine cannot resurrect it.
    /// </summary>
    Forgotten = 5
}

public static class MemoryStatusExtensions
{
    /// <summary>
    /// Part of the current state of the world: searched by recall and present
    /// in the graph. Deprioritised memories are current, just ranked lower.
    /// </summary>
    public static bool IsCurrent(this MemoryStatus status) =>
        status is MemoryStatus.Active or MemoryStatus.Deprioritised;

    /// <summary>
    /// Permanently out of the current state: replaced, consolidated or erased.
    /// Unlike <see cref="MemoryStatus.Archived"/>, these are never reinstated.
    /// </summary>
    public static bool IsRetired(this MemoryStatus status) =>
        status is MemoryStatus.Superseded or MemoryStatus.Consolidated or MemoryStatus.Forgotten;

    /// <summary>The statuses that count as current, for stores that filter on them.</summary>
    public static readonly IReadOnlyList<MemoryStatus> CurrentStatuses =
        [MemoryStatus.Active, MemoryStatus.Deprioritised];
}

/// <summary>How a memory got into the store. Reported, never used for ranking.</summary>
public enum MemoryProvenance
{
    /// <summary>Written before provenance was recorded.</summary>
    Unknown = 0,

    /// <summary>Stated explicitly by a caller through remember.</summary>
    Remembered = 1,

    /// <summary>Mined from a transcript by the fact extractor.</summary>
    Extracted = 2,

    /// <summary>Summarised out of a session by the consolidator.</summary>
    Consolidated = 3
}

/// <summary>
/// Whether OllMem believes a memory, separately from whether it is current.
/// Only a person moves a memory to <see cref="Accepted"/> from
/// <see cref="Candidate"/>, or to <see cref="Rejected"/>; no agent-facing tool can.
/// </summary>
public enum MemoryTrust
{
    /// <summary>Believed. Explicit writes, and everything written before trust existed.</summary>
    Accepted = 0,

    /// <summary>Derived by a model (extraction, consolidation) and not yet confirmed by a person.</summary>
    Candidate = 1,

    /// <summary>Judged wrong by a person. Never returned by recall or graph traversal.</summary>
    Rejected = 2
}

/// <summary>
/// A single unit of memory. Every node is simultaneously a semantic embedding
/// (for similarity search) and a graph node carrying an explicit relationship
/// triple — the hybrid datastore model from PRD REQ-3.1.
/// </summary>
public sealed class MemoryNode
{
    public required Guid Id { get; init; }

    /// <summary>Owning hierarchical namespace (user / agent / session).</summary>
    public required Namespace Namespace { get; init; }

    /// <summary>Human-readable canonical statement, e.g. "User lives in SF".</summary>
    public required string Statement { get; init; }

    /// <summary>Explicit relationship triple for graph traversal.</summary>
    public required GraphEdge Edge { get; init; }

    /// <summary>Normalised semantic embedding of <see cref="Statement"/>.</summary>
    public required float[] Embedding { get; init; }

    /// <summary>
    /// Content address (hash) of the encrypted raw payload in blob storage
    /// (PRD REQ-3.2). Null until persisted to the blob layer.
    /// </summary>
    public string? BlobRef { get; set; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Updated whenever the memory is recalled (drives recency weight).</summary>
    public DateTimeOffset LastAccessedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Number of times this memory has been recalled (drives usage weight).</summary>
    public int AccessCount { get; set; }

    public MemoryStatus Status { get; set; } = MemoryStatus.Active;

    /// <summary>If superseded, the node that replaced this one.</summary>
    public Guid? SupersededBy { get; set; }

    /// <summary>
    /// When this memory stopped being current — set when it is superseded or
    /// consolidated, together with <see cref="Status"/>. Null while active.
    /// Memories written before this field existed leave it null even once
    /// retired; readers resolve that case from <see cref="SupersededBy"/>.
    /// </summary>
    public DateTimeOffset? RetiredAt { get; set; }

    /// <summary>Optional project the memory belongs to, normalised (see <see cref="MemoryLabels"/>).</summary>
    public string? Project { get; set; }

    /// <summary>Free-form labels, normalised and de-duplicated (see <see cref="MemoryLabels"/>).</summary>
    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>How the memory got in. Set once at creation.</summary>
    public MemoryProvenance Provenance { get; init; }

    /// <summary>Whether OllMem believes it.</summary>
    public MemoryTrust Trust { get; set; }

    /// <summary>
    /// Keywords that lift a deprioritised memory back to full weight when a
    /// recall query mentions one of them.
    /// </summary>
    public IReadOnlyList<string> ReinstateHints { get; set; } = [];

    /// <summary>Why the memory was last deprioritised, archived, forgotten or rejected.</summary>
    public string? StatusReason { get; set; }

    /// <summary>
    /// When the memory's metadata (lifecycle state, tags, project, trust) last
    /// changed; null if never. Lets a sync between machines keep the later edit.
    /// </summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// What came of the work this memory records: none for an ordinary fact;
    /// <see cref="ExperienceOutcome.Abandoned"/> marks a dead end.
    /// </summary>
    public ExperienceOutcome Outcome { get; set; }

    /// <summary>How hard the work was, 1 (trivial) to 5 (hard-won); null if not recorded.</summary>
    public int? Effort { get; set; }

    /// <summary>
    /// For a dead end, what worked instead; for another outcome, the lesson
    /// worth keeping. Null when none was recorded.
    /// </summary>
    public string? Lesson { get; set; }

    /// <summary>
    /// A contradiction with a newer memory, recorded on this (the older) one
    /// when a write superseded it or claimed to; null if none was ever recorded.
    /// Metadata, like the lifecycle state: a sync keeps the later edit.
    /// </summary>
    public ConflictRecord? Conflict { get; set; }

    /// <summary>
    /// When the fact became true in the world, if known: valid time, as
    /// opposed to <see cref="CreatedAt"/>, when OllMem learned it. Null means
    /// unknown, which a <c>trueAt</c> recall treats as "for as long as anyone knows".
    /// </summary>
    public DateTimeOffset? TrueFrom { get; set; }

    /// <summary>
    /// When the fact stopped being true in the world, if it has (or will, if
    /// in the future). Null means still true, or ended when a successor
    /// replaced it (see <see cref="Truth.EffectiveUntil"/>).
    /// </summary>
    public DateTimeOffset? TrueUntil { get; set; }

    /// <summary>A current memory recording an abandoned approach.</summary>
    public bool IsDeadEnd => Outcome == ExperienceOutcome.Abandoned && Status.IsCurrent();

    /// <summary>
    /// A copy that keeps identity, namespace and timestamps but none of the
    /// content, for <see cref="MemoryStatus.Forgotten"/>.
    /// </summary>
    /// <summary>
    /// The same memory with another vector, e.g. after the embedding model
    /// changed. Nothing else changes, not even <see cref="UpdatedAt"/>: the
    /// vector is derived from the statement, not an edit to it.
    /// </summary>
    public MemoryNode WithEmbedding(float[] embedding) => new()
    {
        Id = Id,
        Namespace = Namespace,
        Statement = Statement,
        Edge = Edge,
        Embedding = embedding,
        BlobRef = BlobRef,
        CreatedAt = CreatedAt,
        LastAccessedAt = LastAccessedAt,
        AccessCount = AccessCount,
        Status = Status,
        SupersededBy = SupersededBy,
        RetiredAt = RetiredAt,
        Project = Project,
        Tags = Tags,
        Provenance = Provenance,
        Trust = Trust,
        ReinstateHints = ReinstateHints,
        StatusReason = StatusReason,
        UpdatedAt = UpdatedAt,
        Outcome = Outcome,
        Effort = Effort,
        Lesson = Lesson,
        Conflict = Conflict,
        TrueFrom = TrueFrom,
        TrueUntil = TrueUntil,
    };

    public MemoryNode ToTombstone(DateTimeOffset at, string? reason) => new()
    {
        Id = Id,
        Namespace = Namespace,
        Statement = "",
        Edge = new GraphEdge("forgotten", "forgotten", "forgotten"),
        Embedding = [],
        BlobRef = null,
        CreatedAt = CreatedAt,
        LastAccessedAt = LastAccessedAt,
        AccessCount = AccessCount,
        Status = MemoryStatus.Forgotten,
        SupersededBy = SupersededBy,
        RetiredAt = RetiredAt ?? at,
        Provenance = Provenance,
        Trust = Trust,
        StatusReason = reason,
        UpdatedAt = at,
        // Outcome, effort and lesson are content too, so the tombstone drops them.
    };

    /// <summary>
    /// Whether this memory was the current state of the world at
    /// <paramref name="asOf"/>, judged purely from its own timestamps.
    /// Callers holding a retired node with no <see cref="RetiredAt"/> should
    /// resolve the effective retirement instant first (see the engine's
    /// history helpers) rather than relying on this method alone.
    /// </summary>
    public bool IsValidAt(DateTimeOffset asOf) =>
        CreatedAt <= asOf && (RetiredAt is null || RetiredAt > asOf);
}
