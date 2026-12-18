using OllMem.Api;
using OllMem.Api.Admin;
using OllMem.Api.Mcp;
using OllMem.Core;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Models.Ollama;
using OllMem.Models.LlamaCpp;
using OllMem.Models.Onnx;
using OllMem.Storage.Firestore;
using OllMem.Storage.Git;
using OllMem.Storage.Sqlite;

// OllMem HTTP server: the REST API under /v1 (optionally Ed25519-signed), the
// MCP tools over streamable HTTP at /mcp (access keys + OAuth 2.1, see
// Mcp/McpEndpoint.cs), the admin panel at /admin (Admin/AdminEndpoints.cs)
// and the graph visualizer at /graph. docs/developer-guide/remote-access.md
// describes how each is authenticated.
// Started directly (a .NET global tool, a login task) rather than by a launcher
// that sources ollmem.env: read it here. Variables already set win.
OllMem.Core.Configuration.OllMemEnvFile.Load();

var builder = WebApplication.CreateBuilder(args);

// API options (OllMem:RequireSignature, OllMem:MaxClockSkewSeconds).
var apiOptions = builder.Configuration.GetSection("OllMem").Get<OllMemApiOptions>() ?? new OllMemApiOptions();
builder.Services.AddSingleton(apiOptions);

// Opt into persistent storage, registered before AddOllMemMemory so its TryAdd
// defaults don't take effect: git-synced storage when OllMem:Git:Path is
// configured (shared memory across machines via OllMem:Git:RemoteUrl), then
// Firestore when OllMem:Firestore:ProjectId is configured (managed cloud
// memory — pairs with a Firebase Hosting + Cloud Run deployment), otherwise
// SQLite when OllMem:Sqlite:Path is configured.
var gitSection = builder.Configuration.GetSection("OllMem:Git");
var firestoreSection = builder.Configuration.GetSection("OllMem:Firestore");
var sqlitePath = builder.Configuration["OllMem:Sqlite:Path"];
if (!string.IsNullOrWhiteSpace(gitSection["Path"]))
    builder.Services.AddOllMemGitStorage(o => gitSection.Bind(o));
else if (!string.IsNullOrWhiteSpace(firestoreSection["ProjectId"]))
    builder.Services.AddOllMemFirestoreStorage(o => firestoreSection.Bind(o));
else if (!string.IsNullOrWhiteSpace(sqlitePath))
    builder.Services.AddOllMemSqliteStorage(sqlitePath);

// In-process embeddings (ONNX Runtime): off unless OllMem:Onnx:ModelDirectory
// names the folder `ollmem-mcp models pull` filled. Registered first, so it
// wins over Ollama for embeddings; extraction stays with Ollama or the rules.
builder.Services.AddOllMemOnnxEmbeddings(o =>
    builder.Configuration.GetSection("OllMem:Onnx").Bind(o));

// In-process chat (llama.cpp): off unless OllMem:LlamaCpp:Model names a GGUF
// file or a model Ollama has pulled ("ollama:llama3.2"). Registered before
// Ollama, so it wins for extraction, contradiction checks and consolidation.
builder.Services.AddOllMemLlamaCppChat(o =>
    builder.Configuration.GetSection("OllMem:LlamaCpp").Bind(o));

// Free, open-source model backend (local Ollama) — enabled by default, no API
// key needed. If no Ollama server is running, OllMem keeps its deterministic
// offline components. Configure or disable via the OllMem:Ollama section.
builder.Services.AddOllMemOllamaModels(o =>
    builder.Configuration.GetSection("OllMem:Ollama").Bind(o));

// Register the OllMem memory layer. A master key may be supplied via
// OllMem:MasterKeyBase64; otherwise an ephemeral key is generated.
builder.Services.AddOllMemMemory(o =>
{
    o.MasterKeyBase64 = builder.Configuration["OllMem:MasterKeyBase64"];
    builder.Configuration.GetSection("OllMem:Recall").Bind(o.Recall);
    builder.Configuration.GetSection("OllMem:Trust").Bind(o.Trust);
});

builder.Services.AddProblemDetails();

// Dedupe, expiry of ended facts and a reconciler recheck on a timer
// (OllMem:Maintenance section, see MaintenanceServiceOptions).
var maintenance = new MaintenanceServiceOptions();
builder.Configuration.GetSection("OllMem:Maintenance").Bind(maintenance);
builder.Services.AddSingleton(maintenance);
builder.Services.AddHostedService<MaintenanceService>();

// The ollmem_* MCP tools over streamable HTTP at /mcp, with access keys and
// a built-in OAuth 2.1 sign-in (OllMem:Mcp section, see McpEndpointOptions).
builder.Services.AddOllMemMcpEndpoint(builder.Configuration, apiOptions.RequireSignature);

// The admin panel at /admin, for a person (OllMem:Admin section, see AdminOptions).
builder.Services.AddOllMemAdmin(builder.Configuration);

var app = builder.Build();

app.UseMiddleware<SignatureAuthMiddleware>();
app.MapOllMemMcpEndpoint();
app.MapOllMemAdmin();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "ollmem-v2" }));

// Browser UI for exploring the memory graph (fetches /v1/graph).
app.MapGet("/graph", (IWebHostEnvironment env) => AdminEndpoints.StaticPage(env, "graph.html"));

// Dev helper: mint an Ed25519 keypair for signing requests (PRD REQ-1.3).
app.MapPost("/v1/keypair", (ISignatureScheme scheme) =>
{
    var (pub, priv) = scheme.GenerateKeyPair();
    return Results.Ok(new KeyPairResponse(pub, priv));
});

var v1 = app.MapGroup("/v1");

// Store a single explicit fact (REQ-1.1, REQ-2.2, REQ-3.1).
v1.MapPost("/remember", async (RememberRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });
    if (string.IsNullOrWhiteSpace(req.Statement))
        return Results.BadRequest(new { error = "statement is required" });

    GraphEdge? edge = null;
    if (!string.IsNullOrWhiteSpace(req.Subject) &&
        !string.IsNullOrWhiteSpace(req.Predicate) &&
        !string.IsNullOrWhiteSpace(req.Object))
    {
        edge = GraphEdge.Create(req.Subject!, req.Predicate!, req.Object!);
    }

    var labels = req.Project is null && req.Tags is null ? null : new WriteLabels(req.Project, req.Tags);
    return await BadInputAs400(async () =>
    {
        var now = DateTimeOffset.UtcNow;
        var truth = TruthWindow.Of(
            Truth.ParseOptionalDate(req.TrueFrom, now, "trueFrom"), Truth.ParseOptionalDate(req.TrueUntil, now, "trueUntil"));
        return RememberResponse.From(await engine.RememberAsync(ns, req.Statement, edge, labels, truth, ct));
    });
});

// Auto-extract facts from a transcript and store them (REQ-2.1).
v1.MapPost("/extract", async (ExtractRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var labels = req.Project is null && req.Tags is null ? null : new WriteLabels(req.Project, req.Tags);
    return await BadInputAs400(async () =>
    {
        var payload = (await engine.ExtractAndStoreAsync(ns, req.Transcript, labels, ct))
            .Select(RememberResponse.From).ToList();
        return new { count = payload.Count, memories = payload };
    });
});

// Store a document as linked chunks under doc:<slug>.
v1.MapPost("/documents", async (RememberDocumentRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var strategy = OllMem.Core.Documents.ChunkStrategy.Paragraph;
    if (!string.IsNullOrWhiteSpace(req.Strategy)
        && (!Enum.TryParse(req.Strategy, ignoreCase: true, out strategy) || !Enum.IsDefined(strategy)))
        return Results.BadRequest(new { error = "strategy must be one of: paragraph, sentence, markdown, fixed" });

    var labels = req.Project is null && req.Tags is null ? null : new WriteLabels(req.Project, req.Tags);
    return await BadInputAs400(async () => DocumentResponse.From(await engine.RememberDocumentAsync(
        ns, req.Title, req.Text, new OllMem.Core.Documents.DocumentOptions(strategy, req.MaxChunkChars, Extract: req.Extract),
        labels, ct)));
});

// Hybrid recall with time-aware reranking (REQ-4.2).
v1.MapPost("/recall", async (RecallRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });
    if (string.IsNullOrWhiteSpace(req.Query))
        return Results.BadRequest(new { error = "query is required" });

    if (req.MinSimilarity is < 0 or > 1)
        return Results.BadRequest(new { error = "minSimilarity must be within [0, 1]" });

    return await BadInputAs400(async () =>
    {
        var trueAt = Truth.ParseOptionalDate(req.TrueAt, DateTimeOffset.UtcNow, "trueAt");
        var filter = req.Project is null && req.Tags is null && req.Domain is null && !req.StrictProject && trueAt is null
            ? null
            : new RecallFilter(req.Project, req.Tags, req.StrictProject, req.Domain, trueAt);
        return (await engine.RecallAsync(
                ns, req.Query, Math.Clamp(req.TopK, 1, 100), req.AsOf, req.MinSimilarity, filter, ct))
            .Select(ScoredMemoryDto.From).ToList();
    });
});

// One memory by id, whatever its status, with its supersession neighbours.
// A caller verified by signature only sees its own owner's memories: owner
// links are not authenticated, so they don't widen what a signed caller reads.
v1.MapGet("/memories/{id:guid}", async (
    Guid id, string? owner, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    var req = new RememberRequest { Owner = owner ?? "" };
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var detail = await engine.GetAsync(ns.Owner, id, includeLinkedOwners: !IsSigned(ctx), ct);
    return detail is null ? Results.NotFound() : Results.Ok(MemoryDetailDto.From(detail));
});

// Page through one exact namespace, newest first.
v1.MapGet("/memories", async (
    string owner, string scope, string scopeId, string? status, int? offset, int? limit, string? trust, string? project,
    HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    var req = new RememberRequest { Owner = owner, Scope = scope, ScopeId = scopeId };
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    MemoryStatus? parsedStatus = null;
    if (!string.IsNullOrWhiteSpace(status))
    {
        if (!Enum.TryParse<MemoryStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
            return Results.BadRequest(new
            {
                error = "status must be one of: Active, Deprioritised, Archived, Superseded, Consolidated, Forgotten",
            });
        parsedStatus = s;
    }

    MemoryTrust? parsedTrust = null;
    if (!string.IsNullOrWhiteSpace(trust))
    {
        if (!Enum.TryParse<MemoryTrust>(trust, ignoreCase: true, out var t) || !Enum.IsDefined(t))
            return Results.BadRequest(new { error = "trust must be one of: Accepted, Candidate, Rejected" });
        parsedTrust = t;
    }

    var page = await engine.ListAsync(ns, parsedStatus, offset ?? 0, limit ?? 50, parsedTrust, project, ct);
    return Results.Ok(MemoryPageDto.From(page, ns));
});

// Lifecycle and labels for one memory. Resolving the owner through the normal
// path means a signed caller can only act on its own owner's memories. A
// transition the memory's state doesn't allow is a 409.
var memory = v1.MapGroup("/memories/{id:guid}");

memory.MapPost("/deprioritise", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var r = await engine.DeprioritiseAsync(owner, id, req.Reason ?? "", req.ReinstateHints, !IsSigned(ctx), ct);
        return r is null ? null : LifecycleResponse.From(r);
    }));

memory.MapPost("/archive", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var r = await engine.ArchiveAsync(owner, id, req.Reason, !IsSigned(ctx), ct);
        return r is null ? null : LifecycleResponse.From(r);
    }));

memory.MapPost("/reinstate", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var r = await engine.ReinstateAsync(owner, id, !IsSigned(ctx), ct);
        return r is null ? null : LifecycleResponse.From(r);
    }));

// Without confirm=true this only previews what would be erased.
memory.MapPost("/forget", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var r = await engine.ForgetAsync(owner, id, req.IncludeHistory, !req.Confirm, req.Reason, !IsSigned(ctx), ct);
        return r is null ? null : ForgetResponse.From(r);
    }));

memory.MapPost("/labels", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var node = await engine.RetagAsync(owner, id, req.Tags, req.Add, req.Remove, req.Project, !IsSigned(ctx), ct);
        return node is null ? null : MemoryDto.From(node);
    }));

// Why a memory was mentioned: the recalls that returned it, with their scores.
memory.MapPost("/why", (Guid id, WhyRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(new MemoryActionRequest { Owner = req.Owner }, ctx, async owner =>
    {
        var why = await engine.WhyAsync(owner, id, req.Query, req.Limit, !IsSigned(ctx), ct);
        return why is null ? null : WhyResponse.From(why);
    }));

// Topic suppressions for an owner. Signed callers see and change only their own.
v1.MapGet("/suppressions", async (string? owner, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var list = await engine.ListSuppressionsAsync(ns.Owner, !IsSigned(ctx), ct);
    return Results.Ok(new { suppressions = list.Select(SuppressionDto.From).ToList() });
});

v1.MapPost("/suppressions", async (SuppressRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = req.Owner }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });
    if (string.IsNullOrWhiteSpace(req.Topic))
        return Results.BadRequest(new { error = "topic is required" });

    try
    {
        return Results.Ok(SuppressionDto.From(await engine.SuppressTopicAsync(ns.Owner, req.Topic, req.Reason, ct)));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

v1.MapDelete("/suppressions", async (string? owner, string? topic, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });
    if (string.IsNullOrWhiteSpace(topic))
        return Results.BadRequest(new { error = "topic is required" });

    return await engine.UnsuppressTopicAsync(ns.Owner, topic, ct) ? Results.NoContent() : Results.NotFound();
});

// Valid time: a fact stopped being true with nothing replacing it.
memory.MapPost("/end", (Guid id, MemoryActionRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(req, ctx, async owner =>
    {
        var at = Truth.ParseOptionalDate(req.At, DateTimeOffset.UtcNow, "at");
        var result = await engine.EndValidityAsync(owner, id, at, req.Reason, !IsSigned(ctx), ct);
        return result is null ? null : LifecycleResponse.From(result);
    }));

// Dedupe and maintenance. Signed callers act only on their own owner.
v1.MapGet("/duplicates", async (
    string? owner, string? scope, string? scopeId, double? threshold, int? limit,
    HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "", Scope = scope ?? "", ScopeId = scopeId ?? "" },
            ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () =>
    {
        var clusters = await engine.FindDuplicatesAsync(ns, threshold ?? 0.92, Math.Clamp(limit ?? 50, 1, 500), ct);
        return new { count = clusters.Count, clusters = clusters.Select(DuplicateClusterDto.From).ToList() };
    });
});

v1.MapPost("/maintenance", async (MaintenanceRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = req.Owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    // Out-of-range options are an ArgumentException too, so a 400.
    return await BadInputAs400(async () => MaintenanceResponse.From(await engine.RunMaintenanceAsync(
        ns.Owner,
        new MaintenanceOptions
        {
            DryRun = req.DryRun,
            Dedupe = req.Dedupe,
            Reconcile = req.Reconcile,
            DuplicateSimilarity = req.DuplicateSimilarity,
        },
        ct)));
});

// The conflict review queue. Signed callers see and resolve only their own
// owner's conflicts; a resolution the memories' states don't allow is a 409.
v1.MapGet("/conflicts", async (string? owner, string? state, int? limit, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    ConflictState? filter;
    try
    {
        filter = state is null ? ConflictState.Pending : Conflicts.ParseStateFilter(state);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    var list = await engine.ListConflictsAsync(ns.Owner, filter, Math.Clamp(limit ?? 50, 1, 500), !IsSigned(ctx), ct);
    return Results.Ok(new { count = list.Count, conflicts = list.Select(ConflictDto.From).ToList() });
});

v1.MapPost("/conflicts/resolve", (ResolveConflictRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
    MemoryAction(new MemoryActionRequest { Owner = req.Owner ?? "" }, ctx, async owner =>
    {
        var result = await engine.ResolveConflictAsync(
            owner, req.IdA, req.IdB, Conflicts.ParseResolution(req.Outcome ?? ""), req.Reason, !IsSigned(ctx), ct);
        return result is null ? null : ResolveConflictResponse.From(result);
    }));

// Experience and the graveyard. Bad input (blank approach, effort outside
// 1-5, an unknown outcome) is a 400.
v1.MapPost("/abandoned", async (LogAbandonedRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var labels = req.Project is null && req.Tags is null ? null : new WriteLabels(req.Project, req.Tags);
    return await BadInputAs400(async () => RememberResponse.From(
        await engine.LogAbandonedAsync(ns, req.Approach, req.Reason, req.InsteadUse, req.Effort, labels, ct)));
});

v1.MapPost("/outcomes", async (RecordOutcomeRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var labels = req.Project is null && req.Tags is null ? null : new WriteLabels(req.Project, req.Tags);
    return await BadInputAs400(async () => RememberResponse.From(await engine.RecordOutcomeAsync(
        ns, req.Task, Experience.ParseOutcome(req.Outcome), req.Effort, req.Summary, req.Lesson, labels, ct)));
});

// A lookup, but a POST so the checked text stays out of URLs and access logs.
v1.MapPost("/abandoned/check", async (CheckAbandonedRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = req.Owner }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () =>
    {
        var matches = await engine.CheckAbandonedAsync(ns.Owner, req.Text, req.Project, req.Limit, !IsSigned(ctx), ct);
        return new { count = matches.Count, deadEnds = matches.Select(DeadEndMatchDto.From).ToList() };
    });
});

// The session-start briefing; `text` holds the compact form a hook injects.
v1.MapGet("/briefing", async (string? owner, string? project, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () =>
        BriefingDto.From(await engine.BriefingAsync(ns.Owner, project, null, !IsSigned(ctx), ct)));
});

// Project profiles (roadmap 3.5): the domains a project declares.
v1.MapPut("/projects/{name}", async (string name, SetProjectRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () =>
    {
        var result = await engine.SetProjectAsync(ns, name, req.Domains, req.Stack, ct);
        return new
        {
            project = ProjectProfileDto.From(result.Profile),
            domainsOutcome = result.Domains.Outcome.ToString(),
            stackOutcome = result.Stack?.Outcome.ToString(),
        };
    });
});

v1.MapGet("/projects", async (string? owner, string? domain, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () =>
        (await engine.ListProjectsAsync(ns.Owner, domain, !IsSigned(ctx), ct)).Select(ProjectProfileDto.From).ToList());
});

// A compiled skill preview (roadmap 5.1). Read-only: installing a skill is a
// person's act, done with `ollmem-mcp skills compile`, so there is no write route.
v1.MapGet("/skills/{domain}", async (string domain, string? owner, int? minSupport, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    return await BadInputAs400(async () => SkillDraftDto.From(await engine.CompileSkillAsync(
        ns.Owner, domain,
        new OllMem.Core.Skills.SkillOptions { MinSupport = minSupport ?? OllMem.Core.Skills.SkillOptions.Default.MinSupport },
        !IsSigned(ctx), ct)));
});

// Counts by status for every namespace of an owner.
v1.MapGet("/stats", async (string? owner, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    var req = new RememberRequest { Owner = owner ?? "" };
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var stats = await engine.StatsAsync(ns.Owner, includeLinkedOwners: !IsSigned(ctx), ct);
    return Results.Ok(new { namespaces = stats.Select(NamespaceStatsDto.From).ToList() });
});

// Graph traversal: relationships for an entity (REQ-3.1). asOf traverses the
// graph as it stood at a past instant.
v1.MapGet("/neighbors", async (
    string owner, string scope, string scopeId, string subject, string? predicate, DateTimeOffset? asOf,
    HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    var req = new RememberRequest { Owner = owner, Scope = scope, ScopeId = scopeId };
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var edges = await engine.NeighborsAsync(ns, subject, predicate, asOf, ct);
    return Results.Ok(edges.Select(EdgeDto.From).ToList());
});

// Every version of a relation over time, with the window each was current for.
v1.MapGet("/history", async (
    string owner, string scope, string scopeId, string subject, string? predicate,
    HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    var req = new RememberRequest { Owner = owner, Scope = scope, ScopeId = scopeId };
    if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    var entries = await engine.HistoryAsync(ns, subject, predicate, ct);
    return Results.Ok(new { count = entries.Count, entries = entries.Select(HistoryEntryDto.From).ToList() });
});

// Promote a session's memories into a durable namespace.
v1.MapPost("/consolidate", async (
    ConsolidateRequest req, HttpContext ctx, IMemoryEngine engine, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.SessionId))
        return Results.BadRequest(new { error = "sessionId is required" });

    // Resolve the source through the normal path so signature auth still
    // decides the owner, then force the target to that same owner: the target
    // is not caller-supplied namespace coordinates it could point elsewhere.
    var sourceRequest = new RememberRequest
    {
        Owner = req.Owner, Scope = "session", ScopeId = req.SessionId,
    };
    if (!NamespaceResolver.TryResolve(sourceRequest, ctx, out var source, out var sourceError))
        return Results.BadRequest(new { error = sourceError });

    if (!NamespaceResolver.TryParseScope(req.TargetScope, out var targetScope))
        return Results.BadRequest(new { error = "targetScope must be one of: user, agent, session" });
    if (targetScope == MemoryScope.Session)
        return Results.BadRequest(new { error = "targetScope must be agent or user" });

    var target = new Namespace(
        source.Owner,
        targetScope,
        string.IsNullOrWhiteSpace(req.TargetScopeId) ? "default" : req.TargetScopeId);

    var result = await engine.ConsolidateAsync(
        source, target, req.DryRun, req.Project is null ? null : new WriteLabels(req.Project), ct);
    return Results.Ok(ConsolidateResponse.From(result, target));
});

// Graph dump consumed by the /graph browser visualizer. Without parameters it
// spans every namespace; owner (+ scope/scopeId) narrows it to one.
v1.MapGet("/graph", async (
    string? owner, string? scope, string? scopeId,
    string? fromOwner, string? fromScope, string? fromScopeId,
    HttpContext ctx, IVectorStore vectors, IMemoryEngine engine, CancellationToken ct) =>
{
    // Signature auth compartmentalises namespaces (REQ-1.3): a verified caller
    // only ever sees namespaces belonging to their signing key. Owner links do
    // NOT widen this — linking is not an authenticated operation, so honouring
    // it here would let a link created elsewhere unlock another tenant's data.
    var verifiedOwner = ctx.Items.TryGetValue(SignatureAuthMiddleware.OwnerItemKey, out var v)
        ? v as string
        : null;

    IReadOnlyList<MemoryNode> memories;
    if (string.IsNullOrWhiteSpace(owner))
    {
        var all = await vectors.ListAllActiveAsync(ct);
        memories = verifiedOwner is null
            ? all
            : all.Where(n => string.Equals(n.Namespace.Owner, verifiedOwner, StringComparison.OrdinalIgnoreCase)).ToList();
    }
    else
    {
        var req = new RememberRequest { Owner = owner, Scope = scope ?? "user", ScopeId = scopeId ?? "default" };
        if (!NamespaceResolver.TryResolve(req, ctx, out var ns, out var error))
            return Results.BadRequest(new { error });
        memories = await vectors.ListActiveAsync(ns, ct);
    }

    var links = await engine.GetAllOwnerLinksAsync(ct);
    if (verifiedOwner is not null)
    {
        // Show the caller their own links only — never other tenants' topology.
        links = links
            .Where(l => string.Equals(l.OwnerA, verifiedOwner, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(l.OwnerB, verifiedOwner, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // Optional viewpoint: score every namespace the way recall would, so the
    // visualizer can show reach without duplicating the scoring rules.
    Namespace? viewpoint = null;
    IReadOnlySet<string>? viewpointOwners = null;
    if (!string.IsNullOrWhiteSpace(fromOwner))
    {
        if (!NamespaceResolver.TryParseScope(fromScope ?? "user", out var parsedScope))
            return Results.BadRequest(new { error = "fromScope must be one of: user, agent, session" });

        viewpoint = new Namespace(
            fromOwner!, parsedScope, string.IsNullOrWhiteSpace(fromScopeId) ? "default" : fromScopeId!);
        viewpointOwners = await engine.GetLinkedOwnersAsync(fromOwner!, ct);
    }

    return Results.Ok(GraphResponse.From(memories, links, viewpoint, viewpointOwners));
});

// Portability: a signed bundle of memory (see BundleFile). A caller verified
// by signature exports and imports its own owner only.
v1.MapGet("/export", async (
    string? owner, bool? linked, HttpContext ctx, IMemoryEngine engine, ISignatureScheme scheme, CancellationToken ct) =>
{
    string[]? owners = null;
    var includeLinked = linked ?? true;
    if (IsSigned(ctx) || !string.IsNullOrWhiteSpace(owner))
    {
        if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = owner ?? "" }, ctx, out var ns, out var error))
            return Results.BadRequest(new { error });
        owners = [ns.Owner];
        includeLinked &= !IsSigned(ctx);
    }

    var bundle = await engine.ExportAsync(owners, includeLinked, ct);
    var (json, _) = OllMem.Core.Portability.BundleFile.Write(bundle, scheme);
    var name = $"ollmem-{(owners is null ? "all" : owners[0])}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{name}\"";
    return Results.Text(json, "application/json");
});

v1.MapPost("/import", async (
    bool? dryRun, bool? asCandidates, bool? reembed, string? expectKey,
    HttpContext ctx, IMemoryEngine engine, ISignatureScheme scheme, CancellationToken ct) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var json = await reader.ReadToEndAsync(ct);
    try
    {
        var (bundle, signer) = OllMem.Core.Portability.BundleFile.Read(json, scheme, expectKey);
        var restrict = ctx.Items.TryGetValue(SignatureAuthMiddleware.OwnerItemKey, out var v) ? v as string : null;
        var result = await engine.ImportAsync(
            bundle,
            new OllMem.Core.Portability.ImportOptions(dryRun ?? false, asCandidates ?? false, reembed ?? false, restrict),
            ct);
        return Results.Ok(new { signedBy = signer, result });
    }
    catch (InvalidDataException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Cryptographic audit log inspection + integrity check (REQ-3.3).
v1.MapGet("/audit", async (string? owner, string? scope, string? scopeId, IAuditLog audit, CancellationToken ct) =>
{
    string? namespaceKey = null;
    if (!string.IsNullOrWhiteSpace(owner) && NamespaceResolver.TryParseScope(scope, out var parsed))
        namespaceKey = new Namespace(owner!, parsed, scopeId ?? "default").Key;

    var entries = await audit.ReadAsync(namespaceKey, ct);
    var intact = await audit.VerifyAsync(ct);
    return Results.Ok(new { chainIntact = intact, count = entries.Count, entries });
});

app.Run();

// Runs a per-memory call for the resolved owner: unknown or invisible id is a
// 404, a disallowed transition a 409, bad input a 400.
static async Task<IResult> MemoryAction<T>(MemoryActionRequest req, HttpContext ctx, Func<string, Task<T?>> action)
    where T : class
{
    if (!NamespaceResolver.TryResolve(new RememberRequest { Owner = req.Owner }, ctx, out var ns, out var error))
        return Results.BadRequest(new { error });

    try
    {
        var result = await action(ns.Owner);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}

static async Task<IResult> BadInputAs400<T>(Func<Task<T>> action)
{
    try
    {
        return Results.Ok(await action());
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}

static bool IsSigned(HttpContext ctx) =>
    ctx.Items.TryGetValue(SignatureAuthMiddleware.OwnerItemKey, out var v) && v is string;

// Exposed so WebApplicationFactory can drive the app in integration tests.
public partial class Program;
