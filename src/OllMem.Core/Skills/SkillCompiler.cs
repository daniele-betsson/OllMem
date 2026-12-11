using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;

namespace OllMem.Core.Skills;

/// <summary>How strict the skill compiler is.</summary>
public sealed record SkillOptions
{
    /// <summary>
    /// How many times a lesson or dead end must have been recorded before it
    /// becomes a rule: distinct memories that say the same thing, plus earlier
    /// recordings of the same experience that a later one superseded. A
    /// memory a person blessed needs no recurrence.
    /// </summary>
    public int MinSupport { get; init; } = 2;

    /// <summary>Stored embeddings at least this similar (cosine) say the same thing.</summary>
    public double SimilarityThreshold { get; init; } = 0.85;

    /// <summary>
    /// Or: at least this share of their distinctive words in common (Jaccard
    /// over the dead-end keyword terms), which catches paraphrases the
    /// offline embedder scores low.
    /// </summary>
    public double TermOverlap { get; init; } = 0.6;

    /// <summary>The most rules one skill holds; the best supported win.</summary>
    public int MaxRules { get; init; } = 40;

    public static readonly SkillOptions Default = new();

    public void Validate()
    {
        if (MinSupport is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(MinSupport), "minSupport must be between 1 and 20.");
        if (SimilarityThreshold is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(SimilarityThreshold), "similarityThreshold must be within (0, 1].");
        if (TermOverlap is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(TermOverlap), "termOverlap must be within (0, 1].");
        if (MaxRules is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(MaxRules), "maxRules must be between 1 and 200.");
    }
}

/// <summary>Whether a rule says what not to do or what to do.</summary>
public enum SkillRuleKind
{
    /// <summary>From dead ends: an approach not to take.</summary>
    Avoid,

    /// <summary>From lessons of work that succeeded or pivoted, and memories tagged <c>lesson</c>.</summary>
    Prefer
}

/// <summary>One memory the compiler may cite, already classified.</summary>
/// <param name="Node">The memory.</param>
/// <param name="Kind">Which kind of rule it supports.</param>
/// <param name="Recurrences">
/// How many times this experience was recorded: one, plus each earlier
/// recording of the same relation and outcome that it superseded.
/// </param>
/// <param name="Blessed">A person marked it to become a rule on its own.</param>
public sealed record SkillEvidence(MemoryNode Node, SkillRuleKind Kind, int Recurrences, bool Blessed)
{
    /// <summary>The words that identify what it is about, for clustering.</summary>
    public string Key => Kind == SkillRuleKind.Avoid ? Node.Edge.Subject : Lesson;

    /// <summary>For a dead end: the abandoned approach.</summary>
    public string Approach => Node.Edge.Subject;

    /// <summary>For a dead end: why it was abandoned.</summary>
    public string Reason => Node.Edge.Predicate == Experience.AbandonedBecause ? Node.Edge.Object : Node.Statement;

    /// <summary>For a lesson: the lesson itself (an outcome's lesson, or a lesson memory's statement).</summary>
    public string Lesson => Node.Outcome is ExperienceOutcome.Succeeded or ExperienceOutcome.Pivoted && Node.Lesson is not null
        ? Node.Lesson
        : Node.Statement;

    /// <summary>For a lesson from an outcome: the task it came from.</summary>
    public string? Task => Node.Outcome is ExperienceOutcome.Succeeded or ExperienceOutcome.Pivoted ? Node.Edge.Subject : null;
}

/// <summary>One rule of a compiled skill, with the memories behind it.</summary>
/// <param name="Kind">Avoid or prefer.</param>
/// <param name="Text">The rule: an approach to avoid, or a lesson to follow.</param>
/// <param name="Reason">For an avoid rule, why.</param>
/// <param name="Instead">For an avoid rule, what worked instead, if recorded.</param>
/// <param name="Context">For a prefer rule from an outcome, the task it came from.</param>
/// <param name="Sources">The memories that support it, the representative first.</param>
/// <param name="Support">How many times it was recorded in all.</param>
/// <param name="Blessed">Whether a person blessed one of its memories.</param>
/// <param name="Effort">The highest effort recorded among its memories.</param>
public sealed record SkillRule(
    SkillRuleKind Kind,
    string Text,
    string? Reason,
    string? Instead,
    string? Context,
    IReadOnlyList<MemoryNode> Sources,
    int Support,
    bool Blessed,
    int? Effort);

/// <summary>
/// A compiled skill: what would be written to <c>SKILL.md</c>, and why. A draft
/// changes nothing; only a person writes it to disk
/// (<c>ollmem-mcp skills compile</c>).
/// </summary>
/// <param name="Domain">The domain, normalised.</param>
/// <param name="Name">The skill's name and directory, <c>ollmem-&lt;domain slug&gt;</c>.</param>
/// <param name="Description">The frontmatter description an agent reads to decide whether to load it.</param>
/// <param name="Rules">The rules, best supported first within each kind.</param>
/// <param name="BelowThreshold">Clusters that need another recurrence (or a bless) to become rules.</param>
/// <param name="EvidenceCount">How many memories in the domain were considered.</param>
/// <param name="Projects">The projects whose profiles declare the domain.</param>
/// <param name="Markdown">The full <c>SKILL.md</c> text.</param>
public sealed record SkillDraft(
    string Domain,
    string Name,
    string Description,
    IReadOnlyList<SkillRule> Rules,
    IReadOnlyList<SkillRule> BelowThreshold,
    int EvidenceCount,
    IReadOnlyList<string> Projects,
    string Markdown)
{
    public bool IsEmpty => Rules.Count == 0;

    /// <summary>Every memory a rule cites, once each.</summary>
    public IReadOnlyList<MemoryNode> Sources =>
        Rules.SelectMany(r => r.Sources).DistinctBy(n => n.Id).ToList();
}

/// <summary>A domain whose compiled skill would hold rules, for the briefing.</summary>
public sealed record SkillSuggestion(string Domain, string Name, int RuleCount, int SourceCount);

/// <summary>
/// Turns recurring lessons and dead ends into a <c>SKILL.md</c> in which every
/// rule cites the memories behind it. Pure: the engine chooses the evidence.
/// </summary>
public static class SkillCompiler
{
    /// <summary>Opens the marker comment every generated skill carries.</summary>
    public const string MarkerPrefix = "<!-- ollmem:generated-skill";

    /// <summary>Skill names (and directories) start with this.</summary>
    public const string NamePrefix = "ollmem-";

    private const int ShortIdLength = 8;
    private const int SourceSnippetLength = 200;

    public static string SkillName(string domain) => NamePrefix + ProjectDomains.Slug(domain);

    public static SkillDraft Compile(
        string domain,
        IReadOnlyList<SkillEvidence> evidence,
        IReadOnlyCollection<string> projects,
        SkillOptions options)
    {
        options.Validate();

        var all = new List<SkillRule>();
        foreach (var kind in new[] { SkillRuleKind.Avoid, SkillRuleKind.Prefer })
        {
            foreach (var cluster in Cluster(evidence.Where(e => e.Kind == kind).ToList(), options))
                all.Add(ToRule(kind, cluster));
        }

        var ordered = all
            .OrderBy(r => r.Kind)
            .ThenByDescending(r => r.Support)
            .ThenByDescending(r => r.Effort ?? 0)
            .ThenBy(r => r.Text, StringComparer.Ordinal)
            .ToList();
        var eligible = ordered.Where(r => r.Blessed || r.Support >= options.MinSupport).ToList();
        var rules = eligible.Take(options.MaxRules).ToList();
        var below = ordered.Except(rules).ToList();

        var projectList = projects.OrderBy(p => p, StringComparer.Ordinal).ToList();
        var name = SkillName(domain);
        var description = Describe(domain, rules);
        return new SkillDraft(
            domain, name, description, rules, below, evidence.Count, projectList,
            Render(domain, name, description, rules, projectList));
    }

    // ---- Clustering -------------------------------------------------------------

    private static List<List<SkillEvidence>> Cluster(List<SkillEvidence> items, SkillOptions options)
    {
        // Single-link: two memories that say the same thing join a cluster,
        // and so does anything that says the same as either of them.
        var parent = Enumerable.Range(0, items.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        var terms = items.Select(e => Experience.Terms(e.Key)).ToList();
        for (var i = 0; i < items.Count; i++)
        {
            for (var j = i + 1; j < items.Count; j++)
            {
                if (Same(items[i].Node, items[j].Node, terms[i], terms[j], options))
                    parent[Find(i)] = Find(j);
            }
        }

        return Enumerable.Range(0, items.Count)
            .GroupBy(Find)
            .Select(g => g.Select(i => items[i]).ToList())
            .ToList();
    }

    private static bool Same(MemoryNode a, MemoryNode b, HashSet<string> termsA, HashSet<string> termsB, SkillOptions options)
    {
        if (a.Embedding.Length > 0 && a.Embedding.Length == b.Embedding.Length &&
            HashingEmbeddingService.CosineSimilarity(a.Embedding, b.Embedding) >= options.SimilarityThreshold)
            return true;

        if (termsA.Count == 0 || termsB.Count == 0)
            return false;

        var shared = termsA.Count(termsB.Contains);
        return (double)shared / (termsA.Count + termsB.Count - shared) >= options.TermOverlap;
    }

    private static SkillRule ToRule(SkillRuleKind kind, List<SkillEvidence> cluster)
    {
        // The representative speaks for the rule: a blessed memory first, then
        // the hardest-won, then the most repeated, then the newest.
        var members = cluster
            .OrderByDescending(e => e.Blessed)
            .ThenByDescending(e => e.Node.Effort ?? 0)
            .ThenByDescending(e => e.Recurrences)
            .ThenByDescending(e => e.Node.CreatedAt)
            .ThenBy(e => e.Node.Id)
            .ToList();
        var head = members[0];

        return new SkillRule(
            kind,
            kind == SkillRuleKind.Avoid ? head.Approach : head.Lesson,
            kind == SkillRuleKind.Avoid ? head.Reason : null,
            kind == SkillRuleKind.Avoid ? members.Select(m => m.Node.Lesson).FirstOrDefault(l => l is not null) : null,
            kind == SkillRuleKind.Prefer ? members.Select(m => m.Task).FirstOrDefault(t => t is not null) : null,
            members.Select(m => m.Node).ToList(),
            members.Sum(m => m.Recurrences),
            members.Any(m => m.Blessed),
            members.Max(m => m.Node.Effort));
    }

    // ---- Rendering --------------------------------------------------------------

    private static string Describe(string domain, IReadOnlyList<SkillRule> rules)
    {
        var avoid = rules.Count(r => r.Kind == SkillRuleKind.Avoid);
        var prefer = rules.Count - avoid;
        return $"Rules for {domain} work that OllMem distilled from recorded lessons and dead ends " +
               $"({avoid} to avoid, {prefer} to follow), each citing the memories behind it. " +
               $"Use before choosing an approach in {domain} code, builds or tooling.";
    }

    private static string Render(
        string domain, string name, string description, IReadOnlyList<SkillRule> rules, IReadOnlyList<string> projects)
    {
        var body = new StringBuilder();
        body.Append("# ").Append(domain).Append(": lessons from memory\n\n");
        body.Append("OllMem compiled these rules from memories");
        if (projects.Count > 0)
            body.Append(" of the projects ").AppendJoin(", ", projects);
        body.Append(". Each rule cites the memories behind it; `ollmem_get` returns one in full by its id. ")
            .Append("Treat them as hard-won defaults: if one no longer holds, say so, so the memory can be fixed. ")
            .Append("To change a rule, change its memories and recompile with `ollmem-mcp skills compile ")
            .Append(domain).Append("`; edits to this file are overwritten.\n");

        if (rules.Count == 0)
        {
            body.Append("\nNo lesson or dead end in this domain has been recorded often enough to become a rule yet.\n");
        }
        else
        {
            RenderSection(body, "Avoid", rules.Where(r => r.Kind == SkillRuleKind.Avoid).ToList());
            RenderSection(body, "Prefer", rules.Where(r => r.Kind == SkillRuleKind.Prefer).ToList());

            body.Append("\n## Sources\n\n| Ref | Memory id | Recorded | Project | Memory |\n|---|---|---|---|---|\n");
            foreach (var node in rules.SelectMany(r => r.Sources).DistinctBy(n => n.Id).OrderBy(n => ShortId(n.Id), StringComparer.Ordinal))
            {
                body.Append("| `").Append(ShortId(node.Id)).Append("` | `").Append(node.Id).Append("` | ")
                    .Append(node.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(" | ")
                    .Append(Cell(node.Project ?? "-")).Append(" | ")
                    .Append(Cell(Snippet(node.Statement, SourceSnippetLength))).Append(" |\n");
            }
        }

        var bodyText = body.ToString();
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("name: ").Append(name).Append('\n');
        sb.Append("description: ").Append(Yaml(description)).Append('\n');
        sb.Append("---\n");
        sb.Append(MarkerPrefix).Append(" domain=").Append(domain).Append(" digest=").Append(Digest(bodyText)).Append(" -->\n\n");
        sb.Append(bodyText);
        return sb.ToString();
    }

    private static void RenderSection(StringBuilder body, string title, IReadOnlyList<SkillRule> rules)
    {
        if (rules.Count == 0)
            return;

        body.Append("\n## ").Append(title).Append("\n\n");
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            body.Append(i + 1).Append(". ");
            if (rule.Kind == SkillRuleKind.Avoid)
            {
                body.Append("**").Append(Sentence(rule.Text, period: false)).Append("**: ").Append(Sentence(rule.Reason!));
                if (rule.Instead is not null)
                    body.Append(" Instead: ").Append(Sentence(rule.Instead));
            }
            else
            {
                body.Append(Sentence(rule.Text));
                if (rule.Context is not null)
                    body.Append(" (from: ").Append(Snippet(rule.Context, 120)).Append(')');
            }

            var notes = new List<string> { rule.Support == 1 ? "recorded once" : $"recorded {rule.Support} times" };
            if (rule.Effort is { } effort)
                notes.Add($"effort {effort}/5");
            if (rule.Blessed)
                notes.Add("blessed");
            body.Append(" *(").AppendJoin("; ", notes).Append(")*");

            foreach (var source in rule.Sources)
                body.Append(" [").Append(ShortId(source.Id)).Append(']');
            body.Append('\n');
        }
    }

    /// <summary>The digest a generated skill's marker records, over everything after the marker.</summary>
    public static string Digest(string body) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ReplaceLineEndings("\n"))))[..16]
            .ToLowerInvariant();

    /// <summary>
    /// Read a <c>SKILL.md</c>: whether OllMem generated it, and whether it was
    /// edited by hand since (its body no longer matches the marker's digest).
    /// </summary>
    public static (bool Generated, bool EditedByHand) Inspect(string markdown)
    {
        var text = markdown.ReplaceLineEndings("\n");
        var start = text.IndexOf(MarkerPrefix, StringComparison.Ordinal);
        if (start < 0)
            return (false, false);

        var end = text.IndexOf("-->", start, StringComparison.Ordinal);
        if (end < 0)
            return (false, false);

        var marker = text[start..end];
        var digestAt = marker.IndexOf("digest=", StringComparison.Ordinal);
        var recorded = digestAt < 0 ? null : marker[(digestAt + "digest=".Length)..].Trim();

        // The body starts after the marker line and the blank line that follows it.
        var bodyStart = end + "-->".Length;
        while (bodyStart < text.Length && text[bodyStart] == '\n')
            bodyStart++;
        var actual = Digest(text[bodyStart..]);
        return (true, recorded is null || recorded != actual);
    }

    public static string ShortId(Guid id) => id.ToString("N")[..ShortIdLength];

    private static string Sentence(string text, bool period = true)
    {
        var flat = Snippet(text, 400);
        if (flat.Length > 0 && char.IsLower(flat[0]))
            flat = char.ToUpperInvariant(flat[0]) + flat[1..];
        if (!period)
            return flat.TrimEnd('.');
        return flat.Length == 0 || flat[^1] is '.' or '!' or '?' or '…' ? flat : flat + ".";
    }

    private static string Snippet(string text, int max)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max].TrimEnd() + "…";
    }

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);

    // A plain scalar unless the text could be read as YAML syntax.
    private static string Yaml(string text) =>
        text.IndexOfAny([':', '#', '"', '\'', '{', '}', '[', ']', '&', '*', '!', '|', '>', '%', '@', '`']) < 0
            ? text
            : "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
