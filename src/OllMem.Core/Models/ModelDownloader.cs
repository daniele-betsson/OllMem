using System.Security.Cryptography;

namespace OllMem.Core.Models;

/// <summary>One file of a downloadable model, pinned by size and SHA-256.</summary>
public sealed record ModelFile(string RemotePath, string LocalName, long Size, string Sha256);

/// <summary>A model <c>ollmem-mcp models pull</c> knows how to fetch, pinned to one revision of a Hugging Face repository.</summary>
public sealed record ModelDownload(string Name, string Repository, string Revision, IReadOnlyList<ModelFile> Files)
{
    public long TotalSize => Files.Sum(f => f.Size);
}

/// <summary>Downloads a catalogued model into a folder, verifying every file.</summary>
public sealed class ModelDownloader(HttpClient http, TextWriter progress)
{
    public const string DefaultBaseUrl = "https://huggingface.co";

    /// <summary>
    /// Fetch every file of <paramref name="variant"/> into <paramref name="directory"/>.
    /// A file already there with the right hash is kept. Each download goes to a
    /// temporary name first and only replaces the target once its hash matches.
    /// </summary>
    public async Task PullAsync(
        ModelDownload variant, string directory, string baseUrl = DefaultBaseUrl, CancellationToken ct = default)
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
