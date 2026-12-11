namespace OllMem.Core.Abstractions;

/// <summary>
/// An instruction-following chat model, used for open-domain fact extraction,
/// contradiction checks and session consolidation. Implementations: a local
/// Ollama server, or a GGUF model run in-process with llama.cpp. Every caller
/// falls back to deterministic rules when the model is unavailable or answers
/// with something unusable, so a model is never required.
/// </summary>
public interface IChatModel
{
    /// <summary>A short description of the model in use, for health reports.</summary>
    string Name { get; }

    /// <summary>
    /// Whether the model can be asked at all. Decided cheaply and kept for the
    /// process lifetime, so callers can skip straight to their fallback.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Ask the model with a system and a user message and get its reply as raw
    /// text. <paramref name="jsonMode"/> constrains the reply to valid JSON.
    /// </summary>
    Task<string> ChatAsync(string system, string user, bool jsonMode, CancellationToken ct = default);
}
