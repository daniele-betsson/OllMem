# Getting started

Five minutes from zero to your first stored memory.

> **Prefer a guided setup?** Run `./install.sh` from the repository root
> (on Windows, `.\install.ps1` in PowerShell). It builds OllMem as two .NET
> tools — `ollmem-mcp` and `ollmem-api` — and hands over to `ollmem-mcp setup`,
> which asks how you want to use OllMem (MCP server or HTTP API), which models to
> use — on an Ollama server, in-process with no server (ONNX embeddings and a
> llama.cpp chat model, for machines where Ollama can't run), a mix, or simple
> keyword matching — and where memories should live (SQLite,
> git-synced, Google Cloud Firestore, or in-memory) — then installs the
> dependencies, generates the master encryption key, writes all
> configuration and launchers into `~/.ollmem`, smoke-tests the result, and can
> register the MCP server with your AI tools (Claude Desktop, Claude Code,
> Cursor, VS Code / GitHub Copilot, the Copilot CLI, Gemini CLI), symlink the
> launchers into `~/.local/bin`, install OllMem's [agent
> hooks](usage.md#agent-hooks) for Claude Code, Cursor, the Copilot CLI and
> the Gemini CLI (a memory briefing at session start, a dead-end guard,
> extraction at session end), and set the API up as a login service (a
> launchd agent, a systemd user service, or a scheduled task on Windows). With
> Firestore persistence it can also deploy the API itself to Firebase (Cloud
> Run + Firebase Hosting), so your memory is reachable from every machine —
> `./install.sh --persistence firestore --deploy-firebase`. Re-running it is
> safe (your key and memories are kept), every question is also a flag
> (`./install.sh --help`), and `./install.sh --uninstall` removes it again.
> Once installed, `ollmem-mcp setup` works from anywhere: it asks again (or
> `ollmem-mcp setup --uninstall` removes it).
> The steps below do the same thing by hand.

> **Already installed?** Get new features (like the [browser graph
> dashboard](usage.md#see-the-graph-in-your-browser-graph)) with `git pull`
> followed by `./update.sh` (on Windows, `.\install.ps1 --update`). It rebuilds
> the tools from the current source and brings your existing installation up to
> them without touching your configuration, master key, or stored
> memories, restarts the API service if one is running, and can add a
> component your original install skipped — an MCP-only installation is
> offered the HTTP API, which serves the dashboard, and agents found without
> OllMem's hooks are offered them (`./update.sh --help`). Installed hooks are
> refreshed to the rebuilt launcher. `./update.sh --models` asks the model
> question again: it rewrites only the model lines of `ollmem.env`, downloads
> what the new choice needs, and offers to re-embed stored memories when the
> search model changed (or non-interactively, e.g.
> `./update.sh --yes --matching local`).
> To keep the API running in the background and start it at every login, run
> `./service.sh` — it installs a launchd agent (macOS) or systemd user
> service (Linux), and also gives you `status`, `restart`, `logs`, and
> `uninstall` subcommands. On Windows (or anywhere), `ollmem-mcp service`
> does the same with a scheduled task at logon.

## 1. What you need

- [.NET 10 SDK](https://dotnet.microsoft.com/download) — the thing that builds
  and runs the project.
- *(Optional but recommended)* [Ollama](https://ollama.com/download) — a free
  program that runs open-source AI models on your computer. OllMem works
  without it, but with it the memory becomes much smarter
  (see [why](#2-optional-make-it-smart-with-ollama)).

## 2. (Optional) Make it smart with Ollama

Without Ollama, OllMem matches memories by keywords ("Berlin" only matches
"Berlin"). With Ollama, it matches by **meaning** ("where is my home?" finds
"lives in Berlin"). Two commands:

```bash
ollama pull nomic-embed-text   # understands what sentences mean (~270 MB)
ollama pull llama3.2           # reads conversations and finds facts (~2 GB)
```

That's it — OllMem finds the Ollama server automatically when it starts. No
API key, no account, no cost.

**Can't run Ollama?** (Some managed machines block it.) Meaning-search can run
inside OllMem itself instead: `ollmem-mcp models pull` downloads the same
embedding model for ONNX Runtime, and `OLLMEM_ONNX_MODEL_DIR` turns it on —
see [In-process embeddings](configuration.md#in-process-embeddings-no-ollama-needed).
Fact extraction can run in-process as well, on llama.cpp:
`OLLMEM_LLAMACPP_MODEL='ollama:llama3.2'` reuses a model Ollama already
downloaded (or point it at any GGUF file) — see
[In-process chat model](configuration.md#in-process-chat-model-no-ollama-needed).

## 3. Run OllMem

```bash
# Check everything works (all tests run offline)
dotnet test

# Start the memory server (listens on http://localhost:5021)
dotnet run --project src/OllMem.Api
```

Watch the startup log: it either says `Ollama detected …` (smart mode) or
warns that it fell back to the built-in offline mode. Both are fine.

> ⚠️ **Heads-up:** with no other settings, memories live in RAM and are
> encrypted with a temporary key — **everything is forgotten when you stop the
> server**. That's perfect for trying things out. When you want memories to
> survive restarts, see
> [Configuration → Persistence](configuration.md#keeping-memories-forever-persistence).

## 4. Store and recall your first memory

```bash
BASE=http://localhost:5021

# Tell OllMem about a conversation — it extracts the facts by itself
curl -s -X POST $BASE/v1/extract -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "transcript":"User: Hi, I live in Berlin and I work at Acme. I love cycling."
}'

# Ask a question — OllMem finds the right memory by meaning
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "query":"where does the user live","topK":3
}'
```

You just watched OllMem read a conversation, save the facts, and answer a
question about them. 🎉

## 5. What next?

- [Using OllMem](usage.md) — everything else it can do (updating facts, the
  knowledge graph, the audit log, plugging it into Claude Desktop).
- Open <http://localhost:5021/admin> — the [admin panel](usage.md#the-admin-panel-admin):
  browse memories, confirm what a model extracted, check the audit log, back up.
- [Use it from anywhere](usage.md#use-it-from-anywhere-remote-mcp) — reach the
  same memory from another machine or from claude.ai.
- [Backups and moving between machines](usage.md#backups-and-moving-between-machines-export-import-migrate).
- [Configuration](configuration.md) — keep memories forever, share them
  across machines, switch models, turn on security.
