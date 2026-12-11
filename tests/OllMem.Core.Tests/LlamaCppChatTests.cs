using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OllMem.Core.Abstractions;
using OllMem.Core.Extraction;
using OllMem.Models.LlamaCpp;
using OllMem.Models.Ollama;

namespace OllMem.Core.Tests;

/// <summary>
/// The in-process chat model (llama.cpp): finding a model Ollama has pulled,
/// registration ahead of Ollama, and falling back to the rules when the model
/// is missing or won't load. The one test that needs a real model runs only
/// where Ollama's llama3.2 has been pulled.
/// </summary>
public sealed class LlamaCppChatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ollmem-llamacpp-" + Guid.NewGuid().ToString("N"));

    public LlamaCppChatTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Lay out an Ollama model folder holding one model, as Ollama does.</summary>
    private string FakeOllamaModel(string repository, string tag, string digestHex)
    {
        var manifestDir = Path.Combine([_dir, "manifests", "registry.ollama.ai", .. repository.Split('/')]);
        Directory.CreateDirectory(manifestDir);
        File.WriteAllText(Path.Combine(manifestDir, tag), JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            layers = new object[]
            {
                new { mediaType = "application/vnd.ollama.image.template", digest = "sha256:aaaa", size = 10 },
                new { mediaType = "application/vnd.ollama.image.model", digest = "sha256:" + digestHex, size = 4 },
            },
        }));
        Directory.CreateDirectory(Path.Combine(_dir, "blobs"));
        var blob = Path.Combine(_dir, "blobs", "sha256-" + digestHex);
        File.WriteAllText(blob, "GGUF");
        return blob;
    }

    // ---- Finding the model ---------------------------------------------------

    [Fact]
    public void An_ollama_model_resolves_to_its_blob()
    {
        var latest = FakeOllamaModel("library/llama3.2", "latest", "abc123");
        var tagged = FakeOllamaModel("library/qwen2.5", "3b", "def456");
        var namespaced = FakeOllamaModel("someone/model", "latest", "fed789");

        Assert.Equal(latest, OllamaModelLocator.Resolve("ollama:llama3.2", _dir));
        Assert.Equal(latest, OllamaModelLocator.Resolve("ollama:llama3.2:latest", _dir));
        Assert.Equal(tagged, OllamaModelLocator.Resolve("ollama:qwen2.5:3b", _dir));
        Assert.Equal(namespaced, OllamaModelLocator.Resolve("ollama:someone/model", _dir));
    }

    [Fact]
    public void A_model_ollama_hasnt_pulled_resolves_to_nothing()
    {
        FakeOllamaModel("library/llama3.2", "latest", "abc123");
        Assert.Null(OllamaModelLocator.Resolve("ollama:mistral", _dir));
        Assert.Null(OllamaModelLocator.Resolve("ollama:llama3.2:70b", _dir));
        Assert.Null(OllamaModelLocator.Resolve("ollama:", _dir));

        File.Delete(Path.Combine(_dir, "blobs", "sha256-abc123"));
        Assert.Null(OllamaModelLocator.Resolve("ollama:llama3.2", _dir));
    }

    [Fact]
    public void A_path_is_taken_as_given_with_a_tilde_for_home()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal("/models/x.gguf", OllamaModelLocator.Resolve("/models/x.gguf"));
        Assert.Equal(Path.Combine(home, "models/x.gguf"), OllamaModelLocator.Resolve("~/models/x.gguf"));
    }

    // ---- Registration --------------------------------------------------------

    [Fact]
    public void Without_a_model_the_backend_stays_off()
    {
        var services = new ServiceCollection();
        services.AddOllMemLlamaCppChat(_ => { });
        services.AddOllMemMemory();
        using var sp = services.BuildServiceProvider();

        Assert.Null(sp.GetService<IChatModel>());
        Assert.IsType<RuleBasedFactExtractor>(sp.GetRequiredService<IFactExtractor>());
    }

    [Fact]
    public void A_missing_model_leaves_chat_to_ollama()
    {
        var services = new ServiceCollection();
        services.AddOllMemLlamaCppChat(o => o.Model = Path.Combine(_dir, "absent.gguf"));
        services.AddOllMemOllamaModels(o => o.Endpoint = "http://127.0.0.1:1");
        services.AddOllMemMemory();
        using var sp = services.BuildServiceProvider();

        Assert.IsType<OllamaClient>(sp.GetRequiredService<IChatModel>());
        var status = sp.GetRequiredService<LlamaCppChatStatus>();
        Assert.False(status.Found);
        Assert.Contains("absent.gguf", status.Problem);
    }

    [Fact]
    public void A_model_that_is_there_wins_over_ollama_for_chat_only()
    {
        var model = Path.Combine(_dir, "model.gguf");
        File.WriteAllText(model, "GGUF");
        var services = new ServiceCollection();
        services.AddOllMemLlamaCppChat(o => o.Model = model);
        services.AddOllMemOllamaModels(o => o.Endpoint = "http://127.0.0.1:1");
        services.AddOllMemMemory();
        using var sp = services.BuildServiceProvider();

        var chat = Assert.IsType<LlamaCppChatModel>(sp.GetRequiredService<IChatModel>());
        Assert.True(chat.IsAvailable);
        Assert.False(chat.IsLoaded);   // nothing is loaded until the first question
        Assert.IsType<ChatFactExtractor>(sp.GetRequiredService<IFactExtractor>());
        Assert.True(sp.GetRequiredService<LlamaCppChatStatus>().Found);
    }

    [Fact]
    public async Task A_model_that_wont_load_falls_back_to_the_rules_and_stays_off()
    {
        var model = Path.Combine(_dir, "broken.gguf");
        File.WriteAllText(model, "this is not a gguf model");
        using var chat = new LlamaCppChatModel(new LlamaCppChatOptions { Model = model, GpuLayerCount = 0 });
        var extractor = new ChatFactExtractor(chat, new RuleBasedFactExtractor());

        var facts = await extractor.ExtractAsync("User: I live in Porto.");

        Assert.NotEmpty(facts);              // the rules answered
        Assert.False(chat.IsAvailable);      // and the model isn't tried again
        Assert.False(string.IsNullOrEmpty(chat.Problem));
    }

    [Fact]
    public void The_chat_catalog_pins_its_default_by_hash()
    {
        var model = LlamaCppModelCatalog.Variants[LlamaCppModelCatalog.DefaultVariant];
        Assert.Matches("^[0-9a-f]{40}$", model.Revision);
        var file = Assert.Single(model.Files);
        Assert.EndsWith(".gguf", file.LocalName);
        Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
    }

    // ---- The real model, where Ollama has pulled it --------------------------

    [Fact]
    public async Task The_real_model_answers_in_valid_json()
    {
        var spec = Environment.GetEnvironmentVariable("OLLMEM_LLAMACPP_TEST_MODEL") ?? "ollama:llama3.2";
        if (OllamaModelLocator.Resolve(spec) is not { } path || !File.Exists(path))
            return;

        using var chat = new LlamaCppChatModel(new LlamaCppChatOptions { Model = spec, MaxTokens = 256 });
        var extractor = new ChatFactExtractor(chat, new RuleBasedFactExtractor());

        var reply = await chat.ChatAsync(
            "Reply with JSON only: {\"answer\": <the capital city>}", "What is the capital of Portugal?", jsonMode: true);
        using var doc = JsonDocument.Parse(reply);
        Assert.Contains("Lisbon", doc.RootElement.GetProperty("answer").GetString());
        Assert.True(chat.IsLoaded);

        var facts = await extractor.ExtractAsync("User: I prefer bun over npm for my JavaScript projects.");
        Assert.Contains(facts, f => f.Statement.Contains("bun", StringComparison.OrdinalIgnoreCase));
    }
}
