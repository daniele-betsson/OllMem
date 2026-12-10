using OllMem.Core;
using OllMem.Core.Hooks;
using OllMem.Models.Ollama;
using OllMem.Storage.Firestore;
using OllMem.Storage.Git;
using OllMem.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// OllMem MCP server (PRD REQ-1.2). Speaks the Model Context Protocol over stdio so
// any MCP-capable client (Claude Desktop, IDEs, agent frameworks) can use the
// agent's portable memory with zero custom integration code.
//
// `ollmem-mcp trust ...` instead runs the person-only trust commands against the
// same store, configured by the same environment variables. `ollmem-mcp hook
// <event> [--client claude|cursor|copilot|gemini]` runs a coding agent's hook
// against that store too, and `ollmem-mcp install-hooks [--client ...]` adds
// those hooks to that agent's hook configuration.
var mode = args.Length > 0 ? args[0] : null;
if (mode == "install-hooks")
{
    // Only edits a settings file, so no store is opened.
    return await new InstallHooksCommand(
            Console.Out,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.CurrentDirectory)
        .RunAsync(args[1..]);
}

var trustMode = mode == "trust";
var hookMode = mode == "hook";
var hookEvent = hookMode && args.Length > 1 ? args[1] : null;

// session-start and pre-tool-use only read, and must be quick: they use no
// model (the briefing and the dead-end check need no embedding) and, on git
// storage, no network. session-end writes, so it gets the full configuration.
var readOnlyHook = hookEvent is HookCommand.SessionStart or HookCommand.PreToolUse;

// A hook runs from the session's working directory, so it skips the default
// appsettings and file watchers there: configuration is environment only.
var builder = hookMode
    ? Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, Args = [] })
    : Host.CreateApplicationBuilder(trustMode ? [] : args);

// stdout is the MCP transport channel (and a hook's reply), so all logs must go
// to stderr. The trust commands talk to a person and hooks run inside Claude
// Code, so only warnings are logged there.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
if (trustMode || hookMode)
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

// Opt into persistent storage, registered before AddOllMemMemory so it wins.
// OLLMEM_GIT_PATH selects git-backed storage (set OLLMEM_GIT_REMOTE to share the
// memory across machines; OLLMEM_GIT_BRANCH / OLLMEM_GIT_SYNC_SECONDS tune it),
// then OLLMEM_FIRESTORE_PROJECT selects Google Cloud Firestore (managed cloud
// memory; OLLMEM_FIRESTORE_DATABASE / OLLMEM_FIRESTORE_CREDENTIALS tune it),
// otherwise OLLMEM_SQLITE_PATH selects SQLite; with none set, memory is
// in-process only.
var gitPath = Environment.GetEnvironmentVariable("OLLMEM_GIT_PATH");
var firestoreProject = Environment.GetEnvironmentVariable("OLLMEM_FIRESTORE_PROJECT");
var sqlitePath = Environment.GetEnvironmentVariable("OLLMEM_SQLITE_PATH");
if (!string.IsNullOrWhiteSpace(gitPath))
{
    builder.Services.AddOllMemGitStorage(o =>
    {
        o.Path = gitPath;
        o.RemoteUrl = Environment.GetEnvironmentVariable("OLLMEM_GIT_REMOTE");
        o.Branch = Environment.GetEnvironmentVariable("OLLMEM_GIT_BRANCH") ?? o.Branch;
        if (int.TryParse(Environment.GetEnvironmentVariable("OLLMEM_GIT_SYNC_SECONDS"), out var seconds))
            o.SyncIntervalSeconds = seconds;
        if (readOnlyHook)
        {
            // Read the local clone as it is; the MCP server keeps it synced.
            o.RemoteUrl = null;
            o.SyncIntervalSeconds = 0;
        }
    });
}
else if (!string.IsNullOrWhiteSpace(firestoreProject))
{
    builder.Services.AddOllMemFirestoreStorage(o =>
    {
        o.ProjectId = firestoreProject;
        o.DatabaseId = Environment.GetEnvironmentVariable("OLLMEM_FIRESTORE_DATABASE") ?? o.DatabaseId;
        o.CollectionPrefix = Environment.GetEnvironmentVariable("OLLMEM_FIRESTORE_PREFIX") ?? o.CollectionPrefix;
        o.CredentialsPath = Environment.GetEnvironmentVariable("OLLMEM_FIRESTORE_CREDENTIALS");
    });
}
else if (!string.IsNullOrWhiteSpace(sqlitePath))
    builder.Services.AddOllMemSqliteStorage(sqlitePath);

// Free, open-source model backend (local Ollama) — enabled by default, no API
// key needed. Set OLLMEM_OLLAMA=off to pin the deterministic offline components;
// OLLMEM_OLLAMA_ENDPOINT / OLLMEM_OLLAMA_EMBED_MODEL / OLLMEM_OLLAMA_CHAT_MODEL
// override the defaults (http://localhost:11434, nomic-embed-text, llama3.2).
// OLLMEM_OLLAMA_RECONCILE=off and OLLMEM_OLLAMA_CONSOLIDATE=off pin the
// deterministic rules for semantic conflict detection and session consolidation.
builder.Services.AddOllMemOllamaModels(o =>
{
    o.Enabled = !readOnlyHook && !string.Equals(
        Environment.GetEnvironmentVariable("OLLMEM_OLLAMA"), "off", StringComparison.OrdinalIgnoreCase);
    o.Endpoint = Environment.GetEnvironmentVariable("OLLMEM_OLLAMA_ENDPOINT") ?? o.Endpoint;
    o.EmbeddingModel = Environment.GetEnvironmentVariable("OLLMEM_OLLAMA_EMBED_MODEL") ?? o.EmbeddingModel;
    o.ChatModel = Environment.GetEnvironmentVariable("OLLMEM_OLLAMA_CHAT_MODEL") ?? o.ChatModel;
    o.UseChatReconciliation = !string.Equals(
        Environment.GetEnvironmentVariable("OLLMEM_OLLAMA_RECONCILE"), "off", StringComparison.OrdinalIgnoreCase);
    o.UseChatConsolidation = !string.Equals(
        Environment.GetEnvironmentVariable("OLLMEM_OLLAMA_CONSOLIDATE"), "off", StringComparison.OrdinalIgnoreCase);
});

// The OllMem stack. Provide a persistent encryption key via the
// OLLMEM_MASTER_KEY_BASE64 environment variable; otherwise an ephemeral key is used.
// OLLMEM_RECALL_MIN_SIMILARITY drops results below a raw similarity;
// OLLMEM_RECALL_WEAK_SIMILARITY / OLLMEM_RECALL_WEAK_RELATIVE tune the weakMatch flag;
// OLLMEM_RECALL_EXPERIENCE_MAX_BOOST / OLLMEM_RECALL_DEAD_END_WARNINGS tune experience ranking.
// OLLMEM_RECALL_LEXICAL_MAX_BOOST / OLLMEM_RECALL_LEXICAL_DISTINCTIVE tune the exact-token (BM25) pass.
builder.Services.AddOllMemMemory(o =>
{
    o.MasterKeyBase64 = Environment.GetEnvironmentVariable("OLLMEM_MASTER_KEY_BASE64");
    o.Recall.MinSimilarity = ReadDouble("OLLMEM_RECALL_MIN_SIMILARITY") ?? o.Recall.MinSimilarity;
    o.Recall.WeakSimilarity = ReadDouble("OLLMEM_RECALL_WEAK_SIMILARITY") ?? o.Recall.WeakSimilarity;
    o.Recall.WeakRelativeToTop = ReadDouble("OLLMEM_RECALL_WEAK_RELATIVE") ?? o.Recall.WeakRelativeToTop;
    o.Recall.DeprioritisedWeight = ReadDouble("OLLMEM_RECALL_DEPRIORITISED_WEIGHT") ?? o.Recall.DeprioritisedWeight;
    o.Recall.CandidateWeight = ReadDouble("OLLMEM_RECALL_CANDIDATE_WEIGHT") ?? o.Recall.CandidateWeight;
    o.Recall.ExperienceMaxBoost = ReadDouble("OLLMEM_RECALL_EXPERIENCE_MAX_BOOST") ?? o.Recall.ExperienceMaxBoost;
    o.Recall.LexicalMaxBoost = ReadDouble("OLLMEM_RECALL_LEXICAL_MAX_BOOST") ?? o.Recall.LexicalMaxBoost;
    o.Recall.LexicalDistinctiveFraction =
        ReadDouble("OLLMEM_RECALL_LEXICAL_DISTINCTIVE") ?? o.Recall.LexicalDistinctiveFraction;
    if (int.TryParse(Environment.GetEnvironmentVariable("OLLMEM_RECALL_DEAD_END_WARNINGS"), out var warnings))
        o.Recall.MaxDeadEndWarnings = warnings;
    o.Trust.AcceptDerivedFacts = string.Equals(
        Environment.GetEnvironmentVariable("OLLMEM_TRUST_ACCEPT_DERIVED"), "true", StringComparison.OrdinalIgnoreCase);
});

if (trustMode)
{
    using var host = builder.Build();
    var command = new OllMem.Core.Administration.TrustCommand(
        host.Services.GetRequiredService<OllMem.Core.Abstractions.IMemoryEngine>(),
        host.Services.GetRequiredService<OllMem.Core.Abstractions.IVectorStore>(),
        Console.In,
        Console.Out,
        interactive: !Console.IsInputRedirected && !Console.IsOutputRedirected);
    var exitCode = await command.RunAsync(args[1..]);

    // Let a git-backed store commit what the command changed before exiting.
    await host.StopAsync();
    return exitCode;
}

if (hookMode)
{
    // A hook must never hold the agent up: whatever happens inside the time
    // budget, the process answers (or stays silent) and exits 0. The agent
    // also enforces the timeout install-hooks writes, which is longer.
    var budget = hookEvent switch
    {
        HookCommand.PreToolUse => TimeSpan.FromSeconds(4),
        HookCommand.SessionStart => TimeSpan.FromSeconds(12),
        _ => TimeSpan.FromSeconds(55),
    };
    using var cts = new CancellationTokenSource(budget);
    var exitCode = 0;
    var noDecisionOwed = false;
    var work = Task.Run(async () =>
    {
        try
        {
            var host = builder.Build();
            var command = new HookCommand(
                host.Services.GetRequiredService<OllMem.Core.Abstractions.IMemoryEngine>(),
                Console.In, Console.Out, Console.Error);
            exitCode = await command.RunAsync(args[1..], cts.Token);

            // A writing hook lets a git-backed store commit and push before
            // exiting. Read-only hooks skip it: they changed nothing, and
            // committing would race the MCP server's own commits.
            if (!readOnlyHook)
                await ((IAsyncDisposable)host).DisposeAsync();
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"ollmem hook {hookEvent}: {ex.GetType().Name}: {ex.Message}");
            noDecisionOwed = true;
        }
    });

    await Task.WhenAny(work, Task.Delay(budget + TimeSpan.FromSeconds(1)));

    // Some agents (Cursor) read silence from a permission hook as a block, so
    // a hook that never got to answer still says "no decision".
    if ((!work.IsCompleted || noDecisionOwed) && HookCommand.NoDecisionReply(args[1..]) is { } reply)
        await Console.Out.WriteLineAsync(reply);
    return work.IsCompleted ? exitCode : 0;
}

builder.Services
    .AddMcpServer(o => o.ServerInstructions = OllMem.Mcp.ServerInstructions.Text)
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
return 0;

static double? ReadDouble(string name) =>
    double.TryParse(
        Environment.GetEnvironmentVariable(name),
        System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture,
        out var value)
        ? value
        : null;
