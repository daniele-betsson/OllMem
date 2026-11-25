namespace OllMem.Core.Retrieval;

/// <summary>
/// Relevance thresholds for recall. Every threshold is compared against raw
/// cosine similarity, never against the final score, so decay and namespace
/// affinity only ever reorder results: a stale or broadened memory is ranked
/// lower, but it is never dropped for being stale.
/// </summary>
/// <remarks>
/// Similarity scales differ a lot between embedding models (a clear match from
/// nomic-embed-text can score below 0.4, while the hashing fallback spreads
/// differently), so the absolute thresholds are off by default. Set them once
/// you have measured your own embedder. The relative test works with any model.
/// </remarks>
public sealed class RecallOptions
{
    /// <summary>
    /// Memories below this raw similarity are not returned at all. 0 (the
    /// default) disables the floor. A per-call value overrides it.
    /// </summary>
    public double MinSimilarity { get; set; }

    /// <summary>
    /// Results below this raw similarity are flagged <c>weakMatch</c>.
    /// 0 (the default) disables the absolute test.
    /// </summary>
    public double WeakSimilarity { get; set; }

    /// <summary>
    /// Results whose similarity is below this fraction of the best result's
    /// similarity are flagged <c>weakMatch</c>: one clear hit followed by filler
    /// shows up as such whatever the embedder's scale. 0 disables it.
    /// </summary>
    public double WeakRelativeToTop { get; set; } = 0.75;

    /// <summary>Ranking multiplier for a deprioritised memory. Default 0.2.</summary>
    public double DeprioritisedWeight { get; set; } = 0.2;

    /// <summary>
    /// Ranking multiplier for a candidate (unconfirmed, model-derived) memory.
    /// Default 0.9: it counts for a little less than one a person stands behind.
    /// </summary>
    public double CandidateWeight { get; set; } = 0.9;

    internal void Validate()
    {
        if (DeprioritisedWeight is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(DeprioritisedWeight), "DeprioritisedWeight must be within [0, 1].");
        if (CandidateWeight is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(CandidateWeight), "CandidateWeight must be within [0, 1].");
        if (MinSimilarity is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(MinSimilarity), "MinSimilarity must be within [0, 1].");
        if (WeakSimilarity is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(WeakSimilarity), "WeakSimilarity must be within [0, 1].");
        if (WeakRelativeToTop is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(WeakRelativeToTop), "WeakRelativeToTop must be within [0, 1].");
    }
}
