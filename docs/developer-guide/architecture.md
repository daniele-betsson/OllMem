# Architecture

OllMem is a hierarchical, verifiable memory layer for LLM agents, implemented
in C# / .NET 10. This page explains how the solution is put together and how a
fact flows through it.

## Solution layout

```
OllMem.slnx
├─ src/
│  ├─ OllMem.Core/                 Domain + all engine services (no web deps)
│  │  ├─ Domain/                  MemoryNode, GraphEdge, Namespace, MemoryScope, OwnerLink…
│  │  ├─ Abstractions/            Interfaces for every swappable component
│  │  ├─ Embeddings/              HashingEmbeddingService (deterministic, local)
│  │  ├─ Storage/                 In-memory vector + graph + content-addressed blob
│  │  ├─ Extraction/              RuleBasedFactExtractor (auto fact extraction)
│  │  ├─ Security/                Ed25519, AES-256-GCM cipher, hash-chained audit
│  │  ├─ Retrieval/               SoftDecayScorer (decay + recency/usage weight), LexicalIndex (BM25)
│  │  ├─ Documents/               DocumentChunker (paragraph, sentence, markdown, fixed)
│  │  ├─ Portability/             MemoryBundle + BundleFile (signed export/import)
│  │  ├─ Skills/                  SkillCompiler (lessons and dead ends → SKILL.md), LineDiff
│  │  ├─ Administration/          Person-only commands: trust, skills, export/import
│  │  └─ Engine/                  OllMemMemoryEngine (orchestrator) + NamespaceAffinityScorer
│  ├─ OllMem.Models.Ollama/        Model backend: local Ollama server (embeddings + extraction)
│  ├─ OllMem.Models.Onnx/          In-process embeddings on ONNX Runtime (no model server)
│  ├─ OllMem.Models.LlamaCpp/      In-process chat model on llama.cpp (GGUF, Metal or CPU)
│  ├─ OllMem.Storage.Firestore/    Google Cloud Firestore-backed persistent stores (cloud memory)
│  ├─ OllMem.Storage.Git/          Git-synced persistent stores (shared memory across machines)
│  ├─ OllMem.Storage.Sqlite/       SQLite-backed persistent stores
│  ├─ OllMem.Api/                  ASP.NET Core minimal API + Ed25519 auth middleware,
│  │                               remote MCP at /mcp with access keys + OAuth 2.1 (Mcp/),
│  │                               admin panel at /admin (Admin/, wwwroot/admin.html)
│  ├─ OllMem.Mcp.Tools/            The ollmem_* MCP tools, shared by stdio and HTTP
│  └─ OllMem.Mcp/                  Stdio MCP server + person-facing commands (trust,
│                                  skills, export, import, migrate, hook, install-hooks,
│                                  and setup / service: the installer, Setup/)
├─ bench/
│  └─ OllMem.Bench/                Benchmark harness: drives ollmem-mcp over JSON-RPC
└─ tests/
   ├─ OllMem.Core.Tests/           xUnit unit + API integration tests
   └─ OllMem.Mcp.Tests/            xUnit tests of ollmem-mcp setup / service (Setup/)
```

`OllMem.Core` has no web or storage-technology dependencies; everything
technology-specific lives in the satellite projects and plugs in via DI.

## The installer

The installer is C#, in `src/OllMem.Mcp/Setup/`, so it is the same on macOS,
Linux and Windows. The scripts at the repository root only get it running:

| Script | What it does itself | Then runs |
|--------|---------------------|-----------|
| `install.sh`, `install.ps1` | Check for the .NET 10 SDK, pack `OllMem.Mcp` and `OllMem.Api` from the checkout, install the `ollmem-mcp` tool | `ollmem-mcp setup` |
| `update.sh` (`install.ps1 --update`) | Offer `git pull` (`update.sh` only), pack again, update the tools that are installed | `ollmem-mcp setup --update` |
| `service.sh` | Nothing | `ollmem-mcp service` |

- **Packages.** A build from a checkout gets the version
  `0.0.0-local.<UTC time>` and goes into a temporary package folder, passed to
  setup as `--add-source` and deleted when the script ends. `install.sh` and
  `update.sh` use an existing folder of packages instead when
  `OLLMEM_TOOL_SOURCE` (and `OLLMEM_TOOL_VERSION`) are set.
- **The API tool is optional.** The scripts update `ollmem-api` if it is
  installed, but only setup installs it, when the API is chosen. Because the
  package folder is gone afterwards, a checkout build of `ollmem-mcp setup` run
  on its own can't install the API; it says so and points at
  `./update.sh --add api`.
- **An installation is a folder** (`--prefix`, default `~/.ollmem`) with
  `ollmem.env` and launchers in `bin/` that set `OLLMEM_ENV_FILE`. The tools are
  shared by all of them. Setup keeps a list of installations in the per-user
  data folder (`ollmem-mcp setup --installations` prints it). Uninstalling
  removes only the login service, MCP client entries, hooks and links that run
  that installation, and the tools go with the last one.
- **The login service** (`ApiService`) is a launchd agent, a systemd user unit
  or a Windows scheduled task. `OLLMEM_SERVICE_SUFFIX` renames it, so a test
  installation never touches a real one.

## The component model: interfaces + `TryAdd*`

Every swappable concern is an interface in `OllMem.Core/Abstractions`, and
`AddOllMemMemory()` registers its default implementation with
`TryAddSingleton`. That single convention is the whole extension mechanism:
**whatever is registered *before* `AddOllMemMemory()` wins**, and the rest of
the stack is untouched.

| Interface | Role | Offline default | Ships in this repo |
|-----------|------|-----------------|--------------------|
| `IEmbeddingService` | text → L2-normalised vector | `HashingEmbeddingService` | `OllamaEmbeddingService`, `OnnxEmbeddingService` |
| `IChatModel` | system + user message → reply (JSON on request) | none: the chat features below fall back to their rules | `OllamaClient`, `LlamaCppChatModel` (in-process) |
| `IFactExtractor` | transcript → candidate facts | `RuleBasedFactExtractor` | `ChatFactExtractor` (on an `IChatModel`) |
| `IFactReconciler` | does a new fact duplicate or contradict an existing one? | `ThresholdFactReconciler` | `ChatFactReconciler` |
| `IMemoryConsolidator` | a session's memories → the facts worth keeping | `PassThroughConsolidator` | `ChatMemoryConsolidator` |
| `IVectorStore` | semantic half of the hybrid store | `InMemoryVectorStore` | `SqliteHybridStore`, `GitHybridStore`, `FirestoreHybridStore` |
| `IGraphStore` | relationship half of the hybrid store | `InMemoryGraphStore` | `SqliteHybridStore`, `GitHybridStore`, `FirestoreHybridStore` |
| `IBlobStore` | content-addressed encrypted payloads | `InMemoryBlobStore` | `SqliteBlobStore`, `GitBlobStore`, `FirestoreBlobStore` |
| `IAuditLog` | append-only hash-chained log | `HashChainedAuditLog` | `SqliteAuditLog`, `GitAuditLog`, `FirestoreAuditLog` |
| `IPayloadCipher` | per-namespace authenticated encryption | `AesGcmPayloadCipher` | — |
| `ISignatureScheme` | ownership assertion (Ed25519) | `Ed25519SignatureScheme` | — |
| `IDecayScorer` | non-destructive relevance decay | `SoftDecayScorer` | — |
| `IOwnerLinkStore` | which owner ids are the same caller | `InMemoryOwnerLinkStore` | `SqliteOwnerLinkStore`, `GitOwnerLinkStore`, `FirestoreOwnerLinkStore` |
| `IMemoryEngine` | orchestrator over all of the above | `OllMemMemoryEngine` | — |

Composition happens in the hosts (`OllMem.Api/Program.cs`,
`OllMem.Mcp/Program.cs`):

```csharp
// Order matters: overrides first, core last.
builder.Services.AddOllMemGitStorage(...);      // or AddOllMemSqliteStorage(...) / AddOllMemFirestoreStorage(...)
builder.Services.AddOllMemOnnxEmbeddings(...);  // in-process embeddings, when a model folder is set
builder.Services.AddOllMemLlamaCppChat(...);     // in-process chat model, when a model is set
builder.Services.AddOllMemOllamaModels(...);    // model backend
builder.Services.AddOllMemMemory(o => { ... }); // fills every remaining slot with defaults
```

See [Extending models](extending-models.md) and
[Extending storage](extending-storage.md) for writing your own
implementations.

## Life of a fact

**Write path** (`RememberAsync` / `ExtractAndStoreAsync` in
`Engine/OllMemMemoryEngine.cs`):

1. `IFactExtractor` turns a transcript into `ExtractedFact`s (statement +
   subject/predicate/object edge). Explicit `remember` calls skip this step.
2. `IEmbeddingService` embeds the statement — needed both to store it and to
   find conflicts, so it happens first.
3. **Conflict resolution** (REQ-2.2), in two passes:
   - *Exact relation*: `IGraphStore.FindByRelationAsync` looks up an active
     memory with the same subject+predicate. Same object → the existing
     memory is refreshed, except that an experience record (dead end or
     outcome) recorded again after `Experience.RecurrenceWindow` (10 minutes)
     is a recurrence and retires the earlier record (audited as "recorded
     again"); different object → it is retired. This pass is
     **skipped for a memory saved without a triple**, which gets a synthetic
     `("user", "note")` edge that every other untyped memory in the namespace
     would collide with.
   - *Semantic*: the nearest memories by cosine similarity go to
     `IFactReconciler`, which reports `Duplicate` (refresh the existing one),
     `Supersedes` (retire it) or `Unrelated` (store both).
   A retired memory is marked `Superseded`, stamped with `RetiredAt`, and
   linked to its replacement — never deleted. Experience records (dead ends,
   outcomes) and document chunks skip the semantic pass and are keyed by their
   triple alone: neighbouring dead ends or chunks read alike but must never
   refresh or retire one another.
4. `IPayloadCipher` encrypts the payload with a key derived (HKDF-SHA256) from
   the master key and the namespace key, then `IBlobStore.PutAsync` stores the
   ciphertext content-addressed by SHA-256.
5. The `MemoryNode` is upserted into `IVectorStore` and its edge into
   `IGraphStore`.
6. `IAuditLog.AppendAsync` records the action, chained to the previous entry's
   hash.

`RememberResult.Outcome` reports which path was taken: `Created`, `Refreshed`
or `Superseded`.

**Read path** (`RecallAsync`):

1. Embed the query.
2. `IVectorStore.SearchAsync` ranks active nodes in the caller's own namespace
   by cosine similarity.
3. `IOwnerLinkStore.GetLinkedOwnersAsync` resolves the caller's identity, and
   `IVectorStore.ListOwnersActiveAsync` reads the current memories of every
   namespace those owners hold (see [Recall reaches beyond the exact
   namespace](#recall-reaches-beyond-the-exact-namespace)). The engine ranks
   them by cosine similarity and, from the same rows, builds a
   `Retrieval.LexicalIndex` (BM25 over statements). Memories that contain a
   distinctive query term join the candidates however the embedding ranks
   them.
4. `IDecayScorer.Weight` computes a freshness multiplier in `[floor, 1.0]`
   from recency (exponential, `HalfLifeDays`) and usage (log-scaled
   `AccessCount`).
5. `NamespaceAffinityScorer.Score` weights each candidate by how close its
   namespace is to the caller's.
6. Results are deduplicated and reranked by
   `similarity × decayWeight × namespaceAffinity` (× the lifecycle, trust,
   experience and lexical weights); access stats of the returned
   nodes are updated (feeding back into future decay).

### Reading the past

`RecallAsync` and `NeighborsAsync` take an optional `asOf`, and `HistoryAsync`
returns a relation's whole timeline. All three rest on one idea: a memory is
current over the half-open window `[CreatedAt, RetiredAt)`.

- `IVectorStore.ListHistoryAsync` / `ListOwnersHistoryAsync` return nodes
  **regardless of status** — the search methods filter retired nodes out, so a
  historical recall ranks candidates in the engine instead of the store.
- Decay is evaluated at the viewpoint, not at `now`; judging a historical
  answer by today's clock would fade every fact by the elapsed time.
- A historical read never calls `Touch`, so looking into the past cannot
  distort the decay model. It is still audited, with the viewpoint in the detail.
- Memories retired before `RetiredAt` existed have it resolved from their
  successor's `CreatedAt`. One with no successor is treated as *never* current
  rather than current forever, so a historical read can't resurrect it.

### Consolidation

`ConsolidateAsync(source, target)` drains a session namespace into a durable
one: `IMemoryConsolidator` summarises the session's active memories, each
resulting fact goes through the normal write path in `target` (so the usual
conflict resolution applies, and re-running promotes nothing new), and the
originals are marked `Consolidated` with a `RetiredAt`. They leave recall and
the graph but stay in history and in `asOf` reads. `dryRun` returns the facts
without writing anything.

## Namespaces and scopes

`Namespace = (owner, MemoryScope, scopeId)` where `MemoryScope` is `User`,
`Agent` or `Session` (REQ-1.1). Every store keys data by the namespace's
canonical `Key`, and every encryption key is derived per namespace, so
namespaces are isolated both logically and cryptographically. When request
signing is enabled, the verified Ed25519 public key *becomes* the owner
(`SignatureAuthMiddleware`), making ownership unforgeable.

### Recall reaches beyond the exact namespace

An exact `(owner, scope, scopeId)` match is not the only thing recall sees.
`OllMemMemoryEngine.RecallAsync` issues two queries:

1. `IVectorStore.SearchAsync(ns, …)` — the caller's own namespace, always fully
   considered so it can never be crowded out.
2. `IVectorStore.ListOwnersActiveAsync(linkedOwners, …)` — every namespace
   belonging to the caller's owner *or* an owner linked to it, ranked by the
   engine both by cosine similarity and by BM25 over the same rows.

Candidates are then merged, deduplicated, and weighted by
`NamespaceAffinityScorer`:

| Relationship to the querying namespace | Weight |
|----------------------------------------|--------|
| the same namespace | `1.0` |
| same (or linked) owner, sharing scope or scopeId | `0.9` |
| same (or linked) owner, different scope tier and scopeId | `0.75` |

`FinalScore = similarity × decayWeight × namespaceAffinity`, so an exact match
still wins a tie while a sibling namespace stops being invisible. Candidates
from outside the caller's own namespace must also clear a small raw-similarity
floor, so widening the search doesn't drag in noise.

Crucially, an *unrelated* owner is **filtered out**, never merely down-weighted
— `SearchOwnersAsync` is only ever given the linked-owner set. Compartmentalisation
(REQ-1.3) is preserved by construction rather than by a small multiplier.

### Owner links

`IOwnerLinkStore` records that two owner ids are the same real-world caller —
the same person signing from two machines with two keys. Links are symmetric and
transitive: each connected component of the link graph is one identity.

Linking never merges, moves or re-encrypts anything. Each owner keeps its own
namespaces and its own derived encryption keys; the link only widens the owner
set `RecallAsync` passes to `SearchOwnersAsync`.

`GetAllLinksAsync()` enumerates links for visualisation/administration; the
recall hot path uses `GetLinkedOwnersAsync(owner)` instead. Every persistent
backend implements the store, so with git storage a link syncs between machines
like any other memory (`links/<a>__<b>.json`, named by the canonically sorted
pair so two machines linking the same pair can't conflict).

Linking is exposed on the **MCP surface only** (`ollmem_link_owners`,
`ollmem_unlink_owners`, `ollmem_linked_owners`). It is deliberately absent from
the HTTP API: linking is not an authenticated operation, so a one-sided link
created elsewhere would otherwise unlock another tenant's namespaces through a
signed endpoint. For the same reason `/v1/graph` never lets links widen what a
verified caller can see — it only shows that caller their own links.

## Tuning the engine

`AddOllMemMemory` accepts an options callback:

```csharp
builder.Services.AddOllMemMemory(o =>
{
    o.MasterKeyBase64 = "...";        // 32-byte base64; null = ephemeral
    o.EmbeddingDimensions = 256;      // offline hashing embedder only
    o.Decay = new SoftDecayOptions
    {
        Floor = 0.3,                  // minimum weight; memories never go below
        HalfLifeDays = 30.0,          // recency half-life of the decay curve
        UsageBoost = 0.15,            // how strongly repeated access re-boosts
    };
    o.Reconciliation = new ReconciliationOptions
    {
        DuplicateSimilarity = 0.92,   // at/above this, a new fact refreshes the old one
        CandidateSimilarity = 0.75,   // below this, nothing is ever merged
        MaxCandidates = 5,            // how many neighbours to weigh up
    };
});
```

## Hosts

- **`OllMem.Api`** — ASP.NET Core minimal API (`/v1/remember`, `/v1/extract`,
  `/v1/recall`, `/v1/neighbors`, `/v1/history`, `/v1/consolidate`,
  `/v1/audit`, `/v1/keypair`, `/health`) with
  optional Ed25519 signature middleware. `public partial class Program`
  exists so `WebApplicationFactory` can drive it in integration tests.
- **`OllMem.Mcp`** — stdio MCP server built on the
  [`ModelContextProtocol`](https://www.nuget.org/packages/ModelContextProtocol)
  C# SDK. Tools are declared as attributed static methods in
  `OllMemMemoryTools.cs`; `IMemoryEngine` is DI-injected, the remaining
  parameters become the tool's JSON schema. Logs go to stderr because stdout
  is the protocol channel.

## PRD traceability

| Requirement | Where it lives |
|-------------|----------------|
| REQ-1.1 Hierarchical scope (User/Agent/Session) | `Domain/MemoryScope.cs`, `Domain/Namespace.cs` |
| REQ-1.2 SDK/MCP integration | `OllMem.Mcp` + `OllMem.Api` |
| REQ-1.3 Ed25519 request signing | `Security/Ed25519SignatureScheme.cs`, `Api/SignatureAuthMiddleware.cs` |
| REQ-2.1 Automatic fact extraction | `Extraction/RuleBasedFactExtractor.cs`, `Extraction/ChatFactExtractor.cs` |
| REQ-2.2 Conflict resolution | `Engine/OllMemMemoryEngine.StoreFactAsync`, `Reconciliation/ThresholdFactReconciler.cs`, `Reconciliation/ChatFactReconciler.cs` |
| REQ-2.3 Edge encryption | `Security/AesGcmPayloadCipher.cs` |
| REQ-3.1 Hybrid datastore (graph + vector) | `Storage/InMemoryVectorStore.cs`, `Storage/InMemoryGraphStore.cs` |
| REQ-3.2 Persistent blob storage | `Storage/InMemoryBlobStore.cs`, `OllMem.Storage.Sqlite/SqliteBlobStore.cs`, `OllMem.Storage.Firestore/FirestoreBlobStore.cs` |
| REQ-3.3 Cryptographic audit logs | `Security/HashChainedAuditLog.cs` |
| REQ-4.1 Soft-decay scoring | `Retrieval/SoftDecayScorer.cs` |
| REQ-4.2 Time-aware reranking | `Engine/OllMemMemoryEngine.RecallAsync` |
| Temporal reads (as-of recall, relation history) | `Engine/OllMemMemoryEngine.HistoryAsync`, `Domain/MemoryNode.RetiredAt` |
| Session consolidation | `Engine/OllMemMemoryEngine.ConsolidateAsync`, `Consolidation/PassThroughConsolidator.cs` |

## Open-source dependencies

- [Ollama](https://github.com/ollama/ollama) (MIT) — local model server
  (talked to over plain HTTP; no client package)
  - [nomic-embed-text](https://ollama.com/library/nomic-embed-text)
    (Apache-2.0) — default embedding model
  - [llama3.2](https://ollama.com/library/llama3.2) (Llama 3.2 Community
    License) — default extraction model
- [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT) and
  [Microsoft.ML.Tokenizers](https://github.com/dotnet/machinelearning) (MIT) —
  in-process embeddings (`OllMem.Models.Onnx`)
  - [nomic-embed-text-v1.5](https://huggingface.co/nomic-ai/nomic-embed-text-v1.5)
    (Apache-2.0) — the ONNX export `ollmem-mcp models pull` downloads
- [LLamaSharp](https://github.com/SciSharp/LLamaSharp) (MIT) over
  [llama.cpp](https://github.com/ggml-org/llama.cpp) (MIT) — the in-process
  chat model (`OllMem.Models.LlamaCpp`)
- [BouncyCastle.Cryptography](https://www.bouncycastle.org/) (MIT) — Ed25519
- [ModelContextProtocol](https://github.com/modelcontextprotocol/csharp-sdk)
  (MIT) — MCP server SDK
- [Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/)
  (MIT) — persistent storage
- [Google.Cloud.Firestore](https://github.com/googleapis/google-cloud-dotnet)
  (Apache-2.0) — managed cloud persistent storage
- xUnit + `Microsoft.AspNetCore.Mvc.Testing` — testing

AES-256-GCM, HKDF and SHA-256 come from the .NET base class library.

## Remote MCP: one tool surface, two transports

The tools live in `OllMem.Mcp.Tools` and know nothing about transport. The
stdio server registers them as they are. `OllMem.Api` registers them behind
`WithHttpTransport(Stateless = true)` and adds a call-tool filter,
`McpOwnerPolicy`, that rewrites or refuses the `owner` and `otherOwner`
arguments according to the caller's access key before the tool runs. The
caller's key arrives as claims on `HttpContext.User`, set by a small
middleware in front of `/mcp` that accepts either an access key or an OAuth
access token. The OAuth server (`McpEndpoint`) keeps no state: client ids,
codes and tokens are HMAC-signed JSON, and only redeemed codes are remembered,
for their five-minute life.

## Recall traces

Each recall writes one access entry per returned memory, carrying a trace id
shared by that recall, the rank, a digest of the query and every score factor
(`RecallTrace.FormatDetail`). The detail starts with the wording recall always
used, so older readers of the log still parse it. `WhyAsync` reads the entries
back. Queries are never written, for the same reason memory text never is: the
log is append-only, so anything in it outlives a forget.

## Documents

`RememberDocumentAsync` (`Engine/OllMemMemoryEngine.Documents.cs`) cuts the
text with `Documents/DocumentChunker` and writes, through the ordinary write
path:

- a header `(doc:<slug>, document, "<title> (<digest of the whole text>)")`,
  whose statement names the chunk count and strategy;
- one memory per chunk, `(doc:<slug>, chunk_0001, <digest of the chunk>)`,
  whose statement is `[<title>] <chunk text>`.

All are tagged `document`. Because each chunk owns its own predicate, storing
the title again goes through normal relation conflict resolution slot by slot:
an identical digest refreshes, a different one supersedes, and chunks past the
new end are retired explicitly. The header's digest changes with any edit, so
its chunk count never goes stale.

## Project profiles

`SetProjectAsync` (`Engine/OllMemMemoryEngine.Projects.cs`) stores a project's
domains as `(project:<name>, works_in_domains, "a, b")` and its stack as
`(project:<name>, uses_stack, ...)`, labelled with the project and the tag
`project-profile`. Both go through the ordinary write path as *structural*
facts. That means they skip semantic reconciliation (two projects' profiles
read alike), while relation conflict resolution still makes a re-declaration
refresh or supersede the old one. `Domain/ProjectDomains` normalises domains
(lower case, separators folded to `-`, aliases such as `py` → `python`) and
sorts them, so the same set always produces the same object.

No store knows about profiles. A domain-filtered recall reads the current
profiles of the linked owners once, then resolves the domain to the projects
that declare it. `LabelFilter` keeps a memory if its project is one of those,
or if it carries the domain as a tag. A memory with no project stays in unless
the filter is strict.

## The skill compiler

`CompileSkillAsync` (`Engine/OllMemMemoryEngine.Skills.cs`) is a read: no
access stats change and nothing is audited. It chooses the evidence, and
`Skills/SkillCompiler` (pure, so it is unit-tested directly) does the rest:

1. **Evidence:** current memories of the linked owners that are `Active`,
   `Accepted` and not session-scoped or suppressed, and that belong to the
   domain (a declaring project, or the domain as a tag). Dead ends become
   *avoid* evidence. Outcomes that succeeded or pivoted with a lesson, and
   memories tagged `lesson`, become *prefer* evidence.
2. **Recurrences:** for an experience memory, each earlier record of the same
   relation and outcome that it superseded (the chain is walked) counts as
   another recording. This covers the same dead end or outcome recorded again
   in one namespace (after the recurrence window, or with a new reason), which
   supersedes rather than duplicates.
3. **Clustering:** single-link within each kind. Two memories join when their
   stored embeddings have a cosine of at least 0.85, or when the Jaccard
   overlap of their keyword terms (`Experience.Terms` over the approach or the
   lesson) is at least 0.6. That catches paraphrases the offline embedder
   scores low. Nothing is embedded again.
4. **Rules:** a cluster becomes a rule when its total recordings reach
   `MinSupport` (2), or when a member carries the reserved tag `skill:blessed`.
   The representative member (blessed, then highest effort, then most
   recordings, then newest) supplies the text. Rules are ordered by kind,
   support, effort and text, then capped at `MaxRules`.
5. **Rendering:** YAML frontmatter (`name: ollmem-<slug>`, a description an
   agent matches on), a marker comment holding a digest of the body, then
   numbered rules that cite short ids and a sources table with full ids. The
   output contains no timestamp, so compiling unchanged memories gives
   byte-identical output. `SkillCompiler.Inspect` compares the marker's
   digest with the body, so the CLI can tell a generated file from a
   handwritten one, and an untouched file from a hand-edited one.

`Administration/SkillsCommand` (`ollmem-mcp skills`) is the only writer. Like
`TrustCommand`, it needs an interactive terminal and a typed confirmation, and
it shows a `LineDiff` first. `BlessAsync` is the only way to add or remove
`skill:blessed`: `MemoryLabels.RejectReserved` refuses `skill:` tags on every
write and retag path, and a full retag keeps reserved tags. The briefing calls
the same in-memory compile for each domain of the project (or every declared
domain) and lists those that would hold rules.

## Portability

`ExportAsync` (`Engine/OllMemMemoryEngine.Portability.cs`) reads every node
of the chosen owners, history and tombstones included, plus the owner links
between them and their suppressions, into a `Portability/MemoryBundle`.
`BundleFile` writes it as `{ format, version, payload, signature }`, the
Ed25519 signature covering the payload's compact JSON (the same serializer
options on both sides keep those bytes stable).

`ImportAsync` parses the whole bundle before writing anything, then merges by
id:

| Here | In the bundle | Result |
|---|---|---|
| missing | any | created; payload encrypted under this store's key; re-embedded if the dimension differs (or `Reembed`); a tombstone is stored as a tombstone |
| `Forgotten` | any | left alone (never resurrected) |
| present | `Forgotten` | erased here: blob deleted, tombstone written |
| present | present | content kept (it is fixed per id); access stats take the maximum; status, labels and experience fields take the later edit (`max(CreatedAt, RetiredAt, UpdatedAt)`); trust takes the less believed |

Afterwards, any relation that ended up with two current memories in one
namespace (one written here, one imported) is resolved to the newer, the older
superseded, as `remember` would have done. Every change is audited, and a dry
run writes nothing at all, not even audit entries.
