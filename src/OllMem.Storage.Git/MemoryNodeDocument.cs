using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using OllMem.Core.Domain;

namespace OllMem.Storage.Git;

/// <summary>
/// The on-disk (and in-git) form of a <see cref="MemoryNode"/>: one JSON
/// document per node. Keeping each node in its own file means two machines
/// only ever produce a git conflict when they both modified the <i>same</i>
/// memory — and those conflicts are resolved field-wise by <see cref="Merge"/>.
/// Fields added after the first release are optional, so older documents still
/// deserialise (as no project or tags, Unknown provenance, Accepted trust, no
/// outcome). The experience fields are left out of a file while unset, so
/// ordinary memories' files don't change just because the fields exist.
/// </summary>
internal sealed record MemoryNodeDocument(
    Guid Id,
    string Owner,
    MemoryScope Scope,
    string ScopeId,
    string Statement,
    string Subject,
    string Predicate,
    string Object,
    string Embedding,
    string? BlobRef,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastAccessedAt,
    int AccessCount,
    MemoryStatus Status,
    Guid? SupersededBy,
    DateTimeOffset? RetiredAt = null,
    string? Project = null,
    IReadOnlyList<string>? Tags = null,
    MemoryProvenance Provenance = MemoryProvenance.Unknown,
    MemoryTrust Trust = MemoryTrust.Accepted,
    IReadOnlyList<string>? ReinstateHints = null,
    string? StatusReason = null,
    DateTimeOffset? UpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ExperienceOutcome Outcome = ExperienceOutcome.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Effort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lesson = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConflictRecord? Conflict = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? TrueFrom = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? TrueUntil = null)
{
    public static MemoryNodeDocument From(MemoryNode node) => new(
        node.Id,
        node.Namespace.Owner,
        node.Namespace.Scope,
        node.Namespace.ScopeId,
        node.Statement,
        node.Edge.Subject,
        node.Edge.Predicate,
        node.Edge.Object,
        Convert.ToBase64String(MemoryMarshal.AsBytes(node.Embedding.AsSpan())),
        node.BlobRef,
        node.CreatedAt,
        node.LastAccessedAt,
        node.AccessCount,
        node.Status,
        node.SupersededBy,
        node.RetiredAt,
        node.Project,
        node.Tags.Count == 0 ? null : node.Tags,
        node.Provenance,
        node.Trust,
        node.ReinstateHints.Count == 0 ? null : node.ReinstateHints,
        node.StatusReason,
        node.UpdatedAt,
        node.Outcome,
        node.Effort,
        node.Lesson,
        node.Conflict,
        node.TrueFrom,
        node.TrueUntil);

    public MemoryNode ToNode()
    {
        var bytes = Convert.FromBase64String(Embedding);
        var embedding = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, embedding, 0, embedding.Length * sizeof(float));

        return new MemoryNode
        {
            Id = Id,
            Namespace = new Namespace(Owner, Scope, ScopeId),
            Statement = Statement,
            Edge = new GraphEdge(Subject, Predicate, Object),
            Embedding = embedding,
            BlobRef = BlobRef,
            CreatedAt = CreatedAt,
            LastAccessedAt = LastAccessedAt,
            AccessCount = AccessCount,
            Status = Status,
            SupersededBy = SupersededBy,
            RetiredAt = RetiredAt,
            Project = Project,
            Tags = Tags ?? [],
            Provenance = Provenance,
            Trust = Trust,
            ReinstateHints = ReinstateHints ?? [],
            StatusReason = StatusReason,
            UpdatedAt = UpdatedAt,
            Outcome = Outcome,
            Effort = Effort,
            Lesson = Lesson,
            Conflict = Conflict,
            TrueFrom = TrueFrom,
            TrueUntil = TrueUntil,
        };
    }

    /// <summary>
    /// Deterministic, commutative resolution for two divergent versions of the
    /// same node:
    /// <list type="bullet">
    /// <item>A forget on either side wins outright, content and all, so an edit
    /// on another machine can never bring erased text back.</item>
    /// <item>A retirement (superseded, consolidated) on either side wins over
    /// the reversible states, so facts don't resurrect.</item>
    /// <item>Except that a side which undid that very supersession in a
    /// conflict review after it happened wins over it, so an un-supersede
    /// isn't re-retired by the next sync.</item>
    /// <item>Otherwise the metadata (lifecycle state, project, tags, trust,
    /// hints, reason, an experience's outcome, effort and lesson, and a
    /// recorded conflict) comes from the side edited last.</item>
    /// <item>Usage stats take the maximum and the earliest creation time is kept.</item>
    /// </list>
    /// </summary>
    public static MemoryNodeDocument Merge(MemoryNodeDocument ours, MemoryNodeDocument theirs)
    {
        var forgotten = PickForgotten(ours, theirs);
        if (forgotten is not null)
            return forgotten;

        var baseline = theirs.LastAccessedAt > ours.LastAccessedAt ? theirs : ours;
        var edited = PickLaterEdit(ours, theirs);
        var retired = PickRetirement(ours, theirs);
        var reversal = retired is null ? null : PickReversal(ours, theirs, retired);
        if (reversal is not null)
            retired = null;

        return baseline with
        {
            CreatedAt = ours.CreatedAt <= theirs.CreatedAt ? ours.CreatedAt : theirs.CreatedAt,
            LastAccessedAt = ours.LastAccessedAt >= theirs.LastAccessedAt ? ours.LastAccessedAt : theirs.LastAccessedAt,
            AccessCount = Math.Max(ours.AccessCount, theirs.AccessCount),

            Project = edited.Project,
            Tags = edited.Tags,
            Trust = edited.Trust,
            ReinstateHints = edited.ReinstateHints,
            UpdatedAt = edited.UpdatedAt,
            Outcome = edited.Outcome,
            Effort = edited.Effort,
            Lesson = edited.Lesson,

            // The three retirement fields describe one event, so they are taken
            // from one side together rather than picked independently; so is
            // the conflict record, which says how that event stands in review.
            Status = (reversal ?? retired ?? edited).Status,
            SupersededBy = (reversal ?? retired ?? edited).SupersededBy,
            RetiredAt = (reversal ?? retired ?? edited).RetiredAt,
            StatusReason = (reversal ?? edited).StatusReason,
            Conflict = (reversal ?? retired)?.Conflict ?? edited.Conflict,

            // When it became true is set once, at creation. When it stopped is
            // set by ending it, which retires it, so it travels with a retirement.
            TrueFrom = ours.TrueFrom ?? theirs.TrueFrom,
            TrueUntil = (reversal ?? retired)?.TrueUntil ?? edited.TrueUntil,
        };
    }

    /// <summary>
    /// The side that undid <paramref name="retired"/>'s supersession in a
    /// conflict review, if one did so after the supersession: its conflict
    /// record names the same newer memory, in a state that keeps the older one,
    /// and it was edited after the retirement. Null otherwise.
    /// </summary>
    private static MemoryNodeDocument? PickReversal(
        MemoryNodeDocument ours, MemoryNodeDocument theirs, MemoryNodeDocument retired)
    {
        var other = ReferenceEquals(retired, ours) ? theirs : ours;
        if (other.Status.IsRetired() || retired.Status != MemoryStatus.Superseded)
            return null;

        return other.Conflict is { KeepsOlder: true } conflict &&
               conflict.With == retired.SupersededBy &&
               other.UpdatedAt is { } edited &&
               (retired.RetiredAt is null || edited > retired.RetiredAt)
            ? other
            : null;
    }

    private static MemoryNodeDocument? PickForgotten(MemoryNodeDocument ours, MemoryNodeDocument theirs)
    {
        var a = ours.Status == MemoryStatus.Forgotten ? ours : null;
        var b = theirs.Status == MemoryStatus.Forgotten ? theirs : null;
        if (a is null || b is null)
            return a ?? b;

        // Both sides forgot it; the earlier forget is the one that happened.
        return Earlier(a.UpdatedAt, b.UpdatedAt) ? a : b;
    }

    /// <summary>
    /// The side whose metadata was changed last. Ties (including neither side
    /// having been edited) break on content rather than on which side is
    /// "ours", so both machines converge on the same answer.
    /// </summary>
    private static MemoryNodeDocument PickLaterEdit(MemoryNodeDocument ours, MemoryNodeDocument theirs)
    {
        if (ours.UpdatedAt != theirs.UpdatedAt)
            return Earlier(ours.UpdatedAt, theirs.UpdatedAt) ? theirs : ours;

        return string.CompareOrdinal(EditKey(ours), EditKey(theirs)) >= 0 ? ours : theirs;
    }

    private static string EditKey(MemoryNodeDocument d) => string.Join('|',
        (int)d.Status, (int)d.Trust, d.Project ?? "", string.Join(',', d.Tags ?? []),
        string.Join(',', d.ReinstateHints ?? []), d.StatusReason ?? "",
        (int)d.Outcome, d.Effort?.ToString() ?? "", d.Lesson ?? "",
        d.Conflict is { } c ? $"{c.With}:{(int)c.State}" : "",
        d.TrueUntil?.ToString("O") ?? "");

    // Null (never recorded) counts as earliest.
    private static bool Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b is not null : b is not null && a < b;

    /// <summary>
    /// Choose which side's retirement to keep. Both machines may have retired
    /// the node independently and differently — one superseding it while the
    /// other consolidated the session it lived in — so the choice must not
    /// depend on which side happens to be "ours", or the two machines would
    /// converge on different answers and never agree again.
    /// </summary>
    private static MemoryNodeDocument? PickRetirement(MemoryNodeDocument ours, MemoryNodeDocument theirs)
    {
        var a = ours.Status.IsRetired() ? ours : null;
        var b = theirs.Status.IsRetired() ? theirs : null;
        if (a is null || b is null)
            return a ?? b;

        // The earliest recorded retirement wins; a recorded instant beats a
        // node retired before the instant was tracked.
        if (a.RetiredAt != b.RetiredAt)
        {
            if (a.RetiredAt is null)
                return b;
            if (b.RetiredAt is null)
                return a;
            return a.RetiredAt < b.RetiredAt ? a : b;
        }

        // Same instant, or neither recorded one: break the tie on the status
        // itself so the result is still independent of merge direction.
        return a.Status <= b.Status ? a : b;
    }
}
