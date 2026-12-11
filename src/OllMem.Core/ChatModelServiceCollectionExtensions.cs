using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OllMem.Core.Abstractions;
using OllMem.Core.Consolidation;
using OllMem.Core.Extraction;
using OllMem.Core.Reconciliation;

namespace OllMem.Core;

/// <summary>
/// Registers the features a chat model drives, on whatever <see cref="IChatModel"/>
/// the container holds. Model backends call it after registering their model;
/// registrations use <c>TryAdd*</c>, so the first backend registered wins.
/// </summary>
public static class ChatModelServiceCollectionExtensions
{
    public static IServiceCollection AddOllMemChatModelFeatures(
        this IServiceCollection services,
        bool extraction = true,
        bool reconciliation = true,
        bool consolidation = true)
    {
        // Each feature degrades per call to its deterministic counterpart, so
        // registering them is always safe: a fact the model declines to
        // extract or judge falls back to the rules.
        if (extraction)
        {
            services.TryAddSingleton<IFactExtractor>(sp => new ChatFactExtractor(
                sp.GetRequiredService<IChatModel>(),
                new RuleBasedFactExtractor(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ChatFactExtractor>()));
        }

        if (reconciliation)
        {
            services.TryAddSingleton<IFactReconciler>(sp =>
            {
                var options = sp.GetService<ReconciliationOptions>() ?? new ReconciliationOptions();
                return new ChatFactReconciler(
                    sp.GetRequiredService<IChatModel>(),
                    new ThresholdFactReconciler(options),
                    options,
                    sp.GetService<ILoggerFactory>()?.CreateLogger<ChatFactReconciler>());
            });
        }

        if (consolidation)
        {
            services.TryAddSingleton<IMemoryConsolidator>(sp => new ChatMemoryConsolidator(
                sp.GetRequiredService<IChatModel>(),
                new PassThroughConsolidator(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ChatMemoryConsolidator>()));
        }

        return services;
    }
}
