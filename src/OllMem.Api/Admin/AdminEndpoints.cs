using System.Net;
using System.Security.Cryptography;
using System.Text;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Portability;

namespace OllMem.Api.Admin;

/// <summary>The admin panel's settings, bound from <c>OllMem:Admin</c>.</summary>
public sealed class AdminOptions
{
    /// <summary>Serve <c>/admin</c> and <c>/admin/api</c>. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// SHA-256 (hex) of the admin key the panel asks for. With no key (neither
    /// this nor <see cref="Key"/>), the panel answers only requests from this
    /// machine (loopback, not through a proxy).
    /// </summary>
    public string? KeySha256 { get; set; }

    /// <summary>The admin key in clear, as an alternative to <see cref="KeySha256"/>.</summary>
    public string? Key { get; set; }
}

/// <summary>
/// The admin panel (<c>/admin</c>) and the API behind it (<c>/admin/api</c>):
/// browse and search every owner's memories, act on them (lifecycle, forget,
/// and the person-only trust decisions an agent can never make), see why a
/// memory was recalled, verify the audit chain, manage owner links and
/// suppressions, and export or import bundles.
/// </summary>
/// <remarks>
/// The panel is for a person and acts across all owners, so it never shares
/// the agent-facing auth. Every call must carry <c>X-OllMem-Admin</c>: the
/// admin key when one is configured, otherwise any value, from loopback only.
/// A custom header can't be sent by another site's form or image, so the
/// header doubles as protection against cross-site requests.
/// </remarks>
public static class AdminEndpoints
{
    public const string Header = "X-OllMem-Admin";

    public static IServiceCollection AddOllMemAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(configuration.GetSection("OllMem:Admin").Get<AdminOptions>() ?? new AdminOptions());
        return services;
    }

    public static WebApplication MapOllMemAdmin(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<AdminOptions>();
        if (!options.Enabled)
            return app;

        byte[]? keyHash = !string.IsNullOrWhiteSpace(options.KeySha256)
            ? Convert.FromHexString(options.KeySha256.Trim())
            : !string.IsNullOrEmpty(options.Key) ? SHA256.HashData(Encoding.UTF8.GetBytes(options.Key)) : null;

        app.MapGet("/admin", (IWebHostEnvironment env) => StaticPage(env, "admin.html"));

        var api = app.MapGroup("/admin/api").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var presented = http.Request.Headers[Header].ToString();
            if (string.IsNullOrEmpty(presented))
                return Results.Json(new { error = "admin header missing", keyRequired = keyHash is not null }, statusCode: 401);

            if (keyHash is not null)
            {
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), keyHash))
                {
                    await Task.Delay(300);
                    return Results.Json(new { error = "wrong admin key", keyRequired = true }, statusCode: 401);
                }
            }
            else if (!IsLocal(http))
            {
                return Results.Json(
                    new { error = "the admin panel answers this machine only; set OllMem:Admin:KeySha256 to reach it remotely" },
                    statusCode: 403);
            }

            http.Response.Headers.CacheControl = "no-store";
            return await next(ctx);
        });

        api.MapGet("/overview", async (IMemoryEngine engine, IVectorStore vectors, IAuditLog audit, CancellationToken ct) =>
        {
            var all = await vectors.ListAllAsync(ct);
            var owners = all.GroupBy(n => n.Namespace.Owner, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    owner = g.Key,
                    current = g.Count(n => n.Status.IsCurrent()),
                    total = g.Count(),
                    candidates = g.Count(n => n.Trust == MemoryTrust.Candidate && n.Status.IsCurrent()),
                    conflicts = g.Count(n => n.Conflict is { IsPending: true } && n.Status.IsCurrent()),
                    namespaces = g.GroupBy(n => n.Namespace.Key)
                        .Select(ns => new
                        {
                            scope = ns.First().Namespace.Scope.ToString().ToLowerInvariant(),
                            scopeId = ns.First().Namespace.ScopeId,
                            current = ns.Count(n => n.Status.IsCurrent()),
                            total = ns.Count(),
                        })
                        .OrderBy(ns => ns.scope).ThenBy(ns => ns.scopeId)
                        .ToList(),
                    lastWriteAt = g.Max(n => n.CreatedAt),
                })
                .OrderByDescending(o => o.lastWriteAt)
                .ToList();

            return Results.Ok(new
            {
                owners,
                links = (await engine.GetAllOwnerLinksAsync(ct)).Select(l => new { l.OwnerA, l.OwnerB }),
                deadEnds = all.Count(n => n.IsDeadEnd),
                documents = all.Count(n => n.Status.IsCurrent() && n.Edge.Predicate == "document"),
            });
        });

        // Listing and searching don't count as access, so browsing here never
        // changes how recall ranks anything.
        api.MapGet("/memories", async (
            string? owner, string? scope, string? scopeId, string? status, string? trust, string? project, string? q,
            int? offset, int? limit, IVectorStore vectors, CancellationToken ct) =>
        {
            IEnumerable<MemoryNode> nodes = string.IsNullOrWhiteSpace(owner)
                ? await vectors.ListAllAsync(ct)
                : await vectors.ListOwnersHistoryAsync(new HashSet<string>([owner], StringComparer.OrdinalIgnoreCase), ct);

            if (!string.IsNullOrWhiteSpace(scope))
                nodes = nodes.Where(n => string.Equals(n.Namespace.Scope.ToString(), scope, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(scopeId))
                nodes = nodes.Where(n => string.Equals(n.Namespace.ScopeId, scopeId, StringComparison.OrdinalIgnoreCase));
            if (status == "current")
                nodes = nodes.Where(n => n.Status.IsCurrent());
            else if (Enum.TryParse<MemoryStatus>(status, true, out var st))
                nodes = nodes.Where(n => n.Status == st);
            if (Enum.TryParse<MemoryTrust>(trust, true, out var tr))
                nodes = nodes.Where(n => n.Trust == tr);
            if (!string.IsNullOrWhiteSpace(project))
                nodes = nodes.Where(n => string.Equals(n.Project, project.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                nodes = nodes.Where(n => n.Statement.Contains(term, StringComparison.OrdinalIgnoreCase)
                                         || n.Edge.Subject.Contains(term, StringComparison.OrdinalIgnoreCase)
                                         || n.Edge.Object.Contains(term, StringComparison.OrdinalIgnoreCase)
                                         || n.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase))
                                         || n.Id.ToString().StartsWith(term, StringComparison.OrdinalIgnoreCase));
            }

            var list = nodes.OrderByDescending(n => n.UpdatedAt ?? n.CreatedAt).ThenBy(n => n.Id).ToList();
            var skip = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? 50, 1, 500);
            return Results.Ok(new
            {
                total = list.Count,
                offset = skip,
                memories = list.Skip(skip).Take(take).Select(AdminMemory).ToList(),
            });
        });

        api.MapGet("/memories/{id:guid}", async (Guid id, IMemoryEngine engine, IVectorStore vectors, CancellationToken ct) =>
        {
            var node = await vectors.GetAsync(id, ct);
            if (node is null)
                return Results.NotFound();
            var detail = await engine.GetAsync(node.Namespace.Owner, id, includeLinkedOwners: false, ct);
            return detail is null
                ? Results.NotFound()
                : Results.Ok(new
                {
                    memory = AdminMemory(detail.Node),
                    validFrom = detail.ValidFrom,
                    validTo = detail.ValidTo,
                    successor = detail.Successor is null ? null : AdminMemory(detail.Successor),
                    predecessors = detail.Predecessors.Select(AdminMemory).ToList(),
                });
        });

        api.MapPost("/memories/{id:guid}/{action}", async (
            Guid id, string action, AdminActionRequest req, IMemoryEngine engine, IVectorStore vectors, CancellationToken ct) =>
        {
            var node = await vectors.GetAsync(id, ct);
            if (node is null)
                return Results.NotFound();
            var owner = node.Namespace.Owner;

            try
            {
                object? result = action switch
                {
                    "deprioritise" => Lifecycle(await engine.DeprioritiseAsync(
                        owner, id, req.Reason ?? "", req.ReinstateHints, false, ct)),
                    "archive" => Lifecycle(await engine.ArchiveAsync(owner, id, req.Reason, false, ct)),
                    "reinstate" => Lifecycle(await engine.ReinstateAsync(owner, id, false, ct)),
                    "forget" => await engine.ForgetAsync(owner, id, req.IncludeHistory, !req.Confirm, req.Reason, false, ct) is { } f
                        ? new { dryRun = f.DryRun, memories = f.Targets.Select(AdminMemory).ToList() }
                        : null,
                    "confirm" => Single(await engine.ConfirmAsync(id, ct)),
                    "reject" => Single(await engine.RejectAsync(id, req.Reason ?? "", ct)),
                    "restore" => Single(await engine.RestoreAsync(id, ct)),
                    "retag" => Single(await engine.RetagAsync(owner, id, req.Tags, null, null, req.Project, false, ct)),
                    "why" => await engine.WhyAsync(owner, id, req.Query, 25, false, ct) is { } w
                        ? new { timesRecalled = w.TimesRecalled, queryDigest = w.QueryDigest, recalls = w.Traces }
                        : null,
                    _ => throw new ArgumentException($"unknown action '{action}'"),
                };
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
        });

        // The conflict review queue, across every owner. Each owner is read on
        // its own (no linked owners), so a pair appears once, under the owner
        // whose memory it contests.
        api.MapGet("/conflicts", async (string? state, IMemoryEngine engine, IVectorStore vectors, CancellationToken ct) =>
        {
            ConflictState? filter;
            try
            {
                filter = state is null ? ConflictState.Pending : Conflicts.ParseStateFilter(state);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var owners = (await vectors.ListAllAsync(ct))
                .Where(n => n.Conflict is not null)
                .Select(n => n.Namespace.Owner)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var list = new List<MemoryConflict>();
            foreach (var owner in owners)
                list.AddRange(await engine.ListConflictsAsync(owner, filter, 500, includeLinkedOwners: false, ct));

            return Results.Ok(new
            {
                conflicts = list
                    .OrderByDescending(c => c.Record.DetectedAt)
                    .Select(c => new
                    {
                        state = Conflicts.ToWireName(c.Record.State),
                        confidence = Math.Round(c.Record.Confidence, 3),
                        reason = c.Record.Reason,
                        detectedAt = c.Record.DetectedAt,
                        older = AdminMemory(c.Older),
                        newer = AdminMemory(c.Newer),
                    })
                    .ToList(),
            });
        });

        api.MapPost("/conflicts/resolve", async (
            AdminResolveRequest req, IMemoryEngine engine, IVectorStore vectors, CancellationToken ct) =>
        {
            var older = await vectors.GetAsync(req.Older, ct);
            if (older is null)
                return Results.NotFound();

            try
            {
                var result = await engine.ResolveConflictAsync(
                    older.Namespace.Owner, req.Older, req.Newer, Conflicts.ParseResolution(req.Outcome ?? ""),
                    req.Reason, includeLinkedOwners: true, ct);
                return result is null
                    ? Results.NotFound()
                    : Results.Ok(new { changed = result.Changed, state = Conflicts.ToWireName(result.Conflict.Record.State) });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/audit", async (
            string? owner, string? scope, string? scopeId, Guid? nodeId, int? limit, IAuditLog audit, CancellationToken ct) =>
        {
            string? key = null;
            if (!string.IsNullOrWhiteSpace(owner) && Enum.TryParse<MemoryScope>(scope, true, out var parsed))
                key = new Namespace(owner, parsed, string.IsNullOrWhiteSpace(scopeId) ? "default" : scopeId).Key;

            var entries = await audit.ReadAsync(key, ct);
            IEnumerable<AuditEntry> filtered = entries;
            if (key is null && !string.IsNullOrWhiteSpace(owner))
                filtered = filtered.Where(e => e.NamespaceKey.StartsWith(owner.Trim().ToLowerInvariant() + "/", StringComparison.Ordinal));
            if (nodeId is { } node)
                filtered = filtered.Where(e => e.NodeId == node);

            var newestFirst = filtered.OrderByDescending(e => e.Sequence).ToList();
            return Results.Ok(new
            {
                chainIntact = await audit.VerifyAsync(ct),
                total = newestFirst.Count,
                entries = newestFirst.Take(Math.Clamp(limit ?? 200, 1, 2000)).Select(e => new
                {
                    e.Sequence, e.Timestamp, action = e.Action.ToString(), e.NamespaceKey, e.NodeId, e.Detail, e.Hash,
                }).ToList(),
            });
        });

        api.MapPost("/links", async (AdminLinkRequest req, IMemoryEngine engine, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.OwnerA) || string.IsNullOrWhiteSpace(req.OwnerB))
                return Results.BadRequest(new { error = "ownerA and ownerB are required" });
            if (req.Unlink)
                await engine.UnlinkOwnersAsync(req.OwnerA, req.OwnerB, ct);
            else
                await engine.LinkOwnersAsync(req.OwnerA, req.OwnerB, ct);
            return Results.Ok(new { links = (await engine.GetAllOwnerLinksAsync(ct)).Select(l => new { l.OwnerA, l.OwnerB }) });
        });

        api.MapGet("/suppressions", async (string owner, IMemoryEngine engine, CancellationToken ct) =>
            Results.Ok(new { suppressions = await engine.ListSuppressionsAsync(owner, includeLinkedOwners: false, ct) }));

        api.MapPost("/suppressions", async (AdminSuppressionRequest req, IMemoryEngine engine, CancellationToken ct) =>
        {
            try
            {
                if (req.Remove)
                    return Results.Ok(new { removed = await engine.UnsuppressTopicAsync(req.Owner, req.Topic, ct) });
                return Results.Ok(await engine.SuppressTopicAsync(req.Owner, req.Topic, req.Reason, ct));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/export", async (string? owner, HttpContext ctx, IMemoryEngine engine, ISignatureScheme scheme, CancellationToken ct) =>
        {
            var bundle = await engine.ExportAsync(string.IsNullOrWhiteSpace(owner) ? null : [owner], includeLinkedOwners: false, ct);
            var (json, _) = BundleFile.Write(bundle, scheme);
            ctx.Response.Headers.ContentDisposition =
                $"attachment; filename=\"ollmem-{(string.IsNullOrWhiteSpace(owner) ? "all" : owner)}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json\"";
            return Results.Text(json, "application/json");
        });

        api.MapPost("/import", async (
            bool? dryRun, bool? asCandidates, HttpContext ctx, IMemoryEngine engine, ISignatureScheme scheme, CancellationToken ct) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            try
            {
                var (bundle, signer) = BundleFile.Read(await reader.ReadToEndAsync(ct), scheme);
                var result = await engine.ImportAsync(bundle, new ImportOptions(dryRun ?? true, asCandidates ?? false), ct);
                return Results.Ok(new { signedBy = signer, memories = bundle.Memories.Count, result });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return app;
    }

    /// <summary>A page from wwwroot, found next to the dll when the web root isn't.</summary>
    public static IResult StaticPage(IWebHostEnvironment env, string name)
    {
        var page = env.WebRootFileProvider.GetFileInfo(name);
        if (page.Exists)
            return Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8");

        var published = Path.Combine(AppContext.BaseDirectory, "wwwroot", name);
        return File.Exists(published) ? Results.File(published, "text/html; charset=utf-8") : Results.NotFound();
    }

    private static bool IsLocal(HttpContext http)
    {
        // A request relayed by a proxy on this machine is not local.
        if (http.Request.Headers.ContainsKey("X-Forwarded-For") || http.Request.Headers.ContainsKey("Forwarded"))
            return false;
        var remote = http.Connection.RemoteIpAddress;
        // The test server has no remote address.
        return remote is null || IPAddress.IsLoopback(remote);
    }

    private static object? Lifecycle(LifecycleResult? r) =>
        r is null ? null : new { memory = AdminMemory(r.Node), previousStatus = r.PreviousStatus.ToString(), changed = r.Changed };

    private static object? Single(MemoryNode? n) => n is null ? null : new { memory = AdminMemory(n) };

    private static object AdminMemory(MemoryNode n) => new
    {
        id = n.Id,
        owner = n.Namespace.Owner,
        scope = n.Namespace.Scope.ToString().ToLowerInvariant(),
        scopeId = n.Namespace.ScopeId,
        statement = n.Statement,
        subject = n.Edge.Subject,
        predicate = n.Edge.Predicate,
        @object = n.Edge.Object,
        status = n.Status.ToString(),
        trust = n.Trust.ToString(),
        provenance = n.Provenance.ToString(),
        project = n.Project,
        tags = n.Tags,
        createdAt = n.CreatedAt,
        updatedAt = n.UpdatedAt,
        retiredAt = n.RetiredAt,
        lastAccessedAt = n.LastAccessedAt,
        accessCount = n.AccessCount,
        supersededBy = n.SupersededBy,
        statusReason = n.StatusReason,
        reinstateHints = n.ReinstateHints,
        outcome = n.Outcome == ExperienceOutcome.None ? null : n.Outcome.ToString(),
        effort = n.Effort,
        lesson = n.Lesson,
        conflict = n.Conflict is { } c
            ? new { with = c.With, confidence = Math.Round(c.Confidence, 3), state = Conflicts.ToWireName(c.State), reason = c.Reason, detectedAt = c.DetectedAt }
            : null,
        trueFrom = n.TrueFrom,
        trueUntil = n.TrueUntil,
    };
}

public sealed record AdminResolveRequest(Guid Older, Guid Newer, string? Outcome, string? Reason = null);

public sealed record AdminActionRequest
{
    public string? Reason { get; init; }
    public IReadOnlyList<string>? ReinstateHints { get; init; }
    public bool Confirm { get; init; }
    public bool IncludeHistory { get; init; }
    public string? Query { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string? Project { get; init; }
}

public sealed record AdminLinkRequest(string OwnerA, string OwnerB, bool Unlink = false);

public sealed record AdminSuppressionRequest(string Owner, string Topic, string? Reason = null, bool Remove = false);
