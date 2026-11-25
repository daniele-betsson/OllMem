namespace OllMem.Core.Domain;

/// <summary>
/// Normalisation and validation for the labels a memory carries: tags, its
/// project and reinstate hints. All of them are compared case-insensitively,
/// so they are stored trimmed and lower-cased.
/// </summary>
public static class MemoryLabels
{
    public const int MaxTags = 20;
    public const int MaxLabelLength = 64;
    public const int MaxProjectLength = 200;
    public const int MaxHints = 20;

    /// <summary>Trim, lower-case and de-duplicate tags; rejects too many or too long.</summary>
    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags) =>
        NormalizeList(tags, MaxTags, "tags");

    /// <summary>Same rules as tags, for reinstate hints.</summary>
    public static IReadOnlyList<string> NormalizeHints(IEnumerable<string>? hints) =>
        NormalizeList(hints, MaxHints, "reinstateHints");

    /// <summary>Trim and lower-case a project name; blank means no project.</summary>
    public static string? NormalizeProject(string? project)
    {
        if (string.IsNullOrWhiteSpace(project))
            return null;

        var value = project.Trim().ToLowerInvariant();
        if (value.Length > MaxProjectLength)
            throw new ArgumentException($"project must be at most {MaxProjectLength} characters.", nameof(project));
        return value;
    }

    private static IReadOnlyList<string> NormalizeList(IEnumerable<string>? values, int max, string name)
    {
        if (values is null)
            return [];

        var result = new List<string>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var value = raw.Trim().ToLowerInvariant();
            if (value.Length > MaxLabelLength)
                throw new ArgumentException($"each of {name} must be at most {MaxLabelLength} characters.", name);
            if (!result.Contains(value))
                result.Add(value);
        }

        if (result.Count > max)
            throw new ArgumentException($"at most {max} {name} are allowed.", name);
        return result;
    }
}
