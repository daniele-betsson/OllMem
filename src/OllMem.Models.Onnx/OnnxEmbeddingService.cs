using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using OllMem.Core.Abstractions;

namespace OllMem.Models.Onnx;

/// <summary>
/// <see cref="IEmbeddingService"/> that runs a BERT-style sentence embedding
/// model (nomic-embed-text v1.5 by default) inside this process with ONNX
/// Runtime: WordPiece tokens in, the last hidden state mean-pooled over the
/// tokens, then L2-normalised so the cosine math downstream is a dot product.
///
/// Queries and stored statements get the model's task prefixes
/// (<c>search_query: </c> / <c>search_document: </c>), which is how the model
/// was trained to tell them apart. An <see cref="InferenceSession"/> is safe to
/// run from several threads, so one instance serves the whole process.
/// </summary>
public sealed class OnnxEmbeddingService : IEmbeddingService, IDisposable
{
    private readonly OnnxEmbeddingOptions _options;
    private readonly BertTokenizer _tokenizer;
    private readonly InferenceSession _session;
    private readonly bool _wantsTokenTypes;
    private readonly string _outputName;

    /// <summary>
    /// Load the model and vocabulary named by <paramref name="options"/>. Throws
    /// when either is missing or the model can't be loaded, so a caller can fall
    /// back before any memory is embedded.
    /// </summary>
    public OnnxEmbeddingService(OnnxEmbeddingOptions options)
    {
        _options = options;
        var modelPath = options.ModelPath
            ?? throw new InvalidOperationException("No ONNX model directory is configured.");
        var vocabPath = options.VocabPath!;
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"ONNX embedding model not found: {modelPath}", modelPath);
        if (!File.Exists(vocabPath))
            throw new FileNotFoundException($"Tokenizer vocabulary not found: {vocabPath}", vocabPath);
        if (options.MaxTokens < 2)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTokens must leave room for [CLS] and [SEP].");

        _tokenizer = BertTokenizer.Create(vocabPath, new BertOptions { LowerCaseBeforeTokenization = options.LowerCase });

        using var sessionOptions = new SessionOptions();
        if (options.IntraOpThreads > 0)
            sessionOptions.IntraOpNumThreads = options.IntraOpThreads;
        _session = new InferenceSession(modelPath, sessionOptions);

        if (!_session.InputMetadata.ContainsKey("input_ids") || !_session.InputMetadata.ContainsKey("attention_mask"))
            throw new InvalidOperationException(
                $"{modelPath} is not a BERT-style encoder: it takes {string.Join(", ", _session.InputMetadata.Keys)}.");
        _wantsTokenTypes = _session.InputMetadata.ContainsKey("token_type_ids");
        _outputName = _session.OutputMetadata.ContainsKey("last_hidden_state")
            ? "last_hidden_state"
            : _session.OutputMetadata.Keys.First();

        // The hidden size is usually fixed in the graph; when it isn't, one
        // embedding tells.
        var shape = _session.OutputMetadata[_outputName].Dimensions;
        Dimensions = shape.Length == 3 && shape[2] > 0 ? shape[2] : Embed("dimensions probe").Length;
        ModelName = Path.GetFileName(Path.GetDirectoryName(modelPath)) ?? modelPath;
    }

    /// <inheritdoc />
    public int Dimensions { get; }

    /// <inheritdoc />
    public OllMem.Core.Embeddings.EmbeddingCalibration Calibration =>
        new(_options.WeakSimilarity, _options.DuplicateSimilarity);

    /// <summary>The model folder's name, e.g. <c>nomic-embed-text-v1.5</c>, for health reports.</summary>
    public string ModelName { get; }

    /// <summary>Embed a statement to store, with the document prefix.</summary>
    public ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Embed(_options.DocumentPrefix + text));
    }

    /// <summary>Embed a search query, with the query prefix.</summary>
    public ValueTask<float[]> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Embed(_options.QueryPrefix + query));
    }

    /// <summary>The token ids the model sees for <paramref name="text"/>, [CLS] … [SEP], cut to MaxTokens.</summary>
    public IReadOnlyList<int> Tokenize(string text)
    {
        var ids = _tokenizer.EncodeToIds(text, addSpecialTokens: true, considerPreTokenization: true, considerNormalization: true);
        if (ids.Count <= _options.MaxTokens)
            return ids;

        // Keep the beginning and close the sequence again with [SEP].
        var cut = new List<int>(_options.MaxTokens);
        cut.AddRange(ids.Take(_options.MaxTokens - 1));
        cut.Add(_tokenizer.SeparatorTokenId);
        return cut;
    }

    private float[] Embed(string text)
    {
        var ids = Tokenize(text);
        var n = ids.Count;
        var shape = new[] { 1, n };

        var inputIds = new long[n];
        var mask = new long[n];
        for (var i = 0; i < n; i++)
        {
            inputIds[i] = ids[i];
            mask[i] = 1;
        }

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
        };
        if (_wantsTokenTypes)
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[n], shape)));

        using var results = _session.Run(inputs, [_outputName]);
        var hidden = results[0].AsTensor<float>();
        var dims = hidden.Dimensions[2];

        // Mean pooling: one sequence and no padding, so every token counts.
        var vector = new float[dims];
        for (var t = 0; t < n; t++)
            for (var d = 0; d < dims; d++)
                vector[d] += hidden[0, t, d];

        double sumSq = 0;
        for (var d = 0; d < dims; d++)
        {
            vector[d] /= n;
            sumSq += (double)vector[d] * vector[d];
        }

        if (sumSq > 0)
        {
            var inv = (float)(1.0 / Math.Sqrt(sumSq));
            for (var d = 0; d < dims; d++)
                vector[d] *= inv;
        }

        return vector;
    }

    public void Dispose() => _session.Dispose();
}
