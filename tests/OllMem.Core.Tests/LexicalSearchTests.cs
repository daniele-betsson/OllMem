using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Engine;
using OllMem.Core.Extraction;
using OllMem.Core.Retrieval;
using OllMem.Core.Security;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

public class LexicalSearchTests
{
    // ---- Tokenizer ----------------------------------------------------------

    [Fact]
    public void Tokenizer_keeps_exact_tokens_whole_and_as_parts()
    {
        var tokens = LexicalTokenizer
            .Tokenize("Upgraded onnxruntime to v1.17.3 in SqliteHybridStore.cs with the nomic-embed-text model.")
            .ToHashSet();

        Assert.Contains("onnxruntime", tokens);
        Assert.Contains("v1.17.3", tokens);
        Assert.Contains("17", tokens);
        Assert.Contains("sqlitehybridstore.cs", tokens);
        Assert.Contains("sqlitehybridstore", tokens);
        Assert.Contains("hybrid", tokens);
        Assert.Contains("nomic-embed-text", tokens);
        Assert.Contains("embed", tokens);
        Assert.Contains("model", tokens);
        Assert.DoesNotContain("the", tokens);
        Assert.DoesNotContain("in", tokens);
        Assert.DoesNotContain("model.", tokens);
    }

    [Fact]
    public void Tokenizer_does_not_glue_sentences_and_folds_plain_plurals()
    {
        var tokens = LexicalTokenizer.Tokenize("Restart the containers. Next, check CS0246 errors - again").ToList();

        Assert.Contains("container", tokens);
        Assert.Contains("next", tokens);
        Assert.Contains("cs0246", tokens);
        Assert.Contains("error", tokens);
        Assert.DoesNotContain(tokens, t => t.Contains('.') || t.Contains('-'));
    }

    // ---- BM25 index ---------------------------------------------------------

    private static MemoryNode Node(string statement) => new()
    {
        Id = Guid.NewGuid(),
        Namespace = EngineFactory.UserNamespace(),
        Statement = statement,
        Edge = GraphEdge.Create("user", "note", statement),
        Embedding = new float[4],
    };

    [Fact]
    public void Only_distinctive_terms_bring_a_memory_in()
    {
        var target = Node("The user saw onnxruntime crash with SIGILL");
        var corpus = Enumerable.Range(0, 9).Select(i => Node($"The user prefers option {i * 7 + 10}")).Append(target).ToList();
        var index = LexicalIndex.Build(corpus);

        // "user" is in every memory: it alone says nothing about which is meant.
        Assert.Empty(index.Match("user", 0.2));

        var match = Assert.Single(index.Match("user onnxruntime", 0.2));
        Assert.Equal(target.Id, match.Key);
        Assert.True(match.Value.Strong);
        Assert.Equal(["user", "onnxruntime"], match.Value.MatchedTerms);
    }

    [Fact]
    public void A_term_no_memory_contains_blocks_a_strong_match_and_lowers_the_score()
    {
        var target = Node("onnxruntime crashed with SIGILL");
        var index = LexicalIndex.Build([target, Node("Coffee every morning"), Node("Lives in Lisbon")]);

        var full = index.Match("onnxruntime SIGILL", 0.2)[target.Id];
        var partial = index.Match("onnxruntime alpine", 0.2)[target.Id];

        Assert.True(full.Strong);
        Assert.False(partial.Strong);
        Assert.True(partial.Score < full.Score);
        Assert.InRange(full.Score, 0.5, 1.0);
    }

    [Fact]
    public void Normalised_score_never_exceeds_one()
    {
        var repeated = Node("onnxruntime onnxruntime onnxruntime onnxruntime");
        var index = LexicalIndex.Build([repeated, Node("Coffee every morning"), Node("Lives in Lisbon")]);

        Assert.Equal(1.0, index.Match("onnxruntime", 0.2)[repeated.Id].Score);
    }

    [Fact]
    public void Options_reject_out_of_range_lexical_settings()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineFactory.Create(recall: new RecallOptions { LexicalMaxBoost = 0.9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineFactory.Create(recall: new RecallOptions { LexicalDistinctiveFraction = 0 }));
    }

    // ---- Recall -------------------------------------------------------------

    private const string Query = "CS0246";
    private const int Dimensions = 48;

    /// <summary>
    /// An embedder that blurs exact tokens the way a real one can: every filler
    /// note sits at cosine 0.30 from the query, and the one memory that
    /// actually contains the error code at a lower cosine.
    /// </summary>
    private sealed class BlurryEmbedder : IEmbeddingService
    {
        private readonly Dictionary<string, float[]> _vectors = new(StringComparer.Ordinal);

        public BlurryEmbedder() => _vectors[Query] = Axis(0, 1.0);

        public int Dimensions => LexicalSearchTests.Dimensions;

        public void Set(string text, int axis, double cosine) => _vectors[text] = Axis(axis, cosine);

        public ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default) =>
            ValueTask.FromResult(_vectors.TryGetValue(text, out var v) ? v : Axis(Dimensions - 1, 0));

        // cosine × the query axis plus the rest on a private axis, so distinct
        // memories are near-orthogonal to each other.
        private static float[] Axis(int axis, double cosine)
        {
            var v = new float[LexicalSearchTests.Dimensions];
            v[0] = (float)cosine;
            if (axis > 0)
                v[axis] = (float)Math.Sqrt(1 - cosine * cosine);
            return v;
        }
    }

    private static (OllMemMemoryEngine Engine, BlurryEmbedder Embedder) NewEngine(RecallOptions? recall = null)
    {
        var embedder = new BlurryEmbedder();
        var engine = new OllMemMemoryEngine(
            embedder, new InMemoryVectorStore(), new InMemoryGraphStore(), new InMemoryBlobStore(),
            AesGcmPayloadCipher.CreateEphemeral(), new SoftDecayScorer(), new RuleBasedFactExtractor(),
            new HashChainedAuditLog(), new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            recall: recall);
        return (engine, embedder);
    }

    private static async Task<Guid> RememberAsync(
        OllMemMemoryEngine engine, BlurryEmbedder embedder, Namespace ns, string statement, int axis, double cosine)
    {
        embedder.Set(statement, axis, cosine);
        var result = await engine.RememberAsync(ns, statement, GraphEdge.Create($"topic {axis}", "note", statement));
        return result.Node.Id;
    }

    private static async Task<Guid> SeedAsync(OllMemMemoryEngine engine, BlurryEmbedder embedder, Namespace ns)
    {
        for (var i = 1; i <= 30; i++)
            await RememberAsync(engine, embedder, ns, $"Filler note {i + 100} about general build configuration", i, 0.30);
        return await RememberAsync(
            engine, embedder, ns, "The build fails with CS0246 when the NuGet.Config feed is missing", 40, 0.25);
    }

    [Fact]
    public async Task An_exact_token_lifts_a_memory_the_embedding_buries()
    {
        var (engine, embedder) = NewEngine();
        var ns = EngineFactory.UserNamespace();
        var target = await SeedAsync(engine, embedder, ns);

        var results = await engine.RecallAsync(ns, Query, topK: 3);

        var top = results[0];
        Assert.Equal(target, top.Node.Id);
        Assert.True(top.LexicalMatch);
        Assert.False(top.WeakMatch);
        Assert.InRange(top.LexicalWeight, 1.3, 1.5);
        Assert.Equal(top.Similarity * top.DecayWeight * top.LexicalWeight, top.FinalScore, 6);

        // The filler shares no token with the query.
        Assert.All(results.Skip(1), r => Assert.Equal(1.0, r.LexicalWeight));
    }

    [Fact]
    public async Task Without_the_lexical_pass_the_buried_memory_is_not_a_candidate()
    {
        var (engine, embedder) = NewEngine(new RecallOptions { LexicalMaxBoost = 1.0 });
        var ns = EngineFactory.UserNamespace();
        var target = await SeedAsync(engine, embedder, ns);

        var results = await engine.RecallAsync(ns, Query, topK: 3);

        Assert.DoesNotContain(results, r => r.Node.Id == target);
    }

    [Fact]
    public async Task A_strong_lexical_match_is_never_flagged_weak()
    {
        var (engine, embedder) = NewEngine();
        var ns = EngineFactory.UserNamespace();
        var target = await SeedAsync(engine, embedder, ns);
        await RememberAsync(engine, embedder, ns, "Compiler errors usually mean a missing package reference", 41, 0.60);

        var results = await engine.RecallAsync(ns, Query, topK: 3);

        // Ranked second behind the closer embedding, and far below 75% of its
        // similarity, but it contains the token the query asked for.
        var hit = Assert.Single(results, r => r.Node.Id == target);
        Assert.Equal(1, results.ToList().IndexOf(hit));
        Assert.True(hit.Similarity < 0.75 * results[0].Similarity);
        Assert.False(hit.WeakMatch);
        Assert.True(results[2].WeakMatch);
    }

    [Fact]
    public async Task A_strong_lexical_match_survives_the_broadened_similarity_cut()
    {
        var (engine, embedder) = NewEngine();
        var user = EngineFactory.UserNamespace();
        var agent = EngineFactory.AgentNamespace();
        await RememberAsync(engine, embedder, user, "Filler note about general build configuration", 1, 0.30);
        var sibling = await RememberAsync(
            engine, embedder, agent, "The build fails with CS0246 when the NuGet.Config feed is missing", 2, 0.10);

        var found = await engine.RecallAsync(user, Query, topK: 5);
        Assert.Contains(found, r => r.Node.Id == sibling && r.LexicalMatch);

        // Not every query term is there, so the low similarity still cuts it.
        embedder.Set("CS0246 octopus", 0, 1.0);
        var cut = await engine.RecallAsync(user, "CS0246 octopus", topK: 5);
        Assert.DoesNotContain(cut, r => r.Node.Id == sibling);
    }

    [Fact]
    public async Task Lexical_recall_respects_label_filters_and_history()
    {
        var (engine, embedder) = NewEngine();
        var ns = EngineFactory.UserNamespace();
        var target = await SeedAsync(engine, embedder, ns);
        var before = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Nothing existed yet at that viewpoint, so nothing can match.
        Assert.Empty(await engine.RecallAsync(ns, Query, topK: 3, asOf: before));

        var asOf = await engine.RecallAsync(ns, Query, topK: 3, asOf: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(target, asOf[0].Node.Id);
        Assert.True(asOf[0].LexicalMatch);

        var filtered = await engine.RecallAsync(ns, Query, topK: 3, filter: new RecallFilter("other-project", null, true));
        Assert.Empty(filtered);
    }
}
