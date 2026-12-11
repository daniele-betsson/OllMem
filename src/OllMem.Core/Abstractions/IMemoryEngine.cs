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
    Superseded,

    /// <summary>
    /// A new memory was written. It seems to contradict an existing one, but
    /// not surely enough to retire it, so both stay current and the pair waits
    /// in the conflict queue for review.
    /// </summary>
    Contested
}

/// <summary>Outcome of storing one fact, including whether it replaced another.</summary>
/// <param name="Node">The stored memory node — the existing one when refreshed.</param>
/// <param name="SupersededId">The prior memory it replaced, if a conflict was resolved.</param>
/// <param name="Outcome">Which of the write paths was taken.</param>
/// <param name="ContestedId">For <see cref="RememberOutcome.Contested"/>, the memory it conflicts with.</param>
public readonly record struct RememberResult(
    MemoryNode Node,
    Guid? SupersededId,
    RememberOutcome Outcome = RememberOutcome.Created,
    Guid? ContestedId = null);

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

/// <summary>What storing a document did.</summary>
/// <param name="Subject">The graph subject its memories share, e.g. <c>doc:install-guide</c>.</param>
/// <param name="Header">The header memory naming the document.</param>
/// <param name="Chunks">What storing each chunk did, in order.</param>
/// <param name="RetiredChunks">Chunks of an earlier, longer version that were retired.</param>
/// <param name="Extracted">Facts extracted from the chunks, if asked for.</param>
public sealed record DocumentResult(
    string Subject,
    RememberResult Header,
    IReadOnlyList<RememberResult> Chunks,
    int RetiredChunks,
    IReadOnlyList<RememberResult> Extracted);

/// <summary>What declaring a project's profile did.</summary>
/// <param name="Profile">The project's profile as it now reads.</param>
/// <param name="Domains">What storing the domains triple did.</param>
/// <param name="Stack">What storing the stack triple did; null when no stack was given.</param>
public sealed record ProjectProfileResult(ProjectProfile Profile, RememberResult Domains, RememberResult? Stack);

/// <summary>Labels attached to memories at write time.</summary>
/// <param name="Project">The project the memories belong to; null for none.</param>
/// <param name="Tags">Free-form tags; normalised and de-duplicated.</param>
public sealed record WriteLabels(string? Project = null, IReadOnlyList<string>? Tags = null);

/// <summary>Narrows a recall to memories carrying certain labels.</summary>
/// <param name="Project">
/// Only memories of this project, plus (unless <paramref name="StrictProject"/>)
/// memories with no project at all, which are usually general preferences and lessons.
/// </param>
/// <param name="Tags">Only memories carrying at least one of these tags.</param>
/// <param name="StrictProject">Exclude memories that have no project.</param>
/// <param name="TrueAt">
/// Valid time: only memories OllMem now believes were true in the world at
/// this instant, superseded ones included (see <see cref="Truth.WasTrueAt"/>).
/// Can't be combined with <c>asOf</c>.
/// </param>
/// <param name="Domain">
/// A work-type domain (e.g. <c>rust</c>): memories of every project whose
/// profile declares it (see <see cref="IMemoryEngine.SetProjectAsync"/>) and
/// memories tagged with it, plus, unless <paramref name="StrictProject"/>,
/// memories with no project. Combines with <paramref name="Project"/> as either.
/// </param>
public sealed record RecallFilter(
    string? Project = null,
    IReadOnlyList<string>? Tags = null,
    bool StrictProject = false,
    string? Domain = null,
    DateTimeOffset? TrueAt = null);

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

/// <summary>Memory counts for one namespace, by status, plus how many await confirmation.</summary>
public sealed record NamespaceStats(
    Namespace Namespace,
    int Active,
    int Deprioritised,
    int Archived,
    int Superseded,
    int Consolidated,
    int Forgotten,
    int Candidates,
    DateTimeOffset? LastWriteAt)
{
    public int Total => Active + Deprioritised + Archived + Superseded + Consolidated + Forgotten;
}

/// <summary>What a lifecycle call did.</summary>
/// <param name="Node">The memory after the call.</param>
/// <param name="PreviousStatus">Its status before the call.</param>
/// <param name="Changed">False when it was already in the requested state.</param>
public sealed record LifecycleResult(MemoryNode Node, MemoryStatus PreviousStatus, bool Changed);

/// <summary>What a forget did, or would do.</summary>
/// <param name="Targets">
/// The memories erased (or, for a dry run, that would be erased) — their
/// content as it was, so a preview shows what is about to go.
/// </param>
/// <param name="DryRun">Whether this was a preview that changed nothing.</param>
public sealed record ForgetResult(IReadOnlyList<MemoryNode> Targets, bool DryRun);

/// <summary>
/// High-level orchestrator that ties the hybrid datastore, extraction,
/// encryption, audit and reranking together — the surface the SDKs and API
/// sit on top of.
/// </summary>
/// <remarks>
/// Calls that address one memory by id take the caller's <c>owner</c> and
/// return null when the id is unknown or belongs to an owner the caller can't
/// see. <c>includeLinkedOwners</c> lets an owner act on its linked owners'
/// memories, as recall reads them; callers authenticated by signature pass
/// false, since linking is not an authenticated operation.
/// </remarks>
public interface IMemoryEngine
{
    /// <summary>Store a single explicit fact, resolving conflicts (REQ-2.2).</summary>
    /// <param name="truth">
    /// When the fact was true in the world, if known. A window that has
    /// already closed records a historical fact: it is stored retired, so it
    /// never takes a relation from the current answer, and a <c>trueAt</c>
    /// recall finds it.
    /// </param>
    ValueTask<RememberResult> RememberAsync(
        Namespace ns,
        string statement,
        GraphEdge? edge = null,
        WriteLabels? labels = null,
        TruthWindow? truth = null,
        CancellationToken ct = default);

    /// <summary>
    /// Store a document as a header memory plus one memory per chunk, all
    /// under the graph subject <c>doc:&lt;slug of title&gt;</c> and tagged
    /// <c>document</c>. Ingesting the same title again keeps unchanged chunks,
    /// supersedes changed ones and retires chunks past the new end. Chunks skip
    /// semantic de-duplication. With <see cref="Documents.DocumentOptions.Extract"/>,
    /// facts are also extracted from each chunk (as candidates).
    /// </summary>
    ValueTask<DocumentResult> RememberDocumentAsync(
        Namespace ns,
        string title,
        string text,
        Documents.DocumentOptions? options = null,
        WriteLabels? labels = null,
        CancellationToken ct = default);

    /// <summary>
    /// Auto-extract facts from a transcript and store them (REQ-2.1). Returns
    /// the results for each fact persisted. Extracted facts start as
    /// <see cref="MemoryTrust.Candidate"/> unless configured otherwise.
    /// </summary>
    ValueTask<IReadOnlyList<RememberResult>> ExtractAndStoreAsync(
        Namespace ns,
        string transcript,
        WriteLabels? labels = null,
        CancellationToken ct = default);

    /// <summary>
    /// Hybrid recall: semantic search + time-aware reranking (REQ-4.2).
    /// Updates access stats for returned nodes (feeding the decay model).
    /// Suppressed topics and rejected memories are never returned.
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
    /// <param name="filter">Optional project and tag filter.</param>
    ValueTask<IReadOnlyList<ScoredMemory>> RecallAsync(
        Namespace ns,
        string query,
        int topK = 5,
        DateTimeOffset? asOf = null,
        double? minSimilarity = null,
        RecallFilter? filter = null,
        CancellationToken ct = default);

    /// <summary>
    /// One memory by id, whatever its status, with its validity window and the
    /// memories either side of it in its supersession chain. Reading a memory
    /// this way does not count as an access.
    /// </summary>
    ValueTask<MemoryDetail?> GetAsync(
        string owner,
        Guid id,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Why a memory keeps being mentioned: the recalls that returned it, newest
    /// first, each with its rank, the digest of its query and every factor of
    /// its score, read back from the audit log. With <paramref name="query"/>,
    /// only recalls of that query (matched by digest; the log never holds query
    /// text). Null when the id is unknown or not visible to the owner.
    /// </summary>
    ValueTask<RecallExplanation?> WhyAsync(
        string owner,
        Guid id,
        string? query = null,
        int limit = 10,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Page through one namespace's memories, newest first, optionally filtered
    /// by status, trust and project. Listing does not count as an access.
    /// </summary>
    ValueTask<MemoryPage> ListAsync(
        Namespace ns,
        MemoryStatus? status = null,
        int offset = 0,
        int limit = 50,
        MemoryTrust? trust = null,
        string? project = null,
        CancellationToken ct = default);

    /// <summary>
    /// Counts by status for every namespace belonging to <paramref name="owner"/>
    /// (and, optionally, to the owners linked to it).
    /// </summary>
    ValueTask<IReadOnlyList<NamespaceStats>> StatsAsync(
        string owner,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    // ---- Lifecycle ------------------------------------------------------------

    /// <summary>
    /// Turn an active memory down in recall without retiring it. When a later
    /// query mentions one of <paramref name="reinstateHints"/>, the memory
    /// comes back at full weight and is flagged as a reinstate candidate.
    /// Calling it again on a deprioritised memory updates the reason and hints.
    /// </summary>
    ValueTask<LifecycleResult?> DeprioritiseAsync(
        string owner,
        Guid id,
        string reason,
        IReadOnlyList<string>? reinstateHints = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>Keep a memory for history but take it out of recall and the graph.</summary>
    ValueTask<LifecycleResult?> ArchiveAsync(
        string owner,
        Guid id,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Bring a deprioritised or archived memory back to active. Refused for a
    /// retired memory, for one a person rejected, and when a newer memory has
    /// taken over its relation in the meantime.
    /// </summary>
    ValueTask<LifecycleResult?> ReinstateAsync(
        string owner,
        Guid id,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Erase a memory's content: its statement, triple and embedding are
    /// cleared, its encrypted payload is deleted, and a tombstone stays so a
    /// sync can't bring it back. With <paramref name="includeHistory"/> every
    /// earlier version it superseded is erased too. With
    /// <paramref name="dryRun"/> nothing changes and the result shows what would go.
    /// </summary>
    ValueTask<ForgetResult?> ForgetAsync(
        string owner,
        Guid id,
        bool includeHistory = false,
        bool dryRun = false,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Change a memory's labels without re-embedding it. <paramref name="tags"/>
    /// replaces the set (an empty list clears it); otherwise <paramref name="add"/>
    /// and <paramref name="remove"/> adjust it. <paramref name="project"/> null
    /// keeps the project, an empty string clears it.
    /// </summary>
    ValueTask<MemoryNode?> RetagAsync(
        string owner,
        Guid id,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<string>? add = null,
        IReadOnlyList<string>? remove = null,
        string? project = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    // ---- Experience and the graveyard ----------------------------------------

    /// <summary>
    /// Record a dead end: <paramref name="approach"/> was tried and given up
    /// because of <paramref name="reason"/>. Stored as the triple
    /// (approach, abandoned_because, reason), so logging the same approach
    /// again with a new reason supersedes the old one. Recall lists matching
    /// dead ends first and the pre-tool-use hook blocks repeats.
    /// </summary>
    /// <param name="insteadUse">What worked instead, if anything did.</param>
    /// <param name="effort">How much was spent finding out, 1-5.</param>
    ValueTask<RememberResult> LogAbandonedAsync(
        Namespace ns,
        string approach,
        string reason,
        string? insteadUse = null,
        int? effort = null,
        WriteLabels? labels = null,
        CancellationToken ct = default);

    /// <summary>
    /// Record what came of a piece of work, stored as the triple
    /// (task, outcome, succeeded|pivoted|abandoned): one current outcome per
    /// task, so a later outcome supersedes an earlier one. A success ranks
    /// higher in recall the higher its <paramref name="effort"/>; an abandoned
    /// outcome is a dead end and needs a <paramref name="summary"/> saying why.
    /// </summary>
    ValueTask<RememberResult> RecordOutcomeAsync(
        Namespace ns,
        string task,
        ExperienceOutcome outcome,
        int? effort = null,
        string? summary = null,
        string? lesson = null,
        WriteLabels? labels = null,
        CancellationToken ct = default);

    /// <summary>
    /// The current dead ends whose approach <paramref name="text"/> mentions,
    /// best match first, by a keyword pass with no embedding call. With a
    /// project, that project's dead ends plus those with no project. A pure
    /// lookup: nothing is written, so a hook can call it before every tool use.
    /// </summary>
    ValueTask<IReadOnlyList<DeadEndMatch>> CheckAbandonedAsync(
        string owner,
        string text,
        string? project = null,
        int limit = 5,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// What to know at the start of a session, in one read: relevant dead
    /// ends, the user's top preferences, the project's current facts, what
    /// changed recently, stale memories, candidates awaiting confirmation and
    /// active suppressions. Does not count as an access.
    /// </summary>
    ValueTask<Briefing> BriefingAsync(
        string owner,
        string? project = null,
        BriefingOptions? options = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    // ---- Project domains and skills -------------------------------------------

    /// <summary>
    /// Declare the work-type domains a project belongs to (and, optionally, its
    /// stack), stored as the triples (project:&lt;name&gt;, works_in_domains, ...)
    /// and (project:&lt;name&gt;, uses_stack, ...). Declaring again supersedes the
    /// old profile. Domains are normalised and aliases resolved ("py" is "python").
    /// </summary>
    ValueTask<ProjectProfileResult> SetProjectAsync(
        Namespace ns,
        string name,
        IReadOnlyList<string> domains,
        string? stack = null,
        CancellationToken ct = default);

    /// <summary>
    /// The current project profiles visible to an owner (and its linked
    /// owners), optionally only those declaring <paramref name="domain"/>.
    /// </summary>
    ValueTask<IReadOnlyList<ProjectProfile>> ListProjectsAsync(
        string owner,
        string? domain = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Compile a domain's recurring lessons and dead ends into a skill draft
    /// (<c>SKILL.md</c> text whose every rule cites its memories). Only
    /// accepted, active, durable memories of projects declaring the domain, or
    /// tagged with it, count; a rule needs <see cref="Skills.SkillOptions.MinSupport"/>
    /// recordings unless a person blessed one. A read: nothing is written and
    /// no access is recorded. Writing the file is a person's act.
    /// </summary>
    ValueTask<Skills.SkillDraft> CompileSkillAsync(
        string owner,
        string domain,
        Skills.SkillOptions? options = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// For a person, never exposed to agents: bless (or unbless) an accepted
    /// lesson or dead end so the skill compiler makes it a rule without
    /// waiting for it to recur. Stored as the reserved tag <c>skill:blessed</c>.
    /// </summary>
    ValueTask<MemoryNode?> BlessAsync(Guid id, bool blessed = true, CancellationToken ct = default);

    // ---- Topic suppression ----------------------------------------------------

    /// <summary>
    /// Keep every memory mentioning <paramref name="topic"/> out of recall and
    /// graph traversal for this owner (and the owners linked to it) until lifted.
    /// </summary>
    ValueTask<TopicSuppression> SuppressTopicAsync(
        string owner, string topic, string? reason = null, CancellationToken ct = default);

    /// <summary>Lift a suppression; returns whether one existed.</summary>
    ValueTask<bool> UnsuppressTopicAsync(string owner, string topic, CancellationToken ct = default);

    /// <summary>The suppressions that apply to an owner, its linked owners' included.</summary>
    ValueTask<IReadOnlyList<TopicSuppression>> ListSuppressionsAsync(
        string owner, bool includeLinkedOwners = true, CancellationToken ct = default);

    /// <summary>
    /// Record that a fact stopped being true at <paramref name="at"/> (now if
    /// null) with nothing replacing it, e.g. "we stopped using Traefik". An
    /// end in the past or now retires it, like a supersession with no
    /// successor; an end in the future is kept, and maintenance retires the
    /// fact once that time passes. A <c>trueAt</c> recall still finds it for
    /// any instant before the end. Not reversible: remember the fact again if
    /// it is true after all.
    /// </summary>
    /// <exception cref="InvalidOperationException">The memory is not current.</exception>
    /// <exception cref="ArgumentException">The end is before the fact became true.</exception>
    ValueTask<LifecycleResult?> EndValidityAsync(
        string owner,
        Guid id,
        DateTimeOffset? at = null,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    // ---- Maintenance ----------------------------------------------------------

    /// <summary>
    /// Near-duplicate current memories in one namespace, from their stored
    /// vectors: memories about the same subject whose vectors are at least
    /// <paramref name="threshold"/> alike, grouped around the one a merge would
    /// keep. Read-only.
    /// </summary>
    ValueTask<IReadOnlyList<DuplicateCluster>> FindDuplicatesAsync(
        Namespace ns,
        double threshold = 0.92,
        int limit = 50,
        CancellationToken ct = default);

    /// <summary>
    /// One maintenance pass over an owner's namespaces (every owner's when
    /// <paramref name="owner"/> is null): retire facts whose declared end has
    /// passed, archive near-duplicates into the memory they repeat, recheck
    /// with the reconciler the pairs written before it (holding any
    /// contradiction as a pending conflict), and count stale facts. Every
    /// change is reversible and audited.
    /// </summary>
    ValueTask<MaintenanceReport> RunMaintenanceAsync(
        string? owner = null,
        MaintenanceOptions? options = null,
        CancellationToken ct = default);

    // ---- Conflict review ------------------------------------------------------

    /// <summary>
    /// Recorded contradictions between an owner's memories, newest first: by
    /// default only those held for review. A supersession is recorded on the
    /// memory it retired (or, when the reconciler was unsure, would have
    /// retired), with its confidence. Pairs where either memory was forgotten,
    /// rejected or is suppressed are left out.
    /// </summary>
    /// <param name="state">Only conflicts in this state; null for every state.</param>
    ValueTask<IReadOnlyList<MemoryConflict>> ListConflictsAsync(
        string owner,
        ConflictState? state = ConflictState.Pending,
        int limit = 50,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Resolve the recorded conflict between two memories, given in either
    /// order. <see cref="ConflictResolution.Supersedes"/> retires the older one
    /// if it is still current; <see cref="ConflictResolution.BothValid"/> and
    /// <see cref="ConflictResolution.FalsePositive"/> make it current again if
    /// it was superseded; <see cref="ConflictResolution.BothWrong"/> archives
    /// both; <see cref="ConflictResolution.Reopened"/> undoes any supersession
    /// and puts the pair back in the queue. Every change is audited. Returns
    /// null if either id is unknown or not visible to the caller.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No conflict is recorded between them, or the memories' current states
    /// don't allow it (e.g. undoing a supersession while the newer memory holds
    /// the older one's relation).
    /// </exception>
    ValueTask<ConflictResolutionResult?> ResolveConflictAsync(
        string owner,
        Guid idA,
        Guid idB,
        ConflictResolution resolution,
        string? reason = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    // ---- Trust: for a person, never exposed to agents -------------------------

    /// <summary>
    /// Memories with the given trust: across every owner when
    /// <paramref name="owner"/> is null (current memories only), or every
    /// memory of that owner whatever its status.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryNode>> ListByTrustAsync(
        MemoryTrust trust, string? owner = null, CancellationToken ct = default);

    /// <summary>A person confirms a candidate: it becomes <see cref="MemoryTrust.Accepted"/>.</summary>
    ValueTask<MemoryNode?> ConfirmAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// A person judges a memory wrong: it becomes <see cref="MemoryTrust.Rejected"/>
    /// and, if current, archived, so it leaves recall and the graph.
    /// </summary>
    ValueTask<MemoryNode?> RejectAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>
    /// Undo a rejection: the memory goes back to the trust it starts with for
    /// its provenance, and back to active if nothing has taken its relation.
    /// </summary>
    ValueTask<MemoryNode?> RestoreAsync(Guid id, CancellationToken ct = default);

    // ---- Graph, history, consolidation, owners --------------------------------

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
    /// superseded versions that make this possible). Forgotten versions are left out.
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
    /// <param name="labels">
    /// Labels for the promoted facts. When null, they inherit the project the
    /// session memories share, if they all share one.
    /// </param>
    ValueTask<ConsolidateResult> ConsolidateAsync(
        Namespace source,
        Namespace target,
        bool dryRun = false,
        WriteLabels? labels = null,
        CancellationToken ct = default);

    // ---- Portability ------------------------------------------------------------

    /// <summary>
    /// Everything stored for <paramref name="owners"/> (and, optionally, the
    /// owners linked to them), history and tombstones included, with their
    /// owner links and suppressions: a portable copy for another machine or
    /// backend. Null or empty exports the whole store.
    /// </summary>
    ValueTask<Portability.MemoryBundle> ExportAsync(
        IReadOnlyCollection<string>? owners = null,
        bool includeLinkedOwners = true,
        CancellationToken ct = default);

    /// <summary>
    /// Merge a bundle into this store by memory id. A memory erased here is
    /// never brought back, an erasure in the bundle is applied here, trust is
    /// never raised, and the later metadata edit wins. Payloads are encrypted
    /// again under this store's key, and memories embedded with another model
    /// are embedded again.
    /// </summary>
    ValueTask<Portability.ImportResult> ImportAsync(
        Portability.MemoryBundle bundle,
        Portability.ImportOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// Embed stored memories again with the current embedding model, in place:
    /// after switching models, so old vectors stop being skipped as another
    /// model's. By default only memories whose vectors have another length are
    /// embedded again; <paramref name="all"/> embeds every one (same length,
    /// different model). History is included, so past reads keep working;
    /// tombstones have no statement and are left alone. Only the vector
    /// changes: no timestamp, access count or audit entry does.
    /// </summary>
    ValueTask<Portability.ReembedResult> ReembedAsync(
        bool all = false,
        bool dryRun = false,
        IProgress<int>? progress = null,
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
