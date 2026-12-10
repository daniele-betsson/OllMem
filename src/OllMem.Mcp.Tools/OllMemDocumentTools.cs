using System.ComponentModel;
using OllMem.Core.Abstractions;
using OllMem.Core.Documents;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Document ingestion.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_remember_document")]
    [Description("Store a document (a README, a design doc, meeting notes) as linked chunks that recall can find " +
                 "one by one. Every chunk and the document's header share the graph subject doc:<slug of title> and " +
                 "the tag 'document', so ollmem_neighbors on that subject lists them. Storing the same title again " +
                 "keeps unchanged chunks, replaces changed ones and retires chunks past the new end. Strategies: " +
                 "paragraph (default), sentence, markdown (never spans headings; each chunk starts with its heading " +
                 "path) and fixed (overlapping windows). extract=true also pulls standalone facts out of each chunk " +
                 "as unconfirmed candidates.")]
    public static async Task<string> RememberDocumentAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Memory tier: user, agent, or session.")] string scope,
        [Description("Identifier within the scope.")] string scopeId,
        [Description("The document's title; documents are keyed by it.")] string title,
        [Description("The document's full text (at most 2,000,000 characters).")] string text,
        [Description("paragraph, sentence, markdown or fixed. Default paragraph.")] string strategy = "paragraph",
        [Description("Largest chunk in characters (200-8000). Default 1200.")] int maxChunkChars = 1200,
        [Description("Also extract facts from each chunk as candidates. Default false.")] bool extract = false,
        [Description("Optional project for the document's memories.")] string? project = null,
        [Description("Optional tags; 'document' is always added.")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        if (!Enum.TryParse<ChunkStrategy>(strategy, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new McpException("strategy must be one of: paragraph, sentence, markdown, fixed.");

        var result = await Run(() => engine.RememberDocumentAsync(
            ns, title, text, new DocumentOptions(parsed, maxChunkChars, Extract: extract), Labels(project, tags), ct));

        return Serialize(new
        {
            subject = result.Subject,
            header = new { id = result.Header.Node.Id, outcome = result.Header.Outcome.ToString() },
            chunks = result.Chunks.Count,
            created = result.Chunks.Count(c => c.Outcome == RememberOutcome.Created),
            unchanged = result.Chunks.Count(c => c.Outcome == RememberOutcome.Refreshed),
            replaced = result.Chunks.Count(c => c.Outcome == RememberOutcome.Superseded),
            retiredChunks = result.RetiredChunks,
            extractedFacts = extract ? result.Extracted.Count : (int?)null,
            chunkIds = result.Chunks.Select(c => c.Node.Id),
        });
    }
}
