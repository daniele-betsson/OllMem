using OllMem.Models.LlamaCpp;
using OllMem.Models.Onnx;

namespace OllMem.Mcp.Setup;

/// <summary>
/// The model questions (once scripts/model-setup.sh). OllMem uses models for
/// two jobs, each on its own backend: meaning search (ollama, onnx or simple) and
/// fact extraction (ollama, llamacpp or none).
/// </summary>
internal sealed class ModelSetup(SetupConsole ui, SetupOptions opt, IReadOnlyDictionary<string, string> env, string prefix)
{
    public string EmbedBackend { get; private set; } = "";
    public string ChatBackend { get; private set; } = "";
    public bool UseOllama { get; private set; }
    public string OllamaEndpoint { get; private set; } = "";
    public string EmbedModel { get; private set; } = "";
    public string ChatModel { get; private set; } = "";
    public string OnnxVariant { get; private set; } = "int8";
    public string OnnxDir { get; private set; } = "";
    public string LlamaCppModel { get; private set; } = "";
    public bool LlamaCppDownload { get; private set; }

    /// <summary>What an existing ollmem.env ran before (empty on a first install).</summary>
    public string PreviousEmbedBackend { get; private set; } = "";
    public string PreviousChatBackend { get; private set; } = "";

    private string? Env(string key) => env.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

    public async Task ChooseAsync()
    {
        DetectCurrent();

        OllamaEndpoint = opt.OllamaEndpoint ?? Env("OLLMEM_OLLAMA_ENDPOINT") ?? "http://localhost:11434";
        EmbedModel = opt.EmbedModel ?? Env("OLLMEM_OLLAMA_EMBED_MODEL") ?? "nomic-embed-text";
        ChatModel = opt.ChatModel ?? Env("OLLMEM_OLLAMA_CHAT_MODEL") ?? "llama3.2";
        OnnxVariant = opt.OnnxVariant ?? "int8";
        if (OnnxVariant is not ("int8" or "fp32"))
            throw ui.Die("--onnx-variant must be int8 or fp32");
        OnnxDir = Env("OLLMEM_ONNX_MODEL_DIR") ?? Path.Combine(prefix, "models", OnnxModelCatalog.DefaultFolder);
        LlamaCppModel = opt.LlamaCppModel ?? Env("OLLMEM_LLAMACPP_MODEL") ?? "";

        EmbedBackend = opt.Embeddings ?? "";
        ChatBackend = opt.Chat ?? "";
        var preset = opt.Matching ?? "";
        if (preset.Length == 0 && (EmbedBackend.Length > 0 || ChatBackend.Length > 0))
            preset = "custom";

        if (preset.Length == 0)
        {
            // Recommend what will work here: Ollama when its server answers, else the in-process models.
            var reachable = await OllamaReachableAsync(OllamaEndpoint);
            var current = PreviousEmbedBackend.Length > 0
                ? $" (now: search {Label(PreviousEmbedBackend)}, extraction {Label(PreviousChatBackend)})"
                : "";
            var choice = ui.Choose($"How should OllMem understand memories?{current}",
            [
                $"Ollama      — a local Ollama server runs both models ({(reachable ? "reachable" : $"not reachable at {OllamaEndpoint} right now")})",
                "In-process  — models run inside OllMem itself, no server needed (for machines where Ollama can't run)",
                "Custom      — pick the search model and the extraction model separately",
                "Simple      — built-in keyword matching and rules, no models at all",
            ], reachable ? 1 : 2);
            preset = choice switch { 1 => "ollama", 2 => "local", 3 => "custom", _ => "simple" };
        }

        switch (preset)
        {
            case "llm" or "ollama": EmbedBackend = "ollama"; ChatBackend = "ollama"; break;
            case "local" or "in-process": EmbedBackend = "onnx"; ChatBackend = "llamacpp"; break;
            case "simple": EmbedBackend = "simple"; ChatBackend = "none"; break;
            case "custom": break;
            default: throw ui.Die("--matching must be ollama (or llm), local, simple or custom");
        }

        if (EmbedBackend.Length == 0)
        {
            if (ui.NonInteractive)
                throw ui.Die("--matching custom needs --embeddings ollama|onnx|simple");
            var e = ui.Choose("Meaning search (embeddings) — finds 'lives in Berlin' for 'where is home?':",
            [
                "In-process ONNX — nomic-embed-text v1.5 inside OllMem (137 MB download, no server)",
                $"Ollama          — {EmbedModel} on the Ollama server",
                "Simple          — keyword matching only",
            ]);
            EmbedBackend = e switch { 1 => "onnx", 2 => "ollama", _ => "simple" };
        }

        if (ChatBackend.Length == 0)
        {
            if (ui.NonInteractive)
                throw ui.Die("--matching custom needs --chat ollama|llamacpp|none");
            var c = ui.Choose("Fact extraction (chat model) — reads conversations for facts, spots contradictions:",
            [
                "In-process llama.cpp — a GGUF model inside OllMem (Metal on Apple Silicon), no server",
                $"Ollama               — {ChatModel} on the Ollama server",
                "Rules                — built-in rule-based extraction only",
            ]);
            ChatBackend = c switch { 1 => "llamacpp", 2 => "ollama", _ => "none" };
        }

        if (EmbedBackend is not ("ollama" or "onnx" or "simple"))
            throw ui.Die("--embeddings must be ollama, onnx or simple");
        if (ChatBackend is not ("ollama" or "llamacpp" or "none"))
            throw ui.Die("--chat must be ollama, llamacpp or none");

        UseOllama = EmbedBackend == "ollama" || ChatBackend == "ollama";
        if (UseOllama)
        {
            if (opt.OllamaEndpoint is null)
                OllamaEndpoint = ui.Ask("Ollama endpoint", OllamaEndpoint);
            if (EmbedBackend == "ollama" && opt.EmbedModel is null)
                EmbedModel = ui.Ask("Ollama embedding model (meaning-fingerprints, ~270 MB)", EmbedModel);
            if (ChatBackend == "ollama" && opt.ChatModel is null)
                ChatModel = ui.Ask("Ollama chat model (fact extraction, ~2 GB)", ChatModel);
        }

        if (ChatBackend == "llamacpp")
            ChooseLlamaCpp();
    }

    // Which GGUF the in-process chat model runs.
    private void ChooseLlamaCpp()
    {
        var reuse = $"ollama:{ChatModel}";
        var haveOllamaModel = OllamaHas(ChatModel);

        if (LlamaCppModel.Length > 0 && opt.LlamaCppModel is null && !ui.NonInteractive)
        {
            if (!ui.Confirm($"Keep the in-process chat model {LlamaCppModel}?"))
                LlamaCppModel = "";
        }

        if (LlamaCppModel.Length == 0)
        {
            if (ui.NonInteractive)
            {
                LlamaCppModel = haveOllamaModel ? reuse : "download";
            }
            else
            {
                var options = new List<string>();
                if (haveOllamaModel)
                    options.Add($"{reuse} — reuse the model Ollama already downloaded (no download, no Ollama server needed)");
                options.Add($"Download Llama 3.2 3B Instruct (GGUF, 2.0 GB) into {Path.Combine(prefix, "models", LlamaCppModelCatalog.DefaultFolder)}");
                options.Add("A GGUF file you already have");
                var m = ui.Choose("Which model should run in-process for fact extraction?", options);
                if (!haveOllamaModel)
                    m++;
                switch (m)
                {
                    case 1: LlamaCppModel = reuse; break;
                    case 2: LlamaCppModel = "download"; break;
                    default:
                        LlamaCppModel = ui.Ask("Path to the .gguf file (or ollama:<name>[:<tag>])");
                        if (LlamaCppModel.Length == 0)
                            throw ui.Die("no model given");
                        break;
                }
            }
        }

        if (LlamaCppModel == "download")
        {
            LlamaCppDownload = true;
            LlamaCppModel = Path.Combine(prefix, "models", LlamaCppModelCatalog.DefaultFolder,
                LlamaCppModelCatalog.Variants[LlamaCppModelCatalog.DefaultVariant].Files[0].LocalName);
        }
        else if (LlamaCppModel.StartsWith("ollama:", StringComparison.Ordinal))
        {
            var name = LlamaCppModel["ollama:".Length..];
            if (!OllamaHas(name))
                ui.Warn($"Ollama has no '{name}' on disk; chat falls back to {(UseOllama ? "Ollama" : "rules")} until it does");
        }
        else
        {
            LlamaCppModel = SetupPaths.ExpandTilde(LlamaCppModel);
            if (!File.Exists(LlamaCppModel))
                ui.Warn($"{LlamaCppModel} does not exist yet; chat uses the fallback until it does");
        }
    }

    // ------------------------------------------------------------ after setup

    /// <summary>Downloads what the in-process backends need.</summary>
    public async Task FetchAsync(Func<string[], Task<int>> modelsCommand)
    {
        if (EmbedBackend == "onnx")
        {
            ui.Info($"Fetching the in-process embedding model (nomic-embed-text v1.5, {OnnxVariant})");
            if (await modelsCommand(["pull", "embeddings", "--variant", OnnxVariant, "--dir", OnnxDir, "--no-hint"]) != 0)
                ui.Warn($"could not download the embedding model; run: ollmem-mcp models pull --dir '{OnnxDir}'");
        }

        if (LlamaCppDownload)
        {
            ui.Info("Fetching the in-process chat model (Llama 3.2 3B Instruct, 2.0 GB)");
            if (await modelsCommand(["pull", "chat", "--dir", Path.GetDirectoryName(LlamaCppModel)!, "--no-hint"]) != 0)
                ui.Warn("could not download the chat model; run: ollmem-mcp models pull chat");
        }
    }

    /// <summary>
    /// When the embedding backend changed and memories are stored, embed them again
    /// with the new model (<c>--no-reembed</c> skips it).
    /// </summary>
    public async Task OfferReembedAsync(string self, string envFile)
    {
        if (PreviousEmbedBackend.Length == 0 || PreviousEmbedBackend == EmbedBackend)
            return;
        if (EmbedBackend == "simple" && PreviousEmbedBackend == "simple")
            return;

        ui.Line();
        ui.Note($"Meaning search moved from {Label(PreviousEmbedBackend)} to {Label(EmbedBackend)}.");
        ui.Note("Stored memories keep the old model's vectors until they are embedded again;");
        ui.Note("until then recall skips them for meaning search.");
        if (opt.NoReembed)
        {
            ui.Note("skipped (--no-reembed) — run later: ollmem-mcp reembed --all");
            return;
        }

        if (!ui.Confirm("Embed the stored memories again now (ollmem-mcp reembed --all)?"))
        {
            ui.Note("run later: ollmem-mcp reembed --all");
            return;
        }

        // --all: two models can share a vector size (Ollama's and the in-process
        // nomic-embed-text both have 768) and still not be comparable.
        var (code, _) = await SetupConsole.RunAsync(self, ["reembed", "--all"], capture: false,
            environment: new Dictionary<string, string> { ["OLLMEM_ENV_FILE"] = envFile });
        if (code != 0)
            ui.Warn("re-embedding failed; run it again with: ollmem-mcp reembed --all");
    }

    /// <summary>The model block of ollmem.env. Ollama is pinned on or off.</summary>
    public IEnumerable<string> EnvBlock()
    {
        yield return $"# Models: search {Label(EmbedBackend)}, extraction {Label(ChatBackend)}";
        if (UseOllama)
        {
            yield return "OLLMEM_OLLAMA='on'";
            yield return "OllMem__Ollama__Enabled='true'";
            yield return $"OLLMEM_OLLAMA_ENDPOINT='{OllamaEndpoint}'";
            yield return $"OllMem__Ollama__Endpoint='{OllamaEndpoint}'";
            yield return $"OLLMEM_OLLAMA_EMBED_MODEL='{EmbedModel}'";
            yield return $"OllMem__Ollama__EmbeddingModel='{EmbedModel}'";
            yield return $"OLLMEM_OLLAMA_CHAT_MODEL='{ChatModel}'";
            yield return $"OllMem__Ollama__ChatModel='{ChatModel}'";
        }
        else
        {
            yield return "OLLMEM_OLLAMA='off'";
            yield return "OllMem__Ollama__Enabled='false'";
        }

        if (EmbedBackend == "onnx")
        {
            yield return $"OLLMEM_ONNX_MODEL_DIR='{OnnxDir}'";
            yield return $"OllMem__Onnx__ModelDirectory='{OnnxDir}'";
        }

        if (ChatBackend == "llamacpp")
        {
            yield return $"OLLMEM_LLAMACPP_MODEL='{LlamaCppModel}'";
            yield return $"OllMem__LlamaCpp__Model='{LlamaCppModel}'";
        }
    }

    public IEnumerable<string> Summary()
    {
        var search = Label(EmbedBackend);
        if (EmbedBackend == "ollama")
            search += $" ({OllamaEndpoint} — {EmbedModel})";
        var extraction = Label(ChatBackend);
        if (ChatBackend == "ollama")
            extraction += $" ({OllamaEndpoint} — {ChatModel})";
        if (ChatBackend == "llamacpp")
            extraction += $" ({LlamaCppModel})";
        yield return $"  Search:        {search}";
        yield return $"  Extraction:    {extraction}";
    }

    public static string Label(string backend) => backend switch
    {
        "ollama" => "Ollama",
        "onnx" => "in-process ONNX (nomic-embed-text v1.5)",
        "simple" => "simple keyword matching",
        "llamacpp" => "in-process llama.cpp",
        "none" => "built-in rules",
        _ => backend,
    };

    // ---------------------------------------------------------------- helpers

    private void DetectCurrent()
    {
        if (env.Count == 0)
            return;
        var ollama = Env("OLLMEM_OLLAMA") ?? "";
        var onnx = Env("OLLMEM_ONNX_MODEL_DIR");
        var llama = Env("OLLMEM_LLAMACPP_MODEL");
        PreviousEmbedBackend = onnx is not null ? "onnx" : ollama != "off" ? "ollama" : "simple";
        PreviousChatBackend = llama is not null ? "llamacpp" : ollama != "off" ? "ollama" : "none";
    }

    /// <summary>Whether Ollama has NAME[:TAG] on disk (~/.ollama/models or $OLLAMA_MODELS).</summary>
    public static bool OllamaHas(string spec)
    {
        var colon = spec.IndexOf(':');
        var name = colon < 0 ? spec : spec[..colon];
        var tag = colon < 0 ? "latest" : spec[(colon + 1)..];
        var repo = name.Contains('/') ? name : $"library/{name}";
        var root = Environment.GetEnvironmentVariable("OLLAMA_MODELS") is { Length: > 0 } r
            ? r
            : Path.Combine(SetupPaths.Home, ".ollama", "models");
        return File.Exists(Path.Combine(root, "manifests", "registry.ollama.ai", repo, tag));
    }

    public static async Task<bool> OllamaReachableAsync(string endpoint)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            return (await http.GetAsync($"{endpoint.TrimEnd('/')}/api/tags")).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            return false;
        }
    }
}
