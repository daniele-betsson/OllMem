using OllMem.Core;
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
// same store, configured by the same environment variables.
var trustMode = args.Length > 0 && args[0] == "trust";
var builder = Host.CreateApplicationBuilder(trustMode ? [] : args);

// stdout is the MCP transport channel, so all logs must go to stderr. The trust
// commands talk to a person, so only warnings reach the terminal there.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
if (trustMode)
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
    o.Enabled = !string.Equals(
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
// OLLMEM_RECALL_WEAK_SIMILARITY / OLLMEM_RECALL_WEAK_RELATIVE tune the weakMatch flag.
builder.Services.AddOllMemMemory(o =>
{
    o.MasterKeyBase64 = Environment.GetEnvironmentVariable("OLLMEM_MASTER_KEY_BASE64");
    o.Recall.MinSimilarity = ReadDouble("OLLMEM_RECALL_MIN_SIMILARITY") ?? o.Recall.MinSimilarity;
    o.Recall.WeakSimilarity = ReadDouble("OLLMEM_RECALL_WEAK_SIMILARITY") ?? o.Recall.WeakSimilarity;
    o.Recall.WeakRelativeToTop = ReadDouble("OLLMEM_RECALL_WEAK_RELATIVE") ?? o.Recall.WeakRelativeToTop;
    o.Recall.DeprioritisedWeight = ReadDouble("OLLMEM_RECALL_DEPRIORITISED_WEIGHT") ?? o.Recall.DeprioritisedWeight;
    o.Recall.CandidateWeight = ReadDouble("OLLMEM_RECALL_CANDIDATE_WEIGHT") ?? o.Recall.CandidateWeight;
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
