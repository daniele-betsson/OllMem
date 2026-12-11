using Microsoft.Extensions.DependencyInjection;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;
using OllMem.Core.Engine;
using OllMem.Core.Extraction;
using OllMem.Core.Reconciliation;
using OllMem.Core.Retrieval;
using OllMem.Core.Security;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

/// <summary>
/// Thresholds that follow the embedding model's similarity scale, and the
/// numbers guard that keeps a changed number from being merged as a repeat.
/// </summary>
public sealed class CalibrationTests
{
    /// <summary>Hashing vectors, plus whatever calibration a test gives it.</summary>
    private sealed class CalibratedEmbedder(EmbeddingCalibration? calibration, int dimensions = 64) : IEmbeddingService
    {
        private readonly HashingEmbeddingService _inner = new(dimensions);
        public int Dimensions => _inner.Dimensions;
        public EmbeddingCalibration? Calibration => calibration;
        public ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default) => _inner.EmbedAsync(text, ct);
    }

    /// <summary>Every statement embeds to the same vector: cosine 1 between any two.</summary>
    private sealed class OneVectorEmbedder(EmbeddingCalibration? calibration = null) : IEmbeddingService
    {
        public int Dimensions => 4;
        public EmbeddingCalibration? Calibration => calibration;
        public ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default) =>
            ValueTask.FromResult(new[] { 1f, 0f, 0f, 0f });
    }

    private static OllMemMemoryEngine Engine(IEmbeddingService embeddings, RecallOptions? recall = null) => new(
        embeddings, new InMemoryVectorStore(), new InMemoryGraphStore(), new InMemoryBlobStore(),
        AesGcmPayloadCipher.CreateEphemeral(), new SoftDecayScorer(), new RuleBasedFactExtractor(),
        new HashChainedAuditLog(), new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        recall: recall);

    // ---- The numbers guard ---------------------------------------------------

    [Theory]
    [InlineData("Production runs Kubernetes 1.29", "Production runs Kubernetes 1.31", true)]
    [InlineData("The API listens on port 5021", "The API listens on port 5022.", true)]
    [InlineData("CI enforces 80% coverage", "CI enforces 90% coverage", true)]
    [InlineData("Deploys go to eu-west-1", "Deploys go to eu-west-2", true)]
    [InlineData("The orders service uses PostgreSQL 16", "Orders service database is PostgreSQL 16.", false)]
    [InlineData("User lives in Porto", "The user lives in Porto", false)]
    public void Changed_numbers_are_detected(string a, string b, bool differ) =>
        Assert.Equal(differ, FactNumbers.Differ(a, b));

    [Fact]
    public async Task The_threshold_reconciler_never_merges_a_changed_number()
    {
        var reconciler = new ThresholdFactReconciler(new ReconciliationOptions { DuplicateSimilarity = 0.9 });
        var old = new MemoryNode
        {
            Id = Guid.NewGuid(),
            Namespace = EngineFactory.UserNamespace(),
            Statement = "Production runs Kubernetes 1.29",
            Edge = GraphEdge.Create("user", "note", "Production runs Kubernetes 1.29"),
            Embedding = [1f],
        };

        var verdict = await reconciler.ReconcileAsync(
            "Production runs Kubernetes 1.31",
            GraphEdge.Create("user", "note", "Production runs Kubernetes 1.31"),
            [(old, 0.97)]);

        Assert.Equal(ReconcileKind.Unrelated, verdict.Kind);
    }

    [Fact]
    public async Task Remembering_a_changed_number_keeps_both_facts_even_at_cosine_1()
    {
        var engine = Engine(new OneVectorEmbedder());
        var ns = EngineFactory.UserNamespace();
        var first = await engine.RememberAsync(ns, "Production runs Kubernetes 1.29");
        var second = await engine.RememberAsync(ns, "Production runs Kubernetes 1.31");

        Assert.NotEqual(first.Node.Id, second.Node.Id);
        Assert.Equal(RememberOutcome.Created, second.Outcome);

        // The same words again is still a repeat.
        var again = await engine.RememberAsync(ns, "Production runs Kubernetes 1.31");
        Assert.Equal(second.Node.Id, again.Node.Id);
    }

    [Fact]
    public async Task Maintenance_never_archives_a_changed_number_as_a_duplicate()
    {
        var engine = Engine(new OneVectorEmbedder());
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "Production runs Kubernetes 1.29");
        await engine.RememberAsync(ns, "Production runs Kubernetes 1.31");

        Assert.Empty(await engine.FindDuplicatesAsync(ns, threshold: 0.5));
    }

    // ---- Calibration ---------------------------------------------------------

    [Fact]
    public void Weak_matches_use_the_models_floor_unless_one_is_configured()
    {
        var calibrated = new CalibratedEmbedder(new EmbeddingCalibration(0.66, 0.95));
        Assert.Equal(0.66, Engine(calibrated).EffectiveWeakSimilarity);
        Assert.Equal(0.4, Engine(calibrated, new RecallOptions { WeakSimilarity = 0.4 }).EffectiveWeakSimilarity);
        Assert.Equal(0, Engine(new CalibratedEmbedder(null)).EffectiveWeakSimilarity);
    }

    [Fact]
    public async Task A_result_below_the_calibrated_floor_is_weak()
    {
        // Hashing similarities sit well below 0.99, so every non-lexical hit is weak.
        var engine = Engine(new CalibratedEmbedder(new EmbeddingCalibration(0.99, 0.99)));
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "The office coffee is an oat flat white");

        var results = await engine.RecallAsync(ns, "what drink should I order for the team");

        Assert.NotEmpty(results);
        Assert.All(results.Where(r => !r.LexicalMatch), r => Assert.True(r.WeakMatch));
    }

    [Fact]
    public async Task Maintenance_raises_a_looser_duplicate_threshold_to_the_models_floor()
    {
        // Two different statements about the user: hashing scores them well
        // below a duplicate, so remember keeps both.
        async Task<IReadOnlyList<DuplicateCluster>> ClustersAsync(EmbeddingCalibration? calibration)
        {
            var engine = Engine(new CalibratedEmbedder(calibration));
            var ns = EngineFactory.UserNamespace();
            await engine.RememberAsync(ns, "User lives in Porto near the river");
            await engine.RememberAsync(ns, "User lives in Porto and walks to work");
            return await engine.FindDuplicatesAsync(ns, threshold: 0.05);
        }

        Assert.Single(await ClustersAsync(null));                                   // the loose threshold stands
        Assert.Empty(await ClustersAsync(new EmbeddingCalibration(0.5, 0.999)));    // the model's floor wins
    }

    [Fact]
    public void The_registered_reconciliation_options_take_the_models_duplicate_floor()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingService>(new CalibratedEmbedder(new EmbeddingCalibration(0.66, 0.95)));
        services.AddOllMemMemory();
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<ReconciliationOptions>();
        Assert.Equal(0.95, options.DuplicateSimilarity);
        Assert.Equal(0.75, options.CandidateSimilarity);

        var plain = new ServiceCollection();
        plain.AddOllMemMemory(o => o.Reconciliation = new ReconciliationOptions { DuplicateSimilarity = 0.97 });
        using var plainSp = plain.BuildServiceProvider();
        Assert.Equal(0.97, plainSp.GetRequiredService<ReconciliationOptions>().DuplicateSimilarity);
    }
}
