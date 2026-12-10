using OllMem.Core.Abstractions;
using OllMem.Core.Documents;
using OllMem.Core.Domain;

namespace OllMem.Core.Engine;

// Document ingestion: a document becomes a header memory plus one memory per
// chunk, all sharing the subject doc:<slug>. Chunk i is the triple
// (doc:<slug>, chunk_000i, <digest of its text>), so ingesting the same title
// again refreshes the chunks that didn't change and supersedes the ones that
// did, slot by slot, through the ordinary relation rules.
public sealed partial class OllMemMemoryEngine
{
    public const string DocumentTag = "document";

    public async ValueTask<DocumentResult> RememberDocumentAsync(
        Namespace ns,
        string title,
        string text,
        DocumentOptions? options = null,
        WriteLabels? labels = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("A document needs a title.", nameof(title));
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("The document is empty.", nameof(text));
        if (text.Length > DocumentOptions.MaxDocumentChars)
            throw new ArgumentException(
                $"The document is {text.Length:N0} characters; the limit is {DocumentOptions.MaxDocumentChars:N0}.", nameof(text));

        options ??= new DocumentOptions();
        var chunks = DocumentChunker.Chunk(text, options);
        if (chunks.Count == 0)
            throw new ArgumentException("The document has no text to store.", nameof(text));
        if (chunks.Count > DocumentOptions.MaxChunks)
            throw new ArgumentException(
                $"The document cuts into {chunks.Count:N0} chunks; the limit is {DocumentOptions.MaxChunks:N0}. " +
                "Use a larger chunk size.", nameof(text));

        var cleanTitle = title.Trim();
        var subject = DocumentChunker.Subject(cleanTitle);
        var normalized = Normalize(labels);
        var tags = normalized.Tags.Contains(DocumentTag)
            ? normalized.Tags
            : normalized.Tags.Append(DocumentTag).Take(MemoryLabels.MaxTags).ToList();
        var origin = new FactOrigin(
            MemoryProvenance.Remembered, MemoryTrust.Accepted, normalized with { Tags = tags }, Structural: true);

        var header = await StoreFactAsync(
            ns,
            $"Document '{cleanTitle}': {chunks.Count} chunk{(chunks.Count == 1 ? "" : "s")}, cut by {options.Strategy.ToString().ToLowerInvariant()}.",
            // The digest makes any change to the text a new header, so its
            // statement (the chunk count) never goes stale.
            GraphEdge.Create(subject, DocumentChunker.HeaderPredicate, $"{cleanTitle} ({ContentDigest(text)})"),
            explicitRelation: true,
            origin,
            ct);

        var stored = new List<RememberResult>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            stored.Add(await StoreFactAsync(
                ns,
                $"[{cleanTitle}] {chunks[i]}",
                GraphEdge.Create(subject, DocumentChunker.ChunkPredicate(i + 1), ContentDigest(chunks[i])),
                explicitRelation: true,
                origin,
                ct));
        }

        // A shorter version leaves chunks past its end; they are retired too.
        var retired = 0;
        foreach (var stale in (await _vectors.ListActiveAsync(ns, ct))
                     .Where(n => n.Status.IsCurrent() && n.Edge.Subject == subject && ChunkIndex(n) > chunks.Count))
        {
            Retire(stale, MemoryStatus.Superseded, header.Node.Id);
            await _vectors.UpsertAsync(stale, ct);
            await _graph.RemoveAsync(ns, stale.Id, ct);
            await _audit.AppendAsync(
                AuditAction.Supersede, ns, stale.Id, $"superseded by {header.Node.Id} (document re-ingested shorter)", ct);
            retired++;
        }

        var extracted = new List<RememberResult>();
        if (options.Extract)
        {
            foreach (var chunk in chunks)
                extracted.AddRange(await ExtractAndStoreAsync(ns, chunk, labels, ct));
        }

        return new DocumentResult(subject, header, stored, retired, extracted);
    }

    private static int ChunkIndex(MemoryNode node) =>
        node.Edge.Predicate.StartsWith("chunk_", StringComparison.Ordinal)
        && int.TryParse(node.Edge.Predicate.AsSpan(6), out var index)
            ? index
            : 0;
}
