namespace OllMem.Core;

/// <summary>Write-time trust settings.</summary>
public sealed class TrustOptions
{
    /// <summary>
    /// Start facts that a model derived (extraction, consolidation) as Accepted
    /// rather than Candidate. A standing decision that you trust the model, made
    /// once in configuration instead of per fact. Only affects new writes.
    /// Default false.
    /// </summary>
    public bool AcceptDerivedFacts { get; set; }
}
