using System.Globalization;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Skills;

namespace OllMem.Core.Administration;

/// <summary>
/// The person-only side of the skill compiler: preview what a domain's skill
/// would say, see the diff against the installed file, write it after typing
/// the domain to confirm, and bless or unbless one memory. Like
/// <see cref="TrustCommand"/>, it is deliberately not an MCP tool or an API
/// endpoint: an agent may preview a draft (<c>ollmem_compile_skill</c>) but
/// can't install the rules that will steer it.
/// </summary>
/// <remarks>
/// The terminal check stops an agent's ordinary tool call, which runs without
/// one. It is not a security boundary against an agent that deliberately fakes
/// a terminal from a shell it has been given; the client's permission prompt is
/// what stands in the way of that.
/// </remarks>
public sealed class SkillsCommand(
    IMemoryEngine engine,
    IVectorStore store,
    TextReader input,
    TextWriter output,
    bool interactive,
    string homeDirectory)
{
    private const int SuffixLength = 6;

    public const string Usage = """
        Usage: ollmem-mcp skills <command>

          list --owner <owner>                     Declared domains, their projects and how many rules each would hold
          preview <domain> --owner <owner>         Print the SKILL.md the domain would compile to (writes nothing)
          diff <domain> --owner <owner>            Show what compile would change in the installed skill
          compile <domain> --owner <owner>         Show the diff, then write the skill once you type the domain
          bless <id>                               Let one accepted lesson or dead end become a rule without recurring
          unbless <id>                             Undo a bless

        Options for preview, diff and compile:
          --dir <skills dir>      Where skills live (default ~/.claude/skills); the skill goes in <dir>/ollmem-<domain>/SKILL.md
          --min-support <n>       Recordings a rule needs (default 2)

        compile, bless and unbless need an interactive terminal. compile never overwrites a SKILL.md that
        OllMem did not generate, and asks again before overwriting one that was edited by hand.
        """;

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
        {
            await output.WriteLineAsync(Usage);
            return args.Count == 0 ? 2 : 0;
        }

        try
        {
            return args[0] switch
            {
                "list" => await ListAsync(args, ct),
                "preview" => await PreviewAsync(args, ct),
                "diff" => await DiffAsync(args, ct),
                "compile" => await CompileAsync(args, ct),
                "bless" => await BlessAsync(args, true, ct),
                "unbless" => await BlessAsync(args, false, ct),
                _ => await UnknownAsync(args[0]),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"error: {ex.Message}");
            return 1;
        }
    }

    private async Task<int> UnknownAsync(string command)
    {
        await output.WriteLineAsync($"Unknown skills command '{command}'.\n\n{Usage}");
        return 2;
    }

    private async Task<int> ListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var owner = RequireOwner(args);
        var profiles = await engine.ListProjectsAsync(owner, ct: ct);
        if (profiles.Count == 0)
        {
            await output.WriteLineAsync(
                "No project declares a domain yet. An agent declares one with ollmem_set_project " +
                "(e.g. name 'ollmem', domains ['csharp', 'dotnet']).");
            return 0;
        }

        foreach (var domain in profiles.SelectMany(p => p.Domains).Distinct().OrderBy(d => d, StringComparer.Ordinal))
        {
            var draft = await engine.CompileSkillAsync(owner, domain, Options(args), ct: ct);
            var installed = File.Exists(SkillPath(args, draft)) ? "installed" : "not installed";
            await output.WriteLineAsync(
                $"{domain,-20} {draft.Rules.Count,3} rule(s), {draft.BelowThreshold.Count,3} waiting   " +
                $"{draft.Name} ({installed})   projects: {string.Join(", ", draft.Projects)}");
        }

        return 0;
    }

    private async Task<int> PreviewAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var draft = await DraftAsync(args, ct);
        await output.WriteAsync(draft.Markdown);
        await WriteSummaryAsync(draft);
        return 0;
    }

    private async Task<int> DiffAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var draft = await DraftAsync(args, ct);
        var path = SkillPath(args, draft);
        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        var diff = LineDiff.Render(existing, draft.Markdown);
        await output.WriteLineAsync(existing is null ? $"{path} does not exist yet; compile would create it:" : path);
        await output.WriteAsync(diff.Length == 0 ? "No changes.\n" : diff);
        await WriteSummaryAsync(draft);
        return 0;
    }

    private async Task<int> CompileAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!await RequireTerminalAsync())
            return 3;

        var draft = await DraftAsync(args, ct);
        var path = SkillPath(args, draft);
        if (draft.IsEmpty)
        {
            await output.WriteLineAsync(
                $"Nothing to compile for '{draft.Domain}': no lesson or dead end has been recorded " +
                $"{MinSupport(args)}+ times yet ({draft.BelowThreshold.Count} waiting). Nothing written.");
            return 0;
        }

        string? existing = null;
        if (File.Exists(path))
        {
            existing = await File.ReadAllTextAsync(path, ct);
            var (generated, edited) = SkillCompiler.Inspect(existing);
            if (!generated)
            {
                await output.WriteLineAsync(
                    $"Refusing: {path} exists and was not generated by OllMem. Move it aside, or pass --dir.");
                return 1;
            }

            if (edited)
                await output.WriteLineAsync($"Note: {path} was edited by hand since it was generated; compile replaces those edits.");
        }

        var diff = LineDiff.Render(existing, draft.Markdown);
        if (diff.Length == 0)
        {
            await output.WriteLineAsync($"{path} is already up to date.");
            return 0;
        }

        await output.WriteLineAsync(existing is null ? $"Will create {path}:" : $"Will update {path}:");
        await output.WriteAsync(diff);
        await WriteSummaryAsync(draft);
        await output.WriteAsync($"Type the domain ({draft.Domain}) to write this skill: ");
        await output.FlushAsync(ct);
        var typed = (await input.ReadLineAsync(ct))?.Trim();
        if (!string.Equals(typed, draft.Domain, StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync("Not confirmed; nothing written.");
            return 4;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, draft.Markdown, ct);
        File.Move(temp, path, overwrite: true);
        await output.WriteLineAsync($"Wrote {path} ({draft.Rules.Count} rules). Agents load it as the skill '{draft.Name}'.");
        return 0;
    }

    private async Task<int> BlessAsync(IReadOnlyList<string> args, bool bless, CancellationToken ct)
    {
        var verb = bless ? "bless" : "unbless";
        if (args.Count < 2 || !Guid.TryParse(args[1], out var id))
            throw new ArgumentException($"{verb} needs a memory id (a GUID).");
        if (!await RequireTerminalAsync())
            return 3;

        var preview = await store.GetAsync(id, ct);
        if (preview is null || preview.Status == MemoryStatus.Forgotten)
        {
            await output.WriteLineAsync($"No memory {id} (or it was forgotten).");
            return 1;
        }

        await output.WriteLineAsync($"{preview.Id}  {preview.Namespace.Key}  {preview.Trust}  {preview.Status}  project={preview.Project ?? "-"}");
        await output.WriteLineAsync($"    {preview.Statement}");
        if (bless && preview.Outcome == ExperienceOutcome.None && !preview.Tags.Contains("lesson"))
        {
            await output.WriteLineAsync(
                "    Note: this is neither a dead end, an outcome with a lesson, nor tagged 'lesson', " +
                "so no skill will use it.");
        }

        var suffix = id.ToString("N")[^SuffixLength..];
        await output.WriteAsync($"Type the last {SuffixLength} characters of the id ({id}) to {verb} it: ");
        await output.FlushAsync(ct);
        var typed = (await input.ReadLineAsync(ct))?.Trim();
        if (!string.Equals(typed, suffix, StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync("Not confirmed; nothing changed.");
            return 4;
        }

        var node = await engine.BlessAsync(id, bless, ct);
        if (node is null)
        {
            await output.WriteLineAsync($"No memory {id} (or it was forgotten).");
            return 1;
        }

        await output.WriteLineAsync(bless
            ? $"Blessed {id}: the skill compiler makes it a rule without waiting for it to recur."
            : $"Unblessed {id}.");
        return 0;
    }

    private async Task<SkillDraft> DraftAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{args[0]} needs a domain, e.g. `ollmem-mcp skills {args[0]} rust --owner <owner>`.");
        return await engine.CompileSkillAsync(RequireOwner(args), args[1], Options(args), ct: ct);
    }

    private async Task WriteSummaryAsync(SkillDraft draft)
    {
        await output.WriteLineAsync(
            $"-- {draft.Rules.Count} rule(s) from {draft.Sources.Count} memories; {draft.EvidenceCount} lesson(s) and " +
            $"dead end(s) considered; {draft.BelowThreshold.Count} waiting for another recording or a bless. " +
            $"Projects declaring '{draft.Domain}': {(draft.Projects.Count == 0 ? "none" : string.Join(", ", draft.Projects))}.");
    }

    private string SkillPath(IReadOnlyList<string> args, SkillDraft draft)
    {
        var dir = Option(args, "--dir") ?? Path.Combine(homeDirectory, ".claude", "skills");
        if (dir.StartsWith('~'))
            dir = Path.Combine(homeDirectory, dir.TrimStart('~').TrimStart('/', '\\'));
        return Path.Combine(Path.GetFullPath(dir), draft.Name, "SKILL.md");
    }

    private static SkillOptions Options(IReadOnlyList<string> args) =>
        new() { MinSupport = MinSupport(args) };

    private static int MinSupport(IReadOnlyList<string> args)
    {
        var raw = Option(args, "--min-support");
        if (raw is null)
            return SkillOptions.Default.MinSupport;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new ArgumentException("--min-support needs a whole number.");
    }

    private static string RequireOwner(IReadOnlyList<string> args) =>
        Option(args, "--owner") ?? throw new ArgumentException("this command needs --owner <owner>.");

    private async Task<bool> RequireTerminalAsync()
    {
        if (interactive)
            return true;

        await output.WriteLineAsync(
            "Refusing: writing skills and blessing memories need an interactive terminal, so a person does it. " +
            "Run this command yourself in a terminal.");
        return false;
    }

    private static string? Option(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == name)
                return args[i + 1];
        }

        return null;
    }
}
