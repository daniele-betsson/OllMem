using Google.Cloud.Firestore;
using OllMem.Core.Abstractions;
using OllMem.Core.Storage;

namespace OllMem.Storage.Firestore;

/// <summary>
/// Firestore-backed topic suppressions: one document per (owner, topic), keyed
/// by the normalised pair so suppressing the same topic twice is idempotent.
/// </summary>
public sealed class FirestoreSuppressionStore : ISuppressionStore
{
    // Firestore caps the value list of an "in" filter.
    private const int InFilterChunkSize = 30;

    private readonly FirestoreStoreContext _ctx;

    public FirestoreSuppressionStore(FirestoreStoreContext ctx) => _ctx = ctx;

    public async ValueTask AddAsync(TopicSuppression suppression, CancellationToken ct = default)
    {
        var s = InMemorySuppressionStore.Normalize(suppression);
        var fields = new Dictionary<string, object?>
        {
            ["owner"] = s.Owner,
            ["topic"] = s.Topic,
            ["reason"] = s.Reason,
            ["createdAt"] = MemoryNodeDocument.Iso(s.CreatedAt),
        };
        await _ctx.Suppressions.Document(DocId(s.Owner, s.Topic)).SetAsync(fields, cancellationToken: ct);
    }

    public async ValueTask<bool> RemoveAsync(string owner, string topic, CancellationToken ct = default)
    {
        var doc = _ctx.Suppressions.Document(DocId(owner.Trim().ToLowerInvariant(), topic.Trim().ToLowerInvariant()));
        if (!(await doc.GetSnapshotAsync(ct)).Exists)
            return false;

        await doc.DeleteAsync(cancellationToken: ct);
        return true;
    }

    public async ValueTask<IReadOnlyList<TopicSuppression>> ListAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        var normalized = owners.Select(o => o.Trim().ToLowerInvariant()).Distinct().ToList();
        var list = new List<TopicSuppression>();
        for (var i = 0; i < normalized.Count; i += InFilterChunkSize)
        {
            var chunk = normalized.Skip(i).Take(InFilterChunkSize).ToList();
            var snapshot = await _ctx.Suppressions.WhereIn("owner", chunk).GetSnapshotAsync(ct);
            list.AddRange(snapshot.Documents.Select(d => new TopicSuppression(
                d.GetValue<string>("owner"),
                d.GetValue<string>("topic"),
                d.TryGetValue<string>("reason", out var reason) ? reason : null,
                MemoryNodeDocument.ParseIso(d.GetValue<string>("createdAt")))));
        }

        return list.OrderBy(s => s.Topic, StringComparer.Ordinal).ToList();
    }

    // Topics are free text; escape so "/" (a path separator in Firestore ids) can't appear.
    private static string DocId(string owner, string topic) =>
        $"{Uri.EscapeDataString(owner)}__{Uri.EscapeDataString(topic)}";
}
