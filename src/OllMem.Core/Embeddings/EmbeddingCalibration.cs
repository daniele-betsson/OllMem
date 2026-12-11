namespace OllMem.Core.Embeddings;

/// <summary>
/// Similarity thresholds measured for one embedding model. Raw cosine means
/// different things per model: unrelated text scores about 0.2 on
/// nomic-embed-text through Ollama and about 0.6 on the same model's ONNX
/// export with task prefixes, so a threshold tuned on one is wrong on another.
/// A model that knows its scale says so here; configured thresholds still win
/// where they are set (and for duplicates, the stricter of the two applies).
/// </summary>
/// <param name="WeakSimilarity">
/// Below this raw similarity a recall result is flagged <c>weakMatch</c>, when
/// <c>RecallOptions.WeakSimilarity</c> isn't set.
/// </param>
/// <param name="DuplicateSimilarity">
/// The least cosine at which two statements about the same subject may be
/// merged as duplicates (reconciliation and maintenance), as a floor under the
/// configured value.
/// </param>
public sealed record EmbeddingCalibration(double WeakSimilarity, double DuplicateSimilarity);
