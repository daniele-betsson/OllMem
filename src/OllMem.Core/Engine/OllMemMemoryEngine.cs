using System.Security.Cryptography;
using System.Text;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;
using OllMem.Core.Reconciliation;
using OllMem.Core.Retrieval;

namespace OllMem.Core.Engine;

/// <summary>
/// Default <see cref="IMemoryEngine"/> wiring the hybrid datastore, extraction,
/// encryption, audit log and time-aware reranking into the high-level
/// remember / recall surface described across the PRD. Lifecycle, labels,
/// suppression and trust live in <c>OllMemMemoryEngine.Lifecycle.cs</c>.
/// </summary>
public sealed partial class OllMemMemoryEngine : IMemoryEngine
{
    // Pull a few extra candidates before reranking so a fresh-but-slightly-less
    // similar memory can overtake a stale-but-more-similar one (PRD REQ-4.2).
    private const int CandidateMultiplier = 4;

    // When filters or suppressions can discard candidates after the search,
    // pull far more so a filtered recall still fills topK.
    private const int FilteredCandidateMultiplier = 25;

    // Minimum raw similarity for a memory from outside the caller's own
    // namespace to be considered at all.
    private const double MinBroadenedSimilarity = 0.15;

    private readonly IEmbeddingService _embeddings;
    private readonly IVectorStore _vectors;
    private readonly IGraphStore _graph;
    private readonly IBlobStore _blobs;
    private readonly IPayloadCipher _cipher;
    private readonly IDecayScorer _decay;
    private readonly IFactExtractor _extractor;
    private readonly IAuditLog _audit;
    private readonly IOwnerLinkStore _ownerLinks;
    private readonly IFactReconciler _reconciler;
    private readonly IMemoryConsolidator _consolidator;
    private readonly ISuppressionStore _suppressions;
    private readonly ReconciliationOptions _reconciliation;
    private readonly RecallOptions _recall;
    private readonly TrustOptions _trust;
    private readonly TimeProvider _clock;

    public OllMemMemoryEngine(
        IEmbeddingService embeddings,
        IVectorStore vectors,
        IGraphStore graph,
        IBlobStore blobs,
        IPayloadCipher cipher,
        IDecayScorer decay,
        IFactExtractor extractor,
        IAuditLog audit,
        TimeProvider? clock = null,
        IOwnerLinkStore? ownerLinks = null,
        IFactReconciler? reconciler = null,
        IMemoryConsolidator? consolidator = null,
        ReconciliationOptions? reconciliation = null,
        RecallOptions? recall = null,
        ISuppressionStore? suppressions = null,
        TrustOptions? trust = null)
    {
        _embeddings = embeddings;
        _vectors = vectors;
        _graph = graph;
        _blobs = blobs;
        _cipher = cipher;
        _decay = decay;
        _extractor = extractor;
        _audit = audit;
        _clock = clock ?? TimeProvider.System;
        _ownerLinks = ownerLinks ?? new Storage.InMemoryOwnerLinkStore();
        _reconciliation = reconciliation ?? new ReconciliationOptions();
        _reconciler = reconciler ?? new ThresholdFactReconciler(_reconciliation);
        _consolidator = consolidator ?? new Consolidation.PassThroughConsolidator();
        _suppressions = suppressions ?? new Storage.InMemorySuppressionStore();
        _trust = trust ?? new TrustOptions();
        _recall = recall ?? new RecallOptions();
        _recall.Validate();
    }

    // ---- Write path ---------------------------------------------------------

    public async ValueTask<RememberResult> RememberAsync(
        Namespace ns,
        string statement,
        GraphEdge? edge = null,
        WriteLabels? labels = null,
        TruthWindow? truth = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(statement))
            throw new ArgumentException("Statement must not be empty.", nameof(statement));
        if (truth is { From: { } from, Until: { } until } && until < from)
            throw new ArgumentException("trueUntil must not be before trueFrom.", nameof(truth));

        var trimmed = statement.Trim();

        // Without a caller-supplied triple there is no relation to reason
        // about, so the edge is synthetic and conflict detection has to be
        // semantic (see StoreFactAsync).
        var resolvedEdge = edge ?? SyntheticEdge(trimmed);
        return await StoreFactAsync(
            ns, trimmed, resolvedEdge, edge is not null,
            new FactOrigin(MemoryProvenance.Remembered, MemoryTrust.Accepted, Normalize(labels), Truth: truth), ct);
    }

    public async ValueTask<IReadOnlyList<RememberResult>> ExtractAndStoreAsync(
        Namespace ns,
        string transcript,
        WriteLabels? labels = null,
        CancellationToken ct = default)
    {
        var origin = new FactOrigin(
            MemoryProvenance.Extracted, DefaultTrust(MemoryProvenance.Extracted), Normalize(labels));

        var facts = await _extractor.ExtractAsync(transcript, ct);
        var results = new List<RememberResult>(facts.Count);
        foreach (var fact in facts)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await StoreFactAsync(ns, fact.Statement, fact.Edge, true, origin, ct));
        }

        return results;
    }

    /// <summary>Where a fact being stored came from, the labels it carries, and the work it records if any.</summary>
    // Structural memories (a document's header and chunks) are keyed by their
    // triple alone, like experience records: neighbouring chunks read alike
    // but must never refresh or supersede each other.
    private sealed record FactOrigin(
        MemoryProvenance Provenance,
        MemoryTrust Trust,
        NormalizedLabels Labels,
        ExperienceRecord? Experience = null,
        bool Structural = false,
        TruthWindow? Truth = null);

    /// <summary>The outcome, effort and lesson of an experience memory, already validated.</summary>
    private sealed record ExperienceRecord(ExperienceOutcome Outcome, int? Effort, string? Lesson);

    private sealed record NormalizedLabels(string? Project, IReadOnlyList<string> Tags)
    {
        public static readonly NormalizedLabels None = new(null, []);
    }

    private static NormalizedLabels Normalize(WriteLabels? labels) =>
        labels is null
            ? NormalizedLabels.None
            : new NormalizedLabels(
                MemoryLabels.NormalizeProject(labels.Project),
                MemoryLabels.RejectReserved(MemoryLabels.NormalizeTags(labels.Tags)));

    /// <summary>The trust a new memory starts with, given how it got in.</summary>
    private MemoryTrust DefaultTrust(MemoryProvenance provenance) =>
        provenance is MemoryProvenance.Extracted or MemoryProvenance.Consolidated && !_trust.AcceptDerivedFacts
            ? MemoryTrust.Candidate
            : MemoryTrust.Accepted;

    private static GraphEdge SyntheticEdge(string statement) => GraphEdge.Create("user", "note", statement);

    // A note edge is what RememberAsync synthesises for a memory with no triple;
    // it isn't a relation anything can conflict with.
    private static bool IsSyntheticEdge(MemoryNode node) =>
        node.Edge.Subject == "user" && node.Edge.Predicate == "note";

    /// <param name="explicitRelation">
    /// Whether <paramref name="edge"/> is a relation the caller actually
    /// asserted. A synthetic note edge must not take part in
    /// subject+predicate conflict resolution: every untyped memory in a
    /// namespace shares the predicate "note", so matching on it would make
    /// each new note retire the one before it.
    /// </param>
    private async ValueTask<RememberResult> StoreFactAsync(
        Namespace ns,
        string statement,
        GraphEdge edge,
        bool explicitRelation,
        FactOrigin origin,
        CancellationToken ct)
    {
        // Needed both to persist the node and to find semantically close
        // memories below, so it is computed once up front.
        var embedding = await _embeddings.EmbedAsync(statement, ct);

        MemoryNode? superseded = null;
        var supersedeReason = "same subject and predicate, new value";
        var confidence = Conflicts.RelationConfidence;

        // Supersessions are recorded on the memory they retire so a review can
        // undo them. A document revision or an experience recorded again is a
        // new version of the same thing, not a contradiction, so it isn't.
        var recordConflict = !origin.Structural;

        // A fact whose truth already ended is history, not the current state:
        // it is stored retired and takes no part in conflict resolution, so
        // "user lived in Lisbon until 2021" never retires "user lives in Porto".
        var historical = origin.Truth?.Until is { } trueUntil && trueUntil <= _clock.GetUtcNow();

        // --- Conflict resolution 1: exact relation (PRD REQ-2.2) --------------
        if (explicitRelation && !historical)
        {
            var existingId = await _graph.FindByRelationAsync(ns, edge.Subject, edge.Predicate, ct);
            if (existingId is { } prevId)
            {
                var prev = await _vectors.GetAsync(prevId, ct);
                if (prev is not null && prev.Status.IsCurrent())
                {
                    if (string.Equals(prev.Edge.Object, edge.Object, StringComparison.OrdinalIgnoreCase))
                    {
                        // Identical assertion: refresh recency instead of duplicating.
                        // A dead end or outcome is an event, not a state: the same
                        // one recorded again later happened again, so it becomes a
                        // new version (a recurrence) unless it repeats a record
                        // made moments ago.
                        if (origin.Experience is null ||
                            _clock.GetUtcNow() - prev.CreatedAt < Experience.RecurrenceWindow)
                            return await RefreshAsync(ns, prev, origin, "duplicate fact refreshed", ct);

                        supersedeReason = "recorded again";
                        recordConflict = false;
                    }

                    superseded = prev;
                }
            }
        }

        // --- Conflict resolution 2: semantic ----------------------------------
        // Catches what the relation check cannot: a paraphrase of an existing
        // fact, and a contradiction expressed through a different predicate.
        // Experience records skip it: two dead ends for neighbouring approaches
        // read alike but are both worth keeping, and a dead end must not
        // retire an ordinary fact (or a success) just by sounding similar. They
        // are keyed by their triple alone.
        if (superseded is null && origin.Experience is null && !origin.Structural && !historical)
        {
            var candidates = await _vectors.SearchAsync(ns, embedding, _reconciliation.MaxCandidates, ct);
            if (candidates.Count > 0)
            {
                var verdict = await _reconciler.ReconcileAsync(statement, edge, candidates, ct);
                var target = verdict.TargetId is { } targetId
                    ? candidates.Select(c => c.Node).FirstOrDefault(n => n.Id == targetId)
                    : null;

                if (target is not null && target.Status.IsCurrent())
                {
                    switch (verdict.Kind)
                    {
                        case ReconcileKind.Duplicate:
                            return await RefreshAsync(
                                ns, target, origin, $"semantic duplicate refreshed ({verdict.Reason})", ct);

                        case ReconcileKind.Supersedes:
                            superseded = target;
                            supersedeReason = $"semantic: {verdict.Reason}";
                            confidence = double.IsFinite(verdict.Confidence)
                                ? Math.Clamp(verdict.Confidence, 0, 1)
                                : Conflicts.UnknownConfidence;
                            break;
                    }
                }
            }
        }

        // A judgement the reconciler isn't sure of retires nothing: the older
        // memory stays current and the pair waits for review. Only semantic
        // verdicts can fall short; an exact relation is certain.
        MemoryNode? contested = null;
        if (superseded is not null && confidence < _reconciliation.AutoSupersedeConfidence)
        {
            contested = superseded;
            superseded = null;
        }

        if (superseded is not null)
        {
            // Retire the old state now so it leaves graph and vector results;
            // the link to its replacement is added once that node has an id.
            Retire(superseded, MemoryStatus.Superseded, successor: null);
            await _vectors.UpsertAsync(superseded, ct);
            await _graph.RemoveAsync(ns, superseded.Id, ct);
        }

        // --- Persist the new memory -------------------------------------------
        // Encrypt the raw payload before it touches the blob layer (PRD REQ-2.3/3.2).
        var encrypted = _cipher.Encrypt(ns.Key, Encoding.UTF8.GetBytes(statement));
        var blobRef = await _blobs.PutAsync(encrypted, ct);

        var node = new MemoryNode
        {
            Id = Guid.NewGuid(),
            Namespace = ns,
            Statement = statement,
            Edge = edge,
            Embedding = embedding,
            BlobRef = blobRef,
            CreatedAt = _clock.GetUtcNow(),
            LastAccessedAt = _clock.GetUtcNow(),
            Project = origin.Labels.Project,
            Tags = origin.Labels.Tags,
            Provenance = origin.Provenance,
            Trust = origin.Trust,
            Outcome = origin.Experience?.Outcome ?? ExperienceOutcome.None,
            Effort = origin.Experience?.Effort,
            Lesson = origin.Experience?.Lesson,
            TrueFrom = origin.Truth?.From,
            TrueUntil = origin.Truth?.Until,
        };

        if (historical)
            Retire(node, MemoryStatus.Superseded, successor: null);

        await _vectors.UpsertAsync(node, ct);
        if (!historical)
            await _graph.AddAsync(ns, node, ct);

        // The audit log is append-only and hash-chained, so it must never hold
        // memory text: a forgotten memory's words would outlive it there. A
        // digest still lets an auditor match an entry to known content.
        await _audit.AppendAsync(
            AuditAction.Create, ns, node.Id,
            $"created ({origin.Provenance}, {origin.Trust}{(historical ? ", historical" : "")}) {ContentDigest(statement)}", ct);

        if (contested is not null)
        {
            // One record per memory: a newer contradiction replaces one still
            // pending, as the more relevant to review. The audit log keeps both.
            contested.Conflict = new ConflictRecord(
                node.Id, confidence, ConflictState.Pending, supersedeReason, _clock.GetUtcNow());
            contested.UpdatedAt = _clock.GetUtcNow();
            await _vectors.UpsertAsync(contested, ct);
            await _audit.AppendAsync(
                AuditAction.Conflict, ns, contested.Id,
                $"conflict with {node.Id} held for review (confidence {confidence:0.##}; {supersedeReason})", ct);
            return new RememberResult(node, null, RememberOutcome.Contested, contested.Id);
        }

        if (superseded is null)
            return new RememberResult(node, null, RememberOutcome.Created);

        // Link old -> new for traceability.
        superseded.SupersededBy = node.Id;
        if (recordConflict)
        {
            superseded.Conflict = new ConflictRecord(
                node.Id, confidence, ConflictState.Applied, supersedeReason, _clock.GetUtcNow());
        }

        await _vectors.UpsertAsync(superseded, ct);
        await _audit.AppendAsync(
            AuditAction.Supersede, ns, superseded.Id,
            recordConflict
                ? $"superseded by {node.Id} ({supersedeReason}; confidence {confidence:0.##})"
                : $"superseded by {node.Id} ({supersedeReason})", ct);

        return new RememberResult(node, superseded.Id, RememberOutcome.Superseded);
    }

    private static string ContentDigest(string statement) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statement)))[..16].ToLowerInvariant();

    private async ValueTask<RememberResult> RefreshAsync(
        Namespace ns, MemoryNode existing, FactOrigin origin, string detail, CancellationToken ct)
    {
        Touch(existing);
        var labels = origin.Labels;

        // A restatement can add labels the original lacked; it never removes
        // any, and never changes a project that is already set.
        var mergedTags = existing.Tags.Concat(labels.Tags).Distinct().Take(MemoryLabels.MaxTags).ToList();
        var project = existing.Project ?? labels.Project;
        if (mergedTags.Count != existing.Tags.Count || project != existing.Project)
        {
            existing.Tags = mergedTags;
            existing.Project = project;
            existing.UpdatedAt = _clock.GetUtcNow();
        }

        // A restatement may say when the fact became (or stops being) true.
        if (origin.Truth is { } truth &&
            (existing.TrueFrom is null && truth.From is not null || existing.TrueUntil is null && truth.Until is not null))
        {
            existing.TrueFrom ??= truth.From;
            existing.TrueUntil ??= truth.Until;
            existing.UpdatedAt = _clock.GetUtcNow();
        }

        // Recording the same outcome again may bring a better effort estimate
        // or the lesson that was missing; what was recorded is kept otherwise.
        if (origin.Experience is { } experience && existing.Outcome == experience.Outcome)
        {
            var effort = experience.Effort ?? existing.Effort;
            var lesson = experience.Lesson ?? existing.Lesson;
            if (effort != existing.Effort || lesson != existing.Lesson)
            {
                existing.Effort = effort;
                existing.Lesson = lesson;
                existing.UpdatedAt = _clock.GetUtcNow();
            }
        }

        await _vectors.UpsertAsync(existing, ct);
        await _audit.AppendAsync(AuditAction.Access, ns, existing.Id, detail, ct);
        return new RememberResult(existing, null, RememberOutcome.Refreshed);
    }

    // ---- Read path ----------------------------------------------------------

    public async ValueTask<IReadOnlyList<ScoredMemory>> RecallAsync(
        Namespace ns,
        string query,
        int topK = 5,
        DateTimeOffset? asOf = null,
        double? minSimilarity = null,
        RecallFilter? filter = null,
        CancellationToken ct = default)
    {
        if (topK <= 0)
            return [];
        if (minSimilarity is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(minSimilarity), "minSimilarity must be within [0, 1].");

        var floor = minSimilarity ?? _recall.MinSimilarity;
        var labelFilter = LabelFilter.From(filter);

        // Valid time and transaction time are separate questions: "what was
        // true then, as we know now" against "what did we believe then".
        var trueAt = filter?.TrueAt;
        if (trueAt is not null && asOf is not null)
            throw new ArgumentException(
                "trueAt (when a fact was true) and asOf (what was believed then) can't be combined; pass one.",
                nameof(asOf));
        var historicalRead = asOf is not null || trueAt is not null;

        // Broaden beyond the exact namespace: a fact stored under a sibling
        // scopeId, a different scope tier, or an owner explicitly linked as
        // the same identity (IOwnerLinkStore — e.g. the same person's other
        // machine) can still be the right answer. Owners are never broadened
        // into implicitly: namespaces are cryptographically compartmentalized
        // per owner (PRD REQ-1.3), so crossing that boundary requires an
        // explicit link the caller created.
        var linkedOwners = await _ownerLinks.GetLinkedOwnersAsync(ns.Owner, ct);
        var suppressions = await _suppressions.ListAsync(linkedOwners, ct);

        // A domain filter reaches every project whose profile declares it.
        if (labelFilter.Domain is { } domain)
            labelFilter = labelFilter with { DomainProjects = ProjectsIn(await ProfilesAsync(linkedOwners, ct), domain) };

        // Dead ends the query names come first, found by a keyword pass that
        // needs no embedding. A historical recall answers about the past, so
        // it carries no present-day warnings.
        var deadEnds = !historicalRead && _recall.MaxDeadEndWarnings > 0
            ? (await FindDeadEndsAsync(linkedOwners, query, labelFilter, suppressions, ct))
                .Take(Math.Min(topK, _recall.MaxDeadEndWarnings))
                .ToList()
            : [];

        var queryEmbedding = await _embeddings.EmbedQueryAsync(query, ct);

        var candidateCount = topK *
            (labelFilter.IsEmpty && suppressions.Count == 0 ? CandidateMultiplier : FilteredCandidateMultiplier);

        IReadOnlyList<(MemoryNode Node, double Similarity)> exact;
        IReadOnlyList<MemoryNode> pool;
        if (asOf is { } at)
        {
            // Historical reads have to see retired facts, which the stores'
            // search methods filter out, so the ranking happens here over the
            // full history instead.
            exact = RankByCosine(
                await ValidAtAsync(await _vectors.ListHistoryAsync(ns, ct), at, ct), queryEmbedding, candidateCount);
            pool = await ValidAtAsync(await _vectors.ListOwnersHistoryAsync(linkedOwners, ct), at, ct);
        }
        else if (trueAt is { } world)
        {
            // Superseded facts were true before they were replaced, so this
            // reads the full history too, judged by each fact's truth window.
            var history = await _vectors.ListOwnersHistoryAsync(linkedOwners, ct);
            var historyById = history.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First());
            pool = history.Where(n => Truth.WasTrueAt(n, world, historyById)).ToList();
            exact = RankByCosine(
                pool.Where(n => string.Equals(n.Namespace.Key, ns.Key, StringComparison.OrdinalIgnoreCase)).ToList(),
                queryEmbedding, candidateCount);
        }
        else
        {
            // The caller's own namespace is always fully considered,
            // independently of how it competes with the broadened pool.
            exact = await _vectors.SearchAsync(ns, queryEmbedding, candidateCount, ct);
            pool = await _vectors.ListOwnersActiveAsync(linkedOwners, ct);
        }

        // One read of the linked owners' memories feeds both passes: the
        // cosine scan, and the BM25 pass that finds exact tokens (an error
        // code, a library or a version) the embedding blurs. A memory that
        // contains a distinctive query term joins the candidates however low
        // the embedding ranks it.
        var broadened = RankByCosine(pool, queryEmbedding, candidateCount);
        var lexical = _recall.LexicalMaxBoost > 1.0
            ? Retrieval.LexicalIndex.Build(pool).Match(query, _recall.LexicalDistinctiveFraction)
            : new Dictionary<Guid, Retrieval.LexicalMatch>();
        var byId = lexical.Count == 0 ? null : pool.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First());
        var lexicalHits = lexical
            .OrderByDescending(m => m.Value.Bm25)
            .Select(m => byId![m.Key])
            .Where(n => n.Embedding.Length == queryEmbedding.Length)
            .Take(candidateCount)
            .Select(n => (Node: n, Similarity: HashingEmbeddingService.CosineSimilarity(queryEmbedding, n.Embedding)));

        var seen = new HashSet<Guid>(exact.Count + broadened.Count);

        // Decay is evaluated at the viewpoint: judging a historical answer by
        // today's clock would fade every fact by the elapsed time.
        var now = asOf ?? _clock.GetUtcNow();
        var scored = new List<ScoredMemory>(exact.Count + broadened.Count);
        foreach (var (node, similarity) in exact.Concat(broadened).Concat(lexicalHits))
        {
            // The broadened pool overlaps the exact one; keep the first (exact)
            // reading of each node so a memory is never scored twice.
            if (!seen.Add(node.Id))
                continue;

            // A person's rejection and an erasure are absolute, at any viewpoint.
            if (node.Trust == MemoryTrust.Rejected || node.Status == MemoryStatus.Forgotten)
                continue;
            if (!labelFilter.Matches(node) || IsSuppressed(node, suppressions))
                continue;

            var affinity = NamespaceAffinityScorer.Score(ns, node.Namespace, linkedOwners);
            var lexicalMatch = lexical.GetValueOrDefault(node.Id);

            // Outside the caller's own namespace, a weak similarity is noise
            // rather than a plausibly-related fact; don't let namespace breadth
            // drag in irrelevant results. Containing every distinctive query
            // term is evidence of relevance in its own right.
            if (affinity < NamespaceAffinityScorer.Exact && similarity < MinBroadenedSimilarity
                && lexicalMatch?.Strong != true)
                continue;

            // The relevance floor reads raw similarity, so decay and affinity
            // can reorder results but never push a relevant memory out.
            if (similarity < floor)
                continue;

            var reinstate = node.Status == MemoryStatus.Deprioritised && MentionsHint(query, node);
            var lifecycleWeight = node.Status == MemoryStatus.Deprioritised && !reinstate
                ? _recall.DeprioritisedWeight
                : 1.0;
            scored.Add(Score(ns, node, similarity, now, linkedOwners, reinstate, lifecycleWeight, lexicalMatch));
        }

        // Time-aware, namespace-aware reranking: similarity × recency/usage
        // weight × namespace affinity × lifecycle × trust × experience ×
        // lexical (PRD REQ-4.2).
        var warnings = deadEnds.Select(d =>
        {
            var similarity = d.Node.Embedding.Length == queryEmbedding.Length
                ? HashingEmbeddingService.CosineSimilarity(queryEmbedding, d.Node.Embedding)
                : 0;
            return Score(ns, d.Node, similarity, now, linkedOwners, false, 1.0, lexical.GetValueOrDefault(d.Node.Id))
                with { DeadEndWarning = true };
        }).ToList();

        var warningIds = warnings.Select(w => w.Node.Id).ToHashSet();
        var ranked = scored
            .Where(s => !warningIds.Contains(s.Node.Id))
            .OrderByDescending(s => s.FinalScore)
            .ThenByDescending(s => s.Node.LastAccessedAt)
            .Take(topK - warnings.Count)
            .ToList();

        // Warnings are never weak (the query named them), but their
        // similarity still sets the bar the other results are judged against.
        var best = warnings.Concat(ranked).Select(s => s.Similarity).DefaultIfEmpty(0).Max();
        ranked = [.. warnings, .. FlagWeakMatches(ranked, best)];

        // Each access entry carries a trace of why the memory came back (the
        // recall's id, a digest of the query and every score factor), so
        // WhyAsync can explain a mention later without the log holding the query.
        var traceId = RecallTrace.NewTraceId();
        var queryDigest = RecallTrace.DigestQuery(query);
        for (var i = 0; i < ranked.Count; i++)
        {
            var item = ranked[i];
            var detail = RecallTrace.FormatDetail(traceId, i + 1, queryDigest, item, asOf);

            // A look into the past must not make a fact look freshly used, so
            // the decay inputs are left exactly as they were. Filler that came
            // back only to fill topK is not a use of the memory either;
            // counting it would let noise earn recency.
            if (!historicalRead && !item.WeakMatch)
            {
                // Recall counts as access: update stats feeding the decay model.
                Touch(item.Node);
                await _vectors.UpsertAsync(item.Node, ct);
            }

            await _audit.AppendAsync(AuditAction.Access, item.Node.Namespace, item.Node.Id, detail, ct);
        }

        return ranked;
    }

    private ScoredMemory Score(
        Namespace ns,
        MemoryNode node,
        double similarity,
        DateTimeOffset now,
        IReadOnlySet<string> linkedOwners,
        bool reinstate,
        double lifecycleWeight,
        Retrieval.LexicalMatch? lexical = null)
    {
        var affinity = NamespaceAffinityScorer.Score(ns, node.Namespace, linkedOwners);
        var trustWeight = node.Trust == MemoryTrust.Candidate ? _recall.CandidateWeight : 1.0;
        var experienceWeight = ExperienceWeight(node);
        var lexicalScore = lexical?.Score ?? 0;
        var lexicalWeight = 1.0 + (_recall.LexicalMaxBoost - 1.0) * lexicalScore;
        var weight = _decay.Weight(node, now);
        return new ScoredMemory(
            node, similarity, weight, affinity,
            similarity * weight * affinity * lifecycleWeight * trustWeight * experienceWeight * lexicalWeight,
            LifecycleWeight: lifecycleWeight,
            TrustWeight: trustWeight,
            ReinstateSuggested: reinstate,
            ExperienceWeight: experienceWeight,
            LexicalScore: lexicalScore,
            LexicalWeight: lexicalWeight,
            LexicalMatch: lexical?.Strong == true);
    }

    /// <summary>
    /// A success ranks higher the harder it was won; a pivot gets half that
    /// lift. Dead ends are not amplified: they surface through the keyword
    /// warnings instead, and a big multiplier would push them over answers.
    /// </summary>
    private double ExperienceWeight(MemoryNode node)
    {
        if (node.Effort is not { } effort || effort <= Experience.MinEffort)
            return 1.0;

        var share = (double)(effort - Experience.MinEffort) / (Experience.MaxEffort - Experience.MinEffort);
        return node.Outcome switch
        {
            ExperienceOutcome.Succeeded => 1.0 + (_recall.ExperienceMaxBoost - 1.0) * share,
            ExperienceOutcome.Pivoted => 1.0 + (_recall.ExperienceMaxBoost - 1.0) * share / 2,
            _ => 1.0,
        };
    }

    /// <summary>
    /// The absolute weakMatch floor in force: the configured one when set,
    /// otherwise the embedding model's own calibration, otherwise none.
    /// </summary>
    public double EffectiveWeakSimilarity =>
        _recall.WeakSimilarity > 0 ? _recall.WeakSimilarity : _embeddings.Calibration?.WeakSimilarity ?? 0;

    /// <summary>The stricter of a requested duplicate threshold and the embedding model's calibrated floor.</summary>
    private double EffectiveDuplicateSimilarity(double requested) =>
        Math.Max(requested, _embeddings.Calibration?.DuplicateSimilarity ?? 0);

    private List<ScoredMemory> FlagWeakMatches(List<ScoredMemory> ranked, double best)
    {
        if (ranked.Count == 0)
            return ranked;

        var relativeFloor = _recall.WeakRelativeToTop > 0 ? best * _recall.WeakRelativeToTop : 0;
        var absoluteFloor = EffectiveWeakSimilarity;

        return ranked
            .Select(s => s with
            {
                // Containing every distinctive query term makes a memory an
                // answer even when the embedding scores it low.
                WeakMatch = !s.LexicalMatch
                    && (s.Similarity < absoluteFloor || s.Similarity < relativeFloor),
            })
            .ToList();
    }

    private static bool MentionsHint(string query, MemoryNode node) =>
        node.ReinstateHints.Any(h => query.Contains(h, StringComparison.OrdinalIgnoreCase));

    private static bool IsSuppressed(MemoryNode node, IReadOnlyList<TopicSuppression> suppressions) =>
        suppressions.Count > 0 && suppressions.Any(s =>
            s.Matches(node.Statement) || s.Matches(node.Edge.Subject) || s.Matches(node.Edge.Object));

    private static bool IsSuppressed(GraphEdge edge, IReadOnlyList<TopicSuppression> suppressions) =>
        suppressions.Count > 0 && suppressions.Any(s =>
            s.Matches(edge.Subject) || s.Matches(edge.Predicate) || s.Matches(edge.Object));

    /// <summary>A recall filter with its labels normalised once.</summary>
    /// <param name="DomainProjects">
    /// The projects that declare <paramref name="Domain"/>, resolved from the
    /// profiles before the filter is applied.
    /// </param>
    private sealed record LabelFilter(
        string? Project,
        IReadOnlyList<string> Tags,
        bool StrictProject,
        string? Domain = null,
        IReadOnlySet<string>? DomainProjects = null)
    {
        public bool IsEmpty => Project is null && Domain is null && Tags.Count == 0 && !StrictProject;

        public static LabelFilter From(RecallFilter? filter) =>
            filter is null
                ? new LabelFilter(null, [], false)
                : new LabelFilter(
                    MemoryLabels.NormalizeProject(filter.Project),
                    MemoryLabels.NormalizeTags(filter.Tags),
                    filter.StrictProject,
                    string.IsNullOrWhiteSpace(filter.Domain) ? null : ProjectDomains.NormalizeDomain(filter.Domain));

        public bool Matches(MemoryNode node)
        {
            if (Project is not null || Domain is not null)
            {
                // In scope: the named project, a project declaring the domain,
                // or a memory tagged with the domain itself. A memory with no
                // project is a general preference or lesson and stays in unless
                // the filter is strict.
                var inScope =
                    (Project is not null && node.Project == Project) ||
                    (Domain is not null &&
                     ((node.Project is not null && DomainProjects?.Contains(node.Project) == true) ||
                      node.Tags.Contains(Domain)));
                if (!inScope && (node.Project is not null || StrictProject))
                    return false;
            }
            else if (StrictProject && node.Project is null)
            {
                return false;
            }

            return Tags.Count == 0 || node.Tags.Any(Tags.Contains);
        }
    }

    // ---- Inspection ---------------------------------------------------------

    public async ValueTask<MemoryDetail?> GetAsync(
        string owner,
        Guid id,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var successor = node.SupersededBy is { } successorId ? await _vectors.GetAsync(successorId, ct) : null;
        var predecessors = (await _vectors.ListHistoryAsync(node.Namespace, ct))
            .Where(n => n.SupersededBy == node.Id)
            .OrderBy(n => n.CreatedAt)
            .ToList();

        return new MemoryDetail(node, node.CreatedAt, await ResolveRetiredAtAsync(node, ct), successor, predecessors);
    }

    public async ValueTask<MemoryPage> ListAsync(
        Namespace ns,
        MemoryStatus? status = null,
        int offset = 0,
        int limit = 50,
        MemoryTrust? trust = null,
        string? project = null,
        CancellationToken ct = default)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 500);
        var projectKey = MemoryLabels.NormalizeProject(project);

        var matching = (await _vectors.ListHistoryAsync(ns, ct))
            .Where(n => status is null || n.Status == status)
            .Where(n => trust is null || n.Trust == trust)
            .Where(n => projectKey is null || n.Project == projectKey)
            .OrderByDescending(n => n.CreatedAt)
            .ThenBy(n => n.Id)
            .ToList();

        return new MemoryPage(matching.Skip(offset).Take(limit).ToList(), matching.Count, offset);
    }

    public async ValueTask<IReadOnlyList<NamespaceStats>> StatsAsync(
        string owner,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var owners = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        return (await _vectors.ListOwnersHistoryAsync(owners, ct))
            .GroupBy(n => n.Namespace.Key)
            .Select(g => new NamespaceStats(
                g.First().Namespace,
                Active: g.Count(n => n.Status == MemoryStatus.Active),
                Deprioritised: g.Count(n => n.Status == MemoryStatus.Deprioritised),
                Archived: g.Count(n => n.Status == MemoryStatus.Archived),
                Superseded: g.Count(n => n.Status == MemoryStatus.Superseded),
                Consolidated: g.Count(n => n.Status == MemoryStatus.Consolidated),
                Forgotten: g.Count(n => n.Status == MemoryStatus.Forgotten),
                Candidates: g.Count(n => n.Trust == MemoryTrust.Candidate && n.Status.IsCurrent()),
                LastWriteAt: g.Max(n => (DateTimeOffset?)n.CreatedAt)))
            .OrderBy(s => s.Namespace.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async ValueTask<IReadOnlySet<string>> VisibleOwnersAsync(
        string owner, bool includeLinkedOwners, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("owner is required.", nameof(owner));

        return includeLinkedOwners
            ? new HashSet<string>(await _ownerLinks.GetLinkedOwnersAsync(owner, ct), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>([owner], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A memory by id, or null when unknown or owned by someone the caller can't see.</summary>
    private async ValueTask<MemoryNode?> FindVisibleAsync(
        string owner, Guid id, bool includeLinkedOwners, CancellationToken ct)
    {
        var visible = await VisibleOwnersAsync(owner, includeLinkedOwners, ct);
        var node = await _vectors.GetAsync(id, ct);
        return node is not null && visible.Contains(node.Namespace.Owner) ? node : null;
    }

    // ---- Graph and history --------------------------------------------------

    public async ValueTask<IReadOnlyList<GraphEdge>> NeighborsAsync(
        Namespace ns,
        string subject,
        string? predicate = null,
        DateTimeOffset? asOf = null,
        CancellationToken ct = default)
    {
        var suppressions = await _suppressions.ListAsync(await _ownerLinks.GetLinkedOwnersAsync(ns.Owner, ct), ct);

        if (asOf is not { } at)
        {
            return (await _graph.NeighborsAsync(ns, subject, predicate, ct))
                .Where(e => !IsSuppressed(e, suppressions))
                .ToList();
        }

        var edges = new List<GraphEdge>();
        foreach (var node in await MatchingHistoryAsync(ns, subject, predicate, ct))
        {
            if (node.Trust == MemoryTrust.Rejected || IsSuppressed(node.Edge, suppressions))
                continue;
            if (await WasValidAtAsync(node, at, ct))
                edges.Add(node.Edge);
        }

        return edges;
    }

    public async ValueTask<IReadOnlyList<MemoryHistoryEntry>> HistoryAsync(
        Namespace ns,
        string subject,
        string? predicate = null,
        CancellationToken ct = default)
    {
        var entries = new List<MemoryHistoryEntry>();
        foreach (var node in (await MatchingHistoryAsync(ns, subject, predicate, ct)).OrderBy(n => n.CreatedAt))
            entries.Add(new MemoryHistoryEntry(node, node.CreatedAt, await ResolveRetiredAtAsync(node, ct)));

        return entries;
    }

    // ---- Consolidation ------------------------------------------------------

    public async ValueTask<ConsolidateResult> ConsolidateAsync(
        Namespace source,
        Namespace target,
        bool dryRun = false,
        WriteLabels? labels = null,
        CancellationToken ct = default)
    {
        if (source.Scope != MemoryScope.Session)
            throw new ArgumentException("Consolidation drains a session namespace.", nameof(source));
        if (target.Scope == MemoryScope.Session)
            throw new ArgumentException(
                "Consolidation promotes into an agent or user namespace.", nameof(target));
        if (!string.Equals(source.Owner, target.Owner, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Source and target must belong to the same owner.", nameof(target));

        var sessionMemories = await _vectors.ListActiveAsync(source, ct);
        if (sessionMemories.Count == 0)
            return new ConsolidateResult([], [], [], dryRun);

        var facts = await _consolidator.ConsolidateAsync(sessionMemories, ct);
        if (dryRun || facts.Count == 0)
            return new ConsolidateResult(facts, [], [], dryRun);

        // Without explicit labels, the facts inherit the project every session
        // memory shares; a session spanning projects gives no single answer.
        var normalized = labels is not null
            ? Normalize(labels)
            : new NormalizedLabels(
                sessionMemories.Select(n => n.Project).Distinct().ToList() is [var only] ? only : null, []);

        // A fact that repeats an accepted session memory word for word carries
        // that memory's standing; anything the consolidator rephrased or merged
        // is the model's conclusion and starts as a candidate.
        var accepted = sessionMemories
            .Where(n => n.Trust == MemoryTrust.Accepted)
            .Select(n => n.Statement.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var promoted = new List<RememberResult>(facts.Count);
        foreach (var fact in facts)
        {
            ct.ThrowIfCancellationRequested();

            var trust = accepted.Contains(fact.Statement.Trim())
                ? MemoryTrust.Accepted
                : DefaultTrust(MemoryProvenance.Consolidated);

            // Facts carry a real relation, and the target namespace's own
            // conflict resolution applies — so consolidating twice promotes
            // nothing new.
            promoted.Add(await StoreFactAsync(
                target, fact.Statement, fact.Edge, true,
                new FactOrigin(MemoryProvenance.Consolidated, trust, normalized), ct));
        }

        // A session memory only has a single successor to point at when the
        // consolidator passed the facts through one for one; a summary that
        // merged several of them has no such mapping.
        var oneToOne = promoted.Count == sessionMemories.Count;

        var retired = new List<Guid>(sessionMemories.Count);
        for (var i = 0; i < sessionMemories.Count; i++)
        {
            var node = sessionMemories[i];
            Retire(node, MemoryStatus.Consolidated, oneToOne ? promoted[i].Node.Id : null);
            await _vectors.UpsertAsync(node, ct);
            await _graph.RemoveAsync(source, node.Id, ct);
            await _audit.AppendAsync(
                AuditAction.Consolidate, source, node.Id, $"consolidated into {target.Key}", ct);
            retired.Add(node.Id);
        }

        return new ConsolidateResult(facts, promoted, retired, false);
    }

    // ---- Owner links --------------------------------------------------------

    public ValueTask LinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default) =>
        _ownerLinks.LinkAsync(ownerA, ownerB, ct);

    public ValueTask UnlinkOwnersAsync(string ownerA, string ownerB, CancellationToken ct = default) =>
        _ownerLinks.UnlinkAsync(ownerA, ownerB, ct);

    public ValueTask<IReadOnlySet<string>> GetLinkedOwnersAsync(string owner, CancellationToken ct = default) =>
        _ownerLinks.GetLinkedOwnersAsync(owner, ct);

    public ValueTask<IReadOnlyList<OwnerLink>> GetAllOwnerLinksAsync(CancellationToken ct = default) =>
        _ownerLinks.GetAllLinksAsync(ct);

    // ---- Helpers ------------------------------------------------------------

    private void Touch(MemoryNode node)
    {
        node.LastAccessedAt = _clock.GetUtcNow();
        node.AccessCount++;
    }

    /// <summary>
    /// Take a memory out of the current state without deleting it, stamping
    /// when it stopped being true so as-of recall and history can place it.
    /// </summary>
    private void Retire(MemoryNode node, MemoryStatus status, Guid? successor)
    {
        node.Status = status;
        node.RetiredAt = _clock.GetUtcNow();
        if (successor is not null)
            node.SupersededBy = successor;
    }

    private async ValueTask<IReadOnlyList<MemoryNode>> MatchingHistoryAsync(
        Namespace ns, string subject, string? predicate, CancellationToken ct)
    {
        // Subjects and predicates are stored normalised by GraphEdge.Create.
        var subjectKey = subject.Trim().ToLowerInvariant();
        var predicateKey = string.IsNullOrWhiteSpace(predicate) ? null : predicate.Trim().ToLowerInvariant();

        return (await _vectors.ListHistoryAsync(ns, ct))
            .Where(n => n.Status != MemoryStatus.Forgotten)
            .Where(n => n.Edge.Subject == subjectKey)
            .Where(n => predicateKey is null || n.Edge.Predicate == predicateKey)
            .ToList();
    }

    /// <summary>The memories of <paramref name="candidates"/> that were current at <paramref name="asOf"/>.</summary>
    private async ValueTask<IReadOnlyList<MemoryNode>> ValidAtAsync(
        IReadOnlyList<MemoryNode> candidates,
        DateTimeOffset asOf,
        CancellationToken ct)
    {
        var results = new List<MemoryNode>();
        foreach (var node in candidates)
        {
            ct.ThrowIfCancellationRequested();

            // A forgotten tombstone has no statement or vector left to match.
            if (node.Status == MemoryStatus.Forgotten)
                continue;
            if (await WasValidAtAsync(node, asOf, ct))
                results.Add(node);
        }

        return results;
    }

    private static List<(MemoryNode Node, double Similarity)> RankByCosine(
        IReadOnlyList<MemoryNode> candidates,
        float[] queryEmbedding,
        int topK) =>
        candidates
            // Vectors from a different embedding model live in an incompatible
            // space; skip them rather than return nonsense similarities.
            .Where(n => n.Embedding.Length == queryEmbedding.Length)
            .Select(n => (Node: n, Similarity: HashingEmbeddingService.CosineSimilarity(queryEmbedding, n.Embedding)))
            .OrderByDescending(r => r.Similarity)
            .Take(Math.Max(0, topK))
            .ToList();

    private async ValueTask<bool> WasValidAtAsync(MemoryNode node, DateTimeOffset asOf, CancellationToken ct)
    {
        if (node.CreatedAt > asOf)
            return false;

        var retiredAt = await ResolveRetiredAtAsync(node, ct);
        return retiredAt is null || retiredAt > asOf;
    }

    /// <summary>
    /// When a memory stopped being current. Memories retired before
    /// <see cref="MemoryNode.RetiredAt"/> existed have to be placed from their
    /// successor instead; one with no successor at all is treated as never
    /// current rather than current forever, so a historical read cannot
    /// resurrect it. Deprioritised and archived memories are not retired:
    /// those are present-day ranking decisions, not changes to what was true.
    /// </summary>
    private async ValueTask<DateTimeOffset?> ResolveRetiredAtAsync(MemoryNode node, CancellationToken ct)
    {
        if (node.RetiredAt is { } retiredAt)
            return retiredAt;
        if (!node.Status.IsRetired())
            return null;

        if (node.SupersededBy is { } successorId)
        {
            var successor = await _vectors.GetAsync(successorId, ct);
            if (successor is not null)
                return successor.CreatedAt;
        }

        return node.CreatedAt;
    }
}
