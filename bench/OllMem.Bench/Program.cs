using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OllMem.Bench;

// OllMem benchmark harness. Drives a real ollmem-mcp over stdio against a
// fresh SQLite store, the way an agent does, and reports:
//   recall    hit@1, hit@5 and MRR by query kind, stale answers, confident
//             answers to unanswerable questions, latency and response size;
//   deadends  ollmem_check_abandoned precision and recall on paraphrased
//             probes, and what the pre-tool-use hook blocks;
//   session   what the session-start hook injects, and its cost in tokens.
//
// dotnet run --project bench/OllMem.Bench -c Release -- [options]
//   --mcp PATH       OllMem.Mcp.dll (default: the Release, else Debug, build)
//   --ollama on|off  use a local Ollama for embeddings (default off: the
//                    deterministic offline embedding)
//   --onnx DIR       in-process ONNX embeddings from this model folder
//   --env K=V        pass an extra variable to the server (repeatable), e.g.
//                    OLLMEM_RECALL_WEAK_SIMILARITY=0.6 to try a threshold
//   --filler N       unrelated memories to add first, to make the store bigger (default 300)
//   --label NAME     names the result files (default ollama-on|offline)
//   --out DIR        where results go (default bench/results)
var options = Options.Parse(args);
var repo = FindRepoRoot();
var mcpDll = options.Mcp ?? new[] { "Release", "Debug" }
    .Select(c => Path.Combine(repo, "src", "OllMem.Mcp", "bin", c, "net10.0", "OllMem.Mcp.dll"))
    .FirstOrDefault(File.Exists)
    ?? throw new FileNotFoundException("Build src/OllMem.Mcp first, or pass --mcp.");

var work = Path.Combine(Path.GetTempPath(), $"ollmem-bench-{Guid.NewGuid():N}");
Directory.CreateDirectory(work);
var env = new Dictionary<string, string>
{
    ["OLLMEM_SQLITE_PATH"] = Path.Combine(work, "bench.db"),
    ["OLLMEM_MASTER_KEY_BASE64"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    ["OLLMEM_OLLAMA"] = options.Ollama ? "on" : "off",
    ["OLLMEM_OWNER"] = Owner,
};
if (options.OnnxDir is not null)
    env["OLLMEM_ONNX_MODEL_DIR"] = options.OnnxDir;
foreach (var (k, v) in options.Env)
    env[k] = v;
var embeddingsLabel = options.OnnxDir is not null ? "onnx" : options.Ollama ? "ollama" : "offline";

Console.WriteLine($"ollmem-bench: {mcpDll}");
Console.WriteLine($"store {env["OLLMEM_SQLITE_PATH"]}, embeddings {embeddingsLabel}, filler {options.Filler}");

var report = new JsonObject
{
    ["label"] = options.Label,
    ["startedAt"] = DateTimeOffset.UtcNow.ToString("O"),
    ["embeddings"] = embeddingsLabel,
    ["env"] = new JsonObject(options.Env.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
    ["filler"] = options.Filler,
};

try
{
    await using var mcp = await McpClient.StartAsync(mcpDll, env);
    var health = (await mcp.CallToolAsync("ollmem_health", new { })).Json;
    report["server"] = health.DeepClone();
    Console.WriteLine($"server: {health["embeddings"]?["implementation"]} ({health["embeddings"]?["dimensions"]} dims), " +
                      $"ollama available: {health["ollama"]?["available"]}");

    report["recall"] = await RecallSuiteAsync(mcp, options.Filler);
    report["deadEnds"] = await DeadEndSuiteAsync(mcp, mcpDll, env);
    report["session"] = await SessionSuiteAsync(mcpDll, env);
}
finally
{
    Directory.Delete(work, recursive: true);
}

report["finishedAt"] = DateTimeOffset.UtcNow.ToString("O");
var outDir = options.Out ?? Path.Combine(repo, "bench", "results");
Directory.CreateDirectory(outDir);
var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
var jsonPath = Path.Combine(outDir, $"{stamp}-{options.Label}.json");
var mdPath = Path.ChangeExtension(jsonPath, ".md");
await File.WriteAllTextAsync(jsonPath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
var summary = Summary(report);
await File.WriteAllTextAsync(mdPath, summary);
Console.WriteLine();
Console.WriteLine(summary);
Console.WriteLine($"results: {jsonPath}");
return 0;

// ---- Recall ------------------------------------------------------------------

static async Task<JsonObject> RecallSuiteAsync(McpClient mcp, int filler)
{
    var data = JsonNode.Parse(await File.ReadAllTextAsync(DataPath("recall.json")))!;
    var keyById = new Dictionary<string, string>();
    var rememberMs = new List<double>();

    // Filler first, so the real facts are the newest (the usual state of a store
    // that has been in use) and recall has to look past unrelated memories.
    var services = new[] { "billing", "search", "inventory", "notifications", "reporting", "gateway", "profiles", "catalog" };
    for (var i = 0; i < filler; i++)
    {
        var svc = $"{services[i % services.Length]}-{i}";
        var r = await mcp.CallToolAsync("ollmem_remember", new
        {
            owner = Owner, scope = i % 2 == 0 ? "agent" : "user", scopeId = i % 2 == 0 ? "claude-code" : "default",
            statement = $"The {svc} worker processes batch job {i} every {5 + i % 55} minutes from queue q{i % 17}",
            subject = svc, predicate = "schedule", @object = $"every {5 + i % 55} minutes",
            project = i % 3 == 0 ? "platform" : null,
        });
        rememberMs.Add(r.Milliseconds);
    }

    foreach (var fact in data["facts"]!.AsArray())
    {
        var scope = fact!["scope"]!.GetValue<string>();
        var r = await mcp.CallToolAsync("ollmem_remember", new
        {
            owner = Owner, scope, scopeId = ScopeId(scope),
            statement = fact["statement"]!.GetValue<string>(),
            subject = fact["subject"]?.GetValue<string>(),
            predicate = fact["predicate"]?.GetValue<string>(),
            @object = fact["object"]?.GetValue<string>(),
            project = fact["project"]?.GetValue<string>(),
        });
        if (r.IsError)
            throw new InvalidOperationException($"remember {fact["key"]}: {r.Text}");
        keyById[r.Json["stored"]!["id"]!.GetValue<string>()] = fact["key"]!.GetValue<string>();
        rememberMs.Add(r.Milliseconds);
    }

    var recallMs = new List<double>();
    var perQuery = new JsonArray();
    var byKind = new Dictionary<string, KindStats>();
    var fullChars = new List<int>();
    var compactChars = new List<int>();

    foreach (var query in data["queries"]!.AsArray())
    {
        var q = query!["q"]!.GetValue<string>();
        var kind = query["kind"]!.GetValue<string>();
        var scope = query["scope"]?.GetValue<string>() ?? "user";
        var expect = query["expect"]!.AsArray().Select(e => e!.GetValue<string>()).ToHashSet();
        var stale = query["stale"]?.AsArray().Select(e => e!.GetValue<string>()).ToHashSet() ?? [];

        var r = await mcp.CallToolAsync("ollmem_recall", new { owner = Owner, scope, scopeId = ScopeId(scope), query = q, topK = 5, compact = true });
        recallMs.Add(r.Milliseconds);
        compactChars.Add(r.Text.Length);
        if (fullChars.Count < 10)
            fullChars.Add((await mcp.CallToolAsync("ollmem_recall", new { owner = Owner, scope, scopeId = ScopeId(scope), query = q, topK = 5 })).Text.Length);

        var results = r.Json.AsArray().Select(x => new
        {
            Key = keyById.GetValueOrDefault(x!["id"]!.GetValue<string>()),
            Weak = x["weakMatch"]?.GetValue<bool>() == true,
            Lexical = x["lexicalMatch"]?.GetValue<bool>() == true,
            DeadEnd = x["deadEndWarning"]?.GetValue<bool>() == true,
            Similarity = x["similarity"]?.GetValue<double>() ?? 0,
        }).Where(x => !x.DeadEnd).ToList();

        var rank = results.FindIndex(x => x.Key is not null && expect.Contains(x.Key)) + 1;
        var stats = byKind.TryGetValue(kind, out var s) ? s : byKind[kind] = new KindStats();
        stats.Count++;
        if (expect.Count > 0)
        {
            if (rank == 1) stats.Hit1++;
            if (rank is > 0 and <= 5) stats.Hit5++;
            stats.ReciprocalRank += rank > 0 ? 1.0 / rank : 0;
            if (rank > 0 && results[rank - 1].Weak) stats.WeakAnswers++;
            if (rank > 0 && results[rank - 1].Lexical) stats.LexicalAnswers++;
        }
        else if (results.Count > 0 && !results[0].Weak)
        {
            stats.ConfidentWrong++;
        }

        if (results.Any(x => x.Key is not null && stale.Contains(x.Key)))
            stats.Stale++;

        perQuery.Add(new JsonObject
        {
            ["kind"] = kind,
            ["query"] = q,
            ["expect"] = new JsonArray(expect.Select(e => (JsonNode)e).ToArray()),
            ["rank"] = rank,
            ["top"] = results.FirstOrDefault()?.Key,
            ["topWeak"] = results.FirstOrDefault()?.Weak,
            ["topSimilarity"] = results.FirstOrDefault()?.Similarity,
            ["secondSimilarity"] = results.Skip(1).FirstOrDefault()?.Similarity,
            ["expectedSimilarity"] = rank > 0 ? results[rank - 1].Similarity : null,
            ["weakFlags"] = new JsonArray(results.Select(x => (JsonNode)x.Weak).ToArray()),
            ["ms"] = Math.Round(r.Milliseconds, 1),
        });
    }

    var answerable = byKind.Where(k => k.Key != "negative").Select(k => k.Value).ToList();
    var total = new KindStats
    {
        Count = answerable.Sum(k => k.Count),
        Hit1 = answerable.Sum(k => k.Hit1),
        Hit5 = answerable.Sum(k => k.Hit5),
        ReciprocalRank = answerable.Sum(k => k.ReciprocalRank),
        WeakAnswers = answerable.Sum(k => k.WeakAnswers),
        LexicalAnswers = answerable.Sum(k => k.LexicalAnswers),
        Stale = answerable.Sum(k => k.Stale),
    };

    return new JsonObject
    {
        ["memories"] = filler + data["facts"]!.AsArray().Count,
        ["queries"] = data["queries"]!.AsArray().Count,
        ["overall"] = total.ToJson(),
        ["byKind"] = new JsonObject(byKind.OrderBy(k => k.Key).Select(k => KeyValuePair.Create(k.Key, (JsonNode?)k.Value.ToJson()))),
        ["latencyMs"] = new JsonObject { ["remember"] = Percentiles(rememberMs), ["recall"] = Percentiles(recallMs) },
        ["responseTokens"] = new JsonObject
        {
            ["compactMean"] = Math.Round(compactChars.Average() / 4, 1),
            ["fullMean"] = Math.Round(fullChars.Average() / 4, 1),
        },
        ["perQuery"] = perQuery,
    };
}

// ---- Dead ends and the pre-tool-use hook ---------------------------------------

static async Task<JsonObject> DeadEndSuiteAsync(McpClient mcp, string mcpDll, Dictionary<string, string> env)
{
    var data = JsonNode.Parse(await File.ReadAllTextAsync(DataPath("deadends.json")))!;
    var project = data["project"]!.GetValue<string>();
    var approachByKey = new Dictionary<string, string>();

    foreach (var d in data["deadEnds"]!.AsArray())
    {
        var approach = d!["approach"]!.GetValue<string>();
        approachByKey[d["key"]!.GetValue<string>()] = approach.ToLowerInvariant();
        var r = await mcp.CallToolAsync("ollmem_log_abandoned", new
        {
            owner = Owner, scope = "agent", scopeId = "claude-code", approach,
            reason = d["reason"]!.GetValue<string>(), insteadUse = d["insteadUse"]?.GetValue<string>(),
            effort = d["effort"]?.GetValue<int>(), project,
        });
        if (r.IsError)
            throw new InvalidOperationException($"log_abandoned: {r.Text}");
    }

    int tp = 0, fp = 0, fn = 0, tn = 0, blocked = 0, shouldBlock = 0, falseBlocks = 0, shellProbes = 0;
    int strongTp = 0, strongFp = 0;
    var checkMs = new List<double>();
    var hookMs = new List<double>();
    var perProbe = new JsonArray();

    foreach (var probe in data["probes"]!.AsArray())
    {
        var text = probe!["text"]!.GetValue<string>();
        var expect = probe["expect"]?.GetValue<string>();

        var r = await mcp.CallToolAsync("ollmem_check_abandoned", new { owner = Owner, text, project });
        checkMs.Add(r.Milliseconds);
        var matches = r.Json["deadEnds"]?.AsArray()
            .Select(x => (
                Approach: (x!["approach"] ?? x["memory"]?["edge"]?["subject"])?.GetValue<string>()?.ToLowerInvariant(),
                Strong: x["strong"]?.GetValue<bool>() == true))
            .ToList() ?? [];
        var found = matches.Select(m => m.Approach).ToList();
        // A strong match (every word of the approach) is what the hook acts on.
        var strong = matches.Where(m => m.Strong).Select(m => m.Approach).ToList();
        if (expect is not null && strong.Contains(approachByKey[expect])) strongTp++;
        strongFp += strong.Count(a => expect is null || a != approachByKey[expect]);
        var hit = expect is not null && found.Contains(approachByKey[expect]);
        if (expect is null && found.Count == 0) tn++;
        else if (expect is null) fp++;
        else if (hit) tp++;
        else fn++;

        bool? denied = null;
        if (probe["block"]?.GetValue<bool>() == true)
        {
            shellProbes++;
            var (output, ms) = await RunHookAsync(mcpDll, env, "pre-tool-use", project, new JsonObject
            {
                ["session_id"] = "bench", ["cwd"] = Path.GetTempPath(), ["hook_event_name"] = "PreToolUse",
                ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = text },
            });
            hookMs.Add(ms);
            denied = output.Contains("\"deny\"", StringComparison.Ordinal);
            if (expect is not null) { shouldBlock++; if (denied == true) blocked++; }
            else if (denied == true) falseBlocks++;
        }

        perProbe.Add(new JsonObject
        {
            ["text"] = text, ["expect"] = expect, ["found"] = new JsonArray(found.Select(f => (JsonNode?)f).ToArray()),
            ["strong"] = new JsonArray(strong.Select(f => (JsonNode?)f).ToArray()),
            ["correct"] = expect is null ? found.Count == 0 : hit, ["hookDenied"] = denied,
        });
    }

    return new JsonObject
    {
        ["deadEnds"] = approachByKey.Count,
        ["probes"] = data["probes"]!.AsArray().Count,
        ["check"] = new JsonObject
        {
            ["truePositives"] = tp, ["falsePositives"] = fp, ["falseNegatives"] = fn, ["trueNegatives"] = tn,
            ["precision"] = Ratio(tp, tp + fp), ["recall"] = Ratio(tp, tp + fn),
            ["strongPrecision"] = Ratio(strongTp, strongTp + strongFp), ["strongRecall"] = Ratio(strongTp, tp + fn),
            ["latencyMs"] = Percentiles(checkMs),
        },
        ["hook"] = new JsonObject
        {
            ["shellProbes"] = shellProbes, ["blocked"] = blocked, ["shouldBlock"] = shouldBlock, ["falseBlocks"] = falseBlocks,
            ["latencyMs"] = Percentiles(hookMs),
        },
        ["perProbe"] = perProbe,
    };
}

// ---- Session-start hook -----------------------------------------------------------

static async Task<JsonObject> SessionSuiteAsync(string mcpDll, Dictionary<string, string> env)
{
    var deadEnds = JsonNode.Parse(await File.ReadAllTextAsync(DataPath("deadends.json")))!;
    var project = deadEnds["project"]!.GetValue<string>();
    var (output, ms) = await RunHookAsync(mcpDll, env, "session-start", project, new JsonObject
    {
        ["session_id"] = "bench", ["cwd"] = Path.GetTempPath(), ["hook_event_name"] = "SessionStart", ["source"] = "startup",
    });

    var context = "";
    try
    {
        context = JsonNode.Parse(output)?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? output;
    }
    catch (JsonException)
    {
        context = output;
    }

    var approaches = deadEnds["deadEnds"]!.AsArray().Select(d => d!["approach"]!.GetValue<string>()).ToList();
    var mentioned = approaches.Count(a => context.Contains(a, StringComparison.OrdinalIgnoreCase));
    return new JsonObject
    {
        ["briefingTokens"] = (int)Math.Round(context.Length / 4.0),
        ["deadEndsInBriefing"] = mentioned,
        ["deadEndsLogged"] = approaches.Count,
        ["latencyMs"] = Math.Round(ms, 1),
    };
}

static async Task<(string Output, double Ms)> RunHookAsync(
    string mcpDll, Dictionary<string, string> env, string hookEvent, string project, JsonObject input)
{
    var info = new ProcessStartInfo("dotnet", [mcpDll, "hook", hookEvent, "--client", "claude", "--owner", Owner, "--project", project])
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
    };
    foreach (var (k, v) in env)
        info.Environment[k] = v;

    var watch = Stopwatch.StartNew();
    using var process = Process.Start(info)!;
    await process.StandardInput.WriteAsync(input.ToJsonString());
    process.StandardInput.Close();
    var output = await process.StandardOutput.ReadToEndAsync();
    await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    return (output, watch.Elapsed.TotalMilliseconds);
}

// ---- Reporting ------------------------------------------------------------------

static string Summary(JsonObject r)
{
    var sb = new StringBuilder();
    var recall = r["recall"]!;
    var server = r["server"]!;
    sb.AppendLine($"# OllMem bench: {r["label"]}");
    sb.AppendLine();
    sb.AppendLine($"{r["startedAt"]} · embeddings {server["embeddings"]?["implementation"]} ({server["embeddings"]?["dimensions"]} dims) · " +
                  $"{recall["memories"]} memories ({r["filler"]} filler) · {recall["queries"]} queries");
    sb.AppendLine();
    sb.AppendLine("## Recall (top 5)");
    sb.AppendLine();
    sb.AppendLine("| Kind | Queries | Hit@1 | Hit@5 | MRR | Weak answers | Stale | Confident on unanswerable |");
    sb.AppendLine("|---|---|---|---|---|---|---|---|");
    foreach (var (kind, s) in recall["byKind"]!.AsObject())
        sb.AppendLine(Row(kind, s!));
    sb.AppendLine(Row("**all answerable**", recall["overall"]!));
    sb.AppendLine();
    sb.AppendLine($"Latency p50/p95: remember {Ms(recall["latencyMs"]!["remember"]!)}, recall {Ms(recall["latencyMs"]!["recall"]!)}. " +
                  $"Recall response: {recall["responseTokens"]!["compactMean"]} tokens compact, {recall["responseTokens"]!["fullMean"]} full (top 5, chars/4).");
    sb.AppendLine();

    var dead = r["deadEnds"]!;
    var check = dead["check"]!;
    var hook = dead["hook"]!;
    sb.AppendLine("## Dead ends");
    sb.AppendLine();
    sb.AppendLine($"ollmem_check_abandoned over {dead["probes"]} probes ({dead["deadEnds"]} dead ends): precision {check["precision"]}, recall {check["recall"]} " +
                  $"({check["truePositives"]} caught, {check["falseNegatives"]} missed, {check["falsePositives"]} false alarms), p50/p95 {Ms(check["latencyMs"]!)}. " +
                  $"Counting only strong matches (every word of the approach, what the hook acts on): precision {check["strongPrecision"]}, recall {check["strongRecall"]}.");
    sb.AppendLine();
    sb.AppendLine($"Pre-tool-use hook on {hook["shellProbes"]} shell commands: blocked {hook["blocked"]} of {hook["shouldBlock"]} repeats, " +
                  $"{hook["falseBlocks"]} false blocks, p50/p95 {Ms(hook["latencyMs"]!)} per run (a fresh process each time).");
    sb.AppendLine();

    var session = r["session"]!;
    sb.AppendLine("## Session start");
    sb.AppendLine();
    sb.AppendLine($"The session-start hook injected {session["briefingTokens"]} tokens naming {session["deadEndsInBriefing"]} of " +
                  $"{session["deadEndsLogged"]} logged dead ends, in {session["latencyMs"]} ms.");
    return sb.ToString();

    static string Row(string kind, JsonNode s) =>
        $"| {kind} | {s["count"]} | {s["hit1"]} | {s["hit5"]} | {s["mrr"]} | {s["weakAnswers"]} | {s["stale"]} | {s["confidentWrong"]} |";

    static string Ms(JsonNode p) => $"{p["p50"]}/{p["p95"]} ms";
}

static JsonObject Percentiles(List<double> values)
{
    if (values.Count == 0)
        return new JsonObject { ["count"] = 0 };
    var sorted = values.Order().ToList();
    double At(double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    return new JsonObject
    {
        ["count"] = sorted.Count,
        ["p50"] = Math.Round(At(0.50), 1),
        ["p95"] = Math.Round(At(0.95), 1),
        ["max"] = Math.Round(sorted[^1], 1),
    };
}

static double? Ratio(int a, int b) => b == 0 ? null : Math.Round((double)a / b, 3);

static string ScopeId(string scope) => scope == "agent" ? "claude-code" : "default";

static string DataPath(string name) => Path.Combine(AppContext.BaseDirectory, "data", name);

static string FindRepoRoot()
{
    for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "OllMem.slnx")))
            return dir.FullName;
    }

    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "OllMem.slnx")))
            return dir.FullName;
    }

    throw new DirectoryNotFoundException("Run from inside the OllMem repository.");
}

internal static partial class Program
{
    private const string Owner = "bench";
}

internal sealed class KindStats
{
    public int Count;
    public int Hit1;
    public int Hit5;
    public double ReciprocalRank;
    public int WeakAnswers;
    public int LexicalAnswers;
    public int Stale;
    public int ConfidentWrong;

    public JsonObject ToJson() => new()
    {
        ["count"] = Count,
        ["hit1"] = Hit1,
        ["hit5"] = Hit5,
        ["mrr"] = Count == 0 ? 0 : Math.Round(ReciprocalRank / Count, 3),
        ["weakAnswers"] = WeakAnswers,
        ["lexicalAnswers"] = LexicalAnswers,
        ["stale"] = Stale,
        ["confidentWrong"] = ConfidentWrong,
    };
}

internal sealed record Options(
    string? Mcp, bool Ollama, int Filler, string Label, string? Out, string? OnnxDir, Dictionary<string, string> Env)
{
    public static Options Parse(string[] args)
    {
        string? mcp = null, label = null, @out = null;
        var ollama = false;
        var filler = 300;
        string? onnx = null;
        var env = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mcp": mcp = args[++i]; break;
                case "--ollama": ollama = args[++i] == "on"; break;
                case "--filler": filler = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--label": label = args[++i]; break;
                case "--out": @out = args[++i]; break;
                case "--onnx": onnx = args[++i]; break;
                case "--env":
                    var kv = args[++i].Split('=', 2);
                    env[kv[0]] = kv[1];
                    break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }

        return new Options(mcp, ollama, filler, label ?? (onnx is not null ? "onnx" : ollama ? "ollama" : "offline"), @out, onnx, env);
    }
}
