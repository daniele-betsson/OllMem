using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OllMem.Core;
using OllMem.Core.Abstractions;
using OllMem.Core.Embeddings;

namespace OllMem.Models.Onnx;

/// <summary>
/// Registers the in-process ONNX embedding backend. Call it <b>before</b>
/// <c>AddOllMemOllamaModels()</c> and <c>AddOllMemMemory()</c>: registrations
/// use <c>TryAdd*</c>, so the first one wins. Only embeddings move in-process;
/// fact extraction, reconciliation and consolidation keep whatever is
/// registered after this (Ollama's chat model, or the deterministic rules).
/// </summary>
public static class OllMemOnnxServiceCollectionExtensions
{
    public static IServiceCollection AddOllMemOnnxEmbeddings(
        this IServiceCollection services, Action<OnnxEmbeddingOptions>? configure = null)
    {
        var options = new OnnxEmbeddingOptions();
        configure?.Invoke(options);
        if (options.ModelPath is null)
            return services;

        services.TryAddSingleton(options);

        // A model folder that isn't there yet leaves the choice to the backends
        // registered after this one, as though ONNX weren't configured.
        if (!File.Exists(options.ModelPath) || !File.Exists(options.VocabPath))
        {
            services.TryAddSingleton(new OnnxEmbeddingStatus(false,
                $"model files missing in {OnnxEmbeddingOptions.ExpandHome(options.ModelDirectory!)} " +
                "(run `ollmem-mcp models pull`)"));
            return services;
        }

        services.TryAddSingleton<OnnxEmbeddingStatus>(sp =>
        {
            // Resolving the embedder is what loads the model.
            sp.GetRequiredService<IEmbeddingService>();
            return sp.GetRequiredService<OnnxLoadOutcome>().Status;
        });
        services.TryAddSingleton<OnnxLoadOutcome>(sp => Load(sp, options));
        services.TryAddSingleton<IEmbeddingService>(sp => sp.GetRequiredService<OnnxLoadOutcome>().Embeddings);
        return services;
    }

    // Picked once per process, like the Ollama backend: vectors from two models
    // must never mix, so a model that won't load falls back to the hashing
    // embedder for the whole run, and ollmem_health says so.
    private static OnnxLoadOutcome Load(IServiceProvider sp, OnnxEmbeddingOptions options)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("OllMem.Models.Onnx");
        try
        {
            var service = new OnnxEmbeddingService(options);
            logger?.LogInformation(
                "Embeddings run in-process on ONNX model {Model} ({Dimensions} dimensions).",
                options.ModelPath, service.Dimensions);
            return new OnnxLoadOutcome(service, new OnnxEmbeddingStatus(true, null));
        }
        catch (Exception ex)
        {
            logger?.LogError(ex,
                "Could not load the ONNX embedding model {Model}; falling back to the offline hashing embedder.",
                options.ModelPath);
            var dims = sp.GetService<OllMemOptions>()?.EmbeddingDimensions ?? 256;
            return new OnnxLoadOutcome(new HashingEmbeddingService(dims), new OnnxEmbeddingStatus(false, ex.Message));
        }
    }

    internal sealed record OnnxLoadOutcome(IEmbeddingService Embeddings, OnnxEmbeddingStatus Status);
}

/// <summary>Whether the configured ONNX model is the one in use, and if not, why.</summary>
public sealed record OnnxEmbeddingStatus(bool Loaded, string? Problem);
