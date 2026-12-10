using OllMem.Core.Domain;

namespace OllMem.Core.Retrieval;

/// <summary>
/// How well one memory's statement matches the exact tokens of a query.
/// </summary>
/// <param name="Bm25">The raw Okapi BM25 score, used to rank lexical candidates.</param>
/// <param name="Score">
/// BM25 normalised to [0, 1] against the query's ideal score: 1.0 when every
/// query term appears once in a statement of average length. A query term no
/// memory contains still counts toward the ideal, so a partial match scores
/// below 1.
/// </param>
/// <param name="Strong">
/// The statement contains every distinctive query term: each one that is rare
/// in the corpus, and each one no memory contains at all. Terms common across
/// the corpus are not required.
/// </param>
/// <param name="MatchedTerms">The query terms the statement contains.</param>
public sealed record LexicalMatch(double Bm25, double Score, bool Strong, IReadOnlyList<string> MatchedTerms);

/// <summary>
/// An Okapi BM25 index over the statements of a set of memories, built in
/// process for one recall. Every backend already reads these rows to compute
/// cosine similarity, so the lexical pass needs no persisted index: nothing new
/// is stored at rest, and all backends rank the same way.
/// </summary>
/// <remarks>
/// Exists so exact tokens the embedding blurs (a library name, an error code,
/// a version number, an identifier) still find the memory that contains them.
/// </remarks>
public sealed class LexicalIndex
{
    /// <summary>BM25 term-frequency saturation.</summary>
    public const double K1 = 1.2;

    /// <summary>BM25 length normalisation.</summary>
    public const double B = 0.75;

    private readonly Dictionary<Guid, Dictionary<string, int>> _termFrequencies;
    private readonly Dictionary<Guid, int> _lengths;
    private readonly Dictionary<string, List<Guid>> _postings;
    private readonly double _averageLength;

    private LexicalIndex(
        Dictionary<Guid, Dictionary<string, int>> termFrequencies,
        Dictionary<Guid, int> lengths,
        Dictionary<string, List<Guid>> postings)
    {
        _termFrequencies = termFrequencies;
        _lengths = lengths;
        _postings = postings;
        _averageLength = lengths.Count == 0 ? 0 : lengths.Values.Average();
    }

    /// <summary>How many memories the index covers.</summary>
    public int Count => _lengths.Count;

    /// <summary>Index the statements of <paramref name="corpus"/>. Duplicate ids are indexed once.</summary>
    public static LexicalIndex Build(IEnumerable<MemoryNode> corpus)
    {
        var termFrequencies = new Dictionary<Guid, Dictionary<string, int>>();
        var lengths = new Dictionary<Guid, int>();
        var postings = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);

        foreach (var node in corpus)
        {
            if (lengths.ContainsKey(node.Id))
                continue;

            var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
            var length = 0;
            foreach (var token in LexicalTokenizer.Tokenize(node.Statement))
            {
                frequencies[token] = frequencies.GetValueOrDefault(token) + 1;
                length++;
            }

            termFrequencies[node.Id] = frequencies;
            lengths[node.Id] = length;
            foreach (var term in frequencies.Keys)
            {
                if (!postings.TryGetValue(term, out var list))
                    postings[term] = list = [];
                list.Add(node.Id);
            }
        }

        return new LexicalIndex(termFrequencies, lengths, postings);
    }

    /// <summary>
    /// Score every memory that contains at least one distinctive query term.
    /// Memories that share only common terms with the query are left out: a
    /// word most memories contain says nothing about which one is meant.
    /// </summary>
    /// <param name="query">The recall query.</param>
    /// <param name="distinctiveFraction">
    /// A term is distinctive when at most this fraction of the memories
    /// (and never fewer than one) contain it.
    /// </param>
    public IReadOnlyDictionary<Guid, LexicalMatch> Match(string query, double distinctiveFraction)
    {
        var terms = LexicalTokenizer.Tokenize(query).Distinct(StringComparer.Ordinal).ToList();
        if (terms.Count == 0 || Count == 0)
            return new Dictionary<Guid, LexicalMatch>();

        var cap = Math.Max(1, (int)Math.Ceiling(distinctiveFraction * Count));
        var frequency = terms.ToDictionary(t => t, t => _postings.TryGetValue(t, out var p) ? p.Count : 0, StringComparer.Ordinal);
        var idf = terms.ToDictionary(t => t, t => InverseDocumentFrequency(frequency[t]), StringComparer.Ordinal);
        var ideal = idf.Values.Sum();

        // A term no memory contains is still required for a strong match: the
        // query asked for it, and no memory has it.
        var required = terms.Where(t => frequency[t] <= cap).ToList();
        var distinctive = required.Where(t => frequency[t] > 0).ToList();
        if (distinctive.Count == 0)
            return new Dictionary<Guid, LexicalMatch>();

        var candidates = distinctive.SelectMany(t => _postings[t]).ToHashSet();
        var matches = new Dictionary<Guid, LexicalMatch>(candidates.Count);
        foreach (var id in candidates)
        {
            var frequencies = _termFrequencies[id];
            var lengthRatio = _averageLength > 0 ? _lengths[id] / _averageLength : 1;
            var bm25 = 0.0;
            var matched = new List<string>();
            foreach (var term in terms)
            {
                if (!frequencies.TryGetValue(term, out var tf))
                    continue;
                matched.Add(term);
                bm25 += idf[term] * tf * (K1 + 1) / (tf + K1 * (1 - B + B * lengthRatio));
            }

            matches[id] = new LexicalMatch(
                bm25,
                ideal > 0 ? Math.Min(1.0, bm25 / ideal) : 0,
                Strong: required.All(frequencies.ContainsKey),
                matched);
        }

        return matches;
    }

    // The BM25+ form of IDF, which stays positive however common a term is.
    private double InverseDocumentFrequency(int documentFrequency) =>
        Math.Log(1 + (Count - documentFrequency + 0.5) / (documentFrequency + 0.5));
}

/// <summary>
/// Splits text into the tokens the lexical index matches on. Unlike the
/// dead-end keyword pass (<see cref="Experience.Terms"/>), it keeps the exact
/// tokens embeddings blur: version numbers (<c>7.0.12</c>), dotted and
/// hyphenated names (<c>SqliteHybridStore.cs</c>, <c>nomic-embed-text</c>) and
/// error codes (<c>CS0246</c>), each as a whole and as its parts, plus the
/// parts of camelCase and PascalCase identifiers.
/// </summary>
public static class LexicalTokenizer
{
    // Function words only. Anything that might name a thing (a tool, a
    // command, a place) stays in, and IDF discounts what is merely common.
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "but", "nor", "of", "to", "in", "on", "at", "by", "for", "with",
        "from", "into", "onto", "as", "is", "are", "was", "were", "be", "been", "being", "am", "it", "its",
        "this", "that", "these", "those", "there", "here", "what", "which", "who", "whom", "whose", "when",
        "where", "why", "how", "do", "does", "did", "doing", "have", "has", "had", "having", "i", "me", "my",
        "we", "us", "our", "you", "your", "he", "him", "his", "she", "her", "they", "them", "their", "not",
        "no", "so", "if", "then", "than", "also", "just", "only", "very", "can", "could", "would", "should",
        "will", "shall", "may", "might", "must", "about", "any", "some", "such", "each", "every", "again",
        "too", "all", "more", "most", "other",
    };

    /// <summary>The tokens of <paramref name="text"/>, in order, with repeats.</summary>
    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inRun = i < text.Length && (char.IsLetterOrDigit(text[i]) || IsJoiner(text, i));
            if (inRun && start < 0)
            {
                start = i;
            }
            else if (!inRun && start >= 0)
            {
                foreach (var token in TokensOfRun(text[start..i]))
                    yield return token;
                start = -1;
            }
        }
    }

    // A '.', '_' or '-' joins a run only between two letters or digits, so
    // "7.0.12" and "nomic-embed-text" stay whole but a sentence's full stop
    // or a dash between words does not glue words together.
    private static bool IsJoiner(string text, int i) =>
        text[i] is '.' or '_' or '-'
        && i > 0 && char.IsLetterOrDigit(text[i - 1])
        && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);

    private static IEnumerable<string> TokensOfRun(string run)
    {
        var parts = run.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            // The compound is kept as written: folding a plural or dropping a
            // stop word inside "v1.2" or "set-up" would change what it names.
            yield return run.ToLowerInvariant();
        }

        foreach (var part in parts)
        {
            var words = CaseParts(part);
            if (words.Count > 1 && Normalize(part) is { } whole)
                yield return whole;
            foreach (var word in words)
            {
                if (Normalize(word) is { } token)
                    yield return token;
            }
        }
    }

    // "SqliteHybridStore" → Sqlite, Hybrid, Store; "OllMem" → Oll, Mem. Only a
    // lower-to-upper change splits, so "CS0246" and "HTTP" stay whole.
    private static List<string> CaseParts(string word)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 1; i < word.Length; i++)
        {
            if (char.IsLower(word[i - 1]) && char.IsUpper(word[i]))
            {
                parts.Add(word[start..i]);
                start = i;
            }
        }

        parts.Add(word[start..]);
        return parts;
    }

    private static string? Normalize(string word)
    {
        if (word.Length < 2)
            return null;

        var token = word.ToLowerInvariant();
        if (StopWords.Contains(token))
            return null;

        // Same plural folding as the dead-end keyword pass, so "containers"
        // meets "container"; only for plain words, never for codes.
        if (token.Length > 4 && token[^1] == 's' && token[^2] != 's' && token.All(char.IsLetter))
            token = token[..^1];
        return token;
    }
}
