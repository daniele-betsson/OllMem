using System.Globalization;
using System.Text;
using OllMem.Core.Abstractions;

namespace OllMem.Core.Domain;

/// <summary>Limits for a briefing. The defaults keep it to a few hundred tokens.</summary>
public sealed record BriefingOptions
{
    public int PreferenceLimit { get; init; } = 8;
    public int ProjectFactLimit { get; init; } = 10;
    public int DeadEndLimit { get; init; } = 8;

    /// <summary>How far back "what changed recently" looks.</summary>
    public int ChangeWindowDays { get; init; } = 7;
    public int ChangeLimit { get; init; } = 5;

    /// <summary>A current memory not used for this long counts as stale.</summary>
    public int StaleAfterDays { get; init; } = 90;
    public int StaleLimit { get; init; } = 5;
    public int CandidateLimit { get; init; } = 5;

    /// <summary>How many compilable skills to suggest; 0 leaves the section out.</summary>
    public int SkillSuggestionLimit { get; init; } = 5;

    /// <summary>How many pending conflicts to list; 0 leaves the section out.</summary>
    public int ConflictLimit { get; init; } = 3;

    public static readonly BriefingOptions Default = new();
}

/// <summary>A fact that was replaced recently: what it said before and what replaced it.</summary>
public sealed record BriefingChange(MemoryNode Previous, MemoryNode? Current, DateTimeOffset ChangedAt);

/// <summary>
/// What an agent should know at the start of a session, in one call: see
/// <see cref="Abstractions.IMemoryEngine.BriefingAsync"/>.
/// </summary>
/// <param name="ProjectFacts">
/// With a project, its current facts; without one, the top agent lessons that
/// belong to no project.
/// </param>
/// <param name="StaleCount">How many memories are stale in all; <paramref name="Stale"/> holds the oldest.</param>
/// <param name="CandidateCount">How many current candidates await a person's confirmation in all.</param>
/// <param name="SkillSuggestions">
/// Domains (of the project, or every declared domain) whose recurring lessons
/// and dead ends would compile into a skill. Suggested, never loaded: a person
/// writes a skill with <c>ollmem-mcp skills compile</c>.
/// </param>
/// <param name="OpenConflicts">The newest pairs held for review; <paramref name="ConflictCount"/> counts them all.</param>
public sealed record Briefing(
    string Owner,
    string? Project,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<MemoryNode> DeadEnds,
    IReadOnlyList<MemoryNode> Preferences,
    IReadOnlyList<MemoryNode> ProjectFacts,
    IReadOnlyList<BriefingChange> RecentChanges,
    IReadOnlyList<MemoryNode> Stale,
    int StaleCount,
    IReadOnlyList<MemoryNode> Candidates,
    int CandidateCount,
    IReadOnlyList<TopicSuppression> Suppressions,
    BriefingOptions Options,
    IReadOnlyList<Skills.SkillSuggestion>? SkillSuggestions = null,
    IReadOnlyList<MemoryConflict>? OpenConflicts = null,
    int ConflictCount = 0)
{
    public IReadOnlyList<Skills.SkillSuggestion> SkillSuggestions { get; init; } = SkillSuggestions ?? [];
    public IReadOnlyList<MemoryConflict> OpenConflicts { get; init; } = OpenConflicts ?? [];

    public bool IsEmpty =>
        DeadEnds.Count == 0 && Preferences.Count == 0 && ProjectFacts.Count == 0 && RecentChanges.Count == 0 &&
        StaleCount == 0 && CandidateCount == 0 && Suppressions.Count == 0 && this.SkillSuggestions.Count == 0 &&
        ConflictCount == 0;

    private const int SnippetLength = 160;

    /// <summary>
    /// The briefing as one compact block of text, the form a session-start hook
    /// injects. Empty sections are left out; only stale memories and open
    /// conflicts carry ids, because those are the actions the briefing invites.
    /// </summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        sb.Append("OllMem briefing for owner '").Append(Owner).Append('\'');
        if (Project is not null)
            sb.Append(", project '").Append(Project).Append('\'');
        sb.Append(" (").Append(GeneratedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(")\n");

        if (IsEmpty)
        {
            sb.Append("No memories yet. Remember durable facts with ollmem_remember as you learn them.\n");
            return sb.ToString();
        }

        Section(sb, "Dead ends - do not retry these", DeadEnds, n =>
            $"{n.Edge.Subject}: {(n.Edge.Predicate == Experience.AbandonedBecause ? n.Edge.Object : Snippet(n.Statement))}" +
            (n.Lesson is null ? "" : $" Instead: {Snippet(n.Lesson)}"));
        Section(sb, "User preferences", Preferences, n => Snippet(n.Statement));
        Section(sb, Project is null ? "Agent lessons" : $"Project facts ({Project})", ProjectFacts, n => Snippet(n.Statement));
        Section(sb, $"Changed in the last {Options.ChangeWindowDays} days", RecentChanges, c =>
            $"{Snippet(c.Current?.Statement ?? "(retired)")} (was: {Snippet(c.Previous.Statement)})");

        if (StaleCount > 0)
        {
            Section(sb,
                $"Stale - unused for {Options.StaleAfterDays}+ days ({StaleCount} in all); archive with ollmem_archive if out of date",
                Stale, n => $"{Snippet(n.Statement)} [{n.Id}]");
        }

        if (ConflictCount > 0)
        {
            Section(sb,
                $"Conflicts awaiting review ({ConflictCount} in all; both sides stay current until resolved). " +
                "Resolve with ollmem_resolve once you or the user know which is right",
                this.OpenConflicts, c =>
                    $"{Snippet(c.Newer.Statement)} vs older: {Snippet(c.Older.Statement)} " +
                    $"(confidence {c.Record.Confidence:0.##}) [{c.Older.Id} / {c.Newer.Id}]");
        }

        if (CandidateCount > 0)
        {
            var title =
                $"Awaiting confirmation ({CandidateCount} model-derived candidates; the user reviews them with `ollmem-mcp trust list`)";
            if (Candidates.Count == 0)
                sb.Append(title).Append(": all shown above.\n");
            else
                Section(sb, title, Candidates, n => Snippet(n.Statement));
        }

        if (SkillSuggestions.Count > 0)
        {
            Section(sb,
                "Skills ready to compile (the user reviews and writes one with `ollmem-mcp skills compile <domain>`)",
                SkillSuggestions, s => $"{s.Domain}: {s.RuleCount} rule(s) from {s.SourceCount} memories, as {s.Name}");
        }

        if (Suppressions.Count > 0)
            sb.Append("Suppressed topics (never bring up): ").AppendJoin(", ", Suppressions.Select(s => s.Topic)).Append('\n');

        return sb.ToString();
    }

    private static void Section<T>(StringBuilder sb, string title, IReadOnlyList<T> items, Func<T, string> line)
    {
        if (items.Count == 0)
            return;

        sb.Append(title).Append(":\n");
        foreach (var item in items)
            sb.Append("- ").Append(line(item)).Append('\n');
    }

    private static string Snippet(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= SnippetLength ? flat : flat[..SnippetLength].TrimEnd() + "…";
    }
}
