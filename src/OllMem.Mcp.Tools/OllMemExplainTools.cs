using System.ComponentModel;
using OllMem.Core.Abstractions;
using ModelContextProtocol.Server;

namespace OllMem.Mcp;

// Recall explainability: why a memory keeps coming back.
public static partial class OllMemMemoryTools
{
    [McpServerTool(Name = "ollmem_why")]
    [Description("Explain why a memory was mentioned: the recalls that returned it, newest first, each with its rank, " +
                 "whether it was a weak, lexical or dead-end match, and every factor of its score (similarity, " +
                 "decay, namespace affinity, lifecycle, trust, experience, lexical). Pass the query you are asking " +
                 "about to see only recalls of that query; the log keeps a digest of each query, never its text.")]
    public static async Task<string> WhyAsync(
        IMemoryEngine engine,
        [Description("Owner identity the memory belongs to (or is linked to).")] string owner,
        [Description("The memory id (GUID), e.g. from ollmem_recall.")] string id,
        [Description("Optional: only recalls of this query (matched by digest, case and spacing ignored).")]
        string? query = null,
        [Description("Maximum number of recalls to return (1-100). Default 10.")] int limit = 10,
        CancellationToken ct = default)
    {
        var memoryId = ParseId(id);
        var why = await Run(() => engine.WhyAsync(owner, memoryId, query, limit, includeLinkedOwners: true, ct));
        if (why is null)
            return Serialize(new { found = false, id = memoryId });

        return Serialize(new
        {
            found = true,
            memory = ToMemory(why.Node),
            @namespace = ToNamespace(why.Node.Namespace),
            timesRecalled = why.TimesRecalled,
            queryDigest = why.QueryDigest,
            recalls = why.Traces.Select(t => new
            {
                at = t.At,
                traceId = t.TraceId,
                rank = t.Rank,
                queryDigest = t.QueryDigest,
                asOf = t.AsOf,
                weakMatch = t.WeakMatch ? true : (bool?)null,
                deadEndWarning = t.DeadEndWarning ? true : (bool?)null,
                lexicalMatch = t.LexicalMatch ? true : (bool?)null,
                similarity = t.Similarity,
                decayWeight = t.DecayWeight,
                namespaceAffinity = t.NamespaceAffinity,
                lifecycleWeight = t.LifecycleWeight,
                trustWeight = t.TrustWeight,
                experienceWeight = t.ExperienceWeight,
                lexicalWeight = t.LexicalWeight,
                finalScore = t.FinalScore,
            }),
            note = why.TimesRecalled > why.Traces.Count && query is null
                ? "Recalls from before traces were recorded are counted but carry no score breakdown."
                : null,
        });
    }
}
