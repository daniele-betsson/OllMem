using OllMem.Core.Models;

namespace OllMem.Models.LlamaCpp;

/// <summary>
/// Chat models <c>ollmem-mcp models pull chat</c> can download for the
/// in-process backend, for machines without Ollama (with Ollama's downloads on
/// disk, <c>ollama:llama3.2</c> needs no download at all). Pinned to one
/// Hugging Face revision and checked against SHA-256.
/// </summary>
public static class LlamaCppModelCatalog
{
    /// <summary>
    /// <c>llama3.2-3b</c> (default): Llama 3.2 3B Instruct, Q4_K_M, 2.0 GB — the
    /// same model and quantisation Ollama serves as <c>llama3.2</c>. Under the
    /// Llama 3.2 Community License.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, ModelDownload> Variants =
        new Dictionary<string, ModelDownload>(StringComparer.OrdinalIgnoreCase)
        {
            ["llama3.2-3b"] = new("llama3.2-3b", "bartowski/Llama-3.2-3B-Instruct-GGUF",
                "5ab33fa94d1d04e903623ae72c95d1696f09f9e8",
            [
                new("Llama-3.2-3B-Instruct-Q4_K_M.gguf", "Llama-3.2-3B-Instruct-Q4_K_M.gguf", 2_019_377_696,
                    "6c1a2b41161032677be168d354123594c0e6e67d2b9227c84f296ad037c728ff"),
            ]),
        };

    /// <summary>The variant a bare <c>models pull chat</c> downloads.</summary>
    public const string DefaultVariant = "llama3.2-3b";

    /// <summary>Folder name the chat models are stored under.</summary>
    public const string DefaultFolder = "chat";
}
