using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Api;

/// <summary>Settings for the background maintenance pass, bound from <c>OllMem:Maintenance</c>.</summary>
public sealed class MaintenanceServiceOptions
{
    /// <summary>Run the pass in the background. On by default; every change it makes is reversible.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Hours between passes.</summary>
    public double IntervalHours { get; set; } = 24;

    /// <summary>Minutes to wait after start-up before the first pass, so it never slows a restart.</summary>
    public double InitialDelayMinutes { get; set; } = 10;

    /// <summary>Archive near-duplicates.</summary>
    public bool Dedupe { get; set; } = true;

    /// <summary>Stored-vector cosine at or above which two memories about one subject are duplicates.</summary>
    public double DuplicateSimilarity { get; set; } = 0.92;

    /// <summary>Recheck older pairs with the reconciler, holding contradictions as pending conflicts.</summary>
    public bool Reconcile { get; set; } = true;

    /// <summary>Cap on reconciler calls (model round-trips) per pass.</summary>
    public int MaxReconcileCalls { get; set; } = 200;
}

/// <summary>
/// Runs <see cref="IMemoryEngine.RunMaintenanceAsync"/> over the whole store on
/// a timer (roadmap 3.3). It lives in the API only: the long-running server.
/// The stdio MCP server starts once per agent session, so a timer there would
/// run once per open session; agents call <c>ollmem_maintain</c> instead.
/// </summary>
public sealed class MaintenanceService(
    IMemoryEngine engine,
    MaintenanceServiceOptions options,
    ILogger<MaintenanceService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled || options.IntervalHours <= 0)
        {
            logger.LogInformation("Background maintenance is off.");
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromMinutes(Math.Max(0, options.InitialDelayMinutes)), _clock, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(options.IntervalHours), _clock);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>One pass. A failure is logged and the next tick tries again.</summary>
    public async Task<MaintenanceReport?> RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var report = await engine.RunMaintenanceAsync(owner: null, new MaintenanceOptions
            {
                Dedupe = options.Dedupe,
                DuplicateSimilarity = options.DuplicateSimilarity,
                Reconcile = options.Reconcile,
                MaxReconcileCalls = options.MaxReconcileCalls,
            }, ct);

            logger.LogInformation(
                "Maintenance over {Namespaces} namespaces: {Archived} duplicates archived, {Expired} ended facts retired, " +
                "{Conflicts} conflicts held for review ({Calls} reconciler calls{More}), {Stale} stale.",
                report.Namespaces, report.Archived, report.Expired.Count, report.Conflicts.Count, report.ReconcilerCalls,
                report.ReconcileComplete ? "" : ", more next pass", report.StaleCount);
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Maintenance pass failed; the next one will try again.");
            return null;
        }
    }
}
