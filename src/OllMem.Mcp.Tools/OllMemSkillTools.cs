using System.ComponentModel;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Skills;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Project domains (roadmap 3.5) and the skill compiler (5.1). An agent may
// declare a project's domains and preview a compiled skill; writing the
// SKILL.md and blessing a memory are a person's acts (`ollmem-mcp skills`),
// so no tool here can change which rules end up steering an agent.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_set_project")]
    [Description("Declare the work-type domains a project belongs to (e.g. name 'ollmem', domains ['csharp', " +
                 "'dotnet', 'sqlite']) and optionally its stack. Recall with domain='csharp' then reaches every " +
                 "project declaring it, and the skill compiler gathers that domain's lessons from them. Aliases are " +
                 "resolved (py=python, k8s=kubernetes, ts=typescript). Declaring again replaces the profile.")]
    public static async Task<string> SetProjectAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Memory tier: user, agent, or session. Usually agent.")] string scope,
        [Description("Identifier within the scope.")] string scopeId,
        [Description("The project, e.g. the repository name.")] string name,
        [Description("Its domains, e.g. ['rust', 'docker'] (at most 20).")] string[] domains,
        [Description("Optional stack, free text, e.g. '.NET 10, ASP.NET Core, SQLite'.")] string? stack = null,
        CancellationToken ct = default)
    {
        var ns = ResolveNamespace(owner, scope, scopeId);
        var result = await Run(() => engine.SetProjectAsync(ns, name, domains ?? [], stack, ct));
        return Serialize(new
        {
            project = ToProfile(result.Profile),
            domainsOutcome = result.Domains.Outcome.ToString(),
            stackOutcome = result.Stack?.Outcome.ToString(),
        });
    }

    [McpServerTool(Name = "ollmem_projects")]
    [Description("List the declared project profiles (name, domains, stack) of this owner and its linked owners, " +
                 "optionally only those declaring a domain.")]
    public static async Task<string> ProjectsAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("Optional domain, e.g. 'docker'.")] string? domain = null,
        CancellationToken ct = default)
    {
        var profiles = await Run(() => engine.ListProjectsAsync(owner, domain, includeLinkedOwners: true, ct));
        return Serialize(new { count = profiles.Count, projects = profiles.Select(ToProfile) });
    }

    [McpServerTool(Name = "ollmem_compile_skill")]
    [Description("Preview the skill (SKILL.md) a domain's recurring lessons and dead ends compile to: every rule " +
                 "cites the memories behind it, and needs two or more recordings (or a person's bless). Only " +
                 "accepted memories of projects declaring the domain, or tagged with it, count. Read-only: it " +
                 "writes nothing. Only the user installs a skill, with `ollmem-mcp skills compile <domain>` in a " +
                 "terminal; tell them when one is worth installing.")]
    public static async Task<string> CompileSkillAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The domain, e.g. 'docker'.")] string domain,
        [Description("Recordings a rule needs (1-20). Default 2.")] int minSupport = 2,
        [Description("'markdown' (default: the SKILL.md text and a summary) or 'json' (the rules and their sources).")]
        string format = "markdown",
        CancellationToken ct = default)
    {
        var draft = await Run(() => engine.CompileSkillAsync(
            owner, domain, new SkillOptions { MinSupport = minSupport }, includeLinkedOwners: true, ct));
        var summary =
            $"Preview only, nothing written. {draft.Rules.Count} rule(s) from {draft.Sources.Count} memories; " +
            $"{draft.BelowThreshold.Count} more waiting for another recording or a bless. The user installs it as " +
            $"'{draft.Name}' with `ollmem-mcp skills compile {draft.Domain} --owner {owner.Trim()}`.";

        if (!string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            return summary + "\n\n" + draft.Markdown;

        return Serialize(new
        {
            domain = draft.Domain,
            name = draft.Name,
            description = draft.Description,
            projects = draft.Projects,
            evidenceCount = draft.EvidenceCount,
            rules = draft.Rules.Select(ToRule),
            belowThreshold = draft.BelowThreshold.Select(ToRule),
            note = summary,
            markdown = draft.Markdown,
        });
    }

    private static object ToProfile(ProjectProfile p) => new
    {
        name = p.Name,
        domains = p.Domains,
        stack = p.Stack,
        updatedAt = p.UpdatedAt,
        memoryIds = p.Memories.Select(m => m.Id),
    };

    private static object ToRule(SkillRule r) => new
    {
        kind = r.Kind.ToString(),
        text = r.Text,
        reason = r.Reason,
        instead = r.Instead,
        context = r.Context,
        support = r.Support,
        blessed = r.Blessed,
        effort = r.Effort,
        sources = r.Sources.Select(s => s.Id),
    };
}
