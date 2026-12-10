using System.Net.Http.Json;
using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Documents;
using OllMem.Core.Domain;

namespace OllMem.Core.Tests;

public class DocumentTests
{
    private const string Guide = """
        # Install guide

        OllMem runs on .NET 10. Install the SDK first.

        ## macOS

        Run ./install.sh from the repository root. It registers a launchd service called com.ollmem.api.

        ## Linux

        Run ./install.sh as well; on Linux it writes a systemd user unit instead.
        """;

    [Fact]
    public async Task A_document_is_stored_as_a_header_and_chunks_under_one_subject()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();

        var result = await engine.RememberDocumentAsync(
            ns, "Install Guide", Guide, new DocumentOptions(ChunkStrategy.Markdown), new WriteLabels("ollmem"));

        Assert.Equal("doc:install-guide", result.Subject);
        Assert.Equal(3, result.Chunks.Count);
        Assert.All(result.Chunks, c => Assert.Contains(OllMem.Core.Engine.OllMemMemoryEngine.DocumentTag, c.Node.Tags));
        Assert.All(result.Chunks, c => Assert.Equal("ollmem", c.Node.Project));
        Assert.StartsWith("[Install Guide] Install guide > macOS", result.Chunks[1].Node.Statement);

        var edges = await engine.NeighborsAsync(ns, "doc:install-guide");
        Assert.Equal(4, edges.Count);
        Assert.Contains(edges, e => e.Predicate == "chunk_0003");

        var hit = (await engine.RecallAsync(ns, "systemd user unit on Linux", topK: 1)).Single();
        Assert.Contains("systemd", hit.Node.Statement);
    }

    [Fact]
    public async Task Similar_chunks_are_never_merged_into_one_another()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var text = string.Join("\n\n", Enumerable.Range(1, 6).Select(i => $"Step {i}: run the deploy script again."));

        var result = await engine.RememberDocumentAsync(ns, "Runbook", text, new DocumentOptions(MaxChunkChars: 200));

        Assert.All(result.Chunks, c => Assert.Equal(RememberOutcome.Created, c.Outcome));
        Assert.Equal(result.Chunks.Count, (await engine.NeighborsAsync(ns, "doc:runbook")).Count - 1);
    }

    [Fact]
    public async Task Ingesting_again_keeps_unchanged_chunks_replaces_changed_ones_and_retires_the_rest()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var options = new DocumentOptions(ChunkStrategy.Markdown);
        var first = await engine.RememberDocumentAsync(ns, "Install Guide", Guide, options);

        var shorter = Guide[..Guide.IndexOf("## Linux", StringComparison.Ordinal)]
            .Replace("launchd service", "LaunchAgent");
        var second = await engine.RememberDocumentAsync(ns, "Install Guide", shorter, options);

        Assert.Equal(RememberOutcome.Refreshed, second.Chunks[0].Outcome);
        Assert.Equal(first.Chunks[0].Node.Id, second.Chunks[0].Node.Id);
        Assert.Equal(RememberOutcome.Superseded, second.Chunks[1].Outcome);
        Assert.Equal(1, second.RetiredChunks);
        Assert.Equal(RememberOutcome.Superseded, second.Header.Outcome);

        var linux = (await engine.GetAsync(ns.Owner, first.Chunks[2].Node.Id))!.Node;
        Assert.Equal(MemoryStatus.Superseded, linux.Status);
        Assert.Equal(3, (await engine.NeighborsAsync(ns, "doc:install-guide")).Count);
        Assert.Contains("2 chunks", second.Header.Node.Statement);
    }

    [Fact]
    public async Task Extraction_runs_over_each_chunk_when_asked()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();

        var result = await engine.RememberDocumentAsync(
            ns, "Notes", "User: I live in Berlin.\n\nUser: I prefer tea.", new DocumentOptions(MaxChunkChars: 200, Extract: true));

        Assert.NotEmpty(result.Extracted);
        Assert.All(result.Extracted, r => Assert.Equal(MemoryTrust.Candidate, r.Node.Trust));
    }

    [Fact]
    public async Task Empty_or_oversized_documents_are_refused()
    {
        var (engine, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();

        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.RememberDocumentAsync(ns, "Empty", "   "));
        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.RememberDocumentAsync(ns, " ", "text"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.RememberDocumentAsync(
            ns, "Huge", new string('a', DocumentOptions.MaxDocumentChars + 1)));
    }

    [Theory]
    [InlineData(ChunkStrategy.Paragraph)]
    [InlineData(ChunkStrategy.Sentence)]
    [InlineData(ChunkStrategy.Markdown)]
    [InlineData(ChunkStrategy.Fixed)]
    public void Every_strategy_keeps_chunks_within_the_limit_and_loses_no_words(ChunkStrategy strategy)
    {
        var words = Enumerable.Range(1, 900).Select(i => $"word{i}").ToList();
        var text = string.Join("\n\n", words.Chunk(37).Select(p => "## Part\n" + string.Join(' ', p) + "."));

        var chunks = DocumentChunker.Chunk(text, new DocumentOptions(strategy, MaxChunkChars: 300, Overlap: 40));

        Assert.All(chunks, c => Assert.True(c.Length <= 300, $"{strategy}: chunk of {c.Length}"));
        var seen = chunks.SelectMany(c => c.Split([' ', '\n', '.'], StringSplitOptions.RemoveEmptyEntries)).ToHashSet();
        Assert.All(words, w => Assert.Contains(w, seen));
    }

    [Fact]
    public void Titles_slug_into_stable_subjects()
    {
        Assert.Equal("doc:café-notes-2026", DocumentChunker.Subject("  Café notes (2026)! "));
        Assert.Equal("doc:untitled", DocumentChunker.Subject("!!!"));
    }
}

public class ApiDocumentTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Documents_endpoint_stores_chunks_and_rejects_unknown_strategies()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var res = await _client.PostAsJsonAsync("/v1/documents", new
        {
            owner, scope = "user", scopeId = "u1", title = "Runbook", text = "First step.\n\nSecond step.", strategy = "sentence",
        });
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("doc:runbook", json.GetProperty("subject").GetString());
        Assert.Equal(1, json.GetProperty("chunks").GetArrayLength());

        var bad = await _client.PostAsJsonAsync("/v1/documents", new
        {
            owner, scope = "user", scopeId = "u1", title = "Runbook", text = "x", strategy = "chapters",
        });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
