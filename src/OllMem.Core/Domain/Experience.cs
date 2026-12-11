namespace OllMem.Core.Domain;

/// <summary>What came of a piece of work a memory records.</summary>
public enum ExperienceOutcome
{
    /// <summary>An ordinary fact, not a record of work.</summary>
    None = 0,

    /// <summary>The work succeeded.</summary>
    Succeeded = 1,

    /// <summary>The work changed direction part way and the new direction is what counts.</summary>
    Pivoted = 2,

    /// <summary>The approach was given up: a dead end not to retry.</summary>
    Abandoned = 3
}

/// <summary>
/// Conventions for experience memories (dead ends and outcomes) and the cheap
/// keyword pass that finds dead ends without an embedding call, so a
/// pre-tool-use hook can run in milliseconds.
/// </summary>
public static class Experience
{
    /// <summary>Predicate of a dead end: (approach, abandoned_because, reason).</summary>
    public const string AbandonedBecause = "abandoned_because";

    /// <summary>Predicate of an outcome: (task, outcome, succeeded|pivoted|abandoned).</summary>
    public const string OutcomePredicate = "outcome";

    public const int MinEffort = 1;
    public const int MaxEffort = 5;
    public const int MaxTextLength = 500;

    /// <summary>
    /// How long after a dead end or outcome is recorded that recording it
    /// again counts as the same occurrence (a retried call, or a correction
    /// of effort or lesson) and refreshes it. Later, the same record is a
    /// recurrence: it supersedes the earlier record, which keeps its own
    /// lesson in history, and the skill compiler counts each one.
    /// </summary>
    public static readonly TimeSpan RecurrenceWindow = TimeSpan.FromMinutes(10);

    /// <summary>Rejects an effort outside 1-5; null means not recorded.</summary>
    public static int? ValidateEffort(int? effort) =>
        effort is null or (>= MinEffort and <= MaxEffort)
            ? effort
            : throw new ArgumentOutOfRangeException(nameof(effort), $"effort must be between {MinEffort} and {MaxEffort}.");

    /// <summary>Trim a required piece of text, rejecting blank or overlong values.</summary>
    public static string Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{name} is required.", name);
        return Limit(value, name)!;
    }

    /// <summary>Trim optional text; blank means none.</summary>
    public static string? Optional(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? null : Limit(value, name);

    private static string? Limit(string value, string name)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > MaxTextLength)
            throw new ArgumentException($"{name} must be at most {MaxTextLength} characters.", name);
        return trimmed;
    }

    /// <summary>
    /// Parse an outcome name. "none" is not accepted: an outcome record has to
    /// say what happened.
    /// </summary>
    public static ExperienceOutcome ParseOutcome(string? value)
    {
        if (Enum.TryParse<ExperienceOutcome>(value?.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed) && parsed != ExperienceOutcome.None)
            return parsed;
        throw new ArgumentException("outcome must be one of: succeeded, pivoted, abandoned.", "outcome");
    }

    // ---- Keyword pass ---------------------------------------------------------

    // Words too common to identify an approach. Kept short on purpose: a term
    // that matters to some approach (e.g. "docker") must never be dropped.
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "from", "into", "onto", "using", "use", "used", "via", "then", "than",
        "this", "that", "these", "those", "was", "were", "are", "is", "be", "been", "not", "but", "our", "its",
        "all", "any", "can", "has", "have", "had", "out", "off", "over", "per", "instead", "approach",
        "abandoned", "because", "when", "what", "which", "who", "how", "why", "will", "would", "should",
        "could", "may", "might", "must", "does", "did", "done", "just", "also", "only", "very", "too",
        "you", "your", "we", "they", "them", "there", "here", "about", "after", "before", "again", "trying",
        "try", "tried", "make", "made", "get", "got", "set", "let", "run", "running",
    };

    /// <summary>
    /// The distinctive terms of a piece of text: lower-cased alphanumeric runs
    /// of at least three characters, minus stop words, with a trailing plural
    /// "s" dropped so "containers" meets "container".
    /// </summary>
    public static HashSet<string> Terms(string? text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
            return terms;

        var span = text.AsSpan();
        var start = -1;
        for (var i = 0; i <= span.Length; i++)
        {
            var inWord = i < span.Length && char.IsLetterOrDigit(span[i]);
            if (inWord && start < 0)
                start = i;
            else if (!inWord && start >= 0)
            {
                AddTerm(terms, span[start..i]);
                start = -1;
            }
        }

        return terms;
    }

    private static void AddTerm(HashSet<string> terms, ReadOnlySpan<char> word)
    {
        if (word.Length < 3)
            return;

        var term = word.ToString().ToLowerInvariant();
        if (StopWords.Contains(term))
            return;
        if (term.Length > 4 && term[^1] == 's' && term[^2] != 's')
            term = term[..^1];
        terms.Add(term);
    }
}

/// <summary>A dead end whose approach the checked text mentions.</summary>
/// <param name="Node">The dead-end memory.</param>
/// <param name="MatchedTerms">The approach's terms found in the text.</param>
/// <param name="Coverage">The fraction of the approach's terms found (0..1].</param>
/// <param name="Strong">
/// Every term of an approach of two or more terms was found: specific enough
/// to block a tool call, not just to warn.
/// </param>
public sealed record DeadEndMatch(MemoryNode Node, IReadOnlyList<string> MatchedTerms, double Coverage, bool Strong)
{
    /// <summary>The approach that was abandoned (the subject of its triple).</summary>
    public string Approach => Node.Edge.Subject;

    /// <summary>
    /// Why it was abandoned: the object of a dead end's triple, or for an
    /// abandoned outcome record (whose object is just "abandoned") its statement.
    /// </summary>
    public string Reason => Node.Edge.Predicate == Experience.AbandonedBecause ? Node.Edge.Object : Node.Statement;

    /// <summary>
    /// Match a dead end against the terms of some text. Its approach (the
    /// triple's subject) must be at least half present; with fewer than that
    /// the shared words are coincidence.
    /// </summary>
    public static DeadEndMatch? Find(MemoryNode node, IReadOnlySet<string> textTerms)
    {
        var approach = Experience.Terms(node.Edge.Subject);
        if (approach.Count == 0 || textTerms.Count == 0)
            return null;

        var matched = approach.Where(textTerms.Contains).OrderBy(t => t, StringComparer.Ordinal).ToList();
        var coverage = (double)matched.Count / approach.Count;
        if (matched.Count == 0 || coverage < 0.5)
            return null;

        return new DeadEndMatch(node, matched, coverage, Strong: coverage >= 1.0 && approach.Count >= 2);
    }
}
