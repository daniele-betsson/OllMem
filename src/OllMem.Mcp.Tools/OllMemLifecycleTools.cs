using System.ComponentModel;
using OllMem.Core.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Lifecycle, labels and topic suppression. There are deliberately no trust
// tools here: confirming or rejecting a memory is for a person, through
// `ollmem-mcp trust` in a terminal, so an agent can't promote its own conclusions.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_deprioritise")]
    [Description("Stop a memory surfacing without deleting it: it stays true and current, but ranks at a fifth of " +
                 "its weight. Use it for 'forget about X' when X might matter again. reinstateHints are keywords: " +
                 "when a later query mentions one, the memory comes back at full weight flagged reinstateSuggested.")]
    public static async Task<string> DeprioritiseAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        [Description("Why it should stop surfacing.")] string reason,
        [Description("Optional keywords that should bring it back, e.g. ['arm64', 'binfmt'].")] string[]? reinstateHints = null,
        CancellationToken ct = default)
    {
        var result = await Run(() => engine.DeprioritiseAsync(owner, ParseId(id), reason, reinstateHints, includeLinkedOwners: true, ct));
        return LifecycleJson(result, id);
    }

    [McpServerTool(Name = "ollmem_archive")]
    [Description("Keep a memory for history but take it out of recall and the knowledge graph, e.g. something " +
                 "definitely out of date. Reversible with ollmem_reinstate.")]
    public static async Task<string> ArchiveAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        [Description("Optional reason.")] string? reason = null,
        CancellationToken ct = default)
    {
        var result = await Run(() => engine.ArchiveAsync(owner, ParseId(id), reason, includeLinkedOwners: true, ct));
        return LifecycleJson(result, id);
    }

    [McpServerTool(Name = "ollmem_reinstate")]
    [Description("Bring a deprioritised or archived memory back to active. Refused for superseded or forgotten " +
                 "memories, for one a person rejected, and when a newer memory has taken over its relation.")]
    public static async Task<string> ReinstateAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        CancellationToken ct = default)
    {
        var result = await Run(() => engine.ReinstateAsync(owner, ParseId(id), includeLinkedOwners: true, ct));
        return LifecycleJson(result, id);
    }

    [McpServerTool(Name = "ollmem_forget")]
    [Description("Erase a memory permanently: its text, triple and embedding are cleared and its encrypted payload " +
                 "is deleted; only a tombstone remains. Use it only when the user wants something gone, not just " +
                 "quieter (that is ollmem_deprioritise). Without confirm=true it only previews what would be erased. " +
                 "includeHistory=true also erases every earlier version this memory superseded.")]
    public static async Task<string> ForgetAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        [Description("Actually erase. Default false, which only previews.")] bool confirm = false,
        [Description("Also erase the versions this memory replaced. Default false.")] bool includeHistory = false,
        [Description("Optional reason, kept on the tombstone and in the audit log.")] string? reason = null,
        CancellationToken ct = default)
    {
        var result = await Run(() => engine.ForgetAsync(
            owner, ParseId(id), includeHistory, dryRun: !confirm, reason, includeLinkedOwners: true, ct));
        if (result is null)
            return Serialize(new { found = false, id });

        return Serialize(new
        {
            found = true,
            dryRun = result.DryRun,
            count = result.Targets.Count,
            memories = result.Targets.Select(n => new { id = n.Id, statement = n.Statement, status = n.Status.ToString() }),
            hint = result.DryRun && result.Targets.Count > 0
                ? "Preview only. Call again with confirm=true to erase these permanently."
                : null,
        });
    }

    [McpServerTool(Name = "ollmem_retag")]
    [Description("Change a memory's tags or project without re-embedding it. Pass tags to replace the set " +
                 "(an empty list clears it), or add/remove to adjust it. project='' clears the project.")]
    public static async Task<string> RetagAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The memory id (a GUID).")] string id,
        [Description("Full replacement for the tags.")] string[]? tags = null,
        [Description("Tags to add.")] string[]? add = null,
        [Description("Tags to remove.")] string[]? remove = null,
        [Description("New project; '' clears it, omit to keep it.")] string? project = null,
        CancellationToken ct = default)
    {
        var node = await Run(() => engine.RetagAsync(owner, ParseId(id), tags, add, remove, project, includeLinkedOwners: true, ct));
        return node is null ? Serialize(new { found = false, id }) : Serialize(new { found = true, memory = ToMemory(node) });
    }

    [McpServerTool(Name = "ollmem_suppress")]
    [Description("Keep every memory mentioning a topic out of recall and graph traversal, for this owner and its " +
                 "linked owners, on every machine, until ollmem_unsuppress. Nothing is deleted. Matching is a " +
                 "case-insensitive substring of the statement and triple, so prefer distinctive topics.")]
    public static async Task<string> SuppressAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The topic, e.g. 'pisource.org'.")] string topic,
        [Description("Optional reason.")] string? reason = null,
        CancellationToken ct = default)
    {
        var s = await Run(() => engine.SuppressTopicAsync(owner, topic, reason, ct));
        return Serialize(new { suppressed = s.Topic, owner = s.Owner, reason = s.Reason });
    }

    [McpServerTool(Name = "ollmem_unsuppress")]
    [Description("Lift a topic suppression.")]
    public static async Task<string> UnsuppressAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        [Description("The topic to lift.")] string topic,
        CancellationToken ct = default) =>
        Serialize(new { removed = await Run(() => engine.UnsuppressTopicAsync(owner, topic, ct)), topic = topic.Trim().ToLowerInvariant() });

    [McpServerTool(Name = "ollmem_suppressions")]
    [Description("List the topics suppressed for an owner, including those suppressed by its linked owners.")]
    public static async Task<string> SuppressionsAsync(
        IMemoryEngine engine,
        [Description("Owner identity (e.g. tenant or signing key).")] string owner,
        CancellationToken ct = default)
    {
        var list = await Run(() => engine.ListSuppressionsAsync(owner, includeLinkedOwners: true, ct));
        return Serialize(new
        {
            count = list.Count,
            suppressions = list.Select(s => new { topic = s.Topic, owner = s.Owner, reason = s.Reason, createdAt = s.CreatedAt }),
        });
    }

    /// <summary>
    /// Run an engine call, turning a refused transition or bad argument into an
    /// <see cref="McpException"/>, whose message the client actually sees (other
    /// exceptions reach it only as a generic failure).
    /// </summary>
    private static async Task<T> Run<T>(Func<ValueTask<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static string LifecycleJson(LifecycleResult? result, string id) =>
        result is null
            ? Serialize(new { found = false, id })
            : Serialize(new
            {
                found = true,
                changed = result.Changed,
                previousStatus = result.PreviousStatus.ToString(),
                memory = ToMemory(result.Node),
            });
}
