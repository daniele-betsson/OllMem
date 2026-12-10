using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OllMem.Core.Domain;

/// <summary>
/// Why one memory came back from one recall: the recall it belonged to, its
/// rank, a digest of the query and every factor of its final score. Written to
/// the audit log with each recall's access entry, so <c>WhyAsync</c> can
/// answer "why did you mention this?" later. The query itself is never
/// written: the audit log is append-only and must not hold memory text or
/// what was asked about it, so only a digest is kept, which still matches a
/// query the caller supplies again.
/// </summary>
/// <param name="At">When the recall ran (the audit entry's timestamp).</param>
/// <param name="TraceId">Shared by every memory one recall returned.</param>
/// <param name="Rank">Position in the results, from 1.</param>
/// <param name="QueryDigest">sha256 prefix of the normalised query.</param>
/// <param name="AsOf">The viewpoint of a historical recall; null for a recall of now.</param>
public sealed record RecallTrace(
    DateTimeOffset At,
    string TraceId,
    int Rank,
    string QueryDigest,
    DateTimeOffset? AsOf,
    bool WeakMatch,
    bool DeadEndWarning,
    bool LexicalMatch,
    double Similarity,
    double DecayWeight,
    double NamespaceAffinity,
    double LifecycleWeight,
    double TrustWeight,
    double ExperienceWeight,
    double LexicalWeight,
    double FinalScore)
{
    private static readonly Regex Field = new(@"(?<key>[a-z]+)=(?<value>\S+)", RegexOptions.Compiled);

    /// <summary>
    /// The digest a query is recorded under. Case and runs of whitespace are
    /// folded so the same question asked again matches.
    /// </summary>
    public static string DigestQuery(string query)
    {
        var normalised = Regex.Replace(query.Trim().ToLowerInvariant(), @"\s+", " ");
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)))[..16]
            .ToLowerInvariant();
    }

    /// <summary>A short id shared by the entries of one recall.</summary>
    public static string NewTraceId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// The audit detail for one returned memory. It starts with the wording
    /// recall has always used ("recalled", "recalled (weak match)",
    /// "recalled as of ...") so older readers of the log still understand it.
    /// </summary>
    public static string FormatDetail(string traceId, int rank, string queryDigest, ScoredMemory s, DateTimeOffset? asOf)
    {
        var prefix = asOf is { } at
            ? $"recalled as of {at.ToString("O", CultureInfo.InvariantCulture)}"
            : s.WeakMatch ? "recalled (weak match)" : "recalled";

        var flags = new StringBuilder();
        if (s.DeadEndWarning)
            flags.Append(" deadend=1");
        if (s.LexicalMatch)
            flags.Append(" lexmatch=1");
        if (s.WeakMatch)
            flags.Append(" weak=1");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix} trace={traceId} rank={rank} q={queryDigest} sim={s.Similarity:0.####} " +
            $"decay={s.DecayWeight:0.####} aff={s.NamespaceAffinity:0.####} life={s.LifecycleWeight:0.####} " +
            $"trust={s.TrustWeight:0.####} exp={s.ExperienceWeight:0.####} lex={s.LexicalWeight:0.####} " +
            $"final={s.FinalScore:0.####}{flags}");
    }

    /// <summary>
    /// Read a trace back from an access entry. Entries written before traces
    /// existed (plain "recalled") and other access entries (refreshes) give null.
    /// </summary>
    public static RecallTrace? TryParse(DateTimeOffset at, string detail)
    {
        if (!detail.StartsWith("recalled", StringComparison.Ordinal) || !detail.Contains(" trace=", StringComparison.Ordinal))
            return null;

        var fields = Field.Matches(detail).ToDictionary(m => m.Groups["key"].Value, m => m.Groups["value"].Value);
        if (!fields.TryGetValue("trace", out var trace) || !fields.TryGetValue("q", out var digest))
            return null;

        DateTimeOffset? asOf = null;
        const string asOfPrefix = "recalled as of ";
        if (detail.StartsWith(asOfPrefix, StringComparison.Ordinal))
        {
            var end = detail.IndexOf(' ', asOfPrefix.Length);
            var text = end < 0 ? detail[asOfPrefix.Length..] : detail[asOfPrefix.Length..end];
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                asOf = parsed;
        }

        return new RecallTrace(
            at,
            trace,
            (int)Number(fields, "rank"),
            digest,
            asOf,
            fields.ContainsKey("weak"),
            fields.ContainsKey("deadend"),
            fields.ContainsKey("lexmatch"),
            Number(fields, "sim"),
            Number(fields, "decay", 1),
            Number(fields, "aff", 1),
            Number(fields, "life", 1),
            Number(fields, "trust", 1),
            Number(fields, "exp", 1),
            Number(fields, "lex", 1),
            Number(fields, "final"));
    }

    private static double Number(Dictionary<string, string> fields, string key, double fallback = 0) =>
        fields.TryGetValue(key, out var text)
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}

/// <summary>What <c>WhyAsync</c> found for one memory.</summary>
/// <param name="Node">The memory, whatever its status.</param>
/// <param name="TimesRecalled">Every recall that returned it, traced or not.</param>
/// <param name="Traces">The traced recalls, newest first, at most the limit asked for.</param>
/// <param name="QueryDigest">The digest of the query the caller asked about, if any.</param>
public sealed record RecallExplanation(
    MemoryNode Node,
    int TimesRecalled,
    IReadOnlyList<RecallTrace> Traces,
    string? QueryDigest);
