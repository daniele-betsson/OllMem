namespace OllMem.Core.Domain;

/// <summary>
/// A memory returned from recall together with the scores that ranked it.
/// </summary>
/// <param name="Node">The memory node.</param>
/// <param name="Similarity">Raw cosine similarity to the query (0..1).</param>
/// <param name="DecayWeight">Recency/usage multiplier with a 0.3 floor (PRD REQ-4.1).</param>
/// <param name="NamespaceAffinity">
/// How close the memory's namespace is to the namespace recall was called
/// against (1.0 = exact match, lower for sibling scopeIds/scopes/owners).
/// </param>
/// <param name="FinalScore">
/// similarity × decayWeight × namespaceAffinity × lifecycleWeight × trustWeight,
/// used for ranking (PRD REQ-4.2).
/// </param>
/// <param name="WeakMatch">
/// The similarity is low enough that this is probably filler rather than an
/// answer: below the configured absolute threshold, or well below the best
/// result's similarity (see <c>RecallOptions</c>). A weak match is returned but
/// does not count as a use of the memory.
/// </param>
/// <param name="LifecycleWeight">
/// 1.0 normally; <c>RecallOptions.DeprioritisedWeight</c> for a deprioritised
/// memory, unless the query matched one of its reinstate hints.
/// </param>
/// <param name="TrustWeight">1.0 for an accepted memory, <c>RecallOptions.CandidateWeight</c> for a candidate.</param>
/// <param name="ReinstateSuggested">
/// A deprioritised memory whose reinstate hint the query mentioned: it ranks at
/// full weight, and reinstating it is worth considering.
/// </param>
public readonly record struct ScoredMemory(
    MemoryNode Node,
    double Similarity,
    double DecayWeight,
    double NamespaceAffinity,
    double FinalScore,
    bool WeakMatch = false,
    double LifecycleWeight = 1.0,
    double TrustWeight = 1.0,
    bool ReinstateSuggested = false);
