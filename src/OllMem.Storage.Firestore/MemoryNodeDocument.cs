using System.Globalization;
using System.Runtime.InteropServices;
using Google.Cloud.Firestore;
using OllMem.Core.Domain;

namespace OllMem.Storage.Firestore;

/// <summary>
/// Firestore document shape for a <see cref="MemoryNode"/>. Timestamps are ISO
/// 8601 round-trip strings (offset-preserving, same convention as the SQLite
/// store); the embedding is a compact little-endian float blob.
/// </summary>
[FirestoreData]
internal sealed class MemoryNodeDocument
{
    [FirestoreProperty("namespaceKey")] public string NamespaceKey { get; set; } = "";
    [FirestoreProperty("owner")] public string Owner { get; set; } = "";
    [FirestoreProperty("scope")] public int Scope { get; set; }
    [FirestoreProperty("scopeId")] public string ScopeId { get; set; } = "";
    [FirestoreProperty("statement")] public string Statement { get; set; } = "";
    [FirestoreProperty("subject")] public string Subject { get; set; } = "";
    [FirestoreProperty("predicate")] public string Predicate { get; set; } = "";
    [FirestoreProperty("object")] public string Object { get; set; } = "";
    [FirestoreProperty("embedding")] public Blob Embedding { get; set; }
    [FirestoreProperty("blobRef")] public string? BlobRef { get; set; }
    [FirestoreProperty("createdAt")] public string CreatedAt { get; set; } = "";
    [FirestoreProperty("lastAccessedAt")] public string LastAccessedAt { get; set; } = "";
    [FirestoreProperty("accessCount")] public int AccessCount { get; set; }
    [FirestoreProperty("status")] public int Status { get; set; }
    [FirestoreProperty("supersededBy")] public string? SupersededBy { get; set; }
    [FirestoreProperty("retiredAt")] public string? RetiredAt { get; set; }
    [FirestoreProperty("project")] public string? Project { get; set; }
    [FirestoreProperty("tags")] public List<string>? Tags { get; set; }
    [FirestoreProperty("provenance")] public int Provenance { get; set; }
    [FirestoreProperty("trust")] public int Trust { get; set; }
    [FirestoreProperty("reinstateHints")] public List<string>? ReinstateHints { get; set; }
    [FirestoreProperty("statusReason")] public string? StatusReason { get; set; }
    [FirestoreProperty("updatedAt")] public string? UpdatedAt { get; set; }
    [FirestoreProperty("outcome")] public int Outcome { get; set; }
    [FirestoreProperty("effort")] public int? Effort { get; set; }
    [FirestoreProperty("lesson")] public string? Lesson { get; set; }
    [FirestoreProperty("conflictWith")] public string? ConflictWith { get; set; }
    [FirestoreProperty("conflictConfidence")] public double? ConflictConfidence { get; set; }
    [FirestoreProperty("conflictState")] public int? ConflictState { get; set; }
    [FirestoreProperty("conflictReason")] public string? ConflictReason { get; set; }
    [FirestoreProperty("conflictDetectedAt")] public string? ConflictDetectedAt { get; set; }
    [FirestoreProperty("trueFrom")] public string? TrueFrom { get; set; }
    [FirestoreProperty("trueUntil")] public string? TrueUntil { get; set; }

    public static MemoryNodeDocument From(MemoryNode node) => new()
    {
        NamespaceKey = node.Namespace.Key,
        // Normalised like namespaceKey/subject/predicate so owner-equality
        // queries (FirestoreHybridStore.SearchOwnersAsync) can match without a
        // server-side lower(); Namespace.Key is case-insensitive anyway, so
        // nothing depends on the caller's original casing being preserved.
        Owner = node.Namespace.Owner.ToLowerInvariant(),
        Scope = (int)node.Namespace.Scope,
        ScopeId = node.Namespace.ScopeId,
        Statement = node.Statement,
        Subject = node.Edge.Subject,
        Predicate = node.Edge.Predicate,
        Object = node.Edge.Object,
        Embedding = Blob.CopyFrom(EmbeddingToBytes(node.Embedding)),
        BlobRef = node.BlobRef,
        CreatedAt = Iso(node.CreatedAt),
        LastAccessedAt = Iso(node.LastAccessedAt),
        AccessCount = node.AccessCount,
        Status = (int)node.Status,
        SupersededBy = node.SupersededBy?.ToString(),
        RetiredAt = node.RetiredAt is { } retired ? Iso(retired) : null,
        Project = node.Project,
        Tags = node.Tags.Count == 0 ? null : node.Tags.ToList(),
        Provenance = (int)node.Provenance,
        Trust = (int)node.Trust,
        ReinstateHints = node.ReinstateHints.Count == 0 ? null : node.ReinstateHints.ToList(),
        StatusReason = node.StatusReason,
        UpdatedAt = node.UpdatedAt is { } updated ? Iso(updated) : null,
        Outcome = (int)node.Outcome,
        Effort = node.Effort,
        Lesson = node.Lesson,
        ConflictWith = node.Conflict?.With.ToString(),
        ConflictConfidence = node.Conflict?.Confidence,
        ConflictState = (int?)node.Conflict?.State,
        ConflictReason = node.Conflict?.Reason,
        ConflictDetectedAt = node.Conflict is { } c ? Iso(c.DetectedAt) : null,
        TrueFrom = node.TrueFrom is { } trueFrom ? Iso(trueFrom) : null,
        TrueUntil = node.TrueUntil is { } trueUntil ? Iso(trueUntil) : null,
    };

    public MemoryNode ToNode(Guid id) => new()
    {
        Id = id,
        Namespace = new Namespace(Owner, (MemoryScope)Scope, ScopeId),
        Statement = Statement,
        Edge = new GraphEdge(Subject, Predicate, Object),
        Embedding = EmbeddingFromBytes(Embedding.ByteString.ToByteArray()),
        BlobRef = BlobRef,
        CreatedAt = ParseIso(CreatedAt),
        LastAccessedAt = ParseIso(LastAccessedAt),
        AccessCount = AccessCount,
        Status = (MemoryStatus)Status,
        SupersededBy = SupersededBy is null ? null : Guid.Parse(SupersededBy),
        RetiredAt = string.IsNullOrEmpty(RetiredAt) ? null : ParseIso(RetiredAt),
        // Documents written before these fields existed read back as no
        // project or tags, Unknown provenance, Accepted trust and no outcome (all zero).
        Project = Project,
        Tags = Tags ?? [],
        Provenance = (MemoryProvenance)Provenance,
        Trust = (MemoryTrust)Trust,
        ReinstateHints = ReinstateHints ?? [],
        StatusReason = StatusReason,
        UpdatedAt = string.IsNullOrEmpty(UpdatedAt) ? null : ParseIso(UpdatedAt),
        Outcome = (ExperienceOutcome)Outcome,
        Effort = Effort,
        Lesson = Lesson,
        Conflict = string.IsNullOrEmpty(ConflictWith)
            ? null
            : new ConflictRecord(
                Guid.Parse(ConflictWith),
                ConflictConfidence ?? Conflicts.UnknownConfidence,
                (ConflictState)(ConflictState ?? 0),
                ConflictReason,
                ParseIso(string.IsNullOrEmpty(ConflictDetectedAt) ? CreatedAt : ConflictDetectedAt)),
        TrueFrom = string.IsNullOrEmpty(TrueFrom) ? null : ParseIso(TrueFrom),
        TrueUntil = string.IsNullOrEmpty(TrueUntil) ? null : ParseIso(TrueUntil),
    };

    internal static byte[] EmbeddingToBytes(float[] vector) =>
        MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    internal static float[] EmbeddingFromBytes(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * sizeof(float));
        return floats;
    }

    internal static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    internal static DateTimeOffset ParseIso(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
