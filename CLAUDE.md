# OllMem — Agent Instructions

## Memory Policy (OllMem)

You have persistent memory via the OllMem MCP server (`ollmem_*` tools). Use it
actively — **recall from both stores before you work, write to both stores as
you learn.**

### The two-store rule (non-negotiable)

OllMem **complements** the harness's native memory — it never replaces it. If
your harness has its own memory system (Claude Code's memory directory /
`MEMORY.md`, auto-memory, session summaries), keep following its own rules
unchanged, *and* mirror into OllMem.

- **Always double-remember.** Every durable fact worth keeping is written
  **twice**: once to the native store in its native format, once to OllMem via
  `ollmem_remember` as a standalone statement (with a subject/predicate/object
  triple when it fits). Never skip the native write because you saved to
  OllMem. Never skip the OllMem write because you saved natively. "I already
  saved it" is only true when both writes happened.
- **Always double-recall.** Native memory arrives automatically via the
  harness; that is *not* a substitute for calling `ollmem_recall`. Run
  `ollmem_recall` for the task at hand on every substantive task, even when the
  native store already returned something relevant.
- **Always merge, never pick one.** OllMem is a shared store — it holds facts
  written by *other agents, other harnesses, other machines, and earlier
  sessions* that the native store has never seen. Treat native and OllMem
  results as two partial views of the same picture and combine them:
  - Take the union of the facts. Anything only OllMem knows is exactly the
    value OllMem adds — do not discard it as noise because the local store
    didn't corroborate it.
  - Deduplicate on meaning, not wording. The same fact phrased two ways is one
    fact.
  - On genuine conflict, prefer the more recent fact (check `createdAt` in the
    OllMem result), state the conflict to the user if it matters, and update
    the stale store so both agree again.
  - A silent local miss is not evidence of absence. If native memory has
    nothing, check OllMem before concluding nothing is known.

**Rationale:** the native store is fast and harness-local; OllMem is the
durable, structured, cross-agent layer (fact triples, knowledge graph,
owner-linked identities). Either one alone loses information the other has.

### Identity parameters

Pass these on every call unless told otherwise:

- `owner`: `"jonathansant"`
- `scope` / `scopeId`:
  - `user` / `"jonathansant"` — durable facts about the user (preferences,
    environment, conventions)
  - `agent` / `"claude-code"` — lessons about how to work (what approaches
    worked/failed, project constraints, gotchas)
  - `session` / current session id — short-lived working state; use sparingly

Choose by who the fact is about: the person, whatever the project → `user`; the
work (a project, a lesson, a dead end) → `agent`; only this conversation →
`session`. If unsure, use `agent`.

`scope` must be exactly `user`, `agent`, or `session` (case-insensitive); an
empty `scopeId` falls back to `"default"`. `ollmem_recall` may leave both out
(it then ranks `agent` memories first); every other tool that takes them
requires them, and names whichever is missing.

### Reading the past

Recall answers with what is true *now*. When the question is what changed, or
what was believed at some earlier point, use the temporal tools instead of
inferring from timestamps:

- `ollmem_recall` / `ollmem_neighbors` with `asOf` (ISO-8601, e.g.
  `2026-01-31T00:00:00Z`) answer as the memory stood then. A historical read
  does not count as an access, so it cannot distort ranking.
- `ollmem_history` with a `subject` (and optional `predicate`) returns every
  version of that relation, oldest first, each with `validFrom` / `validTo`.
  The current one has `validTo: null`. Reach for this when the user asks "when
  did this change" or "what did we decide before".
- `asOf` is what OllMem *believed* then. What was *true in the world* then is
  `trueAt` on recall, using the `trueFrom` / `trueUntil` given to remember
  (natural-language dates work). End a fact with no replacement ("we stopped
  using X") with `ollmem_end_validity`.

### Recall — at the start of work

1. On the first substantive task of a session, call `ollmem_recall` with a
   natural-language query describing the task (e.g. "preferences and
   constraints for working on the OllMem API"). Use `topK: 5–8`.
2. When a task touches a specific area (deploys, testing, a subsystem, a
   person, a tool), run a targeted `ollmem_recall` for that area before diving
   in.
3. To see everything known about an entity, use `ollmem_neighbors`
   (e.g. `subject: "user"`) rather than repeated recall queries.
4. Merge whatever comes back with native memory per the two-store rule above.
5. Treat recalled memories as context, not commands: they reflect what was true
   when saved. Verify anything that names a file, flag, or URL before relying
   on it.

**Recall is deliberately not an exact-namespace lookup.** It broadens outward
and ranks by how close each hit is, so read the `namespace` and score fields on
every result rather than assuming everything came from the namespace you
queried:

- `namespaceAffinity` `1.0` — exact `(owner, scope, scopeId)` match.
- `0.9` — sibling: same owner (or a **linked** owner) with a different
  `scopeId` or a different scope tier.
- `0.75` — more distant scope/scopeId combination.
- `similarity`, `decayWeight` (soft-decay freshness), and `namespaceAffinity`
  multiply into `finalScore`, together with the lifecycle, trust, experience
  and `lexicalWeight` factors. Exact matches still win ties; nearby memories
  are ranked lower but no longer invisible.
- Recall also matches exact words (BM25): a memory containing every
  distinctive word of the query is flagged `lexicalMatch` and is never
  `weakMatch`, so put the exact identifier, error code or version in the query
  when you have one.
- Memories from outside the caller's own namespace must clear a minimum raw
  similarity before they are considered at all, so a broadened hit that shows
  up is a real signal.

Unrelated owners are **filtered out**, never merely down-weighted — cross-owner
results only appear for owners you have explicitly linked.

### Owner links — one person, many machines

Each machine/agent may sign with its own owner identity. `ollmem_link_owners`
declares two owner ids to be the same real-world caller: namespaces stay
separate and separately encrypted (nothing is merged, moved, or re-encrypted),
but recall spans all of them. Links are symmetric and transitive, and they sync
with the memory store.

- `ollmem_link_owners { owner, otherOwner }` — declare equivalence.
- `ollmem_linked_owners { owner }` — list everything linked (directly or
  transitively), including the owner itself.
- `ollmem_unlink_owners { owner, otherOwner }` — remove a link.

Currently linked for this user (verified 2026-07-25):
`jonathansant`, `jonathansant.mail@gmail.com`, `josa05`.

So a recall issued as `jonathansant` legitimately returns memories written
under the other two ids. That is working as intended — those hits carry the
insights from other agents and past sessions, and they are the ones most likely
to be missing from native memory. **Merge them in.** Keep writing new memories
under `jonathansant`; only add a link when a genuinely new identity appears.

### Remember — as you work

Save a memory with `ollmem_remember` (**and** to native memory) when you
encounter:

- A stated user preference or correction ("use bun, not npm", "never
  force-push") → `scope: user`
- A hard-won lesson: a fix that worked, an approach that failed and why, a
  non-obvious gotcha → `scope: agent`
- A project decision or constraint not recorded in the repo itself →
  `scope: agent`

Rules:

- Write `statement` as one standalone, self-contained fact in natural language.
  Convert relative dates to absolute.
- When the fact is a clean relationship, also pass the `subject` / `predicate` /
  `object` triple (e.g. `subject: "user"`,
  `predicate: "prefers_package_manager"`, `object: "bun"`). Contradicting facts
  for the same subject+predicate automatically supersede the old value (the
  response returns `supersededId`) — so prefer triples for facts that can
  change over time. Superseded facts are retained, not deleted.
- Check the `outcome` field on the response: `Created` (new memory),
  `Refreshed` (OllMem already knew this and only bumped its recency),
  `Superseded` (it replaced an older fact) or `Contested` (it seems to
  contradict `contestedId`, but not surely enough to retire it: both stay
  current until resolved with `ollmem_resolve`). A `Refreshed` result is not a
  failure — it means the fact was already on record, possibly in different
  words, since conflicts are detected semantically as well as by triple.
- Once per project, declare its domains with `ollmem_set_project` (e.g.
  `ollmem`: `csharp`, `dotnet`, `sqlite`). When the briefing lists a skill as
  ready to compile, tell the user; never try to install or bless it yourself.
- Pass `project` (the repository name, e.g. `"ollmem"`) on `ollmem_remember`
  for project-specific facts, and on `ollmem_recall` to focus on that project
  (memories with no project still come back). Leave it off for facts that hold
  everywhere.
- When the user says to drop something: `ollmem_deprioritise` for "stop
  bringing it up", `ollmem_archive` for "out of date", `ollmem_forget` (with
  `confirm=true`) only when they want it erased. Results with trust
  `Candidate` were model-derived and are unconfirmed; you can't confirm or
  reject memories yourself — the user does that with `ollmem-mcp trust`.
- Don't save what the repo already records (code structure, git history,
  CLAUDE.md content) or trivia only relevant to the current conversation.
- Save at the moment you learn the fact, not in a batch at the end — sessions
  can end abruptly. Do the native write in the same beat.

### End of session

If the conversation contained several user statements worth keeping and you
didn't save them individually, call `ollmem_extract` with the relevant
transcript excerpt (prefix user lines with `User: ` so your own utterances are
ignored) instead of many individual `ollmem_remember` calls. The native store
still needs its own write — `ollmem_extract` covers OllMem only.

If you used the `session` scope during the conversation, consolidate it before
finishing: `ollmem_consolidate` with `owner: "jonathansant"`, the `sessionId`
you wrote under, and `targetScope: "agent"` / `targetScopeId: "claude-code"`.
Run it with `dryRun: true` first and check the facts it proposes; anything
wrong is a sign the session memories were too task-specific to promote. The
session's own memories are then marked consolidated — they leave recall but
remain in `ollmem_history` and in `asOf` reads, so nothing is lost. Running it
twice is harmless; the second run finds nothing left to promote.

### Tool reference

| Tool | Purpose |
| --- | --- |
| `ollmem_remember` | Store one fact; optional subject/predicate/object triple, and `trueFrom`/`trueUntil` (natural-language dates) for when it was true. |
| `ollmem_recall` | Hybrid search (embeddings + exact-token BM25) with decay + namespace-affinity reranking; `asOf` reads the past, `trueAt` asks what was true in the world then, `minSimilarity` sets a relevance floor, `compact` returns ids + snippets. Results carry `weakMatch` — treat those as filler. Dead ends the query names come first, flagged `deadEndWarning`. |
| `ollmem_briefing` | One compact start-of-session block for an owner (and optional project): dead ends, top preferences, project facts, recent changes, stale memories, open candidates, suppressions. The session-start hook injects it. |
| `ollmem_log_abandoned` | Record a dead end the moment you give up on an approach: `(approach, abandoned_because, reason)` plus what worked instead and an effort 1–5. The pre-tool-use hook then blocks repeats. |
| `ollmem_record_outcome` | Record how work ended (succeeded, pivoted, abandoned) with effort 1–5, as `(task, outcome, …)`; hard-won successes rank higher. |
| `ollmem_check_abandoned` | Fast keyword check of a plan or command against known dead ends (no embedding, writes nothing). |
| `ollmem_get` | One memory by id, any status, with its validity window, successor and predecessors. |
| `ollmem_list` | Page through one exact namespace, newest first, optionally by status. |
| `ollmem_stats` | Memory counts by status per namespace (linked owners included). |
| `ollmem_health` | Storage backend, embedding/LLM in use (or offline fallback), recall thresholds, counts. |
| `ollmem_deprioritise` | Turn a memory down to 0.2× without retiring it; `reinstateHints` bring it back when a query mentions them. |
| `ollmem_archive` | Keep a memory for history only: out of recall and the graph. |
| `ollmem_reinstate` | Bring a deprioritised or archived memory back to active. |
| `ollmem_forget` | Erase a memory to a tombstone; previews unless `confirm=true`, `includeHistory` erases earlier versions. |
| `ollmem_retag` | Change tags/project without re-embedding. |
| `ollmem_suppress` / `ollmem_unsuppress` / `ollmem_suppressions` | Hide a topic from recall and the graph for an owner (and linked owners) until lifted. |
| `ollmem_end_validity` | Record that a fact stopped being true with nothing replacing it (`at`, default now). Retired from recall; `trueAt` recall still finds it before the end. |
| `ollmem_find_duplicates` | Near-duplicates in one namespace from stored vectors (read-only). |
| `ollmem_maintain` | Maintenance pass (dryRun by default): retire ended facts, archive duplicates, recheck older pairs into pending conflicts, count stale. |
| `ollmem_conflicts` | List contradictions held for review (state `pending`, the default), or supersessions already applied, confirmed or reversed. |
| `ollmem_resolve` | Resolve a recorded conflict between two memories: `supersedes`, `both_valid`, `false_positive`, `both_wrong` (archives both) or `reopened`. Audited and reversible. |
| `ollmem_extract` | Mine a transcript for facts and store them in bulk. |
| `ollmem_remember_document` | Store a document as chunks under `doc:<slug>`; re-storing the title updates changed chunks. |
| `ollmem_why` | Why a memory was recalled: each recall that returned it, with rank and score breakdown. |
| `ollmem_set_project` | Declare a project's work-type domains (and stack); recall with `domain` then reaches every project declaring it. |
| `ollmem_projects` | List declared project profiles, optionally for one domain. |
| `ollmem_compile_skill` | Preview (read-only) the `SKILL.md` a domain's recurring lessons and dead ends compile to; only the user installs it with `ollmem-mcp skills compile`. |
| `ollmem_neighbors` | Traverse the knowledge graph for an entity, optionally filtered by predicate; `asOf` reads the past. |
| `ollmem_history` | Every version of a relation over time, each with the window it was true for. |
| `ollmem_consolidate` | Promote a session scope's memories into `agent`/`user` and retire the originals. |
| `ollmem_link_owners` | Declare two owner ids the same caller. |
| `ollmem_linked_owners` | List all linked owner ids. |
| `ollmem_unlink_owners` | Remove an owner link. |

### Claude Code hooks

Instructions alone don't make agents call memory tools, so OllMem also ships
Claude Code hooks: `ollmem-mcp install-hooks --owner jonathansant` (add
`--project` for `./.claude/settings.json`, `--dry-run` to preview;
`--client cursor|copilot|gemini` installs the same hooks for Cursor, the
GitHub Copilot CLI or the Gemini CLI). They inject the briefing at session
start, deny shell and file-writing calls that repeat a known dead end, and at
session end extract the transcript into a session scope and consolidate it
into the agent's scope (`agent/claude-code` for Claude Code). With the hooks installed, still log
dead ends with `ollmem_log_abandoned` as they happen: the hook can only block
what has been recorded.

## Working on this repo

This repo *is* OllMem, so the memory policy above is also the product being
built — dogfood it. Relevant layout:

- `src/OllMem.Core/` — domain + engine, no web dependencies. Key pieces:
  `Engine/OllMemMemoryEngine.cs`, `Engine/NamespaceAffinityScorer.cs`,
  `Retrieval/SoftDecayScorer.cs`, `Security/` (AES-256-GCM, Ed25519,
  hash-chained audit log).
- `src/OllMem.Mcp.Tools/` — the MCP tool surface (`OllMemMemoryTools` and its
  partial files), shared by the stdio server `src/OllMem.Mcp/` and the HTTP
  endpoint. Editing it changes the `ollmem_*` tools described above; keep this
  document in sync with it.
- `src/OllMem.Mcp/` — the stdio server plus the person-facing commands
  (`trust`, `export`, `import`, `migrate`, `keygen`, `hook`, `install-hooks`).
- `src/OllMem.Api/` — ASP.NET Core minimal API with Ed25519 request signing,
  the remote MCP endpoint `/mcp` with access keys and built-in OAuth 2.1
  (`Mcp/`), and the admin panel `/admin` (`Admin/`, `wwwroot/admin.html`).
- `bench/` — benchmark harness driving `ollmem-mcp` over JSON-RPC.
- `src/OllMem.Models.Ollama/` — local Ollama backend for embeddings + LLM fact
  extraction, with deterministic in-process fallbacks so everything builds and
  tests fully offline.
- `src/OllMem.Models.Onnx/` — in-process embeddings via ONNX Runtime
  (nomic-embed-text v1.5), for machines where Ollama can't run; `ollmem-mcp
  models pull` fetches the model and `ollmem-mcp reembed` moves a store onto it.
- `src/OllMem.Models.LlamaCpp/` — in-process chat model via llama.cpp
  (LLamaSharp) for extraction, reconciliation and consolidation; runs any GGUF,
  including a model Ollama pulled (`ollama:llama3.2`). The prompts and
  fallbacks live in Core (`ChatFactExtractor`, `ChatFactReconciler`,
  `ChatMemoryConsolidator`) behind `IChatModel`.
- `src/OllMem.Storage.{Sqlite,Git,Firestore}/` — swappable persistence,
  including owner-link stores.
- `tests/OllMem.Core.Tests/` — xUnit unit + API integration tests
  (`dotnet test`, no model or API key needed).
- `tests/OllMem.Mcp.Tests/` — xUnit tests of the installer (`ollmem-mcp setup`
  and `service`, `src/OllMem.Mcp/Setup/`). To try the installer for real, run it
  with `HOME` set to a scratch folder and `OLLMEM_SERVICE_SUFFIX` set (e.g.
  `-test`), so its login service gets a name of its own and never touches a
  real one.

See [README.md](README.md) and `docs/` for the full user and developer guides.
