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

To choose, ask who the fact is about:

| The fact is about… | `scope` | `scopeId` | Example |
|--------------------|---------|-----------|---------|
| the person, whatever the project | `user` | the owner id | "prefers bun over npm" |
| the work: a project, a lesson, a dead end | `agent` | the agent's id, e.g. `claude-code` | "the API tests need Docker running" |
| only this conversation | `session` | the session id | "halfway through renaming X" |

Agents are told this by the MCP server, the tool descriptions and the
session-start hook; when unsure they use `agent`. The `ollmem_recall` tool also
works without `scope` and `scopeId`: it searches every scope anyway, and then
ranks `agent` memories first. Tools that write need both, and a call that leaves
a required argument out is told which one and how to choose it.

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
just got retired — and `outcome`, which says which of four things happened:

| `outcome` | Meaning |
|-----------|---------|
| `Created` | A new memory was saved |
| `Refreshed` | OllMem already knew this; it just marked the existing memory as still current |
| `Superseded` | The new fact replaced an older one, which was retired |
| `Contested` | The new fact seems to contradict an older one, but not surely enough to retire it. Both stay current, `contestedId` names the older one, and the pair waits for review (see [Conflicts](#conflicts-reviewing-what-was-replaced)) |

OllMem spots a clash two ways. The obvious one is a new value for a
`subject`/`predicate` it already has ("lives in" changing from Berlin to
Munich). The second is by **meaning**: saving the same thing in different
words refreshes the existing memory instead of piling up near-duplicates.
With a local Ollama model running it goes further and can retire a fact that a
new one contradicts even when the wording and the labels are different
("prefers bun" replacing "uses npm"). The model also says how sure it is: below
`Reconciliation:AutoSupersedeConfidence` (0.8) nothing is retired and the pair
is held for review instead. Without a model, OllMem only ever merges
restatements — it will never quietly drop a fact it isn't sure about.

### Conflicts: reviewing what was replaced

Every replacement is recorded on the memory it retired, with how sure OllMem
was (1 for a new value of the same `subject`/`predicate`), so a wrong one can
be undone. Unsure ones wait as **pending** with both memories still current:

```bash
curl -s "$BASE/v1/conflicts?owner=demo"                 # pending (the default)
curl -s "$BASE/v1/conflicts?owner=demo&state=applied"   # replacements already made
```

Resolve a pair, ids in either order:

```bash
curl -s -X POST $BASE/v1/conflicts/resolve -H 'Content-Type: application/json' -d '{
  "owner":"demo","idA":"<older id>","idB":"<newer id>","outcome":"both_valid","reason":"both true"
}'
```

| `outcome` | What happens |
|-----------|--------------|
| `supersedes` | The newer one replaces the older, retiring it if it is still current |
| `both_valid` | Both are true: a retired older one becomes current again |
| `false_positive` | They aren't about the same thing: the same as `both_valid`, recorded differently |
| `both_wrong` | Neither is true: both are archived (reversible with `reinstate`) |
| `reopened` | Undo any replacement and put the pair back as pending |

Undoing a replacement is refused while the newer memory holds the same
`subject`/`predicate` as the older one, since that would leave two current
answers to one question; resolve that pair as `both_wrong`, or archive the
newer one first. Each memory holds one record, so if a third fact contradicts
a memory that is already pending, it takes the older pair's place in the queue.
The audit log keeps every one. Every resolution is in the audit log too, and a
sync between machines keeps a later reversal rather than retiring the memory
again. The briefing lists pending pairs, agents use `ollmem_conflicts` and
`ollmem_resolve`, and the admin panel has a Conflicts tab.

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
- `lexicalScore` / `lexicalWeight` — how well the memory's words match your
  question's exact words (BM25, 0–1), and the lift that gives it (up to 1.5×).
  Left out when the memory shares no distinctive word with the question
- `lexicalMatch` — `true` when the memory contains every distinctive word of
  your question: a real match even if its meaning scored low
- `finalScore` — similarity × freshness × affinity × the other weights below;
  results are sorted by this
- `weakMatch` — `true` when the result is probably filler rather than an answer:
  its similarity is well below the best result's (under 75% of it by default),
  or under the absolute threshold you configured. A `lexicalMatch` is never
  weak. Weak matches are still returned, but they don't count as a use of the
  memory, so noise can't earn freshness by turning up in searches

**Exact words count too.** Embeddings capture meaning but blur exact tokens:
an error code like `CS0246`, a library like `onnxruntime`, a version like
`1.17.3`. So recall also runs a word match (BM25) over the same memories. A
memory that contains a *distinctive* word of your question (one that at most a
fifth of your memories contain) joins the results even when its meaning ranks
it low, and is lifted by up to 1.5×. Words nearly every memory contains, like
"user", don't count. Dotted, hyphenated and camelCase names match whole and by
their parts, so `SqliteHybridStore.cs` matches "hybrid store". The word match
reads the memories recall already loads, so nothing extra is stored.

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

### When was it true? (`trueFrom`, `trueUntil`, `trueAt`)

`asOf` asks what OllMem *believed* on a date. A different question is what was
*true in the world* on a date, which OllMem may only have learned later. Tell
it when a fact became true, and if it has, when it stopped. Dates can be
ISO-8601 or how people write them: `2024`, `2024-03`, `March 2024`,
`15 March 2024`, `yesterday`, `3 weeks ago`, `last month`, `next year`.

```bash
curl -s -X POST $BASE/v1/remember -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1","statement":"User lives in Porto",
  "subject":"user","predicate":"lives in","object":"Porto","trueFrom":"March 2024"
}'
```

Then `trueAt` on a recall returns only facts true at that moment, **including
ones replaced since**: a fact was still true before something replaced it.

```bash
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"user","scopeId":"u1","query":"where does the user live","trueAt":"2022"
}'
```

- A replaced fact is true until its replacement's `trueFrom`, or, when that
  isn't known, until OllMem learned of the change.
- A fact with no `trueFrom` counts as true for as long as anyone knows.
- A `trueUntil` already in the past stores a **historical fact** ("lived in
  Lisbon until 2021"). It is stored retired, so it never replaces the current
  answer, and only a `trueAt` recall finds it.
- `trueAt` and `asOf` are separate questions and can't be combined in one call.

When something simply stops being true with nothing replacing it ("we stopped
using Traefik"), end it:

```bash
curl -s -X POST $BASE/v1/memories/<id>/end -H 'Content-Type: application/json' -d '{
  "owner":"demo","at":"last month","reason":"moved to a cloud load balancer"
}'
```

It leaves recall and the graph but stays in history, and a `trueAt` before the
end still finds it. An end in the future is kept, and maintenance retires the
fact once that date passes. To give a fact a new value, remember the new value
instead. An ended fact can't be reinstated, so if it turns out to be true after
all, remember it again.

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
- `domain` returns memories of every project whose profile declares that
  domain, and memories tagged with it (plus, unless `strictProject`, those with
  no project). See [Projects and domains](#projects-and-domains).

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

## Dead ends and outcomes (the graveyard)

The most expensive thing an agent can do is retry something that already
failed. OllMem keeps a graveyard of abandoned approaches and a record of how
work ended:

```bash
# "We tried X, it failed because Y, Z worked instead"
curl -s -X POST $BASE/v1/abandoned -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code",
  "approach":"onnxruntime on alpine","reason":"SIGILL on musl",
  "insteadUse":"debian-slim base image","effort":4,"project":"ollmem"}'

# How a piece of work ended: succeeded, pivoted or abandoned, with effort 1-5
curl -s -X POST $BASE/v1/outcomes -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code",
  "task":"migrate to .NET 10","outcome":"succeeded","effort":5,"lesson":"bump global.json first"}'

# Is this plan a known dead end? (a POST so the text stays out of URLs)
curl -s -X POST $BASE/v1/abandoned/check -H 'Content-Type: application/json' \
  -d '{"owner":"demo","text":"FROM alpine, pip install onnxruntime","project":"ollmem"}'
```

Both are ordinary memories with a real triple, so history, supersession,
labels, sync and forget all apply:

- A dead end is `(approach, abandoned_because, reason)`. A new reason
  supersedes the old one.
- An outcome is `(task, outcome, succeeded|pivoted|abandoned)`: one current
  outcome per task, so a task that was abandoned and later succeeded stops
  being a dead end. An abandoned outcome needs a `summary` saying why.
- Recording the same dead end or outcome again within 10 minutes counts as
  the same occurrence (a retried call): it refreshes the record and can add
  the effort, lesson or what worked instead. Recorded again later, it
  happened again: the new record supersedes the old one, which keeps its own
  lesson in history, and the skill compiler counts both. The briefing doesn't
  list a repeat under recent changes, since nothing changed.
- Matching is a **keyword pass**, not an embedding search, so it takes
  milliseconds. The approach's distinctive words (three letters or more,
  common words dropped) must be at least half present in the text to match;
  all of them, for an approach of two or more words, is a **strong** match.
  Name approaches by their distinctive words: "onnxruntime on alpine", not
  "the runtime thing".
- **Recall lists matching dead ends first**, flagged `deadEndWarning`. They
  count toward `topK` (at most three, see
  [configuration](configuration.md#trust-and-lifecycle-weights)). A historical
  (`asOf`) recall carries no warnings.
- **Experience changes ranking.** A recorded success is lifted by up to 1.3×
  at effort 5 (`experienceWeight`), a pivot by half as much; effort 1 or none
  is 1.0. Dead ends are never amplified: they surface through the warnings.
- Dead ends follow the project filter: a project-scoped check or recall sees
  that project's dead ends plus those with no project.
- Archiving, forgetting or rejecting a dead end lifts it, as for any memory.

## The briefing (`/v1/briefing`)

Everything worth knowing at the start of a session, in one call:

```bash
curl -s "$BASE/v1/briefing?owner=demo&project=ollmem"
```

It returns the relevant dead ends, the user's top preferences, the project's
current facts (without a project: agent lessons that belong to no project),
what changed in the last 7 days, memories unused for 90+ days, candidates
awaiting confirmation, suppressed topics and the domains whose lessons are ready
to [compile into a skill](#skills-compiled-from-memory). `text` holds the same as one
compact block of a few hundred tokens, the form the Claude Code session-start
hook injects. Session memories, rejected memories and suppressed topics stay
out, and reading the briefing does not count as using a memory.

## Projects and domains

A project can declare the kinds of work it involves (its *domains*, such as
`rust`, `docker` or `python`) and its stack. Recall filtered by a domain then
reaches every project that declares it, so a lesson learned in one Docker
project turns up in the next:

```bash
curl -s -X PUT $BASE/v1/projects/inference -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code",
  "domains":["docker","py"],"stack":"Python 3.13, FastAPI"
}'
curl -s "$BASE/v1/projects?owner=demo&domain=docker"
curl -s -X POST $BASE/v1/recall -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code","query":"image size","domain":"docker"
}'
```

Domains are lower-cased and common short forms are resolved: `py` is
`python`, `k8s` is `kubernetes`, `ts` is `typescript`, `C#` is `csharp` and
`.NET` is `dotnet`. A profile is stored as two ordinary memories, the triples
`(project:inference, works_in_domains, "docker, python")` and
`(project:inference, uses_stack, ...)`. That means every storage backend, sync,
export and history keeps them, and declaring the project again replaces the old
profile. A memory doesn't need a profile to belong to a domain: tagging it with
the domain name also counts.

## Skills compiled from memory

Lessons and dead ends that keep coming up in a domain can become a Claude Code
**skill**, a `SKILL.md` an agent loads when it works in that domain. Every rule
in the skill cites the memories behind it.

- **What counts:** only memories a person stands behind, meaning accepted,
  active and durable ones (not session memories, candidates, deprioritised
  memories or suppressed topics). They must belong to a project that declares
  the domain, or carry the domain as a tag. Dead ends become **Avoid** rules.
  The lessons of work that succeeded or pivoted, and memories tagged `lesson`,
  become **Prefer** rules.
- **Recurrence:** a rule needs at least two recordings. Those can be memories
  that say the same thing (similar stored embeddings or mostly the same words,
  so paraphrases count), or the same dead end or outcome recorded again
  later (more than 10 minutes after the last time). One memory a
  person **blesses** becomes a rule on its own.
- **Only a person installs it.** Agents can preview a skill
  (`ollmem_compile_skill`, `GET /v1/skills/<domain>?owner=...`), and the
  briefing tells them when one is ready. Writing the file and blessing are
  terminal commands that need you to type a confirmation, like `trust`:

```bash
ollmem-mcp skills list --owner <owner>            # each declared domain and how many rules it would hold
ollmem-mcp skills preview docker --owner <owner>  # the SKILL.md, written nowhere
ollmem-mcp skills diff docker --owner <owner>     # what would change in the installed skill
ollmem-mcp skills compile docker --owner <owner>  # shows the diff; type the domain to write it
ollmem-mcp skills bless <id>                      # type the last 6 characters of the id
ollmem-mcp skills unbless <id>
```

The skill is written to `~/.claude/skills/ollmem-<domain>/SKILL.md`; pass
`--dir` to write it somewhere else, and `--min-support <n>` to change how many
recordings a rule needs. Compiling is deterministic, so recompiling unchanged
memories changes nothing. `compile` refuses to overwrite a `SKILL.md` that
OllMem didn't generate. It warns before replacing one that was edited by hand,
which it can tell from a digest in the generated file. A bless is the reserved
tag `skill:blessed`: no API call or MCP tool can set or remove it, and a retag
keeps it.

## Agent hooks

Agents often don't call memory tools even when told to. Hooks make it happen
without asking. OllMem has them for **Claude Code, Cursor, the GitHub Copilot
CLI and the Gemini CLI**. `./install.sh` offers them for each of those agents
it finds (`--hooks-owner <owner>` sets the owner, `--hooks-clients
claude,cursor` limits the agents, `--no-hooks` skips them all), `./update.sh`
refreshes installed hooks to the rebuilt launcher and offers them to agents
found without them (`--hooks` adds them non-interactively), and
`./install.sh --uninstall` takes them out again, except hooks that run another
OllMem installation. On Windows, use `.\install.ps1` and
`.\install.ps1 --update` with the same flags. By hand:

```bash
ollmem-mcp install-hooks --owner <owner>                    # Claude Code: ~/.claude/settings.json
ollmem-mcp install-hooks --client cursor  --owner <owner>   # ~/.cursor/hooks.json
ollmem-mcp install-hooks --client copilot --owner <owner>   # ~/.copilot/hooks/ollmem.json
ollmem-mcp install-hooks --client gemini  --owner <owner>   # ~/.gemini/settings.json
ollmem-mcp install-hooks --client cursor --owner <owner> --project  # the project's file instead
ollmem-mcp install-hooks --owner <owner> --dry-run          # print the result, write nothing
ollmem-mcp install-hooks --client copilot --remove          # take OllMem's hooks out again
```

With `--project` the files are `./.claude/settings.json`,
`./.cursor/hooks.json`, `./.github/hooks/ollmem.json` and
`./.gemini/settings.json`.

| Hook | What it does |
|------|--------------|
| session start → `ollmem-mcp hook session-start` | Injects the briefing (and the owner, project, scopes and scopeIds to use) into the session's context |
| before a shell or file-writing tool call → `ollmem-mcp hook pre-tool-use` | A strong match against a dead end **denies** the call and tells the agent what failed and what worked instead. In Claude Code a weaker match adds a warning to the context and leaves the decision alone; the other agents have no field for that, so a weak match stays quiet there. It never approves a call, so your permission prompts still apply |
| session end → `ollmem-mcp hook session-end` | Reads what you said in the session transcript, extracts facts into a session scope named after the session id, then consolidates them into the agent's scope |

Each agent's events, tools and files:

| Agent | Events | Tools checked | Transcript | Consolidates into |
|-------|--------|---------------|------------|-------------------|
| Claude Code | `SessionStart`, `PreToolUse`, `SessionEnd` | `Bash`, `PowerShell`, `Edit`, `Write`, `MultiEdit` | `transcript_path` (JSONL) | `agent/claude-code` |
| Cursor | `sessionStart`, `preToolUse`, `sessionEnd` | `Shell`, `Write` (and `Edit`, `MultiEdit`, `StrReplace` if it sends them) | `transcript_path` (JSONL) | `agent/cursor` |
| GitHub Copilot CLI | `sessionStart`, `preToolUse`, `sessionEnd` | `bash`, `powershell`, `edit`, `create`, `str_replace`, `apply_patch` | `~/.copilot/session-state/<session>/events.jsonl` | `agent/copilot-cli` |
| Gemini CLI | `SessionStart`, `BeforeTool`, `SessionEnd` | `run_shell_command`, `write_file`, `replace` | `transcript_path` (best effort: the format isn't documented) | `agent/gemini-cli` |

Details:

- The hooks use the same store and environment variables as the MCP server.
  `install-hooks` points them at `$OLLMEM_LAUNCHER` (the installer's
  `ollmem-mcp` launcher sets it), else `ollmem-mcp` on your `PATH`, or
  `--command <path>`. `--agent-id <id>` on a hook command changes the agent
  scope session-start names and session-end consolidates into.
- The project is the git repository name of the session's working directory
  (a worktree counts as its main repository); `--project <name>` on a hook
  command overrides it. Outside a repository there is none.
- For an edit only the new text is checked (never `old_string` / `old_str`,
  nor a patch's removed lines), so removing code that uses a dead approach is
  never blocked. A single-word approach (e.g. "traefik") only ever warns; it
  is too broad to block on.
- Every hook **fails open**: bad input, a missing store or any error leaves
  the agent's own decision alone and exits 0, with a note on stderr. For
  Cursor that means answering `{}`, since Cursor blocks a permission hook that
  prints nothing; for Copilot the pre-tool-use command ends in `|| true`
  (`; exit 0` in the `powershell` command it gets on Windows), since Copilot
  denies the call when that hook exits non-zero. session-start
  and pre-tool-use use no model and, on git storage, no network; pre-tool-use
  typically answers in about 100 ms once the process is up.
- **Cursor also runs Claude Code's hooks** from `~/.claude/settings.json`
  (Settings → Agents → Third-Party Imports, on by default). The Claude Code
  hook notices when Cursor is the one running it: it answers in Cursor's
  format, or, when OllMem's own Cursor hooks are installed too, it does
  nothing, so nothing runs twice.
- Cursor documents `sessionStart`'s `additional_context` but also calls that
  hook fire-and-forget, and some users report the context never reaching the
  model. If Cursor sessions don't show the briefing, that is why;
  pre-tool-use and session-end don't depend on it.
- The Gemini CLI doesn't wait for `SessionEnd` hooks, so extraction there is
  best effort. Gemini CLI was succeeded by Antigravity CLI in June 2026;
  whether Antigravity reads `~/.gemini/settings.json` hooks is untested.
- session-end gets a 60-second timeout (Claude Code's default for SessionEnd is
  1.5 seconds). Only your own messages are read, the last 16,000 characters,
  since the extractor mines facts the user states. Extracted facts are
  candidates until you confirm them.
- `install-hooks` keeps everything else in the file, writes a timestamped
  `….ollmem-backup-…` copy beside it before any change, and a second run
  changes nothing. It rewrites the file as two-space-indented JSON (any
  comments are dropped). `--remove` deletes only OllMem's handlers, then any
  group or event they leave empty; a Cursor or Copilot hook file left with
  nothing else in it is deleted.
- The installer records the owner as `OLLMEM_OWNER` in `ollmem.env`, which is
  how `./update.sh` knows it. With in-memory persistence the scripts don't
  offer hooks: each hook is its own process, so nothing would carry over.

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

**Only a person changes trust.** There is no MCP tool and no `/v1` endpoint
for it, so an agent can't promote its own conclusions. A person does it in the
[admin panel](#the-admin-panel-admin) (the Candidates tab, or Confirm and
Reject on any memory), or from a terminal, against the same store your MCP
server uses (same environment variables):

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

*Served by the HTTP API. If you installed only the MCP server, [add the
API](getting-started.md#adding-or-removing-the-http-api) first.*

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

## Documents (`/v1/documents`)

A README, a design doc or meeting notes can be stored whole. OllMem cuts it
into chunks and stores each as a memory that recall finds on its own; the
document's header and all its chunks share the graph subject `doc:<slug of
title>` and the tag `document`:

```bash
curl -s -X POST $BASE/v1/documents -H 'Content-Type: application/json' -d '{
  "owner":"demo","scope":"agent","scopeId":"claude-code",
  "title":"Install guide","text":"# Install\n\nRun ./install.sh ...","strategy":"markdown"}'

curl -s "$BASE/v1/neighbors?owner=demo&scope=agent&scopeId=claude-code&subject=doc:install-guide"
```

Strategies: `paragraph` (the default: paragraphs packed up to `maxChunkChars`,
1200 unless you say otherwise), `sentence`, `markdown` (a chunk never spans two
headings and starts with its heading path, e.g. `Install > macOS`) and `fixed`
(overlapping windows, for text with no structure). Store the same title again
and OllMem keeps the chunks that didn't change, replaces the ones that did and
retires any past the new end, so history shows what the document said before.
Pass `"extract": true` to also pull standalone facts out of each chunk (they
arrive as unconfirmed candidates).

## Why was this mentioned? (`/v1/memories/{id}/why`)

Every recall records, for each memory it returns, its rank and every factor of
its score: similarity, decay, namespace affinity, lifecycle, trust, experience
and the exact-word (lexical) boost. Ask for them later:

```bash
curl -s -X POST $BASE/v1/memories/<id>/why -H 'Content-Type: application/json' \
  -d '{"owner":"demo","query":"where does the user live"}'
```

With `query`, you get only the recalls of that question; without it, the most
recent recalls of any question. The log keeps a digest of each query, never its
text, so it can match a question you ask again but can't tell anyone what was
asked. Recalls from before these traces existed are counted but have no
breakdown.

## Backups and moving between machines (export, import, migrate)

A **bundle** is a signed JSON file holding memories (history and erasures
included), owner links and suppressions. On the machine with the store:

```bash
ollmem-mcp keygen > ~/.ollmem/bundle-key.json        # once: a key to sign bundles with
ollmem-mcp export --owner demo --out demo.json --key-file ~/.ollmem/bundle-key.json
ollmem-mcp import demo.json --dry-run --expect-key <publicKeyHex from bundle-key.json>
ollmem-mcp import demo.json --expect-key <publicKeyHex>
ollmem-mcp migrate --from sqlite:$HOME/.ollmem/ollmem.db --to git:$HOME/ollmem-memory
```

The commands use the same `OLLMEM_*` environment as the MCP server, so they
open the same store. Without `--owner`, export takes the whole store; with it,
the owners linked to that one come too unless you pass `--no-linked`. Import
merges by memory id:

- a memory **forgotten** here never comes back, whatever the bundle says, and a
  memory forgotten where the bundle came from is erased here too;
- **trust is never raised**: a memory you haven't confirmed here stays a
  candidate even if it was confirmed elsewhere (`--as-candidates` brings every
  new memory in unconfirmed);
- for a memory both sides have, the **later edit** of its status, labels and
  lesson wins, and the larger access count is kept;
- payloads are encrypted again under this store's master key, and memories
  embedded with a different model (a different dimension) are embedded again
  (`--reembed` forces it when the dimensions happen to match).

To move a store onto a new embedding model **in place**, without a bundle, use
`ollmem-mcp reembed [--all] [--dry-run]` (see
[Configuration → In-process embeddings](configuration.md#in-process-embeddings-no-ollama-needed)).

Every bundle is signed. Without `--key-file` the signature only proves the file
wasn't changed; with your own key and `--expect-key` on import, it also proves
the file is yours. A bundle holds memory text in plaintext, like the store's
own rows, so keep it as private as the store.

`migrate` is export and import in one step, between two stores opened in the
same process (`sqlite:PATH`, `git:PATH` or `firestore:PROJECT[/DATABASE]`). A
git target is written as a local clone; push it yourself once it looks right.
The same operations are on the API (`GET /v1/export`, `POST /v1/import`) and in
the [admin panel](#the-admin-panel-admin).

## Maintenance: duplicates, ended facts, older pairs

Over time a store picks up near-duplicates (often written before OllMem
reconciled by meaning) and pairs nobody ever checked against each other. A
maintenance pass tidies that up, and every change it makes is reversible:

1. **Ended facts**: a fact whose `trueUntil` has passed is retired.
2. **Duplicates**: memories about the same subject whose stored vectors are at
   least `0.92` alike are merged. The one kept is the accepted one, then the
   active one, then the most used, then the oldest. It takes over the others'
   use counts and labels, and they are **archived** with the reason
   "duplicate of …", so `reinstate` brings any of them back. Dead ends and
   outcomes, document chunks, project profiles and two different explicit
   relations are never merged.
3. **Older pairs**: the reconciler rechecks pairs written before it, or synced
   in from another machine. A contradiction it finds is held as a **pending
   conflict** (see [Conflicts](#conflicts-reviewing-what-was-replaced)), however
   confident: nothing is retired because a pass said so. The pass records in
   the audit log how far it got, so the next one only looks at newer memories.
   Each pass makes at most 200 reconciler calls.
4. **Stale facts**: current memories unused for 90 days are counted, never
   changed. The briefing lists them.

The API runs a pass over the whole store a day (see
[configuration](configuration.md#background-maintenance)). To run one yourself,
or to preview it:

```bash
curl -s -X POST $BASE/v1/maintenance -H 'Content-Type: application/json' -d '{"owner":"demo","dryRun":true}'
curl -s "$BASE/v1/duplicates?owner=demo&scope=user&scopeId=u1&threshold=0.92"   # one namespace, read-only
```

Duplicates are found from the stored vectors, so nothing is re-embedded. On a
real store embedded with nomic-embed-text, the closest pairs below 0.92 (around
0.83 to 0.86) were different facts on the same topic, so lowering the threshold
is riskier than it looks.

## The admin panel (`/admin`)

*Served by the HTTP API. If you installed only the MCP server, [add the
API](getting-started.md#adding-or-removing-the-http-api) first.*

Open <http://localhost:5021/admin> to browse and search every owner's
memories without counting as recall, open one to see its history, why it was
recalled and its audit trail, and act on it: deprioritise, archive, reinstate,
forget (with a preview of what goes), and the decisions only a person may make,
confirming or rejecting a candidate. Other tabs list candidates awaiting
confirmation, conflicts to review (with a button per resolution), owners and their links, topic suppressions, the audit log with a
check of its hash chain, and export and import.

With no admin key configured the panel answers only requests from the same
machine. To reach it from elsewhere (a container, Cloud Run), set
`OllMem:Admin:KeySha256`; the panel then asks for the key once per browser tab.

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
| `POST /v1/memories/{id}/end` | A fact stopped being true (`at`, default now; `reason`) |
| `GET  /v1/duplicates` | Near-duplicates in one namespace, from stored vectors (`threshold`, default 0.92) |
| `POST /v1/maintenance` | Run (or with `dryRun`, preview) a maintenance pass for an owner |
| `GET  /v1/conflicts` | Recorded conflicts of an owner (`state`: pending by default, or applied, confirmed, both_valid, both_wrong, false_positive, all) |
| `POST /v1/conflicts/resolve` | Resolve one: `idA`, `idB`, `outcome`, optional `reason` |
| `GET  /v1/stats` | Memory counts by status for every namespace of an owner |
| `GET  /v1/neighbors` | List an entity's relationships (add `asOf` for the past) |
| `GET  /v1/history` | The full timeline of one relationship |
| `POST /v1/consolidate` | Promote a session's memories into an agent or user scope |
| `POST /v1/abandoned` | Record a dead end (`approach`, `reason`, optional `insteadUse`, `effort`) |
| `POST /v1/outcomes` | Record how work ended (`task`, `outcome`, optional `effort`, `summary`, `lesson`) |
| `POST /v1/abandoned/check` | Check text against the known dead ends (keyword match) |
| `GET  /v1/briefing` | The start-of-session briefing for an owner, optionally a `project` |
| `PUT  /v1/projects/{name}` | Declare a project's `domains` (and optional `stack`) |
| `GET  /v1/projects` | The declared project profiles of an owner, optionally only one `domain`'s |
| `GET  /v1/skills/{domain}` | Preview the skill a domain compiles to (read-only; `minSupport` optional) |
| `GET  /v1/graph` | Dump the graph (+ owner links) — all namespaces, or one via owner/scope/scopeId |
| `GET  /graph` | Interactive graph visualizer in the browser |
| `GET  /v1/audit` | Read + verify the audit log |
| `POST /v1/documents` | Store a document as chunks under `doc:<slug>` |
| `POST /v1/memories/{id}/why` | The recalls that returned a memory, with their score breakdown |
| `GET  /v1/export` | Download a signed bundle (an owner's, or the whole store) |
| `POST /v1/import` | Merge a bundle (`dryRun`, `asCandidates`, `reembed`, `expectKey`) |
| `POST /mcp` | The MCP tools over streamable HTTP (see [remote MCP](#use-it-from-anywhere-remote-mcp)) |
| `GET  /admin` | The admin panel |

## Give your AI assistant a memory (MCP)

OllMem also speaks **MCP** (Model Context Protocol) — the standard plug that
AI tools like Claude Desktop use. Register it once and your assistant gets
these memory tools with zero extra code. `./install.sh` registers it for you
with Claude Desktop, Claude Code, Cursor, VS Code, the GitHub Copilot CLI, the
Gemini CLI and Codex; the same tools are also served over HTTP at `/mcp` (see
[Use it from anywhere](#use-it-from-anywhere-remote-mcp)).

| Tool | What the assistant can do with it |
|------|-----------------------------------|
| `ollmem_remember` | Save one fact (optionally with `project` and `tags`) |
| `ollmem_extract` | Save all facts from a conversation (they start as unconfirmed candidates) |
| `ollmem_recall` | Look up relevant memories (`asOf` looks into the past, `trueAt` asks what was true then, `minSimilarity` sets a floor, `project`/`tags`/`domain` filter, `compact` returns ids and snippets only); matching dead ends come first |
| `ollmem_briefing` | Everything worth knowing at the start of a session, in one compact block |
| `ollmem_log_abandoned` | Record an approach that failed, why, and what worked instead |
| `ollmem_record_outcome` | Record how a piece of work ended, with an effort score |
| `ollmem_check_abandoned` | Check a plan or command against known dead ends |
| `ollmem_get` | Fetch one memory by id, with what it replaced and what replaced it |
| `ollmem_list` | Page through one namespace's memories |
| `ollmem_stats` | Count memories per namespace, by status, with open candidates |
| `ollmem_deprioritise` | Stop a memory surfacing without deleting it |
| `ollmem_archive` | Keep a memory for history only |
| `ollmem_reinstate` | Bring a deprioritised or archived memory back |
| `ollmem_forget` | Erase a memory (previews unless `confirm=true`) |
| `ollmem_retag` | Change a memory's tags or project |
| `ollmem_suppress` / `ollmem_unsuppress` / `ollmem_suppressions` | Hide a whole topic, lift it, list what's hidden |
| `ollmem_end_validity` | Record that a fact stopped being true, with nothing replacing it |
| `ollmem_find_duplicates` | List near-duplicates in one namespace (read-only) |
| `ollmem_maintain` | Run or preview a maintenance pass: ended facts, duplicates, older pairs, stale count |
| `ollmem_conflicts` | List contradictions held for review (or replacements already made) |
| `ollmem_resolve` | Resolve one: supersedes, both_valid, false_positive, both_wrong or reopened |
| `ollmem_health` | Which storage and models are actually in use, and the recall thresholds |
| `ollmem_neighbors` | Browse what it knows about something |
| `ollmem_history` | See how something changed, and when |
| `ollmem_consolidate` | Wrap up a session into durable memory |
| `ollmem_link_owners` | Declare two owner ids to be the same person |
| `ollmem_unlink_owners` | Undo a link |
| `ollmem_linked_owners` | List every owner id linked to one |
| `ollmem_remember_document` | Store a document as linked chunks |
| `ollmem_why` | Why a memory was recalled, with its score breakdown |
| `ollmem_set_project` | Declare a project's domains and stack |
| `ollmem_projects` | List the declared project profiles, optionally for one domain |
| `ollmem_compile_skill` | Preview the skill a domain's recurring lessons compile to (writes nothing) |

There are deliberately no tools for trust, for installing a skill or for
blessing a memory: a person does those with `ollmem-mcp trust` and
`ollmem-mcp skills` (see [Trust](#trust-which-memories-a-person-stands-behind)
and [Skills](#skills-compiled-from-memory)).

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

## Use it from anywhere (remote MCP)

The HTTP server also serves every `ollmem_*` tool at `/mcp` (the MCP
streamable HTTP transport), so a client on another machine, or claude.ai,
can use the same memory.

On your own machine with no access keys configured, `/mcp` is as open as the
rest of the API: fine on localhost, not on a network. For anything reachable
by others, configure **access keys**. Each names the owners its holder may act
as; the first is the default:

```bash
KEY=$(openssl rand -hex 32)                          # give this to the client
printf %s "$KEY" | shasum -a 256                     # put this in the config
```

```json
"OllMem": {
  "Mcp": {
    "AccessKeys": [
      { "Name": "laptop", "KeySha256": "<sha256 hex>", "Owners": ["jonathansant", "josa05"] }
    ],
    "PublicBaseUrl": "https://ollmem-xyz.a.run.app"
  }
}
```

A client then sends `Authorization: Bearer <key>`. With a key, a tool call's
`owner` may be left blank (it becomes the key's first owner), and an owner the
key doesn't name is refused, as is linking to one. Owner links you made
elsewhere still widen recall, as they do on the API.

```bash
claude mcp add --transport http ollmem https://ollmem-xyz.a.run.app/mcp \
  --header "Authorization: Bearer $KEY"
```

**claude.ai** (and other clients that sign in through OAuth) use the built-in
OAuth 2.1 server instead: add a custom connector with the URL
`https://<your server>/mcp`, and when it opens the OllMem sign-in page, paste
an access key. The connection acts as that key's owners and stops working when
the key is removed from the configuration. Only redirect addresses on the list
in `OllMem:Mcp:OAuth:AllowedRedirectUris` (claude.ai and claude.com by
default) and `http://localhost` ones may sign in. Tokens are signed with a key
derived from the master key, so they survive restarts; set
`OllMem:Mcp:PublicBaseUrl` when the server sits behind a proxy that rewrites
the host.

If `RequireSignature` is on and no access keys are configured, `/mcp` refuses
every call. That is how `./install.sh --deploy-firebase` leaves a Cloud Run
deployment: add a key to open it, without redeploying:

```bash
gcloud run services update ollmem --region <region> --update-env-vars \
  "OllMem__Mcp__AccessKeys__0__Name=laptop,OllMem__Mcp__AccessKeys__0__KeySha256=<sha256 hex>,OllMem__Mcp__AccessKeys__0__Owners__0=<owner>,OllMem__Mcp__PublicBaseUrl=https://<service url>"
```

(Use the service name and region the installer printed. Its `/admin` panel
likewise answers nothing until `OllMem__Admin__KeySha256` is set.)

What a connected assistant can do is exactly the [tool list above](#give-your-ai-assistant-a-memory-mcp):
there is still no way for it to confirm or reject memories.

### Running it in a container

`docker-compose.yml` runs the HTTP server (API, `/mcp`, `/admin`) with SQLite
on a named volume. Copy `.env.example` to `.env`, fill in the master key, your
owner and the access key's hash, then `docker compose up -d`. The image is
published to `ghcr.io/jonathansant/ollmem` by the `docker-image` workflow.
