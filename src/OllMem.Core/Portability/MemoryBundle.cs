using System.Runtime.InteropServices;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Portability;

/// <summary>
/// A portable copy of memory: every node of the exported owners (history and
/// tombstones included, so an erasure travels with the data), their owner
/// links and their topic suppressions. <see cref="BundleFile"/> writes it as
/// signed JSON. Statements are plaintext in a bundle, as they are in a
/// store's rows; treat a bundle file as a secret.
/// </summary>
public sealed record MemoryBundle
{
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The owners exported; empty when the whole store was.</summary>
    public IReadOnlyList<string> Owners { get; init; } = [];

    /// <summary>
    /// Length of the embeddings as exported. An import into a store whose
    /// embedding model differs re-embeds instead of trusting them.
    /// </summary>
    public int EmbeddingDimensions { get; init; }

    public IReadOnlyList<BundleMemory> Memories { get; init; } = [];

    public IReadOnlyList<BundleOwnerLink> OwnerLinks { get; init; } = [];

    public IReadOnlyList<BundleSuppression> Suppressions { get; init; } = [];
}

public sealed record BundleOwnerLink(string OwnerA, string OwnerB);

public sealed record BundleSuppression(string Owner, string Topic, string? Reason, DateTimeOffset CreatedAt);

/// <summary>One memory in a bundle: every field of a <see cref="MemoryNode"/> but its blob reference.</summary>
public sealed record BundleMemory
{
    public Guid Id { get; init; }
    public string Owner { get; init; } = "";
    public string Scope { get; init; } = "";
    public string ScopeId { get; init; } = "";
    public string Statement { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Predicate { get; init; } = "";
    public string Object { get; init; } = "";

    /// <summary>Little-endian float32 values, base64.</summary>
    public string Embedding { get; init; } = "";

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset LastAccessedAt { get; init; }
    public int AccessCount { get; init; }
    public string Status { get; init; } = nameof(MemoryStatus.Active);
    public Guid? SupersededBy { get; init; }
    public DateTimeOffset? RetiredAt { get; init; }
    public string? Project { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string Provenance { get; init; } = nameof(MemoryProvenance.Unknown);
    public string Trust { get; init; } = nameof(MemoryTrust.Accepted);
    public IReadOnlyList<string>? ReinstateHints { get; init; }
    public string? StatusReason { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Outcome { get; init; }
    public int? Effort { get; init; }
    public string? Lesson { get; init; }
    public BundleConflict? Conflict { get; init; }
    public DateTimeOffset? TrueFrom { get; init; }
    public DateTimeOffset? TrueUntil { get; init; }

    public static BundleMemory From(MemoryNode n) => new()
    {
        Id = n.Id,
        Owner = n.Namespace.Owner,
        Scope = n.Namespace.Scope.ToString(),
        ScopeId = n.Namespace.ScopeId,
        Statement = n.Statement,
        Subject = n.Edge.Subject,
        Predicate = n.Edge.Predicate,
        Object = n.Edge.Object,
        Embedding = EncodeEmbedding(n.Embedding),
        CreatedAt = n.CreatedAt,
        LastAccessedAt = n.LastAccessedAt,
        AccessCount = n.AccessCount,
        Status = n.Status.ToString(),
        SupersededBy = n.SupersededBy,
        RetiredAt = n.RetiredAt,
        Project = n.Project,
        Tags = n.Tags.Count == 0 ? null : n.Tags,
        Provenance = n.Provenance.ToString(),
        Trust = n.Trust.ToString(),
        ReinstateHints = n.ReinstateHints.Count == 0 ? null : n.ReinstateHints,
        StatusReason = n.StatusReason,
        UpdatedAt = n.UpdatedAt,
        Outcome = n.Outcome == ExperienceOutcome.None ? null : n.Outcome.ToString(),
        Effort = n.Effort,
        Lesson = n.Lesson,
        Conflict = n.Conflict is { } c
            ? new BundleConflict(c.With, c.Confidence, c.State.ToString(), c.Reason, c.DetectedAt)
            : null,
        TrueFrom = n.TrueFrom,
        TrueUntil = n.TrueUntil,
    };

    /// <summary>
    /// The memory as a node, with no blob reference: the importer encrypts the
    /// payload again under the target store's key.
    /// </summary>
    public MemoryNode ToNode() => new()
    {
        Id = Id,
        Namespace = new Namespace(Owner, ParseEnum<MemoryScope>(Scope, nameof(Scope)), ScopeId),
        Statement = Statement,
        Edge = new GraphEdge(Subject, Predicate, Object),
        Embedding = DecodeEmbedding(Embedding),
        CreatedAt = CreatedAt,
        LastAccessedAt = LastAccessedAt,
        AccessCount = AccessCount,
        Status = ParseEnum<MemoryStatus>(Status, nameof(Status)),
        SupersededBy = SupersededBy,
        RetiredAt = RetiredAt,
        Project = Project,
        Tags = Tags ?? [],
        Provenance = ParseEnum<MemoryProvenance>(Provenance, nameof(Provenance)),
        Trust = ParseEnum<MemoryTrust>(Trust, nameof(Trust)),
        ReinstateHints = ReinstateHints ?? [],
        StatusReason = StatusReason,
        UpdatedAt = UpdatedAt,
        Outcome = Outcome is null ? ExperienceOutcome.None : ParseEnum<ExperienceOutcome>(Outcome, nameof(Outcome)),
        Effort = Effort,
        Lesson = Lesson,
        Conflict = Conflict is { } c
            ? new ConflictRecord(
                c.With,
                double.IsFinite(c.Confidence) ? Math.Clamp(c.Confidence, 0, 1) : Conflicts.UnknownConfidence,
                ParseEnum<ConflictState>(c.State, "Conflict.State"),
                c.Reason,
                c.DetectedAt)
            : null,
        TrueFrom = TrueFrom,
        TrueUntil = TrueUntil,
    };

    public static string EncodeEmbedding(float[] embedding) =>
        embedding.Length == 0 ? "" : Convert.ToBase64String(MemoryMarshal.AsBytes(embedding.AsSpan()));

    public static float[] DecodeEmbedding(string base64)
    {
        if (string.IsNullOrEmpty(base64))
            return [];

        var bytes = Convert.FromBase64String(base64);
        if (bytes.Length % sizeof(float) != 0)
            throw new InvalidDataException("A bundle embedding is not a whole number of float32 values.");
        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    private static T ParseEnum<T>(string value, string field) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidDataException($"A bundle memory has an unknown {field} '{value}'.");
}

/// <summary>How an import treats what it brings in.</summary>
/// <param name="DryRun">Count what would change and write nothing.</param>
/// <param name="AsCandidates">
/// Bring every new accepted memory in as a <see cref="MemoryTrust.Candidate"/>,
/// for a bundle from somewhere a person hasn't vouched for.
/// </param>
/// <param name="Reembed">
/// Embed every new memory again with this store's model, even when the
/// dimensions match (same length, different model).
/// </param>
/// <param name="RestrictToOwner">
/// Import only this owner's memories and suppressions and no owner links: for
/// a caller authenticated as one owner.
/// </param>
public sealed record ImportOptions(
    bool DryRun = false,
    bool AsCandidates = false,
    bool Reembed = false,
    string? RestrictToOwner = null);

/// <summary>What an import did, or would do.</summary>
public sealed record ImportResult(
    int Created,
    int Updated,
    int Unchanged,
    int Erased,
    int SkippedForgotten,
    int SkippedOtherOwners,
    int Reembedded,
    int Superseded,
    int OwnerLinksAdded,
    int SuppressionsAdded,
    bool DryRun);

/// <summary>What re-embedding a store in place did, or would do.</summary>
/// <param name="Scanned">Memories with a statement to embed (tombstones excluded).</param>
/// <param name="Reembedded">Memories given a new vector (or that would be, on a dry run).</param>
/// <param name="Kept">Memories already embedded at the current model's dimensions and left alone.</param>
/// <param name="Dimensions">Dimensions of the current embedding model.</param>
/// <param name="DimensionsBefore">How many memories had vectors of each length before.</param>
public sealed record ReembedResult(
    int Scanned,
    int Reembedded,
    int Kept,
    int Dimensions,
    IReadOnlyDictionary<int, int> DimensionsBefore,
    bool DryRun);

/// <summary>A memory's recorded conflict, as a bundle carries it.</summary>
public sealed record BundleConflict(
    Guid With,
    double Confidence,
    string State,
    string? Reason,
    DateTimeOffset DetectedAt);
