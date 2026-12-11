using System.ComponentModel;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Dedupe, maintenance and valid time. Everything here is reversible: a
// duplicate is archived (reinstate brings it back), a contradiction the
// reconciler finds is only held for review, and ending a fact's validity is
// what the caller declares.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_end_validity")]
    [Description("Record that a fact stopped being true with nothing replacing it, e.g. 'we stopped using Traefik'. " +
                 "With an end now or in the past it leaves recall and the graph but stays in history, and a recall " +
                 "with trueAt before the end still finds it. An end in the future is kept and applied by maintenance " +
                 "once it passes. To replace a fact with a new value, remember the new value instead.")]
    public static async Task<string> EndValidityAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        [Description("Optional: when it stopped being true, e.g. '2026-11-30', 'last month'. Default now.")] string? at = null,
        [Description("Optional reason, kept on the memory and in the audit log.")] string? reason = null,
        CancellationToken ct = default)
    {
        var end = ParseDate(at, nameof(at));
        var result = await Run(() => engine.EndValidityAsync(owner, ParseId(id), end, reason, includeLinkedOwners: true, ct));
        return LifecycleJson(result, id);
    }

    [McpServerTool(Name = "ollmem_find_duplicates")]
    [Description("List near-duplicate memories in one namespace, from their stored vectors (nothing is re-embedded): " +
                 "memories about the same subject at least `threshold` alike, grouped around the one a merge would keep. " +
                 "Read-only; ollmem_maintain merges them.")]
    public static async Task<string> FindDuplicatesAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Memory tier: user, agent, or session.")] string scope,
        [Description("Identifier within the scope.")] string scopeId,
        [Description("Cosine similarity (0-1] at or above which two memories are duplicates. Default 0.92.")]
        double threshold = 0.92,
        [Description("Maximum clusters to return (1-200). Default 20.")] int limit = 20,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var clusters = await Run(() => engine.FindDuplicatesAsync(ns, threshold, Math.Clamp(limit, 1, 200), ct));
        return Serialize(new { count = clusters.Count, clusters = clusters.Select(ToCluster) });
    }

    [McpServerTool(Name = "ollmem_maintain")]
    [Description("Run a maintenance pass over the owner's namespaces: retire facts whose declared end has passed, " +
                 "archive near-duplicates into the memory they repeat (reversible with ollmem_reinstate), recheck pairs " +
                 "written before the reconciler and hold any contradiction it finds as a pending conflict " +
                 "(ollmem_conflicts), and count stale facts. dryRun=true (the default) only reports.")]
    public static async Task<string> MaintainAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Only report what would change. Default true.")] bool dryRun = true,
        [Description("Archive near-duplicates. Default true.")] bool dedupe = true,
        [Description("Recheck older pairs with the reconciler. Default true.")] bool reconcile = true,
        [Description("Duplicate threshold (0-1]. Default 0.92.")] double duplicateSimilarity = 0.92,
        CancellationToken ct = default)
    {
        var report = await Run(() => engine.RunMaintenanceAsync(owner, new MaintenanceOptions
        {
            DryRun = dryRun,
            Dedupe = dedupe,
            Reconcile = reconcile,
            DuplicateSimilarity = duplicateSimilarity,
        }, ct));

        return Serialize(new
        {
            dryRun = report.DryRun,
            namespaces = report.Namespaces,
            archived = report.Archived,
            duplicates = report.Duplicates.Select(ToCluster),
            expired = report.Expired.Select(n => new { id = n.Id, statement = n.Statement, trueUntil = n.TrueUntil }),
            conflicts = report.Conflicts.Select(ToConflict),
            reconcilerCalls = report.ReconcilerCalls,
            reconcileComplete = report.ReconcileComplete,
            staleCount = report.StaleCount,
            hint = report.DryRun && (report.Archived > 0 || report.Expired.Count > 0 || report.Conflicts.Count > 0)
                ? "Preview only. Call again with dryRun=false to apply."
                : null,
        });
    }

    private static object ToCluster(DuplicateCluster c) => new
    {
        keeper = new { id = c.Keeper.Id, statement = c.Keeper.Statement, @namespace = ToNamespace(c.Keeper.Namespace) },
        duplicates = c.Duplicates.Select(d => new { id = d.Node.Id, statement = d.Node.Statement, similarity = d.Similarity }),
    };
}
