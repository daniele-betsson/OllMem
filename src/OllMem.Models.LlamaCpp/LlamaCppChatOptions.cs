namespace OllMem.Models.LlamaCpp;

/// <summary>
/// Configuration for the in-process chat model: a GGUF model run by llama.cpp
/// inside the OllMem process (Metal on Apple Silicon, CPU elsewhere). No model
/// server, no extra program: the backend to use where Ollama can't run.
/// </summary>
public sealed class LlamaCppChatOptions
{
    /// <summary>
    /// The model: a path to a <c>.gguf</c> file, or <c>ollama:&lt;name&gt;[:&lt;tag&gt;]</c>
    /// (e.g. <c>ollama:llama3.2</c>) to run a model Ollama has already pulled,
    /// straight from Ollama's model folder and without the Ollama server. Null
    /// or empty leaves the backend off.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>Layers offloaded to the GPU (Metal); a large number offloads all, 0 runs on the CPU.</summary>
    public int GpuLayerCount { get; set; } = 999;

    /// <summary>
    /// Context window in tokens, prompt and reply together. The KV cache grows
    /// with it (about 0.5 GB at 4096 for a 3B model), and a longer prompt keeps
    /// its end: the most recent part of a transcript.
    /// </summary>
    public uint ContextSize { get; set; } = 4096;

    /// <summary>Longest reply in tokens.</summary>
    public int MaxTokens { get; set; } = 1024;

    /// <summary>CPU threads; 0 lets llama.cpp choose.</summary>
    public int Threads { get; set; }

    /// <summary>Use the model for open-domain fact extraction.</summary>
    public bool UseChatExtraction { get; set; } = true;

    /// <summary>Use the model to judge contradictions a cosine threshold can't settle.</summary>
    public bool UseChatReconciliation { get; set; } = true;

    /// <summary>Use the model to summarise a session when consolidating it.</summary>
    public bool UseChatConsolidation { get; set; } = true;

    /// <summary>Whether a model is configured at all.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(Model);
}
