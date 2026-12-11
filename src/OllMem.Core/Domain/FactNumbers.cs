using System.Text.RegularExpressions;

namespace OllMem.Core.Domain;

/// <summary>
/// The numbers a statement names: versions, ports, amounts, dates. Two
/// statements naming different numbers ("runs Kubernetes 1.29" / "runs
/// Kubernetes 1.31") are never the same fact, however alike their embeddings —
/// an embedding barely moves for a changed number, so cosine alone would merge
/// an update into the stale value.
/// </summary>
public static partial class FactNumbers
{
    // A token with at least one digit: 1.29, v22, 5021, 80%, 2026-12-11, eu-west-1.
    [GeneratedRegex(@"[\p{L}\p{N}]*\d[\p{L}\p{N}._%:/-]*", RegexOptions.CultureInvariant)]
    private static partial Regex NumberToken();

    /// <summary>The distinct number-bearing tokens of <paramref name="text"/>, lower-cased, trailing punctuation dropped.</summary>
    public static IReadOnlySet<string> Of(string text) =>
        NumberToken().Matches(text)
            .Select(m => m.Value.TrimEnd('.', ',', ':', ';', '-', '/').ToLowerInvariant())
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether the two statements name different numbers.</summary>
    public static bool Differ(string a, string b) => !Of(a).SetEquals(Of(b));
}
