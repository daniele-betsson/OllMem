namespace OllMem.Core.Domain;

/// <summary>A memory judged to repeat another, with how alike their stored vectors are.</summary>
public sealed record DuplicateMatch(MemoryNode Node, double Similarity);

/// <summary>
/// A memory and the near-duplicates of it in the same namespace. The keeper is
/// the one a merge keeps: accepted over candidate, active over deprioritised,
/// then the most used, then the oldest.
/// </summary>
public sealed record DuplicateCluster(MemoryNode Keeper, IReadOnlyList<DuplicateMatch> Duplicates);

/// <summary>What a maintenance pass does. The defaults are what the background service runs.</summary>
public sealed record MaintenanceOptions
{
    /// <summary>Report what would change without changing anything.</summary>
    public bool DryRun { get; init; }

    /// <summary>Archive near-duplicates into the memory they repeat.</summary>
    public bool Dedupe { get; init; } = true;

    /// <summary>Stored-vector cosine at or above which two memories about the same subject are duplicates.</summary>
    public double DuplicateSimilarity { get; init; } = 0.92;

    /// <summary>
    /// Run the reconciler over pairs written before it (or before the last
    /// pass) and hold any contradiction it finds as a pending conflict. A pass
    /// never retires anything on the reconciler's word alone.
    /// </summary>
    public bool Reconcile { get; init; } = true;

    /// <summary>Cap on reconciler calls per pass, since each can be a model round-trip; the rest wait for the next pass.</summary>
    public int MaxReconcileCalls { get; init; } = 200;

    /// <summary>Retire current memories whose truth window has closed (an end set in the future that has now passed).</summary>
    public bool ExpireEnded { get; init; } = true;

    /// <summary>A current memory unused for this long is counted as stale (reported, never changed).</summary>
    public int StaleAfterDays { get; init; } = 90;

    public void Validate()
    {
        if (DuplicateSimilarity is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(DuplicateSimilarity), "DuplicateSimilarity must be within (0, 1].");
        if (MaxReconcileCalls < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxReconcileCalls), "MaxReconcileCalls must not be negative.");
        if (StaleAfterDays <= 0)
            throw new ArgumentOutOfRangeException(nameof(StaleAfterDays), "StaleAfterDays must be positive.");
    }
}

/// <summary>What a maintenance pass did, or would do on a dry run.</summary>
/// <param name="Duplicates">Clusters merged (archived into their keeper), or that would be.</param>
/// <param name="Expired">Memories retired because their truth window closed, or that would be.</param>
/// <param name="Conflicts">Contradictions the reconciler found, now held as pending (or that would be).</param>
/// <param name="ReconcilerCalls">How many times the reconciler was asked.</param>
/// <param name="ReconcileComplete">False when the call cap stopped the pass early; the next pass carries on.</param>
/// <param name="StaleCount">Current memories unused for <see cref="MaintenanceOptions.StaleAfterDays"/>.</param>
public sealed record MaintenanceReport(
    DateTimeOffset RanAt,
    bool DryRun,
    int Namespaces,
    IReadOnlyList<DuplicateCluster> Duplicates,
    IReadOnlyList<MemoryNode> Expired,
    IReadOnlyList<MemoryConflict> Conflicts,
    int ReconcilerCalls,
    bool ReconcileComplete,
    int StaleCount)
{
    public int Archived => Duplicates.Sum(c => c.Duplicates.Count);
}
