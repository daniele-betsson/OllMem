# OllMem v2 — Portable AI Memory Layer

An autonomous, hierarchical, verifiable memory layer for LLM agents,
implemented in **C# / .NET 10**. OllMem bridges volatile agent sessions with
durable storage using a **hybrid datastore** (knowledge graph + vector index),
automatic fact extraction, conflict resolution, client-side encryption, and
time-aware reranking.

**Free and open-source by default:** OllMem talks to a local
[Ollama](https://ollama.com) server for real semantic embeddings and LLM fact
extraction — no API key, no cloud account, no per-token cost. If no Ollama
server is running, every component falls back to a deterministic in-process
implementation, so the build always works fully offline (tests, CI, demos).
Where Ollama can't run at all (a managed machine that blocks it, say),
semantic embeddings can run inside the OllMem process instead, on the same
open model through ONNX Runtime: `ollmem-mcp models pull`, then set
`OLLMEM_ONNX_MODEL_DIR` (see [Configuration](docs/user-guide/configuration.md#in-process-embeddings-no-ollama-needed)).
Fact extraction can likewise run in-process on llama.cpp with any GGUF model,
including one Ollama already downloaded: `OLLMEM_LLAMACPP_MODEL='ollama:llama3.2'`.

## Quick start

**Guided install** — one script asks how you want to use OllMem (the MCP
server, the HTTP API or both), which models to use (on an Ollama server, in-process with no server,
a mix of both, or simple keyword matching), where memories should
live (SQLite / git-synced / Google Cloud Firestore / in-memory), then installs
dependencies, builds everything, writes the configuration, smoke-tests the
result, and can register the MCP server with Claude Desktop, Claude Code,
Cursor, VS Code (GitHub Copilot), the GitHub Copilot CLI/desktop app, the
Gemini CLI and Codex. With Firestore persistence it can also deploy the API to Firebase
(Cloud Run + Firebase Hosting), so your memory is reachable from every machine
and cloud agent. It works on macOS, Linux and Windows:

```bash
./install.sh              # interactive (on Windows: .\install.ps1)
./install.sh --help       # every question is also a flag; --yes never prompts
./install.sh --uninstall  # removes it again
./update.sh               # update an existing installation to the current source
./update.sh --add api     # add the HTTP API to an MCP-only installation
./update.sh --models      # switch models later (Ollama, in-process, simple), re-embedding if needed
./service.sh              # run the HTTP API as a login service (starts automatically)

# cloud memory + cloud API, usable from everywhere:
./install.sh --mode both --matching simple --persistence firestore \
             --firestore-project my-project --deploy-firebase
```

On Windows the same flags go to `.\install.ps1`, which also updates
(`.\install.ps1 --update`, with `--add api` or `--models` if you like);
`ollmem-mcp service` stands in for `./service.sh`.

The script builds OllMem as two .NET tools, `ollmem-mcp` (the MCP server and
the command line) and `ollmem-api` (the HTTP API), then hands over to
`ollmem-mcp setup`, which does the asking. Once installed, the tools work on
their own from anywhere: `ollmem-mcp setup` asks again, `ollmem-mcp setup
--uninstall` removes it, and `ollmem-mcp service` manages the login service.
Each tool takes about 1 GB on disk. `ollmem-api` is installed only if you choose
the API; see
[adding or removing the HTTP API](docs/user-guide/getting-started.md#adding-or-removing-the-http-api).

Several installations (`--prefix`) can share the tools: uninstalling one leaves
the others' login service, MCP client entries and agent hooks alone, and
`./install.sh --uninstall` removes the tools only with the last installation.

Or by hand:

```bash
# Build & test (all offline — no model or API key needed)
dotnet test

# Run the API (listens on http://localhost:5021 by default)
dotnet run --project src/OllMem.Api

# Store a memory and recall it
curl -s -X POST http://localhost:5021/v1/extract -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "transcript":"User: Hi, I live in Berlin and I work at Acme."
}'
curl -s -X POST http://localhost:5021/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "query":"where does the user live","topK":3
}'
```

## Documentation

**📖 [Documentation index](docs/README.md)**

For users (simple, no prior knowledge needed):

- [What is OllMem?](docs/user-guide/what-is-ollmem.md) — what it does, in plain words
- [Getting started](docs/user-guide/getting-started.md) — running in 5 minutes
- [Using OllMem](docs/user-guide/usage.md) — the HTTP API and the MCP server (Claude Desktop etc.)
- [Configuration](docs/user-guide/configuration.md) — persistence (SQLite / git-synced shared memory / Firestore cloud memory), models, encryption, request signing

For developers:

- [Architecture](docs/developer-guide/architecture.md) — solution layout, component model, life of a fact, namespace affinity + owner links, PRD traceability
- [Extending the model backend](docs/developer-guide/extending-models.md) — plug in other LLMs / embedding models
- [Extending storage](docs/developer-guide/extending-storage.md) — plug in other databases, blob networks (Walrus/IPFS), audit ledgers

## Highlights

- **Autonomous** — facts are extracted from raw transcripts automatically;
  contradictions supersede old facts instead of deleting them (REQ-2.1/2.2).
- **Knows a restatement when it sees one** — conflicts are caught by meaning,
  not just by an exact subject+predicate match, so rewording a fact refreshes
  it instead of piling up near-duplicates. With a local model it also retires
  a fact a new one contradicts through different words entirely.
- **Hybrid recall** — knowledge graph + vector search, reranked by a
  soft-decay freshness weight so stale facts fade but never vanish
  (REQ-3.1/4.1/4.2).
- **Scope-aware, not scope-blind** — recall also reaches sibling scopeIds and
  scope tiers, ranked below an exact namespace match, so a fact doesn't go
  missing because a scopeId convention drifted.
- **One person, many machines** — link owner ids (`ollmem_link_owners`) and
  recall spans all of them. Links are symmetric, transitive and sync with your
  memory; nothing is merged or re-encrypted, and unlinked owners stay fully
  compartmentalised.
- **Answers as of any date** — nothing is deleted, so recall and graph
  traversal can be asked what the memory said last month, and every
  relationship has a full timeline of when each version was true.
- **Sessions that wrap up** — consolidate a finished session and what it
  learned is promoted into durable agent/user memory, while the short-lived
  chatter leaves recall without being lost.
- **Verifiable & encrypted** — AES-256-GCM per-namespace encryption at rest,
  Ed25519 request signing, hash-chained tamper-evident audit log
  (REQ-1.3/2.3/3.3).
- **Reachable from anywhere** — the same MCP tools over HTTP at `/mcp`, behind
  access keys and a built-in OAuth 2.1 sign-in for claude.ai connectors; an
  admin panel at `/admin`; a container image and `docker-compose.yml`.
- **Lessons become skills** — projects declare their domains (`rust`,
  `docker`, ...), so lessons learned in one project reach the next, and dead
  ends and lessons that recur compile into a cited Claude Code `SKILL.md`,
  which only a person installs (`ollmem-mcp skills compile`).
- **Movable** — signed export/import bundles and `ollmem-mcp migrate` between
  SQLite, git and Firestore, without ever bringing back an erased memory.
- **Portable** — HTTP API and an MCP (Model Context Protocol) server; persist
  to SQLite, to a **git-synced repo shared by all your machines**, or to
  **Google Cloud Firestore** (with one-command deployment to Firebase Hosting +
  Cloud Run); every component swappable behind an interface (REQ-1.2/3.2).

## Solution layout

```
OllMem.slnx
├─ src/
│  ├─ OllMem.Core/            Domain + engine services (no web deps)
│  ├─ OllMem.Models.Ollama/   Free open-source model backend (local Ollama)
│  ├─ OllMem.Models.Onnx/     In-process embeddings (ONNX Runtime, no server)
│  ├─ OllMem.Models.LlamaCpp/ In-process chat model (llama.cpp, GGUF)
│  ├─ OllMem.Storage.Firestore/ Google Cloud Firestore stores (cloud memory, opt-in)
│  ├─ OllMem.Storage.Git/     Git-synced persistent stores (shared memory, opt-in)
│  ├─ OllMem.Storage.Sqlite/  SQLite persistent stores (opt-in)
│  ├─ OllMem.Api/             ASP.NET Core minimal API + Ed25519 auth, /mcp, /admin
│  ├─ OllMem.Mcp.Tools/       The ollmem_* MCP tools (shared by stdio and HTTP)
│  └─ OllMem.Mcp/             MCP server (stdio) + trust/export/import/migrate commands
├─ bench/                     Benchmark harness (drives ollmem-mcp over JSON-RPC)
└─ tests/
   ├─ OllMem.Core.Tests/      xUnit unit + API integration tests
   └─ OllMem.Mcp.Tests/       xUnit tests of ollmem-mcp setup / service
```
