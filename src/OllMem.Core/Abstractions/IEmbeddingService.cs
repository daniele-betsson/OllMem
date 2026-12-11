namespace OllMem.Core.Abstractions;

/// <summary>
/// Turns text into a fixed-length, L2-normalised semantic vector. The default
/// implementation is fully local and deterministic so the system runs without
/// external API keys; production deployments can swap in a real embedding model.
/// </summary>
public interface IEmbeddingService
{
    /// <summary>Dimensionality of the vectors this service produces.</summary>
    int Dimensions { get; }

    /// <summary>Embed a single text (a statement to store) into a normalised vector.</summary>
    ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default);

    /// <summary>
    /// Embed a search query. Models trained with task prefixes (e.g.
    /// nomic-embed-text's <c>search_query:</c> / <c>search_document:</c>)
    /// embed a query differently from the statements it should find; others
    /// embed both the same way, which is the default.
    /// </summary>
    ValueTask<float[]> EmbedQueryAsync(string query, CancellationToken ct = default) => EmbedAsync(query, ct);

    /// <summary>
    /// Thresholds measured for this model's similarity scale, or null to use
    /// the configured ones unchanged (the default).
    /// </summary>
    Embeddings.EmbeddingCalibration? Calibration => null;
}
