using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OllMem.Core;
using OllMem.Core.Abstractions;

namespace OllMem.Models.LlamaCpp;

/// <summary>
/// Registers the in-process chat model (llama.cpp). Call it <b>before</b>
/// <c>AddOllMemOllamaModels()</c>: the first <see cref="IChatModel"/> registered
/// wins, so with a model configured here fact extraction, contradiction checks
/// and consolidation run in-process, while embeddings are left to whatever
/// embedding backend is registered.
/// </summary>
public static class OllMemLlamaCppServiceCollectionExtensions
{
    public static IServiceCollection AddOllMemLlamaCppChat(
        this IServiceCollection services, Action<LlamaCppChatOptions>? configure = null)
    {
        var options = new LlamaCppChatOptions();
        configure?.Invoke(options);
        if (!options.Enabled)
            return services;

        services.TryAddSingleton(options);
        services.TryAddSingleton(sp => new LlamaCppChatModel(
            options, sp.GetService<ILoggerFactory>()?.CreateLogger<LlamaCppChatModel>()));

        // A model that isn't there leaves chat to the backends registered
        // after this one (Ollama), as though none were configured here.
        var path = OllamaModelLocator.Resolve(options.Model!);
        if (path is null || !File.Exists(path))
        {
            services.TryAddSingleton(new LlamaCppChatStatus(false,
                $"model not found: {options.Model}" + (path is null ? "" : $" ({path})")));
            return services;
        }

        services.TryAddSingleton(new LlamaCppChatStatus(true, null));
        services.TryAddSingleton<IChatModel>(sp => sp.GetRequiredService<LlamaCppChatModel>());
        services.AddOllMemChatModelFeatures(
            options.UseChatExtraction, options.UseChatReconciliation, options.UseChatConsolidation);
        return services;
    }
}

/// <summary>Whether the configured in-process chat model was found, and if not, why.</summary>
public sealed record LlamaCppChatStatus(bool Found, string? Problem);
