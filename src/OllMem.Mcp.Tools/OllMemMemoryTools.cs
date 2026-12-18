using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

/// <summary>
/// Exposes the OllMem memory layer to MCP clients (PRD REQ-1.2 — zero-config
/// integration via the Model Context Protocol). Each method becomes an MCP tool;
/// the <see cref="IMemoryEngine"/> parameter is injected from DI while the
/// remaining parameters form the tool's input schema.
/// </summary>
[McpServerToolType]
public static partial class OllMemMemoryTools
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    [McpServerTool(Name = "ollmem_remember")]
    [Description("Store a single fact in the agent's permanent memory. Choose the scope by who the fact is about: the person " +
                 "(user) or the work (agent). " +
                 "Optionally provide an explicit subject/predicate/object relationship triple; contradicting " +
                 "facts for the same subject+predicate automatically supersede the old value.")]
    public static async Task<string> RememberAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description(ScopeGuide.Scope)] string scope,
        [Description(ScopeGuide.ScopeId)] string scopeId,
        [Description("The fact to remember, as a natural-language statement.")] string statement,
        [Description("Optional relationship subject, e.g. 'user'.")] string? subject = null,
        [Description("Optional relationship predicate, e.g. 'lives in'.")] string? predicate = null,
        [Description("Optional relationship object, e.g. 'San Francisco'.")] string? @object = null,
        [Description("Optional project the fact belongs to, e.g. the repository name. Recall can filter on it.")]
        string? project = null,
        [Description("Optional tags (at most 20), e.g. ['docker', 'ci'].")] string[]? tags = null,
        [Description("Optional: when the fact became true, e.g. '2024-03', 'March 2024', 'last year'.")]
        string? trueFrom = null,
        [Description("Optional: when it stopped (or will stop) being true. A date in the past stores it as " +
                     "history, which never replaces the current answer.")] string? trueUntil = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var truth = TruthWindow.Of(ParseDate(trueFrom, nameof(trueFrom)), ParseDate(trueUntil, nameof(trueUntil)));

        GraphEdge? edge = null;
        if (!string.IsNullOrWhiteSpace(subject) &&
            !string.IsNullOrWhiteSpace(predicate) &&
            !string.IsNullOrWhiteSpace(@object))
        {
            edge = GraphEdge.Create(subject!, predicate!, @object!);
        }

        var result = await Run(() => engine.RememberAsync(ns, statement, edge, Labels(project, tags), truth, ct));
        return Serialize(new
        {
            stored = ToMemory(result.Node),
            supersededId = result.SupersededId,
            contestedId = result.ContestedId,
            outcome = result.Outcome.ToString(),
            hint = ContestedHint(result),
        });
    }

    [McpServerTool(Name = "ollmem_extract")]
    [Description("Automatically extract standalone facts, preferences and state changes from a raw conversation " +
                 "transcript and store them. Returns the facts that were persisted. Use lines like 'User: ...' " +
                 "so the agent's own utterances are ignored. Extracted facts start as unconfirmed candidates " +
                 "(trust 'Candidate'), ranked a little lower until a person confirms them.")]
    public static async Task<string> ExtractAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description(ScopeGuide.Scope)] string scope,
        [Description(ScopeGuide.ScopeId)] string scopeId,
        [Description("Raw conversation transcript to mine for facts.")] string transcript,
        [Description("Optional project for every extracted fact.")] string? project = null,
        [Description("Optional tags for every extracted fact.")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var results = await Run(() => engine.ExtractAndStoreAsync(ns, transcript, Labels(project, tags), ct));
        return Serialize(new
        {
            count = results.Count,
            stored = results.Select(r => new
            {
                memory = ToMemory(r.Node),
                supersededId = r.SupersededId,
                contestedId = r.ContestedId,
            }),
        });
    }

    // Length of the statement snippet in a compact recall.
    private const int CompactSnippetLength = 160;

    [McpServerTool(Name = "ollmem_recall")]
    [Description("Recall the most relevant memories for a query using hybrid search (embeddings plus exact-token " +
                 "BM25 matching) with time-aware reranking (recent and frequently used facts are prioritised). " +
                 "Returns ranked memories with scores; weakMatch marks results that are probably filler rather than " +
                 "answers, and lexicalMatch marks results containing every distinctive query word (an error code, a " +
                 "library, a version), which are real matches even at low similarity. Pass asOf to answer as the " +
                 "memory stood at a past instant instead of now, trueAt to ask what was true in the world then " +
                 "(superseded facts included), and compact=true for a token-cheap list of ids " +
                 "and snippets (fetch the full memory with ollmem_get). Dead ends the query names come first, " +
                 "flagged deadEndWarning: that approach was tried and abandoned, so don't repeat it.")]
    public static async Task<string> RecallAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Natural-language query describing what to recall.")] string query,
        [Description(ScopeGuide.RecallScope)] string? scope = null,
        [Description(ScopeGuide.RecallScopeId)] string? scopeId = null,
        [Description("Maximum number of memories to return (1-100). Default 5.")] int topK = 5,
        [Description("Optional ISO-8601 instant, e.g. '2026-01-31T00:00:00Z'. Recall the memory as it stood " +
                     "then: facts recorded later are invisible and facts retired since are current again. " +
                     "A historical recall does not count as an access.")] string? asOf = null,
        [Description("Optional relevance floor (0-1): drop results whose raw similarity is below it. " +
                     "Overrides the server's configured floor for this call.")] double? minSimilarity = null,
        [Description("Return only id, namespace, a short snippet and the scores. Default false.")] bool compact = false,
        [Description("Optional project filter: memories of this project plus memories with no project.")]
        string? project = null,
        [Description("With project: leave out memories that have no project. Default false.")] bool strictProject = false,
        [Description("Optional tag filter: only memories carrying at least one of these tags.")] string[]? tags = null,
        [Description("Optional work-type domain, e.g. 'docker': memories of every project declaring it " +
                     "(ollmem_set_project) or tagged with it, plus memories with no project unless strictProject.")]
        string? domain = null,
        [Description("Optional date, e.g. '2023-06', 'March 2022' or '2 years ago': only facts true in the world " +
                     "then, including ones replaced since. Can't be combined with asOf.")] string? trueAt = null,
        CancellationToken ct = default)
    {
        // Reading the wrong scope only reorders results, so recall has a default;
        // a write to the wrong scope is kept, so the writing tools have none.
        var ns = ResolveNamespace(owner, string.IsNullOrWhiteSpace(scope) ? "agent" : scope, scopeId);
        var at = ParseDate(trueAt, nameof(trueAt));
        var filter = project is null && tags is null && domain is null && !strictProject && at is null
            ? null
            : new RecallFilter(project, tags, strictProject, domain, at);
        var results = await Run(() => engine.RecallAsync(
            ns, query, Math.Clamp(topK, 1, 100), ParseAsOf(asOf), minSimilarity, filter, ct));

        if (compact)
        {
            return Serialize(results.Select(s => new
            {
                id = s.Node.Id,
                @namespace = s.Node.Namespace.Key,
                snippet = Snippet(s.Node.Statement),
                similarity = Math.Round(s.Similarity, 4),
                finalScore = Math.Round(s.FinalScore, 4),
                weakMatch = s.WeakMatch,
                status = s.Node.Status == MemoryStatus.Active ? null : s.Node.Status.ToString(),
                trust = s.Node.Trust == MemoryTrust.Accepted ? null : s.Node.Trust.ToString(),
                reinstateSuggested = s.ReinstateSuggested ? true : (bool?)null,
                deadEndWarning = s.DeadEndWarning ? true : (bool?)null,
                lexicalMatch = s.LexicalMatch ? true : (bool?)null,
            }));
        }

        return Serialize(results.Select(s => new
        {
            memory = ToMemory(s.Node),
            @namespace = ToNamespace(s.Node.Namespace),
            similarity = Math.Round(s.Similarity, 4),
            decayWeight = Math.Round(s.DecayWeight, 4),
            namespaceAffinity = Math.Round(s.NamespaceAffinity, 4),
            finalScore = Math.Round(s.FinalScore, 4),
            weakMatch = s.WeakMatch,
            lifecycleWeight = s.LifecycleWeight == 1.0 ? (double?)null : Math.Round(s.LifecycleWeight, 4),
            trustWeight = s.TrustWeight == 1.0 ? (double?)null : Math.Round(s.TrustWeight, 4),
            reinstateSuggested = s.ReinstateSuggested ? true : (bool?)null,
            experienceWeight = s.ExperienceWeight == 1.0 ? (double?)null : Math.Round(s.ExperienceWeight, 4),
            deadEndWarning = s.DeadEndWarning ? true : (bool?)null,
            lexicalScore = s.LexicalScore == 0 ? (double?)null : Math.Round(s.LexicalScore, 4),
            lexicalWeight = s.LexicalWeight == 1.0 ? (double?)null : Math.Round(s.LexicalWeight, 4),
            lexicalMatch = s.LexicalMatch ? true : (bool?)null,
        }));
    }

    [McpServerTool(Name = "ollmem_get")]
    [Description("Fetch one memory by id, whatever its status, with when it was current (validFrom/validTo), " +
                 "the memory that replaced it and the ones it replaced. Use after a compact recall, or to inspect " +
                 "a supersededId. Memories of unlinked owners are never returned. Does not count as an access.")]
    public static async Task<string> GetAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        CancellationToken ct = default)
    {
        var memoryId = ParseId(id);
        var detail = await engine.GetAsync(owner, memoryId, includeLinkedOwners: true, ct);
        if (detail is null)
            return Serialize(new { found = false, id = memoryId });

        return Serialize(new
        {
            found = true,
            memory = ToMemory(detail.Node),
            @namespace = ToNamespace(detail.Node.Namespace),
            validFrom = detail.ValidFrom,
            validTo = detail.ValidTo,
            current = detail.ValidTo is null,
            supersededBy = detail.Successor is { } successor ? ToMemory(successor) : null,
            replaced = detail.Predecessors.Select(ToMemory),
        });
    }

    [McpServerTool(Name = "ollmem_list")]
    [Description("Page through the memories of one exact namespace, newest first, optionally filtered by status " +
                 "(Active, Superseded or Consolidated). Unlike recall this does not broaden to other namespaces " +
                 "and does not count as an access.")]
    public static async Task<string> ListAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description(ScopeGuide.Scope)] string scope,
        [Description(ScopeGuide.ScopeId)] string scopeId,
        [Description("Optional status filter: Active, Deprioritised, Archived, Superseded, Consolidated or Forgotten.")]
        string? status = null,
        [Description("How many memories to skip. Default 0.")] int offset = 0,
        [Description("Page size (1-500). Default 50.")] int limit = 50,
        [Description("Return snippets instead of full memories. Default false.")] bool compact = false,
        [Description("Optional trust filter: Accepted, Candidate or Rejected.")] string? trust = null,
        [Description("Optional project filter (exact).")] string? project = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var page = await engine.ListAsync(ns, ParseStatus(status), offset, limit, ParseTrust(trust), project, ct);

        return Serialize(new
        {
            @namespace = ns.Key,
            total = page.Total,
            offset = page.Offset,
            count = page.Items.Count,
            memories = compact
                ? page.Items.Select(n => (object)new { id = n.Id, status = n.Status.ToString(), snippet = Snippet(n.Statement), createdAt = n.CreatedAt })
                : page.Items.Select(ToMemory),
        });
    }

    [McpServerTool(Name = "ollmem_stats")]
    [Description("Count memories by status in every namespace of an owner, including the owners linked to it, " +
                 "so you can see which scopes and scopeIds actually hold memory.")]
    public static async Task<string> StatsAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Include namespaces of linked owners. Default true.")] bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var stats = await engine.StatsAsync(owner, includeLinkedOwners, ct);
        return Serialize(new
        {
            namespaces = stats.Count,
            active = stats.Sum(s => s.Active),
            total = stats.Sum(s => s.Total),
            byNamespace = stats.Select(s => new
            {
                @namespace = ToNamespace(s.Namespace),
                active = s.Active,
                deprioritised = s.Deprioritised,
                archived = s.Archived,
                superseded = s.Superseded,
                consolidated = s.Consolidated,
                forgotten = s.Forgotten,
                candidates = s.Candidates,
                lastWriteAt = s.LastWriteAt,
            }),
        });
    }

    [McpServerTool(Name = "ollmem_health")]
    [Description("Report how this OllMem server is running: version, storage backend, which embedding model and " +
                 "language model are in use (or whether it fell back to the offline components), recall " +
                 "thresholds and memory counts. Use it when recall quality looks off.")]
    public static async Task<string> HealthAsync(
        IServiceProvider services,
        [Description("Also verify the whole audit hash chain (slower on large logs). Default false.")] bool verifyAudit = false,
        CancellationToken ct = default)
    {
        var embeddings = services.GetService(typeof(IEmbeddingService)) as IEmbeddingService;
        var vectors = services.GetService(typeof(IVectorStore)) as IVectorStore;
        var recall = services.GetService(typeof(OllMem.Core.Retrieval.RecallOptions)) as OllMem.Core.Retrieval.RecallOptions;
        var ollamaOptions = services.GetService(typeof(OllMem.Models.Ollama.OllamaOptions)) as OllMem.Models.Ollama.OllamaOptions;
        var ollama = services.GetService(typeof(OllMem.Models.Ollama.OllamaClient)) as OllMem.Models.Ollama.OllamaClient;
        var audit = services.GetService(typeof(IAuditLog)) as IAuditLog;
        var chat = services.GetService(typeof(IChatModel)) as IChatModel;
        var llamaCpp = services.GetService(typeof(OllMem.Models.LlamaCpp.LlamaCppChatModel)) as OllMem.Models.LlamaCpp.LlamaCppChatModel;
        var llamaCppStatus = services.GetService(typeof(OllMem.Models.LlamaCpp.LlamaCppChatStatus)) as OllMem.Models.LlamaCpp.LlamaCppChatStatus;
        var onnxOptions = services.GetService(typeof(OllMem.Models.Onnx.OnnxEmbeddingOptions)) as OllMem.Models.Onnx.OnnxEmbeddingOptions;
        var onnxStatus = services.GetService(typeof(OllMem.Models.Onnx.OnnxEmbeddingStatus)) as OllMem.Models.Onnx.OnnxEmbeddingStatus;

        int? activeMemories = vectors is null ? null : (await vectors.ListAllActiveAsync(ct)).Count;
        bool? auditIntact = verifyAudit && audit is not null ? await audit.VerifyAsync(ct) : null;

        return Serialize(new
        {
            status = "ok",
            version = typeof(OllMemMemoryTools).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion,
            storage = TypeName(vectors),
            embeddings = new { implementation = TypeName(embeddings), dimensions = embeddings?.Dimensions },
            extractor = TypeName(services.GetService(typeof(IFactExtractor))),
            reconciler = TypeName(services.GetService(typeof(IFactReconciler))),
            consolidator = TypeName(services.GetService(typeof(IMemoryConsolidator))),
            chat = chat is null ? null : new { model = chat.Name, available = chat.IsAvailable },
            llamaCpp = llamaCppStatus is null
                ? null
                : new
                {
                    model = llamaCpp?.ModelPath,
                    found = llamaCppStatus.Found,
                    loaded = llamaCpp?.IsLoaded,
                    problem = llamaCppStatus.Problem ?? llamaCpp?.Problem,
                },
            onnx = onnxOptions is null
                ? null
                : new
                {
                    model = onnxOptions.ModelPath,
                    loaded = onnxStatus?.Loaded,
                    problem = onnxStatus?.Problem,
                },
            ollama = ollamaOptions is null
                ? null
                : new
                {
                    endpoint = ollamaOptions.Endpoint,
                    available = ollama?.IsAvailable,
                    embeddingModel = ollamaOptions.EmbeddingModel,
                    chatModel = ollamaOptions.ChatModel,
                },
            recall = recall is null
                ? null
                : new
                {
                    recall.MinSimilarity,
                    recall.WeakSimilarity,
                    recall.WeakRelativeToTop,
                    calibratedWeakSimilarity = embeddings?.Calibration?.WeakSimilarity,
                    calibratedDuplicateSimilarity = embeddings?.Calibration?.DuplicateSimilarity,
                },
            activeMemories,
            auditChainIntact = auditIntact,
        });
    }

    [McpServerTool(Name = "ollmem_neighbors")]
    [Description("Traverse the knowledge graph: list the relationships (edges) for an entity, optionally filtered " +
                 "by predicate. For example subject='user' returns everything currently known about the user. " +
                 "Pass asOf to traverse the graph as it stood at a past instant.")]
    public static async Task<string> NeighborsAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description(ScopeGuide.Scope)] string scope,
        [Description(ScopeGuide.ScopeId)] string scopeId,
        [Description("Entity to inspect, e.g. 'user'.")] string subject,
        [Description("Optional predicate filter, e.g. 'lives in'.")] string? predicate = null,
        [Description("Optional ISO-8601 instant to traverse the graph as it stood then.")] string? asOf = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var edges = await engine.NeighborsAsync(ns, subject, predicate, ParseAsOf(asOf), ct);
        return Serialize(edges.Select(e => new { e.Subject, e.Predicate, e.Object }));
    }

    [McpServerTool(Name = "ollmem_history")]
    [Description("Show how a relationship changed over time: every version of it, oldest first, each with the " +
                 "window it was true for. validTo is null for the version that is still current. Use this to " +
                 "answer 'what did we believe before' and 'when did this change'.")]
    public static async Task<string> HistoryAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description(ScopeGuide.Scope)] string scope,
        [Description(ScopeGuide.ScopeId)] string scopeId,
        [Description("Entity to inspect, e.g. 'user'.")] string subject,
        [Description("Optional predicate filter, e.g. 'lives in'.")] string? predicate = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var entries = await engine.HistoryAsync(ns, subject, predicate, ct);
        return Serialize(new
        {
            count = entries.Count,
            entries = entries.Select(e => new
            {
                memory = ToMemory(e.Node),
                validFrom = e.ValidFrom,
                validTo = e.ValidTo,
                current = e.ValidTo is null,
            }),
        });
    }

    [McpServerTool(Name = "ollmem_consolidate")]
    [Description("Wrap up a session: summarise everything stored in a session scope into durable facts, save " +
                 "them in an agent or user scope, and mark the session memories consolidated so they leave " +
                 "recall but stay in history. Run with dryRun=true first to see what would be promoted. " +
                 "Safe to run twice — the second run finds nothing left to promote.")]
    public static async Task<string> ConsolidateAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The session id to drain (the scopeId of the session-scoped memories).")] string sessionId,
        [Description("Where to promote the facts: 'agent' or 'user'. Default 'agent'.")] string targetScope = "agent",
        [Description("Identifier within the target scope. Default 'default'.")] string targetScopeId = "default",
        [Description("Preview only: report the facts without writing anything. Default false.")] bool dryRun = false,
        [Description("Optional project for the promoted facts. By default they inherit the project the session's " +
                     "memories share, if they all share one.")] string? project = null,
        CancellationToken ct = default)
    {
        var source = ResolveNamespace(owner, "session", sessionId);
        var target = ResolveNamespace(owner, targetScope, targetScopeId);
        var result = await Run(() => engine.ConsolidateAsync(
            source, target, dryRun, project is null ? null : new WriteLabels(project), ct));

        return Serialize(new
        {
            dryRun = result.DryRun,
            target = target.Key,
            facts = result.Facts.Select(f => new
            {
                statement = f.Statement,
                edge = new { f.Edge.Subject, f.Edge.Predicate, f.Edge.Object },
            }),
            promoted = result.Promoted.Select(r => new
            {
                outcome = r.Outcome.ToString(),
                memory = ToMemory(r.Node),
                supersededId = r.SupersededId,
            }),
            retiredSessionMemories = result.RetiredSessionIds,
        });
    }

    [McpServerTool(Name = "ollmem_link_owners")]
    [Description("Declare two owner identities as the same real-world caller (e.g. the same person's " +
                 "two machines, each with its own signing key). Linked owners keep separate, separately " +
                 "encrypted namespaces — nothing is merged or moved — but ollmem_recall broadens across " +
                 "them so the same person's memory is visible regardless of which machine wrote it. " +
                 "Links are symmetric and transitive.")]
    public static async Task<string> LinkOwnersAsync(
        IMemoryEngine engine,
        [Description("First owner identity.")] string owner,
        [Description("Second owner identity to declare equivalent to the first.")] string otherOwner,
        CancellationToken ct = default)
    {
        await engine.LinkOwnersAsync(owner, otherOwner, ct);
        var linked = await engine.GetLinkedOwnersAsync(owner, ct);
        return Serialize(new { linkedOwners = linked.OrderBy(o => o, StringComparer.OrdinalIgnoreCase) });
    }

    [McpServerTool(Name = "ollmem_unlink_owners")]
    [Description("Remove a previously declared link between two owner identities.")]
    public static async Task<string> UnlinkOwnersAsync(
        IMemoryEngine engine,
        [Description("First owner identity.")] string owner,
        [Description("Second owner identity to unlink from the first.")] string otherOwner,
        CancellationToken ct = default)
    {
        await engine.UnlinkOwnersAsync(owner, otherOwner, ct);
        var linked = await engine.GetLinkedOwnersAsync(owner, ct);
        return Serialize(new { linkedOwners = linked.OrderBy(o => o, StringComparer.OrdinalIgnoreCase) });
    }

    [McpServerTool(Name = "ollmem_linked_owners")]
    [Description("List every owner identity currently linked (directly or transitively) to the given owner, including itself.")]
    public static async Task<string> LinkedOwnersAsync(
        IMemoryEngine engine,
        [Description("Owner identity to inspect.")] string owner,
        CancellationToken ct = default)
    {
        var linked = await engine.GetLinkedOwnersAsync(owner, ct);
        return Serialize(new { linkedOwners = linked.OrderBy(o => o, StringComparer.OrdinalIgnoreCase) });
    }

    private static DateTimeOffset? ParseAsOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateTimeOffset.TryParse(
                value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;

        throw new McpException($"asOf must be an ISO-8601 instant, e.g. '2026-01-31T00:00:00Z'.");
    }

    private static Namespace ResolveNamespace(string owner, string scope, string? scopeId)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new McpException("owner is required.");
        if (!Enum.TryParse<MemoryScope>(scope, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new McpException("scope must be one of: user, agent, session. " + ScopeGuide.Scope);

        return new Namespace(owner, parsed, string.IsNullOrWhiteSpace(scopeId) ? "default" : scopeId);
    }

    private static MemoryStatus? ParseStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (Enum.TryParse<MemoryStatus>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;

        throw new McpException(
            "status must be one of: Active, Deprioritised, Archived, Superseded, Consolidated, Forgotten.");
    }

    private static MemoryTrust? ParseTrust(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (Enum.TryParse<MemoryTrust>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;

        throw new McpException("trust must be one of: Accepted, Candidate, Rejected.");
    }

    private static WriteLabels? Labels(string? project, string[]? tags) =>
        project is null && tags is null ? null : new WriteLabels(project, tags);

    private static DateTimeOffset? ParseDate(string? value, string name)
    {
        try
        {
            return Truth.ParseOptionalDate(value, DateTimeOffset.UtcNow, name);
        }
        catch (ArgumentException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static Guid ParseId(string id) =>
        Guid.TryParse(id, out var parsed) ? parsed : throw new McpException("id must be a GUID.");

    private static string Snippet(string statement) =>
        statement.Length <= CompactSnippetLength ? statement : statement[..CompactSnippetLength].TrimEnd() + "…";

    private static string? TypeName(object? service) => service?.GetType().Name;

    private static object ToNamespace(Namespace ns) =>
        new { ns.Owner, scope = ns.Scope.ToString(), ns.ScopeId };

    private static object ToMemory(MemoryNode n) => new
    {
        id = n.Id,
        statement = n.Statement,
        edge = new { n.Edge.Subject, n.Edge.Predicate, n.Edge.Object },
        status = n.Status.ToString(),
        accessCount = n.AccessCount,
        createdAt = n.CreatedAt,
        lastAccessedAt = n.LastAccessedAt,
        retiredAt = n.RetiredAt,
        supersededBy = n.SupersededBy,
        project = n.Project,
        tags = n.Tags.Count == 0 ? null : n.Tags,
        provenance = n.Provenance.ToString(),
        trust = n.Trust.ToString(),
        statusReason = n.StatusReason,
        reinstateHints = n.ReinstateHints.Count == 0 ? null : n.ReinstateHints,
        updatedAt = n.UpdatedAt,
        outcome = n.Outcome == ExperienceOutcome.None ? null : n.Outcome.ToString(),
        effort = n.Effort,
        lesson = n.Lesson,
        conflict = n.Conflict is { } c ? ToConflictRecord(c) : null,
        trueFrom = n.TrueFrom,
        trueUntil = n.TrueUntil,
    };

    private static object ToConflictRecord(ConflictRecord c) => new
    {
        with = c.With,
        confidence = Math.Round(c.Confidence, 3),
        state = Conflicts.ToWireName(c.State),
        reason = c.Reason,
        detectedAt = c.DetectedAt,
    };

    private static string? ContestedHint(RememberResult result) =>
        result.Outcome == RememberOutcome.Contested
            ? $"This seems to contradict memory {result.ContestedId}, but not surely enough to retire it, so both " +
              "stay current. If you know which is right, resolve it with ollmem_resolve; ollmem_conflicts lists open ones."
            : null;

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
