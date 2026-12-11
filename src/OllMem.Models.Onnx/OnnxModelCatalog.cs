using OllMem.Core.Models;

namespace OllMem.Models.Onnx;

/// <summary>
/// The models OllMem can download, each pinned to a Hugging Face commit and
/// checked against SHA-256, so a pull is reproducible and a tampered or
/// truncated file is refused.
/// </summary>
public static class OnnxModelCatalog
{
    /// <summary>Folder name the default model is stored under.</summary>
    public const string DefaultFolder = "nomic-embed-text-v1.5";

    private const string Repository = "nomic-ai/nomic-embed-text-v1.5";
    private const string Revision = "e9b6763023c676ca8431644204f50c2b100d9aab";

    private static readonly ModelFile Vocab = new(
        "vocab.txt", "vocab.txt", 231_508, "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3");

    /// <summary>
    /// <c>int8</c> (default): dynamically quantised, 137 MB, a quarter of the
    /// memory of the full model for a negligible loss in retrieval quality.
    /// <c>fp32</c>: the full-precision export, 547 MB.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, ModelDownload> Variants =
        new Dictionary<string, ModelDownload>(StringComparer.OrdinalIgnoreCase)
        {
            ["int8"] = new("int8", Repository, Revision,
            [
                new("onnx/model_int8.onnx", "model_int8.onnx", 137_296_292,
                    "b4342336debaea79de872370664b0aaeb67dea4605513d00ee236ea871a81f27"),
                Vocab,
            ]),
            ["fp32"] = new("fp32", Repository, Revision,
            [
                new("onnx/model.onnx", "model.onnx", 547_310_275,
                    "147d5aa88c2101237358e17796cf3a227cead1ec304ec34b465bb08e9d952965"),
                Vocab,
            ]),
        };
}
