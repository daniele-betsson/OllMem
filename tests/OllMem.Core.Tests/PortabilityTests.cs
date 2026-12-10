using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Portability;
using OllMem.Core.Security;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

public class PortabilityTests
{
    private static readonly Ed25519SignatureScheme Scheme = new();

    private static async Task<MemoryBundle> RoundTripAsync(MemoryBundle bundle)
    {
        var (json, _) = BundleFile.Write(bundle, Scheme);
        return BundleFile.Read(json, Scheme).Bundle;
    }

    [Fact]
    public async Task Export_then_import_reproduces_memories_links_and_suppressions()
    {
        var (source, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace("alice");
        await source.RememberAsync(ns, "Alice lives in Lisbon — café owner", GraphEdge.Create("alice", "lives in", "Lisbon"),
            new WriteLabels("travel", ["home"]));
        await source.RememberAsync(ns, "Alice lives in Porto", GraphEdge.Create("alice", "lives in", "Porto"));
        await source.LinkOwnersAsync("alice", "alice-laptop");
        await source.SuppressTopicAsync("alice", "salary");

        var bundle = await RoundTripAsync(await source.ExportAsync(["alice"]));
        Assert.Equal(2, bundle.Memories.Count);

        var (target, _, _) = EngineFactory.Create();
        var result = await target.ImportAsync(bundle);

        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.OwnerLinksAdded);
        Assert.Equal(1, result.SuppressionsAdded);
        var recalled = Assert.Single(await target.RecallAsync(ns, "where does Alice live", topK: 5));
        Assert.Equal("Alice lives in Porto", recalled.Node.Statement);
        var history = await target.HistoryAsync(ns, "alice", "lives in");
        Assert.Equal(2, history.Count);
        Assert.Contains("alice-laptop", await target.GetLinkedOwnersAsync("alice"));

        // Importing the same bundle again changes nothing.
        var again = await target.ImportAsync(bundle);
        Assert.Equal(0, again.Created);
        Assert.Equal(2, again.Unchanged);
        Assert.Equal(0, again.OwnerLinksAdded + again.SuppressionsAdded);
    }

    [Fact]
    public async Task A_forgotten_memory_is_never_resurrected_and_an_erasure_travels()
    {
        var (source, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var keep = (await source.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"))).Node;
        var gone = (await source.RememberAsync(ns, "User's PIN is 1234", GraphEdge.Create("user", "pin", "1234"))).Node;
        var before = await RoundTripAsync(await source.ExportAsync());

        var (target, _, _) = EngineFactory.Create();
        await target.ImportAsync(before);

        // Forgotten on the target: an old bundle must not bring it back.
        await target.ForgetAsync(ns.Owner, gone.Id);
        var replay = await target.ImportAsync(before);
        Assert.Equal(1, replay.SkippedForgotten);
        Assert.Equal(MemoryStatus.Forgotten, (await target.GetAsync(ns.Owner, gone.Id))!.Node.Status);

        // Forgotten on the source: the erasure is applied on the target.
        await source.ForgetAsync(ns.Owner, keep.Id);
        var erase = await target.ImportAsync(await RoundTripAsync(await source.ExportAsync()));
        Assert.Equal(1, erase.Erased);
        var erased = (await target.GetAsync(ns.Owner, keep.Id))!.Node;
        Assert.Equal(MemoryStatus.Forgotten, erased.Status);
        Assert.Equal("", erased.Statement);
    }

    [Fact]
    public async Task Import_never_raises_trust_and_the_later_edit_wins()
    {
        var (source, sourceClock, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var extracted = (await source.ExtractAndStoreAsync(ns, "User: I live in Berlin")).Single().Node;
        Assert.Equal(MemoryTrust.Candidate, extracted.Trust);

        var (target, targetClock, _) = EngineFactory.Create();
        await target.ImportAsync(await RoundTripAsync(await source.ExportAsync()));

        // A person confirms it at the source; the target has not, and keeps it a candidate.
        await source.ConfirmAsync(extracted.Id);
        sourceClock.Advance(TimeSpan.FromHours(1));
        await source.ArchiveAsync(ns.Owner, extracted.Id, "moved away");

        var merge = await target.ImportAsync(await RoundTripAsync(await source.ExportAsync()));

        Assert.Equal(1, merge.Updated);
        var merged = (await target.GetAsync(ns.Owner, extracted.Id))!.Node;
        Assert.Equal(MemoryTrust.Candidate, merged.Trust);
        Assert.Equal(MemoryStatus.Archived, merged.Status);

        // A later edit on the target is not overwritten by an older bundle.
        targetClock.Set(sourceClock.GetUtcNow().AddHours(1));
        await target.ReinstateAsync(ns.Owner, extracted.Id);
        await target.ImportAsync(await RoundTripAsync(await source.ExportAsync()));
        Assert.Equal(MemoryStatus.Active, (await target.GetAsync(ns.Owner, extracted.Id))!.Node.Status);
    }

    [Fact]
    public async Task As_candidates_imports_accepted_memories_as_unconfirmed()
    {
        var (source, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await source.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));

        var (target, _, _) = EngineFactory.Create();
        await target.ImportAsync(await source.ExportAsync(), new ImportOptions(AsCandidates: true));

        var page = await target.ListAsync(ns);
        Assert.Equal(MemoryTrust.Candidate, Assert.Single(page.Items).Trust);
    }

    [Fact]
    public async Task A_relation_held_on_both_sides_is_resolved_to_the_newer_value()
    {
        var (source, sourceClock, _) = EngineFactory.Create();
        var (target, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        var older = (await target.RememberAsync(ns, "User lives in Rome", GraphEdge.Create("user", "lives in", "Rome"))).Node;
        sourceClock.Advance(TimeSpan.FromDays(1));
        var newer = (await source.RememberAsync(ns, "User lives in Oslo", GraphEdge.Create("user", "lives in", "Oslo"))).Node;

        var result = await target.ImportAsync(await source.ExportAsync());

        Assert.Equal(1, result.Superseded);
        Assert.Equal(MemoryStatus.Superseded, (await target.GetAsync(ns.Owner, older.Id))!.Node.Status);
        Assert.Equal(newer.Id, (await target.GetAsync(ns.Owner, older.Id))!.Node.SupersededBy);
        var neighbours = await target.NeighborsAsync(ns, "user", "lives in");
        Assert.Equal("Oslo", Assert.Single(neighbours).Object);
    }

    [Fact]
    public async Task Embeddings_from_another_model_are_embedded_again()
    {
        var (source, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await source.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));
        var bundle = await source.ExportAsync();
        var foreign = bundle with
        {
            Memories = bundle.Memories.Select(m => m with { Embedding = BundleMemory.EncodeEmbedding([1f, 0f, 0f]) }).ToList(),
        };

        var (target, _, _) = EngineFactory.Create();
        var result = await target.ImportAsync(foreign);

        Assert.Equal(1, result.Reembedded);
        Assert.Single(await target.RecallAsync(ns, "jazz", topK: 1));
    }

    [Fact]
    public async Task Restricting_to_an_owner_imports_nothing_else()
    {
        var (source, _, _) = EngineFactory.Create();
        await source.RememberAsync(EngineFactory.UserNamespace("alice"), "Alice likes tea", GraphEdge.Create("alice", "likes", "tea"));
        await source.RememberAsync(EngineFactory.UserNamespace("bob"), "Bob likes coffee", GraphEdge.Create("bob", "likes", "coffee"));
        await source.LinkOwnersAsync("alice", "bob");

        var (target, _, _) = EngineFactory.Create();
        var result = await target.ImportAsync(await source.ExportAsync(), new ImportOptions(RestrictToOwner: "alice"));

        Assert.Equal(1, result.Created);
        Assert.Equal(1, result.SkippedOtherOwners);
        Assert.Equal(0, result.OwnerLinksAdded);
    }

    [Fact]
    public async Task A_dry_run_counts_without_writing()
    {
        var (source, _, _) = EngineFactory.Create();
        var ns = EngineFactory.UserNamespace();
        await source.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));

        var (target, _, audit) = EngineFactory.Create();
        var result = await target.ImportAsync(await source.ExportAsync(), new ImportOptions(DryRun: true));

        Assert.True(result.DryRun);
        Assert.Equal(1, result.Created);
        Assert.Equal(0, (await target.ListAsync(ns)).Total);
        Assert.Empty(await audit.ReadAsync());
    }

    [Fact]
    public async Task A_tampered_or_wrongly_signed_bundle_is_refused()
    {
        var (source, _, _) = EngineFactory.Create();
        await source.RememberAsync(EngineFactory.UserNamespace(), "User likes jazz", GraphEdge.Create("user", "likes", "jazz"));
        var (json, signer) = BundleFile.Write(await source.ExportAsync(), Scheme);

        Assert.Equal(signer, BundleFile.Read(json, Scheme, signer).PublicKeyHex);
        Assert.Throws<InvalidDataException>(() => BundleFile.Read(json.Replace("jazz", "polka"), Scheme));
        var (other, _) = Scheme.GenerateKeyPair();
        Assert.Throws<InvalidDataException>(() => BundleFile.Read(json, Scheme, other));
        Assert.Throws<InvalidDataException>(() => BundleFile.Read("{\"format\":\"something-else\"}", Scheme));
    }

    [Fact]
    public async Task A_bundle_moves_between_sqlite_stores()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ollmem-bundle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var ns = EngineFactory.UserNamespace();
            var (source, _, _) = SqliteEngine(Path.Combine(dir, "a.db"));
            var stored = (await source.RememberAsync(ns, "User likes jazz", GraphEdge.Create("user", "likes", "jazz"))).Node;

            var (target, _, _) = SqliteEngine(Path.Combine(dir, "b.db"));
            await target.ImportAsync(await RoundTripAsync(await source.ExportAsync()));

            var detail = await target.GetAsync(ns.Owner, stored.Id);
            Assert.Equal("User likes jazz", detail!.Node.Statement);
            Assert.NotNull(detail.Node.BlobRef);
            Assert.Single(await target.RecallAsync(ns, "jazz", topK: 1));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static (Engine.OllMemMemoryEngine, TestClock, IAuditLog) SqliteEngine(string path)
    {
        var ctx = OllMem.Storage.Sqlite.SqliteStoreContext.ForFile(path);
        var store = new OllMem.Storage.Sqlite.SqliteHybridStore(ctx);
        return EngineFactory.Create(vectors: store, blobs: new OllMem.Storage.Sqlite.SqliteBlobStore(ctx));
    }
}

public class ApiPortabilityTests(ApiIntegrationTests.OfflineFactory factory)
    : IClassFixture<ApiIntegrationTests.OfflineFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Export_and_import_round_trip_over_http()
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        (await _client.PostAsJsonAsync("/v1/remember", new
        {
            owner, scope = "user", scopeId = "u1", statement = "User likes jazz", subject = "user", predicate = "likes", @object = "jazz",
        })).EnsureSuccessStatusCode();

        var export = await _client.GetAsync($"/v1/export?owner={owner}");
        export.EnsureSuccessStatusCode();
        Assert.Contains("attachment", export.Content.Headers.ContentDisposition?.ToString() ?? export.Headers.ToString());
        var json = await export.Content.ReadAsStringAsync();
        Assert.Contains("ollmem-bundle", json);

        var import = await _client.PostAsync("/v1/import?dryRun=true", new StringContent(json));
        import.EnsureSuccessStatusCode();
        var result = (await import.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
        Assert.Equal(1, result.GetProperty("unchanged").GetInt32());

        var tampered = await _client.PostAsync("/v1/import", new StringContent(json.Replace("jazz", "polka")));
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
    }
}
