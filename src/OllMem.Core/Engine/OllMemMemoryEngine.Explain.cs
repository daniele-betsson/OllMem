using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// Recall explainability: every recall leaves a trace per returned memory in
// the audit log (see RecallTrace), and WhyAsync reads them back.
public sealed partial class OllMemMemoryEngine
{
    public async ValueTask<RecallExplanation?> WhyAsync(
        string owner,
        Guid id,
        string? query = null,
        int limit = 10,
        bool includeLinkedOwners = true,
        CancellationToken ct = default)
    {
        var node = await FindVisibleAsync(owner, id, includeLinkedOwners, ct);
        if (node is null)
            return null;

        var digest = string.IsNullOrWhiteSpace(query) ? null : RecallTrace.DigestQuery(query);
        var recalls = (await _audit.ReadAsync(node.Namespace.Key, ct))
            .Where(e => e.Action == AuditAction.Access && e.NodeId == id
                        && e.Detail.StartsWith("recalled", StringComparison.Ordinal))
            .ToList();

        var traces = recalls
            .Select(e => RecallTrace.TryParse(e.Timestamp, e.Detail))
            .OfType<RecallTrace>()
            .Where(t => digest is null || t.QueryDigest == digest)
            .OrderByDescending(t => t.At)
            .Take(Math.Clamp(limit, 1, 100))
            .ToList();

        return new RecallExplanation(node, recalls.Count, traces, digest);
    }
}
