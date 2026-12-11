using System.ComponentModel;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Experience and the graveyard, plus the session-start briefing. None of
// these can change trust: experience records are explicit statements by the
// caller, so they are stored like ollmem_remember (Remembered, Accepted).
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_log_abandoned")]
    [Description("Record a dead end the moment you give up on an approach: what was tried, why it failed, and what " +
                 "worked instead. Stored as the triple (approach, abandoned_because, reason). Later recalls list it " +
                 "first, and the Claude Code pre-tool-use hook blocks Edit/Write/Bash calls that repeat it. Name the " +
                 "approach with its distinctive words (e.g. 'onnxruntime on alpine'), since matching is by keyword.")]
    public static async Task<string> LogAbandonedAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Memory tier: user, agent, or session. Usually agent.")] string scope,
        [Description("Identifier within the scope.")] string scopeId,
        [Description("The approach that was abandoned, e.g. 'onnxruntime on alpine'.")] string approach,
        [Description("Why it was abandoned, e.g. 'SIGILL on musl'.")] string reason,
        [Description("Optional: what worked instead, e.g. 'debian-slim base image'.")] string? insteadUse = null,
        [Description("Optional effort spent finding out, 1 (trivial) to 5 (days lost).")] int? effort = null,
        [Description("Optional project, e.g. the repository name. Dead ends with no project apply everywhere.")]
        string? project = null,
        [Description("Optional tags (at most 20).")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var result = await Run(() => engine.LogAbandonedAsync(
            ns, approach, reason, insteadUse, effort, Labels(project, tags), ct));
        return Serialize(new { stored = ToMemory(result.Node), supersededId = result.SupersededId, outcome = result.Outcome.ToString() });
    }

    [McpServerTool(Name = "ollmem_record_outcome")]
    [Description("Record how a piece of work ended: succeeded, pivoted or abandoned, with an effort score 1-5. Stored " +
                 "as the triple (task, outcome, <outcome>), one current outcome per task, so a later outcome " +
                 "supersedes an earlier one. Hard-won successes (high effort) rank higher in recall. An abandoned " +
                 "outcome is a dead end and needs a summary saying why; for a specific failed approach prefer " +
                 "ollmem_log_abandoned.")]
    public static async Task<string> RecordOutcomeAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Memory tier: user, agent, or session. Usually agent.")] string scope,
        [Description("Identifier within the scope.")] string scopeId,
        [Description("The task, e.g. 'migrate the API to .NET 10'.")] string task,
        [Description("succeeded, pivoted or abandoned.")] string outcome,
        [Description("Optional effort, 1 (trivial) to 5 (hard-won).")] int? effort = null,
        [Description("What happened; required when abandoned.")] string? summary = null,
        [Description("Optional lesson worth keeping (for abandoned: what worked instead).")] string? lesson = null,
        [Description("Optional project, e.g. the repository name.")] string? project = null,
        [Description("Optional tags (at most 20).")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var result = await Run(() => engine.RecordOutcomeAsync(
            ns, task, Experience.ParseOutcome(outcome), effort, summary, lesson, Labels(project, tags), ct));
        return Serialize(new { stored = ToMemory(result.Node), supersededId = result.SupersededId, outcome = result.Outcome.ToString() });
    }

    [McpServerTool(Name = "ollmem_check_abandoned")]
    [Description("Before trying an approach, check whether it is a known dead end. A fast keyword match (no " +
                 "embedding) of the text against every current dead end of this owner and its linked owners. " +
                 "strong=true means every word of the approach matched. Writes nothing.")]
    public static async Task<string> CheckAbandonedAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The plan, command or approach to check, e.g. 'build onnxruntime in an alpine image'.")] string text,
        [Description("Optional project: its dead ends plus those with no project.")] string? project = null,
        [Description("Maximum matches (1-50). Default 5.")] int limit = 5,
        CancellationToken ct = default)
    {
        var matches = await Run(() => engine.CheckAbandonedAsync(owner, text, project, limit, includeLinkedOwners: true, ct));
        return Serialize(new
        {
            count = matches.Count,
            deadEnds = matches.Select(m => new
            {
                id = m.Node.Id,
                approach = m.Approach,
                reason = m.Reason,
                insteadUse = m.Node.Lesson,
                effort = m.Node.Effort,
                project = m.Node.Project,
                strong = m.Strong,
                coverage = Math.Round(m.Coverage, 2),
                matchedTerms = m.MatchedTerms,
                statement = m.Node.Statement,
            }),
        });
    }

    [McpServerTool(Name = "ollmem_briefing")]
    [Description("Start-of-session briefing in one compact block: dead ends not to retry, the user's top " +
                 "preferences, the project's current facts, what changed recently, stale memories, candidates " +
                 "awaiting confirmation and suppressed topics. Call it once at the start of work (the Claude Code " +
                 "session-start hook already injects it). Does not count as an access.")]
    public static async Task<string> BriefingAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Optional project, e.g. the repository name.")] string? project = null,
        [Description("'text' (default, token-cheap) or 'json'.")] string format = "text",
        CancellationToken ct = default)
    {
        var briefing = await Run(() => engine.BriefingAsync(owner, project, null, includeLinkedOwners: true, ct));
        if (!string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            return briefing.ToText();

        return Serialize(new
        {
            owner = briefing.Owner,
            project = briefing.Project,
            generatedAt = briefing.GeneratedAt,
            deadEnds = briefing.DeadEnds.Select(ToMemory),
            preferences = briefing.Preferences.Select(ToMemory),
            projectFacts = briefing.ProjectFacts.Select(ToMemory),
            recentChanges = briefing.RecentChanges.Select(c => new
            {
                previous = ToMemory(c.Previous),
                current = c.Current is null ? null : ToMemory(c.Current),
                changedAt = c.ChangedAt,
            }),
            staleCount = briefing.StaleCount,
            stale = briefing.Stale.Select(ToMemory),
            candidateCount = briefing.CandidateCount,
            candidates = briefing.Candidates.Select(ToMemory),
            suppressions = briefing.Suppressions.Select(s => s.Topic),
            skillSuggestions = briefing.SkillSuggestions.Select(s => new
            {
                domain = s.Domain,
                name = s.Name,
                ruleCount = s.RuleCount,
                sourceCount = s.SourceCount,
            }),
            conflictCount = briefing.ConflictCount,
            conflicts = briefing.OpenConflicts.Select(ToConflict),
        });
    }
}
