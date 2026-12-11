using System.Globalization;
using System.Text.RegularExpressions;

namespace OllMem.Core.Domain;

/// <summary>
/// When a fact was true in the world (valid time), next to when OllMem
/// believed it (transaction time: <see cref="MemoryNode.CreatedAt"/> and
/// <see cref="MemoryNode.RetiredAt"/>, which <c>asOf</c> reads).
/// </summary>
/// <param name="From">When it became true; null if unknown.</param>
/// <param name="Until">When it stopped being true; null if it still is.</param>
public sealed record TruthWindow(DateTimeOffset? From = null, DateTimeOffset? Until = null)
{
    public static TruthWindow? Of(DateTimeOffset? from, DateTimeOffset? until) =>
        from is null && until is null ? null : new TruthWindow(from, until);
}

public static partial class Truth
{
    /// <summary>
    /// When <paramref name="node"/> stopped being true: its own
    /// <see cref="MemoryNode.TrueUntil"/>; else, once superseded, when its
    /// successor became true, or failing that when OllMem learned of the
    /// change; else never (still true).
    /// </summary>
    public static DateTimeOffset? EffectiveUntil(MemoryNode node, IReadOnlyDictionary<Guid, MemoryNode> byId)
    {
        if (node.TrueUntil is { } until)
            return until;
        if (node.Status != MemoryStatus.Superseded)
            return null;

        return node.SupersededBy is { } id && byId.TryGetValue(id, out var successor) && successor.TrueFrom is { } from
            ? from
            : node.RetiredAt ?? node.CreatedAt;
    }

    /// <summary>
    /// Whether OllMem now believes <paramref name="node"/> was true at
    /// <paramref name="at"/>. Current and superseded memories take part: a
    /// replaced fact was still true before it was replaced. Archived,
    /// consolidated (session copies), forgotten and rejected ones don't.
    /// </summary>
    public static bool WasTrueAt(MemoryNode node, DateTimeOffset at, IReadOnlyDictionary<Guid, MemoryNode> byId)
    {
        if (node.Trust == MemoryTrust.Rejected)
            return false;
        if (node.Status is not (MemoryStatus.Active or MemoryStatus.Deprioritised or MemoryStatus.Superseded))
            return false;
        if (node.TrueFrom is { } from && from > at)
            return false;

        return EffectiveUntil(node, byId) is not { } until || until > at;
    }

    // ---- Natural-language dates --------------------------------------------

    private static readonly string[] Months =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    /// <summary>
    /// Parse a date as a person or an agent would write it, to the start of the
    /// period it names, in UTC: ISO-8601 (<c>2024-03-15</c>, with or without a
    /// time), <c>2024</c>, <c>2024-03</c>, <c>March 2024</c>, <c>15 March 2024</c>,
    /// <c>March 15, 2024</c>, <c>today</c>, <c>yesterday</c>, <c>tomorrow</c>,
    /// <c>3 days ago</c>, <c>2 weeks ago</c>, <c>last week/month/year</c>,
    /// <c>this month</c>, <c>next month</c>, <c>in 2 weeks</c>. A leading
    /// <c>since</c>, <c>from</c>, <c>until</c>, <c>on</c> or <c>in</c> is ignored.
    /// </summary>
    /// <exception cref="ArgumentException">The text names no date this parser knows.</exception>
    public static DateTimeOffset ParseDate(string text, DateTimeOffset now, string paramName = "date")
    {
        if (TryParseDate(text, now, out var parsed))
            return parsed;

        throw new ArgumentException(
            $"{paramName} '{text}' is not a date OllMem understands; use e.g. '2024-03-15', 'March 2024', " +
            "'2024', 'yesterday', '3 weeks ago' or 'last month'.", paramName);
    }

    /// <summary>Parse an optional date: null or blank gives null.</summary>
    public static DateTimeOffset? ParseOptionalDate(string? text, DateTimeOffset now, string paramName) =>
        string.IsNullOrWhiteSpace(text) ? null : ParseDate(text, now, paramName);

    public static bool TryParseDate(string? text, DateTimeOffset now, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var raw = text.Trim().ToLowerInvariant().TrimEnd('.');
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);

        // "in 2 weeks" before the prefix "in" is dropped below.
        if (Relative().Match(raw) is { Success: true } future && future.Groups["in"].Success)
        {
            result = Shift(today, future.Groups["unit"].Value, Count(future.Groups["n"].Value));
            return true;
        }

        var s = Prefix().Replace(raw, "").Trim();

        // Year alone, and year-month, before the general parser reads them differently.
        if (Year().Match(s) is { Success: true } y)
        {
            result = new DateTimeOffset(int.Parse(y.Value, CultureInfo.InvariantCulture), 1, 1, 0, 0, 0, TimeSpan.Zero);
            return true;
        }

        if (YearMonthNumeric().Match(s) is { Success: true } ymn &&
            int.Parse(ymn.Groups[2].Value, CultureInfo.InvariantCulture) is var mn and >= 1 and <= 12)
        {
            result = new DateTimeOffset(int.Parse(ymn.Groups[1].Value, CultureInfo.InvariantCulture), mn, 1, 0, 0, 0, TimeSpan.Zero);
            return true;
        }

        if (YearMonth().Match(s) is { Success: true } ym && Month(ym.Groups[2].Value) is { } m1)
        {
            result = new DateTimeOffset(int.Parse(ym.Groups[1].Value, CultureInfo.InvariantCulture), m1, 1, 0, 0, 0, TimeSpan.Zero);
            return true;
        }

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso) &&
            char.IsDigit(s[0]))
        {
            result = iso;
            return true;
        }

        switch (s)
        {
            case "today" or "now":
                result = today;
                return true;
            case "yesterday":
                result = today.AddDays(-1);
                return true;
            case "tomorrow":
                result = today.AddDays(1);
                return true;
        }

        // "March 2024", "Mar 2024", "15 March 2024", "March 15, 2024", "March 15th 2024".
        if (NamedMonth().Match(s) is { Success: true } nm && Month(nm.Groups["month"].Value) is { } m2)
        {
            var year = int.Parse(nm.Groups["year"].Value, CultureInfo.InvariantCulture);
            var day = nm.Groups["day1"].Success ? nm.Groups["day1"].Value
                : nm.Groups["day2"].Success ? nm.Groups["day2"].Value
                : "1";
            var d = int.Parse(day, CultureInfo.InvariantCulture);
            if (d < 1 || d > DateTime.DaysInMonth(year, m2))
                return false;
            result = new DateTimeOffset(year, m2, d, 0, 0, 0, TimeSpan.Zero);
            return true;
        }

        // "3 days ago", "a week ago".
        if (Relative().Match(s) is { Success: true } rel && rel.Groups["ago"].Success)
        {
            result = Shift(today, rel.Groups["unit"].Value, -Count(rel.Groups["n"].Value));
            return true;
        }

        // "last week", "this month", "next year": the start of that period.
        if (Named().Match(s) is { Success: true } named)
        {
            var offset = named.Groups["which"].Value switch { "last" => -1, "next" => 1, _ => 0 };
            var start = named.Groups["unit"].Value switch
            {
                "week" => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
                "month" => new DateTimeOffset(today.Year, today.Month, 1, 0, 0, 0, TimeSpan.Zero),
                _ => new DateTimeOffset(today.Year, 1, 1, 0, 0, 0, TimeSpan.Zero),
            };
            result = Shift(start, named.Groups["unit"].Value, offset);
            return true;
        }

        return false;
    }

    private static int Count(string n) =>
        n is "a" or "an" or "one" ? 1 : int.Parse(n, CultureInfo.InvariantCulture);

    private static DateTimeOffset Shift(DateTimeOffset from, string unit, int count) => unit.TrimEnd('s') switch
    {
        "day" => from.AddDays(count),
        "week" => from.AddDays(7 * count),
        "month" => from.AddMonths(count),
        _ => from.AddYears(count),
    };

    private static int? Month(string name)
    {
        if (name.Length < 3)
            return null;
        for (var i = 0; i < Months.Length; i++)
        {
            if (Months[i].StartsWith(name.TrimEnd('.'), StringComparison.Ordinal))
                return i + 1;
        }

        return null;
    }

    [GeneratedRegex(@"^(since|from|until|till|on|in|as of|starting|beginning)\s+(?=\S)")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex Year();

    [GeneratedRegex(@"^(\d{4})-(\d{1,2})$")]
    private static partial Regex YearMonthNumeric();

    [GeneratedRegex(@"^(\d{4})\s+([a-z]{3,}\.?)$")]
    private static partial Regex YearMonth();

    [GeneratedRegex(@"^(?:(?<day1>\d{1,2})(?:st|nd|rd|th)?\s+)?(?<month>[a-z]{3,}\.?)\s+(?:(?<day2>\d{1,2})(?:st|nd|rd|th)?,?\s+)?(?<year>\d{4})$")]
    private static partial Regex NamedMonth();

    [GeneratedRegex(@"^(?<in>in\s+)?(?<n>\d+|a|an|one)\s+(?<unit>days?|weeks?|months?|years?)(?<ago>\s+ago)?$")]
    private static partial Regex Relative();

    [GeneratedRegex(@"^(?<which>last|this|next)\s+(?<unit>week|month|year)$")]
    private static partial Regex Named();
}
