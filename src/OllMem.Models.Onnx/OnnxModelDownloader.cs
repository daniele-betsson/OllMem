using System.Security.Cryptography;

namespace OllMem.Models.Onnx;

/// <summary>One file of a downloadable model, pinned by size and SHA-256.</summary>
public sealed record OnnxModelFile(string RemotePath, string LocalName, long Size, string Sha256);

/// <summary>A model <c>ollmem-mcp models pull</c> knows how to fetch.</summary>
public sealed record OnnxModelVariant(string Name, string Repository, string Revision, IReadOnlyList<OnnxModelFile> Files)
{
    public long TotalSize => Files.Sum(f => f.Size);
}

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

    private static readonly OnnxModelFile Vocab = new(
        "vocab.txt", "vocab.txt", 231_508, "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3");

    /// <summary>
    /// <c>int8</c> (default): dynamically quantised, 137 MB, a quarter of the
    /// memory of the full model for a negligible loss in retrieval quality.
    /// <c>fp32</c>: the full-precision export, 547 MB.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, OnnxModelVariant> Variants =
        new Dictionary<string, OnnxModelVariant>(StringComparer.OrdinalIgnoreCase)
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

/// <summary>Downloads a catalogued model into a folder, verifying every file.</summary>
public sealed class OnnxModelDownloader(HttpClient http, TextWriter progress)
{
    public const string DefaultBaseUrl = "https://huggingface.co";

    /// <summary>
    /// Fetch every file of <paramref name="variant"/> into <paramref name="directory"/>.
    /// A file already there with the right hash is kept. Each download goes to a
    /// temporary name first and only replaces the target once its hash matches.
    /// </summary>
    public async Task PullAsync(
        OnnxModelVariant variant, string directory, string baseUrl = DefaultBaseUrl, CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in variant.Files)
        {
            var target = Path.Combine(directory, file.LocalName);
            if (File.Exists(target) && new FileInfo(target).Length == file.Size
                && await HashAsync(target, ct) == file.Sha256)
            {
                await progress.WriteLineAsync($"  {file.LocalName}: already present, verified");
                continue;
            }

            var url = $"{baseUrl.TrimEnd('/')}/{variant.Repository}/resolve/{variant.Revision}/{file.RemotePath}";
            var partial = target + ".partial";
            await progress.WriteLineAsync($"  {file.LocalName}: downloading {file.Size / 1_000_000.0:F1} MB ...");
            try
            {
                using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();
                    await using var body = await response.Content.ReadAsStreamAsync(ct);
                    await using var output = File.Create(partial);
                    await body.CopyToAsync(output, ct);
                }

                var hash = await HashAsync(partial, ct);
                if (hash != file.Sha256)
                    throw new InvalidDataException(
                        $"{file.LocalName}: SHA-256 {hash} does not match the pinned {file.Sha256}; the download was discarded.");

                File.Move(partial, target, overwrite: true);
                await progress.WriteLineAsync($"  {file.LocalName}: verified");
            }
            finally
            {
                if (File.Exists(partial))
                    File.Delete(partial);
            }
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}
