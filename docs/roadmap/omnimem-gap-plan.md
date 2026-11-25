# OmniMem gap analysis and feature plan

*Written 2026-11-25. Compared against OmniMem `main` at commit `11f5a40` (2026-11-22, v7.0.12 era, Rust) and OllMem `main` at `272a5d8`.*

OmniMem (github.com/richarvey/OmniMem) is a self-hosted memory server written in Rust. It is a single binary that holds the MCP server, a local ONNX embedder, RSS ingestion and a settings web panel, with everything stored in one SQLite file. It exposes **49 MCP tools** over streamable HTTP. OllMem exposes **9**.

## Where OllMem is already ahead (keep these as the pitch)

| OllMem has | OmniMem's equivalent |
|---|---|
| AES-256-GCM per-namespace encryption, Ed25519 request signing, a hash-chained tamper-evident audit log | A plain SQLite file, bearer token or OAuth, and an audit log with no tamper evidence |
| Owner links: one person across many machines and identities | None. Sharing means one central server behind a reverse proxy |
| Swappable storage: SQLite, a **git-synced repo**, or Firestore | SQLite only. The "Mycelium" network is still a spec, not code |
| A knowledge graph of subject/predicate/object triples, with `neighbors` traversal and a graph view | Nothing graph-shaped |
| Supersession on write by triple *and* by meaning (Ollama reconciler) | A heuristic "opposing language" warning plus an optional Claude check. A person has to resolve every pair |
| As-of recall and per-relation `history` | Bi-temporal since 7.0.11, so roughly at parity. See item 3.4 |
| Session-to-durable consolidation | None |
| Scope tiers (user, agent, session) with namespace-affinity ranking | Namespaces are memory *kinds* (episodic, project and so on), not scopes |
| A fully local Ollama LLM for extraction and reconciliation | Its LLM features need an Anthropic API key |

## The gaps, grouped into phases

Effort is a rough guess: **S** is a day or two, **M** is about a week, **L** is several weeks.

### Phase 0: quick wins

**Status (2026-11-25): implemented, not yet committed.** 0.1 through 0.5 shipped, with these differences from the plan below:
- **The relevance floor is off by default.** On the live store (nomic-embed-text), a clear match scored 0.38 while filler scored 0.22–0.27. A fixed default would have cut real hits. Weak matches are flagged relative to the best result's similarity (default 0.75x), and weak matches no longer count as an access.
- **Compact recall** is `compact: true` on `ollmem_recall` (and on `ollmem_list`), not a separate tool.
- **REST parity:** `GET /v1/memories/{id}`, `GET /v1/memories` and `GET /v1/stats`, plus `minSimilarity` and `weakMatch` on `/v1/recall`.
- **Follow-up found while testing:** `OllamaEmbeddingService` sends no `search_query:` / `search_document:` task prefixes. nomic-embed-text is trained to expect them, which probably explains the compressed similarity scale. Adding them changes the vector space, so it needs a re-embed migration.

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 0.1 | **Server-sent instructions** | Puts its usage guide in the MCP `instructions` field at connect time, so users have no CLAUDE.md to copy | Ship a condensed version of the memory policy (recall before work, remember as you learn, which scopes to use) in `McpServerOptions.ServerInstructions`. This removes most of the per-repo CLAUDE.md boilerplate | S |
| 0.2 | **Relevance floor and weak-match flag** | Drops results below `RECALL_MIN_SCORE` and flags a weak band. Both thresholds are checked against *raw similarity*, so the ranking weights only reorder results and never drop one | Add `Recall.MinSimilarity` and `Recall.WeakSimilarity` options and a `weakMatch` field on `ScoredMemory`. Today recall always returns `topK` results, so off-topic hits come back (the 0.14-similarity hits in a typical recall are noise) | S |
| 0.3 | **Get / explain / list by id** | `recall_detail`, `explain_memory` and a paginated `memory_audit` that counts memories by state | Add `ollmem_get(id)` (full node plus its history chain), `ollmem_list(owner, scope, scopeId, status?, page)` and `ollmem_stats`. These also come up in the claudian evaluation (2026-09-19) | S |
| 0.4 | **`recall_index` (token-cheap recall)** | Returns ranked 150-character snippets and keys. The agent then fetches only what it needs | Add `ollmem_recall` `compact: true`, which returns id, a truncated statement and `finalScore` with no edge or score breakdown | S |
| 0.5 | **Health and version tools** | `health`, `version` and `queue_status` | Add `ollmem_health`: the backend in use, whether Ollama is reachable, model names, node and vector counts, and git sync lag | S |

### Phase 1: lifecycle and control

**Status (2026-11-25): implemented, not yet committed.** 1.1 through 1.4 shipped, with these differences from the plan below:
- **Forget is an erasure, not a crypto-shred.** Encryption keys are per namespace, so one memory has no key of its own to destroy. Instead its text, triple and embedding are cleared, its encrypted blob is deleted, and a tombstone stays so git sync can't resurrect it. What forget can't reach: git history (older commits still hold the text), and audit entries written before this release (which contained statements). New audit entries carry a content digest instead of the text.
- **Tags and project** are labels on the memory, not scopes. A project-filtered recall also returns memories with no project unless `strictProject` is set.
- **Provenance** is how a memory got in (Remembered, Extracted or Consolidated) rather than OmniMem's asserted/concluded/retrieved, because OllMem can tell the first but not the second. **Trust** is Accepted, Candidate or Rejected. Disputed is left to the 3.2 conflict queue. A rejected memory is also archived, so it leaves the graph without the stores having to know about trust.
- **The trust CLI** is `ollmem-mcp trust …`: the existing binary and the same store configuration, with no new executable. It refuses to run without an interactive terminal and needs a typed confirmation.
- **Storage:** all three backends persist the new fields. SQLite migrates in place. Git merges let a forget win outright, a retirement win over reversible states, and otherwise keep the later metadata edit. Firestore queries each current status separately, so no composite index is needed. The Firestore code compiles, but its tests only run against the emulator, which wasn't available here.

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 1.1 | **Memory lifecycle** | `ACTIVE`, `DEPRIORITISED` (0.2x weight, with `reinstate_hints` that bring a memory back when a later query mentions them), `ARCHIVED` (0x) and `forget`, which needs `confirm=true` | Extend `MemoryStatus` with `Deprioritised` and `Archived`. Add `ollmem_deprioritise`, `ollmem_archive`, `ollmem_reinstate` and `ollmem_forget`. Make `forget` **crypto-shred**: delete the blob, remove the vector, and leave a tombstone that the git sync carries to other machines. The audit chain records the deletion without the content. This plays to OllMem's security story | M |
| 1.2 | **Tags and project metadata** | Every memory has a `project` and up to 20 `tags`, which recall can filter on. There is also `retag` | Add `Project` and `Tags` to `MemoryNode` and to all three storage backends. Add `projectFilter` and `tags` to recall and `ollmem_retag`. Today every Claude Code memory sits in one `agent/claude-code` bucket, so recall mixes projects (weave.pam, goliath and others) | M |
| 1.3 | **Provenance and trust** | `provenance` (`asserted`, `concluded`, `retrieved`) and `trust` (`accepted`, `candidate`, `disputed`, `superseded`, `rejected`). LLM-extracted facts start as `candidate` at 0.9x weight. Only a person can confirm or reject, never an agent | Tag every node with how it got in: `ollmem_remember` writes `asserted`, while `ollmem_extract` and consolidation write `concluded`. Rank `candidate` at 0.9x and `disputed` at 0.8x. Add `ollmem trust confirm` / `reject` as a CLI command that needs a TTY, so an agent can't promote its own conclusions. This matters more for OllMem than for OmniMem, because OllMem auto-extracts and auto-supersedes | M |
| 1.4 | **Topic suppression** | `suppress_topic` keeps a topic out of every recall and the briefing until it is lifted | Add `ollmem_suppress` / `ollmem_unsuppress` / `ollmem_suppressions`, stored per owner (and synced) so a suppression applies on every machine | S |

### Phase 2: memory that works without the agent asking

OmniMem's strongest evidence is its dead-end benchmark. In 20 runs with the MCP server attached and the answer in the store, the agent made **zero** memory calls, even with instructions telling it to. Hooks fixed that: in their 10 paired runs, every repeat of an abandoned approach was blocked, and treated runs cost 27% less. OllMem currently relies on exactly the kind of CLAUDE.md instructions that benchmark says don't work.

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 2.1 | **Claude Code hooks** | `omnimem hook session-start` injects a briefing. `pre-tool-use` denies an Edit, Write or Bash call that matches a known dead end. `session-end` records what the session changed. `install-hooks` merges them into `settings.json` and keeps a backup | Add an `OllMem.Cli` project with `ollmem hook session-start | pre-tool-use | session-end` and `ollmem install-hooks [--project] [--dry-run]`. **Session-end is where OllMem can beat OmniMem**: read `transcript_path` from the hook input, run `ExtractAndStoreAsync` into the session scope, then `ConsolidateAsync` into agent scope. That uses the pipeline OllMem already has. Codex, OpenCode and Kiro speak similar hook protocols, so add those afterwards | M–L |
| 2.2 | **Briefing** | `briefing(project)` returns project context, experience stats, stale memories, open contradictions, reinstate candidates and skill suggestions, all in one call | Add `ollmem_briefing(owner, project?)`: the user's top preferences, the project's facts, what changed since the last session (from `history`), open conflicts (item 3.2), stale facts and dead ends. The session-start hook uses it | M |
| 2.3 | **Experience and the graveyard** | `record_experience` (effort 1–5, outcome, abandoned approaches, breakthrough, lesson) and `log_abandoned`. Matching dead ends are shown first in recall, using a fast keyword pass that runs before embedding. Effort multiplies the weight of a success by up to 1.8x | Store a dead end as a triple, e.g. `(approach "onnxruntime on alpine", abandoned_because, "SIGILL on musl")`, plus `effort` and `outcome` fields. Add `ollmem_log_abandoned`, `ollmem_record_outcome` and `ollmem_check_abandoned`. Recall puts dead-end warnings first. `ExperienceWeight` becomes a fourth factor in `finalScore`, next to similarity, decay and affinity. The pre-tool-use hook (2.1) depends on this | M |

### Phase 3: recall quality and hygiene

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 3.1 | **Hybrid lexical and vector search** | *Not built.* It is on OmniMem's TODO list. OmniMem's recall is purely semantic | **Leapfrog here.** Run SQLite FTS5 with BM25 alongside the vector search and fuse the two with reciprocal-rank fusion, so exact tokens such as `onnxruntime`, error codes and version numbers always match. The hashing-embedding fallback in particular is weak on exact tokens. Firestore and git need an in-process inverted index. **Caveat:** `statement` is stored in plaintext in the SQLite `memories` table today (only the blob is encrypted). That makes FTS5 easy, but it also means "encrypted at rest" doesn't cover the index. Decide on this deliberately: either accept it and document it, or encrypt `statement` and build the lexical index over keyed-hash tokens (a blind index) | M |
| 3.2 | **Conflict review queue** | Contradiction pairs are resolved as `supersedes`, `both_valid`, `both_wrong`, `false_positive` or `reopened`, through a human gate (MCP elicitation, the panel or the CLI) | OllMem supersedes on its own, which is good, but nothing can undo a wrong retirement by the reconciler. Record each supersession with its confidence and route low-confidence ones into a `pending` state. Add `ollmem_conflicts` (list) and `ollmem_resolve(idA, idB, outcome)`, where `reopened` and `false_positive` un-supersede and the audit log records the reversal | M |
| 3.3 | **Bulk dedupe and background maintenance** | `find_duplicates` clusters near-duplicates using the stored vectors (no re-embedding). Every N briefings it runs a dedupe pass and a contradiction scan, and expires old articles | Add `ollmem_find_duplicates(namespace, threshold=0.92)` and a hosted background service that dedupes, flags stale facts (not accessed in more than N days) and reruns the reconciler over pairs written before the semantic reconciler existed | S–M |
| 3.4 | **Valid time as well as transaction time** | `valid_from`/`valid_to` (when a fact was true) are separate from `recorded_at`/`retired_at` (when OmniMem believed it). Recall takes `valid_at` and `known_at`. `end_validity` records that a fact stopped being true without anything replacing it | OllMem's `asOf` is transaction time only (`CreatedAt`/`RetiredAt`). Add optional `ValidFrom`/`ValidTo`, accept natural-language dates in `remember`, add `validAt` to recall, and add `ollmem_end_validity` for facts like "we stopped using Traefik" that have no replacement | M |
| 3.5 | **Cross-project recall by domain** | Projects declare work-type domains (`rust`, `docker` and so on, with aliases such as `py` → `python`). `domain_filter` searches every project that declares a domain | Once 1.2 is done, add an `ollmem_set_project(name, stack, domains)` record and `domainFilter` on recall | S |

### Phase 4: how people reach it

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 4.1 | **Streamable-HTTP MCP and OAuth 2.1** | `/mcp` over HTTP with a bearer token or OAuth 2.1, so claude.ai and remote clients can connect | The OllMem MCP server is stdio only. Add an HTTP MCP endpoint to `OllMem.Api`, reusing the engine and keeping Ed25519 signing for the REST API. Put OAuth 2.1 in front for claude.ai custom connectors. Cloud Run is already deployed, so remote MCP comes almost free | M |
| 4.2 | **Admin panel** | `/admin`: browse and search memories, the Unconfirmed, Duplicates, Contradictions, Suppressions and Backups pages, an audit viewer, configuration and telemetry. It uses sign-in, CSRF and one-time links | Grow `wwwroot/graph.html` into a small panel: memory browser, confirm/reject (1.3), the conflict queue (3.2), duplicates (3.3), an audit-chain viewer **with verification** (a feature OmniMem can't offer) and the owner-link manager | L |
| 4.3 | **Backup, export and cross-backend migration** | `dump_to_file` / `restore_from_file` (merge, dry-run, never raises trust) and `omnimem export`/`import` | Add `ollmem export` / `import` as a portable, signed JSON bundle, plus `ollmem migrate --from sqlite:… --to git:…`. That fits the "portable" pitch better than anything OmniMem has. Restore merges by id and never resurrects a forgotten tombstone | M |
| 4.4 | **Document ingestion** | `remember_document` splits a document into linked chunks that share a `doc_id`, using one of four strategies | Add `ollmem_remember_document`: chunk the document, store the chunks as nodes linked by `(doc, has_chunk, …)` edges, and optionally run extraction over each chunk | M |
| 4.5 | **Recall explainability** | `why_did_you_mention(query)` searches a 30-day recall log | Log each recall (query hash, returned ids and the score breakdown) to the audit log at a debug level, and add `ollmem_why(id)` | S |
| 4.6 | **Client installers and guides** | Guides for 11 clients, a tray app with "Add to Claude Code" / "Add to Claude Desktop", and DMG, MSI, Flatpak, deb/rpm and Docker builds | Extend `install.sh` to detect and configure Claude Code, Claude Desktop, Cursor and Codex, and publish a Docker image. A tray app is probably not worth building | M |
| 4.7 | **Benchmark harness** | A Python harness for LoCoMo-style memory benchmarks, a dead-end benchmark and a session benchmark, with published per-question results | Add a `bench/` harness that drives `OllMem.Mcp` over JSON-RPC (the smoke-test pattern already works). Measure recall quality, latency and tokens, and show what the hooks (2.1) change before claiming anything | M |

### Phase 5: the big one

| # | Feature | What OmniMem does | What OllMem should do | Effort |
|---|---|---|---|---|
| 5.1 | **Skill compiler** | `compile_skill(domain)` distils lessons and dead ends that recur at least twice into a `SKILL.md` in which every rule cites its source memories. It proposes a diff; a person accepts it and an agent can't. `bless` lets one lesson skip the recurrence threshold. The briefing suggests skills rather than loading them | This needs 1.2, 1.3, 2.3 and 3.5 first. Build it on the graph: cluster the triples for a domain, require at least two supporting nodes, render the result with citations, and write it to `~/.claude/skills/<domain>/SKILL.md` behind the same human gate as 1.3. This is the feature that turns stored memory into how the agent actually behaves | L |

## Deliberately not copying

- **RSS knowledge feeds and licence classification.** These are scope creep for a personal memory layer. If knowledge ingestion is ever wanted, document ingestion (4.4) covers it.
- **Mycelium fields** (`origin_id`, `epoch`, `classification`). OmniMem stamps them but nothing reads them yet. OllMem's owner links and git sync already solve the multi-machine problem in a different way.
- **A desktop tray app.** It is heavy to build and maintain, and the install script plus the panel cover the need.

## Suggested order

1. **Phase 0** in one PR. The instructions field and the relevance floor alone change daily use.
2. **2.1 hooks, with session-end → extract → consolidate**, plus **2.2 briefing**. This is the biggest behaviour change, it reuses the existing pipeline, and it is the first thing to benchmark (4.7).
3. **1.1 lifecycle with crypto-shred forget**, **1.2 tags and projects**, **1.3 trust**.
4. **3.1 hybrid search** (OmniMem doesn't have it yet) and **3.2 conflict review**.
5. **2.3 graveyard**, which makes the pre-tool-use hook worth having, then the rest of Phase 3.
6. Phase 4 as demand appears, then **5.1 skills**.

Every new MCP tool changes the `ollmem_*` surface, so `CLAUDE.md` (and the global `~/.claude/CLAUDE.md` copy) must be updated in the same PR.
