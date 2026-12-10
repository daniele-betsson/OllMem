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

    /// <summary>
    /// The most a recorded success can be lifted in ranking, reached at effort
    /// 5: a hard-won success counts for more than an easy one. Effort 1 (or
    /// none recorded) is 1.0, a pivot gets half the lift, and an abandoned
    /// outcome is never amplified. Default 1.3, deliberately modest because
    /// similarity scales are compressed (see the remarks above), so a larger
    /// lift would let an off-topic success outrank a real match.
    /// </summary>
    public double ExperienceMaxBoost { get; set; } = 1.3;

    /// <summary>
    /// How many dead-end warnings recall puts ahead of the ranked results when
    /// the query names an abandoned approach. They count toward topK. 0 turns
    /// the warnings off. Default 3.
    /// </summary>
    public int MaxDeadEndWarnings { get; set; } = 3;

    /// <summary>
    /// The most an exact-token (BM25) match can lift a memory, reached when the
    /// statement contains every query term (see <see cref="LexicalIndex"/>).
    /// Memories that contain a distinctive query term also join the candidates
    /// even when the embedding ranks them low, and one that contains every
    /// distinctive query term is never flagged <c>weakMatch</c>. 1.0 turns the
    /// lexical pass off. Default 1.5.
    /// </summary>
    public double LexicalMaxBoost { get; set; } = 1.5;

    /// <summary>
    /// A query term counts as distinctive when at most this fraction of the
    /// searched memories contain it (and never fewer than one memory). Only
    /// distinctive terms bring a memory into the lexical candidates or are
    /// required for a strong match. Default 0.2.
    /// </summary>
    public double LexicalDistinctiveFraction { get; set; } = 0.2;

    internal void Validate()
    {
        if (LexicalMaxBoost is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(LexicalMaxBoost), "LexicalMaxBoost must be within [1, 3].");
        if (LexicalDistinctiveFraction is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(LexicalDistinctiveFraction), "LexicalDistinctiveFraction must be within (0, 1].");
        if (ExperienceMaxBoost is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(ExperienceMaxBoost), "ExperienceMaxBoost must be within [1, 3].");
        if (MaxDeadEndWarnings is < 0 or > 20)
            throw new ArgumentOutOfRangeException(nameof(MaxDeadEndWarnings), "MaxDeadEndWarnings must be within [0, 20].");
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
