# Configuration

Every knob OllMem has, what it does, and when you'd turn it. **You need none of
this to try OllMem out** — with zero configuration it runs in "sandbox mode":
memories in RAM, temporary encryption key, everything forgotten on shutdown.

## How to set settings

There are two programs you can run, and each reads settings its own way:

- **The API** (`src/OllMem.Api`) reads `appsettings.json` **or** environment
  variables. In environment variables, `:` becomes `__` (double underscore):
  the setting `OllMem:Sqlite:Path` becomes the variable `OllMem__Sqlite__Path`.
- **The MCP server** (`src/OllMem.Mcp`) reads plain environment variables like
  `OLLMEM_SQLITE_PATH`. So do its other commands (`trust`, `export`, `import`,
  `migrate`, `hook`), which is how they open the same store.

The tables below always show both names.

**After a guided install**, the settings for both programs are in one file,
`~/.ollmem/ollmem.env` (or `ollmem.env` in the folder you chose). Both read it
when they start, however you start them, `dotnet run` included. A variable
that is already set in the environment wins over the file. Restart the program
after editing it (`ollmem-mcp service restart` for the API's login service).

| Variable | Default | What it does |
|----------|---------|--------------|
| `OLLMEM_ENV_FILE` | `$OLLMEM_HOME/ollmem.env` | The settings file to read. The installer's launchers set it to their own installation's |
| `OLLMEM_HOME` | `~/.ollmem` | The folder to look for `ollmem.env` in when `OLLMEM_ENV_FILE` isn't set |

---

## The master key (encryption)

Every memory is encrypted before it's stored. The **master key** is the one
secret all encryption keys are derived from.

| API setting | MCP variable | Default |
|-------------|--------------|---------|
| `OllMem:MasterKeyBase64` | `OLLMEM_MASTER_KEY_BASE64` | none → a random temporary key |

Make one like this (32 random bytes, base64-encoded):

```bash
openssl rand -base64 32
```

**Rules of the key:**

- 🔑 No key set → OllMem invents a temporary one at startup. Fine for playing;
  useless with persistent storage, because after a restart nothing can be
  decrypted anymore.
- 🔑 Using SQLite or git storage? **Always set a key, and keep it safe.**
  Lose the key = lose the memories.
- 🔑 Sharing memory across machines with git? **Every machine must use the
  same key**, or machines can't read each other's memories.

---

## Keeping memories forever (persistence)

Out of the box, memories live in RAM. Three storage backends make them
permanent. Pick **one**:

| You want… | Use | Set |
|-----------|-----|-----|
| Nothing to survive restarts (demos, tests) | in-memory | *(nothing)* |
| A simple file on this one machine | **SQLite** | `OllMem:Sqlite:Path` |
| One shared memory on all your machines | **Git** | `OllMem:Git:Path` (+ remote) |
| A managed cloud memory (works with a cloud-deployed API too) | **Firestore** | `OllMem:Firestore:ProjectId` |

If you configure more than one, git wins over Firestore, which wins over SQLite.

### SQLite storage — one file on one machine

Everything (memories, graph, encrypted blobs, audit log) goes into a single
database file:

```bash
# API
OllMem__Sqlite__Path=./data/ollmem.db \
OllMem__MasterKeyBase64=$(openssl rand -base64 32) \
  dotnet run --project src/OllMem.Api

# MCP server
OLLMEM_SQLITE_PATH=./data/ollmem.db \
OLLMEM_MASTER_KEY_BASE64=<your key> \
  dotnet run --project src/OllMem.Mcp
```

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:Sqlite:Path` | `OLLMEM_SQLITE_PATH` | none (off) | Where the database file lives |

Keep the `.db` file (and its `.db-wal` / `.db-shm` helpers) out of source
control — the repo's `.gitignore` already does.

### Git storage — one memory on all your machines

Memories are saved as plain files inside a **dedicated git repository** that
syncs with a remote (a private GitHub/GitLab repo, or a bare repo on any
server). Point every machine at the same remote and they all share one memory.
There's no server to run: OllMem uses the `git` you already have, so your
existing SSH keys just work.

```bash
# API — the first machine creates the repo, others clone it automatically
OllMem__Git__Path=~/.ollmem/memory \
OllMem__Git__RemoteUrl=git@github.com:you/ollmem-memory.git \
OllMem__MasterKeyBase64=<same key on every machine> \
  dotnet run --project src/OllMem.Api

# MCP server
OLLMEM_GIT_PATH=~/.ollmem/memory \
OLLMEM_GIT_REMOTE=git@github.com:you/ollmem-memory.git \
OLLMEM_MASTER_KEY_BASE64=<same key> \
  dotnet run --project src/OllMem.Mcp
```

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:Git:Path` | `OLLMEM_GIT_PATH` | none (required) | Local folder of the memory repo |
| `OllMem:Git:RemoteUrl` | `OLLMEM_GIT_REMOTE` | none | Remote to sync with; leave empty for local-only versioned memory |
| `OllMem:Git:Branch` | `OLLMEM_GIT_BRANCH` | `main` | Branch that carries the memory |
| `OllMem:Git:SyncIntervalSeconds` | `OLLMEM_GIT_SYNC_SECONDS` | `60` | How often to commit+pull+push in the background (`0` = only at startup/shutdown) |
| `OllMem:Git:CommitDebounceMs` | — | `2000` | Quiet time after a write before it's committed, so one action = one commit |
| `OllMem:Git:AuthorName` / `AuthorEmail` | — | `OllMem Memory` / `ollmem@localhost` | Committer identity on memory commits |

**Good to know:**

- Writes hit the local disk immediately — being offline never loses data; the
  next successful sync catches the remote up.
- Two machines editing the *same* memory at once is merged sensibly
  (a supersede wins; usage counters take the maximum). Everything else can't
  conflict by design.
- Make the remote **private** — it holds your agent's memory (contents are
  encrypted, but still).
- Use the **same master key** on every machine, and read
  [don't mix embedding spaces](#one-warning-dont-mix-embedding-models) below.

### Firestore storage — a managed cloud memory

Memories live in **Google Cloud Firestore**, a fully managed database with a
generous free tier. Every machine, device or agent pointed at the same project
shares one memory, with nothing of your own to sync or host. It's also the
backend to pick when you deploy the OllMem API itself to the cloud —
`./install.sh --deploy-firebase` puts the API on Cloud Run behind Firebase
Hosting, and local installs and the cloud API then share the same memory.

You need a Google Cloud / Firebase project with Firestore enabled
([console.firebase.google.com](https://console.firebase.google.com) → create
project → Firestore Database), and credentials on the machine: either
`gcloud auth application-default login` or a service-account JSON file.

```bash
# API
OllMem__Firestore__ProjectId=my-project \
OllMem__MasterKeyBase64=<same key on every machine> \
  dotnet run --project src/OllMem.Api

# MCP server
OLLMEM_FIRESTORE_PROJECT=my-project \
OLLMEM_MASTER_KEY_BASE64=<same key> \
  dotnet run --project src/OllMem.Mcp
```

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:Firestore:ProjectId` | `OLLMEM_FIRESTORE_PROJECT` | none (required) | Google Cloud / Firebase project id |
| `OllMem:Firestore:DatabaseId` | `OLLMEM_FIRESTORE_DATABASE` | `(default)` | Firestore database id |
| `OllMem:Firestore:CollectionPrefix` | `OLLMEM_FIRESTORE_PREFIX` | `ollmem` | Prefix of the collections OllMem creates |
| `OllMem:Firestore:CredentialsPath` | `OLLMEM_FIRESTORE_CREDENTIALS` | none (use Application Default Credentials) | Service-account JSON file |

**Good to know:**

- Set the `FIRESTORE_EMULATOR_HOST` environment variable and OllMem talks to
  the local [Firestore emulator](https://firebase.google.com/docs/emulator-suite)
  instead of the cloud — handy for tests and offline development.
- Contents are encrypted with your master key before they leave the machine
  (statements/subjects used for search are stored as written, like in the
  other backends — treat the project as private).
- Use the **same master key** on every machine, and read
  [don't mix embedding spaces](#one-warning-dont-mix-embedding-models) below.

---

## The "brain" (model settings)

OllMem uses AI models for two jobs: turning text into meaning-fingerprints
(**embeddings**, for search) and reading conversations to find facts
(**extraction**). By default both run on free open-source models via a local
[Ollama](https://ollama.com) server — and if no Ollama is running, OllMem
quietly uses simpler built-in logic instead. Nothing ever fails just because
a model is missing.

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:Ollama:Enabled` | `OLLMEM_OLLAMA` (`off` to disable) | `true` | Turn the Ollama backend off to force the built-in offline logic |
| `OllMem:Ollama:Endpoint` | `OLLMEM_OLLAMA_ENDPOINT` | `http://localhost:11434` | Where the Ollama server is |
| `OllMem:Ollama:EmbeddingModel` | `OLLMEM_OLLAMA_EMBED_MODEL` | `nomic-embed-text` | Which model makes the meaning-fingerprints |
| `OllMem:Ollama:ChatModel` | `OLLMEM_OLLAMA_CHAT_MODEL` | `llama3.2` | Which model reads transcripts for facts |
| `OllMem:Ollama:UseChatExtraction` | — | `true` | Set `false` to always use the simple rule-based extractor |
| `OllMem:Ollama:UseChatReconciliation` | `OLLMEM_OLLAMA_RECONCILE` (`off` to disable) | `true` | Let the model judge whether a new fact contradicts an existing one |
| `OllMem:Ollama:UseChatConsolidation` | `OLLMEM_OLLAMA_CONSOLIDATE` (`off` to disable) | `true` | Let the model summarise a session when consolidating it |

**Swapping models is just configuration.** Anything you `ollama pull` —
`qwen2.5`, `mistral`, `mxbai-embed-large`, … — works by changing the model
name. No code changes. (Want models that aren't served by Ollama at all, like
a cloud API? That's a small code change — see
[Extending models](../developer-guide/extending-models.md).)

**Choosing and switching.** `./install.sh` asks which backend each job runs
on, and `./update.sh --models` asks again on an existing installation:
Ollama for both, **in-process** for both (no server), **custom** (pick each
job's backend), or **simple** (no models). Only the model lines of
`ollmem.env` change; the in-process models are downloaded or verified; and when
the search model changes, the updater offers to re-embed what's stored. As
flags: `--matching ollama|local|simple|custom`, `--embeddings
ollama|onnx|simple`, `--chat ollama|llamacpp|none`, `--onnx-variant int8|fp32`,
`--llamacpp-model ollama:<name>|<path>|download`, `--no-reembed`.

### In-process embeddings (no Ollama needed)

Some machines can't run Ollama: a managed laptop whose security software
blocks its model runner, a locked-down server, a container without it. For
those, OllMem can run the embedding model **inside its own process** through
[ONNX Runtime](https://onnxruntime.ai): no server, no extra program, no
network after the one download. It is the same open model Ollama serves as
`nomic-embed-text` (v1.5), with its query/document prefixes applied.

```bash
ollmem-mcp models pull                  # int8, 137 MB, into ~/.ollmem/models/nomic-embed-text-v1.5
ollmem-mcp models pull --variant fp32   # or the full-precision model, 547 MB
```

The download is pinned to one Hugging Face revision and every file is checked
against its SHA-256. Then point OllMem at the folder and move your existing
memories onto the new model:

```bash
# in ~/.ollmem/ollmem.env (or wherever ollmem-mcp gets its environment)
OLLMEM_ONNX_MODEL_DIR='/Users/you/.ollmem/models/nomic-embed-text-v1.5'
OllMem__Onnx__ModelDirectory='/Users/you/.ollmem/models/nomic-embed-text-v1.5'
```

```bash
ollmem-mcp reembed --dry-run   # what would change
ollmem-mcp reembed             # embed memories from other models again
```

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:Onnx:ModelDirectory` | `OLLMEM_ONNX_MODEL_DIR` | none (off) | Folder with the model and `vocab.txt`; setting it turns the backend on |
| `OllMem:Onnx:ModelFile` | `OLLMEM_ONNX_MODEL_FILE` | `model_int8.onnx`, else `model.onnx` | Which model file in that folder |
| `OllMem:Onnx:IntraOpThreads` | `OLLMEM_ONNX_THREADS` | `0` (ONNX Runtime decides) | Cap the threads one embedding uses |
| `OllMem:Onnx:MaxTokens` | — | `512` | Longer text is cut |

**Thresholds follow the model.** Raw similarity means different things per
embedding model: unrelated text scores about 0.6 on this one. So the model
carries its own calibration, measured on the bench: results below **0.66** are
flagged `weakMatch` (unless `OLLMEM_RECALL_WEAK_SIMILARITY` sets a floor), and
two statements merge as duplicates only at **0.95** or above — in
reconciliation and in the maintenance pass, whatever lower threshold those are
given. `ollmem_health` shows both under `recall`. Whatever the model, two
statements naming different numbers (`Kubernetes 1.29` / `1.31`, `port 5021` /
`5022`) are never merged as duplicates: a changed number is an update.

Only **embeddings** move in-process. Fact extraction, contradiction checks and
consolidation still use Ollama's chat model when one is reachable, and the
built-in rules when not. When the model folder is set but the files are
missing, OllMem uses the next backend (Ollama, then the built-in embedder);
when a model file won't load, it falls back to the built-in embedder.
`ollmem_health` shows which one is in use and why under `onnx`.

### In-process chat model (no Ollama needed)

The other model job — reading transcripts for facts, judging contradictions,
summarising sessions — can run in-process too, with
[llama.cpp](https://github.com/ggml-org/llama.cpp) (Metal on Apple Silicon,
CPU elsewhere). It takes any instruction-tuned GGUF model, and it can run a
model **Ollama has already downloaded** straight from Ollama's folder, without
the Ollama server:

```bash
# in ~/.ollmem/ollmem.env
OLLMEM_LLAMACPP_MODEL='ollama:llama3.2'          # or a path: ~/models/qwen2.5-3b-instruct-q4_k_m.gguf
OllMem__LlamaCpp__Model='ollama:llama3.2'
```

Without Ollama's downloads on the machine, fetch a model (Llama 3.2 3B
Instruct, Q4_K_M — the same one Ollama serves as `llama3.2`; pinned revision,
SHA-256 checked):

```bash
ollmem-mcp models pull chat    # 2.0 GB, into ~/.ollmem/models/chat
```

| API setting | MCP variable | Default | What it does |
|-------------|--------------|---------|--------------|
| `OllMem:LlamaCpp:Model` | `OLLMEM_LLAMACPP_MODEL` | none (off) | A `.gguf` path, or `ollama:<name>[:<tag>]` for a model Ollama pulled |
| `OllMem:LlamaCpp:GpuLayerCount` | `OLLMEM_LLAMACPP_GPU_LAYERS` | `999` (all) | Layers on the GPU; `0` runs on the CPU only |
| `OllMem:LlamaCpp:ContextSize` | `OLLMEM_LLAMACPP_CONTEXT` | `4096` | Context window; a longer transcript keeps its most recent part |
| `OllMem:LlamaCpp:Threads` | `OLLMEM_LLAMACPP_THREADS` | `0` (llama.cpp decides) | CPU threads |
| `OllMem:LlamaCpp:UseChatReconciliation` | `OLLMEM_OLLAMA_RECONCILE` (`off` to disable) | `true` | Same switch as for Ollama |
| `OllMem:LlamaCpp:UseChatConsolidation` | `OLLMEM_OLLAMA_CONSOLIDATE` (`off` to disable) | `true` | Same switch as for Ollama |

The model loads on the first question a process asks, not at startup (about
half a second warm for a 3B model on Apple Silicon; the very first load on a
machine compiles Metal shaders and takes longer). Replies are constrained by a
JSON grammar, so they always parse. The weights are memory-mapped, so several
OllMem processes share one copy in memory. If the model file isn't there, chat
falls to Ollama (when enabled); if it won't load, every chat feature uses its
built-in rules for the rest of the run. `ollmem_health` shows the chat model
in use under `chat`, and its state under `llamaCpp`.

With both in-process backends set, you can turn Ollama off entirely
(`OLLMEM_OLLAMA=off`): nothing then talks to a model server.

### One warning: don't mix embedding models

Meaning-fingerprints from different models don't match each other — like
measuring in centimetres one day and inches the next. OllMem therefore picks
its embedding backend **once at startup** and skips memories written in a
different "measurement system" rather than give wrong answers.

With in-RAM storage this never matters. With **persistent storage** it does:

- **Pin the backend** (`OllMem:Ollama:Enabled` explicitly `true` or `false`)
  so a temporarily-stopped Ollama server can't silently flip you to the
  built-in embedder mid-life of your database.
- If you **do** switch embedding models, run `ollmem-mcp reembed`: it gives
  every memory whose vector came from a model of another size a vector from
  the current one, history included (`--all` re-embeds every memory, for two
  models of the same size; `--dry-run` only counts). Restart running MCP
  servers afterwards, so none keeps writing with the old model. Only
  meaning-search is affected — the knowledge graph and audit log work across
  any switch.

---

## Locking the door (request signing)

By default the API trusts whatever `owner` a request claims — fine on your own
laptop. To make namespaces cryptographically owned, require **Ed25519
signatures**:

| API setting | Default | What it does |
|-------------|---------|--------------|
| `OllMem:RequireSignature` | `false` | When `true`, every `/v1/*` request must be signed |
| `OllMem:MaxClockSkewSeconds` | `300` | How far a request's timestamp may differ from server time |

Clients build this canonical string and sign it with their private key:

```
canonical = "{METHOD}\n{PATH}\n{UNIX_TS}\n{SHA256_HEX(body)}"
```

…and send three headers:

```
X-OllMem-PublicKey: <hex public key>    # becomes the authoritative owner
X-OllMem-Timestamp: <unix seconds>
X-OllMem-Signature: <hex signature of canonical>
```

The verified public key **overrides** any `owner` in the request body, so a
notebook can only ever be written by the key that owns it. Need a keypair to
play with? `POST /v1/keypair` mints one.

Signing covers `/v1` only. `/mcp` and `/admin` have their own keys (next
sections), and turning `RequireSignature` on closes `/mcp` entirely until an
MCP access key is configured.

---

## How picky is it about duplicates?

When you save a fact, OllMem compares its meaning against what it already
knows. Two numbers decide what happens, and both are set in code rather than
config (see [Tuning the engine](../developer-guide/architecture.md#tuning-the-engine)):

| Setting | Default | What it means |
|---------|---------|---------------|
| `Reconciliation:DuplicateSimilarity` | `0.92` | At or above this likeness, a new fact is treated as a restatement and the existing memory is refreshed instead |
| `Reconciliation:CandidateSimilarity` | `0.75` | Between this and the line above, the facts are related but not obviously the same — the only band where the chat model is asked to judge |
| `Reconciliation:MaxCandidates` | `5` | How many nearby memories to weigh up |
| `Reconciliation:AutoSupersedeConfidence` | `0.8` | How sure the chat model must be before a contradicting fact retires an old one. Below it both stay current and the pair waits in the conflict queue. `0` retires on every verdict, as before the queue existed; `1` holds all but certain ones. A new value for the same subject and predicate always retires the old one |

Lower `DuplicateSimilarity` and OllMem merges more eagerly, at the risk of
treating two genuinely different facts as one. Raise it and you get more
near-duplicates. Below `CandidateSimilarity` nothing is ever merged, and with
no Ollama model running nothing is ever *retired* by meaning alone — only
restatements are merged.

---

## Background maintenance

The API (not the stdio MCP server, which starts once per agent session) runs a
[maintenance pass](usage.md#maintenance-duplicates-ended-facts-older-pairs)
over the whole store on a timer. Every change it makes is reversible: ended
facts are retired, duplicates archived, and contradictions only held for review.

| Setting (`OllMem:Maintenance:…`) | Default | What it does |
|---------|---------|--------------|
| `Enabled` | `true` | Run the pass in the background |
| `IntervalHours` | `24` | Hours between passes |
| `InitialDelayMinutes` | `10` | Wait after start-up, so a restart is never slowed |
| `Dedupe` | `true` | Archive near-duplicates into the memory they repeat |
| `DuplicateSimilarity` | `0.92` | How alike two memories about one subject must be to count as duplicates |
| `Reconcile` | `true` | Recheck older pairs with the reconciler |
| `MaxReconcileCalls` | `200` | Cap on reconciler calls (model round-trips) per pass; the rest wait for the next one |

As environment variables: `OllMem__Maintenance__Enabled=false` and so on.

---

## Relevance thresholds

Recall always ranks the memories closest in meaning to your question, but
"closest" can still be unrelated. Three settings decide what gets dropped or
flagged. All of them look at raw `similarity`, never at `finalScore`, so
freshness and namespace affinity only change the order; they never push a
relevant memory out.

| Setting | Variable (MCP server) | Default | What it means |
|---------|-----------------------|---------|---------------|
| `OllMem:Recall:MinSimilarity` | `OLLMEM_RECALL_MIN_SIMILARITY` | `0` (off) | Results below this similarity are not returned. A request's own `minSimilarity` overrides it |
| `OllMem:Recall:WeakSimilarity` | `OLLMEM_RECALL_WEAK_SIMILARITY` | `0` (off) | Results below this similarity are flagged `weakMatch` |
| `OllMem:Recall:WeakRelativeToTop` | `OLLMEM_RECALL_WEAK_RELATIVE` | `0.75` | Results below this fraction of the best result's similarity are flagged `weakMatch`. `0` turns it off |

The absolute thresholds are off by default because similarity scales depend on
the embedding model. With `nomic-embed-text` a clear match can score below 0.4
while unrelated memories sit around 0.2–0.27, and the offline embedder spreads
differently again. Look at the `similarity` values your own recalls return
before you set a floor. The relative test works whatever the scale. The API
reads the `OllMem:Recall` section (`OllMem__Recall__MinSimilarity` and so on as
environment variables).

---

## Trust and lifecycle weights

| Setting | Variable (MCP server) | Default | What it means |
|---------|-----------------------|---------|---------------|
| `OllMem:Recall:DeprioritisedWeight` | `OLLMEM_RECALL_DEPRIORITISED_WEIGHT` | `0.2` | Ranking multiplier for a deprioritised memory |
| `OllMem:Recall:CandidateWeight` | `OLLMEM_RECALL_CANDIDATE_WEIGHT` | `0.9` | Ranking multiplier for an unconfirmed candidate |
| `OllMem:Recall:ExperienceMaxBoost` | `OLLMEM_RECALL_EXPERIENCE_MAX_BOOST` | `1.3` | The most a recorded success is lifted, at effort 5 (a pivot gets half). Between 1 and 3; kept modest because a big lift lets an off-topic success outrank a real match |
| `OllMem:Recall:MaxDeadEndWarnings` | `OLLMEM_RECALL_DEAD_END_WARNINGS` | `3` | How many matching dead ends recall lists first. They count toward `topK`; `0` turns them off |
| `OllMem:Recall:LexicalMaxBoost` | `OLLMEM_RECALL_LEXICAL_MAX_BOOST` | `1.5` | The most an exact-word (BM25) match lifts a memory, reached when it contains every word of the query. Between 1 and 3; `1` turns the word match off entirely |
| `OllMem:Recall:LexicalDistinctiveFraction` | `OLLMEM_RECALL_LEXICAL_DISTINCTIVE` | `0.2` | A query word is distinctive when at most this fraction of the searched memories contain it. Only distinctive words bring a memory in or make a `lexicalMatch` |
| `OllMem:Trust:AcceptDerivedFacts` | `OLLMEM_TRUST_ACCEPT_DERIVED` (`true`) | `false` | Start extracted and consolidated facts as Accepted instead of Candidate. A standing decision that you trust the model; it only affects new writes |

Like the relevance thresholds, the weights only reorder results: they multiply
`finalScore`, never the similarity that the floor and the weak-match test read.

---

## Agent hooks

The hook commands (`ollmem-mcp hook …`, see [usage](usage.md#agent-hooks))
read the same variables as the MCP server, plus:

| Variable | Default | What it means |
|----------|---------|---------------|
| `OLLMEM_OWNER` | none | Owner for `hook` and `install-hooks` when `--owner` isn't given. `install-hooks` writes the owner into each hook command. The installer records it in `ollmem.env` when it installs the hooks, so `./update.sh` can refresh them |
| `OLLMEM_LAUNCHER` | `ollmem-mcp` | The launcher `install-hooks` points the hooks at. The installer's `ollmem-mcp` wrapper sets it to itself |
| `COPILOT_HOME` | `~/.copilot` | Where `install-hooks --client copilot` writes `hooks/ollmem.json`, and where the Copilot session-end hook finds `session-state/<session>/events.jsonl`. Copilot CLI's own variable |

The session-start and pre-tool-use hooks only read, so they ignore
`OLLMEM_OLLAMA` and `OLLMEM_ONNX_MODEL_DIR` (no model is needed) and, on git storage, the remote and sync
interval: they read the local clone that the MCP server keeps in sync. The
session-end hook uses the full configuration, so its extraction uses your
Ollama model and its writes are pushed.

---

## Remote MCP and the admin panel

| Setting | Default | What it does |
|---|---|---|
| `OllMem:Mcp:Enabled` | `true` | Serve the MCP tools at `/mcp` |
| `OllMem:Mcp:AccessKeys` | none | `[{ "Name", "KeySha256" (or "Key"), "Owners": [...] }]`; with any configured, `/mcp` needs a bearer token |
| `OllMem:Mcp:PublicBaseUrl` | from the request | The URL clients reach the server at, for OAuth metadata |
| `OllMem:Mcp:OAuth:Enabled` | `true` | Offer OAuth 2.1 sign-in (when access keys exist) |
| `OllMem:Mcp:OAuth:SigningKeyBase64` | derived from the master key | Signs OAuth client ids, codes and tokens |
| `OllMem:Mcp:OAuth:AllowedRedirectUris` | claude.ai and claude.com callbacks | Redirects a client may register |
| `OllMem:Mcp:OAuth:AllowLoopbackRedirects` | `true` | Also allow `http://localhost:*` and `http://127.0.0.1:*` |
| `OllMem:Mcp:OAuth:AccessTokenMinutes` / `RefreshTokenDays` | `60` / `30` | Token lifetimes |
| `OllMem:Admin:Enabled` | `true` | Serve `/admin` |
| `OllMem:Admin:KeySha256` (or `Key`) | none | The admin key; without one the panel answers this machine only |

As environment variables, lists are numbered: `OllMem__Mcp__AccessKeys__0__Name`,
`OllMem__Mcp__AccessKeys__0__KeySha256`, `OllMem__Mcp__AccessKeys__0__Owners__0`,
`OllMem__Mcp__AccessKeys__0__Owners__1`, then `…AccessKeys__1__…` for a second
key. Make a key and its hash with:

```bash
KEY=$(openssl rand -hex 32); echo "$KEY"; printf %s "$KEY" | shasum -a 256
```

See [Use it from anywhere](usage.md#use-it-from-anywhere-remote-mcp),
[The admin panel](usage.md#the-admin-panel-admin) and, for how it works,
[Remote access](../developer-guide/remote-access.md).

## Export, import and migrate

These are `ollmem-mcp` commands, so they read the MCP server's variables to
find the store. One more applies to `migrate`:

| Variable | What it does |
|---|---|
| `OLLMEM_MIGRATE_TARGET_KEY_BASE64` | Master key for the target store, when it should differ from `OLLMEM_MASTER_KEY_BASE64` (the source's). Payloads are re-encrypted under it. |

Bundle signing keys come from `ollmem-mcp keygen` and are passed as files
(`--key-file`), never as settings. See
[Backups and moving between machines](usage.md#backups-and-moving-between-machines-export-import-migrate).

## Documents

Chunk size and strategy are chosen per call (`strategy`, `maxChunkChars`),
not configured. Limits: 2,000,000 characters per document, 5,000 chunks,
chunks between 200 and 8,000 characters.

## Settings only developers touch

A few knobs live in code rather than config files — the embedding
dimensionality of the offline embedder, the memory-fading curve (`Floor`,
`HalfLifeDays`, `UsageBoost`) and the duplicate thresholds above. If you're
hosting OllMem in your own app you can set them when calling
`AddOllMemMemory(...)`; see
[Architecture](../developer-guide/architecture.md#tuning-the-engine).
