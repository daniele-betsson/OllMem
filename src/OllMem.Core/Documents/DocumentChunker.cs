using System.Text;
using System.Text.RegularExpressions;

namespace OllMem.Core.Documents;

/// <summary>How a document is cut into chunks.</summary>
public enum ChunkStrategy
{
    /// <summary>Paragraphs (blank-line separated), packed up to the size limit. The default.</summary>
    Paragraph,

    /// <summary>Sentences, packed up to the size limit: finer chunks for dense prose.</summary>
    Sentence,

    /// <summary>
    /// Markdown sections: a chunk never spans two headings, and each starts
    /// with its heading path so it reads on its own.
    /// </summary>
    Markdown,

    /// <summary>Fixed-size windows that overlap, broken at whitespace: for text with no structure.</summary>
    Fixed,
}

/// <summary>Options for <c>RememberDocumentAsync</c>.</summary>
/// <param name="Strategy">How to cut the text.</param>
/// <param name="MaxChunkChars">Upper bound on a chunk's length (200-8000).</param>
/// <param name="Overlap">Characters a fixed window repeats from the previous one.</param>
/// <param name="Extract">Also run fact extraction over each chunk (facts arrive as candidates).</param>
public sealed record DocumentOptions(
    ChunkStrategy Strategy = ChunkStrategy.Paragraph,
    int MaxChunkChars = 1200,
    int Overlap = 150,
    bool Extract = false)
{
    public const int MinChunkChars = 200;
    public const int MaxChunkCharsLimit = 8000;

    /// <summary>A document is at most this many characters.</summary>
    public const int MaxDocumentChars = 2_000_000;

    /// <summary>And is cut into at most this many chunks.</summary>
    public const int MaxChunks = 5000;
}

/// <summary>Cuts a document's text into chunks by a <see cref="ChunkStrategy"/>.</summary>
public static partial class DocumentChunker
{
    public static IReadOnlyList<string> Chunk(string text, DocumentOptions options)
    {
        var max = Math.Clamp(options.MaxChunkChars, DocumentOptions.MinChunkChars, DocumentOptions.MaxChunkCharsLimit);
        var normalised = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (normalised.Length == 0)
            return [];

        var chunks = options.Strategy switch
        {
            ChunkStrategy.Sentence => Pack(Sentences(normalised), max, " "),
            ChunkStrategy.Markdown => MarkdownChunks(normalised, max),
            ChunkStrategy.Fixed => FixedWindows(normalised, max, Math.Clamp(options.Overlap, 0, max / 2)),
            _ => Pack(Paragraphs(normalised).SelectMany(p => p.Length <= max ? [p] : Pack(Sentences(p), max, " ")), max, "\n\n"),
        };

        return chunks.Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
    }

    private static IEnumerable<string> Paragraphs(string text) =>
        BlankLines().Split(text).Select(p => p.Trim()).Where(p => p.Length > 0);

    private static IEnumerable<string> Sentences(string text) =>
        SentenceEnd().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0);

    // Greedily join pieces while they fit; a piece longer than the limit is
    // cut at whitespace on its own.
    private static List<string> Pack(IEnumerable<string> pieces, int max, string separator)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var piece in pieces)
        {
            if (piece.Length > max)
            {
                Flush();
                chunks.AddRange(FixedWindows(piece, max, 0));
                continue;
            }

            if (current.Length > 0 && current.Length + separator.Length + piece.Length > max)
                Flush();
            if (current.Length > 0)
                current.Append(separator);
            current.Append(piece);
        }

        Flush();
        return chunks;

        void Flush()
        {
            if (current.Length > 0)
                chunks.Add(current.ToString());
            current.Clear();
        }
    }

    private static List<string> MarkdownChunks(string text, int max)
    {
        var chunks = new List<string>();
        var path = new List<(int Level, string Title)>();
        var body = new StringBuilder();

        foreach (var line in text.Split('\n'))
        {
            var heading = Heading().Match(line);
            if (!heading.Success)
            {
                body.AppendLine(line);
                continue;
            }

            EmitSection();
            var level = heading.Groups["hashes"].Length;
            path.RemoveAll(h => h.Level >= level);
            path.Add((level, heading.Groups["title"].Value.Trim()));
        }

        EmitSection();
        return chunks;

        void EmitSection()
        {
            var content = body.ToString().Trim();
            body.Clear();
            if (content.Length == 0)
                return;

            var prefix = path.Count == 0 ? "" : string.Join(" > ", path.Select(h => h.Title)) + "\n";
            var room = Math.Max(DocumentOptions.MinChunkChars / 2, max - prefix.Length);
            foreach (var piece in Pack(Paragraphs(content).SelectMany(p => p.Length <= room ? [p] : Pack(Sentences(p), room, " ")), room, "\n\n"))
                chunks.Add(prefix + piece);
        }
    }

    private static List<string> FixedWindows(string text, int max, int overlap)
    {
        var chunks = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + max);
            if (end < text.Length)
            {
                // Break at the last whitespace in the window's second half.
                var space = text.LastIndexOfAny([' ', '\n', '\t'], end - 1, end - start);
                if (space > start + max / 2)
                    end = space;
            }

            chunks.Add(text[start..end]);
            if (end >= text.Length)
                break;

            var next = end - overlap;
            if (overlap > 0)
            {
                // Start the overlap at a word boundary too.
                var space = text.IndexOfAny([' ', '\n', '\t'], next);
                next = space < 0 || space >= end ? next : space + 1;
            }

            start = Math.Max(next, start + 1);
        }

        return chunks;
    }

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[\p{Lu}\p{N}""'(\[])")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<title>.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    /// <summary>The graph subject a document's header and chunks share.</summary>
    public static string Subject(string title)
    {
        var slug = NonSlug().Replace(title.Trim().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 60)
            slug = slug[..60].TrimEnd('-');
        return "doc:" + (slug.Length == 0 ? "untitled" : slug);
    }

    /// <summary>The predicate of chunk <paramref name="index"/> (from 1).</summary>
    public static string ChunkPredicate(int index) => $"chunk_{index:D4}";

    public const string HeaderPredicate = "document";

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonSlug();
}
