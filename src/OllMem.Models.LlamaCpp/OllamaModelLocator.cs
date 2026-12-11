using System.Text.Json;

namespace OllMem.Models.LlamaCpp;

/// <summary>
/// Finds the GGUF file behind a model Ollama has pulled, by reading Ollama's
/// manifest the way Ollama does: <c>manifests/registry.ollama.ai/library/&lt;name&gt;/&lt;tag&gt;</c>
/// names the model layer, stored as <c>blobs/sha256-&lt;hex&gt;</c>. That lets
/// llama.cpp run a model Ollama downloaded without the Ollama server.
/// </summary>
public static class OllamaModelLocator
{
    private const string ModelMediaType = "application/vnd.ollama.image.model";

    /// <summary>
    /// Resolve a model setting to a file path: <c>ollama:name[:tag]</c> through
    /// Ollama's manifests (<paramref name="ollamaModelsDir"/>, else OLLAMA_MODELS,
    /// else ~/.ollama/models), anything else as a path (a leading <c>~/</c> is the
    /// home folder). Returns null when an Ollama model can't be found.
    /// </summary>
    public static string? Resolve(string model, string? ollamaModelsDir = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!model.StartsWith("ollama:", StringComparison.OrdinalIgnoreCase))
            return model == "~" || model.StartsWith("~/", StringComparison.Ordinal)
                ? Path.Combine(home, model.Length > 2 ? model[2..] : "")
                : model;

        var spec = model["ollama:".Length..].Trim();
        var colon = spec.LastIndexOf(':');
        var name = colon > 0 ? spec[..colon] : spec;
        var tag = colon > 0 ? spec[(colon + 1)..] : "latest";
        if (name.Length == 0)
            return null;

        // A bare name is in Ollama's "library" namespace; "user/model" is not.
        var repository = name.Contains('/') ? name : "library/" + name;
        var root = ollamaModelsDir
            ?? Environment.GetEnvironmentVariable("OLLAMA_MODELS")
            ?? Path.Combine(home, ".ollama", "models");
        var manifest = Path.Combine(
            [root, "manifests", "registry.ollama.ai", .. repository.Split('/'), tag]);
        if (!File.Exists(manifest))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            foreach (var layer in doc.RootElement.GetProperty("layers").EnumerateArray())
            {
                if (layer.GetProperty("mediaType").GetString() != ModelMediaType)
                    continue;
                var digest = layer.GetProperty("digest").GetString();
                if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
                    return null;
                var blob = Path.Combine(root, "blobs", "sha256-" + digest["sha256:".Length..]);
                return File.Exists(blob) ? blob : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }

        return null;
    }
}
