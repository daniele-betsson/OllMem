using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;
using OllMem.Core.Engine;
using OllMem.Core.Extraction;
using OllMem.Core.Retrieval;
using OllMem.Core.Security;
using OllMem.Core.Storage;
using OllMem.Core.Models;
using OllMem.Models.Onnx;

namespace OllMem.Core.Tests;

/// <summary>
/// The in-process ONNX embedding backend and the model-switch support around
/// it: query vs document embedding, in-place re-embedding, the fallbacks when
/// the model is missing or broken, and the verified model download. All of it
/// runs offline; the one test that needs the real model runs only where it has
/// been pulled.
/// </summary>
public sealed class OnnxEmbeddingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ollmem-onnx-" + Guid.NewGuid().ToString("N"));

    public OnnxEmbeddingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // ---- Query vs document embedding ---------------------------------------

    /// <summary>
    /// Hashing vectors, but at a dimension that can change mid-test (a model
    /// switch), and it remembers which texts were embedded as queries.
    /// </summary>
    private sealed class SwitchableEmbedder : IEmbeddingService
    {
        private HashingEmbeddingService _inner = new(16);

        public List<string> Queries { get; } = [];
        public List<string> Documents { get; } = [];

        public int Dimensions => _inner.Dimensions;

        public void SwitchTo(int dimensions) => _inner = new HashingEmbeddingService(dimensions);

        public ValueTask<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            Documents.Add(text);
            return _inner.EmbedAsync(text, ct);
        }

        public ValueTask<float[]> EmbedQueryAsync(string query, CancellationToken ct = default)
        {
            Queries.Add(query);
            return _inner.EmbedAsync(query, ct);
        }
    }

    private static (OllMemMemoryEngine Engine, IVectorStore Store) NewEngine(IEmbeddingService embedder)
    {
        var store = new InMemoryVectorStore();
        var engine = new OllMemMemoryEngine(
            embedder, store, new InMemoryGraphStore(), new InMemoryBlobStore(),
            AesGcmPayloadCipher.CreateEphemeral(), new SoftDecayScorer(), new RuleBasedFactExtractor(),
            new HashChainedAuditLog(), new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        return (engine, store);
    }

    [Fact]
    public async Task Recall_embeds_the_query_as_a_query_and_statements_as_documents()
    {
        var embedder = new SwitchableEmbedder();
        var (engine, _) = NewEngine(embedder);
        var ns = EngineFactory.UserNamespace();

        await engine.RememberAsync(ns, "The user prefers bun over npm");
        await engine.RecallAsync(ns, "which package manager");

        Assert.Equal(["which package manager"], embedder.Queries);
        Assert.Contains("The user prefers bun over npm", embedder.Documents);
        Assert.DoesNotContain("which package manager", embedder.Documents);
    }

    [Fact]
    public async Task An_embedder_without_a_query_mode_embeds_queries_like_statements()
    {
        IEmbeddingService hashing = new HashingEmbeddingService(32);
        Assert.Equal(await hashing.EmbedAsync("same text"), await hashing.EmbedQueryAsync("same text"));
    }

    // ---- Re-embedding in place ---------------------------------------------

    [Fact]
    public async Task Reembed_moves_memories_from_another_model_into_the_current_vector_space()
    {
        var embedder = new SwitchableEmbedder();
        var (engine, store) = NewEngine(embedder);
        var ns = EngineFactory.UserNamespace();
        await engine.RememberAsync(ns, "The deploy pipeline runs on GitHub Actions");
        await engine.RememberAsync(ns, "The database is SQLite");
        var forgotten = await engine.RememberAsync(ns, "A secret that was erased");
        await engine.ForgetAsync(ns.Owner, forgotten.Node.Id);

        embedder.SwitchTo(24);

        // Another model's vectors are skipped by recall until they are embedded again.
        Assert.DoesNotContain(await engine.RecallAsync(ns, "deploy pipeline"),
            r => r.Node.Statement.Contains("GitHub Actions"));

        var dry = await engine.ReembedAsync(dryRun: true);
        Assert.True(dry.DryRun);
        Assert.Equal(2, dry.Scanned);
        Assert.Equal(2, dry.Reembedded);
        Assert.Equal(24, dry.Dimensions);
        Assert.Equal(2, dry.DimensionsBefore[16]);
        Assert.All(await store.ListAllActiveAsync(), n => Assert.Equal(16, n.Embedding.Length));

        var result = await engine.ReembedAsync();
        Assert.Equal(2, result.Reembedded);
        Assert.Equal(0, result.Kept);
        Assert.All(await store.ListAllActiveAsync(), n => Assert.Equal(24, n.Embedding.Length));
        Assert.Contains(await engine.RecallAsync(ns, "deploy pipeline"),
            r => r.Node.Statement.Contains("GitHub Actions"));

        // The tombstone has no statement and stays a tombstone.
        var tombstone = await store.GetAsync(forgotten.Node.Id);
        Assert.Equal(MemoryStatus.Forgotten, tombstone!.Status);
        Assert.Empty(tombstone.Embedding);

        // Nothing left to do, unless every memory is asked for.
        var again = await engine.ReembedAsync();
        Assert.Equal(0, again.Reembedded);
        Assert.Equal(2, again.Kept);
        Assert.Equal(2, (await engine.ReembedAsync(all: true)).Reembedded);
    }

    [Fact]
    public async Task Reembed_includes_history_and_changes_nothing_but_the_vector()
    {
        var embedder = new SwitchableEmbedder();
        var (engine, store) = NewEngine(embedder);
        var ns = EngineFactory.UserNamespace();
        var old = await engine.RememberAsync(ns, "User lives in Lisbon", new GraphEdge("user", "lives in", "Lisbon"));
        await engine.RememberAsync(ns, "User lives in Porto", new GraphEdge("user", "lives in", "Porto"));
        var before = (await store.GetAsync(old.Node.Id))!;
        Assert.Equal(MemoryStatus.Superseded, before.Status);

        embedder.SwitchTo(40);
        await engine.ReembedAsync();

        var after = (await store.GetAsync(old.Node.Id))!;
        Assert.Equal(40, after.Embedding.Length);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.SupersededBy, after.SupersededBy);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.AccessCount, after.AccessCount);
        Assert.Equal(before.Statement, after.Statement);
    }

    [Fact]
    public void WithEmbedding_copies_every_other_property()
    {
        var node = new MemoryNode
        {
            Id = Guid.NewGuid(),
            Namespace = EngineFactory.UserNamespace(),
            Statement = "s",
            Edge = new GraphEdge("a", "b", "c"),
            Embedding = [1f],
            BlobRef = "blob",
            CreatedAt = DateTimeOffset.UnixEpoch,
            LastAccessedAt = DateTimeOffset.UnixEpoch.AddDays(1),
            AccessCount = 3,
            Status = MemoryStatus.Superseded,
            SupersededBy = Guid.NewGuid(),
            RetiredAt = DateTimeOffset.UnixEpoch.AddDays(2),
            Project = "p",
            Tags = ["t"],
            Provenance = MemoryProvenance.Extracted,
            Trust = MemoryTrust.Candidate,
            ReinstateHints = ["h"],
            StatusReason = "r",
            UpdatedAt = DateTimeOffset.UnixEpoch.AddDays(3),
            Outcome = ExperienceOutcome.Abandoned,
            Effort = 4,
            Lesson = "l",
            Conflict = new ConflictRecord(Guid.NewGuid(), 0.9, ConflictState.Pending, "why", DateTimeOffset.UnixEpoch),
            TrueFrom = DateTimeOffset.UnixEpoch.AddDays(4),
            TrueUntil = DateTimeOffset.UnixEpoch.AddDays(5),
        };

        var copy = node.WithEmbedding([2f]);

        Assert.Equal([2f], copy.Embedding);
        foreach (var property in typeof(MemoryNode).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.Name == nameof(MemoryNode.Embedding))
                continue;
            Assert.True(Equals(property.GetValue(node), property.GetValue(copy)),
                $"WithEmbedding dropped {property.Name}");
        }
    }

    // ---- Registration and fallbacks ----------------------------------------

    private static IServiceProvider Build(Action<OnnxEmbeddingOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddOllMemOnnxEmbeddings(configure);
        services.AddOllMemMemory();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Without_a_model_directory_the_backend_stays_off()
    {
        var sp = Build(_ => { });
        Assert.IsType<HashingEmbeddingService>(sp.GetRequiredService<IEmbeddingService>());
        Assert.Null(sp.GetService<OnnxEmbeddingOptions>());
    }

    [Fact]
    public void Missing_model_files_leave_embeddings_to_the_next_backend()
    {
        var sp = Build(o => o.ModelDirectory = _dir);

        Assert.IsType<HashingEmbeddingService>(sp.GetRequiredService<IEmbeddingService>());
        var status = sp.GetRequiredService<OnnxEmbeddingStatus>();
        Assert.False(status.Loaded);
        Assert.Contains("models pull", status.Problem);
    }

    [Fact]
    public void A_model_that_wont_load_falls_back_to_hashing_and_says_why()
    {
        File.WriteAllText(Path.Combine(_dir, "model_int8.onnx"), "not an onnx model");
        File.WriteAllText(Path.Combine(_dir, "vocab.txt"), "[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nhello\n");
        var sp = Build(o => o.ModelDirectory = _dir);

        Assert.IsType<HashingEmbeddingService>(sp.GetRequiredService<IEmbeddingService>());
        var status = sp.GetRequiredService<OnnxEmbeddingStatus>();
        Assert.False(status.Loaded);
        Assert.False(string.IsNullOrEmpty(status.Problem));
    }

    [Fact]
    public void An_empty_model_file_name_picks_whichever_variant_was_pulled()
    {
        var options = new OnnxEmbeddingOptions { ModelDirectory = _dir };
        Assert.Equal(Path.Combine(_dir, "model_int8.onnx"), options.ModelPath);

        File.WriteAllText(Path.Combine(_dir, "model.onnx"), "");
        Assert.Equal(Path.Combine(_dir, "model.onnx"), options.ModelPath);

        File.WriteAllText(Path.Combine(_dir, "model_int8.onnx"), "");
        Assert.Equal(Path.Combine(_dir, "model_int8.onnx"), options.ModelPath);

        options.ModelFile = "custom.onnx";
        Assert.Equal(Path.Combine(_dir, "custom.onnx"), options.ModelPath);
    }

    [Fact]
    public void A_leading_tilde_means_the_home_folder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, "models"), OnnxEmbeddingOptions.ExpandHome("~/models"));
        Assert.Equal("/abs/models", OnnxEmbeddingOptions.ExpandHome("/abs/models"));
    }

    // ---- Model download ------------------------------------------------------

    private sealed class FakeHub(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            var hit = files.FirstOrDefault(f => url.EndsWith("/" + f.Key, StringComparison.Ordinal));
            return Task.FromResult(hit.Value is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(hit.Value) });
        }
    }

    private static ModelDownload Variant(byte[] model, string? sha = null) => new(
        "test", "org/model", "abc123",
        [new ModelFile("onnx/model.onnx", "model.onnx", model.Length,
            sha ?? Convert.ToHexStringLower(SHA256.HashData(model)))]);

    [Fact]
    public async Task Pull_downloads_the_pinned_revision_and_verifies_it()
    {
        var model = "model bytes"u8.ToArray();
        var hub = new FakeHub(new() { ["onnx/model.onnx"] = model });
        var downloader = new ModelDownloader(new HttpClient(hub), TextWriter.Null);

        await downloader.PullAsync(Variant(model), _dir, "https://hub.test");

        Assert.Equal(model, await File.ReadAllBytesAsync(Path.Combine(_dir, "model.onnx")));
        Assert.Equal(["https://hub.test/org/model/resolve/abc123/onnx/model.onnx"], hub.Requests);

        // A verified file is kept, not fetched again.
        await downloader.PullAsync(Variant(model), _dir, "https://hub.test");
        Assert.Single(hub.Requests);
    }

    [Fact]
    public async Task Pull_refuses_a_file_whose_hash_does_not_match()
    {
        var model = "tampered"u8.ToArray();
        var hub = new FakeHub(new() { ["onnx/model.onnx"] = model });
        var downloader = new ModelDownloader(new HttpClient(hub), TextWriter.Null);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.PullAsync(Variant(model, sha: new string('0', 64)), _dir, "https://hub.test"));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void The_catalog_pins_every_file_by_hash()
    {
        Assert.Contains("int8", OnnxModelCatalog.Variants.Keys);
        foreach (var file in OnnxModelCatalog.Variants.Values.SelectMany(v => v.Files))
        {
            Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
            Assert.True(file.Size > 0);
        }
    }

    // ---- The real model, where it has been pulled ---------------------------

    /// <summary>
    /// Runs against the real nomic-embed-text model when it is on this machine
    /// (OLLMEM_ONNX_TEST_MODEL_DIR, or the default ~/.ollmem/models folder);
    /// elsewhere it has nothing to check and passes.
    /// </summary>
    [Fact]
    public async Task The_real_model_ranks_by_meaning()
    {
        var dir = Environment.GetEnvironmentVariable("OLLMEM_ONNX_TEST_MODEL_DIR")
            ?? OnnxEmbeddingOptions.ExpandHome("~/.ollmem/models/" + OnnxModelCatalog.DefaultFolder);
        var options = new OnnxEmbeddingOptions { ModelDirectory = dir, MaxTokens = 16 };
        if (!File.Exists(options.ModelPath) || !File.Exists(options.VocabPath))
            return;

        using var service = new OnnxEmbeddingService(options);
        Assert.Equal(768, service.Dimensions);

        var ids = service.Tokenize("hello world");
        Assert.Equal(101, ids[0]);   // [CLS]
        Assert.Equal(102, ids[^1]);  // [SEP]
        var cut = service.Tokenize(string.Join(' ', Enumerable.Repeat("memory", 100)));
        Assert.Equal(16, cut.Count);
        Assert.Equal(102, cut[^1]);

        var query = await service.EmbedQueryAsync("which package manager does the user prefer");
        Assert.Equal(1.0, Math.Sqrt(query.Sum(v => (double)v * v)), 3);
        Assert.NotEqual(query, await service.EmbedAsync("which package manager does the user prefer"));

        var bun = await service.EmbedAsync("The user prefers bun over npm for JavaScript projects");
        var office = await service.EmbedAsync("The office is closed on public holidays");
        var relevant = HashingEmbeddingService.CosineSimilarity(query, bun);
        var unrelated = HashingEmbeddingService.CosineSimilarity(query, office);
        Assert.True(relevant > unrelated + 0.05, $"relevant {relevant:F3} vs unrelated {unrelated:F3}");
    }
}
