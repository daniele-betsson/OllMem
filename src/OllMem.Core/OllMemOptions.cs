using OllMem.Core.Reconciliation;
using OllMem.Core.Retrieval;

namespace OllMem.Core;

/// <summary>
/// Configuration for the OllMem memory layer.
/// </summary>
public sealed class OllMemOptions
{
    /// <summary>Dimensionality of the local embedding model.</summary>
    public int EmbeddingDimensions { get; set; } = 256;

    /// <summary>
    /// Base64-encoded 32-byte master key used to derive per-namespace
    /// encryption keys (PRD REQ-2.3). If null, an ephemeral key is generated at
    /// startup (suitable for dev/tests; data won't survive restarts).
    /// </summary>
    public string? MasterKeyBase64 { get; set; }

    /// <summary>Soft-decay curve parameters (PRD REQ-4.1).</summary>
    public SoftDecayOptions Decay { get; set; } = new();

    /// <summary>Semantic conflict-detection thresholds (PRD REQ-2.2).</summary>
    public ReconciliationOptions Reconciliation { get; set; } = new();

    /// <summary>Relevance floor and weak-match thresholds for recall.</summary>
    public RecallOptions Recall { get; set; } = new();

    /// <summary>Write-time trust settings.</summary>
    public TrustOptions Trust { get; set; } = new();
}
