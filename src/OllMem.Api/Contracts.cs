using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Engine;

namespace OllMem.Api;

/// <summary>Shared namespace coordinates carried by every request.</summary>
public abstract record ScopedRequest
{
    /// <summary>Owner identity. With signature auth on, must equal the signing public key.</summary>
    public string Owner { get; init; } = "";

    /// <summary>One of: user, agent, session.</summary>
    public string Scope { get; init; } = "user";

    /// <summary>Identifier within the scope (user id, agent id, session id).</summary>
    public string ScopeId { get; init; } = "default";
}

public sealed record RememberRequest : ScopedRequest
{
    public string Statement { get; init; } = "";

    // Optional explicit triple; if omitted a default ("user note") edge is used.
    public string? Subject { get; init; }
    public string? Predicate { get; init; }
    public string? Object { get; init; }

    /// <summary>Optional project the fact belongs to.</summary>
    public string? Project { get; init; }

    /// <summary>Optional tags (at most 20).</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional: when the fact became true, ISO-8601 or e.g. "March 2024", "last year".</summary>
    public string? TrueFrom { get; init; }

    /// <summary>Optional: when it stopped (or will stop) being true. A past date stores it as history.</summary>
    public string? TrueUntil { get; init; }
}

public sealed record ExtractRequest : ScopedRequest
{
    public string Transcript { get; init; } = "";

    /// <summary>Optional project for every extracted fact.</summary>
    public string? Project { get; init; }

    /// <summary>Optional tags for every extracted fact.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
}

public sealed record RecallRequest : ScopedRequest
{
    public string Query { get; init; } = "";
    public int TopK { get; init; } = 5;

    /// <summary>
    /// Optional viewpoint: answer as the memory stood at this instant instead
    /// of now. A historical recall does not update access statistics.
    /// </summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>
    /// Optional relevance floor (0..1) on raw similarity, overriding the
    /// configured <c>OllMem:Recall:MinSimilarity</c> for this request.
    /// </summary>
    public double? MinSimilarity { get; init; }

    /// <summary>Only memories of this project, plus (unless StrictProject) those with no project.</summary>
    public string? Project { get; init; }

    /// <summary>With Project: leave out memories that have no project.</summary>
    public bool StrictProject { get; init; }

    /// <summary>Optional date: only facts true in the world then, superseded ones included. Not with asOf.</summary>
    public string? TrueAt { get; init; }

    /// <summary>Only memories carrying at least one of these tags.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>
    /// A work-type domain: memories of every project declaring it, or tagged
    /// with it, plus (unless StrictProject) those with no project.
    /// </summary>
    public string? Domain { get; init; }
}

/// <summary>Declare a project's domains (and stack) in a namespace.</summary>
public sealed record SetProjectRequest : ScopedRequest
{
    public IReadOnlyList<string> Domains { get; init; } = [];
    public string? Stack { get; init; }
}

public sealed record ProjectProfileDto(
    string Name, IReadOnlyList<string> Domains, string? Stack, DateTimeOffset UpdatedAt, IReadOnlyList<Guid> MemoryIds)
{
    public static ProjectProfileDto From(ProjectProfile p) =>
        new(p.Name, p.Domains, p.Stack, p.UpdatedAt, p.Memories.Select(m => m.Id).ToList());
}

public sealed record SkillRuleDto(
    string Kind, string Text, string? Reason, string? Instead, string? Context,
    int Support, bool Blessed, int? Effort, IReadOnlyList<Guid> Sources)
{
    public static SkillRuleDto From(OllMem.Core.Skills.SkillRule r) => new(
        r.Kind.ToString(), r.Text, r.Reason, r.Instead, r.Context, r.Support, r.Blessed, r.Effort,
        r.Sources.Select(s => s.Id).ToList());
}

/// <summary>A compiled skill preview. Nothing is written; a person installs it with the CLI.</summary>
public sealed record SkillDraftDto(
    string Domain, string Name, string Description, IReadOnlyList<string> Projects, int EvidenceCount,
    IReadOnlyList<SkillRuleDto> Rules, IReadOnlyList<SkillRuleDto> BelowThreshold, string Markdown)
{
    public static SkillDraftDto From(OllMem.Core.Skills.SkillDraft d) => new(
        d.Domain, d.Name, d.Description, d.Projects, d.EvidenceCount,
        d.Rules.Select(SkillRuleDto.From).ToList(), d.BelowThreshold.Select(SkillRuleDto.From).ToList(), d.Markdown);
}

/// <summary>Body of the per-memory lifecycle and label calls.</summary>
public sealed record MemoryActionRequest
{
    public string Owner { get; init; } = "";

    /// <summary>For end: when the fact stopped being true (ISO-8601 or e.g. "last month"); default now.</summary>
    public string? At { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string>? ReinstateHints { get; init; }

    /// <summary>forget: actually erase (otherwise preview).</summary>
    public bool Confirm { get; init; }

    /// <summary>forget: also erase the versions this memory superseded.</summary>
    public bool IncludeHistory { get; init; }

    /// <summary>labels: full replacement for the tags.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<string>? Add { get; init; }
    public IReadOnlyList<string>? Remove { get; init; }

    /// <summary>labels: new project; "" clears it, null keeps it.</summary>
    public string? Project { get; init; }
}

/// <summary>Record a dead end: an approach that was tried and given up.</summary>
public sealed record LogAbandonedRequest : ScopedRequest
{
    public string Approach { get; init; } = "";
    public string Reason { get; init; } = "";

    /// <summary>What worked instead, if anything did.</summary>
    public string? InsteadUse { get; init; }

    /// <summary>Effort spent finding out, 1-5.</summary>
    public int? Effort { get; init; }
    public string? Project { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
}

/// <summary>Record what came of a piece of work.</summary>
public sealed record RecordOutcomeRequest : ScopedRequest
{
    public string Task { get; init; } = "";

    /// <summary>succeeded, pivoted or abandoned.</summary>
    public string Outcome { get; init; } = "";
    public int? Effort { get; init; }

    /// <summary>What happened; required when abandoned.</summary>
    public string? Summary { get; init; }
    public string? Lesson { get; init; }
    public string? Project { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
}

/// <summary>Check text against the known dead ends. A POST so the text stays out of URLs and logs.</summary>
public sealed record CheckAbandonedRequest
{
    public string Owner { get; init; } = "";
    public string Text { get; init; } = "";
    public string? Project { get; init; }
    public int Limit { get; init; } = 5;
}

public sealed record DeadEndMatchDto(
    MemoryDto Memory,
    string Approach,
    string Reason,
    string? InsteadUse,
    bool Strong,
    double Coverage,
    IReadOnlyList<string> MatchedTerms)
{
    public static DeadEndMatchDto From(DeadEndMatch m) => new(
        MemoryDto.From(m.Node), m.Approach, m.Reason, m.Node.Lesson, m.Strong, Math.Round(m.Coverage, 2), m.MatchedTerms);
}

public sealed record BriefingChangeDto(MemoryDto Previous, MemoryDto? Current, DateTimeOffset ChangedAt);

public sealed record BriefingDto(
    string Owner,
    string? Project,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<MemoryDto> DeadEnds,
    IReadOnlyList<MemoryDto> Preferences,
    IReadOnlyList<MemoryDto> ProjectFacts,
    IReadOnlyList<BriefingChangeDto> RecentChanges,
    IReadOnlyList<MemoryDto> Stale,
    int StaleCount,
    IReadOnlyList<MemoryDto> Candidates,
    int CandidateCount,
    IReadOnlyList<string> Suppressions,
    IReadOnlyList<OllMem.Core.Skills.SkillSuggestion> SkillSuggestions,
    string Text,
    int ConflictCount = 0,
    IReadOnlyList<ConflictDto>? Conflicts = null)
{
    public static BriefingDto From(Briefing b) => new(
        b.Owner, b.Project, b.GeneratedAt,
        b.DeadEnds.Select(MemoryDto.From).ToList(),
        b.Preferences.Select(MemoryDto.From).ToList(),
        b.ProjectFacts.Select(MemoryDto.From).ToList(),
        b.RecentChanges.Select(c => new BriefingChangeDto(
            MemoryDto.From(c.Previous), c.Current is null ? null : MemoryDto.From(c.Current), c.ChangedAt)).ToList(),
        b.Stale.Select(MemoryDto.From).ToList(),
        b.StaleCount,
        b.Candidates.Select(MemoryDto.From).ToList(),
        b.CandidateCount,
        b.Suppressions.Select(s => s.Topic).ToList(),
        b.SkillSuggestions,
        b.ToText(),
        b.ConflictCount,
        b.OpenConflicts.Select(ConflictDto.From).ToList());
}

public sealed record SuppressRequest
{
    public string Owner { get; init; } = "";
    public string Topic { get; init; } = "";
    public string? Reason { get; init; }
}

public sealed record SuppressionDto(string Owner, string Topic, string? Reason, DateTimeOffset CreatedAt)
{
    public static SuppressionDto From(TopicSuppression s) => new(s.Owner, s.Topic, s.Reason, s.CreatedAt);
}

public sealed record LifecycleResponse(MemoryDto Memory, string PreviousStatus, bool Changed)
{
    public static LifecycleResponse From(LifecycleResult r) =>
        new(MemoryDto.From(r.Node), r.PreviousStatus.ToString(), r.Changed);
}

public sealed record ForgetResponse(bool DryRun, int Count, IReadOnlyList<MemoryDto> Memories)
{
    public static ForgetResponse From(ForgetResult r) =>
        new(r.DryRun, r.Targets.Count, r.Targets.Select(MemoryDto.From).ToList());
}

/// <summary>One memory by id with its validity window and supersession neighbours.</summary>
public sealed record MemoryDetailDto(
    MemoryDto Memory,
    NamespaceDto Namespace,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    bool Current,
    MemoryDto? SupersededBy,
    IReadOnlyList<MemoryDto> Replaced)
{
    public static MemoryDetailDto From(MemoryDetail d) => new(
        MemoryDto.From(d.Node),
        NamespaceDto.From(d.Node.Namespace),
        d.ValidFrom,
        d.ValidTo,
        d.ValidTo is null,
        d.Successor is { } s ? MemoryDto.From(s) : null,
        d.Predecessors.Select(MemoryDto.From).ToList());
}

public sealed record MemoryPageDto(string Namespace, int Total, int Offset, IReadOnlyList<MemoryDto> Memories)
{
    public static MemoryPageDto From(MemoryPage page, Namespace ns) =>
        new(ns.Key, page.Total, page.Offset, page.Items.Select(MemoryDto.From).ToList());
}

public sealed record NamespaceStatsDto(
    NamespaceDto Namespace,
    int Active,
    int Deprioritised,
    int Archived,
    int Superseded,
    int Consolidated,
    int Forgotten,
    int Candidates,
    DateTimeOffset? LastWriteAt)
{
    public static NamespaceStatsDto From(NamespaceStats s) => new(
        NamespaceDto.From(s.Namespace), s.Active, s.Deprioritised, s.Archived, s.Superseded,
        s.Consolidated, s.Forgotten, s.Candidates, s.LastWriteAt);
}

/// <summary>Promote a session namespace's memories into a durable one.</summary>
public sealed record ConsolidateRequest : ScopedRequest
{
    /// <summary>The session id to drain.</summary>
    public string SessionId { get; init; } = "";

    /// <summary>Where to promote the facts: agent or user.</summary>
    public string TargetScope { get; init; } = "agent";

    public string TargetScopeId { get; init; } = "default";

    /// <summary>Report what would be promoted without writing anything.</summary>
    public bool DryRun { get; init; }

    /// <summary>Optional project for the promoted facts; by default the one the session shares.</summary>
    public string? Project { get; init; }
}

public sealed record EdgeDto(string Subject, string Predicate, string Object)
{
    public static EdgeDto From(GraphEdge e) => new(e.Subject, e.Predicate, e.Object);
}

public sealed record MemoryDto(
    Guid Id,
    string Statement,
    EdgeDto Edge,
    string Status,
    string? BlobRef,
    int AccessCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastAccessedAt,
    DateTimeOffset? RetiredAt,
    Guid? SupersededBy,
    string? Project,
    IReadOnlyList<string> Tags,
    string Provenance,
    string Trust,
    string? StatusReason,
    IReadOnlyList<string> ReinstateHints,
    DateTimeOffset? UpdatedAt,
    string Outcome,
    int? Effort,
    string? Lesson,
    ConflictRecordDto? Conflict = null,
    DateTimeOffset? TrueFrom = null,
    DateTimeOffset? TrueUntil = null)
{
    public static MemoryDto From(MemoryNode n) => new(
        n.Id, n.Statement, EdgeDto.From(n.Edge), n.Status.ToString(),
        n.BlobRef, n.AccessCount, n.CreatedAt, n.LastAccessedAt, n.RetiredAt, n.SupersededBy,
        n.Project, n.Tags, n.Provenance.ToString(), n.Trust.ToString(), n.StatusReason, n.ReinstateHints, n.UpdatedAt,
        n.Outcome.ToString(), n.Effort, n.Lesson, n.Conflict is { } c ? ConflictRecordDto.From(c) : null,
        n.TrueFrom, n.TrueUntil);
}

/// <summary>A contradiction recorded on the older of two memories.</summary>
public sealed record ConflictRecordDto(Guid With, double Confidence, string State, string? Reason, DateTimeOffset DetectedAt)
{
    public static ConflictRecordDto From(ConflictRecord c) =>
        new(c.With, Math.Round(c.Confidence, 3), Conflicts.ToWireName(c.State), c.Reason, c.DetectedAt);
}

/// <summary>A recorded conflict with both memories.</summary>
public sealed record ConflictDto(MemoryDto Older, MemoryDto Newer, double Confidence, string State, string? Reason, DateTimeOffset DetectedAt)
{
    public static ConflictDto From(MemoryConflict c) => new(
        MemoryDto.From(c.Older), MemoryDto.From(c.Newer),
        Math.Round(c.Record.Confidence, 3), Conflicts.ToWireName(c.Record.State), c.Record.Reason, c.Record.DetectedAt);
}

public sealed record DuplicateDto(MemoryDto Memory, double Similarity);

public sealed record DuplicateClusterDto(MemoryDto Keeper, IReadOnlyList<DuplicateDto> Duplicates)
{
    public static DuplicateClusterDto From(DuplicateCluster c) => new(
        MemoryDto.From(c.Keeper), c.Duplicates.Select(d => new DuplicateDto(MemoryDto.From(d.Node), d.Similarity)).ToList());
}

public sealed record MaintenanceResponse(
    DateTimeOffset RanAt,
    bool DryRun,
    int Namespaces,
    int Archived,
    IReadOnlyList<DuplicateClusterDto> Duplicates,
    IReadOnlyList<MemoryDto> Expired,
    IReadOnlyList<ConflictDto> Conflicts,
    int ReconcilerCalls,
    bool ReconcileComplete,
    int StaleCount)
{
    public static MaintenanceResponse From(MaintenanceReport r) => new(
        r.RanAt, r.DryRun, r.Namespaces, r.Archived,
        r.Duplicates.Select(DuplicateClusterDto.From).ToList(),
        r.Expired.Select(MemoryDto.From).ToList(),
        r.Conflicts.Select(ConflictDto.From).ToList(),
        r.ReconcilerCalls, r.ReconcileComplete, r.StaleCount);
}

/// <summary>Run a maintenance pass for an owner.</summary>
public sealed record MaintenanceRequest(
    string? Owner, bool DryRun = true, bool Dedupe = true, bool Reconcile = true, double DuplicateSimilarity = 0.92);

/// <summary>Resolve the recorded conflict between two memories, given in either order.</summary>
/// <param name="Outcome">supersedes, both_valid, both_wrong, false_positive or reopened.</param>
public sealed record ResolveConflictRequest(string? Owner, Guid IdA, Guid IdB, string? Outcome, string? Reason = null);

public sealed record ResolveConflictResponse(ConflictDto Conflict, string PreviousState, bool Changed)
{
    public static ResolveConflictResponse From(ConflictResolutionResult r) =>
        new(ConflictDto.From(r.Conflict), Conflicts.ToWireName(r.PreviousState), r.Changed);
}

public sealed record RememberResponse(MemoryDto Memory, Guid? SupersededId, string Outcome, Guid? ContestedId = null)
{
    public static RememberResponse From(RememberResult r) =>
        new(MemoryDto.From(r.Node), r.SupersededId, r.Outcome.ToString(), r.ContestedId);
}

/// <summary>One version of a relation, with the window it was current for.</summary>
public sealed record HistoryEntryDto(
    MemoryDto Memory,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    bool Current)
{
    public static HistoryEntryDto From(MemoryHistoryEntry e) =>
        new(MemoryDto.From(e.Node), e.ValidFrom, e.ValidTo, e.ValidTo is null);
}

public sealed record ConsolidateFactDto(string Statement, EdgeDto Edge)
{
    public static ConsolidateFactDto From(ExtractedFact f) => new(f.Statement, EdgeDto.From(f.Edge));
}

public sealed record ConsolidateResponse(
    bool DryRun,
    string Target,
    IReadOnlyList<ConsolidateFactDto> Facts,
    IReadOnlyList<RememberResponse> Promoted,
    IReadOnlyList<Guid> RetiredSessionMemories)
{
    public static ConsolidateResponse From(ConsolidateResult r, Namespace target) => new(
        r.DryRun,
        target.Key,
        r.Facts.Select(ConsolidateFactDto.From).ToList(),
        r.Promoted.Select(RememberResponse.From).ToList(),
        r.RetiredSessionIds);
}

public sealed record NamespaceDto(string Owner, string Scope, string ScopeId)
{
    public static NamespaceDto From(Namespace ns) => new(ns.Owner, ns.Scope.ToString(), ns.ScopeId);
}

public sealed record ScoredMemoryDto(
    MemoryDto Memory,
    NamespaceDto Namespace,
    double Similarity,
    double DecayWeight,
    double NamespaceAffinity,
    double FinalScore,
    bool WeakMatch,
    double LifecycleWeight,
    double TrustWeight,
    bool ReinstateSuggested,
    double ExperienceWeight,
    bool DeadEndWarning,
    double LexicalScore,
    double LexicalWeight,
    bool LexicalMatch)
{
    public static ScoredMemoryDto From(ScoredMemory s) => new(
        MemoryDto.From(s.Node),
        NamespaceDto.From(s.Node.Namespace),
        Math.Round(s.Similarity, 4),
        Math.Round(s.DecayWeight, 4),
        Math.Round(s.NamespaceAffinity, 4),
        Math.Round(s.FinalScore, 4),
        s.WeakMatch,
        Math.Round(s.LifecycleWeight, 4),
        Math.Round(s.TrustWeight, 4),
        s.ReinstateSuggested,
        Math.Round(s.ExperienceWeight, 4),
        s.DeadEndWarning,
        Math.Round(s.LexicalScore, 4),
        Math.Round(s.LexicalWeight, 4),
        s.LexicalMatch);
}

public sealed record KeyPairResponse(string PublicKeyHex, string PrivateKeyHex);

/// <summary>A namespace present in the graph dump served to the browser visualizer.</summary>
/// <param name="Affinity">
/// When the request supplies a viewpoint (fromOwner/fromScope/fromScopeId), the
/// namespace-affinity weight recall would apply to this namespace from there —
/// 1.0 for the viewpoint itself, lower for siblings and linked identities.
/// <c>null</c> means recall from the viewpoint cannot reach this namespace at
/// all, or that no viewpoint was supplied.
/// </param>
public sealed record GraphNamespaceDto(
    string Key, string Owner, string Scope, string ScopeId, int MemoryCount, double? Affinity);

/// <summary>A declared equivalence between two owner identities.</summary>
public sealed record OwnerLinkDto(string OwnerA, string OwnerB)
{
    public static OwnerLinkDto From(OwnerLink l) => new(l.OwnerA, l.OwnerB);
}

/// <summary>An entity in the graph dump; entities are scoped to their namespace.</summary>
public sealed record GraphNodeDto(string Id, string Ns, int Degree);

/// <summary>A memory-backed relationship in the graph dump, with metadata for display.</summary>
public sealed record GraphEdgeDto(
    Guid MemoryId,
    string Ns,
    string Subject,
    string Predicate,
    string Object,
    string Statement,
    int AccessCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastAccessedAt)
{
    public static GraphEdgeDto From(MemoryNode n) => new(
        n.Id, n.Namespace.Key, n.Edge.Subject, n.Edge.Predicate, n.Edge.Object,
        n.Statement, n.AccessCount, n.CreatedAt, n.LastAccessedAt);
}

public sealed record GraphResponse(
    IReadOnlyList<GraphNamespaceDto> Namespaces,
    IReadOnlyList<GraphNodeDto> Nodes,
    IReadOnlyList<GraphEdgeDto> Edges,
    IReadOnlyList<OwnerLinkDto> OwnerLinks)
{
    /// <param name="viewpoint">
    /// Optional namespace to score every other namespace against, so the
    /// visualizer can show what a recall from there would reach without
    /// reimplementing <see cref="NamespaceAffinityScorer"/> in the browser.
    /// </param>
    /// <param name="viewpointLinkedOwners">
    /// Owners linked to <paramref name="viewpoint"/>'s owner (including itself).
    /// Namespaces outside this set are unreachable and get a null affinity.
    /// </param>
    public static GraphResponse From(
        IReadOnlyList<MemoryNode> memories,
        IReadOnlyList<OwnerLink> ownerLinks,
        Namespace? viewpoint = null,
        IReadOnlySet<string>? viewpointLinkedOwners = null)
    {
        var edges = memories.Select(GraphEdgeDto.From).ToList();

        // Entities never merge across namespaces (one owner's "user" is not
        // another's); within a namespace they merge case-insensitively because
        // subjects/predicates are stored lower-cased but objects keep their
        // original casing (GraphEdge.Create).
        var nodes = edges
            .SelectMany(e => new[] { (e.Ns, Name: e.Subject), (e.Ns, Name: e.Object) })
            .GroupBy(x => (x.Ns, Key: x.Name.ToLowerInvariant()))
            .Select(g => new GraphNodeDto(g.First().Name, g.Key.Ns, g.Count()))
            .ToList();

        var namespaces = memories
            .GroupBy(m => m.Namespace.Key)
            .Select(g =>
            {
                var ns = g.First().Namespace;
                return new GraphNamespaceDto(
                    ns.Key, ns.Owner, ns.Scope.ToString().ToLowerInvariant(), ns.ScopeId, g.Count(),
                    Affinity(ns, viewpoint, viewpointLinkedOwners));
            })
            .OrderBy(n => n.Key)
            .ToList();

        return new GraphResponse(
            namespaces, nodes, edges, ownerLinks.Select(OwnerLinkDto.From).ToList());
    }

    // Mirrors what RecallAsync does: an owner outside the viewpoint's linked set
    // is filtered out entirely rather than down-weighted, so it has no affinity.
    private static double? Affinity(
        Namespace candidate, Namespace? viewpoint, IReadOnlySet<string>? linkedOwners)
    {
        if (viewpoint is not { } from)
            return null;
        if (linkedOwners is not null && !linkedOwners.Contains(candidate.Owner))
            return null;
        return NamespaceAffinityScorer.Score(from, candidate, linkedOwners);
    }
}

/// <summary>Why a memory was mentioned. A POST so the query stays out of URLs and logs.</summary>
public sealed record WhyRequest
{
    public string Owner { get; init; } = "";
    public string? Query { get; init; }
    public int Limit { get; init; } = 10;
}

public sealed record WhyResponse(
    MemoryDto Memory,
    NamespaceDto Namespace,
    int TimesRecalled,
    string? QueryDigest,
    IReadOnlyList<RecallTrace> Recalls)
{
    public static WhyResponse From(RecallExplanation e) =>
        new(MemoryDto.From(e.Node), NamespaceDto.From(e.Node.Namespace), e.TimesRecalled, e.QueryDigest, e.Traces);
}

/// <summary>Store a document as linked chunks.</summary>
public sealed record RememberDocumentRequest : ScopedRequest
{
    public string Title { get; init; } = "";
    public string Text { get; init; } = "";

    /// <summary>paragraph (default), sentence, markdown or fixed.</summary>
    public string? Strategy { get; init; }
    public int MaxChunkChars { get; init; } = 1200;
    public bool Extract { get; init; }
    public string? Project { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
}

public sealed record DocumentResponse(
    string Subject,
    RememberResponse Header,
    IReadOnlyList<RememberResponse> Chunks,
    int RetiredChunks,
    IReadOnlyList<RememberResponse> Extracted)
{
    public static DocumentResponse From(DocumentResult r) => new(
        r.Subject,
        RememberResponse.From(r.Header),
        r.Chunks.Select(RememberResponse.From).ToList(),
        r.RetiredChunks,
        r.Extracted.Select(RememberResponse.From).ToList());
}
