# Using OllMem

Everything you can do with OllMem, with copy-paste examples. Start the server
first (`dotnet run --project src/OllMem.Api`), then set the address used in
the examples below:

```bash
BASE=http://localhost:5021
```

## The three magic words: owner, scope, scopeId

Every request carries these three fields. Together they pick which **notebook**
(namespace) a memory goes into — notebooks are completely separate from each
other:

| Field | What it means | Example |
|-------|---------------|---------|
| `owner` | Whose memory this is (you, your app, your team) | `"demo"` |
| `scope` | What kind of notebook: `user`, `agent` or `session` | `"user"` |
| `scopeId` | Which exact notebook of that kind | `"u1"` |

Think of it like: *demo's* → *user notebook* → *number u1*. Facts about a
person go in a `user` notebook, facts an agent learns about its job go in an
`agent` notebook, and throwaway facts for one conversation go in a `session`
notebook.

## Save a fact yourself (`/v1/remember`)

When you already know exactly what to save:

```bash
curl -s -X POST $BASE/v1/remember -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "statement":"The user prefers dark mode",
  "subject":"user","predicate":"prefers","object":"dark mode"
}'
```

`subject`/`predicate`/`object` are optional. They're the little arrow for the
knowledge graph (`user → prefers → dark mode`) — include them and OllMem can
also *update* this fact later when it changes.

Add `"project":"ollmem"` and `"tags":["ui","settings"]` to label it. Both are
stored lower-cased, at most 20 tags per memory. A recall can then ask for one
project's memories (see [Labels and filters](#labels-and-filters)). Saying the
same thing again with new tags adds them to the existing memory.

## Let OllMem find the facts (`/v1/extract`)

Paste in a raw conversation; OllMem picks out the facts on its own:

```bash
curl -s -X POST $BASE/v1/extract -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "transcript":"User: Hi, I live in Berlin and I work at Acme. I love cycling."
}'
```

Write the person's lines as `User: ...` so OllMem knows whose words to trust.

### Facts that change

Tell it something that contradicts an old fact, and the old one is
automatically marked as outdated (superseded) — not deleted:

```bash
curl -s -X POST $BASE/v1/extract -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "transcript":"User: Actually I moved to Munich."
}'
```

The response includes `supersededId` — the ID of the old "Berlin" fact that
just got retired — and `outcome`, which says which of three things happened:

| `outcome` | Meaning |
|-----------|---------|
| `Created` | A new memory was saved |
| `Refreshed` | OllMem already knew this; it just marked the existing memory as still current |
| `Superseded` | The new fact replaced an older one, which was retired |

OllMem spots a clash two ways. The obvious one is a new value for a
`subject`/`predicate` it already has ("lives in" changing from Berlin to
Munich). The second is by **meaning**: saving the same thing in different
words refreshes the existing memory instead of piling up near-duplicates.
With a local Ollama model running it goes further and can retire a fact that a
new one contradicts even when the wording and the labels are different
("prefers bun" replacing "uses npm"). Without a model, OllMem only ever merges
restatements — it will never quietly drop a fact it isn't sure about.

## Ask questions (`/v1/recall`)

```bash
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "query":"where does the user live","topK":3
}'
```

Each result comes with these scores:

- `similarity` — how close the memory's *meaning* is to your question
- `decayWeight` — how "fresh" the memory is (recent + often-used = higher;
  old, untouched memories sink toward a floor of 0.3 but never disappear)
- `namespaceAffinity` — how close the memory's namespace is to the one you
  asked from (1 = the same namespace, lower for a sibling scope or a linked
  identity — see [One person, several machines](#one-person-several-machines))
- `finalScore` — similarity × freshness × affinity; results are sorted by this
- `weakMatch` — `true` when the result is probably filler rather than an answer:
  its similarity is well below the best result's (under 75% of it by default),
  or under the absolute threshold you configured. Weak matches are still
  returned, but they don't count as a use of the memory, so noise can't earn
  freshness by turning up in searches

`topK` is how many results you want (1–100, default 5). It is a ceiling, not
a promise: add `"minSimilarity": 0.3` to drop anything whose meaning is less
than that close to your question. The floor (like the weak-match test) looks at
`similarity` alone, so an old memory that is genuinely relevant is ranked lower
but never thrown away for being old. See
[Relevance thresholds](configuration.md#relevance-thresholds) to set a default.

### Looking a memory up by id

```bash
curl -s "$BASE/v1/memories/<id>?owner=demo"                        # one memory, any status
curl -s "$BASE/v1/memories?owner=demo&scope=user&scopeId=u1&status=superseded&limit=20"
curl -s "$BASE/v1/stats?owner=demo"                                # counts per namespace
```

`/v1/memories/<id>` returns the memory whatever its status, with `validFrom`,
`validTo`, the memory that replaced it (`supersededBy`) and the ones it replaced
(`replaced`), so a `supersededId` from a remember call can be followed. It only
returns memories of the owner asking (and, without request signing, of the
owners linked to it). `/v1/memories` pages through one exact namespace, newest
first; `status` is `active`, `superseded` or `consolidated`. None of these count
as a use of the memory.

## Looking back in time

Nothing is ever deleted, so OllMem can answer as it would have answered on any
past date. Add `asOf` to a recall and facts saved later become invisible, while
facts retired since count as current again:

```bash
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1",
  "query":"where does the user live","topK":3,
  "asOf":"2026-01-31T00:00:00Z"
}'
```

A look into the past doesn't count as using a memory, so it can't make a
retired fact look freshly relevant. `/v1/neighbors` takes the same `asOf`.

### When did this change? (`/v1/history`)

`/v1/history` gives the whole timeline of one relationship, oldest first:

```bash
curl -s "$BASE/v1/history?owner=demo&scope=user&scopeId=u1&subject=user&predicate=lives%20in"
```

Each entry carries `validFrom`, `validTo` and `current`. The entry still in
force has `validTo: null` and `current: true`; the others show exactly when
they stopped being true. Leave `predicate` out for every relationship of that
subject.

## Wrapping up a session (`/v1/consolidate`)

The `session` scope is for the here and now — what the agent is working on
right this conversation. Left alone it piles up and keeps surfacing in recall
long after it stopped mattering.

Consolidating a session sorts that out: OllMem summarises what the session
learned into durable facts, saves them in an `agent` or `user` scope, and marks
the session's own memories as consolidated so they leave recall while staying
on record.

Always look first with `dryRun`:

```bash
curl -s -X POST $BASE/v1/consolidate -H 'Content-Type: application/json' -d '{
  "owner":"demo","sessionId":"s1",
  "targetScope":"agent","targetScopeId":"claude-code",
  "dryRun":true
}'
```

That returns the `facts` it would promote and changes nothing. Drop `dryRun`
to go ahead. The response then also lists what was `promoted` (each with its
own `outcome`) and the `retiredSessionMemories`.

Two things worth knowing:

- **It's safe to run twice.** The second run finds nothing left to promote.
- **Nothing is lost.** The session memories are still visible through
  `/v1/history` and through `asOf` recall — they just stop competing with
  current facts.

With a local Ollama model running, consolidation merges duplicates and drops
throwaway task state. Without one, every session memory is promoted as-is —
the safe default, since the target scope's own conflict resolution still
merges restatements.

## Labels and filters

Recall takes `project`, `tags` and `strictProject`:

```bash
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code",
  "query":"how do deploys run","project":"weave"
}'
```

- `project` returns that project's memories **plus memories with no project**,
  because those are usually general preferences and lessons that apply
  everywhere. Add `"strictProject":true` to leave the unlabelled ones out.
- `tags` returns memories carrying at least one of the given tags.

Change a memory's labels later without re-embedding it:

```bash
curl -s -X POST $BASE/v1/memories/<id>/labels -H 'Content-Type: application/json' \
  -d '{"owner":"demo","add":["ci"],"remove":["wip"]}'       # or "tags":[...] to replace, "project":"" to clear
```

## When memory is wrong or unwanted

Memory isn't binary. "Forget about X" usually means "stop bringing it up", not
"destroy it", so there are four levels:

| Call | What happens | Undo |
|------|--------------|------|
| `POST /v1/memories/<id>/deprioritise` with a `reason` | Still true and current, but ranks at a fifth of its weight. `reinstateHints` (keywords) bring it back at full weight when a later question mentions one, flagged `reinstateSuggested` | `reinstate` |
| `POST /v1/memories/<id>/archive` | Kept for history, but out of recall and out of the graph | `reinstate` |
| `POST /v1/suppressions` with a `topic` | Every memory mentioning the topic is hidden from recall and the graph, on every machine, until lifted. Nothing is deleted | `DELETE /v1/suppressions?owner=…&topic=…` |
| `POST /v1/memories/<id>/forget` | **Erased.** The text, triple and embedding are cleared and the encrypted payload is deleted. Only a tombstone stays, so a sync from another machine can't bring it back. Without `"confirm":true` this only previews what would go; `"includeHistory":true` also erases the earlier versions it replaced | none |

`reinstate` is refused for a superseded or forgotten memory, for one a person
rejected (see below), and when a newer memory has taken over the same
relationship in the meantime. Archive or forget that one first.

What forgetting can't reach:

- **Git storage keeps history.** The memory leaves the working tree and every
  later commit, but older commits still hold its text until you rewrite the
  repository's history.
- **The audit log never held the text.** Since this release a creation entry
  records a content fingerprint instead of the statement. Entries written by
  older versions still contain their statements, and the hash chain means they
  can't be edited without the log reporting tampering.

## Trust: which memories a person stands behind

Every memory records how it got in (`provenance`) and whether OllMem believes
it (`trust`):

| Provenance | Starts as | Why |
|------------|-----------|-----|
| `Remembered` (you or an agent called remember) | `Accepted` | Someone stated it explicitly |
| `Extracted` (mined from a transcript) | `Candidate` | A model's reading of a conversation |
| `Consolidated` (summarised from a session) | `Candidate`, or `Accepted` when it repeats an accepted session memory word for word | A rephrased summary is the model's conclusion |
| `Unknown` | `Accepted` | Written before provenance existed |

A `Candidate` ranks at 0.9× (about as if it were a little older); it is never
hidden. A `Rejected` memory never comes back in recall or the graph.

**Only a person changes trust.** There is no MCP tool or API endpoint for it, so
an agent can't promote its own conclusions. From a terminal, against the same
store your MCP server uses (same environment variables):

```bash
ollmem-mcp trust list                              # unconfirmed candidates
ollmem-mcp trust confirm <id>                      # type the last 6 characters of the id to confirm
ollmem-mcp trust reject <id> --reason "wrong city" # leaves recall and the graph
ollmem-mcp trust restore <id>                      # undo a rejection
ollmem-mcp trust confirm-all --owner <owner>       # type the count to confirm them all
ollmem-mcp trust list --owner <owner> --rejected
```

Changes refuse to run without an interactive terminal, which is how an agent's
tool call runs. That stops an agent acting on its own; it isn't a security
boundary against an agent you've given a shell that deliberately fakes a
terminal. Your client's permission prompt is what covers that case. If you'd
rather trust the model, set `OllMem:Trust:AcceptDerivedFacts`
(see [configuration](configuration.md#trust-and-lifecycle-weights)).

## Explore the knowledge graph (`/v1/neighbors`)

See everything OllMem currently believes about an entity:

```bash
curl -s "$BASE/v1/neighbors?owner=demo&scope=user&scopeId=u1&subject=user"
```

Returns arrows like `user → lives in → Munich`, `user → works at → Acme`.
Add `&predicate=lives%20in` to filter to one kind of arrow.

## One person, several machines

Recall doesn't stop at an exact `owner/scope/scopeId` match. A fact stored under
a sibling `scopeId`, or under a different scope tier for the same owner, is still
found — it just ranks slightly lower, so an exact match always wins a tie.

Crossing the **owner** boundary is different: owners are separate compartments,
and OllMem never reaches across them on its own. If you use different owner ids
on different machines (say each signs with its own key), tell it they're the
same person:

```
ollmem_link_owners  owner=laptop-key  otherOwner=desktop-key
```

Links are symmetric and transitive — link `laptop ⇄ desktop` and
`desktop ⇄ phone` and all three become one identity, so you only need one link
per new machine. Nothing is merged, moved or re-encrypted: each owner keeps its
own namespaces, and recall simply widens to consider all of them. With git
storage the link travels through your remote, so linking on one machine applies
on the others after they sync.

### Seeing which owners are linked

Three ways, depending on where you are:

| Where | How |
|-------|-----|
| From your assistant | `ollmem_linked_owners` with any owner id — returns the whole identity, following links transitively |
| In the browser | The **linked identities** bar at the top of [`/graph`](#see-the-graph-in-your-browser-graph) |
| From the API | `curl -s "$BASE/v1/graph"` → the `ownerLinks` array (one entry per pair) |
| On disk (git storage) | One file per pair under `<memory repo>/links/`, e.g. `links/laptop-key__desktop-key.json` |

Use `ollmem_unlink_owners` to undo a link.

Linking is deliberately **not** exposed over the HTTP API: a one-sided link
created against a signed API would let one tenant pull another's memories, so it
stays on the local MCP surface where the caller already controls the store.

## See the graph in your browser (`/graph`)

Open <http://localhost:5021/graph> to explore the whole memory graph visually.
**The default view is everything** — every memory across every owner and scope.
Each namespace gets its own colour, and the chips above the canvas show/hide
one namespace at a time. Every entity becomes a draggable node and every memory
a labelled arrow between them. Click a node to see all facts about it, click an
arrow to inspect a single memory, and turn on **auto-refresh** to watch new
memories appear live while an agent is writing them.

### Linked identities

Owners you have linked (see *One person, several machines* above) are shown as
a single **identity** in their own bar, e.g. `A  laptop-key ⇄ desktop-key ⇄
phone-key`. Every namespace belonging to that identity carries the same badge,
and its entities get a matching ring on the canvas — so you can see at a glance
which memories are "the same person from another machine". Clicking an identity
chip shows or hides all of its namespaces at once. An owner that has been linked
but hasn't written anything yet (a machine that synced the link before its first
memory) is listed too, so it never silently disappears.

### Search

The search box matches across subjects, predicates, objects, statements and
namespaces. Terms are ANDed, and an empty search always shows everything:

| Example | Matches |
|---------|---------|
| `dark mode` | anything containing both words |
| `"dark mode"` | the exact phrase |
| `predicate:prefers` | only that relationship |
| `owner:laptop-key scope:agent` | one owner's agent-scope memories |
| `-session` | everything *except* matches for "session" |

Fields: `owner:` `scope:` `scopeId:` `ns:` `subject:` `predicate:` `object:`
`text:`. Non-matches are dimmed rather than removed so you keep the surrounding
context; tick **hide non-matching** if you'd rather they disappear.

### Recall viewpoint

Type an owner (and optionally scope / scope id) into **recall from** to ask
"what would a recall issued here actually reach?". Each namespace chip is
annotated with the weight recall would apply to it — `×1` for the namespace
itself, `×0.9` for a sibling or a linked identity, `×0.75` for a different
scope tier — or marked `unreachable` for owners that aren't linked. This is the
real scoring, computed server-side by the same code recall uses, so it can't
drift from actual behaviour. It only annotates; tick **only reachable** to
actually hide what recall can't see.

The page is served by the API itself and talks to `GET /v1/graph`, which returns
the namespace/node/edge lists plus `ownerLinks` — use it directly if you want to
feed the graph into your own tooling. Without parameters it spans every namespace
(when request signing is on, only the signing key's own namespaces, and only that
key's own links); `owner`/`scope`/`scopeId` narrow it to one namespace, while
`fromOwner`/`fromScope`/`fromScopeId` add the per-namespace `affinity` above:

```bash
curl -s "$BASE/v1/graph"
curl -s "$BASE/v1/graph?owner=demo&scope=user&scopeId=u1"
curl -s "$BASE/v1/graph?fromOwner=laptop-key&fromScope=user&fromScopeId=u1"
```

## Check the logbook (`/v1/audit`)

Every create, read and update is written to a tamper-evident log:

```bash
curl -s "$BASE/v1/audit?owner=demo&scope=user&scopeId=u1"
```

The response's `chainIntact: true` means nobody has edited history — each
entry contains a fingerprint of the previous one, so tampering breaks the
chain visibly.

## All endpoints at a glance

| Method & path | What it does |
|---------------|--------------|
| `GET  /health` | "Are you alive?" check |
| `POST /v1/keypair` | Make a signing keypair (for [request signing](configuration.md#locking-the-door-request-signing)) |
| `POST /v1/remember` | Save one fact you provide |
| `POST /v1/extract` | Read a transcript and save the facts it finds |
| `POST /v1/recall` | Search memories by meaning (add `asOf` to search the past, `minSimilarity` for a relevance floor) |
| `GET  /v1/memories/{id}` | One memory by id, any status, with what it replaced and what replaced it |
| `GET  /v1/memories` | Page through one namespace's memories, newest first, optionally by `status`, `trust`, `project` |
| `POST /v1/memories/{id}/deprioritise` | Turn a memory down in recall (needs `reason`; optional `reinstateHints`) |
| `POST /v1/memories/{id}/archive` | Take a memory out of recall and the graph, keeping it for history |
| `POST /v1/memories/{id}/reinstate` | Bring a deprioritised or archived memory back |
| `POST /v1/memories/{id}/forget` | Erase a memory (preview unless `confirm`; `includeHistory` erases earlier versions too) |
| `POST /v1/memories/{id}/labels` | Change tags (`tags`, or `add`/`remove`) and `project` |
| `GET/POST/DELETE /v1/suppressions` | List, add or lift topic suppressions |
| `GET  /v1/stats` | Memory counts by status for every namespace of an owner |
| `GET  /v1/neighbors` | List an entity's relationships (add `asOf` for the past) |
| `GET  /v1/history` | The full timeline of one relationship |
| `POST /v1/consolidate` | Promote a session's memories into an agent or user scope |
| `GET  /v1/graph` | Dump the graph (+ owner links) — all namespaces, or one via owner/scope/scopeId |
| `GET  /graph` | Interactive graph visualizer in the browser |
| `GET  /v1/audit` | Read + verify the audit log |

## Give your AI assistant a memory (MCP)

OllMem also speaks **MCP** (Model Context Protocol) — the standard plug that
AI tools like Claude Desktop use. Register it once and your assistant gets
these memory tools with zero extra code:

| Tool | What the assistant can do with it |
|------|-----------------------------------|
| `ollmem_remember` | Save one fact (optionally with `project` and `tags`) |
| `ollmem_extract` | Save all facts from a conversation (they start as unconfirmed candidates) |
| `ollmem_recall` | Look up relevant memories (`asOf` looks into the past, `minSimilarity` sets a floor, `project`/`tags` filter, `compact` returns ids and snippets only) |
| `ollmem_get` | Fetch one memory by id, with what it replaced and what replaced it |
| `ollmem_list` | Page through one namespace's memories |
| `ollmem_stats` | Count memories per namespace, by status, with open candidates |
| `ollmem_deprioritise` | Stop a memory surfacing without deleting it |
| `ollmem_archive` | Keep a memory for history only |
| `ollmem_reinstate` | Bring a deprioritised or archived memory back |
| `ollmem_forget` | Erase a memory (previews unless `confirm=true`) |
| `ollmem_retag` | Change a memory's tags or project |
| `ollmem_suppress` / `ollmem_unsuppress` / `ollmem_suppressions` | Hide a whole topic, lift it, list what's hidden |
| `ollmem_health` | Which storage and models are actually in use, and the recall thresholds |
| `ollmem_neighbors` | Browse what it knows about something |
| `ollmem_history` | See how something changed, and when |
| `ollmem_consolidate` | Wrap up a session into durable memory |
| `ollmem_link_owners` | Declare two owner ids to be the same person |
| `ollmem_unlink_owners` | Undo a link |
| `ollmem_linked_owners` | List every owner id linked to one |

There are deliberately no tools for trust: confirming or rejecting a memory is
done by a person with `ollmem-mcp trust` (see [Trust](#trust-which-memories-a-person-stands-behind)).

For Claude Desktop, add this to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "ollmem": {
      "command": "dotnet",
      "args": ["run", "--project", "/abs/path/to/src/OllMem.Mcp"],
      "env": {
        "OLLMEM_SQLITE_PATH": "/abs/path/to/ollmem.db",
        "OLLMEM_MASTER_KEY_BASE64": "<a 32-byte base64 key — keep it!>"
      }
    }
  }
}
```

The two `env` values make memories survive restarts — see
[Configuration](configuration.md) for what they mean and for the git-based
alternative that shares memory across all your machines.

> Note: the MCP server's logs go to *stderr*, because *stdout* is the wire the
> protocol talks on.
