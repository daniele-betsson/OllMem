namespace OllMem.Models.Onnx;

/// <summary>
/// Configuration for the in-process ONNX embedding backend. The model runs
/// inside the OllMem process through ONNX Runtime: no server, no extra
/// executable and no network once the model files are on disk. That makes it
/// the backend to use where a local model server such as Ollama can't run.
///
/// The defaults fit nomic-embed-text v1.5 as <c>ollmem-mcp models pull</c>
/// downloads it, the same open model Ollama serves as <c>nomic-embed-text</c>.
/// </summary>
public sealed class OnnxEmbeddingOptions
{
    /// <summary>
    /// Folder holding the model (<see cref="ModelFile"/>) and its WordPiece
    /// vocabulary (<see cref="VocabFile"/>). Null or empty leaves the backend
    /// off: it is chosen explicitly, because the embedder decides the vector
    /// space every stored memory lives in.
    /// </summary>
    public string? ModelDirectory { get; set; }

    /// <summary>
    /// ONNX model file inside <see cref="ModelDirectory"/>. Empty picks the
    /// first of <see cref="DefaultModelFiles"/> that exists, so either variant
    /// <c>ollmem-mcp models pull</c> fetches works without naming it.
    /// </summary>
    public string? ModelFile { get; set; }

    /// <summary>The files an empty <see cref="ModelFile"/> looks for, in order.</summary>
    public static readonly IReadOnlyList<string> DefaultModelFiles = ["model_int8.onnx", "model.onnx"];

    /// <summary>BERT WordPiece vocabulary file inside <see cref="ModelDirectory"/>.</summary>
    public string VocabFile { get; set; } = "vocab.txt";

    /// <summary>
    /// Prefix put before a search query. nomic-embed-text is trained with task
    /// prefixes, and a query and the documents it should find get different ones.
    /// </summary>
    public string QueryPrefix { get; set; } = "search_query: ";

    /// <summary>Prefix put before a stored statement.</summary>
    public string DocumentPrefix { get; set; } = "search_document: ";

    /// <summary>Lower-case text before tokenizing (true for uncased BERT vocabularies).</summary>
    public bool LowerCase { get; set; } = true;

    /// <summary>
    /// Longest input in tokens, special tokens included; longer text is cut.
    /// Memories are single statements and documents are chunked, so 512 loses
    /// nothing in practice and keeps the model fast.
    /// </summary>
    public int MaxTokens { get; set; } = 512;

    /// <summary>
    /// Raw similarity below which a recall result is flagged <c>weakMatch</c>
    /// (unless <c>OLLMEM_RECALL_WEAK_SIMILARITY</c> sets one). Measured on the
    /// bench (2026-12-11, 336 memories): unanswerable queries top out at
    /// 0.59-0.64, correct answers start at 0.68.
    /// </summary>
    public double WeakSimilarity { get; set; } = 0.66;

    /// <summary>
    /// The least cosine at which two statements are merged as duplicates. This
    /// model scores paraphrases 0.82-0.98 and contradictions 0.83-0.97, so a
    /// threshold can't tell them apart: only near-identical wording merges
    /// here, and the rest goes to the chat model or is kept as a separate memory.
    /// </summary>
    public double DuplicateSimilarity { get; set; } = 0.95;

    /// <summary>Threads ONNX Runtime may use per embedding; 0 lets it choose.</summary>
    public int IntraOpThreads { get; set; }

    /// <summary>Full path of the model file, or null when the backend is off.</summary>
    public string? ModelPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ModelDirectory))
                return null;
            var directory = ExpandHome(ModelDirectory);
            if (!string.IsNullOrWhiteSpace(ModelFile))
                return Path.Combine(directory, ModelFile);
            return DefaultModelFiles
                .Select(f => Path.Combine(directory, f))
                .FirstOrDefault(File.Exists) ?? Path.Combine(directory, DefaultModelFiles[0]);
        }
    }

    /// <summary>Full path of the vocabulary file, or null when the backend is off.</summary>
    public string? VocabPath => string.IsNullOrWhiteSpace(ModelDirectory)
        ? null
        : Path.Combine(ExpandHome(ModelDirectory), VocabFile);

    /// <summary>A leading <c>~/</c> means the user's home folder, as in a shell.</summary>
    public static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "")
            : path;
}
