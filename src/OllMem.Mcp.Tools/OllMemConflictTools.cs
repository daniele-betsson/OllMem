using System.ComponentModel;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// The conflict review queue. Every resolution is reversible (reopened brings
// a pair back) and audited, and none touches trust, so an agent with the
// context to judge a pair may resolve it; a person can do the same over REST
// or in the admin panel.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_conflicts")]
    [Description("List contradictions between memories, newest first. When a new fact seems to replace an older one " +
                 "but the reconciler is not confident, both stay current and the pair is listed here as pending. " +
                 "Supersessions that were applied are recorded too (state 'applied'), so a wrong one can be undone. " +
                 "Resolve a pair with ollmem_resolve.")]
    public static async Task<string> ConflictsAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("pending (default), applied, confirmed, both_valid, both_wrong, false_positive, or all.")]
        string? state = null,
        [Description("Maximum pairs to return (1-200). Default 20.")] int limit = 20,
        CancellationToken ct = default)
    {
        var filter = state is null ? ConflictState.Pending : ParseConflictState(state);
        var list = await Run(() => engine.ListConflictsAsync(
            owner, filter, Math.Clamp(limit, 1, 200), includeLinkedOwners: true, ct));

        return Serialize(new
        {
            count = list.Count,
            state = filter is { } s ? Conflicts.ToWireName(s) : "all",
            conflicts = list.Select(ToConflict),
            hint = list.Count > 0 && filter == ConflictState.Pending
                ? "Resolve each with ollmem_resolve(older, newer, outcome) when you know which is right; ask the user if you don't."
                : null,
        });
    }

    [McpServerTool(Name = "ollmem_resolve")]
    [Description("Resolve the recorded conflict between two memories (ids in either order). outcome: 'supersedes' " +
                 "(the newer replaces the older, retiring it if still current), 'both_valid' (both true; undoes a " +
                 "supersession), 'false_positive' (not about the same thing; undoes a supersession), 'both_wrong' " +
                 "(archives both), or 'reopened' (undoes a supersession and puts the pair back as pending). Every " +
                 "change is audited and can be reopened. Only resolve what you or the user actually know.")]
    public static async Task<string> ResolveAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("One memory of the pair (a GUID).")] string idA,
        [Description("The other memory of the pair (a GUID).")] string idB,
        [Description("supersedes, both_valid, both_wrong, false_positive or reopened.")] string outcome,
        [Description("Optional reason, kept in the audit log.")] string? reason = null,
        CancellationToken ct = default)
    {
        var a = ParseId(idA);
        var b = ParseId(idB);
        var result = await Run(() => engine.ResolveConflictAsync(
            owner, a, b, Conflicts.ParseResolution(outcome), reason, includeLinkedOwners: true, ct));
        if (result is null)
            return Serialize(new { found = false, idA, idB });

        return Serialize(new
        {
            found = true,
            changed = result.Changed,
            previousState = Conflicts.ToWireName(result.PreviousState),
            conflict = ToConflict(result.Conflict),
        });
    }

    private static ConflictState? ParseConflictState(string value)
    {
        try
        {
            return Conflicts.ParseStateFilter(value);
        }
        catch (ArgumentException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static object ToConflict(MemoryConflict c) => new
    {
        state = Conflicts.ToWireName(c.Record.State),
        confidence = Math.Round(c.Record.Confidence, 3),
        reason = c.Record.Reason,
        detectedAt = c.Record.DetectedAt,
        older = ConflictSide(c.Older),
        newer = ConflictSide(c.Newer),
    };

    private static object ConflictSide(MemoryNode n) => new
    {
        id = n.Id,
        statement = n.Statement,
        status = n.Status.ToString(),
        @namespace = ToNamespace(n.Namespace),
        createdAt = n.CreatedAt,
    };
}
